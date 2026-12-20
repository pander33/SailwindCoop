using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using W = SailwindCoop.Net.AtomicIntentWire;

internal static partial class Program
{
    // Private headless loopback: the receiving side can see only decoded bytes and the
    // admitted peer. No live message ID, dispatcher, public fanout or gameplay flag.
    private static void TestAtomicCompassWire104(string root) => WithCompassHost104(root, (host, join, catalog, row, anchor) =>
    {
        var peer = join(61);
        var db = host.Database;
        var actor = peer.PlayerId;
        var world = Guid.Parse(db.WorldId);
        var scope = new W.Scope(world, db.WorldEpoch, AtomicIntentWal.ReadLineage(db), actor);
        var run = peer.ScopedJoin.Run;
        host.ResolveQualifiedNativeShelfOffer = (buyer, site) => buyer == actor && site == row.Site
            ? row.Resolve(anchor, db.Players[buyer].Reputation[row.Currency], .22f) : null;
        int balance = db.Players[actor].Currencies[row.Currency];
        var originalIds = new HashSet<uint>(db.Items.Keys);
        var initialStock = NativeShelfCheckoutWal.ReadStock(db, row.Site);
        Assert(balance == 100 && initialStock.Revision == 0, "fresh private wallet and unsold shelf");
        long logical = 1000, utc = 5000;

        byte[] Dispatch(byte[] datagram)
        {
            Assert(W.TryDecode(datagram, true, out var req), "server decodes private request bytes");
            var recipient = new W.Scope(Guid.Parse(db.WorldId), db.WorldEpoch, AtomicIntentWal.ReadLineage(db), peer.PlayerId);
            var activeRun = peer.ScopedJoin.Run;
            var route = peer.CurrentAtomicIntentRoute();
            Assert(peer.Stage == PeerJoinStage.Playing && route != Guid.Empty && activeRun == req.Run && recipient.Equals(req.K.Stream),
                "request is for the currently admitted buyer");
            var key = new AtomicIntentKey(recipient.World, recipient.Epoch, recipient.Lineage, recipient.Actor, req.K.Sequence, req.K.Id);
            var bubble = peer.Routing.BubbleId; var epoch = peer.Routing.BubbleEpoch;
            ++logical; ++utc;
            var outcome = req.Type switch
            {
                W.Tag.Prepare when req.Kind == AtomicCompassShelf104.Kind =>
                    host.PrepareAtomicCompassShelf(peer, key, bubble, epoch, req.CopyBody(), catalog, logical, utc),
                W.Tag.Confirm when req.Kind == AtomicCompassShelf104.Kind =>
                    host.ConfirmAtomicCompassShelf(peer, key, req.Handle, bubble, epoch, req.CopyBody(), catalog, logical, utc),
                W.Tag.Status => host.WalTx.AtomicIntents.GetStatus(peer.PlayerId, key, route, logical),
                W.Tag.CancelOrGetResult => host.WalTx.AtomicIntents.CancelOrGetResult(peer.PlayerId, key, route, utc),
                _ => throw new InvalidOperationException("Unexpected smoke operation.")
            };
            Assert(AtomicIntentWireAdapter.TryMap(activeRun, route, peer.CurrentAtomicIntentRoute(), recipient, req, outcome, out var result),
                "real shelf result maps to this private request");
            return W.Encode(result);
        }
        W.Frame Read(byte[] data, W.Key expected)
        {
            Assert(W.TryDecode(data, false, out var received) && received.K.Equals(expected) && received.Run == run,
                "client decodes reply for its intent and server run");
            return received;
        }
        W.Frame Ask(W.Tag tag, W.Key k) => Read(Dispatch(W.Encode(new W.Frame(tag, run, k))), k);
        W.Key Key(ulong seq) => new W.Key(scope, seq, Guid.NewGuid());
        W.Frame Quote(W.Key k)
        {
            var req = new W.Frame(W.Tag.Prepare, run, k, kind: AtomicCompassShelf104.Kind, payload: AtomicCompassShelf104.Request(row.Site));
            var quoted = Read(Dispatch(W.Encode(req)), k);
            Assert(quoted.Type == W.Tag.Quoted && quoted.Handle != Guid.Empty && quoted.Kind == req.Kind &&
                quoted.LifetimeMs > 0 && quoted.Cut == db.LastOperationId, "real Prepare returns a private live quote");
            var terms = AtomicCompassShelf104.Terms.Read(quoted.CopyBody());
            Assert(terms.Pin == catalog.Manifest.Pin && terms.CatalogRevision == catalog.Manifest.Revision &&
                terms.Offer.Site == row.Site && terms.Offer.Prefab == row.Prefab && terms.Offer.Debit == 26 && terms.Balance == balance,
                "quoted bytes pin the installed catalogue and the actual buyer/compass price");
            return quoted;
        }
        byte[] ConfirmBytes(W.Frame quote) => W.Encode(new W.Frame(W.Tag.Confirm, run, quote.K,
            kind: quote.Kind, payload: quote.CopyBody(), handle: quote.Handle));
        void NothingBought()
        {
            Assert(db.Players[actor].Currencies[row.Currency] == balance && originalIds.SetEquals(db.Items.Keys) &&
                NativeShelfCheckoutWal.ReadStock(db, row.Site).Revision == initialStock.Revision, "no debit, new item or stock consumption");
        }

        // A close after the shop shuts must be final NoEffect even though nothing else advanced the cut.
        var staleKey = Key(1); var staleQuote = Quote(staleKey);
        db.TimeOfDay = 22f;
        Assert(db.LastOperationId == staleQuote.Cut, "closing hour alone does not write the WAL");
        var stale = Read(Dispatch(ConfirmBytes(staleQuote)), staleKey);
        Assert(stale.Type == W.Tag.NoEffect && stale.Reason == (ushort)AtomicNoEffect.Requote &&
            stale.Operation == staleQuote.Cut + 1 && Ask(W.Tag.Status, staleKey).Operation == stale.Operation,
            "stale wire consent closes with a recoverable no-effect result");
        NothingBought();
        db.TimeOfDay = 12f;

        var cancelKey = Key(2); var declined = Quote(cancelKey);
        var cancel = Ask(W.Tag.CancelOrGetResult, cancelKey);
        var late = Read(Dispatch(ConfirmBytes(declined)), cancelKey);
        Assert(cancel.Type == W.Tag.NoEffect && cancel.Reason == (ushort)AtomicNoEffect.Cancelled &&
            late.Type == cancel.Type && late.Reason == cancel.Reason && late.Operation == cancel.Operation &&
            db.LastOperationId == cancel.Operation, "a late Confirm cannot turn a cancelled wire quote into a sale");
        NothingBought();

        var paidKey = Key(3); var quote = Quote(paidKey); var consent = ConfirmBytes(quote);
        var pending = Ask(W.Tag.Status, paidKey);
        Assert(pending.Type == W.Tag.Pending && pending.Handle == Guid.Empty && pending.BodySize == 0 &&
            pending.Operation == 0 && db.LastOperationId == quote.Cut, "Status grants neither a ticket nor an effect");
        NothingBought();
        byte[] undelivered = Dispatch(consent); // Server sent it, client deliberately never receives it.
        ulong saleCut = db.LastOperationId;
        Assert(saleCut == quote.Cut + 1, "one durable close after the open");
        var oldRoute = peer.CurrentAtomicIntentRoute();
        host.OnPeerDisconnected(peer.SessionId, "missed receipt");
        peer = join(62);
        Assert(peer.PlayerId == actor && peer.ScopedJoin.Run == run && peer.CurrentAtomicIntentRoute() != oldRoute,
            "same buyer, newly authenticated route");
        host.ResolveQualifiedNativeShelfOffer = (buyer, site) => throw new Exception("closed receipt must not enter the market again");
        ulong afterReadmission = db.LastOperationId;
        var recovered = Ask(W.Tag.Status, paidKey); // No original response or quote is needed to recover the result.
        Assert(recovered.Type == W.Tag.Applied && recovered.Operation == saleCut && recovered.LastClosed == paidKey.Sequence &&
            recovered.Handle == Guid.Empty, "Status recovers the paid outcome on the new route");
        Assert(NativeShelfCheckoutWire.TryProjection(recovered.CopyBody(), out var receipt), "paid outcome contains the compass projection");
        Assert(receipt.Site == row.Site && receipt.PrefabIndex == row.Prefab && receipt.Currency == row.Currency &&
            receipt.Debit == 26 && receipt.Balance == balance - 26 && receipt.Revision == initialStock.Revision + 1 &&
            !originalIds.Contains(receipt.ItemId), "receipt identifies the elected payer result, one specific grant and one stock revision");
        foreach (var other in new[] { Read(undelivered, paidKey), Read(Dispatch(consent), paidKey), Ask(W.Tag.CancelOrGetResult, paidKey) })
            Assert(other.Type == recovered.Type && other.Operation == recovered.Operation && other.LastClosed == recovered.LastClosed &&
                other.BodyEquals(recovered.CopyBody()), "lost response, retried Confirm and Cancel all describe the exact same receipt");
        var stock = NativeShelfCheckoutWal.ReadStock(db, row.Site);
        Assert(db.LastOperationId == afterReadmission && db.Players[actor].Currencies[row.Currency] == receipt.Balance &&
            stock.Revision == receipt.Revision && stock.ReadyUtcMs == receipt.RestockUnixMs && db.Items.Count == originalIds.Count + 1 &&
            db.Items.TryGetValue(receipt.ItemId, out var item) && item.OwnerPlayerId == actor && item.PrefabIndex == receipt.PrefabIndex &&
            item.Placement == ItemPlacementKind.WorldShore && item.LocalPos.Equals(anchor),
            "recovery and retries wrote nothing: one buyer debit, one stock update, one owned compass at the shelf");
    });
}
