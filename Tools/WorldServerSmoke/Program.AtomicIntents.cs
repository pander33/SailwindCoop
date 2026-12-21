using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunAtomicIntentTests(string root)
    {
        RunM7ModOperation(root);
        RunAtomicWireBridgeTests(root);
        RunAtomicBoundMissionTests(root);
        Test("Paid intent: one Open per admitted actor, immutable quote, no ticket renewal", () => AtomicOpen(root));
        Test("Paid intent: exact Confirm and terminal receipt before planning; immutable debit", () => AtomicConfirm(root));
        Test("Paid intent: explicit cancel, competing keys, lost Prepare, archive watermark", () => AtomicCancel(root));
        Test("Paid intent: Cancel/Confirm race serializes to one economic outcome", () => AtomicRace(root));
        Test("Paid intent: actual checkpoint and WAL restart never restore live tickets or synthesize success", () => AtomicRestart(root));
        Test("Paid intent: malformed required facts, wrong layout/lineage, unpublished profile", () => AtomicFences(root));
        Test("Paid intent: failed in-memory application blocks status until private WAL recovery", () => AtomicPartialApply(root));
        Test("Paid intent: bounded storage, exhausted revision, no zero-length paid offers, sealed candidate cut", () => AtomicLimits(root));
        Test("Paid intent: fresh next Prepare lazily retires only an exact non-executable predecessor", () => AtomicRetirement(root));
        RunAtomicHistoricalRestoreCase(root);
    }

    static partial void RunAtomicHistoricalRestoreCase(string root);

    private sealed class IntentFixtureDomain : IAtomicDomainReducer
    {
        public ushort Kind => 37; // fixture-only; registered before first request, never registered in production
        internal bool FailApply;
        public void ValidateOpen(AtomicIntentKey key, byte[] request, byte[] terms)
        {
            if (request.Length != 1 || request[0] != 4 || terms.Length != 1 || terms[0] == 0)
                throw new InvalidDataException("Incomplete fixture offer.");
        }
        public void Validate(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request,
            byte[] terms, byte[] facts, byte[] result)
        {
            if (request.Length != 1 || request[0] != 4 || terms.Length != 1 || terms[0] <= 0 ||
                facts.Length != 2 || result.Length != 1 || result[0] != terms[0] ||
                facts[0] - terms[0] != facts[1] || db.Players[key.Actor].Currencies[0] != facts[0] || op == 0 || utc <= 0)
                throw new InvalidDataException("Invalid fixture purchase.");
        }
        public void Apply(WorldDatabase db, AtomicIntentKey key, ulong op, long utc, byte[] request,
            byte[] terms, byte[] facts, byte[] result)
        {
            db.Players[key.Actor].Currencies[0] = facts[1];
            if (FailApply) throw new InvalidOperationException("fixture post-debit failure");
        }
    }

    private sealed class IntentFixture : IDisposable
    {
        internal readonly string Path;
        internal readonly WorldDatabase Db;
        internal readonly Guid Actor, World, Lineage;
        internal Guid Route = Guid.NewGuid();
        internal readonly WalJournal Log;
        internal readonly WalTransactionService Tx;
        internal readonly ReceiptCache Receipts = new ReceiptCache();
        internal readonly IntentFixtureDomain Domain = new IntentFixtureDomain();
        internal AtomicIntentWal Core => Tx.AtomicIntents;
        internal static readonly DurableWorldFeatures Features = DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.ScopedAuthorityV1;
        internal IntentFixture(string path, WorldDatabase db = null, Guid actor = default)
        {
            Path = path;
            Directory.CreateDirectory(path);
            Actor = actor == Guid.Empty ? Guid.NewGuid() : actor;
            Db = db ?? WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
            if (db == null)
            {
                Db.InitializeDurableCommandWorld(Features);
                Db.GetOrCreatePlayer(Actor, "QA", "").Currencies[0] = 100;
            }
            World = Guid.Parse(Db.WorldId); Lineage = AtomicIntentWal.ReadLineage(Db);
            Log = new WalJournal(path);
            Log.OpenAndScan(Db.LastOperationId, out var replay);
            Log.BindDurableCommandGate(() => true, () => Db.RequiredDurableFeatures);
            Tx = WalTransactionService.CreateReplayRouter(Db, Log, Receipts, null, null, false, Domain);
            Tx.ReplayAll(replay);
            Tx.RestoreCoveredLegacyReceipts(replay, Db.LastOperationId);
            Assert(Core.BindAuthenticatedRoute(Actor, Route), "fixture authoritatively grants active route");
        }
        internal void Reconnect()
        {
            Core.RevokeRoute(Actor, Route);
            Route = Guid.NewGuid();
            Assert(Core.BindAuthenticatedRoute(Actor, Route), "new active route grant");
        }
        internal AtomicIntentKey K(ulong seq, Guid id = default) =>
            new AtomicIntentKey(World, Db.WorldEpoch, Lineage, Actor, seq, id == Guid.Empty ? Guid.NewGuid() : id);
        internal AtomicIntentReply Open(AtomicIntentKey k, long now = 100) => Core.Prepare(Actor, k, Route, now, 5000, 1000, 37,
            new byte[] { 4 }, Db.LastOperationId, new byte[] { 7 });
        internal AtomicIntentReply Confirm(AtomicIntentKey k, Guid ticket, long now = 200) =>
            Core.Confirm(Actor, k, Route, ticket, new byte[] { 7 }, now, 5100,
                Db.LastOperationId, new AtomicCommitPlan(new byte[] { 100, 93 }, new byte[] { 7 }));
        internal AtomicIntentReply Status(AtomicIntentKey k) => Core.GetStatus(Actor, k, Route, 200);
        public void Dispose() => Log.Dispose();
    }

    private static string NewIntentPath(string root) => Path.Combine(root, "intent-" + Guid.NewGuid().ToString("N"));
    private static void AtomicOpen(string root)
    {
        using var s = new IntentFixture(NewIntentPath(root));
        var k = s.K(1); var q = s.Open(k);
        Assert(q.Status == AtomicIntentStatus.Quoted && q.Cut == 1 && q.Ticket != Guid.Empty && q.RemainingMs == 1000 &&
            s.Db.Players[s.Actor].Currencies[0] == 100, "Prepare writes control only");
        q.Terms[0] = 99; q.Request[0] = 99;
        var dup = s.Core.Prepare(s.Actor, k, s.Route, 110, 5123, 3000, 37, new byte[] { 4 },
            0, null); // lookup before stale candidate input
        Assert(dup.Ticket == q.Ticket && dup.RemainingMs == 990 && dup.Terms[0] == 7 && dup.Request[0] == 4 && s.Log.LastOperationId == 1,
            "detached response; exact duplicate neither renews nor recomputes");
        var wrong = s.Core.Prepare(s.Actor, k, s.Route, 111, 5124, 1000, 37, new byte[] { 5 }, 0, null);
        var head = s.Core.GetHead(s.Actor, s.K(0), s.Route);
        Assert(wrong.Status == AtomicIntentStatus.Conflict && s.Open(s.K(1)).Status == AtomicIntentStatus.Conflict &&
            s.Open(s.K(2)).Status == AtomicIntentStatus.Conflict && head.Status == AtomicIntentStatus.Head &&
            head.Key.Equals(k) && head.OperationId == 1 && head.Ticket == Guid.Empty &&
            s.Status(k).Ticket == Guid.Empty, "conflict and read-only recovery cannot issue a ticket");
        var oldRoute = s.Route; s.Reconnect();
        Assert(s.Core.GetStatus(s.Actor, k, oldRoute, 201).Status == AtomicIntentStatus.Refused, "stale route cannot query the private stream");
        Assert(s.Status(k).Status == AtomicIntentStatus.PendingNoLiveTicket &&
            s.Open(k).Status == AtomicIntentStatus.PendingNoLiveTicket && s.Log.LastOperationId == 1, "rejoin cannot renew");
    }
    private static void AtomicConfirm(string root)
    {
        using var s = new IntentFixture(NewIntentPath(root)); var k = s.K(1); var q = s.Open(k);
        AtomicCommitPlan malformed = new AtomicCommitPlan(null, null);
        Assert(s.Core.Confirm(s.Actor, k, s.Route, q.Ticket, new byte[] { 8 }, 200, 5200, 0, malformed).Status == AtomicIntentStatus.Refused &&
            s.Core.Confirm(s.Actor, k, Guid.NewGuid(), q.Ticket, q.Terms, 200, 5200, 0, malformed).Status == AtomicIntentStatus.Refused &&
            s.Core.Confirm(s.Actor, k, s.Route, Guid.NewGuid(), q.Terms, 200, 5200, 0, malformed).Status == AtomicIntentStatus.Refused &&
            s.Status(k).Status == AtomicIntentStatus.Pending && s.Log.LastOperationId == 1, "wrong-route/token/terms do not close Open");
        var done = s.Confirm(k, q.Ticket); done.Result[0] = 99;
        var dedup = s.Core.Confirm(s.Actor, k, s.Route, Guid.Empty, null, 800, 5600, 0, malformed);
        var cancel = s.Core.CancelOrGetResult(s.Actor, k, s.Route, 5700);
        Assert(done.Status == AtomicIntentStatus.Applied && dedup.Result[0] == 7 && cancel.Status == AtomicIntentStatus.Applied &&
            dedup.OperationId == 2 && cancel.Cut == 2 && s.Db.Players[s.Actor].Currencies[0] == 93, "exact terminal wins without undo/replay");
        var second = s.K(2); var re = s.Open(second);
        Assert(s.Core.Confirm(s.Actor, second, s.Route, re.Ticket, re.Terms, 200, 5300, s.Db.LastOperationId, null).Reason == AtomicNoEffect.Requote &&
            s.Db.Players[s.Actor].Currencies[0] == 93, "stale dependency closes without repricing");
        var third = s.K(3); var expired = s.Open(third);
        Assert(s.Confirm(third, expired.Ticket, 1100).Reason == AtomicNoEffect.Expired && s.Log.LastOperationId == 6, "exact expiry closes without charge");
    }
    private static void AtomicCancel(string root)
    {
        using var s = new IntentFixture(NewIntentPath(root)); var k = s.K(1);
        Assert(s.Status(k).Status == AtomicIntentStatus.NotOpenAtCut && s.Log.LastOperationId == 0, "NotOpen is read-only");
        var c = s.Core.CancelOrGetResult(s.Actor, k, s.Route, 6000);
        Assert(c.Reason == AtomicNoEffect.Cancelled && c.OperationId == 1 && c.LastClosed == 1 &&
            s.Open(k).Status == AtomicIntentStatus.NoEffect && s.Open(s.K(1)).Status == AtomicIntentStatus.Conflict, "cancel before lost prepare binds K");
        var next = s.K(2); s.Open(next);
        Assert(s.Core.CancelOrGetResult(s.Actor, s.K(2), s.Route, 6100).Status == AtomicIntentStatus.Conflict && s.Log.LastOperationId == 2,
            "cannot cancel competing open");
        Assert(s.Core.CancelOrGetResult(s.Actor, next, s.Route, 6200).Reason == AtomicNoEffect.Cancelled &&
            s.Status(k).Status == AtomicIntentStatus.Archived && s.Status(k).Result.Length == 0 && s.Log.LastOperationId == 3,
            "older than bounded terminal detail is Archived, never inferred paid/unpaid");
    }
    private static void AtomicRace(string root)
    {
        using var s = new IntentFixture(NewIntentPath(root)); var k = s.K(1); var q = s.Open(k);
        AtomicIntentReply a = null, b = null;
        Parallel.Invoke(() => a = s.Confirm(k, q.Ticket), () => b = s.Core.CancelOrGetResult(s.Actor, k, s.Route, 7010));
        Assert(a.Status == b.Status && a.OperationId == b.OperationId && s.Log.LastOperationId == 2 &&
            ((a.Status == AtomicIntentStatus.Applied && s.Db.Players[s.Actor].Currencies[0] == 93) ||
             (a.Status == AtomicIntentStatus.NoEffect && s.Db.Players[s.Actor].Currencies[0] == 100)), "one writer decides race");
    }
    private static void AtomicRestart(string root)
    {
        string path = NewIntentPath(root); Guid actor; AtomicIntentKey k, next; Guid oldTicket;
        using (var cp = new CheckpointWriter(path))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(IntentFixture.Features); cp.EnsureTemplate();
            using var s = new IntentFixture(path);
            actor = s.Actor; k = s.K(1); next = s.K(2); var first = s.Open(k);
            s.Confirm(k, first.Ticket); oldTicket = s.Open(next).Ticket;
            cp.WriteAdminBaseline(s.Db.CloneSnapshot(), s.Receipts.Snapshot());
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out var saved, out var savedReceipts, out _) &&
            savedReceipts.Count == 0 && saved.LastOperationId == 3 && saved.Players[actor].Currencies[0] == 93, "real generation includes debit and row");
        using (var s = new IntentFixture(path, saved, actor))
        {
            var pending = s.Status(next);
            Assert(s.Status(k).Status == AtomicIntentStatus.Applied && pending.Status == AtomicIntentStatus.PendingNoLiveTicket &&
                pending.Ticket == Guid.Empty && s.Open(next).Ticket == Guid.Empty &&
                s.Confirm(next, oldTicket).Status != AtomicIntentStatus.Applied, "Open survives actual checkpoint, ticket does not");
            Assert(s.Core.CancelOrGetResult(actor, next, s.Route, 9999).Status == AtomicIntentStatus.NoEffect, "actor explicitly resolves stale Open");
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(path, out saved, out _, out _), "same pre-cancel generation for replay");
        using (var s = new IntentFixture(path, saved, actor))
            Assert(s.Status(next).Reason == AtomicNoEffect.Cancelled && s.Status(k).Status == AtomicIntentStatus.Archived &&
                s.Receipts.Snapshot().Count == 0 && s.Log.LastOperationId == 4 && s.Db.Players[actor].Currencies[0] == 93, "typed replay without generic Applied receipt");
    }
    private static void AtomicFences(string root)
    {
        using var s = new IntentFixture(NewIntentPath(root)); var k = s.K(1);
        var foreign = new AtomicIntentKey(k.WorldId, k.WorldEpoch, Guid.NewGuid(), k.Actor, 1, k.IntentId);
        Assert(s.Core.CancelOrGetResult(s.Actor, foreign, s.Route, 5000).Status == AtomicIntentStatus.WrongLineage &&
            s.Core.CancelOrGetResult(Guid.NewGuid(), k, s.Route, 5000).Status == AtomicIntentStatus.Refused && s.Log.LastOperationId == 0,
            "wrong authenticated actor or lineage cannot inspect or bind the stream");
        Assert(WalJournal.RequiredFeatureFor(WalOpKind.AtomicIntentV1) == DurableWorldFeatures.AtomicIntentV1 &&
            DurableWorldLayout.Decode(DurableWorldLayout.Encode(IntentFixture.Features)) == IntentFixture.Features, "stamp controls replay eligibility");
        bool bad = false;
        try { s.Tx.ReplayOne(new WalRecord { OpKind = (ushort)WalOpKind.AtomicIntentV1, OperationId = 1, PlayerId = s.Actor,
            ClientRequestGuid = k.IntentId, UtcMs = 1000, Facts = new byte[] { 255 } }); } catch (InvalidDataException) { bad = true; }
        Assert(bad && s.Db.LastOperationId == 0 && s.Receipts.Snapshot().Count == 0, "unsupported required fact schema has no cut or receipt");
        bad = false;
        try { s.Tx.ReplayOne(new WalRecord { OpKind = 65000, OperationId = 1 }); } catch (InvalidDataException) { bad = true; }
        Assert(bad && s.Db.LastOperationId == 0, "unknown new-world operation cannot be skipped as an optional extension");
        var held = s.Open(k);
        bad = false;
        try { WalTransactionService.CreateStandardReplayRouter(s.Db.CloneSnapshot(), null, new ReceiptCache(), null, null, true); }
        catch (InvalidDataException) { bad = true; }
        Assert(bad, "even a checkpoint-covered Open needs its installed schema before startup");
        s.Db.Players.Remove(s.Actor);
        Assert(s.Status(k).Status == AtomicIntentStatus.Refused, "query never recreates a deleted actor");
        s.Db.GetOrCreatePlayer(s.Actor, "Rejoined", "");
        Assert(s.Status(k).Status == AtomicIntentStatus.Refused, "replacement profile needs a fresh authenticated bind");
        s.Reconnect();
        Assert(s.Status(k).Status == AtomicIntentStatus.PendingNoLiveTicket && s.Confirm(k, held.Ticket).Status == AtomicIntentStatus.Refused &&
            s.Core.CancelOrGetResult(s.Actor, k, s.Route, 5555).Reason == AtomicNoEffect.Cancelled, "profile replacement preserves identity fence but revokes exact older live ticket");
        bad = false; var body = s.Db.CloneSnapshot(); body.Sidecars.Remove(AtomicIntentWal.LineageKey);
        try { WalTransactionService.CreateStandardReplayRouter(body, null, new ReceiptCache(), null, null, true); } catch (InvalidDataException) { bad = true; }
        Assert(bad, "missing required lineage is not regenerated on startup");
        var normal = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        normal.InitializeDurableCommandWorld(DurableWorldFeatures.ScopedAuthorityV1);
        Assert(!normal.Sidecars.ContainsKey(AtomicIntentWal.LineageKey) && (normal.RequiredDurableFeatures & DurableWorldFeatures.AtomicIntentV1) == 0,
            "ordinary existing format is unchanged");
        bad = false;
        try { normal.InitializeDurableCommandWorld(IntentFixture.Features); } catch (InvalidDataException) { bad = true; }
        Assert(bad && normal.RequiredDurableFeatures == DurableWorldFeatures.ScopedAuthorityV1 && !normal.Sidecars.ContainsKey(AtomicIntentWal.LineageKey),
            "even generation zero of an already-stamped non-atomic world is not auto-activated or mutated");
        bad = false;
        try { s.Db.InitializeDurableCommandWorld(DurableWorldFeatures.ScopedAuthorityV1); } catch (InvalidDataException) { bad = true; }
        Assert(bad && s.Db.RequiredDurableFeatures == IntentFixture.Features && AtomicIntentWal.ReadLineage(s.Db) == s.Lineage,
            "existing atomic world cannot be relabeled as an older layout");
    }
    private static void AtomicRetirement(string root)
    {
        string path = NewIntentPath(root);
        Guid actor, original; WorldDatabase start;
        AtomicIntentKey old, next;
        using (var s = new IntentFixture(path))
        {
            actor = s.Actor; start = s.Db.CloneSnapshot(); old = s.K(1); next = s.K(2); original = s.Open(old).Ticket;
            var wrongRoute = s.Core.Prepare(s.Actor, next, Guid.NewGuid(), 200, 6000, 1000, 37,
                new byte[] { 4 }, s.Db.LastOperationId, new byte[] { 7 });
            Assert(wrongRoute.Status == AtomicIntentStatus.Refused && s.Status(old).Status == AtomicIntentStatus.Pending &&
                s.Log.LastOperationId == 1, "an alternate route does not revoke a living lease");
        }
        using (var s = new IntentFixture(path, start, actor))
        {
            Assert(s.Status(old).Status == AtomicIntentStatus.PendingNoLiveTicket && s.Log.LastOperationId == 1,
                "on startup inspection is not itself a write");
            var stale = s.Core.Prepare(s.Actor, next, s.Route, 300, 7000, 1000, 37, new byte[] { 4 }, 0, new byte[] { 7 });
            Assert(stale.Status == AtomicIntentStatus.Conflict && s.Log.LastOperationId == 1, "old external cut cannot initiate recovery");
            var retired = s.Open(next);
            Assert(retired.Status == AtomicIntentStatus.NotOpenAtCut && retired.LastClosed == 1 && retired.Cut == 2 &&
                s.Status(old).Reason == AtomicNoEffect.Requote && s.Confirm(old, original).Status == AtomicIntentStatus.NoEffect &&
                s.Db.Players[actor].Currencies[0] == 100, "only exact old orphan is closed, no new purchase or refund");
            var quoted = s.Open(next);
            Assert(quoted.Status == AtomicIntentStatus.Quoted && quoted.Cut == 3, "new quote needs a new prepare on the new cut");
            var third = s.K(3);
            var expired = s.Open(third, 1100);
            Assert(expired.Status == AtomicIntentStatus.NotOpenAtCut && expired.LastClosed == 2 &&
                s.Status(next).Reason == AtomicNoEffect.Expired && s.Log.LastOperationId == 4, "expired live ticket is retired exactly once");
        }
    }

    private static void AtomicLimits(string root)
    {
        using var s = new IntentFixture(NewIntentPath(root)); var k = s.K(1);
        var empty = s.Core.Prepare(s.Actor, k, s.Route, 100, 5000, 1000, 37, Array.Empty<byte>(), 0, Array.Empty<byte>());
        Assert(empty.Status == AtomicIntentStatus.Refused && s.Db.LastOperationId == 0, "empty normalized request/terms cannot open");
        var malformed = s.Core.Prepare(s.Actor, k, s.Route, 100, 5000, 1000, 37, new byte[] { 200 }, 0, new byte[] { 7 });
        Assert(malformed.Status == AtomicIntentStatus.Refused && s.Db.LastOperationId == 0 && s.Log.RecoveryFailure == WalRecoveryFailure.None,
            "unknown normalized offer refused before any write, without poisoning the current world");
        while (s.Db.Sidecars.Count < WorldDatabase.MaxInlineSidecarEntries) s.Db.Sidecars.Add("limit-" + s.Db.Sidecars.Count, Array.Empty<byte>());
        Assert(s.Open(k).Status == AtomicIntentStatus.Unavailable && s.Core.CancelOrGetResult(s.Actor, k, s.Route, 6000).Status == AtomicIntentStatus.Unavailable &&
            s.Log.LastOperationId == 0 && s.Db.Sidecars.Count == WorldDatabase.MaxInlineSidecarEntries, "new row never exceeds checkpoint capacity");
        s.Db.Sidecars.Remove("limit-" + (WorldDatabase.MaxInlineSidecarEntries - 1));
        uint saved = s.Db.DomainRevision; s.Db.DomainRevision = uint.MaxValue;
        Assert(s.Open(k).Status == AtomicIntentStatus.Unavailable && s.Log.LastOperationId == 0, "revision overflow refused before WAL");
        s.Db.DomainRevision = saved;
        var q = s.Open(k); var stale = s.Core.Confirm(s.Actor, k, s.Route, q.Ticket, q.Terms, 200, 5100, 0, null);
        Assert(stale.Status == AtomicIntentStatus.Pending && s.Log.LastOperationId == 1 && s.Db.Players[s.Actor].Currencies[0] == 100,
            "stale candidate cannot close living quote, including false requote");
        Assert(s.Confirm(k, q.Ticket).Status == AtomicIntentStatus.Applied && s.Db.Sidecars.Count == WorldDatabase.MaxInlineSidecarEntries,
            "existing actor update fits a full checkpoint and fresh cut commits");
    }
    private static void AtomicPartialApply(string root)
    {
        string path = NewIntentPath(root); WorldDatabase baseline; Guid actor; AtomicIntentKey k;
        using (var s = new IntentFixture(path))
        {
            baseline = s.Db.CloneSnapshot(); actor = s.Actor; k = s.K(1);
            var q = s.Open(k); s.Domain.FailApply = true; bool failed = false;
            try { s.Confirm(k, q.Ticket); } catch (WalRecoveryRequiredException) { failed = true; }
            Assert(failed && s.Status(k).Status == AtomicIntentStatus.Unavailable && s.Core.CancelOrGetResult(actor, k, s.Route, 7000).Status ==
                AtomicIntentStatus.Unavailable, "failed post-flush apply cannot serve partial status or cancel");
        }
        using (var s = new IntentFixture(path, baseline, actor))
            Assert(s.Db.Players[actor].Currencies[0] == 93 && s.Status(k).Status == AtomicIntentStatus.Applied &&
                s.Status(k).OperationId == 2 && s.Receipts.Snapshot().Count == 0, "fresh verified candidate applies persisted facts once");
    }
}
