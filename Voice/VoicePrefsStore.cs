using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Atomic per-player mute/volume preference store keyed by privacy-safe <c>VoiceKey</c>
    /// (stored next to player-identity.txt in BepInEx/config/SailwindCoop/voice_peers.txt).
    /// Format per line: VoiceKey &lt;TAB&gt; muted(0|1) &lt;TAB&gt; volume(0.00..2.00)
    /// </summary>
    internal sealed class VoicePrefsStore
    {
        public struct Entry
        {
            public bool Muted;
            public float Volume;
        }

        private const string Header = "# Per-player voice settings (VoiceKey <TAB> Muted(0|1) <TAB> Volume(0.00..2.00)).";
        private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly UTF8Encoding Utf8Write = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        private readonly Dictionary<string, Entry> _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly List<string> _keptLines = new List<string>();
        private string _path;

        public bool LoadFailed { get; private set; }

        public void Load(string path, Action<string> warn = null)
        {
            _path = path;
            _entries.Clear();
            _keptLines.Clear();
            LoadFailed = false;
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                if (!File.Exists(path) && !File.Exists(path + ".bak")) return;
                string raw = AtomicSaveFile.Read(path, stream =>
                {
                    using (var reader = new StreamReader(stream, Utf8Strict, detectEncodingFromByteOrderMarks: false))
                        return reader.ReadToEnd();
                }, out _);

                using (var sr = new StringReader(raw))
                {
                    string line;
                    while ((line = sr.ReadLine()) != null)
                        TakeLine(line);
                }
            }
            catch (Exception e)
            {
                LoadFailed = true;
                try { warn?.Invoke("[VoicePrefs] Could not read " + path + ": " + e.Message); }
                catch { }
            }
        }

        public Entry Get(string voiceKey)
        {
            string key = SanitizeKey(voiceKey);
            if (key.Length > 0 && _entries.TryGetValue(key, out Entry entry))
                return entry;
            return new Entry { Muted = false, Volume = 1f };
        }

        public bool IsMuted(string voiceKey) => Get(voiceKey).Muted;

        public float GetVolume(string voiceKey) => Get(voiceKey).Volume;

        public void Set(string voiceKey, bool muted, float volume, Action<string> warn = null)
        {
            string key = SanitizeKey(voiceKey);
            if (key.Length == 0) return;
            float clamped = ClampVolume(volume);

            if (!muted && Math.Abs(clamped - 1f) < 0.005f)
                _entries.Remove(key);
            else
                _entries[key] = new Entry { Muted = muted, Volume = clamped };

            if (!IsTransientKey(key)) Save(warn);
        }

        private void TakeLine(string line)
        {
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
            {
                _keptLines.Add(line);
                return;
            }

            string[] parts = line.Split('\t');
            if (parts.Length < 3 || string.IsNullOrWhiteSpace(parts[0]))
            {
                _keptLines.Add(line);
                return;
            }

            string key = SanitizeKey(parts[0]);
            if (key.Length == 0 || IsTransientKey(key))
            {
                if (key.Length == 0) _keptLines.Add(line);
                return;
            }
            bool muted = parts[1].Trim() == "1";
            if (!float.TryParse(parts[2].Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out float vol))
                vol = 1f;

            _entries[key] = new Entry { Muted = muted, Volume = ClampVolume(vol) };
        }

        private void Save(Action<string> warn)
        {
            if (string.IsNullOrWhiteSpace(_path) || LoadFailed) return;
            try
            {
                string dir = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                var sb = new StringBuilder();
                if (_keptLines.Count == 0)
                    sb.AppendLine(Header);
                else
                    for (int i = 0; i < _keptLines.Count; i++)
                        sb.AppendLine(_keptLines[i]);

                var keys = new List<string>(_entries.Keys);
                keys.Sort(StringComparer.Ordinal);
                for (int i = 0; i < keys.Count; i++)
                {
                    if (IsTransientKey(keys[i])) continue;
                    Entry e = _entries[keys[i]];
                    sb.Append(keys[i])
                      .Append('\t')
                      .Append(e.Muted ? '1' : '0')
                      .Append('\t')
                      .Append(e.Volume.ToString("F2", CultureInfo.InvariantCulture))
                      .AppendLine();
                }

                byte[] bytes = Utf8Write.GetBytes(sb.ToString());
                AtomicSaveFile.Write(_path, s => s.Write(bytes, 0, bytes.Length));
            }
            catch (Exception e)
            {
                try { warn?.Invoke("[VoicePrefs] Could not save " + _path + ": " + e.Message); }
                catch { }
            }
        }

        internal static bool IsTransientKey(string key)
            => !string.IsNullOrEmpty(key) && key.StartsWith("netid-", StringComparison.OrdinalIgnoreCase);

        public void RemoveTransient(uint netId)
        {
            if (netId == 0) return;
            _entries.Remove(Net.VoiceKeyUtil.Derive("", netId));
        }

        public void ClearTransient()
        {
            if (_entries.Count == 0) return;
            List<string> toRemove = null;
            foreach (var kv in _entries)
            {
                if (IsTransientKey(kv.Key))
                {
                    if (toRemove == null) toRemove = new List<string>();
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove != null)
            {
                for (int i = 0; i < toRemove.Count; i++)
                    _entries.Remove(toRemove[i]);
            }
        }

        internal static string SanitizeKey(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            int len = raw.Length;
            if (len <= 40 && raw[0] != '#' && !char.IsWhiteSpace(raw[0]) && !char.IsWhiteSpace(raw[len - 1]))
            {
                bool clean = true;
                for (int i = 0; i < len; i++)
                {
                    if (char.IsControl(raw[i])) { clean = false; break; }
                }
                if (clean) return raw;
            }

            if (string.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            var sb = new StringBuilder(trimmed.Length);
            for (int i = 0; i < trimmed.Length; i++)
            {
                char c = trimmed[i];
                if (char.IsControl(c) || c == '\t' || c == '\r' || c == '\n') continue;
                sb.Append(c);
                if (sb.Length >= 40) break;
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length == 0) return "";
            if (cleaned[0] == '#') cleaned = "_" + cleaned.Substring(1);
            return cleaned;
        }

        private static float ClampVolume(float vol)
        {
            if (float.IsNaN(vol) || float.IsInfinity(vol)) return 1f;
            if (vol < 0f) return 0f;
            if (vol > 2f) return 2f;
            return vol;
        }
    }
}
