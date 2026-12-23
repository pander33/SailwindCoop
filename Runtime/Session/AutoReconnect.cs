using System;

namespace SailwindCoop.Runtime
{
    /// <summary>Schedules bounded retry attempts after an unexpected mid-session drop.</summary>
    internal sealed class AutoReconnectController
    {
        internal const string ConnectionLost = "Connection lost. Reconnecting to ";
        internal const string WorldChanged = "The world changed while it was loading. Joining again: ";
        internal const int FreshJoinAttempts = 3;

        private float _delaySec;
        private double _nextAttemptAt;

        public bool Active { get; private set; }
        public JoinTarget Target { get; private set; }
        // Start of the countdown line, up to the server name.
        public string Lead { get; private set; } = ConnectionLost;
        public int Attempt { get; private set; }
        public int MaxAttempts { get; private set; }
        public bool WaitingForResult { get; private set; }
        public long AttemptTicket { get; private set; }
        public bool IsCurrentAttempt(long ticket) => Active && WaitingForResult && AttemptTicket == ticket;

        public static bool ShouldAutoReconnect(
            bool enabled,
            bool wasInSession,
            bool userInitiated,
            bool rejected,
            string disconnectReason,
            string lastError)
        {
            if (!enabled || !wasInSession || userInitiated || rejected)
                return false;

            if (!string.IsNullOrWhiteSpace(disconnectReason))
                return false;

            if (!string.IsNullOrEmpty(lastError) &&
                (lastError.IndexOf("refused", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 lastError.IndexOf("rejected", StringComparison.OrdinalIgnoreCase) >= 0 ||
                 lastError.IndexOf("RemoteConnectionClose", StringComparison.OrdinalIgnoreCase) >= 0))
                return false;

            return true;
        }

        // A join refused only because the world moved on needs a fresh snapshot, not the player's decision.
        internal static bool ShouldJoinAgain(bool worldChanged, bool wasJoining, bool localOwner) =>
            worldChanged && wasJoining && !localOwner;

        public void Arm(JoinTarget target, int maxAttempts, float delaySec, double nowSec, string lead = ConnectionLost)
        {
            if (target == null || Active) return;

            Target = target;
            Lead = lead;
            MaxAttempts = Math.Max(1, Math.Min(10, maxAttempts));
            _delaySec = Math.Max(1f, Math.Min(60f, delaySec));
            Attempt = 0;
            WaitingForResult = false;
            _nextAttemptAt = nowSec + _delaySec;
            Active = true;
        }

        public bool Tick(double nowSec, out JoinTarget target)
        {
            if (!Active || WaitingForResult || nowSec < _nextAttemptAt)
            {
                target = null;
                return false;
            }

            Attempt++;
            AttemptTicket++;
            WaitingForResult = true;
            target = Target;
            return true;
        }

        public bool OnAttemptFailed(double nowSec)
        {
            if (!Active || !WaitingForResult) return false;

            WaitingForResult = false;
            if (Attempt >= MaxAttempts)
            {
                Cancel();
                return false;
            }

            _nextAttemptAt = nowSec + _delaySec;
            return true;
        }

        public void TriggerNow(double nowSec)
        {
            if (Active && !WaitingForResult)
                _nextAttemptAt = nowSec;
        }

        public int SecondsRemaining(double nowSec)
        {
            if (!Active || WaitingForResult) return 0;
            return Math.Max(0, (int)Math.Ceiling(_nextAttemptAt - nowSec));
        }

        public void Cancel()
        {
            Active = false;
            Target = null;
            Attempt = 0;
            MaxAttempts = 0;
            WaitingForResult = false;
            _nextAttemptAt = 0;
        }
    }
}
