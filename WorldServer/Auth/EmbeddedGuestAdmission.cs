using System;
using System.Collections.Generic;
using System.Net;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // One opt-in policy for an already opened Embedded world. These leases
    // reserve ordinary carrier slots; none authenticates an identity, edits an
    // access list, starts a socket or supplies a scoped gameplay grant.
    internal sealed class EmbeddedGuestAdmission
    {
        internal enum Admission { Reserved, Closed, Full }

        // Transport-origin proof for guest seats (e.g. Steam Relay binding or LAN rule).
        // Pure WorldServer contract: never depends on Steamworks or grants owner/admin rights.
        internal readonly struct GuestTransportLease
        {
            internal readonly bool IsRelay;
            internal readonly Func<bool> StillAllowed;
            // Optional direct address policy only. A Playing guest is independent of its owner's join ticket.
            internal readonly Func<bool> PlayingStillAllowed;

            internal GuestTransportLease(bool isRelay, Func<bool> stillAllowed, Func<bool> playingStillAllowed = null)
            {
                IsRelay = isRelay;
                StillAllowed = stillAllowed;
                PlayingStillAllowed = isRelay ? null : playingStillAllowed;
            }
        }

        internal delegate bool TryClassifyGuestSource(IPAddress address, int port, out GuestTransportLease lease);

        internal sealed class Owner
        {
            internal readonly object Link;
            internal readonly long Ticket;
            internal readonly int Port;
            internal readonly Func<bool> Current;
            internal Seat Seat;
            internal bool Sealed, WasPublished;

            internal Owner(object link, long ticket, int port, Func<bool> current)
            { Link = link; Ticket = ticket; Port = port; Current = current; }
        }

        internal sealed class Publication
        {
            internal readonly Owner Owner;
            internal readonly ScopedJoinKey Scope;
            internal readonly uint NetId;
            internal readonly Func<bool> Current;

            internal Publication(Owner owner, ScopedJoinKey scope, uint netId, Func<bool> current)
            { Owner = owner; Scope = scope; NetId = netId; Current = current; }
        }

        internal sealed class Seat
        {
            internal readonly Owner Owner;
            internal readonly Publication GuestsOf;
            internal readonly bool IsRelay;
            internal readonly Func<bool> TransportStillAllowed, PlayingStillAllowed;
            private readonly IPAddress _address;
            private readonly int _port;
            internal uint SessionId;
            internal WorldClientSession Session;
            internal bool ServerRetired;

            internal Seat(Owner owner, Publication guestsOf, IPAddress address, int port,
                bool isRelay = false, Func<bool> transportStillAllowed = null, Func<bool> playingStillAllowed = null)
            {
                Owner = owner;
                GuestsOf = guestsOf;
                IsRelay = isRelay;
                TransportStillAllowed = transportStillAllowed;
                PlayingStillAllowed = playingStillAllowed;
                _port = port;
                var bytes = address.GetAddressBytes();
                _address = bytes.Length == 16 ? new IPAddress(bytes, address.ScopeId) : new IPAddress(bytes);
            }

            internal bool MatchesSource(IPAddress address, int port) => _port == port && _address.Equals(address);
        }

        private readonly WorldServerHost _host;
        private readonly EmbeddedWorldOrigin _origin;
        private readonly object _worldLease;
        private readonly int _maximum;
        internal int PhysicalCeiling => _maximum + 1; // only the explicit owner path can spend the extra seat
        private readonly List<Seat> _seats = new List<Seat>();
        // Secondary index of those same seats after LiteNetLib assigns an ID.
        private readonly Dictionary<uint, Seat> _mapped = new Dictionary<uint, Seat>();
        private TryClassifyGuestSource _guestClassifier;
        private Owner _owner;
        private Publication _published;
        private long _lastOwnerTicket;
        private bool _reading, _closed;

        internal EmbeddedGuestAdmission(WorldServerHost host, EmbeddedWorldOrigin origin, object worldLease, int maximum)
        { _host = host; _origin = origin; _worldLease = worldLease; _maximum = maximum; }

        // Install once before any guest seat is reserved. A transport classifier
        // can only restrict or distinguish guest sources; it never creates owner seats.
        internal bool TryInstallGuestSourceClassifier(object worldLease, TryClassifyGuestSource classifier)
        {
            if (_reading || !Operational || !ReferenceEquals(worldLease, _worldLease) ||
                classifier == null || _guestClassifier != null || _seats.Count != 0)
                return false;
            _guestClassifier = classifier;
            return true;
        }

        private bool Operational => !_closed && _host.CanPumpEmbeddedWorld && !_host.PreparingStop &&
            !_host.RequiresStorageRecovery && _origin.Matches(_host.Database.WorldId, _host.Database.WorldEpoch,
                _origin.OwnerPlayerId, _origin.OwnerPublicKey);

        // Only the verified local shell knows the ordinary client's actual
        // ephemeral source port and fresh join ticket. The port picks a
        // provisional seat, never an identity. A ticket is single use.
        internal bool TryArmOwner(object worldLease, object link, long ticket, int port, Func<bool> current)
        {
            if (_reading || !Operational || !ReferenceEquals(worldLease, _worldLease) || link == null ||
                ticket <= _lastOwnerTicket || port <= 0 || port > ushort.MaxValue || current == null || _owner != null)
                return false;
            _lastOwnerTicket = ticket;
            var owner = _owner = new Owner(link, ticket, port, current);
            bool retained = false;
            try
            {
                // Old provisional B may own the single unapplied scene fence.
                // Already-playing peers are not coupled to owner recovery.
                _host.RetirePreviousEmbeddedGuestJoins(this);
                if (!Operational || !ReferenceEquals(_owner, owner)) return false;
                // Retirement can synchronously re-enter the transport. This
                // exact arm is not eligible until that work has returned.
                owner.Sealed = retained = true;
                return true;
            }
            finally
            {
                // Retire only this failed arm, never a re-entrant successor.
                // The ticket stays consumed even if the transport threw.
                if (!retained) ForgetOwner(owner);
            }
        }

        private bool IsExactOwner(object worldLease, object link, long ticket, Owner owner) =>
            owner != null && ReferenceEquals(worldLease, _worldLease) && ReferenceEquals(owner, _owner) &&
            ReferenceEquals(link, owner.Link) && ticket == owner.Ticket;

        internal void RetireOwner(object worldLease, object link, long ticket)
        {
            if (!IsExactOwner(worldLease, link, ticket, _owner)) return;
            ForgetOwner(_owner);
        }

        private void ForgetOwner(Owner owner)
        {
            if (!ReferenceEquals(_owner, owner)) return;
            _published = null;
            _owner = null;
        }

        internal bool TryPublishOwner(object worldLease, object link, long ticket, uint netId, ScopedJoinKey scope,
            Func<bool> publishedLinkStillCurrent)
        {
            var owner = _owner;
            if (_reading || _published != null || publishedLinkStillCurrent == null ||
                !IsExactOwner(worldLease, link, ticket, owner) || owner.WasPublished) return false;
            var exact = new Publication(owner, scope, netId, publishedLinkStillCurrent);
            if (!IsPublishedServerOwner(exact) || !ObserveOwnerProof(owner) || !IsPublishedServerOwner(exact) ||
                !ReadProof(exact.Current) || _published != null || !IsPublishedServerOwner(exact))
                return false;
            owner.WasPublished = true;
            _published = exact;
            return true;
        }

        private bool ReadProof(Func<bool> current)
        {
            if (_reading) return false;
            _reading = true;
            try { return current(); }
            catch (Exception) { return false; }
            finally { _reading = false; }
        }

        private bool OwnsOwner(Owner owner) => Operational && owner?.Sealed == true && ReferenceEquals(_owner, owner);

        private bool ObserveOwnerProof(Owner owner)
        {
            if (_reading || !OwnsOwner(owner)) return false;
            if (ReadProof(owner.Current) && OwnsOwner(owner)) return true;
            if (!_host.PreparingStop) ForgetOwner(owner);
            return false;
        }

        private bool IsPublishedServerOwner(Publication publication)
        {
            var owner = publication?.Owner;
            if (!OwnsOwner(owner)) return false;
            var seat = owner.Seat;
            return seat?.Session != null && seat.SessionId == publication.Scope.Session &&
                IsExactSession(seat, seat.Session) &&
                _host.MatchesEmbeddedOwnerSession(_origin.OwnerPlayerId, _origin.OwnerPublicKey,
                    _host.Database.WorldId, publication.NetId, publication.Scope);
        }

        internal int Maximum => _maximum;

        internal bool CanAdvertiseGuests
        {
            get
            {
                if (_reading || !Operational || _host.IsSessionLocked || _host.PreparingStop ||
                    _host.RequiresStorageRecovery || _host.PlayingCount >= _maximum ||
                    _host.ConnectedPeerCount >= _maximum || _seats.Count >= _maximum)
                    return false;
                int guests = 0;
                foreach (var existing in _seats)
                    if (existing.Owner == null) ++guests;
                if (guests >= _maximum - 1)
                    return false;
                var pub = _published;
                if (pub == null || !IsPublishedServerOwner(pub))
                    return false;
                // Pure read-only proof check (never calls ForgetOwner on unconnected UDP probes).
                return ReadProof(pub.Owner.Current) && ReadProof(pub.Current);
            }
        }

        private bool AllowsGuests(Publication publication)
        {
            // A reversible stop or an operator lock temporarily closes the
            // gate. An observed lost owner route retires this publication;
            // it cannot revive on a later callback for the same old link.
            if (_reading || _host.IsSessionLocked || _host.PreparingStop ||
                publication == null || !ReferenceEquals(_published, publication)) return false;
            if (IsPublishedServerOwner(publication) && ObserveOwnerProof(publication.Owner) &&
                IsPublishedServerOwner(publication) && ReadProof(publication.Current) &&
                !_host.IsSessionLocked && ReferenceEquals(_published, publication) && IsPublishedServerOwner(publication))
                return true;
            if (!_host.IsSessionLocked && !_host.PreparingStop && ReferenceEquals(_published, publication))
                ForgetOwner(publication.Owner);
            return false;
        }

        internal Admission TryReserve(IPAddress address, int port, out Seat seat)
        {
            seat = null;
            if (_reading || !Operational || address == null || port <= 0 || port > ushort.MaxValue)
                return Admission.Closed;
            var owner = _owner;
            if (owner != null && IPAddress.Loopback.Equals(address) && owner.Port == port)
            {
                if (owner.Seat != null || !ObserveOwnerProof(owner) || owner.Seat != null)
                    return Admission.Closed;
                // Configured limit counts Playing A. Only its explicitly
                // armed replacement may temporarily overlap a still mapped A
                // at the limit. The ordinary signed join evicts the old row.
                if (_seats.Count >= _maximum && (_seats.Count != _maximum || !HasSupersededPublishedOwner()))
                    return Admission.Full;
                seat = owner.Seat = new Seat(owner, null, address, port);
            }
            else
            {
                var published = _published;
                if (!AllowsGuests(published)) return Admission.Closed;
                GuestTransportLease lease = default;
                if (_guestClassifier != null)
                {
                    if (!ObserveGuestClassifier(address, port, out lease) || !AllowsGuests(published))
                        return Admission.Closed;
                    if (lease.StillAllowed != null && (!ReadProof(lease.StillAllowed) || !AllowsGuests(published)))
                        return Admission.Closed;
                }
                int guests = 0;
                foreach (var existing in _seats) if (existing.Owner == null) ++guests;
                if (guests >= _maximum - 1 || _seats.Count >= _maximum) return Admission.Full;
                seat = new Seat(null, published, address, port, lease.IsRelay, lease.StillAllowed, lease.PlayingStillAllowed);
            }
            _seats.Add(seat);
            return Admission.Reserved;
        }

        private bool ObserveGuestClassifier(IPAddress address, int port, out GuestTransportLease lease)
        {
            lease = default;
            if (_reading || _guestClassifier == null) return false;
            _reading = true;
            try { return _guestClassifier(address, port, out lease); }
            catch (Exception) { return false; }
            finally { _reading = false; }
        }

        private bool HasSupersededPublishedOwner()
        {
            // A previously proven A can already be unregistered server-side
            // while its exact carrier remains in the physical registry.
            foreach (var seat in _seats)
                if (seat.Owner?.WasPublished == true && !ReferenceEquals(seat.Owner, _owner))
                    return true;
            return false;
        }

        private bool CanAdvance(Seat seat)
        {
            if (seat == null || !_seats.Contains(seat)) return false;
            if (seat.Owner != null)
            {
                return ReferenceEquals(seat.Owner.Seat, seat) && ObserveOwnerProof(seat.Owner) &&
                    ReferenceEquals(seat.Owner.Seat, seat) && _seats.Contains(seat);
            }
            if (!AllowsGuests(seat.GuestsOf)) return false;
            if (seat.TransportStillAllowed != null)
            {
                if (!ReadProof(seat.TransportStillAllowed)) return false;
                if (!AllowsGuests(seat.GuestsOf)) return false;
            }
            return _seats.Contains(seat);
        }

        internal bool TryAssignOrdinarySession(Seat seat, uint sessionId)
        {
            if (sessionId == 0u || seat == null || seat.SessionId != 0u || Find(sessionId) != null ||
                !CanAdvance(seat) || seat.SessionId != 0u || Find(sessionId) != null) return false;
            _mapped.Add(sessionId, seat);
            seat.SessionId = sessionId;
            return true;
        }

        internal bool TryBindOrdinarySession(WorldClientSession session)
        {
            var seat = session == null ? null : Find(session.SessionId);
            if (seat == null || seat.ServerRetired || seat.Session != null || !CanAdvance(seat) ||
                seat.ServerRetired || seat.Session != null || session.Routing.PeerSessionId != seat.SessionId) return false;
            seat.Session = session;
            return true;
        }

        internal bool AllowsAuthenticatedJoin(WorldClientSession session, Guid player, string publicKey, bool requestsModCheck)
        {
            var seat = session == null ? null : Find(session.SessionId);
            if (!requestsModCheck || player == Guid.Empty || !IsExactSession(seat, session) ||
                !CanAdvance(seat) || !IsExactSession(seat, session))
                return false;
            bool ownerKey = player == _origin.OwnerPlayerId &&
                string.Equals(publicKey, _origin.OwnerPublicKey, StringComparison.Ordinal);
            return seat.Owner != null ? ownerKey : player != _origin.OwnerPlayerId;
        }

        internal bool IsGuestSession(WorldClientSession session)
        {
            var seat = session == null ? null : Find(session.SessionId);
            return seat?.GuestsOf != null && seat.Owner == null && IsExactSession(seat, session);
        }

        // Guest spawning must use the exact currently published owner of this seat,
        // never merely a world provenance record or a claimed network address.
        internal bool TryGetPublishedOwnerForGuest(WorldClientSession guest, out WorldClientSession owner)
        {
            owner = null;
            var seat = guest == null ? null : Find(guest.SessionId);
            var publication = seat?.GuestsOf;
            if (publication == null || seat.Owner != null || !IsExactSession(seat, guest) ||
                !CanAdvance(seat) || !IsExactSession(seat, guest) || !IsPublishedServerOwner(publication))
                return false;
            owner = publication.Owner.Seat.Session;
            return owner != null && owner.PlayerId == _origin.OwnerPlayerId && owner.PlayerId != guest.PlayerId;
        }

        private bool IsExactSession(Seat seat, WorldClientSession session) =>
            seat != null && !seat.ServerRetired && session != null && ReferenceEquals(seat.Session, session) &&
            seat.SessionId == session.SessionId && session.Routing.PeerSessionId == seat.SessionId &&
            _host.Sessions.TryGetBySessionId(seat.SessionId, out var current) && ReferenceEquals(current, session);

        private Seat Find(uint sessionId) =>
            sessionId != 0u && _mapped.TryGetValue(sessionId, out var seat) ? seat : null;

        internal bool MatchesOrdinarySource(uint sessionId, IPAddress address, int port)
        {
            var seat = Find(sessionId);
            return seat != null && !seat.ServerRetired && seat.MatchesSource(address, port);
        }

        internal void RetireServerSession(uint sessionId, bool carrierRetainsSeat)
        {
            var seat = Find(sessionId);
            if (seat == null) return;
            if (!carrierRetainsSeat) { Release(seat); return; }
            seat.ServerRetired = true;
            seat.Session = null;
            RetireOwnerSeat(seat);
        }

        internal WorldClientSession[] RetiredGuests(bool playingOnly = false)
        {
            var retired = new List<WorldClientSession>();
            var snapshot = _seats.ToArray();
            foreach (var seat in snapshot)
                if (seat.Session != null && (!playingOnly || seat.Session.Stage == PeerJoinStage.Playing) && IsRetiredGuest(seat.Session)) retired.Add(seat.Session);
            return retired.ToArray();
        }

        internal bool IsArmedOwnerSession(WorldClientSession session, Guid player, string publicKey)
        {
            var seat = session == null ? null : Find(session.SessionId);
            return seat?.Owner != null && !seat.ServerRetired &&
                OwnsOwner(seat.Owner) &&
                IsExactSession(seat, session) &&
                ReferenceEquals(seat.Owner.Seat, seat) &&
                player != Guid.Empty &&
                player == _origin.OwnerPlayerId &&
                string.Equals(publicKey, _origin.OwnerPublicKey, StringComparison.Ordinal);
        }

        internal bool IsRetiredGuest(WorldClientSession session)
        {
            var seat = session == null ? null : Find(session.SessionId);
            if (seat?.GuestsOf == null || !IsExactSession(seat, session))
                return false;
            if (session.Stage == PeerJoinStage.Playing)
                return !_reading && seat.PlayingStillAllowed != null && !ReadProof(seat.PlayingStillAllowed);
            if (_host.IsSessionLocked || _host.PreparingStop || !ReferenceEquals(seat.GuestsOf, _published))
                return true;
            // Never treat a re-entrant ReadProof guard as transport revocation.
            return !_reading && seat.TransportStillAllowed != null && !ReadProof(seat.TransportStillAllowed);
        }

        internal bool IsRelaySeat(uint sessionId)
        {
            var seat = Find(sessionId);
            return seat != null && !seat.ServerRetired && seat.Owner == null && seat.IsRelay;
        }

        internal void ReleaseOrdinarySession(uint sessionId) => Release(Find(sessionId));

        internal void Release(Seat seat)
        {
            if (seat == null || !_seats.Remove(seat)) return;
            if (seat.SessionId != 0u) _mapped.Remove(seat.SessionId);
            RetireOwnerSeat(seat);
        }

        private void RetireOwnerSeat(Seat seat)
        {
            if (seat.Owner != null && ReferenceEquals(seat.Owner.Seat, seat)) ForgetOwner(seat.Owner);
        }

        internal void Close()
        {
            _closed = true;
            _published = null;
            _owner = null;
            _guestClassifier = null;
            _seats.Clear();
            _mapped.Clear();
        }
    }

    public sealed partial class WorldServerHost
    {
        private EmbeddedGuestAdmission _embeddedGuestAdmission;

        // Explicit future shell seam. Neither the existing one-client probe
        // nor the standalone launcher calls this. The in-memory host can
        // exercise exactly the same server admission without opening a socket.
        internal bool TryCreateEmbeddedGuestAdmission(EmbeddedWorldOrigin selectedOrigin, object worldLease,
            out EmbeddedGuestAdmission admission)
        {
            admission = null;
            if (selectedOrigin == null || worldLease == null || !RequiresScopedAuthorityV1 || !CanPumpEmbeddedWorld ||
                PreparingStop || RequiresStorageRecovery || _embeddedGuestAdmission != null || _sessionsById.Count != 0)
                return false;

            if (!selectedOrigin.Matches(Database.WorldId, Database.WorldEpoch, selectedOrigin.OwnerPlayerId, selectedOrigin.OwnerPublicKey))
                return false;
            EmbeddedWorldOrigin origin;
            try { origin = EmbeddedWorldOrigin.RequireExisting(Database, selectedOrigin.OwnerPlayerId, selectedOrigin.OwnerPublicKey); }
            catch (System.IO.InvalidDataException) { return false; }
            var candidate = new EmbeddedGuestAdmission(this, origin, worldLease, Math.Max(1, Math.Min(250, Config.EmbeddedCapacity)));
            if (_transport is LiteNetLibWorldTransport live && !live.TryInstallEmbeddedGuestAdmission(selectedOrigin, candidate))
                return false;
            admission = _embeddedGuestAdmission = candidate;
            return true;
        }

        private bool ContinueEmbeddedAuthenticatedJoin(WorldClientSession session, Guid player, string key,
            bool wantsModCheck, bool final = false, bool disconnectOnDeny = true)
        {
            var gate = _embeddedGuestAdmission;
            if (gate == null) return true;
            // Do not redo the signature or retain credentials. At late cuts
            // recheck the same stock ACL/lock used by ModSyncResult.
            bool allowLocked = !IsSessionLocked || IsVerifiedEmbeddedOwnerBypassingSessionLock(session, player, key);
            if (gate.AllowsAuthenticatedJoin(session, player, key, wantsModCheck) &&
                (!final || (!Identity.IsBanned(player, key) &&
                    (Identity.IsAdmin(player, key) || (allowLocked && Identity.IsWhitelisted(player, key))))))
                return true;
            if (disconnectOnDeny) RefuseRetiredEmbeddedJoin(session);
            return false;
        }

        internal void RetirePreviousEmbeddedGuestJoins(EmbeddedGuestAdmission admission, bool playingOnly = false)
        {
            if (admission == null || !ReferenceEquals(_embeddedGuestAdmission, admission)) return;
            foreach (var session in admission.RetiredGuests(playingOnly))
                if (admission.IsRetiredGuest(session)) RefuseRetiredEmbeddedJoin(session);
        }

        private void RefuseRetiredEmbeddedJoin(WorldClientSession session)
        {
            if (session == null || !_sessionsById.TryGetValue(session.SessionId, out var current) ||
                !ReferenceEquals(current, session)) return;
            try
            {
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked,
                    "The hosted owner connection or access is no longer current. Wait for the host and reconnect.");
            }
            finally
            {
                if (_sessionsById.TryGetValue(session.SessionId, out current) && ReferenceEquals(current, session))
                    OnPeerDisconnected(session.SessionId, "embedded-admission-retired");
            }
        }

        private bool ContinueEmbeddedReadyJoin(WorldClientSession session, bool disconnectOnDeny = true) =>
            _embeddedGuestAdmission == null || ContinueEmbeddedAuthenticatedJoin(session, session.PlayerId,
                session.IdentityPubKeyHex, wantsModCheck: true, final: true, disconnectOnDeny: disconnectOnDeny);
    }
}
