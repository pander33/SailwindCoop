using System;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        internal readonly EmbeddedOwnerReconnectPolicy OwnerReconnect = new EmbeddedOwnerReconnectPolicy();
        private OwnerLink _pendingOwnerReconnect;
        private long _lastOwnerReconnectTicket;
        internal OwnerLink PendingOwnerReconnect => _pendingOwnerReconnect;

        // The published link keeps polling the original listener. A replacement can
        // reserve the owner's seat but cannot control the world until its live grant.
        internal bool IsPendingOwnerReconnect(OwnerLink link) =>
            link != null && ReferenceEquals(link, _pendingOwnerReconnect) &&
            OwnerReconnect.Phase == EmbeddedOwnerReconnectPhase.Recovering &&
            ReferenceEquals(link.Owner, _activeOwnerLink?.Owner) && ReferenceEquals(link.Attempt, _ownerAttempt) &&
            link.Port == _ownerPort && link.Ticket > _publishedOwnerTicket &&
            !RecoveryRequired && !_menuStopInProgress && !_releasing && _activeOwnerLink.IsCurrent(this);

        internal OwnerLink StageOwnerReconnect(OwnerLink previous)
        {
            if (!(previous is StandardOwnerLink) || !ReferenceEquals(previous, _activeOwnerLink) ||
                _pendingOwnerReconnect != null || !OwnerReconnect.CanRetry || previous.Owner.Client.IsActive ||
                !previous.MatchesApproval(this) || !previous.HasSelectedIdentity(previous.Owner.Client) ||
                previous.Owner.Client.JoinTicket != _lastOwnerReconnectTicket || _lastOwnerReconnectTicket == long.MaxValue)
                return null;
            _lastOwnerReconnectTicket = previous.Owner.Client.NextJoinTicket;
            return _pendingOwnerReconnect = new StandardOwnerLink(previous.Owner, previous.Attempt,
                previous.Port, _lastOwnerReconnectTicket);
        }

        internal void RetirePendingOwnerReconnect()
        {
            var pending = _pendingOwnerReconnect;
            _pendingOwnerReconnect = null;
            pending?.RetireLocalGuestAdmission();
        }

        private bool HasVerifiedPublishedCanonicalOwner(DedicatedClientSession client,
            out EmbeddedStartCandidates.Ticket ticket)
        {
            ticket = null;
            if (_disposed || RecoveryRequired || _releasing || _menuStopInProgress ||
                OwnerReconnect.Phase != EmbeddedOwnerReconnectPhase.Idle || !_startCandidates.HasCandidate)
                return false;
            var link = _activeOwnerLink;
            long publishedTicket = _publishedOwnerTicket;
            if (link == null || !link.Published || publishedTicket <= 0L || link.Ticket != publishedTicket ||
                link.Port != _ownerPort || _ownerPort <= 0 ||
                !ReferenceEquals(_ownerAttempt, link.Attempt) || !IsCurrentOwnerPreparation(link.Owner) ||
                !ReferenceEquals(client, link.Owner.Client) ||
                !link.IsCurrent(this) || !link.MatchesApproval(this))
                return false;
            if (!MatchesOwnerRoute(link.Owner, publishedTicket, out var scope) || !scope.Equals(_publishedOwnerScope))
                return false;
            ticket = link.Owner.Candidate;
            return true;
        }

        internal bool UsesHostCrewWallet(DedicatedClientSession client, Guid crew, Guid player) =>
            HasVerifiedPublishedCanonicalOwner(client, out var ticket) && _startCandidates.UsesHostCrewWallet(ticket, crew, player);

        internal bool HasPublishedOwnerControls(DedicatedClientSession client) =>
            HasVerifiedPublishedCanonicalOwner(client, out _);

        internal bool TrySetCanonicalSessionLocked(DedicatedClientSession client, bool locked, out bool effectiveLocked)
        {
            effectiveLocked = false;
            if (!HasVerifiedPublishedCanonicalOwner(client, out var ticket))
                return false;
#if EMBEDDED_HOST
            if (locked) CloseRelayInvitePreviewOffer(_relayInvitePreviewOffer);
#endif
            return _startCandidates.TrySetSessionLocked(ticket, locked, out effectiveLocked);
        }

        internal bool TrySetCanonicalWorldPaused(DedicatedClientSession client, bool? paused, out bool effectivePaused)
        {
            effectivePaused = false;
            if (!HasVerifiedPublishedCanonicalOwner(client, out var ticket))
                return false;
            return _startCandidates.TrySetWorldPaused(ticket, paused, out effectivePaused);
        }

        internal bool TrySetCanonicalPassOutRecoverToPort(DedicatedClientSession client, bool? recoverToPort, out bool effective)
        {
            effective = false;
            if (!HasVerifiedPublishedCanonicalOwner(client, out var ticket))
                return false;
            return _startCandidates.TrySetPassOutRecoverToPort(ticket, recoverToPort, out effective);
        }

        internal bool TrySetCanonicalShopsOpenAtNight(DedicatedClientSession client, bool? open, out bool effective)
        {
            effective = false;
            if (!HasVerifiedPublishedCanonicalOwner(client, out var ticket))
                return false;
            return _startCandidates.TrySetShopsOpenAtNight(ticket, open, out effective);
        }

        internal bool TryWriteCanonicalCheckpoint(DedicatedClientSession client, out long generation, out string error)
        {
            generation = 0L;
            error = "The Embedded world is not in a published owner session.";
            if (!HasVerifiedPublishedCanonicalOwner(client, out var ticket))
                return false;
            if (_startCandidates.TryWriteCheckpoint(ticket, out generation, out bool recoveryRequired, out error))
                return true;
            if (recoveryRequired)
            {
                RequireRecovery(ticket.WorldDirectory, error);
                try { TryCancelCanonicalCandidate(ticket); }
                catch (Exception e) { RequireRecovery(ticket.WorldDirectory, e.Message); }
            }
            return false;
        }

        internal bool TryBeginOwnerReconnectWindow(OwnerLink link,
            double graceSeconds = EmbeddedOwnerReconnectPolicy.DefaultGraceSeconds)
        {
            if (_disposed || RecoveryRequired || _releasing || _menuStopInProgress || !(link is StandardOwnerLink) ||
                !link.Published || _publishedOwnerTicket <= 0L || link.Ticket != _publishedOwnerTicket ||
                !ReferenceEquals(_activeOwnerLink, link) || !ReferenceEquals(_ownerAttempt, link.Attempt) ||
                !IsCurrentOwnerPreparation(link.Owner) || _ownerPort <= 0 || link.Port != _ownerPort ||
                !_publishedOwnerScope.IsValid)
                return false;

            if (!_startCandidates.TryReadOwnerWorldIdentity(link.Owner.Candidate, out string liveWorldId, out ulong liveEpoch) ||
                liveEpoch != _publishedOwnerScope.WorldEpoch)
                return false;

            bool loopbackOnly = !_startCandidates.IsBoundEmbeddedLan(link.Owner.Candidate);
            var status = _startCandidates.ReadHostStatus(ReadStatusOfShell(),
                EmbeddedHostStatus.Owner.LostPublishedRoute, privateLoopback: loopbackOnly);
            if (status.Stage != EmbeddedHostStage.RecoveringOwner)
                return false;

            var binding = new EmbeddedOwnerReconnectBinding(
                link.Owner.Candidate,
                liveWorldId,
                liveEpoch,
                _ownerPort,
                link.Owner.Profile?.PlayerId ?? Guid.Empty);
            if (!OwnerReconnect.BeginRecovery(binding, status.Locked, graceSeconds))
                return false;

            // Lock new guest admissions and withdraw Relay advertising while owner reconnects;
            // already-playing guests remain connected. Roll back policy if lock fails or throws.
            bool entered = false;
            try
            {
                if (!_startCandidates.TrySetSessionLocked(link.Owner.Candidate, locked: true, out bool effectiveLocked) ||
                    !effectiveLocked)
                    return false;
                WithdrawSteamRelayOwner(link);
                link.RetireLocalGuestAdmission();
                _lastOwnerReconnectTicket = link.Ticket;
                entered = true;
                return true;
            }
            finally
            {
                if (!entered) OwnerReconnect.Reset();
            }
        }

        // After CancelForStop or an expired window there is no owner route left for the
        // menu approval, so the ordinary save-and-exit cannot run. Save and stop here.
        internal bool TryFinishOwnerReconnectStop(out string error)
        {
            error = "There is no cancelled owner reconnect to finish.";
            if (_disposed || RecoveryRequired || _releasing || _menuStopInProgress ||
                !OwnerReconnect.TryReadStopTarget(out var target) ||
                !(target.CandidateToken is EmbeddedStartCandidates.Ticket ticket) || !_startCandidates.OwnsCandidate(ticket))
                return false;
            try
            {
                // Releasing the candidate writes the final checkpoint before it drops the writer lock.
                if (!TryCancelCanonicalCandidate(ticket)) return false;
            }
            catch (Exception e)
            {
                error = RecoveryRequired ? RecoveryMessage : e.Message;
                return false;
            }
            OwnerReconnect.Reset();
            error = "";
            return true;
        }

        internal bool TryConfirmOwnerReconnect(OwnerLink newLink, Func<bool> publishedScene)
        {
            if (_disposed || !IsPendingOwnerReconnect(newLink) ||
                !newLink.Published || newLink.Ticket <= _publishedOwnerTicket || _publishedOwnerTicket <= 0L ||
                !ReferenceEquals(_ownerAttempt, newLink.Attempt) || !IsCurrentOwnerPreparation(newLink.Owner) ||
                _ownerPort <= 0 || newLink.Port != _ownerPort)
                return false;

            var client = newLink.Owner.Client;
            if (client == null || newLink.Owner.Profile == null ||
                !newLink.Owner.Profile.VerifySelection(newLink.Owner.Candidate.Selection, CoopPaths.ProfileRoot) ||
                !client.HasCachedEmbeddedOwnerProfile(newLink.Owner.Profile) ||
                !client.TryReadPublishedOwnerRoute(newLink.Ticket, _ownerPort, out int localPort, out var scope) ||
                !scope.IsValid || scope.Run != _publishedOwnerScope.Run || scope.Session == _publishedOwnerScope.Session ||
                !_startCandidates.MatchesOwnerRoute(newLink.Owner.Candidate, _ownerPort, localPort,
                    client.PlayerId, client.WorldId, client.AssignedNetId, scope) ||
                !_startCandidates.HasLiveSelectedOwnerAccess(newLink.Owner.Candidate,
                    newLink.Owner.Profile.PlayerId, newLink.Owner.Profile.PublicKey) ||
                !_startCandidates.TryReadOwnerWorldIdentity(newLink.Owner.Candidate, out string liveWorldId, out ulong liveEpoch) ||
                liveEpoch != scope.WorldEpoch ||
                !string.Equals(liveWorldId, client.WorldId, StringComparison.Ordinal))
                return false;

            if (publishedScene == null || !publishedScene() || !IsPendingOwnerReconnect(newLink))
                return false;

            var binding = new EmbeddedOwnerReconnectBinding(
                newLink.Owner.Candidate,
                liveWorldId,
                liveEpoch,
                _ownerPort,
                newLink.Owner.Profile.PlayerId);
            if (!OwnerReconnect.MatchesRecoveryTarget(binding, out bool restoreLockedState))
                return false;

            var previousLink = _activeOwnerLink;
            long previousTicket = _publishedOwnerTicket;
            var previousScope = _publishedOwnerScope;

            _activeOwnerLink = newLink;
            _publishedOwnerTicket = newLink.Ticket;
            _publishedOwnerScope = scope;
            bool attemptedUnlock = false;
            bool committed = false;
            try
            {
                if (!newLink.IsCurrent(this) || !newLink.MatchesApproval(this) || !newLink.HasPublishedRoute(this))
                    return false;

                if (newLink.Owner.GuestAdmission != null)
                {
                    if (!newLink.TryPublishLocalGuestAdmission(this, publishedScene))
                        return false;
                }
                else if (HasStagedSteamRelay)
                {
                    bool RouteCurrent() => publishedScene() && !RecoveryRequired && newLink.Published &&
                        ReferenceEquals(_activeOwnerLink, newLink) && _publishedOwnerTicket == newLink.Ticket &&
                        scope.Equals(_publishedOwnerScope) && newLink.HasPublishedRoute(this);
                    if (!TryConfirmPublishedOwnerRelay(newLink, RouteCurrent))
                        return false;
                }

                attemptedUnlock = !restoreLockedState;
                if (!_startCandidates.TrySetSessionLocked(newLink.Owner.Candidate, restoreLockedState, out bool effectiveLocked) ||
                    effectiveLocked != restoreLockedState)
                    return false;

                if (!OwnerReconnect.ConfirmRecovered(binding, out _))
                    return false;

                _pendingOwnerReconnect = null;
                committed = true;
                return true;
            }
            finally
            {
                if (!committed)
                {
                    try
                    {
                        try
                        {
                            if (ReferenceEquals(_activeOwnerLink, newLink) &&
                                _publishedOwnerTicket == newLink.Ticket &&
                                IsCurrentOwnerPreparation(newLink.Owner))
                            {
                                _activeOwnerLink = previousLink;
                                _publishedOwnerTicket = previousTicket;
                                _publishedOwnerScope = previousScope;
                            }
                        }
                        finally
                        {
                            try { WithdrawSteamRelayOwner(newLink); }
                            finally { newLink.RetireLocalGuestAdmission(); }
                        }
                    }
                    finally
                    {
                        if (attemptedUnlock)
                            _startCandidates.TrySetSessionLocked(newLink.Owner.Candidate, locked: true, out _);
                    }
                }
            }
        }
    }
}
