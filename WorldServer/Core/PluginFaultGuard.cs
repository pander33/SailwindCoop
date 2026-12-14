using System;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Sliding-window circuit breaker shared across v1-v3 and v4 plugin hosts,
    /// event subscriptions, scheduled jobs, commands, and panel RPC handlers.
    /// </summary>
    public sealed class PluginFaultGuard
    {
        public const int DefaultMaxErrorsPerWindow = 50;
        public const long DefaultErrorWindowMs = 5000L;

        private readonly int _maxErrorsPerWindow;
        private readonly long _errorWindowMs;
        private long _windowStartUtcMs;
        private int _windowErrors;

        public string PluginGuid { get; }
        public bool Suspended { get; private set; }
        public int TotalErrorCount { get; private set; }

        public PluginFaultGuard(string pluginGuid, int maxErrorsPerWindow = DefaultMaxErrorsPerWindow, long errorWindowMs = DefaultErrorWindowMs)
        {
            PluginGuid = pluginGuid ?? "";
            _maxErrorsPerWindow = Math.Max(1, maxErrorsPerWindow);
            _errorWindowMs = Math.Max(500L, errorWindowMs);
        }

        /// <summary>
        /// Records an unhandled plugin exception. Returns true if this fault tripped the circuit breaker
        /// and transitioned the plugin into the suspended state.
        /// </summary>
        public bool RecordFault(string hookName, Exception error, Action<string> log = null)
        {
            TotalErrorCount++;
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (_windowStartUtcMs == 0L || nowMs - _windowStartUtcMs > _errorWindowMs)
            {
                _windowStartUtcMs = nowMs;
                _windowErrors = 0;
            }
            _windowErrors++;

            log?.Invoke("[ServerPlugin] Fault in " + PluginGuid + "." + (hookName ?? "Callback") +
                " (#" + TotalErrorCount + "): " + (error != null ? error.Message : "unknown"));

            if (!Suspended && _windowErrors > _maxErrorsPerWindow)
            {
                Suspended = true;
                log?.Invoke("[ServerPlugin] Suspended faulted plugin " + PluginGuid + " (exceeded " + _maxErrorsPerWindow + " errors in " + _errorWindowMs + " ms).");
                return true;
            }

            return false;
        }

        public void ForceSuspend(string hookName, Exception error, Action<string> log = null)
        {
            TotalErrorCount++;
            Suspended = true;
            log?.Invoke("[ServerPlugin] Suspended plugin " + PluginGuid + " after fatal " + (hookName ?? "startup") +
                " error: " + (error != null ? error.Message : "unknown"));
        }
    }
}
