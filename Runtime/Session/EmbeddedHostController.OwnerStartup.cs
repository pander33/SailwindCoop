using System;
using System.Net;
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

            protected OwnerPreparation(EmbeddedStartCandidates.Ticket candidate, DedicatedClientSession client)
            { Candidate = candidate; Client = client; }

            internal abstract bool Revalidate();
            internal abstract bool PrepareAccess(EmbeddedHostController host, EmbeddedOwnerAttempt attempt);
            internal abstract bool Preflight(EmbeddedHostController host, EmbeddedOwnerAttempt attempt);
            internal abstract bool TryBind(EmbeddedHostController host, EmbeddedOwnerAttempt attempt, out int port);
            internal abstract OwnerLink StageLink(EmbeddedHostController host, EmbeddedOwnerAttempt attempt,
                int port, long ticket);
        }

        private OwnerPreparation _ownerPreparation;
        private EmbeddedOwnerAttempt _ownerAttempt;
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
            try
            {
                if (!preparation.PrepareAccess(this, exact) || !TryOpenOwnerAttempt(preparation, exact) ||
                    !preparation.Preflight(this, exact) || !CanAdvanceOwnerAttempt(preparation, exact) ||
                    !preparation.TryBind(this, exact, out int bound) || bound <= 0 ||
                    !CanAdvanceOwnerAttempt(preparation, exact)) return false;
                attempt = exact;
                port = _ownerPort = bound;
                return retained = true;
            }
            finally
            {
                if (!retained) TryCancelOwnerPreparation(preparation);
            }
        }

        private bool MatchesOwnerRoute(OwnerPreparation preparation, long ticket, out ScopedJoinKey scope)
        {
            scope = default;
            var client = preparation?.Client;
            return IsCurrentOwnerPreparation(preparation) && client != null &&
                client.TryReadPublishedOwnerRoute(ticket, _ownerPort, out int localPort, out scope) &&
                _startCandidates.MatchesOwnerRoute(preparation.Candidate, _ownerPort, localPort, client.PlayerId,
                    client.WorldId, client.AssignedNetId, scope);
        }

        // A Ready callback can be stale even for the same player and port.
        // Only retain the attempt once both sides agree on the live scoped join.
        internal bool TryPublishOwner(OwnerPreparation preparation, EmbeddedOwnerAttempt attempt, long ticket, int port)
        {
            if (_publishedOwnerTicket != 0 || port <= 0 || port != _ownerPort ||
                !CanAdvanceOwnerAttempt(preparation, attempt) || !MatchesOwnerRoute(preparation, ticket, out var scope) ||
                !attempt.TryRetainPublished(preparation) || !MatchesOwnerRoute(preparation, ticket, out var current) ||
                !scope.Equals(current)) return false;
            _publishedOwnerTicket = ticket;
            _publishedOwnerScope = scope;
            return true;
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
            if (ownsLiveLease != null && !ownsLiveLease()) return false;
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
            _ownerAttempt = null;
            _ownerPreparation = null;
            _ownerPort = 0;
            _publishedOwnerTicket = 0;
            _publishedOwnerScope = default;
            exact?.DetachForOwnerRetirement(preparation);
            OnOwnerDetached(preparation);
        }

        partial void OnOwnerDetached(OwnerPreparation preparation);
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool TryReadPublishedOwnerRoute(long ticket, int port, out int localPort, out ScopedJoinKey scope)
        {
            localPort = 0;
            scope = default;
            if (ticket <= 0 || port <= 0 || !IsPublishedJoin(ticket) || !SupportsScopedAuthorityV1 ||
                !MatchesScopedSession(_scopedJoin) || _net?.IsRunning != true || _net.LocalPort <= 0 ||
                Port != port || _serverPeer.Port != port || !IPAddress.Loopback.Equals(_serverPeer.Address) ||
                IsLocalEmbeddedOwner || SkipDiskStageForLocalHost || _coopSlot != CoopSettingsLogic.DedicatedCoopSaveSlot)
                return false;
            localPort = _net.LocalPort;
            scope = _scopedJoin;
            return true;
        }
    }
}
