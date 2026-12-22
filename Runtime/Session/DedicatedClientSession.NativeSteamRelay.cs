#if EMBEDDED_HOST_PREVIEW
using System;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private RelayGuestDial _privateRelayDial;
        private EmbeddedRelayClient.Attempt _privateDialAttempt;
        private ulong _privateDialRecipient;

        private bool CanReconnectPrivateRelay(EmbeddedSteamRelayTarget target, ulong recipient, string passcode) =>
            _embeddedRelayLostAttempt != null && _embeddedRelayAttempt == null && recipient == _privateDialRecipient &&
            target.Equals(_embeddedRelayLostAttempt.Target) && (passcode ?? "") == _embeddedRelayPasscode;

        // One join attempt, like Connect: every failure ends that attempt through the ordinary join
        // result, so the menu and automatic reconnect always learn about it.
        internal bool StartPrivateRelayDial(EmbeddedSteamRelayTarget target, ulong recipient, string name, string avatar,
            int slot, string passcode)
        {
            if (_disposed || _stopping) return false;
            long before = JoinTicket;
            EmbeddedRelayClient.Attempt started = null;
            bool staged = !IsolatedUnityQa.FixtureBuild && target.IsValid && recipient != 0 && target.Account != recipient &&
                (CanReconnectPrivateRelay(target, recipient, passcode)
                    ? TryReconnectEmbeddedRelaySession(OnPrivateRelayReleased, out started)
                    : TryBeginEmbeddedRelaySession(target, name, avatar, slot, passcode, OnPrivateRelayReleased, out started));
            if (!staged)
            {
                if (_disposed || _stopping || JoinTicket != before || _joinAttempt.Pending) return false; // Already reported.
                _joinAttempt.Begin();
                return ConnectFailed("embedded-relay-refused", "Could not start the Steam connection.");
            }

            _privateDialRecipient = recipient;
            _privateDialAttempt = started;
            RelayGuestDial dial = null;
            try { dial = RelayGuestDial.Open(RelaySockets.Open(), this, started, recipient); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[Dedicated] Steam dial failed: " + e.Message); }
            if (dial == null)
                return ConnectFailed("embedded-relay-dial-failed", "Steam is not available. Check that Steam is running and signed in.");
            _privateRelayDial = dial;
            return true;
        }

        private void OnPrivateRelayReleased(EmbeddedRelayClient.Attempt attempt, EmbeddedRelayClientEnd reason)
        {
            if (!ReferenceEquals(attempt, _privateDialAttempt)) return;
            _privateDialAttempt = null;
            var dial = _privateRelayDial;
            _privateRelayDial = null;
            dial?.Dispose();
        }

        // Runs in the ordinary client tick, before the local tunnel is pumped.
        private void PollPrivateSteamDial()
        {
            var dial = _privateRelayDial;
            var attempt = _privateDialAttempt;
            if (dial == null || attempt == null) return;
            try { if (dial.Poll()) return; }
            catch (Exception e) { Plugin.Logger?.LogWarning("[Dedicated] Steam connection stopped: " + e.Message); }
            if (!ReferenceEquals(_privateRelayDial, dial) || !ReferenceEquals(_embeddedRelayAttempt, attempt)) return;
            if (_embeddedRelayBinding != null) NotifyEmbeddedRelayClosed(_embeddedRelayBinding, dial);
            else NotifyEmbeddedRelayDialLost(attempt);
        }

        // The ordinary teardown between a loss and its automatic reconnect must not forget the lost route.
        internal bool StopKeepingPrivateRelayLoss(string reason, bool failed, bool keepScene)
        {
            if (_stopping || _disposed || _embeddedRelayLostAttempt == null || _privateRelayDial != null) return false;
            var join = _joinAttempt.End(JoinTicket, DedicatedJoinOutcome.Cancelled, reason);
            try { StopCore(reason, failed, keepScene, preserveRelayLoss: true); }
            finally { ReportJoinResult(join); }
            return true;
        }
    }
}
#endif
