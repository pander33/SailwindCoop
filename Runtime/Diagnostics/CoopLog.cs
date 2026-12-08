using System;
using System.Collections.Generic;
using BepInEx.Logging;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Controls output to <c>BepInEx/LogOutput.log</c>. The F8 Logging setting persists across sessions.
    /// With logging off, only errors and fatal failures reach the sink, subject to <see cref="SilentErrorBurst"/>
    /// and <see cref="SilentErrorIntervalSec"/>. This keeps failures in guarded game hooks diagnosable.
    /// <para>Use <see cref="ShouldReport"/> for diagnostics triggered by a peer. Throttle per-packet messages
    /// before formatting them, even with logging enabled: repeated stack traces can stall a frame on disk I/O.</para>
    /// </summary>
    public sealed class CoopLog
    {
        /// <summary>Errors emitted verbatim while logging is off, before the interval throttle kicks in.</summary>
        private const int SilentErrorBurst = 10;

        /// <summary>Minimum gap between errors once the burst above is used up (logging off only).</summary>
        private const double SilentErrorIntervalSec = 30.0;

        private readonly ManualLogSource _sink;
        private bool _enabled;

        /// <summary>Bumped every time logging is switched ON; resets every <see cref="Repeat"/> counter
        /// so the first occurrences after switching on are always reported. See <see cref="Repeat"/>.</summary>
        private int _generation;

        private int _silentErrors;
        private DateTime _nextSilentErrorAt = DateTime.MinValue;
        private readonly Queue<string> _recent = new Queue<string>();
        private const int RecentLimit = 32;

        /// <summary>Everything the mod would have logged, kept in memory whether logging is on or
        /// not, for the exported report: a problem is usually noticed after it happened, with
        /// logging off. Nothing here touches the disk.</summary>
        private struct TrailLine
        {
            internal DateTime At;
            internal string Level, Text;
        }

        private readonly Queue<TrailLine> _trail = new Queue<TrailLine>();
        private const int TrailLimit = 400, TrailLineLimit = 300;

        public CoopLog(ManualLogSource sink, bool enabled)
        {
            _sink = sink;
            _enabled = enabled;
        }

        /// <summary>Master switch. False = this mod writes nothing except bounded error reports.</summary>
        public bool Enabled
        {
            get { return _enabled; }
            set
            {
                if (value && !_enabled) _generation++;
                _enabled = value;
            }
        }

        public void LogInfo(object data) { Trail("INFO", data); if (_enabled && _sink != null) _sink.LogInfo(data); }
        public void LogMessage(object data) { Trail("INFO", data); if (_enabled && _sink != null) _sink.LogMessage(data); }
        public void LogWarning(object data) { Remember("WARN", data); if (_enabled && _sink != null) _sink.LogWarning(data); }
        public void LogDebug(object data) { if (_enabled && _sink != null) _sink.LogDebug(data); }

        /// <summary>Ungated (see the class remarks). Bounded by the silent-mode budget.</summary>
        public void LogError(object data) { Emit(LogLevel.Error, data); }

        /// <summary>Ungated (see the class remarks). Bounded by the silent-mode budget.</summary>
        public void LogFatal(object data) { Emit(LogLevel.Fatal, data); }

        /// <summary>
        /// Per-call-site occurrence counter for <see cref="ReportError"/>. A struct rather than a plain
        /// <c>int</c> so it can carry the generation stamp: a site failing since session start would
        /// otherwise run its counter into the thousands while logging was off, and the moment the user
        /// switched logging on "count &lt;= 3" would already be false — minutes of apparent silence right
        /// after being told to turn logging on and reproduce. The stamp resets the count on that switch.
        /// </summary>
        public struct Repeat
        {
            internal int Count;
            internal int Gen;

            /// <summary>How many times this site has fired since logging was last switched on.</summary>
            public int Occurrences { get { return Count; } }
        }

        /// <summary>
        /// Report a repeating internal failure. Builds the message only when the log will emit it,
        /// so a subsystem throwing every frame costs nothing while suppressed. Reaches the log even with
        /// logging off (bounded) — a silent hard failure is indistinguishable from "the mod isn't there".
        /// </summary>
        public void ReportError(string what, object detail, ref Repeat r)
        {
            if (r.Gen != _generation) { r.Gen = _generation; r.Count = 0; }
            r.Count++;
            if (r.Count <= 3) Remember("ERROR", what + ": " + detail);

            if (_enabled)
            {
                if (r.Count > 3 && r.Count % 300 != 0) return;
                if (_sink == null) return;
                _sink.Log(LogLevel.Error, what + " (occurrence #" + r.Count + "): " + detail);
                return;
            }

            if (_sink == null || !AllowWhileOff()) return;
            _sink.Log(LogLevel.Error, what + " (occurrence #" + r.Count + "): " + detail);
            NoteBudgetExhausted();
        }

        /// <summary>
        /// Rate limiter for a GATED site that can fire every frame or every packet — in practice the
        /// diagnostics a remote peer can provoke, which must never write to disk while the user has
        /// logging off. Increments <paramref name="counter"/> and returns true only for the first few
        /// occurrences and then rarely. Call this BEFORE building the message string.
        ///
        /// Suppressed occurrences are deliberately not counted: counting them meant that after the user
        /// finally switched logging on, the first line appeared only at the next multiple of 300.
        /// For internal failures prefer <see cref="ReportError"/>, which keeps that property AND still
        /// reports while logging is off.
        /// </summary>
        public bool ShouldReport(ref int counter)
        {
            if (!_enabled) return false;
            counter++;
            return counter <= 3 || counter % 300 == 0;
        }

        private void Emit(LogLevel level, object data)
        {
            Remember(level.ToString().ToUpperInvariant(), data);
            if (_sink == null) return;
            if (_enabled) { _sink.Log(level, data); return; }
            if (!AllowWhileOff()) return;
            _sink.Log(level, data);
            NoteBudgetExhausted();
        }

        public string[] RecentSnapshot()
        {
            lock (_recent) return _recent.ToArray();
        }

        /// <summary>The last lines of every level, oldest first, with local time of day.</summary>
        public string[] TrailSnapshot()
        {
            TrailLine[] lines;
            lock (_trail) lines = _trail.ToArray();
            var text = new string[lines.Length];
            for (int i = 0; i < lines.Length; i++)
                text[i] = lines[i].At.ToLocalTime().ToString("HH:mm:ss.fff") + " " + lines[i].Level + " " + lines[i].Text;
            return text;
        }

        private void Trail(string level, object data)
        {
            string text = data == null ? "" : data.ToString();
            if (text.Length > TrailLineLimit) text = text.Substring(0, TrailLineLimit);
            lock (_trail)
            {
                while (_trail.Count >= TrailLimit) _trail.Dequeue();
                _trail.Enqueue(new TrailLine { At = DateTime.UtcNow, Level = level, Text = text });
            }
        }

        private void Remember(string level, object data)
        {
            Trail(level, data);
            string text = data == null ? "" : data.ToString();
            if (text.Length > 500) text = text.Substring(0, 500);
            lock (_recent)
            {
                while (_recent.Count >= RecentLimit) _recent.Dequeue();
                _recent.Enqueue(DateTime.UtcNow.ToString("O") + " " + level + " " + text);
            }
        }

        /// <summary>
        /// Budget for the logging-off path. Uses <see cref="DateTime"/> rather than <c>Time.realtimeSinceStartup</c>
        /// on purpose: a logger that throws because it was touched off the main thread would defeat every
        /// containment block that calls it.
        /// </summary>
        private bool AllowWhileOff()
        {
            _silentErrors++;
            if (_silentErrors <= SilentErrorBurst) return true;

            DateTime now = DateTime.UtcNow;
            if (now < _nextSilentErrorAt) return false;
            _nextSilentErrorAt = now.AddSeconds(SilentErrorIntervalSec);
            return true;
        }

        /// <summary>Tell the reader once why the errors below this line are sparse.</summary>
        private void NoteBudgetExhausted()
        {
            if (_silentErrors != SilentErrorBurst || _sink == null) return;
            _sink.Log(LogLevel.Warning,
                      "[Coop] Further errors are rate-limited because logging is off. Turn it on in the " +
                      "co-op menu (F8 -> Logging) and reproduce the problem for the full picture.");
        }
    }
}
