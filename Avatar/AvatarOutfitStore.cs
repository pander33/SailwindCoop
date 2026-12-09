using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.Avatar
{
    /// <summary>
    /// Persistent user outfit library saved next to player-identity.txt under BepInEx/config/SailwindCoop/outfits.txt.
    /// Format per line: Name &lt;TAB&gt; npc:custom|...  Comments (#) and unknown lines are preserved on save.
    /// Pure C# (no UnityEngine dependency) so RuntimeSmoke tests cover load/merge/save safety directly.
    /// </summary>
    public sealed class AvatarOutfitStore
    {
        public sealed class OutfitEntry
        {
            public string Name;
            public string Key;
        }

        public const int MaxNameLength = 24;
        private const string Header = "# Saved crew outfits (Name <TAB> Look). Copy a line to share.";
        private static readonly UTF8Encoding Utf8Strict = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
        private static readonly UTF8Encoding Utf8Write = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);

        public readonly List<OutfitEntry> Outfits = new List<OutfitEntry>();
        private readonly List<string> _keptLines = new List<string>();
        private readonly HashSet<string> _seenLines = new HashSet<string>(StringComparer.Ordinal);

        public bool LoadFailed { get; private set; }

        public void Load(string path, Action<string> warn = null)
        {
            Outfits.Clear();
            _keptLines.Clear();
            _seenLines.Clear();
            LoadFailed = false;
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                foreach (string line in ReadLinesStrict(path))
                    TakeLine(line);
            }
            catch (Exception e)
            {
                LoadFailed = true;
                warn?.Invoke("[Outfits] Could not read saved outfits: " + e.Message);
            }
        }

        public bool Save(string path, Action<string> warn = null)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            if (LoadFailed)
            {
                // Re-try reading in case file lock/corrupt state cleared; refuse overwrite if still failing.
                try
                {
                    var probe = ReadLinesStrict(path);
                    LoadFailed = false;
                    foreach (string line in probe)
                        if (!_seenLines.Contains(line)) TakeLine(line);
                }
                catch (Exception e)
                {
                    warn?.Invoke("[Outfits] Refused to overwrite unreadable outfits file: " + e.Message);
                    return false;
                }
            }

            string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                if (File.Exists(path))
                {
                    foreach (string line in ReadLinesStrict(path))
                        if (!_seenLines.Contains(line)) TakeLine(line);
                }

                var output = new List<string>(Outfits.Count + _keptLines.Count + 1) { Header };
                foreach (OutfitEntry entry in Outfits)
                {
                    if (entry == null || string.IsNullOrEmpty(entry.Name) || string.IsNullOrEmpty(entry.Key)) continue;
                    output.Add(entry.Name + "\t" + entry.Key);
                }
                output.AddRange(_keptLines);

                using (var fs = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(fs, Utf8Write))
                {
                    writer.NewLine = "\r\n";
                    for (int i = 0; i < output.Count; i++)
                        writer.WriteLine(output[i]);
                }

                if (File.Exists(path))
                    File.Replace(temp, path, destinationBackupFileName: null, ignoreMetadataErrors: true);
                else
                    File.Move(temp, path);

                _seenLines.Clear();
                foreach (string line in output) _seenLines.Add(line);
                return true;
            }
            catch (Exception e)
            {
                warn?.Invoke("[Outfits] Could not save outfits: " + e.Message);
                try { if (File.Exists(temp)) File.Delete(temp); } catch { }
                return false;
            }
        }

        public static bool IsSaveableOutfitKey(string cleanKey)
            => NpcAppearance.IsCustomKey(cleanKey) || NpcAppearance.IsLegacyNpcKey(cleanKey);

        public bool Upsert(string rawName, string key, out string cleanName)
        {
            cleanName = CleanName(rawName);
            if (cleanName.Length == 0) cleanName = NextName();
            if (string.IsNullOrWhiteSpace(key) || key.Trim().Length > NpcAppearance.MaxAvatarKeyChars)
                return false;
            string cleanKey = NpcAppearance.SanitizeSelection(key);
            if (!IsSaveableOutfitKey(cleanKey)) return false;

            for (int i = 0; i < Outfits.Count; i++)
            {
                if (string.Equals(Outfits[i].Name, cleanName, StringComparison.OrdinalIgnoreCase))
                {
                    Outfits[i].Name = cleanName;
                    Outfits[i].Key = cleanKey;
                    return true;
                }
            }
            Outfits.Add(new OutfitEntry { Name = cleanName, Key = cleanKey });
            return true;
        }

        public bool DeleteAt(int index)
        {
            if (index < 0 || index >= Outfits.Count) return false;
            Outfits.RemoveAt(index);
            return true;
        }

        public string FindNameForKey(string key)
        {
            if (string.IsNullOrEmpty(key)) return null;
            for (int i = 0; i < Outfits.Count; i++)
                if (string.Equals(Outfits[i].Key, key, StringComparison.OrdinalIgnoreCase))
                    return Outfits[i].Name;
            return null;
        }

        public string NextName()
        {
            for (int n = 1; ; n++)
            {
                string candidate = "Outfit " + n;
                bool taken = false;
                for (int i = 0; i < Outfits.Count; i++)
                {
                    if (string.Equals(Outfits[i].Name, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        taken = true;
                        break;
                    }
                }
                if (!taken) return candidate;
            }
        }

        public static string CleanName(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return "";
            var sb = new StringBuilder(raw.Length);
            for (int i = 0; i < raw.Length; i++)
            {
                char ch = raw[i];
                if (!char.IsControl(ch)) sb.Append(ch);
            }
            string clean = sb.ToString().Trim();
            if (clean.Length > MaxNameLength)
                clean = clean.Substring(0, MaxNameLength).TrimEnd();
            return clean.TrimStart('#', ' ');
        }

        private static List<string> ReadLinesStrict(string path)
        {
            var lines = new List<string>();
            if (!File.Exists(path)) return lines;
            byte[] bytes = File.ReadAllBytes(path);
            using (var ms = new MemoryStream(bytes))
            using (var reader = new StreamReader(ms, Utf8Strict, detectEncodingFromByteOrderMarks: true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                    lines.Add(line);
            }
            return lines;
        }

        private void TakeLine(string line)
        {
            _seenLines.Add(line);
            if (line.Trim().Length == 0 || line == Header) return;
            if (line[0] == '#') { _keptLines.Add(line); return; }

            int tab = line.IndexOf('\t');
            string name = tab > 0 ? CleanName(line.Substring(0, tab)) : "";
            string rawKey = tab > 0 ? line.Substring(tab + 1) : "";
            string key = rawKey.Trim().Length <= NpcAppearance.MaxAvatarKeyChars
                ? NpcAppearance.SanitizeSelection(rawKey)
                : "";
            if (name.Length == 0 || !IsSaveableOutfitKey(key))
            {
                _keptLines.Add(line);
                return;
            }

            // Deduplicate if external edits repeated a name.
            for (int i = 0; i < Outfits.Count; i++)
            {
                if (string.Equals(Outfits[i].Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    Outfits[i].Key = key;
                    return;
                }
            }
            Outfits.Add(new OutfitEntry { Name = name, Key = key });
        }
    }
}
