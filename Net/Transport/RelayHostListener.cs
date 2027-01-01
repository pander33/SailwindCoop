#if EMBEDDED_HOST
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace SailwindCoop.Net
{
    // Owns one Relay listen socket and every connection it received, for one Embedded start attempt.
    // It decides nothing about the world: WorldServer still admits each guest. Status events are hints.
    // Only a native read on the main thread, with our own stamp, says which connection a number names.
    internal sealed class RelayHostListener : IDisposable
    {
        private const int MaxHints = 256;

        private sealed class Guest
        {
            internal uint Handle;
            internal ulong Account;
            internal long Stamp;
            internal int FinalBatches;
            internal bool Ending;
            internal EmbeddedRelayGuestRoute Route;
            internal RelayDatagram Sink;
        }

        private readonly IRelaySockets _sockets;
        private readonly EmbeddedRelayLifetime _lifetime;
        private readonly EmbeddedRelayLifetime.Attempt _attempt;
        private readonly Func<EmbeddedRelayLifetime.OwnerPermit> _permit;
        private readonly Dictionary<uint, Guest> _guests = new Dictionary<uint, Guest>();
        private readonly List<Guest> _snapshot = new List<Guest>();
        private readonly object _hintLock = new object();
        private readonly Queue<uint> _hints = new Queue<uint>();
        private readonly HashSet<uint> _hinted = new HashSet<uint>();
        private ulong _account;
        private uint _socket;
        private volatile bool _stopped;
        private bool _departing;
        private readonly Stopwatch _departure = new Stopwatch();
        internal long DepartureMs = 2000;

        // Evidence for the invite picker. A temporary sign-out retires it; the next poll issues another.
        internal FacepunchRelayBoundInviteListener Invite { get; private set; }

        private RelayHostListener(IRelaySockets sockets, EmbeddedRelayLifetime lifetime,
            EmbeddedRelayLifetime.Attempt attempt, Func<EmbeddedRelayLifetime.OwnerPermit> permit)
        {
            _sockets = sockets;
            _lifetime = lifetime;
            _attempt = attempt;
            _permit = permit;
        }

        // Takes over the sockets, also on failure. The permit is null until the current owner is
        // published, and again while the world is locked, stopping or waiting for its owner.
        internal static RelayHostListener Open(IRelaySockets sockets, EmbeddedRelayLifetime lifetime,
            EmbeddedRelayLifetime.Attempt attempt, Func<EmbeddedRelayLifetime.OwnerPermit> permit)
        {
            if (sockets == null) return null;
            RelayHostListener candidate = null;
            bool opened = false;
            try
            {
                if (lifetime == null || attempt == null || permit == null) return null;
                candidate = new RelayHostListener(sockets, lifetime, attempt, permit);
                candidate._account = sockets.Account;
                if (candidate._account == 0) return null;
                candidate._socket = sockets.Listen(RelaySockets.VirtualPort, candidate.OnHint);
                if (candidate._socket == 0 || !candidate.Current) return null;
                opened = true;
                return candidate;
            }
            finally
            {
                if (!opened)
                {
                    if (candidate != null) candidate.Dispose();
                    else sockets.Dispose();
                }
            }
        }

        // Guests that are already connected survive a temporary sign-out. A new Steam session or another
        // account cannot continue this listener.
        private bool Owns
        {
            get
            {
                if (_stopped || !_sockets.Alive) return false;
                ulong now = _sockets.Account;
                return now == 0 || now == _account;
            }
        }

        // Required for new guests and invitations.
        internal bool Current => !_stopped && !_departing && _sockets.Alive && _sockets.Account == _account;

        private void OnHint(uint connection)
        {
            if (connection == 0) return;
            lock (_hintLock)
            {
                if (_stopped || _hinted.Contains(connection)) return;
                if (_hints.Count < MaxHints)
                {
                    _hinted.Add(connection);
                    _hints.Enqueue(connection);
                }
                // No room to remember it. Without a close, Steam would keep the handle until the world stops.
                else if (TryClaimCaller(connection, out var info, out var stamp))
                    RelaySockets.CloseOwned(_sockets, connection, info.Listen, stamp);
            }
        }

        private bool TryTakeHint(out uint connection)
        {
            lock (_hintLock)
            {
                connection = 0;
                if (_hints.Count == 0) return false;
                connection = _hints.Dequeue();
                _hinted.Remove(connection);
                return true;
            }
        }

        // False means that this listener is finished and must be disposed. The world keeps running.
        internal bool Poll()
        {
            if (!Owns) return false;
            ConsiderHints();
            _snapshot.Clear();
            _snapshot.AddRange(_guests.Values);
            foreach (var guest in _snapshot) PollGuest(guest);
            _snapshot.Clear();
            if (!Owns) return false;
            if (Invite?.Retired != false && Current)
                Invite = FacepunchRelayBoundInviteListener.TryRetain(_lifetime, _attempt, _account,
                    RelaySockets.VirtualPort, () => Current);
            return true;
        }

        private void ConsiderHints()
        {
            for (int i = 0; i < MaxHints && TryTakeHint(out uint connection); ++i) Consider(connection);
        }

        // From here nobody new is accepted, and data goes reliably: a close with linger waits only for that.
        internal void BeginDeparture() => _departing = true;

        // Closes every guest. True when the listen socket has to stay for their last data: closing it
        // ends the connections it accepted at once ("ungracefully"), also those that linger.
        internal bool CloseGuests()
        {
            BeginDeparture();
            Invite?.Retire();
            bool lingering = false;
            foreach (var guest in new List<Guest>(_guests.Values))
            {
                lingering |= guest.Route != null;
                Remove(guest);
            }
            _departure.Restart();
            if (lingering) RelaySockets.NoteLastData();
            return lingering && !_stopped && _sockets.Alive;
        }

        // False means that it is time to dispose. Late callers are still closed meanwhile.
        internal bool PollDeparture()
        {
            if (_stopped || !_sockets.Alive || _departure.ElapsedMilliseconds >= DepartureMs) return false;
            ConsiderHints();
            return true;
        }

        // Claim the currently unclaimed caller of this listen socket before calling any code
        // that can reenter a listener. The lock also serializes claiming in the overflow callback.
        // A successful stamp is generation proof; listening address/account alone never are.
        private bool TryClaimCaller(uint connection, out RelayLinkInfo claimed, out long stamp)
        {
            claimed = default;
            stamp = 0;
            lock (_hintLock)
            {
                uint listen = _socket;
                if (_stopped || listen == 0 || !_sockets.TryInfo(connection, out var info) ||
                    info.Listen != listen || info.Stamp > 0) return false;
                stamp = RelaySockets.NextStamp();
                bool verified = false;
                try
                {
                    verified = _sockets.TryStamp(connection, stamp) && _sockets.TryInfo(connection, out claimed) &&
                        RelaySockets.MatchesStamp(claimed, listen, stamp) && claimed.Account == info.Account;
                    return verified;
                }
                finally
                {
                    // A successful stamp can precede a failed identity observation.
                    // Never strand our now-stamped caller in the unclaimed hint path.
                    // Check the exact stamp again; an unclaimed or recycled handle
                    // belongs to somebody else and must stay untouched.
                    if (!verified) RelaySockets.CloseOwned(_sockets, connection, listen, stamp);
                }
            }
        }

        private bool ConnectingCaller(uint connection, ulong account, long stamp) =>
            Current && _sockets.TryInfo(connection, out var info) && info.Link == RelayLink.Connecting &&
            RelaySockets.MatchesStamp(info, _socket, stamp) && info.Account == account;

        private void Consider(uint connection)
        {
            if (_stopped || !_sockets.TryInfo(connection, out var info) || info.Listen != _socket) return;
            _guests.TryGetValue(connection, out var known);
            if (known != null && known.Stamp == info.Stamp) return; // Its own poll observes the change.
            if (info.Stamp > 0 || !TryClaimCaller(connection, out var claimed, out long stamp))
            {
                // The number no longer names our guest. A positive stamp is a different owner.
                if (known != null) Forget(known);
                return;
            }

            bool tracked = false;
            try
            {
                if (known != null) Forget(known);
                if (claimed.Link != RelayLink.Connecting || !MayOffer(claimed.Account)) return;

                // A second knock replaces the pending one. A route in use stays until its successor connects.
                foreach (var other in _guests.Values)
                    if (other.Account == claimed.Account && other.Route == null) { Remove(other); break; }

                // Permit observation and retirement of an earlier knock may have changed the native ID.
                if (!ConnectingCaller(connection, claimed.Account, stamp)) return;
                var guest = new Guest { Handle = connection, Account = claimed.Account, Stamp = stamp };
                guest.Sink = (data, length) => { if (Holds(guest)) guest.Route?.OnBorrowedDatagram(guest.Handle, guest.Account, data, length); };
                _guests.Add(connection, guest);
                tracked = true;
                if (!_sockets.Accept(connection)) Remove(guest);
            }
            finally
            {
                if (!tracked) RelaySockets.CloseOwned(_sockets, connection, claimed.Listen, stamp);
            }
        }

        private bool MayOffer(ulong account)
        {
            if (account == 0 || account == _account || !Current || !_sockets.IsFriend(account) || _permit() == null) return false;
            if (_guests.Count < EmbeddedRelayAdapter.MaxRoutes) return true;
            foreach (var guest in _guests.Values) if (guest.Account == account) return true;
            return false;
        }

        private bool Holds(Guest guest) =>
            !_stopped && _guests.TryGetValue(guest.Handle, out var live) && ReferenceEquals(live, guest);

        private void PollGuest(Guest guest)
        {
            if (!Holds(guest)) return;
            if (!_sockets.TryInfo(guest.Handle, out var info) || !RelaySockets.MatchesStamp(info, _socket, guest.Stamp))
            {
                Forget(guest);
                return;
            }
            if (info.Link == RelayLink.Connecting)
            {
                if (_permit() == null) Remove(guest);
                return;
            }
            if (info.Link == RelayLink.Ended)
            {
                // A departing guest sends its last state right before it closes. Hand it to the world first.
                guest.Ending = true;
                if (guest.Route == null || guest.FinalBatches++ >= RelaySockets.MaxFinalBatches ||
                    _sockets.Receive(guest.Handle, guest.Stamp, guest.Sink) <= 0) Remove(guest);
                return;
            }
            if (guest.Route == null && !TryRoute(guest)) { Remove(guest); return; }
            if (!guest.Route.IsCurrent || _sockets.Receive(guest.Handle, guest.Stamp, guest.Sink) < 0) Remove(guest);
        }

        private bool TryRoute(Guest guest)
        {
            // Always the older one: a newer knock would have removed this guest before it got a route.
            Guest prior = null;
            foreach (var other in _guests.Values)
                if (other.Account == guest.Account && other.Route != null) { prior = other; break; }
            if (prior != null && !prior.Route.IsCurrent) { Remove(prior); prior = null; }

            var permit = _permit();
            // Friendship is checked again here: it could end during the handshake. From now on
            // WorldServer asks its own policy until the guest plays. Later changes do not remove a player.
            bool MayBind() => Holds(guest) && _sockets.IsFriend(guest.Account);
            if (permit == null || !EmbeddedRelayGuestRoute.TryRegister(_lifetime, permit, guest.Account, guest.Handle,
                prior?.Route, MayBind, datagram => Send(guest, datagram), out var route)) return false;
            guest.Route = route;
            if (prior != null) Remove(prior);
            return true;
        }

        // The state read decides when a connection is over. A refused send must not discard data
        // that the guest sent before it left.
        private EmbeddedRelaySendResult Send(Guest guest, byte[] datagram)
        {
            if (!Holds(guest) || !_sockets.Alive || (_departing &&
                (!_sockets.TryInfo(guest.Handle, out var info) || !RelaySockets.MatchesStamp(info, _socket, guest.Stamp))))
                return EmbeddedRelaySendResult.ConnectionLost;
            return !guest.Ending && _sockets.Send(guest.Handle, datagram, datagram.Length, _departing) == EmbeddedRelaySendResult.Sent
                ? EmbeddedRelaySendResult.Sent : EmbeddedRelaySendResult.Dropped;
        }

        private void Forget(Guest guest)
        {
            if (!Holds(guest)) return;
            _guests.Remove(guest.Handle);
            guest.Route?.OnClosed();
        }

        private void Remove(Guest guest)
        {
            if (!Holds(guest)) return;
            _guests.Remove(guest.Handle);
            try { guest.Route?.OnClosed(); }
            finally { RelaySockets.CloseOwned(_sockets, guest.Handle, _socket, guest.Stamp); }
        }

        public void Dispose()
        {
            lock (_hintLock)
            {
                if (_stopped) return;
                _stopped = true;
                _hints.Clear();
                _hinted.Clear();
            }
            Invite?.Retire();
            var guests = new List<Guest>(_guests.Values);
            _guests.Clear();
            foreach (var guest in guests)
            {
                try { guest.Route?.OnClosed(); } catch (Exception) { }
                try { RelaySockets.CloseOwned(_sockets, guest.Handle, _socket, guest.Stamp); } catch (Exception) { }
            }
            // Closing the listen socket also ends the callers that were never accepted.
            try { if (_socket != 0) _sockets.CloseListen(_socket); }
            catch (Exception) { }
            finally { _sockets.Dispose(); }
        }
    }
}
#endif
