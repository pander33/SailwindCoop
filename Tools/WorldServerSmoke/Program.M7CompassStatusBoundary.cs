using System;
using SailwindCoop.WorldServer;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;
using W = SailwindCoop.Net.AtomicIntentWire;

internal static partial class Program
{
    static void RunM7CompassStatusBoundary(string root)
    {
        Test("M7 compass Status: ordinary signed host does not select or register the private reducer",
            () => M7CompassStatusNotSelected(root));
        Test("M7 compass Status: one exact authorised receipt, no action tag, ticket or rebind carry-over",
            () => M7CompassStatusExact(root));
    }

    static void M7CompassStatusNotSelected(string root)
    {
        var wire = new CapturingTransport();
        var identity = IdentityCrypto.GenerateIdentity();
        using var host = OpenM7SavedCompass(root, wire, identity, 105, out var cfg, out _, out _);
        var buyer = M7JoinSavedCompass(host, cfg, wire, identity);
        var key = M7ReadinessKey(host, buyer);
        var request = new W.Frame(W.Tag.Status, buyer.ScopedJoin.Run,
            new W.Key(new W.Scope(key.WorldId, key.WorldEpoch, key.Lineage, key.Actor), key.Sequence, key.IntentId));
        Guid route = buyer.CurrentAtomicIntentRoute();
        var original = Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version, request.K, Ex.Request(M7CompassFixture.Price));
        int beforePackets = wire.Sent.Count, beforeItems = host.Database.Items.Count;
        ulong beforeCut = host.Database.LastOperationId;
        Assert(route != Guid.Empty && original != null &&
            host.WalTx.AtomicIntents.ResolveRegisteredBoundDomain<Ex>(Ex.Domain, buyer.PlayerId, route) == null &&
            !host.TryResolveAtomicModCompassReceiptReader(buyer, route, out var unavailable) && unavailable == null &&
            !host.TryReadAtomicModCompassStatus(buyer, route, request, original, out var unselected) && unselected == null &&
            host.Database.LastOperationId == beforeCut && host.Database.Items.Count == beforeItems &&
            host.Database.Players[buyer.PlayerId].Currencies[0] == 100 && wire.Sent.Count == beforePackets,
            "a genuine signed Playing route without a registered domain cannot resolve a reader, and nothing sends or writes");
    }

    static void M7CompassStatusExact(string root)
    {
        string path = NewIntentPath(root);
        var db = M7CompassWorld(100, out var buyer, out var other);
        using var s = new M7CompassFixture(path, db, buyer, other);
        s.SetCounter(7);
        var key = s.Key();
        var scope = s.Scope;
        var k = new W.Key(scope, key.Sequence, key.IntentId);
        Guid run = s.Player.ScopedJoin.Run;
        Guid captured = s.Player.CurrentAtomicIntentRoute();
        var query = new W.Frame(W.Tag.Status, run, k);
        byte[] command = Ex.Request(M7CompassFixture.Price);
        var original = Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version, k, command);
        bool Query(W.Frame frame, Guid receiveRoute, byte[] body, out W.Frame reply)
        {
            reply = null;
            return Ex.ReceiptReaderV1.TryResolve(s.State, s.Tx, s.Sessions, s.Player, receiveRoute, out var descriptor) &&
                descriptor.TryReadStatus(frame, Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version, frame.K, body), 100, out reply);
        }

        Assert(Ex.ReceiptReaderV1.TryResolve(s.State, s.Tx, s.Sessions, s.Player, captured, out var oldReader),
            "resolve the exact already registered reducer and current receipt scope");
        Assert(ReferenceEquals(s.Tx.AtomicIntents.ResolveRegisteredBoundDomain<Ex>(Ex.Domain, buyer, captured), s.Purchase) &&
            !Ex.ReceiptReaderV1.TryResolve(new ModStateStore(db), s.Tx, s.Sessions, s.Player, captured, out var otherStore) &&
            otherStore == null && Ex.ReceiptLookupV1.Restore((ushort)(Ex.ReceiptReaderV1.Version + 1), k, command) == null &&
            Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version, new W.Key(scope, 0, k.Id), command) == null,
            "typed resolution cannot install a reducer, select a different store or accept an unsupported lookup version");

        var quote = s.Call(key, Ex.Action.Prepare);
        Assert(quote.Status == AtomicIntentStatus.Quoted, "open a real existing bounded intent");
        ulong opened = db.LastOperationId;
        var aboutToBuy = new W.Frame(W.Tag.Confirm, run, k, kind: Ex.Domain, payload: quote.Terms, handle: quote.Ticket);
        Assert(Query(query, captured, command, out var pending) && pending.Type == W.Tag.Pending &&
            pending.BodySize == 0 && pending.Handle == Guid.Empty && pending.Kind == 0 && pending.Operation == 0 &&
            !Query(new W.Frame(W.Tag.GetHead, run, new W.Key(scope, 0, Guid.NewGuid())), captured, command, out _) &&
            !Query(new W.Frame(W.Tag.Prepare, run, k, kind: Ex.Domain, payload: command), captured, command, out _) &&
            !Query(aboutToBuy, captured, command, out _) &&
            !Query(new W.Frame(W.Tag.CancelOrGetResult, run, k), captured, command, out _) &&
            db.LastOperationId == opened && s.Log.LastOperationId == opened && db.Items.Count == 0 &&
            db.Players[buyer].Currencies[0] == 100, "Status only describes the open; no ticket, terms or committed mutation");

        var paid = s.Call(key, Ex.Action.Confirm, quote: quote);
        Assert(paid.Status == AtomicIntentStatus.Applied && paid.OperationId == opened + 1 &&
            Ex.TryReceipt(paid.Result, out _), "the separate existing Confirm still has its original ticket and commits once");
        ulong paidCut = db.LastOperationId;
        Assert(Query(query, captured, command, out var received) && received.Type == W.Tag.Applied &&
            received.Operation == paid.OperationId && received.K.Equals(k) && received.BodyEquals(paid.Result) &&
            Query(query, captured, Ex.Request(M7CompassFixture.Price + 1), out var conflicting) &&
            conflicting.Type == W.Tag.Conflict && conflicting.Operation == 0 && conflicting.BodySize == 0 &&
            !Query(query, captured, new byte[] { 1 }, out _) &&
            !oldReader.TryReadStatus(query, Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version,
                new W.Key(scope, key.Sequence, Guid.NewGuid()), command), 100, out _),
            "positive receipt is from the exact selected instance and exact scoped lookup");
        byte[] edited = Ex.Request(M7CompassFixture.Price);
        var detached = Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version, k, edited);
        edited[edited.Length - 1] ^= 1;
        Assert(oldReader.TryReadStatus(query, detached, 100, out var copied) && copied.BodyEquals(paid.Result),
            "typing the recorded handle also detaches its original command bytes");

        W.Frame StatusAs(Guid world, ulong epoch, Guid lineage, Guid who, Guid claimedRun) =>
            new W.Frame(W.Tag.Status, claimedRun, new W.Key(new W.Scope(world, epoch, lineage, who), key.Sequence, key.IntentId));
        Assert(Ex.ReceiptReaderV1.TryResolve(s.State, s.Tx, s.Sessions, s.Other, s.Other.CurrentAtomicIntentRoute(), out var otherReader),
            "a different authorised player may resolve only their own exact scope");
        Assert(!Query(StatusAs(Guid.NewGuid(), scope.Epoch, scope.Lineage, buyer, run), captured, command, out _) &&
            !Query(StatusAs(scope.World, scope.Epoch + 1, scope.Lineage, buyer, run), captured, command, out _) &&
            !Query(StatusAs(scope.World, scope.Epoch, scope.Lineage, buyer, Guid.NewGuid()), captured, command, out _) &&
            !otherReader.TryReadStatus(query, original, 100, out _) &&
            Query(StatusAs(scope.World, scope.Epoch, Guid.NewGuid(), buyer, run), captured, command, out var stale) &&
            stale.Type == W.Tag.WrongLineage && stale.Cut == 0 && stale.LastClosed == 0 && stale.Operation == 0 && stale.BodySize == 0,
            "a foreign world/epoch/actor or wrong run gets no reply, stale own history only gets a zero-cut diagnostic");

        byte[] marker = db.Sidecars[DurableWorldLayout.FeatureSidecar];
        try
        {
            db.Sidecars[DurableWorldLayout.FeatureSidecar] = new byte[] { 1 };
            Assert(!oldReader.TryReadStatus(query, original, 100, out var unreadable) && unreadable == null &&
                !Query(query, captured, command, out _) && db.LastOperationId == paidCut && s.Log.LastOperationId == paidCut,
                "do not publish history from an unreadable required durability marker");
        }
        finally { db.Sidecars[DurableWorldLayout.FeatureSidecar] = marker; }

        byte[] historyPin = db.Sidecars[AtomicIntentWal.LineageKey];
        try
        {
            db.Sidecars[AtomicIntentWal.LineageKey] = Guid.NewGuid().ToByteArray();
            Assert(!oldReader.TryReadStatus(query, original, 100, out var replacedLineage) && replacedLineage == null,
                "same peer/route/run cannot reuse a reader selected on a different current lineage");
        }
        finally { db.Sidecars[AtomicIntentWal.LineageKey] = historyPin; }

        s.Tx.AtomicIntents.RevokeRoute(buyer, captured);
        Assert(s.Player.CurrentAtomicIntentRoute() == captured &&
            !Ex.ReceiptReaderV1.TryResolve(s.State, s.Tx, s.Sessions, s.Player, captured, out var revoked) && revoked == null &&
            !oldReader.TryReadStatus(query, original, 100, out _),
            "an exact current session object cannot retain or elect a reader after the writer binding was revoked");
        s.Player.ForgetAtomicIntentRoute();
        Guid nextRoute = s.Player.IssueAtomicIntentRoute();
        Assert(nextRoute != captured && s.Player.ScopedJoin.Run == run &&
            s.Tx.AtomicIntents.BindAuthenticatedRoute(buyer, nextRoute), "replace the authenticated route without changing the run");
        var effective = s.Player.EffectiveModApis;
        s.Player.EffectiveModApis = Array.Empty<SailwindCoop.Net.NegotiatedModApiEntry>();
        Assert(!Query(query, nextRoute, command, out _), "permission is re-elected, not inferred from the receipt");
        s.Player.EffectiveModApis = effective;
        Assert(!oldReader.TryReadStatus(query, original, 100, out var staleReader) && staleReader == null &&
            !Query(query, captured, command, out var staleReceive) && staleReceive == null &&
            Query(query, nextRoute, command, out var again) && again.Type == W.Tag.Applied &&
            again.Operation == paid.OperationId && again.BodyEquals(paid.Result) &&
            db.LastOperationId == paidCut && s.Log.LastOperationId == paidCut &&
            db.Items.Count == 1 && db.Players[buyer].Currencies[0] == 100 - M7CompassFixture.Price &&
            s.Counter(out uint countRevision) == 8 && Ex.TryReceipt(paid.Result, out var applied) &&
            applied.Native.ItemId != 0 && countRevision == applied.ModRevision,
            "fresh route can recover the same history; the previous route, state and economic operation cannot follow it");
    }

    static W.Frame RequireM7CompassStatus(M7CompassFixture s, W.Frame request, byte[] command)
    {
        Assert(Ex.ReceiptReaderV1.TryResolve(s.State, s.Tx, s.Sessions, s.Player, s.Player.CurrentAtomicIntentRoute(),
            out var descriptor), "resolve the same exact registered receipt reader on the recovered writer");
        var saved = Ex.ReceiptLookupV1.Restore(Ex.ReceiptReaderV1.Version, request.K, command);
        Assert(descriptor.TryReadStatus(request, saved, 100, out var reply), "use only the existing exact Status boundary");
        Assert(W.TryDecode(W.Encode(reply), request: false, out var parsed), "the existing bounded status response grammar");
        return parsed;
    }
}
