using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class CoopBehaviour
    {
        internal bool OwnerReconnectActive => _ownerJoin != null && EmbeddedHost != null &&
            EmbeddedHost.OwnerReconnect.Phase != EmbeddedOwnerReconnectPhase.Idle;

        internal object OwnerReconnectScope => OwnerReconnectActive ? _ownerJoin : null;

        private bool TryRecoverLostOwner(EmbeddedHostController.OwnerLink link)
        {
            var host = EmbeddedHost;
            if (link == null || !link.Published || !ReferenceEquals(_ownerJoin, link) ||
                !ReferenceEquals(Dedicated, link.Owner.Client) || Dedicated.JoinTicket != link.Ticket ||
                !IsOwnerTarget(_sessionJoinTarget) || !_clientCoopWorldLoaded || !_sessionIsDedicated ||
                _activeJoinTarget != null || _leavingWorld || _returningToMainMenu || _waitingForOwnSave ||
                _discardDedicatedWorldOnLoadEnd || !PrepareAdminFreeBodyReconnect() || host?.TryBeginOwnerReconnectWindow(link) != true)
                return false;

            MarkHostWorldDisconnected();
            _sessionJoinTarget = null;
            _clientCoopWorldLoaded = false;
            _fastReconnectInFlight = true;
            Reconnect.Cancel();
            // A missing server route can precede the local disconnect callback.
            if (Dedicated.IsActive) Dedicated.Stop("embedded-route-lost", preserveHouseScene: true);
            Notice("Owner connection lost. Reconnecting to the hosted world...");
            RequestNativeJoinPresentation();
            return true;
        }

        private bool CanRestoreOwnerScene(EmbeddedHostController.OwnerLink link) =>
            link != null && ReferenceEquals(link.Owner, _ownerJoin?.Owner) &&
            ReferenceEquals(link.Owner.Client, Dedicated) && EmbeddedHost.IsPendingOwnerReconnect(link) &&
            _hasSessionLostRealtime && _loadedDedicatedWorldCopy && _inHostWorldCopy &&
            _loadedDedicatedPlayerId == link.Owner.Profile.PlayerId && _loadedDedicatedWorldEpoch != 0 &&
            !string.IsNullOrEmpty(_loadedDedicatedWorldId) && !string.IsNullOrEmpty(_loadedDedicatedTemplateSha256) &&
            GameState.playing && !GameState.currentlyLoading && !GameState.recovering &&
            GameState.currentShipyard == null && !_leavingWorld && !_returningToMainMenu &&
            !_waitingForOwnSave && !_discardDedicatedWorldOnLoadEnd && _pendingWorldJoin == null;

        // Never start a new transport inside the previous peer's disconnect callback.
        // The receive batch will poll the client once after this server step.
        private void PumpOwnerReconnect(EmbeddedHostController.OwnerLink original)
        {
            var host = EmbeddedHost;
            var policy = host.OwnerReconnect;
            policy.PollExpired();
            if (policy.Phase == EmbeddedOwnerReconnectPhase.StopRequested)
            {
                if (!TryEndStoppedOwnerReconnect(out string error) && OwnerReconnectActive) Notice(error);
                return;
            }
            try
            {
                if (!original.Poll(host) || !ReferenceEquals(_ownerJoin, original) ||
                    !ReferenceEquals(Dedicated, original.Owner.Client))
                {
                    if (ReferenceEquals(_ownerJoin, original)) policy.CancelForStop();
                    return;
                }
                if (host.PendingOwnerReconnect != null || !policy.CanRetry) return;
                var next = host.StageOwnerReconnect(original);
                if (!CanRestoreOwnerScene(next) || !next.CanonicalConnect.TryBegin(next, Dedicated.JoinTicket))
                {
                    policy.CancelForStop();
                    return;
                }
                try
                {
                    StartDedicatedClientSessionCore("127.0.0.1", next.Port, next.Owner.SessionPasscode,
                        preserveReconnect: false, ownerLink: next);
                    // A synchronous Connect failure may already have retired this exact ticket.
                    if (!host.IsPendingOwnerReconnect(next)) return;
                    if (!ReferenceEquals(next.Target, _activeJoinTarget) || !Dedicated.InPlaceReconnectMode ||
                        !Dedicated.HasOwnerConnectStarted(next) || !next.TryArmLocalGuestAdmission(host))
                        policy.CancelForStop();
                }
                finally { next.CanonicalConnect.End(next); }
            }
            catch (Exception e)
            {
                if (ReferenceEquals(_ownerJoin, original)) policy.CancelForStop();
                Plugin.Logger?.LogError("[EmbeddedHost] Owner reconnect failed: " + e);
            }
        }

        private void FinishOwnerReconnectAttempt(DedicatedJoinResult result)
        {
            var host = EmbeddedHost;
            var next = host.PendingOwnerReconnect;
            if (next == null || result.Ticket != next.Ticket || !ReferenceEquals(next.Target, _activeJoinTarget))
                return;
            if (result.Outcome != DedicatedJoinOutcome.Ready)
            {
                host.RetirePendingOwnerReconnect();
                _activeJoinTarget = null;
                if ((result.Outcome == DedicatedJoinOutcome.TimedOut ||
                    (result.Outcome == DedicatedJoinOutcome.Failed && Dedicated.RetryableTransportFailure)) &&
                    Dedicated.LastRejectReason == RejectReason.None && string.IsNullOrEmpty(Dedicated.LastDisconnectReason))
                    host.OwnerReconnect.DelayRetry();
                else host.OwnerReconnect.CancelForStop();
                return;
            }

            // The grant belongs to the active join until CompleteDedicatedJoin promotes
            // it. The retained proof must then follow only that exact session.
            bool PublishedScene() => ReferenceEquals(EmbeddedHost, host) && ReferenceEquals(Dedicated, next.Owner.Client) &&
                Dedicated.HasPublishedWorldSession && Dedicated.IsExactOwnerConnect(next) &&
                (ReferenceEquals(next.Target, _activeJoinTarget) ||
                    (ReferenceEquals(_ownerJoin, next) && EmbeddedOwnerPlaying));
            bool confirmed = false;
            try
            {
                if (!CanRestoreOwnerScene(next) || !_fastReconnectInFlight || !PublishedScene()) return;
                next.Published = true;
                if (!host.TryConfirmOwnerReconnect(next, PublishedScene)) return;
                confirmed = true;
                _ownerJoin = next;
                CompleteDedicatedJoin(recoveredOwner: true);
            }
            finally
            {
                if (!confirmed && ReferenceEquals(host.PendingOwnerReconnect, next))
                {
                    host.OwnerReconnect.CancelForStop();
                    Dedicated.Stop("embedded-reconnect-unconfirmed", preserveHouseScene: true);
                }
            }
        }
    }
}
