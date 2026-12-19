using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    /// <summary>A remembered host from a successful join (recent or pinned).</summary>
    internal sealed class SavedHostEntry
    {
        public JoinTransport Transport;
        public string Address = "";
        public int Port;
        public string HostName = "";
        public bool IsDedicated;
        public bool Pinned;
        public long LastUsedUnix;

        public string DisplayLabel
        {
            get
            {
                string suffix = IsDedicated ? " (Dedicated)" : "";
                if (!string.IsNullOrWhiteSpace(HostName))
                {
                    string name = HostName.Trim();
                    return Transport == JoinTransport.Steam
                        ? name + " (Steam" + (IsDedicated ? ", Dedicated" : "") + ")"
                        : name + " (" + JoinPreferences.FormatEndpoint(Address, Port) + (IsDedicated ? ", Dedicated" : "") + ")";
                }

                return Transport == JoinTransport.Steam
                    ? "Steam " + Address + suffix
                    : JoinPreferences.FormatEndpoint(Address, Port) + suffix;
            }
        }

        internal bool IsDedicatedUdpEndpoint => HostBookmarks.IsDedicatedUdpEndpoint(Transport, IsDedicated, Address, Port);

        public string ShortEndpoint => Transport == JoinTransport.Steam
            ? Address
            : JoinPreferences.FormatEndpoint(Address, Port);

        public JoinTarget ToTarget(string playerName)
        {
            return new JoinTarget(Transport, Address, Port, playerName, HostName, IsDedicated);
        }

        public bool Matches(JoinTransport transport, string address, int port, bool isDedicated = false)
        {
            return Transport == transport &&
                   IsDedicated == isDedicated &&
                   (transport == JoinTransport.Steam || Port == port) &&
                   string.Equals(Address, address ?? "", StringComparison.OrdinalIgnoreCase);
        }
    }

    /// <summary>Persists pinned and recent co-op hosts across sessions without Unity dependencies.</summary>
    internal sealed class HostBookmarks
    {
        public const int MaxPinned = 5;
        public const int MaxRecent = 5;

        private const string LineVersion = "v1";
        private static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(false);

        private readonly List<SavedHostEntry> _entries = new List<SavedHostEntry>();
        private readonly Action<string> _log;
        private SavedHostEntry[] _snapshot;

        public HostBookmarks(Action<string> log = null)
        {
            _log = log;
        }

        // A saved remote server must not disappear just because its status probe is
        // pending or timed out. Its address remains joinable, but it is not shown as live.
        internal static bool IsDedicatedUdpEndpoint(JoinTransport transport, bool dedicated, string address, int port)
            => dedicated && transport == JoinTransport.Lan && port >= 1 && port <= 65535 &&
               !string.IsNullOrWhiteSpace(address);

        internal static IEnumerable<SavedHostEntry> DedicatedWithoutLiveStatus(
            SavedHostEntry[] entries, Func<SavedHostEntry, bool> alreadyListed)
        {
            if (entries == null) yield break;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (SavedHostEntry entry in entries)
            {
                if (entry?.IsDedicatedUdpEndpoint != true) continue;
                string key = JoinPreferences.FormatEndpoint(entry.Address.Trim(), entry.Port);
                if (seen.Add(key) && !alreadyListed(entry)) yield return entry;
            }
        }

        public void Load(string path)
        {
            _entries.Clear();
            _snapshot = null;
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                bool recovered;
                List<SavedHostEntry> loaded = AtomicSaveFile.Read(path, ReadEntries, out recovered);
                if (loaded != null)
                {
                    for (int i = 0; i < loaded.Count; i++)
                        MergeLoadedEntry(loaded[i]);
                }
            }
            catch
            {
                _entries.Clear();
            }

            TrimAndSort();
            _snapshot = null;
        }

        public void Save(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;

            try
            {
                string dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir))
                    Directory.CreateDirectory(dir);

                AtomicSaveFile.Write(path, WriteEntries, preserveBackup: false);
            }
            catch (Exception e)
            {
                _log?.Invoke("[Bookmarks] Could not save hosts list: " + e.Message);
            }
        }

        public void RecordSuccess(JoinTarget target, string hostName, long nowUnix, string savePath = null)
        {
            if (target == null || string.IsNullOrWhiteSpace(target.Address)) return;

            string address = target.Address.Trim();
            int port = target.Transport == JoinTransport.Steam && !target.IsDedicated ? 0 : target.Port;
            string resolvedName = !string.IsNullOrWhiteSpace(hostName)
                ? hostName.Trim()
                : (!string.IsNullOrWhiteSpace(target.HostName) ? target.HostName.Trim() : "");

            SavedHostEntry existing = FindEntry(target.Transport, address, port, target.IsDedicated);
            if (existing != null)
            {
                existing.LastUsedUnix = nowUnix;
                if (!string.IsNullOrWhiteSpace(resolvedName))
                    existing.HostName = resolvedName;
            }
            else
            {
                _entries.Add(new SavedHostEntry
                {
                    Transport = target.Transport,
                    Address = address,
                    Port = port,
                    HostName = resolvedName,
                    IsDedicated = target.IsDedicated,
                    Pinned = false,
                    LastUsedUnix = nowUnix
                });
            }

            TrimAndSort();
            _snapshot = null;
            if (savePath != null) Save(savePath);
        }

        public bool TogglePin(JoinTransport transport, string address, int port, string savePath = null, bool isDedicated = false)
        {
            SavedHostEntry entry = FindEntry(transport, address, port, isDedicated);
            if (entry == null) return false;

            entry.Pinned = !entry.Pinned;
            if (entry.Pinned)
                EnforcePinCap(entry);

            TrimAndSort();
            _snapshot = null;
            if (savePath != null) Save(savePath);
            return true;
        }

        public bool Remove(JoinTransport transport, string address, int port, string savePath = null, bool isDedicated = false)
        {
            bool removed = false;
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (_entries[i].Matches(transport, address, port, isDedicated))
                {
                    _entries.RemoveAt(i);
                    removed = true;
                }
            }

            if (!removed) return false;

            _snapshot = null;
            if (savePath != null) Save(savePath);
            return true;
        }

        public SavedHostEntry[] Snapshot()
        {
            return _snapshot ?? (_snapshot = _entries.ToArray());
        }

        private SavedHostEntry FindEntry(JoinTransport transport, string address, int port, bool isDedicated = false)
        {
            string normalized = (address ?? "").Trim();
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Matches(transport, normalized, port, isDedicated))
                    return _entries[i];
            }
            return null;
        }

        private void MergeLoadedEntry(SavedHostEntry incoming)
        {
            if (incoming == null || string.IsNullOrWhiteSpace(incoming.Address)) return;

            SavedHostEntry existing = FindEntry(incoming.Transport, incoming.Address, incoming.Port, incoming.IsDedicated);
            if (existing == null)
            {
                _entries.Add(incoming);
                return;
            }

            existing.Pinned |= incoming.Pinned;
            if (incoming.LastUsedUnix >= existing.LastUsedUnix)
            {
                existing.LastUsedUnix = incoming.LastUsedUnix;
                if (!string.IsNullOrWhiteSpace(incoming.HostName))
                    existing.HostName = incoming.HostName;
            }
            else if (string.IsNullOrWhiteSpace(existing.HostName) && !string.IsNullOrWhiteSpace(incoming.HostName))
            {
                existing.HostName = incoming.HostName;
            }
        }

        private void EnforcePinCap(SavedHostEntry keepPinned)
        {
            int pinnedCount = 0;
            for (int i = 0; i < _entries.Count; i++)
            {
                if (_entries[i].Pinned) pinnedCount++;
            }

            while (pinnedCount > MaxPinned)
            {
                SavedHostEntry oldest = null;
                for (int i = 0; i < _entries.Count; i++)
                {
                    SavedHostEntry candidate = _entries[i];
                    if (!candidate.Pinned || ReferenceEquals(candidate, keepPinned)) continue;
                    if (oldest == null || candidate.LastUsedUnix < oldest.LastUsedUnix)
                        oldest = candidate;
                }
                if (oldest == null) break;
                oldest.Pinned = false;
                pinnedCount--;
            }
        }

        private void TrimAndSort()
        {
            var pinned = new List<SavedHostEntry>();
            var recent = new List<SavedHostEntry>();

            for (int i = 0; i < _entries.Count; i++)
            {
                SavedHostEntry entry = _entries[i];
                if (entry.Pinned) pinned.Add(entry);
                else recent.Add(entry);
            }

            pinned.Sort(CompareByRecencyThenEndpoint);
            if (pinned.Count > MaxPinned)
            {
                for (int i = MaxPinned; i < pinned.Count; i++)
                {
                    pinned[i].Pinned = false;
                    recent.Add(pinned[i]);
                }
                pinned.RemoveRange(MaxPinned, pinned.Count - MaxPinned);
            }

            recent.Sort(CompareByRecencyThenEndpoint);
            if (recent.Count > MaxRecent)
                recent.RemoveRange(MaxRecent, recent.Count - MaxRecent);

            _entries.Clear();
            _entries.AddRange(pinned);
            _entries.AddRange(recent);
            _entries.Sort(CompareFinal);
        }

        private static int CompareFinal(SavedHostEntry a, SavedHostEntry b)
        {
            int pinCmp = b.Pinned.CompareTo(a.Pinned);
            if (pinCmp != 0) return pinCmp;
            return CompareByRecencyThenEndpoint(a, b);
        }

        private static int CompareByRecencyThenEndpoint(SavedHostEntry a, SavedHostEntry b)
        {
            int timeCmp = b.LastUsedUnix.CompareTo(a.LastUsedUnix);
            if (timeCmp != 0) return timeCmp;

            int transportCmp = a.Transport.CompareTo(b.Transport);
            if (transportCmp != 0) return transportCmp;

            int addrCmp = string.Compare(a.Address, b.Address, StringComparison.OrdinalIgnoreCase);
            if (addrCmp != 0) return addrCmp;

            return a.Port.CompareTo(b.Port);
        }

        private void WriteEntries(Stream stream)
        {
            using (var writer = new StreamWriter(stream, Utf8NoBom, 4096, true))
            {
                writer.NewLine = "\n";
                for (int i = 0; i < _entries.Count; i++)
                {
                    SavedHostEntry e = _entries[i];
                    writer.Write(e.IsDedicated ? "v2" : LineVersion);
                    writer.Write('|');
                    writer.Write(e.Pinned ? '1' : '0');
                    writer.Write('|');
                    writer.Write(e.Transport == JoinTransport.Steam ? 'S' : 'L');
                    writer.Write('|');
                    writer.Write((e.Address ?? "").Trim());
                    writer.Write('|');
                    writer.Write(e.Port.ToString(CultureInfo.InvariantCulture));
                    writer.Write('|');
                    writer.Write(e.LastUsedUnix.ToString(CultureInfo.InvariantCulture));
                    writer.Write('|');
                    if (e.IsDedicated)
                    {
                        writer.Write(Escape(e.HostName));
                        writer.Write("|D");
                        writer.WriteLine();
                    }
                    else
                    {
                        writer.WriteLine(Escape(e.HostName));
                    }
                }
                writer.Flush();
            }
        }

        private static List<SavedHostEntry> ReadEntries(Stream stream)
        {
            var result = new List<SavedHostEntry>();
            using (var reader = new StreamReader(stream, Encoding.UTF8, true, 4096, true))
            {
                string line;
                while ((line = reader.ReadLine()) != null)
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    SavedHostEntry entry;
                    if (TryParseLine(line, out entry))
                        result.Add(entry);
                }
            }
            return result;
        }

        private static bool TryParseLine(string line, out SavedHostEntry entry)
        {
            entry = null;
            List<string> fields = SplitFields(line);
            bool isV2 = fields.Count == 8 && string.Equals(fields[0], "v2", StringComparison.Ordinal);
            bool isV1 = fields.Count == 7 && string.Equals(fields[0], LineVersion, StringComparison.Ordinal);
            if (!isV1 && !isV2) return false;

            bool isDedicated = isV2 && string.Equals(fields[7], "D", StringComparison.OrdinalIgnoreCase);

            bool pinned;
            if (fields[1] == "1") pinned = true;
            else if (fields[1] == "0") pinned = false;
            else return false;

            JoinTransport transport;
            if (fields[2] == "L") transport = JoinTransport.Lan;
            else if (fields[2] == "S") transport = JoinTransport.Steam;
            else return false;

            string address = (fields[3] ?? "").Trim();
            if (string.IsNullOrEmpty(address)) return false;

            int port;
            if (!int.TryParse(fields[4], NumberStyles.Integer, CultureInfo.InvariantCulture, out port))
                return false;

            if (transport == JoinTransport.Lan)
            {
                if (port < 1 || port > 65535) return false;
            }
            else
            {
                if (port < 0 || port > 65535) return false;
                if (!isDedicated) port = 0;
            }

            long lastUsedUnix;
            if (!long.TryParse(fields[5], NumberStyles.Integer, CultureInfo.InvariantCulture, out lastUsedUnix))
                return false;

            entry = new SavedHostEntry
            {
                Transport = transport,
                Address = address,
                Port = port,
                HostName = Unescape(fields[6]),
                IsDedicated = isDedicated,
                Pinned = pinned,
                LastUsedUnix = lastUsedUnix
            };
            return true;
        }

        private static List<string> SplitFields(string line)
        {
            var fields = new List<string>(7);
            int start = 0;
            bool escaped = false;
            for (int i = 0; i < line.Length; i++)
            {
                char c = line[i];
                if (escaped)
                {
                    escaped = false;
                    continue;
                }
                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }
                if (c == '|')
                {
                    fields.Add(line.Substring(start, i - start));
                    start = i + 1;
                }
            }
            fields.Add(line.Substring(start));
            return fields;
        }

        private static string Escape(string value)
        {
            if (string.IsNullOrEmpty(value)) return "";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\\') sb.Append("\\\\");
                else if (c == '|') sb.Append("\\|");
                else if (c == '\n') sb.Append("\\n");
                else if (c == '\r') sb.Append("\\r");
                else sb.Append(c);
            }
            return sb.ToString();
        }

        private static string Unescape(string value)
        {
            if (string.IsNullOrEmpty(value) || value.IndexOf('\\') < 0) return value ?? "";
            var sb = new StringBuilder(value.Length);
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (c == '\\' && i + 1 < value.Length)
                {
                    char next = value[++i];
                    if (next == 'n') sb.Append('\n');
                    else if (next == 'r') sb.Append('\r');
                    else sb.Append(next);
                }
                else
                {
                    sb.Append(c);
                }
            }
            return sb.ToString();
        }
    }
}
