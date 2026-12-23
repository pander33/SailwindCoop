#if EMBEDDED_HOST_PREVIEW
using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    public sealed partial class EmbeddedHostController
    {
        private RelayHostListener _nativeRelayListener;
        private RelayHostListener _departingRelayListener;
        private bool _nativeRelayRequested;

        // Called once per explicit Steam-only or mixed start, after the UDP bind. The listener exists
        // from here, but it refuses every caller until the owner is published.
        internal bool TryOpenPrivateRelayListener(EmbeddedStartCandidates.Ticket ticket)
        {
            var attempt = _relayAttempt;
            if (IsolatedUnityQa.FixtureBuild || ticket == null || attempt == null || _nativeRelayRequested ||
                !ReferenceEquals(ticket, _relayTicket) || (!_relayOnly && !_startCandidates.IsBoundEmbeddedLan(ticket))) return false;
            _nativeRelayRequested = true;
            bool Owns() => !_disposed && !RecoveryRequired && ReferenceEquals(ticket, _relayTicket) &&
                ReferenceEquals(attempt, _relayAttempt);
            CloseDepartingRelayListener(); // Steam allows one listener on the port.
            RelayHostListener candidate = null;
            try
            {
                candidate = RelayHostListener.Open(RelaySockets.Open(), _relayLifetime, attempt,
                    () => Owns() && TryGetActiveRelayPermit(_activeOwnerLink, out _, out var permit) ? permit : null);
                if (candidate == null || !Owns())
                {
                    LastError = SteamRelayNote = "Steam Relay is unavailable. Check that Steam is running and signed in.";
                    return false;
                }
                _nativeRelayListener = candidate;
                candidate = null;
                SteamRelayNote = "";
                return true;
            }
            finally { candidate?.Dispose(); }
        }

        private bool PrivateListenerAvailable() => !_nativeRelayRequested || _nativeRelayListener?.Current == true;

        private void PollPrivateRelayListener(OwnerLink link)
        {
            var current = _nativeRelayListener;
            if (current == null) return;
            bool alive = false;
            try { alive = current.Poll(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] Steam Relay listener stopped: " + e.Message); }
            if (!ReferenceEquals(current, _nativeRelayListener)) return;
            if (alive)
            {
                AttachBoundRelayInvitePreview(link, current.Invite);
                SteamRelayNote = current.Current ? ""
                    : "Steam is offline. New Steam guests cannot join until it is back. Connected players can keep playing.";
                return;
            }
            // The carrier is optional. Its loss never stops the world.
            _nativeRelayListener = null;
            WithdrawBoundRelayInvitePreview(current.Invite);
            SteamRelayNote = "Steam Relay disconnected. The world is still running.";
            current.Dispose();
        }

        // The server has already told every guest why it ends. Those packets are in the loopback sockets.
        private void DepartPrivateRelay(EmbeddedRelayLifetime.Attempt attempt)
        {
            var current = _nativeRelayListener;
            _nativeRelayListener = null;
            _nativeRelayRequested = false;
            if (current == null) return;
            CloseDepartingRelayListener();
            _departingRelayListener = current;
            bool lingering = false;
            try
            {
                current.BeginDeparture();
                if (attempt != null) _relayLifetime.FlushDeparture(attempt);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] Final Steam Relay flush failed: " + e.Message); }
            finally
            {
                try { lingering = current.CloseGuests(); }
                finally { if (!lingering) CloseDepartingRelayListener(); }
            }
        }

        // Every frame, also when nothing is hosted. The main thread never waits for Steam.
        private void PollPrivateRelayDeparture()
        {
            var departing = _departingRelayListener;
            if (departing == null) return;
            bool wait = false;
            try { wait = departing.PollDeparture(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[EmbeddedHost] Steam Relay departure: " + e.Message); }
            if (!wait) CloseDepartingRelayListener();
        }

        private void CloseDepartingRelayListener()
        {
            var departing = _departingRelayListener;
            _departingRelayListener = null;
            departing?.Dispose();
        }
    }
}
#endif
