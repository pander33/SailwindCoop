using System;
using System.Net;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        // Dormant Steam Relay lifecycle owned by EmbeddedHostController.
        // Never allocates sockets, never references Steamworks in signatures, and never grants owner/operator rights.
        private readonly EmbeddedRelayLifetime _relayLifetime = new EmbeddedRelayLifetime();
        private EmbeddedStartCandidates.Ticket _relayTicket;
        private EmbeddedRelayLifetime.Attempt _relayAttempt;
        private EmbeddedRelayLifetime.OwnerPermit _relayPermit;
        private bool _relayOnly;
#if EMBEDDED_HOST
        // An explicitly failed first native listen is not a lost running carrier.
        private EmbeddedRelayLifetime.Attempt _neverOpenedMixedRelay;
#endif

        internal bool HasStagedSteamRelay => _relayAttempt != null && _relayTicket != null;

        private bool IsSteamRelayAdvertising =>
            !_disposed && !RecoveryRequired && _relayPermit != null &&
#if EMBEDDED_HOST
            PrivateListenerAvailable() &&
#endif
            _relayLifetime.MayAdvertise(_relayPermit);

        internal bool TryStageSteamRelay(EmbeddedStartCandidates.Ticket ticket, int boundPort,
            EmbeddedGuestAdmission admission, bool relayOnly,
            Func<IPEndPoint, EmbeddedRelayAdapter> adapterFactory = null,
            Func<EmbeddedRelayAdapter.Binding, bool> guestPolicy = null)
        {
            if (_disposed || RecoveryRequired || ticket == null || boundPort <= 0 || boundPort > ushort.MaxValue ||
                admission == null || _relayAttempt != null || _relayTicket != null)
                return false;
            if (!_startCandidates.TryObserveBoundSocket(ticket, boundPort, out var socketOpen)) return false;
            // Direct guests may be open in a mixed world, but its Relay guests must have an explicit policy.
            if (!relayOnly && _startCandidates.IsBoundEmbeddedLan(ticket) && guestPolicy == null) return false;

            // The carrier outlives the running world: after the final save it still delivers the farewell.
            bool WorldAlive() => ReferenceEquals(_relayTicket, ticket) && socketOpen();
            bool MayAcceptNew() => !_disposed && !RecoveryRequired && WorldAlive() && !_menuStopInProgress &&
                _startCandidates.CanAcceptEmbeddedRelayGuests(ticket);

            Func<EmbeddedRelayAdapter> create = () =>
            {
                var ep = new IPEndPoint(IPAddress.Loopback, boundPort);
                return adapterFactory != null
                    ? adapterFactory(ep)
                    : EmbeddedRelayAdapter.ForLoopbackWorld(ep, worldMtuOverride: 0);
            };

            // Assign _relayTicket BEFORE TryStage because EmbeddedRelayLifetime.TryStage
            // synchronously evaluates WorldAlive() before returning. Roll back atomically on any failure.
            _relayTicket = ticket;
            _relayOnly = relayOnly;
            _steamFriendsOnly = relayOnly;
            bool committed = false;
            try
            {
                if (!_relayLifetime.TryStage(ticket, WorldAlive, MayAcceptNew, create, out var attempt))
                    return false;
                _relayAttempt = attempt;

                var sources = new EmbeddedRelayGuestSources(_relayLifetime, attempt,
                    () => ReferenceEquals(_relayAttempt, attempt),
                    () => !relayOnly && !_relayOnly && !_steamFriendsOnly,
                    ResolveRelayGuestPolicy(relayOnly, guestPolicy), relayOnly ? null : StartDirectGuestScope(ticket));
                bool ClassifyGuest(IPAddress address, int port, out EmbeddedGuestAdmission.GuestTransportLease lease)
                {
#if EMBEDDED_HOST
                    var ip = address?.IsIPv4MappedToIPv6 == true ? address.MapToIPv4() : address;
                    bool LocalFallbackCurrent() => !_disposed && !RecoveryRequired && !relayOnly && !_relayOnly && !_steamFriendsOnly &&
                        ReferenceEquals(_neverOpenedMixedRelay, attempt) && ReferenceEquals(_relayAttempt, attempt) &&
                        ReferenceEquals(_relayTicket, ticket) && _nativeRelayRequested && _nativeRelayListener == null;
                    if (ip != null && IPAddress.IsLoopback(ip) && LocalFallbackCurrent())
                    {
                        lease = default;
                        if (port <= 0 || port > ushort.MaxValue) return false;
                        // Normally this carrier never owned a route. Do not let a known or retired
                        // Relay endpoint take the direct path even if a transport callback misfires.
                        var origin = _relayLifetime.ClassifySource(attempt, new IPEndPoint(ip, port), out _);
                        if (origin == EmbeddedRelayOrigin.Current || origin == EmbeddedRelayOrigin.Retired) return false;
                        lease = new EmbeddedGuestAdmission.GuestTransportLease(false, LocalFallbackCurrent);
                        return true;
                    }
#endif
                    // All ordinary traffic, including non-loopback LAN/WAN, retains the installed source policy.
                    return sources.Classify(address, port, out lease);
                }
                if (!admission.TryInstallGuestSourceClassifier(ticket, ClassifyGuest))
                    return false;

                committed = true;
                return true;
            }
            finally
            {
                if (!committed)
                {
                    _relayPermit = null;
                    _relayAttempt = null;
                    _relayTicket = null;
                    _relayOnly = false;
                    _steamFriendsOnly = false;
                    _relayLifetime.RetireTicket(ticket);
                }
            }
        }

        // Friends only without a friend check must not silently admit everyone.
        internal static Func<EmbeddedRelayAdapter.Binding, bool> ResolveRelayGuestPolicy(bool relayOnly,
            Func<EmbeddedRelayAdapter.Binding, bool> guestPolicy) => guestPolicy ?? (_ => !relayOnly);

        internal bool TryConfirmPublishedOwnerRelay(OwnerLink link, Func<bool> publishedRouteCurrent)
        {
            if (!HasStagedSteamRelay) return true; // Relay not enabled for this start.
            if (link == null || !link.Published || publishedRouteCurrent == null ||
                !ReferenceEquals(_activeOwnerLink, link) ||
                !ReferenceEquals(_relayTicket, link.Owner.Candidate) ||
                _relayAttempt == null)
                return false;

            var prior = _relayPermit;
            if (prior != null && link.Ticket <= prior.JoinGeneration)
                return false;

            if (!_relayLifetime.TryConfirmPublishedOwner(_relayAttempt, link.Ticket, publishedRouteCurrent, out var permit))
                return false;
#if EMBEDDED_HOST
            RetireRelayInvitePreview();
#endif
            _relayPermit = permit;
            return true;
        }

        internal bool WithdrawSteamRelayOwner(OwnerLink link)
        {
            var permit = _relayPermit;
            if (permit == null || link == null ||
                !ReferenceEquals(_relayTicket, link.Owner?.Candidate) ||
                permit.JoinGeneration != link.Ticket)
                return false;
            _relayPermit = null;
#if EMBEDDED_HOST
            RetireRelayInvitePreview();
#endif
            return _relayLifetime.WithdrawOwner(permit);
        }

        internal void RetireSteamRelay(EmbeddedStartCandidates.Ticket ticket)
        {
            if (ticket == null || !ReferenceEquals(_relayTicket, ticket)) return;
#if EMBEDDED_HOST
            RetireRelayInvitePreview();
            _neverOpenedMixedRelay = null;
            DepartPrivateRelay(_relayAttempt);
#endif
            var permit = _relayPermit;
            _relayPermit = null;
            _relayAttempt = null;
            _relayTicket = null;
            _relayOnly = false;
            _steamFriendsOnly = false;
            try
            {
                if (permit != null) _relayLifetime.WithdrawOwner(permit);
            }
            finally
            {
                _relayLifetime.RetireTicket(ticket);
            }
        }

        internal void PumpSteamRelayToWorld(OwnerLink link)
        {
            var attempt = _relayAttempt;
            if (attempt == null || link == null || !ReferenceEquals(_relayTicket, link.Owner.Candidate) ||
                !_startCandidates.TryDescribeOwnerLoopback(_relayTicket, out _)) return; // Nothing enters a draining world.
#if EMBEDDED_HOST
            PollPrivateRelayListener(link);
            if (!ReferenceEquals(attempt, _relayAttempt)) return;
#endif
            _relayLifetime.PumpToWorld(attempt);
        }

        internal void FlushSteamRelayToGuests(OwnerLink link)
        {
            var attempt = _relayAttempt;
            if (attempt == null || link == null || !ReferenceEquals(_relayTicket, link.Owner.Candidate)) return;
            _relayLifetime.FlushToGuests(attempt);
        }

        internal bool TryGetActiveRelayPermit(OwnerLink link, out EmbeddedRelayLifetime lifetime,
            out EmbeddedRelayLifetime.OwnerPermit permit)
        {
            lifetime = null;
            permit = null;
            var current = _relayPermit;
            if (link == null || current == null ||
#if EMBEDDED_HOST
                !PrivateListenerAvailable() ||
#endif
                !ReferenceEquals(_activeOwnerLink, link) ||
                !ReferenceEquals(_relayTicket, link.Owner?.Candidate) ||
                current.JoinGeneration != link.Ticket ||
                !_relayLifetime.MayAdvertise(current))
                return false;
            lifetime = _relayLifetime;
            permit = current;
            return true;
        }

        internal bool TryRegisterSteamRelayGuest(OwnerLink link, IEmbeddedRelayPeer peer,
            EmbeddedRelayAdapter.Binding previous, Func<bool> mayAdmitGuest, out EmbeddedRelayAdapter.Binding binding)
        {
            binding = null;
            if (peer == null || mayAdmitGuest == null ||
                !TryGetActiveRelayPermit(link, out var lifetime, out var permit))
                return false;
            return lifetime.TryRegisterGuest(permit, peer, previous, mayAdmitGuest, out binding);
        }

        internal bool ForwardSteamRelayGuestDatagram(OwnerLink link, EmbeddedRelayAdapter.Binding binding,
            IEmbeddedRelayPeer sender, byte[] datagram, int length)
        {
            var attempt = _relayAttempt;
            return attempt != null && link != null && ReferenceEquals(_relayTicket, link.Owner.Candidate) &&
                _relayLifetime.FromGuest(attempt, binding, sender, datagram, length);
        }

        internal bool RetireSteamRelayGuest(OwnerLink link, EmbeddedRelayAdapter.Binding binding)
        {
            var attempt = _relayAttempt;
            return attempt != null && link != null && ReferenceEquals(_relayTicket, link.Owner.Candidate) &&
                _relayLifetime.RetireGuest(attempt, binding);
        }

        internal bool TryGetEmbeddedSteamRelayInvite(ulong ownerSteamId, int virtualPort, out string connectLink)
        {
            connectLink = "";
            if (!IsSteamRelayAdvertising || ownerSteamId == 0UL || (uint)virtualPort > ushort.MaxValue)
                return false;
            try
            {
                connectLink = SteamJoinLink.FormatEmbeddedRelay(ownerSteamId, virtualPort);
                return true;
            }
            catch (ArgumentOutOfRangeException) { return false; }
        }
    }
}
