using System;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private sealed class CompassPolicyPlugin : ServerPluginBase
    {
        public override PluginMetadata Metadata { get; } = new PluginMetadata
        {
            Guid = "com.smoke.compasspolicy", DisplayName = "Compass policy fixture", Version = "1.0", ApiVersion = 1,
            RequestedPermissions = PluginPermission.WorldRead | PluginPermission.EconomyMutate | PluginPermission.ItemMutate
        };
        internal IServerEventBus Bus { get; private set; }
        public override void OnLoad(IPluginContext context) => Bus = context.Events;
    }

    private static void TestAtomicCompassPolicy104<TValidator>(string root, Action<TValidator> veto)
        => WithCompassHost104(root, (host, join, catalog, row, pos) =>
    {
        var peer = join(61);
        var actor = peer.PlayerId;
        var db = host.Database;
        var world = Guid.Parse(db.WorldId);
        var lineage = AtomicIntentWal.ReadLineage(db);
        byte[] request = AtomicCompassShelf104.Request(row.Site);
        host.ResolveQualifiedNativeShelfOffer = (buyer, id) => id == row.Site && buyer == actor
            ? row.Resolve(pos, db.Players[buyer].Reputation[0], .22f) : null;
        AtomicIntentKey Key(ulong seq) => new AtomicIntentKey(world, db.WorldEpoch, lineage, actor, seq, Guid.NewGuid());
        AtomicIntentReply Prepare(AtomicIntentKey k) => host.PrepareAtomicCompassShelf(peer, k, peer.Routing.BubbleId,
            peer.Routing.BubbleEpoch, request, catalog, 1000, 5000);
        AtomicIntentReply Confirm(AtomicIntentKey k, AtomicIntentReply quote) => host.ConfirmAtomicCompassShelf(peer, k,
            quote.Ticket, peer.Routing.BubbleId, peer.Routing.BubbleEpoch, quote.Terms, catalog, 1001, 5001);

        var plugin = new CompassPolicyPlugin();
        host.RegisterServerPluginV4(plugin);
        using var telemetry = plugin.Bus.Subscribe<EconomyOpCommittedEvent>(_ => { });
        int callbackCount = 0;
        IDisposable EnableVeto() => plugin.Bus.Subscribe<TValidator>(evt => { callbackCount++; veto(evt); });
        var key = Key(1);
        ulong cut = db.LastOperationId;
        int balance = db.Players[actor].Currencies[0], items = db.Items.Count;
        using (EnableVeto())
        {
            var refused = Prepare(key);
            Assert(refused.Status == AtomicIntentStatus.Refused && refused.Ticket == Guid.Empty && db.LastOperationId == cut,
                "a registered validating policy refuses a new quote without recording an Open");
        }
        var quoted = Prepare(key);
        Assert(quoted.Status == AtomicIntentStatus.Quoted, "a passive subscriber alone allows a fresh quote");
        AtomicIntentReply closed;
        using (EnableVeto())
            closed = Confirm(key, quoted);
        Assert(closed.Status == AtomicIntentStatus.NoEffect && closed.Reason == AtomicNoEffect.Requote &&
            closed.OperationId != 0, "a policy installed after the quote closes the exact intent without trading");
        ulong closedCut = db.LastOperationId;
        Assert(Confirm(key, quoted).OperationId == closed.OperationId && db.LastOperationId == closedCut &&
            db.Players[actor].Currencies[0] == balance && db.Items.Count == items &&
            NativeShelfCheckoutWal.ReadStock(db, row.Site).Revision == 0 && callbackCount == 0,
            "a retry after policy removal preserves the refusal, wallet, inventory and stock without calling plugin code");

        var next = Key(2);
        var nextQuote = Prepare(next);
        Assert(nextQuote.Status == AtomicIntentStatus.Quoted && Confirm(next, nextQuote).Status == AtomicIntentStatus.Applied,
            "removing the validator allows a new intent while the telemetry subscription is still active");
    });
}
