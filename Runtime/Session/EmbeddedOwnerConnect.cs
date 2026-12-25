using System;
using System.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    // One synchronous use; this holds no socket, session, or authority.
    internal sealed class EmbeddedOwnerConnectOnce
    {
        private readonly object _link;
        private readonly long _nextTicket;
        private bool _spent, _inside, _held;

        internal EmbeddedOwnerConnectOnce(object link, long nextTicket)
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
        internal abstract partial class OwnerLink
        {
            internal readonly OwnerPreparation Owner;
            internal readonly EmbeddedOwnerAttempt Attempt;
            internal readonly int Port;
            internal readonly long Ticket;
            internal readonly EmbeddedOwnerConnectOnce CanonicalConnect;
            internal JoinTarget Target;
            internal bool Published;

            protected OwnerLink(OwnerPreparation owner, EmbeddedOwnerAttempt attempt, int port, long ticket)
            {
                Owner = owner;
                Attempt = attempt;
                Port = port;
                Ticket = ticket;
                CanonicalConnect = new EmbeddedOwnerConnectOnce(this, ticket);
            }

            internal abstract bool IsCurrent(EmbeddedHostController host);
            internal abstract bool HasSelectedIdentity(DedicatedClientSession client);
            internal abstract bool MatchesCachedIdentity(DedicatedClientSession client);
            internal abstract bool MatchesApproval(EmbeddedHostController host);
            internal abstract bool HasPublishedRoute(EmbeddedHostController host);
            internal bool Polling { get; private set; }
            protected abstract bool PollCore(EmbeddedHostController host);
            internal bool Poll(EmbeddedHostController host)
            {
                if (Polling) return false;
                Polling = true;
                try { return PollCore(host); }
                finally { Polling = false; }
            }
            internal virtual void AfterPoll(CoopBehaviour coop) { }
            internal virtual void Forget() { }
        }

        private bool OwnsOwnerReset(OwnerLink link, DedicatedClientSession client)
        {
            if (client == null || client.State != DedicatedClientState.Idle || link == null ||
                _running || _host != null || _transport != null || _ownerPort <= 0 || _ownerPort != link.Port ||
                !IsCurrentOwnerPreparation(link.Owner) || !ReferenceEquals(link.Attempt, _ownerAttempt) ||
                !link.Attempt.IsObservable(link.Owner)) return false;
            if (IsPendingOwnerReconnect(link))
                return ReferenceEquals(client, link.Owner.Client) && client.JoinTicket == link.Ticket - 1 &&
                    OwnerReconnect.RemainingSeconds > 0;
            return ReferenceEquals(_activeOwnerLink, link) && link.IsCurrent(this) && link.Owner.CanConnectNext(client);
        }

        internal bool TryClaimOwnerConnect(OwnerLink link, DedicatedClientSession client)
        {
            if (!CanAdvanceOwnerAttempt(link?.Owner, link?.Attempt) ||
                !OwnsOwnerReset(link, client)) return false;
            if (!link.HasSelectedIdentity(client))
            {
                TryCancelOwnerPreparation(link.Owner);
                return false;
            }
            return OwnsOwnerReset(link, client) &&
                link.CanonicalConnect.TryBegin(link, client.JoinTicket);
        }

        internal bool TryHoldOwnerDuringReset(OwnerLink link,
            DedicatedClientSession client) =>
            OwnsOwnerReset(link, client) && link.CanonicalConnect.TryHoldReset(link, client.JoinTicket);

        internal bool CanInvokeOwnerConnect(OwnerLink link, DedicatedClientSession client) =>
            OwnsOwnerReset(link, client) && link.CanonicalConnect.CanInvoke(link, client.JoinTicket) &&
            link.HasSelectedIdentity(client) &&
            OwnsOwnerReset(link, client);
    }

    public sealed partial class DedicatedClientSession
    {
        internal bool IsExactOwnerConnect(EmbeddedHostController.OwnerLink link) =>
            link != null && ReferenceEquals(this, link.Owner.Client) && _net?.IsRunning == true &&
            _serverPeer != null && JoinTicket == link.Ticket && Port == link.Port &&
            Host == "127.0.0.1" && IPAddress.Loopback.Equals(_serverPeer.Address) &&
            _serverPeer.Port == link.Port;

        internal bool HasOwnerConnectStarted(EmbeddedHostController.OwnerLink link) =>
            State == DedicatedClientState.Connecting && IsExactOwnerConnect(link) &&
            !IsLocalEmbeddedOwner && !SkipDiskStageForLocalHost && _coopSlot == CoopSettingsLogic.DedicatedCoopSaveSlot &&
            link.MatchesCachedIdentity(this);
    }

    public sealed partial class CoopBehaviour
    {
        private EmbeddedHostController.OwnerLink _ownerJoin;

        private bool IsOwnerTarget(JoinTarget target) =>
            target != null && ReferenceEquals(_ownerJoin?.Target, target);

        private void ForgetOwnerJoin(EmbeddedHostController.OwnerLink link)
        {
            if (link == null || !ReferenceEquals(_ownerJoin, link)) return;
            _ownerJoin = null;
            link.Forget();
            if (ReferenceEquals(_activeJoinTarget, link.Target)) _activeJoinTarget = null;
            if (ReferenceEquals(_retryJoinTarget, link.Target)) _retryJoinTarget = null;
            if (ReferenceEquals(_loadedDedicatedTarget, link.Target)) _loadedDedicatedTarget = null;
            if (_activeJoinTarget != null || _retryJoinTarget != null ||
                (_sessionJoinTarget != null && !ReferenceEquals(_sessionJoinTarget, link.Target))) return;
            _dedicatedPasscode = "";
            ClearJoinPrompts();
        }

        // Connect may throw before creating a peer or fail synchronously through
        // OnJoinFinished. The latter already ran TeardownSession and detached us.
        private void RollbackOwnerConnect(EmbeddedHostController.OwnerLink link)
        {
            if (!ReferenceEquals(_ownerJoin, link)) return;
            var client = link.Owner.Client;
            if (!ReferenceEquals(Dedicated, client) ||
                (client.JoinTicket != link.Ticket && client.JoinTicket != link.Ticket - 1L) ||
                (_activeJoinTarget != null && !IsOwnerTarget(_activeJoinTarget)) ||
                (_retryJoinTarget != null && !IsOwnerTarget(_retryJoinTarget)) ||
                (_sessionJoinTarget != null && !IsOwnerTarget(_sessionJoinTarget)))
            {
                ForgetOwnerJoin(link);
                return;
            }
            ForgetOwnerJoin(link);
            _sessionIsDedicated = false;
            try
            {
                if (client.JoinTicket == link.Ticket)
                    client.Stop("embedded-owner-connect-not-current", failed: false);
            }
            finally { Mods?.Reset(); }
        }

        // A prepared selection is single use. Re-entry must not retire an
        // attempt that was already started by another invocation.
        private bool TryStartPreparedOwner(EmbeddedHostController host,
            EmbeddedHostController.OwnerPreparation preparation, string passcode,
            SaveContainer ownerPersonalSource = null, int nativeQuestCount = 0)
        {
            if (host == null || preparation == null) return false;
            var client = preparation.Client;
            bool CurrentChoice() => ReferenceEquals(EmbeddedHost, host) && ReferenceEquals(Dedicated, client) &&
                preparation.CanConnectNext(client) && CanStartOwner();
            if (!CurrentChoice() || !host.TryStartOwnerListener(preparation, out var attempt, out int port))
            {
                host.CancelUnstartedOwnerPreparation(preparation);
                return false;
            }
            bool started = false;
            try
            {
                if (!CurrentChoice()) return false;
                var link = preparation.StageLink(host, attempt, port, preparation.ConnectTicket);
                if (link == null || !ReferenceEquals(link.Owner, preparation) || !ReferenceEquals(link.Attempt, attempt) ||
                    link.Port != port || link.Ticket != preparation.ConnectTicket || !CurrentChoice() ||
                    !host.TryOwnStagedOwnerLink(link)) return false;
                return started = TryConnectEmbeddedOwner(link, passcode, ownerPersonalSource, nativeQuestCount);
            }
            finally
            {
                if (!started) host.TryCancelOwnerPreparation(preparation);
            }
        }

        // Reuse the ordinary client entry without a privileged connection.
        private bool TryConnectEmbeddedOwner(EmbeddedHostController.OwnerLink link,
            string passcode, SaveContainer ownerPersonalSource, int nativeQuestCount)
        {
            var host = EmbeddedHost;
            var client = Dedicated;
            if (link == null || !ReferenceEquals(link.Owner.Client, client) || !CanStartOwner() ||
                host?.TryClaimOwnerConnect(link, client) != true) return false;

            bool started = false;
            try
            {
                link.Owner.SessionPasscode = passcode;
                StartDedicatedClientSessionCore("127.0.0.1", link.Port, passcode, preserveReconnect: false,
                    ownerLink: link);
                bool connected = ReferenceEquals(_ownerJoin, link) &&
                    ReferenceEquals(EmbeddedHost, host) && ReferenceEquals(Dedicated, client) &&
                    link.IsCurrent(host) && client.HasOwnerConnectStarted(link) &&
                    link.TryArmLocalGuestAdmission(host);
                if (!connected) return false;
                if (ownerPersonalSource != null)
                {
                    var world = link.Owner.Candidate.Selection.OwnedWorld;
                    if (world == null || world.IsNew || world.Epoch == 0) return false;
                    client.Bootstrap.BindCanonicalOwnerPersonalSource(ownerPersonalSource, world.WorldId, world.Epoch,
                        nativeQuestCount, () => ReferenceEquals(_ownerJoin, link) && ReferenceEquals(EmbeddedHost, host) &&
                        ReferenceEquals(Dedicated, client) && link.IsCurrent(host) && link.MatchesApproval(host) &&
                        client.IsExactOwnerConnect(link) && client.PlayerId == link.Owner.Profile.PlayerId &&
                        client.WorldId == world.WorldId && client.WorldEpoch == world.Epoch);
                    if (_startingHostThisGamePose != null)
                        client.Bootstrap.BindHostThisGameResumePose(ownerPersonalSource, _startingHostThisGamePose);
                }
                return started = true;
            }
            finally
            {
                link.CanonicalConnect.End(link);
                if (!started) RollbackOwnerConnect(link);
            }
        }

        private bool IsOwnerAtIdleTitle() =>
            ReferenceEquals(Instance, this) && EmbeddedHost != null && Dedicated?.State == DedicatedClientState.Idle &&
            _ownerJoin == null && _activeJoinTarget == null && _sessionJoinTarget == null &&
            _retryJoinTarget == null && _pendingWorldJoin == null && !_leavingWorld && !_waitingForOwnSave &&
            !_inHostWorldCopy && !_sessionIsDedicated && !_clientCoopWorldLoaded && !_fastReconnectFallbackPending &&
            !_discardDedicatedWorldOnLoadEnd && !GameState.playing && !GameState.currentlyLoading && !GameState.recovering;

        private bool CanStartOwner() =>
            IsOwnerAtIdleTitle() && !SessionBlocked() && !RestartPending();

        private bool TryPublishOwnerJoin(EmbeddedHostController.OwnerLink link)
        {
            if (link == null) return false;
            var host = EmbeddedHost;
            bool Current() => host != null && ReferenceEquals(EmbeddedHost, host) && ReferenceEquals(_ownerJoin, link) &&
                IsOwnerTarget(_activeJoinTarget) && ReferenceEquals(Dedicated, link.Owner.Client) &&
                Dedicated.HasPublishedWorldSession && Dedicated.IsExactOwnerConnect(link);
            if (!Current() || !link.MatchesApproval(host) || !Current() ||
                !host.TryPublishOwner(link.Owner, link.Attempt, link.Ticket, link.Port)) return false;
            link.Published = true;
            return true;
        }

        internal bool EmbeddedOwnerPlaying =>
            _ownerJoin?.Published == true && _clientCoopWorldLoaded &&
            IsOwnerTarget(_sessionJoinTarget) && ReferenceEquals(Dedicated, _ownerJoin.Owner.Client) &&
            Dedicated.HasPublishedWorldSession && Dedicated.IsExactOwnerConnect(_ownerJoin) &&
            EmbeddedHost != null && _ownerJoin.IsCurrent(EmbeddedHost);

        // The normal Unity receive batch polls the client exactly once, after
        // this server step. Do not start a second client poll or a background loop.
        private void PumpEmbeddedOwnerServer()
        {
            var link = _ownerJoin;
            if (link == null || link.Polling || !link.GuestAdmissionReadyToPoll) return;
            if (OwnerReconnectActive)
            {
                PumpOwnerReconnect(link);
                return;
            }
            bool healthy = false;
            try
            {
                if (!ReferenceEquals(Dedicated, link.Owner.Client) || Dedicated.JoinTicket != link.Ticket) return;
                bool connected = Dedicated.IsActive && Dedicated.IsExactOwnerConnect(link);
                if ((!connected && !link.Published) || !link.Poll(EmbeddedHost)) return;
                healthy = connected && (!link.Published || (EmbeddedOwnerPlaying && link.HasPublishedRoute(EmbeddedHost)));
                if (!healthy && link.Published && Dedicated.IsActive)
                    healthy = TryRecoverLostOwner(link);
            }
            finally
            {
                try
                {
                    if (!healthy && EmbeddedHost?.RecoveryRequired != true) AbortOwnerSession(link);
                }
                finally { link.AfterPoll(this); }
            }
        }

        private void AbortOwnerSession(EmbeddedHostController.OwnerLink link)
        {
            if (!ReferenceEquals(_ownerJoin, link)) return;
            if (ReferenceEquals(Dedicated, link.Owner.Client) && Dedicated.JoinTicket == link.Ticket &&
                (IsOwnerTarget(_activeJoinTarget) || IsOwnerTarget(_sessionJoinTarget)))
                HandleDedicatedDisconnected("The Embedded owner session could not be maintained.");
            else
            {
                ForgetOwnerJoin(link);
                EmbeddedHost?.TryCancelOwnerPreparation(link.Owner);
            }
        }
    }
}
