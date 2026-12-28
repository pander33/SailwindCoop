using System;
using System.Net;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        // The shell pins the local profile and supplies its catalog policy. The
        // controller owns the only attempt, writer, bind and rollback sequence.
        internal abstract class OwnerPreparation
        {
            internal readonly EmbeddedStartCandidates.Ticket Candidate;
            internal readonly DedicatedClientSession Client;
            internal readonly long ConnectTicket;
            internal string SessionPasscode;
            internal EmbeddedOwnerProfile Profile { get; private set; }
            internal virtual EmbeddedGuestAdmission GuestAdmission => null;

            protected OwnerPreparation(EmbeddedStartCandidates.Ticket candidate, DedicatedClientSession client)
            {
                Candidate = candidate;
                Client = client;
                long current = client?.JoinTicket ?? -1L;
                ConnectTicket = current >= 0L && current < long.MaxValue ? current + 1L : 0L;
            }

            internal bool TryPinProfile(EmbeddedOwnerProfile profile)
            {
                if (Profile != null || profile == null || !profile.MatchesSelection(Candidate.Selection)) return false;
                Profile = profile;
                return true;
            }

            internal bool CanConnectNext(DedicatedClientSession client) =>
                client != null && ReferenceEquals(Client, client) && client.State == DedicatedClientState.Idle &&
                ConnectTicket > 0L && client.JoinTicket == ConnectTicket - 1L &&
                Profile?.IsHeld(CoopPaths.ProfileRoot) == true;

            internal abstract bool Revalidate();
            internal abstract bool PrepareAccess(EmbeddedHostController host, EmbeddedOwnerAttempt attempt);
            internal abstract bool Preflight(EmbeddedHostController host, EmbeddedOwnerAttempt attempt);
            internal abstract bool TryBind(EmbeddedHostController host, EmbeddedOwnerAttempt attempt, out int port);
            internal abstract OwnerLink StageLink(EmbeddedHostController host, EmbeddedOwnerAttempt attempt,
                int port, long ticket);
        }

        private OwnerPreparation _ownerPreparation;
        private EmbeddedOwnerAttempt _ownerAttempt;
        private OwnerLink _activeOwnerLink;
        private int _ownerPort;
        private long _publishedOwnerTicket;
        private ScopedJoinKey _publishedOwnerScope;

        private bool IsCurrentOwnerPreparation(OwnerPreparation preparation) =>
            !_disposed && preparation != null && ReferenceEquals(_ownerPreparation, preparation) &&
            _startCandidates.OwnsCandidate(preparation.Candidate);

        private bool CanAdvanceOwnerAttempt(OwnerPreparation preparation, EmbeddedOwnerAttempt attempt) =>
            attempt != null && ReferenceEquals(_ownerAttempt, attempt) && IsCurrentOwnerPreparation(preparation) &&
            attempt.CanAdvance(preparation) && ReferenceEquals(_ownerAttempt, attempt) &&
            IsCurrentOwnerPreparation(preparation);

        private bool TryBeginOwnerAttempt(OwnerPreparation preparation, out EmbeddedOwnerAttempt attempt)
        {
            attempt = null;
            if (!IsCurrentOwnerPreparation(preparation) || _ownerAttempt != null ||
                !preparation.CanConnectNext(preparation.Client) ||
                !_startCandidates.CanOpenCandidate(preparation.Candidate)) return false;
            attempt = _ownerAttempt = new EmbeddedOwnerAttempt(preparation, () => TryCancelOwnerPreparation(preparation));
            return CanAdvanceOwnerAttempt(preparation, attempt);
        }

        // A stale or repeated request must not run the active attempt's cleanup.
        // On success the client driver takes responsibility for cancelling if
        // Connect refuses, throws or finishes synchronously with a failure.
        internal bool TryStartOwnerListener(OwnerPreparation preparation, out EmbeddedOwnerAttempt attempt, out int port)
        {
            attempt = null;
            port = 0;
            if (!TryBeginOwnerAttempt(preparation, out var exact)) return false;
            bool retained = false;
            long openStartTs = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                if (!RevalidateOwnerStarting(preparation, exact) || !preparation.PrepareAccess(this, exact) ||
                    !TryOpenOwnerAttempt(preparation, exact) || !preparation.Preflight(this, exact) ||
                    !RevalidateOwnerStarting(preparation, exact) ||
                    !preparation.TryBind(this, exact, out int bound) || bound <= 0 ||
                    !CanAdvanceOwnerAttempt(preparation, exact) || !preparation.CanConnectNext(preparation.Client))
                    return false;
                double openMs = TelemetryPercentiles.TicksToMs(
                    System.Diagnostics.Stopwatch.GetTimestamp() - openStartTs, System.Diagnostics.Stopwatch.Frequency);
                TickCadence.Reset();
                preparation.Client?.Telemetry.RecordPendingWorldOpenMs(preparation.ConnectTicket, openMs);
                attempt = exact;
                port = _ownerPort = bound;
                return retained = true;
            }
            catch (Exception e) when (EmbeddedOwnerProfile.IsReadFailure(e))
            {
                LastError = e.Message;
                return false;
            }
            finally
            {
                if (!retained) TryCancelOwnerPreparation(preparation);
            }
        }

        private bool RevalidateOwnerStarting(OwnerPreparation preparation, EmbeddedOwnerAttempt attempt) =>
            CanAdvanceOwnerAttempt(preparation, attempt) && preparation.CanConnectNext(preparation.Client) &&
            preparation.Revalidate() && CanAdvanceOwnerAttempt(preparation, attempt) &&
            preparation.CanConnectNext(preparation.Client);

        private bool MatchesOwnerRoute(OwnerPreparation preparation, long ticket, out ScopedJoinKey scope)
        {
            scope = default;
            var client = preparation?.Client;
            bool expectedTicket = _publishedOwnerTicket > 0L
                ? ticket == _publishedOwnerTicket
                : preparation?.ConnectTicket == ticket;
            return IsCurrentOwnerPreparation(preparation) && expectedTicket &&
                client?.HasCachedEmbeddedOwnerProfile(preparation.Profile) == true &&
                client.TryReadPublishedOwnerRoute(ticket, _ownerPort, out int localPort, out scope) &&
                _startCandidates.MatchesOwnerRoute(preparation.Candidate, _ownerPort, localPort, client.PlayerId,
                    client.WorldId, client.AssignedNetId, scope);
        }

        // A Ready callback can be stale even for the same player and port.
        // Only retain the attempt once both sides agree on the live scoped join.
        internal bool TryPublishOwner(OwnerPreparation preparation, EmbeddedOwnerAttempt attempt, long ticket, int port)
        {
            var link = _activeOwnerLink;
            bool IsExactLink() => link != null && ReferenceEquals(_activeOwnerLink, link) &&
                ReferenceEquals(link.Owner, preparation) && ReferenceEquals(link.Attempt, attempt) &&
                link.Ticket == ticket && port > 0 && link.Port == port && port == _ownerPort;
            if (_publishedOwnerTicket != 0 || !IsExactLink() ||
                !CanAdvanceOwnerAttempt(preparation, attempt) ||
                !preparation.Profile.VerifySelection(preparation.Candidate.Selection, CoopPaths.ProfileRoot) ||
                !IsExactLink() || !MatchesOwnerRoute(preparation, ticket, out var scope) ||
                !attempt.TryRetainPublished(preparation)) return false;
            if (!IsExactLink() || _publishedOwnerTicket != 0 ||
                !MatchesOwnerRoute(preparation, ticket, out var current) || !scope.Equals(current))
            {
                // A failed post-retain check must not strand the owner socket
                // with its startup deadline disabled. Only this link may roll back.
                if (IsExactLink() && _publishedOwnerTicket == 0) TryCancelOwnerPreparation(preparation);
                return false;
            }
            _publishedOwnerTicket = ticket;
            _publishedOwnerScope = scope;
            return true;
        }

        internal bool TryOwnStagedOwnerLink(OwnerLink link)
        {
            if (link == null || _activeOwnerLink != null || link.Port <= 0 || link.Port != _ownerPort ||
                !CanAdvanceOwnerAttempt(link.Owner, link.Attempt) || _activeOwnerLink != null ||
                link.Ticket != link.Owner.ConnectTicket || !link.Owner.CanConnectNext(link.Owner.Client))
                return false;
            _activeOwnerLink = link;
            return true;
        }

        internal void CancelUnstartedOwnerPreparation(OwnerPreparation preparation)
        {
            if (_ownerAttempt == null && IsCurrentOwnerPreparation(preparation))
                TryCancelOwnerPreparation(preparation);
        }

        private bool TryOpenOwnerAttempt(OwnerPreparation preparation, EmbeddedOwnerAttempt attempt) =>
            CanAdvanceOwnerAttempt(preparation, attempt) &&
            TryOpenOwnerCore(preparation, () => CanAdvanceOwnerAttempt(preparation, attempt)) &&
            CanAdvanceOwnerAttempt(preparation, attempt);

        private bool TryOpenOwnerCore(OwnerPreparation preparation, Func<bool> ownsLiveLease = null)
        {
            if (!IsCurrentOwnerPreparation(preparation) ||
                !_startCandidates.CanOpenCandidate(preparation.Candidate)) return false;
            if (!preparation.Revalidate())
            {
                TryCancelOwnerPreparation(preparation);
                return false;
            }
            if (!IsCurrentOwnerPreparation(preparation) ||
                ownsLiveLease != null && (!ownsLiveLease() || !preparation.CanConnectNext(preparation.Client)))
                return false;
            try
            {
                return ownsLiveLease == null ? TryOpenCanonicalCandidate(preparation.Candidate)
                    : TryOpenCanonicalCandidateCore(preparation.Candidate);
            }
            finally
            {
                if (!_startCandidates.OwnsCandidate(preparation.Candidate)) DetachOwnerAttempt(preparation);
            }
        }

        internal bool TryCancelOwnerPreparation(OwnerPreparation preparation) =>
            preparation != null && ReferenceEquals(_ownerPreparation, preparation) &&
            TryCancelCanonicalCandidate(preparation.Candidate);

        private void DetachOwnerAttempt(OwnerPreparation preparation)
        {
            if (preparation == null || !ReferenceEquals(_ownerPreparation, preparation)) return;
            var exact = _ownerAttempt;
            var link = _activeOwnerLink;
            // This exact session is ending, including an involuntary disconnect. Its
            // write-back permission never follows the next world. Do not close its disk link here.
            SlotTarget = null;
            _ownerAttempt = null;
            _ownerPreparation = null;
            _activeOwnerLink = null;
            _ownerPort = 0;
            _publishedOwnerTicket = 0;
            _publishedOwnerScope = default;
            try
            {
                preparation.SessionPasscode = null;
                RetirePendingOwnerReconnect();
                if (ReferenceEquals(link?.Owner, preparation))
                {
                    link.RetireLocalGuestAdmission();
                    WithdrawSteamRelayOwner(link);
                }
                // A world that is still open says goodbye first. Its release retires the relay then.
                if (!_startCandidates.OwnsCandidate(preparation.Candidate)) RetireSteamRelay(preparation.Candidate);
            }
            finally
            {
                OwnerReconnect.Reset();
                preparation.Client?.Telemetry.AbandonJoinAttempt(preparation.ConnectTicket);
                exact?.DetachForOwnerRetirement(preparation);
                OnOwnerDetached(preparation);
            }
        }

        partial void OnOwnerDetached(OwnerPreparation preparation);
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool TryReadPublishedOwnerRoute(long ticket, int port, out int localPort, out ScopedJoinKey scope)
        {
            localPort = 0;
            scope = default;
            if (ticket <= 0 || port <= 0 || !IsPublishedJoin(ticket) || !SupportsScopedAuthorityV1 || !IsConnected ||
                !MatchesScopedSession(_scopedJoin) || _net?.IsRunning != true || _net.LocalPort <= 0 ||
                !_net.TryGetPeerById(_serverPeer.Id, out var currentPeer) || !ReferenceEquals(currentPeer, _serverPeer) ||
                Port != port || _serverPeer.Port != port || !IPAddress.Loopback.Equals(_serverPeer.Address) ||
                IsLocalEmbeddedOwner || SkipDiskStageForLocalHost || _coopSlot != CoopSettingsLogic.DedicatedCoopSaveSlot)
                return false;
            localPort = _net.LocalPort;
            scope = _scopedJoin;
            return true;
        }
    }
}
