using System;

namespace SailwindCoop.ModApi
{
    /// <summary>
    /// Isolates exceptions inside third-party mod handlers and trips a per-session circuit
    /// breaker when a handler throws more than 50 errors within a 5-second sliding window.
    /// </summary>
    public sealed class ModFaultTracker
    {
        public const int DefaultMaxErrorsPerWindow = 50;
        public const long DefaultWindowDurationMs = 5000L;

        private readonly string _modLabel;
        private readonly int _maxErrorsPerWindow;
        private readonly long _windowDurationMs;
        private readonly Action<string> _logError;
        private readonly Action<string> _onTrippedNotice;

        private bool _hasWindowStart;
        private long _windowStartMs;
        private int _windowErrors;

        public long TotalErrors { get; private set; }
        public int WindowErrors => _windowErrors;
        public bool IsTripped { get; private set; }

        public ModFaultTracker(
            string modLabel,
            int maxErrorsPerWindow = DefaultMaxErrorsPerWindow,
            long windowDurationMs = DefaultWindowDurationMs,
            Action<string> logError = null,
            Action<string> onTrippedNotice = null)
        {
            _modLabel = string.IsNullOrWhiteSpace(modLabel) ? "unknown-mod" : modLabel.Trim();
            _maxErrorsPerWindow = Math.Max(1, maxErrorsPerWindow);
            _windowDurationMs = Math.Max(100L, windowDurationMs);
            _logError = logError;
            _onTrippedNotice = onTrippedNotice;
        }

        public bool ExecuteGuarded(string site, long nowMs, Action action)
        {
            if (IsTripped || action == null)
                return false;

            try
            {
                action();
                return true;
            }
            catch (Exception ex)
            {
                RecordFault(site, nowMs, ex);
                return false;
            }
        }

        public void RecordFault(string site, long nowMs, Exception ex)
        {
            TotalErrors++;
            if (!_hasWindowStart || nowMs < _windowStartMs || nowMs - _windowStartMs > _windowDurationMs)
            {
                _hasWindowStart = true;
                _windowStartMs = nowMs;
                _windowErrors = 1;
            }
            else
            {
                _windowErrors++;
            }

            if (TotalErrors <= 5 || TotalErrors % 25 == 0)
            {
                _logError?.Invoke("[ModApi][" + _modLabel + "] Exception in " + (site ?? "callback") + ": " +
                    (ex != null ? ex.Message : "unknown error"));
            }

            if (!IsTripped && _windowErrors > _maxErrorsPerWindow)
            {
                IsTripped = true;
                string tripMsg = "Mod '" + _modLabel + "' exceeded " + _maxErrorsPerWindow +
                    " errors in " + (_windowDurationMs / 1000.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) +
                    "s and was muted for this session.";
                _logError?.Invoke("[ModApi] Circuit breaker tripped: " + tripMsg);
                _onTrippedNotice?.Invoke(tripMsg);
            }
        }

        public void ResetForNewSession()
        {
            IsTripped = false;
            TotalErrors = 0;
            _hasWindowStart = false;
            _windowStartMs = 0L;
            _windowErrors = 0;
        }
    }
}
