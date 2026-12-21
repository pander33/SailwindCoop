#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    // One trace of the ordinary handler, never an input to admission. The
    // recorded result is the result the stock handler actually got. It cannot
    // teach a missing allowlist entry to the server or prove Ready/Playing.
    internal sealed class EmbeddedQaGuestStockJoinObservation
    {
        internal enum Event
        {
            None,
            ChallengeConsumed,
            OrdinaryDenied,
            OrdinaryAuthorized,
            ManifestSendReturned,
            ModSyncResponseObserved,
        }

        private readonly WorldClientSession _peer;
        private readonly uint _session;
        private readonly Guid _actor;
        private readonly string _key, _witness;
        private readonly ServerModCatalogSnapshot _approved;
        private Func<bool> _current;
        private WeakReference<HelloExtMsg> _hello;
        private WeakReference<byte[]> _challenge;
        private ModManifestMsg _offer;
        private EmbeddedUnityOfferDescriptor _description;
        private bool _revoked, _reading;

        internal EmbeddedQaGuestStockJoinObservation(WorldClientSession peer, Guid actor, string key,
            ServerModCatalogSnapshot approved, string witness, Func<bool> current)
        {
            _peer = peer; _session = peer.SessionId; _actor = actor; _key = key;
            _approved = approved; _witness = witness; _current = current;
        }

        internal Event LastObserved { get; private set; }
        internal RejectReason ObservedRejection { get; private set; }
        internal bool IsFor(WorldClientSession peer) => ReferenceEquals(_peer, peer) && peer.SessionId == _session;

        internal void ObserveConsumedChallenge(WorldClientSession peer, HelloExtMsg hello)
        {
            var consumed = peer?.Challenge;
            if (LastObserved != Event.None || hello == null || hello.RequestedMode == 0 ||
                (hello.SteamTicketOpt?.Length ?? 0) != 0 || consumed?.Length != 32 ||
                !DeclaresSelectedPublicKey(hello) || !IsCurrentPeer(peer, PeerJoinStage.Connected) ||
                !ReferenceEquals(consumed, peer.Challenge) || !DeclaresSelectedPublicKey(hello) ||
                (hello.SteamTicketOpt?.Length ?? 0) != 0 || LastObserved != Event.None) return;

            // Do not own the original message or copy the nonce, credentials
            // or signature into this trace. The stock handler scrubs secrets.
            _hello = new WeakReference<HelloExtMsg>(hello);
            _challenge = new WeakReference<byte[]>(consumed);
            LastObserved = Event.ChallengeConsumed;
        }

        internal void ObserveOrdinaryResult(WorldClientSession peer, HelloExtMsg hello, bool authorized,
            Guid actor, string key, RejectReason rejection)
        {
            if (LastObserved != Event.ChallengeConsumed || !MatchesAttempt(peer, hello, PeerJoinStage.Connected))
                return;
            if (!authorized)
            {
                // The exact mapped request declared the selected public
                // key. A stock denial never verifies that it belonged to B.
                ObservedRejection = rejection;
                LastObserved = Event.OrdinaryDenied;
                ClearAttempt();
            }
            else if (actor == _actor && string.Equals(key, _key, StringComparison.Ordinal))
            {
                LastObserved = Event.OrdinaryAuthorized;
            }
            else Revoke();
        }

        // Two checks bracket the ordinary SendToPeer call. A returned call
        // does not imply that anything was enqueued, delivered or compared.
        internal EmbeddedUnityOfferDescriptor CaptureApprovedStockOffer(WorldClientSession peer,
            ServerModCatalogSnapshot catalog, ModManifestMsg offer)
        {
            try
            {
                return LastObserved == Event.OrdinaryAuthorized && MatchesPendingOffer(peer, catalog)
                    ? EmbeddedUnityOfferDescriptor.CaptureApprovedOfferDescription(catalog, offer, _witness) : null;
            }
            catch (Exception) { return null; }
        }

        internal void ObserveStockOfferSendReturned(WorldClientSession peer, ServerModCatalogSnapshot catalog,
            ModManifestMsg offer, EmbeddedUnityOfferDescriptor beforeSend)
        {
            if (beforeSend == null || !beforeSend.SameDescription(CaptureApprovedStockOffer(peer, catalog, offer)))
                return;
            _offer = offer;
            _description = beforeSend;
            LastObserved = Event.ManifestSendReturned;
        }

        internal bool HasCurrentStockOffer(WorldClientSession peer)
        {
            if (_reading || !IsFor(peer) || LastObserved != Event.ManifestSendReturned) return false;
            try
            {
                if (MatchesPendingOffer(peer, _approved) &&
                    _description.SameDescription(EmbeddedUnityOfferDescriptor.CaptureApprovedOfferDescription(
                        _approved, _offer, _witness))) return true;
            }
            catch (Exception) { }
            Revoke(); // A replacement or withheld route cannot later revive this offer.
            return false;
        }

        // The real handler calls before erasing the pending objects. This
        // records a response reaching that cut, not its decision or outcome.
        internal void ObserveModSyncBeforeCleanup(WorldClientSession peer)
        {
            if (!HasCurrentStockOffer(peer)) return;
            LastObserved = Event.ModSyncResponseObserved;
            ClearAttempt();
        }

        internal void Revoke()
        {
            _revoked = true;
            _current = null;
            LastObserved = Event.None;
            ObservedRejection = RejectReason.None;
            ClearAttempt();
        }

        private bool MatchesPendingOffer(WorldClientSession peer, ServerModCatalogSnapshot catalog) =>
            MatchesAttempt(peer, peer.PendingAuthHello, PeerJoinStage.CheckingMods) &&
            ReferenceEquals(catalog, _approved) && ReferenceEquals(peer.OfferedModCatalog, _approved) &&
            peer.PendingAuthPlayerId == _actor && string.Equals(peer.PendingAuthPubKeyHex, _key, StringComparison.Ordinal);

        private bool MatchesAttempt(WorldClientSession peer, HelloExtMsg hello, PeerJoinStage stage) =>
            IsCurrentPeer(peer, stage) && DeclaresSelectedPublicKey(hello) &&
            _hello?.TryGetTarget(out var original) == true && ReferenceEquals(hello, original) &&
            (stage != PeerJoinStage.CheckingMods || ReferenceEquals(peer.PendingAuthHello, original)) &&
            _challenge?.TryGetTarget(out var nonce) == true && ReferenceEquals(peer.Challenge, nonce);

        // A literal claim match only. The stock verifier still authenticates
        // once, including signature, password, allowlist and other policy.
        private bool DeclaresSelectedPublicKey(HelloExtMsg hello) =>
            hello?.IdentityPubKey?.Length == 32 &&
            string.Equals(_key, IdentityCrypto.ToHex(hello.IdentityPubKey), StringComparison.Ordinal);

        private bool IsCurrentPeer(WorldClientSession peer, PeerJoinStage stage)
        {
            bool SamePending() => !_revoked && IsFor(peer) && !peer.ChallengeIssued &&
                peer.Stage == stage && peer.PlayerId == Guid.Empty && peer.NetId == 0 && !peer.Routing.IsPlaying;
            if (!IsFor(peer) || _revoked || _reading) return false;
            _reading = true;
            try { if (SamePending() && _current() && SamePending()) return true; }
            catch (Exception) { }
            finally { _reading = false; }
            Revoke();
            return false;
        }

        private void ClearAttempt()
        {
            _hello = null; _challenge = null; _offer = null; _description = null;
        }
    }

    public sealed partial class WorldServerHost
    {
        private EmbeddedQaGuestStockJoinObservation _unityQaGuestStockJoin;
        private bool _attachingUnityQaGuestStockJoin;

        internal EmbeddedQaGuestStockJoinObservation AttachPrivateQaGuestStockJoin(WorldClientSession peer,
            EmbeddedQaGuestPlanMailbox.Selection selection,
            ServerModCatalogSnapshot approved, string witness, Func<bool> currentCarrier)
        {
            if (_attachingUnityQaGuestStockJoin || peer == null || selection == null || currentCarrier == null ||
                _unityQaGuestStockJoin?.IsFor(peer) == true) return null;
            var previous = _unityQaGuestStockJoin;
            var identity = Identity;
            var db = Database;
            bool IsExactOrdinaryScope() =>
                CanRetainUnityQaOrdinaryPump && !PreparingStop && !IsSessionLocked &&
                identity?.SupportsPrivateQaLoopbackMembershipObservation == true &&
                ReferenceEquals(Identity, identity) && ReferenceEquals(Database, db) &&
                selection.Owner.MatchesStockJoinWorld(_scopedRunId, db.WorldId, db.WorldEpoch) &&
                selection.Owner.IsDistinctGuestSession(peer.SessionId) && IsLoopbackEndpoint(peer.Endpoint) &&
                _sessionsById.TryGetValue(peer.SessionId, out var actual) && ReferenceEquals(peer, actual);

            _attachingUnityQaGuestStockJoin = true;
            try
            {
                if (peer.Stage != PeerJoinStage.Connected || !IsExactOrdinaryScope() ||
                    !EmbeddedUnityManifestQa.MatchesApprovedWitness(approved, witness) ||
                    !currentCarrier() || !IsExactOrdinaryScope() || peer.Stage != PeerJoinStage.Connected ||
                    !ReferenceEquals(_unityQaGuestStockJoin, previous)) return null;

                previous?.Revoke();
                EmbeddedQaGuestStockJoinObservation chosen = null;
                chosen = new EmbeddedQaGuestStockJoinObservation(peer, selection.GuestPlayerId, selection.GuestPublicKey,
                    approved, witness, () => ReferenceEquals(_unityQaGuestStockJoin, chosen) &&
                        IsExactOrdinaryScope() && currentCarrier() && IsExactOrdinaryScope() &&
                        ReferenceEquals(_unityQaGuestStockJoin, chosen));
                return _unityQaGuestStockJoin = chosen;
            }
            catch (Exception) { return null; } // Observation failure cannot veto the ordinary join.
            finally { _attachingUnityQaGuestStockJoin = false; }
        }

        private EmbeddedQaGuestStockJoinObservation FindPrivateQaGuestStockJoin(WorldClientSession peer) =>
            _unityQaGuestStockJoin?.IsFor(peer) == true ? _unityQaGuestStockJoin : null;

        internal bool HasCurrentPrivateQaGuestStockOffer(WorldClientSession peer) =>
            FindPrivateQaGuestStockJoin(peer)?.HasCurrentStockOffer(peer) == true;

        private void ForgetPrivateQaGuestStockJoin(WorldClientSession peer)
        {
            var exact = FindPrivateQaGuestStockJoin(peer);
            if (exact == null) return;
            _unityQaGuestStockJoin = null;
            exact.Revoke();
        }
    }
}
#endif
