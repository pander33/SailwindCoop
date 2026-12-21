#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One synchronous use; this holds no socket, session, or authority.
    internal sealed class EmbeddedUnityQaConnectOnce
    {
        private readonly object _link;
        private readonly long _nextTicket;
        private bool _spent, _inside, _held;

        internal EmbeddedUnityQaConnectOnce(object link, long nextTicket)
        { _link = link; _nextTicket = nextTicket; }

        private bool AtExpectedCut(object link, long priorTicket) =>
            _link != null && ReferenceEquals(_link, link) && _nextTicket > 0L && priorTicket == _nextTicket - 1L;

        internal bool TryBegin(object link, long priorTicket)
        {
            if (_spent || !AtExpectedCut(link, priorTicket)) return false;
            _spent = _inside = true;
            return true;
        }

        internal bool TryHoldReset(object link, long priorTicket)
        {
            if (!_inside || _held || !AtExpectedCut(link, priorTicket)) return false;
            _held = true;
            return true;
        }

        internal bool CanInvoke(object link, long priorTicket) =>
            _inside && _held && AtExpectedCut(link, priorTicket);

        internal void End(object link)
        {
            if (ReferenceEquals(_link, link)) _inside = false;
        }
    }

    public sealed partial class EmbeddedHostController
    {
        private bool OwnsPrivateQaCanonicalReset(PrivateQaOwnerLink link, DedicatedClientSession client) =>
            client != null && client.State == DedicatedClientState.Idle &&
            IsPrivateUnityQaOfferLinkObservable(link) && ReferenceEquals(link.Preparation.Client, client) &&
            !_running && _host == null && _transport == null &&
            _startCandidates.TryDescribeUnityQaOrdinaryPort(link.Preparation.Candidate, out int port) && port == link.Port;

        internal bool TryClaimPrivateQaCanonicalConnect(PrivateQaOwnerLink link, DedicatedClientSession client)
        {
            if (!CanAdvancePrivateUnityQaOrdinary(link?.Preparation, link?.Attempt) ||
                !OwnsPrivateQaCanonicalReset(link, client)) return false;
            if (!client.HasPrivateQaPinnedCachedIdentity(link.Preparation.Pin))
            {
                TryCancelPrivateUnityQaOwner(link.Preparation);
                return false;
            }
            return OwnsPrivateQaCanonicalReset(link, client) &&
                link.CanonicalConnect.TryBegin(link, client.JoinTicket);
        }

        internal bool TryHoldExactPrivateQaCandidateDuringCanonicalReset(PrivateQaOwnerLink link,
            DedicatedClientSession client) =>
            OwnsPrivateQaCanonicalReset(link, client) && link.CanonicalConnect.TryHoldReset(link, client.JoinTicket);

        internal bool CanInvokePrivateQaCanonicalConnect(PrivateQaOwnerLink link, DedicatedClientSession client) =>
            OwnsPrivateQaCanonicalReset(link, client) && link.CanonicalConnect.CanInvoke(link, client.JoinTicket) &&
            client.HasPrivateQaPinnedCachedIdentity(link.Preparation.Pin) &&
            OwnsPrivateQaCanonicalReset(link, client);
    }

    public sealed partial class DedicatedClientSession
    {
        // Cold caches deliberately refuse. The common EnsureIdentityLoaded
        // would otherwise load/create on first use; QA cannot introduce that.
        internal bool HasPrivateQaPinnedCachedIdentity(EmbeddedUnityQaOwnerPin pin) =>
            pin != null && MatchesPrivateQaCachedIdentityAndSlot(pin) &&
            TryPinPrivateUnityOwner(out var present) && pin.Matches(present);

        private bool MatchesPrivateQaCachedIdentityAndSlot(EmbeddedUnityQaOwnerPin pin) =>
            pin != null && pin.Slot == LocalInstanceSlot.CurrentSlot &&
            _identity?.PlayerId == pin.PlayerId && _identity?.PublicKey?.Length == 32 &&
            string.Equals(IdentityCrypto.ToHex(_identity.PublicKey), pin.PublicKey, StringComparison.Ordinal);

        internal bool IsExactPrivateQaCanonicalConnect(EmbeddedHostController.PrivateQaOwnerLink link) =>
            link != null && ReferenceEquals(this, link.Preparation.Client) && _net?.IsRunning == true &&
            _serverPeer != null && JoinTicket == link.Ticket && Port == link.Port &&
            IsolatedUnityQa.IsNumericFixtureEndpoint(Host) && IPAddress.Loopback.Equals(_serverPeer.Address) &&
            _serverPeer.Port == link.Port;

        internal bool HasPrivateQaCanonicalConnectStarted(EmbeddedHostController.PrivateQaOwnerLink link) =>
            State == DedicatedClientState.Connecting && IsExactPrivateQaCanonicalConnect(link) &&
            !IsLocalEmbeddedOwner && !SkipDiskStageForLocalHost && _coopSlot == CoopSettingsLogic.DedicatedCoopSaveSlot &&
            MatchesPrivateQaCachedIdentityAndSlot(link.Preparation.Pin);
    }

    public sealed partial class CoopBehaviour
    {
        private EmbeddedHostController.PrivateQaOwnerLink _privateOwnerJoin;

        private bool IsPrivateOwnerTarget(JoinTarget target) =>
            target != null && ReferenceEquals(_privateOwnerJoin?.Target, target);

        private void ForgetPrivateOwnerJoin(EmbeddedHostController.PrivateQaOwnerLink link)
        {
            if (link == null || !ReferenceEquals(_privateOwnerJoin, link)) return;
            _privateOwnerJoin = null;
            link.GuestObservation.RetireOwner(link);
            link.GuestPlan.ForgetOwner(link);
            if (ReferenceEquals(_activeJoinTarget, link.Target)) _activeJoinTarget = null;
            if (ReferenceEquals(_retryJoinTarget, link.Target)) _retryJoinTarget = null;
            if (ReferenceEquals(_loadedDedicatedTarget, link.Target)) _loadedDedicatedTarget = null;
            if (_activeJoinTarget != null || _retryJoinTarget != null) return;
            _dedicatedPasscode = "";
            NeedsPasscodePrompt = PasscodePromptWrongAttempt = false;
        }

        // Connect may throw before creating a peer or fail synchronously through
        // OnJoinFinished. The latter already ran TeardownSession and detached us.
        private void RollbackPrivateOwnerConnect(EmbeddedHostController.PrivateQaOwnerLink link)
        {
            if (!ReferenceEquals(_privateOwnerJoin, link)) return;
            var client = link.Preparation.Client;
            if (!ReferenceEquals(Dedicated, client) ||
                (client.JoinTicket != link.Ticket && client.JoinTicket != link.Ticket - 1L) ||
                (_activeJoinTarget != null && !IsPrivateOwnerTarget(_activeJoinTarget)) ||
                (_retryJoinTarget != null && !IsPrivateOwnerTarget(_retryJoinTarget))) return;
            ForgetPrivateOwnerJoin(link);
            _sessionIsDedicated = false;
            try
            {
                if (client.JoinTicket == link.Ticket)
                    client.Stop("private-ordinary-connect-not-current", failed: false);
            }
            finally { Mods?.Reset(); }
        }

        // Reuse the ordinary client entry without a privileged connection.
        internal bool TryStartPrivateUnityQaCanonicalConnect(EmbeddedHostController.PrivateQaOwnerLink link,
            string passcode)
        {
            var host = EmbeddedHost;
            var client = Dedicated;
            if (link == null || !ReferenceEquals(link.Preparation.Client, client) || !CanStartPrivateOwner() ||
                host?.TryClaimPrivateQaCanonicalConnect(link, client) != true) return false;

            bool started = false;
            try
            {
                StartDedicatedClientSessionCore("127.0.0.1", link.Port, passcode, preserveReconnect: false,
                    privateQaLink: link);
                return started = ReferenceEquals(_privateOwnerJoin, link) &&
                    ReferenceEquals(EmbeddedHost, host) && ReferenceEquals(Dedicated, client) &&
                    host.IsPrivateUnityQaOfferLinkObservable(link) && client.HasPrivateQaCanonicalConnectStarted(link);
            }
            finally
            {
                link.CanonicalConnect.End(link);
                if (!started)
                {
                    try { RollbackPrivateOwnerConnect(link); }
                    finally { host.TryCancelPrivateUnityQaOwner(link.Preparation); }
                }
            }
        }
    }
}
#endif
