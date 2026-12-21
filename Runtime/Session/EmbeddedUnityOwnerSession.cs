#if EMBEDDED_OWNER_UNITY_QA
using System;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        private bool IsPrivateOwnerAtIdleTitle() =>
            ReferenceEquals(Instance, this) && EmbeddedHost != null && Dedicated?.State == DedicatedClientState.Idle &&
            _privateOwnerJoin == null && _activeJoinTarget == null && _sessionJoinTarget == null &&
            _retryJoinTarget == null && _pendingWorldJoin == null && !_leavingWorld && !_waitingForOwnSave &&
            !_inHostWorldCopy && !_sessionIsDedicated && !_clientCoopWorldLoaded && !_fastReconnectFallbackPending &&
            !_discardDedicatedWorldOnLoadEnd && !GameState.playing && !GameState.currentlyLoading && !GameState.recovering &&
            ClassicTransportIdle;

        // Availability and storage selection must not show a toast, log a
        // refusal, or open the Co-op menu. The explicit start still owns those
        // existing session side effects.
        private string ReadPrivateOwnerClientBlock()
        {
            if (LocalInstanceSlot.ActiveResetRequiresRecovery)
                return "This client profile needs reset recovery. See the game log.";
            string patchBlock = PatchHealth.Blocker;
            if (patchBlock != null) return "Co-op is unavailable with this game version: " + patchBlock + ".";
            if (Mods == null) return "Client setup is not ready.";
            return Mods.RestartRequired ? "Restart Sailwind to finish installing mods before hosting." : null;
        }

        private bool CanSelectPrivateOwner() =>
            IsPrivateOwnerAtIdleTitle() && ReadPrivateOwnerClientBlock() == null;

        private bool CanStartPrivateOwner() =>
            IsPrivateOwnerAtIdleTitle() && !SessionBlocked() && !RestartPending();

        // Explicit private entry only. Selection comes from New or a previously
        // read generation. Neither a directory nor a network endpoint is input.
        internal bool TryStartPrivateOwnerSession(PlayableWorldSelection selection, string expectedPublicKey,
            string witnessSha256, string passcode = "")
        {
            var client = Dedicated;
            var host = EmbeddedHost;
            if (selection == null || expectedPublicKey?.Length != 64 || witnessSha256?.Length != 64 ||
                !CanStartPrivateOwner()) return false;

            EmbeddedHostController.UnityOwnerPreparation preparation = null;
            bool started = false;
            try
            {
                if (!host.TryPreparePrivateUnityQaOrdinary(client, selection, out preparation, out var attempt) ||
                    !string.Equals(preparation.Pin.PublicKey, expectedPublicKey, StringComparison.OrdinalIgnoreCase) ||
                    !host.TryPreparePrivateUnityQaAccess(preparation, attempt) ||
                    !host.TryOpenPrivateUnityQaOrdinary(preparation, attempt) ||
                    !host.TryPreflightPrivateUnityQaOrdinary(preparation, attempt, witnessSha256) ||
                    !host.TryBindPrivateUnityQaOrdinary(preparation, attempt, witnessSha256, out int port) ||
                    !host.TryStagePrivateUnityQaOwnerLink(preparation, attempt, out var link) || link.Port != port ||
                    !ReferenceEquals(EmbeddedHost, host) || !ReferenceEquals(Dedicated, client)) return false;
                if (!TryStartPrivateUnityQaCanonicalConnect(link, passcode)) return false;
                PrivateOwnerContinuation = null;
                return started = true;
            }
            finally
            {
                if (!started && preparation != null) host.TryCancelPrivateUnityQaOwner(preparation);
            }
        }

        private bool TryPublishPrivateOwnerJoin(EmbeddedHostController.PrivateQaOwnerLink link)
        {
            if (!ReferenceEquals(_privateOwnerJoin, link) || !IsPrivateOwnerTarget(_activeJoinTarget) ||
                !ReferenceEquals(Dedicated, link.Preparation.Client) || !Dedicated.HasPublishedWorldSession ||
                !EmbeddedHost.HasPrivateUnityQaMatchingCanonicalOffers(link) ||
                !link.Attempt.TryRetainPublished(link.Preparation)) return false;
            link.Published = true;
            return true;
        }

        internal bool PrivateOwnerPlaying =>
            _privateOwnerJoin?.Published == true && _clientCoopWorldLoaded &&
            IsPrivateOwnerTarget(_sessionJoinTarget) && ReferenceEquals(Dedicated, _privateOwnerJoin.Preparation.Client) &&
            Dedicated.HasPublishedWorldSession && Dedicated.IsExactPrivateQaCanonicalConnect(_privateOwnerJoin) &&
            EmbeddedHost?.IsPrivateUnityQaOfferLinkObservable(_privateOwnerJoin) == true;

        // The normal Unity receive batch polls the client exactly once, after
        // this server step. Do not start a second client poll or a background loop.
        private void PumpPrivateOwnerServer()
        {
            var link = _privateOwnerJoin;
            if (link == null) return;
            bool healthy = false;
            try
            {
                healthy = ReferenceEquals(Dedicated, link.Preparation.Client) && Dedicated.IsActive &&
                    Dedicated.IsExactPrivateQaCanonicalConnect(link) &&
                    EmbeddedHost.TryPollPrivateUnityQaOrdinary(link.Preparation, link.Attempt) &&
                    (!link.Published || (PrivateOwnerPlaying && EmbeddedHost.HasPrivateUnityQaPublishedRoutePair(link)));
            }
            finally
            {
                try
                {
                    if (!healthy && EmbeddedHost?.RecoveryRequired != true) AbortPrivateOwnerSession(link);
                }
                finally { ReconcilePrivateQaGuestPlan(link); }
            }
        }

        private void AbortPrivateOwnerSession(EmbeddedHostController.PrivateQaOwnerLink link)
        {
            if (!ReferenceEquals(_privateOwnerJoin, link)) return;
            if (ReferenceEquals(Dedicated, link.Preparation.Client) && Dedicated.JoinTicket == link.Ticket &&
                (IsPrivateOwnerTarget(_activeJoinTarget) || IsPrivateOwnerTarget(_sessionJoinTarget)))
                HandleDedicatedDisconnected("The private Embedded owner session could not be maintained.");
            else
            {
                ForgetPrivateOwnerJoin(link);
                EmbeddedHost?.TryCancelPrivateUnityQaOwner(link.Preparation);
            }
        }
    }
}
#endif
