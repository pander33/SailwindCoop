using System;
using W = SailwindCoop.Net.AtomicIntentWire;

namespace SailwindCoop.WorldServer
{
    // Private DTO conversion only: never opens a transaction, authenticates a peer,
    // sends a packet, registers a message ID, computes an offer or projects a wallet.
    internal static class AtomicIntentWireAdapter
    {
        static AtomicIntentKey ToCoordinatorKey(W.Key key) => new AtomicIntentKey(key.Stream.World, key.Stream.Epoch,
            key.Stream.Lineage, key.Stream.Actor, key.Sequence, key.Id);

        static W.Scope ScopeOf(AtomicIntentKey key) => new W.Scope(key.WorldId, key.WorldEpoch, key.Lineage, key.Actor);

        // Call only with this authenticated Playing session's actual run/actor/world and reply to THIS request.
        // Another route may not use this as a lookup against the result of a different Prepare.
        internal static bool TryMap(Guid currentRun, Guid originalAuthenticatedRoute, Guid currentAuthenticatedRoute,
            W.Scope authenticated, W.Frame request, AtomicIntentReply result, out W.Frame reply)
        {
            reply = null;
            if (request == null || result == null || !W.IsRequest(request.Type) || !authenticated.Valid ||
                currentRun == Guid.Empty || currentRun != request.Run || originalAuthenticatedRoute == Guid.Empty ||
                originalAuthenticatedRoute != currentAuthenticatedRoute || !authenticated.SameActorWorld(request.K.Stream)) return false;
            W.Key k = request.K; var query = ToCoordinatorKey(k);
            bool error = result.Status == AtomicIntentStatus.WrongLineage || result.Status == AtomicIntentStatus.Unavailable ||
                result.Status == AtomicIntentStatus.Refused;
            bool unbound = result.Key.Equals(default(AtomicIntentKey));
            // An unbound admission error has no reliable cut, head, result or identity to disclose.
            // A stale-lineage request may receive this diagnostic only for the same actor/world/epoch.
            if (unbound && !error) return false;
            if (!authenticated.Equals(k.Stream) && !(unbound && result.Status == AtomicIntentStatus.WrongLineage)) return false;
            ulong cut = unbound ? 0 : result.Cut, closed = unbound ? 0 : result.LastClosed;

            try
            {
                if (result.Status == AtomicIntentStatus.Head)
                {
                    if (request.Type != W.Tag.GetHead || !ScopeOf(result.Key).Equals(authenticated)) return false;
                    // The coordinator deliberately returns the bound Open as its Key. The reply on the
                    // wire must keep the original sequence-zero nonce, with Open identity in a separate field.
                    if (result.Key.Sequence == 0)
                    {
                        if (!result.Key.Equals(query)) return false;
                        reply = new W.Frame(W.Tag.Head, currentRun, k, cut, closed);
                    }
                    else
                    {
                        if (!result.Key.Valid || closed == ulong.MaxValue || result.Key.Sequence != closed + 1) return false;
                        reply = new W.Frame(W.Tag.Head, currentRun, k, cut, closed, kind: result.Kind,
                            payload: result.Request, handle: result.Key.IntentId);
                    }
                    return true;
                }
                if (!unbound && !result.Key.Equals(query)) return false;
                W.Tag tag;
                switch (result.Status)
                {
                    case AtomicIntentStatus.WrongLineage: tag = W.Tag.WrongLineage; break;
                    case AtomicIntentStatus.Unavailable: tag = W.Tag.Unavailable; break;
                    case AtomicIntentStatus.Refused: tag = W.Tag.Refused; break;
                    case AtomicIntentStatus.Conflict: tag = W.Tag.Conflict; break;
                    case AtomicIntentStatus.NotOpenAtCut: tag = W.Tag.NotOpenAtCut; break;
                    case AtomicIntentStatus.Pending: tag = W.Tag.Pending; break;
                    case AtomicIntentStatus.PendingNoLiveTicket: tag = W.Tag.PendingNoLiveTicket; break;
                    case AtomicIntentStatus.Archived: tag = W.Tag.Archived; break;
                    case AtomicIntentStatus.Quoted:
                        if (request.Type != W.Tag.Prepare || result.Kind != request.Kind || !request.BodyEquals(result.Request) ||
                            result.RemainingMs <= 0 || result.RemainingMs > W.MaxLifetimeMs) return false;
                        reply = new W.Frame(W.Tag.Quoted, currentRun, k, cut, closed, kind: result.Kind, payload: result.Terms,
                            handle: result.Ticket, lifetimeMs: checked((int)result.RemainingMs)); return true;
                    case AtomicIntentStatus.Applied:
                        reply = new W.Frame(W.Tag.Applied, currentRun, k, cut, closed, result.OperationId, payload: result.Result);
                        return true;
                    case AtomicIntentStatus.NoEffect:
                        reply = new W.Frame(W.Tag.NoEffect, currentRun, k, cut, closed, result.OperationId, reason: (ushort)result.Reason);
                        return true;
                    default: return false;
                }
                // Read-only status/denials never expose current offer contents or a live action token.
                reply = new W.Frame(tag, currentRun, k, cut, closed); return true;
            }
            catch (ArgumentException) { return false; } // Invalid domain reply must not publish a partial wire frame.
        }
    }
}
