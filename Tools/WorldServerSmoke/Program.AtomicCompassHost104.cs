using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class ShelfTelemetryPlugin : ServerPluginBase
    {
        public override PluginMetadata Metadata { get; } = new PluginMetadata
        { Guid = "com.smoke.shelftelemetry", DisplayName = "Passive telemetry", Version = "1.0", ApiVersion = 4 };
    }

    // Share only the real world/catalogue and scoped peer admission, not either test's execution or assertions.
    private static void WithCompassHost104(string root,
        Action<WorldServerHost, Func<uint, WorldClientSession>, AtomicInstalledCatalogV1, NativeCompassShelfBindings104.Binding, Vector3> verify)
    {
        var world = Guid.NewGuid();
        var db = WorldDatabase.CreateDefault(world.ToString("N"));
        var features = DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.ScopedAuthorityV1;
        db.InitializeDurableCommandWorld(features);

        var identity = IdentityCrypto.GenerateIdentity();
        const ushort site = 355;
        Assert(NativeCompassShelfBindings104.TryGet(site, out var row) && row.Prefab == 80, "qualified catalogue");
        Assert(VanillaShelfSites.TryGet(site, out _, out var pos), "native anchor");
        var profile = db.GetOrCreatePlayer(identity.PlayerId, "Buyer", "npc:auto|scoped");
        profile.SupportKind = SupportAnchorKind.Shore; profile.SupportPos = pos;
        profile.HasCompletedInitialSpawn = true; profile.Currencies[0] = 100;
        string dir = Path.Combine(root, "typed-compass-host-" + db.WorldId);
        using (var cp = new CheckpointWriter(dir))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(features); cp.EnsureTemplate();
            cp.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        var registry = new AtomicCatalogRegistryV1("1.0.4", 1, new AtomicProviderDependency("vanilla", 1));
        AtomicCompassShelf104.RegisterVanilla(registry);
        var catalog = AtomicInstalledCatalogV1.Bind(registry, 1, registry.Freeze().Pin);
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = db.WorldId, RequireScopedAuthorityV1 = true, ShareMods = false };
        using var host = new WorldServerHost(dir, wire, cfg);
        host.RegisterServerPluginV4(new ShelfTelemetryPlugin());
        Assert(host.PluginHost.PluginCount > 0 && !host.PluginHost.HasUnqualifiedAtomicTradeValidator,
            "an installed passive v4 endpoint owner does not veto ordinary trades");
        WorldClientSession Join(uint sid)
        {
            ScopedHello(host, cfg, wire, sid, identity, ScopedTestFeatures, requiresScope: true, gameVersion: "1.0.4");
            ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var join), "scoped admission starts");
            ScopedSceneReady(host, join);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, join)));
            var peer = host.Sessions.ById[sid];
            Assert(peer.PlayerId == identity.PlayerId && peer.ScopedGrantSent && peer.Stage == PeerJoinStage.Playing &&
                peer.CurrentAtomicIntentRoute() != Guid.Empty, "signed buyer reached Playing on an admitted route");
            return peer;
        }
        host.Database.TimeOfDay = 12f;
        verify(host, Join, catalog, row, pos);
    }

    private static void TestAtomicCompassHost104(string root) => WithCompassHost104(root, (host, join, catalog, row, pos) =>
    {
        var peer = join(61);
        var world = Guid.Parse(host.Database.WorldId);
        var lineage = AtomicIntentWal.ReadLineage(host.Database);
        ushort site = row.Site;
        float fx = .22f;
        host.ResolveQualifiedNativeShelfOffer = (buyer, id) => id == site && buyer == peer.PlayerId ?
            row.Resolve(pos, host.Database.Players[buyer].Reputation[0], fx) : null;
        byte[] request = AtomicCompassShelf104.Request(site);
        int startBalance = host.Database.Players[peer.PlayerId].Currencies[0];
        int startItems = host.Database.Items.Count;
        AtomicIntentKey Key(ulong seq) => new AtomicIntentKey(world, host.Database.WorldEpoch, lineage, peer.PlayerId, seq, Guid.NewGuid());
        AtomicIntentReply Prepare(AtomicIntentKey k) => host.PrepareAtomicCompassShelf(peer, k, peer.Routing.BubbleId,
            peer.Routing.BubbleEpoch, request, catalog, 1000, 5000);
        AtomicIntentReply Confirm(AtomicIntentKey k, AtomicIntentReply quote) => host.ConfirmAtomicCompassShelf(peer, k,
            quote.Ticket, peer.Routing.BubbleId, peer.Routing.BubbleEpoch, quote.Terms, catalog, 1001, 5001);
        void ChangesWithoutCut(ulong seq, Action change, Action reset)
        {
            var k = Key(seq); var quote = Prepare(k);
            Assert(quote.Status == AtomicIntentStatus.Quoted, "host accepted the verified offer");
            ulong cut = host.Database.LastOperationId;
            change();
            Assert(host.Database.LastOperationId == cut, "volatile observations do not advance the WAL");
            var no = Confirm(k, quote);
            Assert(no.Status == AtomicIntentStatus.NoEffect && no.Reason == AtomicNoEffect.Requote &&
                host.Database.Players[peer.PlayerId].Currencies[0] == startBalance && host.Database.Items.Count == startItems &&
                NativeShelfCheckoutWal.ReadStock(host.Database, site).Revision == 0, "drift produces a closed no-effect, not a stale purchase");
            reset();
        }
        ChangesWithoutCut(1, () => host.Database.TimeOfDay = 19f, () => host.Database.TimeOfDay = 12f);
        ChangesWithoutCut(2, () => peer.Routing.RealPos = pos + new Vector3(15, 0, 0), () => peer.Routing.RealPos = pos);
        ChangesWithoutCut(3, () => fx = .22001f, () => fx = .22f);
        IDisposable validator = null;
        ChangesWithoutCut(4, () => validator = host.Events.Subscribe<EconomyOpValidatingEvent>(_ => { }),
            () => validator.Dispose());
        var expires = Key(5); var expiring = Prepare(expires);
        var available = host.ResolveQualifiedNativeShelfOffer;
        host.ResolveQualifiedNativeShelfOffer = (buyer, id) => throw new Exception("old/expired ticket re-entered market");
        long deadline = 1000 + NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L;
        ulong expiryCut = host.Database.LastOperationId;
        AtomicIntentReply AtDeadline(Guid ticket) => host.ConfirmAtomicCompassShelf(peer, expires, ticket,
            peer.Routing.BubbleId, peer.Routing.BubbleEpoch, expiring.Terms, catalog, deadline, 5002);
        Assert(AtDeadline(Guid.NewGuid()).Status == AtomicIntentStatus.Refused && host.Database.LastOperationId == expiryCut,
            "a wrong ticket does not close someone else's otherwise expired Open");
        var closed = AtDeadline(expiring.Ticket);
        Assert(closed.Status == AtomicIntentStatus.NoEffect && closed.Reason == AtomicNoEffect.Expired &&
            host.Database.Items.Count == startItems && host.Database.Players[peer.PlayerId].Currencies[0] == startBalance,
            "exact expired lease closes without asking an unavailable market");
        host.ResolveQualifiedNativeShelfOffer = available;
        var fenced = Key(6); var held = Prepare(fenced);
        var oldJoin = peer.ScopedJoin;
        peer.ScopedJoin = new ScopedJoinKey(oldJoin.Run, oldJoin.Session, oldJoin.Subscription + 1, oldJoin.WorldEpoch,
            oldJoin.Tick, oldJoin.OpId, oldJoin.DomainRevision);
        host.RefreshScopedAtomicIntentRoute(peer);
        ulong before = host.Database.LastOperationId;
        Assert(Confirm(fenced, held).Status == AtomicIntentStatus.Refused &&
            host.Database.LastOperationId == before && host.Database.Items.Count == startItems,
            "a resubscribed peer cannot use the old ticket even on the same boat/shore bubble");
        Assert(host.WalTx.AtomicIntents.CancelOrGetResult(peer.PlayerId, fenced, peer.CurrentAtomicIntentRoute(), 5002).Reason == AtomicNoEffect.Cancelled,
            "the admitted actor can close an unresolved ticket without paying");
        peer.ScopedJoin = oldJoin;
        host.RefreshScopedAtomicIntentRoute(peer);
        var valid = Key(7); var offered = Prepare(valid);
        var liveResolver = host.ResolveQualifiedNativeShelfOffer;
        host.ResolveQualifiedNativeShelfOffer = (buyer, id) => throw new Exception("old intent must not enter the current market resolver");
        Assert(Prepare(valid).Ticket == offered.Ticket, "a repeated Prepare reuses the original quote without planning");
        host.ResolveQualifiedNativeShelfOffer = liveResolver;
        var paid = Confirm(valid, offered);
        Assert(paid.Status == AtomicIntentStatus.Applied && host.Database.Items.Count == startItems + 1 &&
            host.Database.Players[peer.PlayerId].Currencies[0] == startBalance - 26,
            "inert v4 registration permits the exact transaction through the ordinary host adapter");
        host.Database.TimeOfDay = 22f;
        host.ResolveQualifiedNativeShelfOffer = (buyer, id) => throw new Exception("closed outcome must not be replanned");
        Assert(Confirm(valid, offered).OperationId == paid.OperationId && Prepare(valid).OperationId == paid.OperationId &&
            host.Database.Items.Count == startItems + 1,
            "closed private outcome survives shop closure without repurchase");
        host.RegisterServerPlugin(new SmokePostMergeInterceptorPlugin());
        Assert(host.PluginHost.HasUnqualifiedAtomicTradeValidator, "legacy economic hooks still fail closed");
        Guid oldRoute = peer.CurrentAtomicIntentRoute();
        host.OnPeerDisconnected(peer.SessionId, "fixture disconnect");
        Assert(host.WalTx.AtomicIntents.GetStatus(peer.PlayerId, valid, oldRoute, 1003).Status == AtomicIntentStatus.Refused &&
            Confirm(valid, offered).Status == AtomicIntentStatus.Refused,
            "a disconnected caller loses its transient route even for a historical receipt");
    });
}
