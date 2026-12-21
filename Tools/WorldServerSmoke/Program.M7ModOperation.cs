using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCounterExchange;

internal static partial class Program
{
    static void RunM7ModOperation(string root)
    {
        RunM7ModOperationClient(root);
        RunM7ModCompassPurchase(root);
        RunM7CompassStatusBoundary(root);
        RunM7AuthorExample(root);
        RunM7CompassReadiness(root);
        RunM7PluginAtomicRegistryTests(root);
        Test("M7 legacy atomic rows: unchanged open/closed and pre-M7 checkpoint recovery", () => { AtomicOpen(root); AtomicRestart(root); });
        Test("M7 mod CAS: authenticated bound arguments, two concurrent confirms, no vanilla effect", () => M7ModOnce(root));
        Test("M7 mod CAS: WAL-only and checkpoint-plus-WAL restart, status-only recovery and archive", () => M7ModRecovery(root));
        Test("M7 mod CAS: no-effect binds original request; no ownership, schema or row-policy downgrade", () => M7ModScope(root));
    }

    sealed class M7Fixture : IDisposable
    {
        internal readonly WorldDatabase Db;
        internal readonly Guid Actor;
        internal readonly WorldClientSession Peer;
        internal readonly SessionRegistry Sessions = new SessionRegistry(new NullTransport());
        internal readonly ModStateStore State;
        internal readonly WalJournal Log;
        internal readonly WalTransactionService Tx;
        internal readonly Ex Op;
        internal readonly Ex.Definition D = new Ex.Definition("examples.sailwind.servercompanion", 1, 21, 22, 3);
        internal readonly ModRegistrationRecord[] Mods;
        internal M7Fixture(string path, WorldDatabase db = null, Guid actor = default)
        {
            Directory.CreateDirectory(path);
            Actor = actor == Guid.Empty ? Guid.NewGuid() : actor;
            Db = db ?? WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
            if (db == null)
            {
                Db.InitializeDurableCommandWorld(IntentFixture.Features);
                Db.GetOrCreatePlayer(Actor, "QA", "").Currencies[0] = 100;
            }
            Mods = new[] { new ModRegistrationRecord { ModGuid = D.Owner, ModId = D.Mod, SchemaVersion = D.Schema } };
            Log = new WalJournal(path);
            Log.OpenAndScan(Db.LastOperationId, out var frames);
            Log.BindDurableCommandGate(() => true, () => Db.RequiredDurableFeatures);
            var receipts = new ReceiptCache();
            State = new ModStateStore(Db, null, Log, receipts);
            Op = new Ex(State);
            // Real shared writer / mod state; the sample is NOT in the production domain registry.
            Tx = WalTransactionService.CreateReplayRouter(Db, Log, receipts, null, State, false, Op);
            Tx.ReplayAll(frames);
            Peer = new WorldClientSession { PlayerId = Actor, NetId = 2, SessionId = 1, SubscriptionId = 1,
                Stage = PeerJoinStage.Playing, ScopedGrantSent = true, ModApis = Mods,
                EffectiveModApis = new[] { Effective(D) },
                ScopedJoin = new ScopedJoinKey(Guid.NewGuid(), 1, 1, Db.WorldEpoch, 0, Db.LastOperationId, Db.DomainRevision) };
            Peer.Routing.BubbleId = 1; Peer.Routing.BubbleEpoch = 1;
            Sessions.ById.Add(1, Peer); Sessions.ByNetId.Add(2, Peer); Sessions.OnlineByPlayerId.Add(Actor, 1);
            Assert(Tx.AtomicIntents.BindAuthenticatedRoute(Actor, Peer.IssueAtomicIntentRoute()), "bind authenticated test route");
        }
        internal static NegotiatedModApiEntry Effective(Ex.Definition d) => new NegotiatedModApiEntry
            { ModId = d.Mod, SchemaVersion = d.Schema, NegotiatedFlags = 1 };
        internal AtomicIntentKey Key(ulong seq) => new AtomicIntentKey(Guid.Parse(Db.WorldId), Db.WorldEpoch,
            AtomicIntentWal.ReadLineage(Db), Actor, seq, Guid.NewGuid());
        internal AtomicIntentReply Call(AtomicIntentKey key, Ex.Action action, ushort qty = 1, ushort price = 3,
            Guid ticket = default, byte[] terms = null, WorldClientSession peer = null, Ex.Definition owner = null)
            => Op.Handle(Tx, Sessions, peer ?? Peer, owner ?? D, key, price, qty, action, ticket, terms, 100, 5000);
        internal void Seed(uint balance = 12, ModWritePolicy policy = ModWritePolicy.ServerPluginOnly)
        {
            ServerStateWriteOp Row(ushort key, uint value) => new ServerStateWriteOp { Scope = ModStateScope.Player,
                EntityGuid = Actor, KeyId = key, Value = BitConverter.GetBytes(value), Visibility = ModVisibility.OwnerOnly,
                WritePolicy = policy, Persistent = true };
            Assert(State.TrySubmitServerTransaction(D.Mod, new[] { Row(D.CreditKey, balance), Row(D.TokenKey, 0) },
                out _, out _), "seed mod-owned fixture counters");
        }
        internal (uint, uint) Counters()
        {
            Assert(State.TryGetPlayer(Actor, D.Mod, D.CreditKey, out var credits, out _), "credit row");
            Assert(State.TryGetPlayer(Actor, D.Mod, D.TokenKey, out var tokens, out _), "token row");
            return (AtomicModCounterContract.ReadUInt(credits, 0), AtomicModCounterContract.ReadUInt(tokens, 0));
        }
        internal void Checkpoint(CheckpointWriter cp)
        {
            var copy = Db.CloneSnapshot(); State.SaveToSidecar(copy);
            cp.WriteAdminBaseline(copy, Array.Empty<OperationReceiptRecord>());
        }
        public void Dispose() => Log.Dispose();
    }

    static void M7ModOnce(string root)
    {
        using var s = new M7Fixture(NewIntentPath(root)); s.Seed();
        var key = s.Key(1);
        var q = s.Call(key, Ex.Action.Prepare);
        Assert(q.Status == AtomicIntentStatus.Quoted && s.Call(key, Ex.Action.Prepare).Ticket == q.Ticket, "same quote");
        Assert(s.Call(key, Ex.Action.Prepare, qty: 2).Status == AtomicIntentStatus.Conflict, "changed parameters reject before commit");
        var a = Task.Run(() => s.Call(key, Ex.Action.Confirm, ticket: q.Ticket, terms: q.Terms));
        var b = Task.Run(() => s.Call(key, Ex.Action.Confirm, ticket: q.Ticket, terms: q.Terms));
        Task.WaitAll(a, b);
        Assert(a.Result.Status == AtomicIntentStatus.Applied && b.Result.Status == AtomicIntentStatus.Applied &&
            a.Result.OperationId == b.Result.OperationId && a.Result.Result.SequenceEqual(b.Result.Result) &&
            s.Counters() == (9u, 1u) && s.Db.Players[s.Actor].Currencies[0] == 100 && s.Db.Items.Count == 0,
            "one WAL effect on the two mod keys only");
        ulong cut = s.Db.LastOperationId;
        var losingSlot = new AtomicIntentKey(key.WorldId, key.WorldEpoch, key.Lineage, key.Actor, key.Sequence, Guid.NewGuid());
        Assert(s.Call(losingSlot, Ex.Action.Status).Status == AtomicIntentStatus.Archived &&
            s.Call(losingSlot, Ex.Action.Prepare).Status == AtomicIntentStatus.Conflict &&
            s.Call(losingSlot, Ex.Action.Confirm).Status == AtomicIntentStatus.Conflict,
            "status does not reveal the winner; conflicting commands cannot claim a terminal slot");
        var conflicting = s.Call(key, Ex.Action.Confirm, price: 4, ticket: q.Ticket, terms: q.Terms);
        var oldPeer = new WorldClientSession { SessionId = s.Peer.SessionId, NetId = s.Peer.NetId,
            PlayerId = s.Actor, ScopedGrantSent = true, Stage = PeerJoinStage.Playing };
        var wrongRoute = s.Call(key, Ex.Action.Status, peer: oldPeer);
        var wrongActor = s.Call(new AtomicIntentKey(key.WorldId, key.WorldEpoch, key.Lineage, Guid.NewGuid(), key.Sequence, key.IntentId), Ex.Action.Status);
        var wrongWorld = new AtomicIntentKey(Guid.NewGuid(), key.WorldEpoch, key.Lineage, key.Actor, key.Sequence, key.IntentId);
        Assert(conflicting.Status == AtomicIntentStatus.Conflict && conflicting.Result.Length == 0 &&
            wrongActor.Status == AtomicIntentStatus.Refused && wrongRoute.Status == AtomicIntentStatus.Refused &&
            s.Call(wrongWorld, Ex.Action.Status).Status == AtomicIntentStatus.WrongLineage &&
            s.Call(key, Ex.Action.Prepare).OperationId == a.Result.OperationId && s.Db.LastOperationId == cut,
            "stale scope or changed price cannot inspect or reapply");
    }
    static void M7ModRecovery(string root)
    {
        string path = NewIntentPath(root); Guid actor; AtomicIntentKey first, next; ulong original; byte[] receipt;
        using var cp = new CheckpointWriter(path);
        cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(IntentFixture.Features); cp.EnsureTemplate();
        using (var s = new M7Fixture(path))
        {
            s.Checkpoint(cp); actor = s.Actor; first = s.Key(1); next = s.Key(2);
            s.Seed(); var offer = s.Call(first, Ex.Action.Prepare);
            var paid = s.Call(first, Ex.Action.Confirm, ticket: offer.Ticket, terms: offer.Terms);
            original = paid.OperationId; receipt = paid.Result;
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var genesis, out _, out _) && genesis.LastOperationId == 0,
            "disk generation predates seed and purchase");
        using (var afterCrash = new M7Fixture(path, genesis, actor))
        {
            var paid = afterCrash.Call(first, Ex.Action.Status);
            Assert(paid.Status == AtomicIntentStatus.Applied && paid.OperationId == original && paid.Result.SequenceEqual(receipt) &&
                afterCrash.Counters() == (9u, 1u) && afterCrash.Db.LastOperationId == original, "lost reply: unchanged receipt from WAL, empty cache");
            afterCrash.Checkpoint(cp);
            Assert(afterCrash.Call(next, Ex.Action.Prepare).Status == AtomicIntentStatus.Quoted, "second quote after checkpoint");
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var checkpoint, out _, out _) &&
            checkpoint.LastOperationId == original, "next disk generation contains first terminal row");
        using var recovered = new M7Fixture(path, checkpoint, actor);
        Assert(recovered.Call(first, Ex.Action.Status).OperationId == original &&
            recovered.Call(first, Ex.Action.Prepare, qty: 2).Status == AtomicIntentStatus.Conflict &&
            recovered.Call(next, Ex.Action.Status).Status == AtomicIntentStatus.PendingNoLiveTicket &&
            recovered.Call(next, Ex.Action.Confirm).Status == AtomicIntentStatus.PendingNoLiveTicket,
            "checkpoint plus WAL recovers bound parameters but never a usable ticket");
        Assert(recovered.Call(next, Ex.Action.Cancel, price: 4).Status == AtomicIntentStatus.Conflict &&
            recovered.Call(next, Ex.Action.Cancel).Status == AtomicIntentStatus.NoEffect,
            "only explicit cancellation of the precisely bound request releases the stale open");
        ulong cut = recovered.Db.LastOperationId;
        Assert(recovered.Call(first, Ex.Action.Prepare).Status == AtomicIntentStatus.Archived && recovered.Db.LastOperationId == cut &&
            recovered.Counters() == (9u, 1u), "an archived operation cannot become new");
    }
    static void M7ModScope(string root)
    {
        using var s = new M7Fixture(NewIntentPath(root)); var key = s.Key(1);
        Assert(s.Call(key, Ex.Action.Prepare).Status == AtomicIntentStatus.Refused, "does not create plugin state");
        s.Seed(policy: ModWritePolicy.AnyAuthenticatedPeer);
        Assert(s.Call(key, Ex.Action.Prepare).Status == AtomicIntentStatus.Refused, "does not upgrade unaudited state or policy");
        s.Seed();
        var other = new Ex.Definition("another.plugin", 1, s.D.CreditKey, s.D.TokenKey, s.D.UnitPrice);
        var otherReg = new[] { new ModRegistrationRecord { ModGuid = other.Owner, ModId = other.Mod, SchemaVersion = 1 } };
        s.Peer.EffectiveModApis = Array.Empty<NegotiatedModApiEntry>();
        Assert(s.Call(key, Ex.Action.Prepare).Status == AtomicIntentStatus.Refused, "advertising an endpoint alone is insufficient");
        s.Peer.EffectiveModApis = new[] { M7Fixture.Effective(s.D), M7Fixture.Effective(other) };
        Assert(s.Call(key, Ex.Action.Prepare, owner: other).Status == AtomicIntentStatus.Refused, "exact registration name/schema is also required");
        s.Peer.ModApis = new[] { s.Mods[0], otherReg[0] };
        var q = s.Call(key, Ex.Action.Prepare);
        Assert(s.Call(key, Ex.Action.Status, owner: other).Status == AtomicIntentStatus.Conflict, "foreign mod cannot retrieve an open");
        Assert(s.Call(key, Ex.Action.Cancel, owner: other).Status == AtomicIntentStatus.Conflict &&
            s.Call(key, Ex.Action.Cancel).Status == AtomicIntentStatus.NoEffect, "another mod cannot cancel the owner's open");
        ulong cut = s.Db.LastOperationId;
        Assert(s.Call(key, Ex.Action.Status).Status == AtomicIntentStatus.NoEffect &&
            s.Call(key, Ex.Action.Status, owner: other).Status == AtomicIntentStatus.Conflict &&
            s.Call(key, Ex.Action.Prepare, qty: 2).Status == AtomicIntentStatus.Conflict && s.Counters() == (12u, 0u) &&
            s.Db.LastOperationId == cut && q.Status == AtomicIntentStatus.Quoted,
            "even no-effect binds original mod and exact request without showing another mod the receipt");
    }
}
