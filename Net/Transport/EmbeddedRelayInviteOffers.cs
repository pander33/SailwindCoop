using System;

namespace SailwindCoop.Net
{
    // One explicit outgoing Steam picker, never presence or an admission credential. All calls
    // run on the owner thread. The shell closes its exact offer as soon as it locks/stops the
    // world (even if it immediately unlocks again), replaces the listener, or leaves the picker.
    internal sealed class EmbeddedRelayInviteOffers
    {
        // Construct a fresh token for each successful native listener bind, including reuse of
        // the same Steam account and virtual port. Never transfer this token to the replacement.
        internal sealed class Listener
        {
            internal readonly EmbeddedSteamRelayTarget Target;
            internal Listener(EmbeddedSteamRelayTarget target) { Target = target; }
        }

        internal sealed class Offer
        {
            internal readonly EmbeddedRelayLifetime Lifetime;
            internal readonly EmbeddedRelayLifetime.OwnerPermit Permit;
            internal readonly Listener BoundListener;
            internal readonly Func<Listener> ReadBoundListener;
            internal readonly string Connect;
            internal ulong Account => BoundListener.Target.Account;

            internal Offer(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit,
                Listener boundListener, Func<Listener> readBoundListener, string connect)
            { Lifetime = lifetime; Permit = permit; BoundListener = boundListener; ReadBoundListener = readBoundListener; Connect = connect; }
        }

        private Offer _current;
        private bool _checking, _cancelledWhileChecking;
        internal bool HasOpen => _current != null;

        // The probe belongs to the exact already-bound Steam listener of this owner, not to the
        // UDP endpoint or whichever listener currently has a matching numerical virtual port.
        internal bool TryOpen(EmbeddedRelayLifetime lifetime, EmbeddedRelayLifetime.OwnerPermit permit,
            Func<Listener> readBoundListener, ulong localAccount, out Offer offer)
        {
            offer = null;
            if (_checking || localAccount == 0 || lifetime == null || permit == null || readBoundListener == null)
                return false;
            _checking = true;
            _cancelledWhileChecking = false;
            try
            {
                if (!lifetime.MayAdvertise(permit)) return false;
                var listener = ReadListener(readBoundListener);
                if (listener == null || listener.Target.Account != localAccount ||
                    !lifetime.MayAdvertise(permit) || _cancelledWhileChecking) return false;
                var target = listener.Target;
                string connect;
                try { connect = SteamJoinLink.FormatEmbeddedRelay(target.Account, target.VirtualPort); }
                catch (ArgumentOutOfRangeException) { return false; }
                offer = _current = new Offer(lifetime, permit, listener, readBoundListener, connect);
                return true;
            }
            finally { _checking = false; }
        }

        internal bool CanSelect(Offer offer) => !_checking && IsCurrent(offer);
        private bool IsCurrent(Offer offer) => offer != null && ReferenceEquals(_current, offer);

        // Called only by the explicit send path. A stale selection must never close its successor.
        internal bool TryTake(Offer offer, ulong localAccount, out string connect)
        {
            connect = "";
            if (!CanSelect(offer)) return false;
            _checking = true;
            try
            {
                if (localAccount != offer.Account || !ReferenceEquals(ReadListener(offer.ReadBoundListener), offer.BoundListener) ||
                    !offer.Lifetime.MayAdvertise(offer.Permit) || !IsCurrent(offer)) return false;
                connect = offer.Connect;
                return true;
            }
            finally { Close(offer); _checking = false; }
        }

        internal void ObserveAccount(ulong localAccount)
        {
            if (_current != null && _current.Account != localAccount) Reset();
        }

        internal void Close(Offer offer)
        {
            if (IsCurrent(offer)) Reset();
        }

        internal void Reset()
        {
            _current = null;
            if (_checking) _cancelledWhileChecking = true;
        }

        private static Listener ReadListener(Func<Listener> read)
        {
            try { return read(); }
            catch (Exception) { return default; } // Optional Steam availability must fail closed.
        }
    }
}
