using System;
using SailwindCoop.Net;
using W = SailwindCoop.Net.AtomicIntentWire;
using M7 = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Staged host adapter, not a network route. The AOI dispatcher must
        // negotiate capabilities before calling on the existing host event loop.
        // Never expose a detached success plan: range/time/lease can change
        // without changing the durable cut. Observe and commit in one turn.
        private bool TryGetAtomicShelfRoute(WorldClientSession session, AtomicIntentKey key, out Guid route)
        {
            if (TryGetStagedAtomicIntentRoute(session, key, out route) && !NativeShelfCheckoutWal.IsEnabled(Database))
                return true;
            route = Guid.Empty;
            return false;
        }

        // No domain is supplied by the dispatcher or manufactured here. A caller must
        // have separately negotiated this private feature and captured the receive route.
        internal bool TryResolveAtomicModCompassReceiptReader(WorldClientSession buyer, Guid receivedRoute,
            out M7.ReceiptReaderV1 reader)
        {
            reader = null;
            return RequiresScopedAuthorityV1 &&
                M7.ReceiptReaderV1.TryResolve(ModApi, WalTx, Sessions, buyer, receivedRoute, out reader);
        }

        internal bool TryReadAtomicModCompassStatus(WorldClientSession buyer, Guid receivedRoute,
            W.Frame status, M7.ReceiptLookupV1 original, out W.Frame reply)
        {
            reply = null;
            return TryResolveAtomicModCompassReceiptReader(buyer, receivedRoute, out var reader) &&
                reader.TryReadStatus(status, original, CurrentLogicMs(), out reply);
        }

        private static AtomicIntentReply ShelfReply(AtomicIntentReply reply) =>
            reply.Kind == 0 || reply.Kind == AtomicCompassShelf104.Kind ? reply :
                new AtomicIntentReply { Status = AtomicIntentStatus.Conflict, Key = reply.Key, Cut = reply.Cut, LastClosed = reply.LastClosed };

        private NativeShelfOffer ResolveScopedAtomicShelf(WorldClientSession session, AtomicIntentKey key,
            uint bubble, uint bubbleEpoch, byte[] request)
        {
            if (!AtomicCompassShelf104.TryRequest(request, out var site) ||
                PluginHost.HasUnqualifiedAtomicTradeValidator || !TryQualifiedNativeShelf(session, site, out var offer)) return null;
            var scoped = new NativeShelfCheckoutWire.Intent(key.IntentId, site, bubble, bubbleEpoch, 0);
            return CanActAtNativeShelf(session, scoped, offer) ? offer : null;
        }

        internal AtomicIntentReply PrepareAtomicCompassShelf(WorldClientSession session, AtomicIntentKey key,
            uint bubble, uint bubbleEpoch, byte[] request, AtomicInstalledCatalogV1 installed, long logicMs, long utcMs)
        {
            lock (Economy.TxSyncRoot)
            {
                if (!TryGetAtomicShelfRoute(session, key, out var route))
                    return new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                var writer = WalTx.AtomicIntents;
                var status = writer.GetCommandPreflight(session.PlayerId, key, route, logicMs);
                // Closed and pending requests never invoke current catalog/market
                // code. Prepare itself checks kind+request for a duplicate Open.
                if (status.Status != AtomicIntentStatus.NotOpenAtCut)
                    return ShelfReply(writer.Prepare(session.PlayerId, key, route, logicMs, utcMs,
                        NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L, AtomicCompassShelf104.Kind, request, Database.LastOperationId, null));
                var offer = ResolveScopedAtomicShelf(session, key, bubble, bubbleEpoch, request);
                byte[] terms = offer == null ? null : Economy.QuoteAtomicCompassShelf(key, offer.Site, installed, offer, utcMs);
                return ShelfReply(writer.Prepare(session.PlayerId, key, route, logicMs, utcMs,
                    NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds * 1000L, AtomicCompassShelf104.Kind, request, Database.LastOperationId, terms));
            }
        }

        internal AtomicIntentReply ConfirmAtomicCompassShelf(WorldClientSession session, AtomicIntentKey key, Guid ticket,
            uint bubble, uint bubbleEpoch, byte[] echoedTerms, AtomicInstalledCatalogV1 installed, long logicMs, long utcMs)
        {
            lock (Economy.TxSyncRoot)
            {
                if (!TryGetAtomicShelfRoute(session, key, out var route))
                    return new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                var writer = WalTx.AtomicIntents;
                var status = writer.GetCommandPreflight(session.PlayerId, key, route, logicMs);
                if (status.Status != AtomicIntentStatus.Pending && status.Status != AtomicIntentStatus.PendingNoLiveTicket)
                    return ShelfReply(status); // exact closed result first; no reprice, item spawn or plugin hook
                if (status.Kind != AtomicCompassShelf104.Kind)
                    return new AtomicIntentReply { Status = AtomicIntentStatus.Refused };
                if (status.Status == AtomicIntentStatus.PendingNoLiveTicket)
                    return writer.Confirm(session.PlayerId, key, route, ticket, echoedTerms, logicMs, utcMs, Database.LastOperationId, null);
                var offer = ResolveScopedAtomicShelf(session, key, bubble, bubbleEpoch, status.Request);
                var plan = offer == null ? null : Economy.PlanAtomicCompassShelf(key, status.Request, status.Terms, installed, offer, utcMs);
                return writer.Confirm(session.PlayerId, key, route, ticket, echoedTerms, logicMs, utcMs, Database.LastOperationId, plan);
            }
        }
    }
}
