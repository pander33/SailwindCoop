#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private EmbeddedUnityOfferRecorder.Arm TryArmPrivateUnityQaSignedOffer(WorldClientSession session,
            string verifiedKey, ServerModCatalogSnapshot catalog, ModManifestMsg offer)
        {
            try
            {
                if (!CanRetainUnityQaOrdinaryPump || Identity?.HasExclusiveExistingQaAcl(verifiedKey) != true ||
                    !_sessionsById.TryGetValue(session.SessionId, out var actual) || !ReferenceEquals(actual, session))
                    return null;
                return (_transport as LiteNetLibWorldTransport)?.TryArmUnityQaOrdinaryOffer(
                    session, _scopedRunId, Database.WorldId, Database.WorldEpoch, catalog, offer);
            }
            catch (Exception) { return null; }
        }
    }

    public sealed partial class LiteNetLibWorldTransport
    {
        private EmbeddedUnityOfferRecorder _unityQaOffers;
        private EmbeddedStartCandidates.Ticket _unityQaOfferTicket;
        private EmbeddedUnityQaOwnerPin _unityQaOfferPin;
        private string _unityQaOfferWitness;

        internal bool TryConfigureUnityQaOfferRecorder(EmbeddedStartCandidates.Ticket ticket,
            EmbeddedUnityQaOwnerPin pin, string witness, Func<bool> fresh)
        {
            if (_unityQaOffers != null || !IsBoundUnityQaOrdinary || ticket == null || pin == null ||
                witness == null || fresh == null) return false;
            _unityQaOfferTicket = ticket;
            _unityQaOfferPin = pin;
            _unityQaOfferWitness = witness;
            _unityQaOffers = new EmbeddedUnityOfferRecorder(fresh);
            return true;
        }

        // Called only at the ordinary signed Hello offer branch, never from a
        // raw message or direct test transport. Failing observation never
        // changes the normal send or the session's admission.
        internal EmbeddedUnityOfferRecorder.Arm TryArmUnityQaOrdinaryOffer(WorldClientSession session,
            Guid run, string world, ulong epoch, ServerModCatalogSnapshot catalog, ModManifestMsg offer)
        {
            try
            {
                if (_unityQaOffers?.IsObservable() != true || !IsBoundUnityQaOrdinary ||
                    session == null || session.Stage != PeerJoinStage.CheckingMods || session.PendingAuthHello == null ||
                    session.PendingAuthPlayerId != _unityQaOfferPin.PlayerId ||
                    !string.Equals(session.PendingAuthPubKeyHex, _unityQaOfferPin.PublicKey, StringComparison.Ordinal) ||
                    !ReferenceEquals(catalog, session.OfferedModCatalog) ||
                    !_peersById.TryGetValue(session.SessionId, out var peer) ||
                    !MatchesUnityQaOrdinaryMappedPeer(session.SessionId, peer.Port)) return null;
                var shape = EmbeddedUnityOfferDescriptor.CaptureApprovedOfferDescription(catalog, offer, _unityQaOfferWitness);
                return _unityQaOffers.TryArm(new EmbeddedUnityOfferRecorder.Offer(_unityQaOfferTicket, peer,
                    session, session.SessionId, run, world, epoch, shape), offer);
            }
            catch (Exception)
            {
                return null; // Diagnostic failure must never veto normal behavior.
            }
        }

        internal EmbeddedUnityOfferRecorder.Offer ReadUnityQaOrdinaryOfferSendReturned(EmbeddedStartCandidates.Ticket ticket,
            WorldClientSession session, Guid run, string world, ulong epoch)
        {
            if (!IsBoundUnityQaOrdinary || session == null ||
                !_peersById.TryGetValue(session.SessionId, out var peer) ||
                !MatchesUnityQaOrdinaryMappedPeer(session.SessionId, peer.Port)) return null;
            return _unityQaOffers?.Read(ticket, peer, session, session.SessionId, run, world, epoch);
        }

        private void CloseUnityQaOfferRecorder()
        {
            _unityQaOffers?.Close();
            _unityQaOfferTicket = null;
            _unityQaOfferPin = null;
            _unityQaOfferWitness = null;
        }
    }
}
#endif
