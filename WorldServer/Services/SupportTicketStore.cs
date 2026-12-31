using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Sync;

namespace SailwindCoop.WorldServer
{
    internal sealed class SupportTicketRecord
    {
        public string Id = "";
        public string ReportId = "";
        public long CreatedUtcMs;
        public string Status = "open";
        public bool PlayerCancelled = false;
        public string WorldId = "";
        public string WorldName = "";
        public string PlayerId = "";
        public string PlayerName = "";
        public uint NetId;
        public string CrewId = "";
        public string CrewName = "";
        public float PosX, PosY, PosZ;
        public bool HasPosition;
        public ushort BoatIndex;
        public uint BubbleId;
        public string ClientVersion = "";
        public string ClientEdition = "";
        public string Description = "";
        public bool HasLogs;
        public string LogsFile = "";
        public int LogsBytes;
        public string LogsSha256 = "";
    }

    /// <summary>
    /// Durable store for player-submitted admin help tickets and optional client diagnostic archives.
    /// Written by the dedicated server into <c>logs/support-tickets/</c> and read by the web panel.
    /// </summary>
    internal sealed class SupportTicketStore
    {
        internal const int DefaultMaxTickets = 100;
        internal const long DefaultMaxTotalBytes = 150L * 1024L * 1024L;

        private readonly string _directory;
        private readonly Action<string> _warn;
        private readonly int _maxTickets;
        private readonly long _maxTotalBytes;
        private readonly object _gate = new object();
        private readonly Dictionary<Guid, string> _latestTicketByPlayer = new Dictionary<Guid, string>();
        private long _openCheckedUtcTicks;
        private long _openScannedUtcTicks;
        private DateTime _openScannedStamp;
        private int _cachedOpenCount;

        internal string DirectoryPath => _directory;

        internal SupportTicketStore(string directory, Action<string> warn = null,
            int maxTickets = DefaultMaxTickets, long maxTotalBytes = DefaultMaxTotalBytes)
        {
            _directory = directory ?? "";
            _warn = warn;
            _maxTickets = Math.Max(1, maxTickets);
            _maxTotalBytes = Math.Max(4 * 1024 * 1024L, maxTotalBytes);
        }

        internal bool SaveTicket(SupportTicketRecord ticket, byte[] logArchiveBytes, out string savedId)
        {
            savedId = "";
            if (ticket == null || string.IsNullOrWhiteSpace(_directory)) return false;

            lock (_gate)
            {
                // Until this ticket is on disk the player has none: a cancel must not reach the previous one.
                bool hasPlayer = Guid.TryParseExact(ticket.PlayerId, "N", out Guid pid) && pid != Guid.Empty;
                if (hasPlayer) _latestTicketByPlayer.Remove(pid);
                string zipPath = "";
                try
                {
                    Directory.CreateDirectory(_directory);
                    DateTime utc = DateTimeOffset.FromUnixTimeMilliseconds(
                        ticket.CreatedUtcMs > 0 ? ticket.CreatedUtcMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).UtcDateTime;
                    string shortId = Guid.NewGuid().ToString("N").Substring(0, 8);
                    string id = utc.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + shortId;
                    ticket.Id = id;

                    if (logArchiveBytes != null && logArchiveBytes.Length > 0)
                    {
                        string zipName = id + ".zip";
                        zipPath = Path.Combine(_directory, zipName);
                        WriteAtomicBytes(zipPath, logArchiveBytes);
                        ticket.HasLogs = true;
                        ticket.LogsFile = zipName;
                        ticket.LogsBytes = logArchiveBytes.Length;
                        ticket.LogsSha256 = ComputeSha256Hex(logArchiveBytes);
                    }
                    else
                    {
                        ticket.HasLogs = false;
                        ticket.LogsFile = "";
                        ticket.LogsBytes = 0;
                        ticket.LogsSha256 = "";
                    }

                    string jsonPath = Path.Combine(_directory, id + ".json");
                    WriteAtomicText(jsonPath, SerializeTicket(ticket));

                    if (hasPlayer) _latestTicketByPlayer[pid] = id;

                    PruneLocked();
                    _openCheckedUtcTicks = _openScannedUtcTicks = 0;
                    savedId = id;
                    return true;
                }
                catch (Exception ex)
                {
                    // Pruning works from the .json files, so an archive without one would stay forever.
                    if (zipPath.Length > 0) TryDelete(zipPath);
                    _warn?.Invoke("[Support] Failed to save help ticket: " + ex.Message);
                    return false;
                }
            }
        }

        internal void MarkPlayerCancelled(Guid playerId)
        {
            if (playerId == Guid.Empty || string.IsNullOrWhiteSpace(_directory)) return;
            lock (_gate)
            {
                if (!_latestTicketByPlayer.TryGetValue(playerId, out string id) || string.IsNullOrEmpty(id))
                    return;
                string jsonPath = Path.Combine(_directory, id + ".json");
                if (!File.Exists(jsonPath)) return;
                try
                {
                    var obj = SimpleJson.ParseObject(File.ReadAllText(jsonPath, Encoding.UTF8));
                    if (obj == null) return;
                    if (!string.Equals(SimpleJson.GetString(obj, "status", "open"), "open", StringComparison.OrdinalIgnoreCase))
                        return;
                    obj["playerCancelled"] = true;
                    WriteAtomicText(jsonPath, SimpleJson.SerializeObject(obj, false));
                }
                catch (Exception ex)
                {
                    _warn?.Invoke("[Support] Failed to mark ticket cancelled: " + ex.Message);
                }
            }
        }

        /// <summary>Open tickets for the panel status. Runs on the server loop, so the files are read again only
        /// when the directory changed (every write here and in the panel is a rename) or once a minute.</summary>
        internal int CountOpenTickets()
        {
            if (string.IsNullOrWhiteSpace(_directory)) return 0;
            lock (_gate)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                if (_openCheckedUtcTicks != 0 && (nowTicks - _openCheckedUtcTicks) < TimeSpan.TicksPerSecond * 5)
                    return _cachedOpenCount;
                _openCheckedUtcTicks = nowTicks;
                DateTime stamp = default;
                try { stamp = Directory.GetLastWriteTimeUtc(_directory); } catch { }
                if (_openScannedUtcTicks != 0 && stamp == _openScannedStamp &&
                    (nowTicks - _openScannedUtcTicks) < TimeSpan.TicksPerMinute)
                    return _cachedOpenCount;
                int open = 0;
                bool complete = true;
                try
                {
                    if (Directory.Exists(_directory))
                    {
                        foreach (string file in Directory.GetFiles(_directory, "*.json"))
                        {
                            try
                            {
                                string text = File.ReadAllText(file, Encoding.UTF8);
                                var obj = SimpleJson.ParseObject(text);
                                string status = SimpleJson.GetString(obj, "status", "open");
                                if (string.Equals(status, "open", StringComparison.OrdinalIgnoreCase))
                                    open++;
                            }
                            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { complete = false; }
                            catch { } // not a ticket
                        }
                    }
                }
                catch { complete = false; }
                _cachedOpenCount = open;
                _openScannedStamp = stamp;
                _openScannedUtcTicks = complete ? nowTicks : 0; // a busy file is read again at the next check
                return open;
            }
        }

        private void PruneLocked()
        {
            try
            {
                if (!Directory.Exists(_directory)) return;
                var jsonFiles = new DirectoryInfo(_directory)
                    .GetFiles("*.json")
                    .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                    .ToList();

                long totalBytes = 0;
                for (int i = 0; i < jsonFiles.Count; i++)
                {
                    FileInfo jf = jsonFiles[i];
                    string stem = Path.GetFileNameWithoutExtension(jf.Name);
                    string zipPath = Path.Combine(_directory, stem + ".zip");
                    long pairBytes = jf.Length + (File.Exists(zipPath) ? new FileInfo(zipPath).Length : 0L);

                    bool exceedCount = i >= _maxTickets;
                    bool exceedSize = i > 0 && (totalBytes + pairBytes) > _maxTotalBytes;
                    if (exceedCount || exceedSize)
                    {
                        // Archive first: while the panel is sending it the pair stays and a later prune retries.
                        TryDelete(zipPath);
                        if (!File.Exists(zipPath)) TryDelete(jf.FullName);
                    }
                    else
                    {
                        totalBytes += pairBytes;
                    }
                }
            }
            catch (Exception ex)
            {
                _warn?.Invoke("[Support] Failed to prune support tickets: " + ex.Message);
            }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void WriteAtomicText(string path, string content)
        {
            WriteAtomicBytes(path, new UTF8Encoding(false).GetBytes(content));
        }

        private static void WriteAtomicBytes(string path, byte[] bytes)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
            try
            {
                File.WriteAllBytes(tmp, bytes);
                // Replaces in one step: a refused rename must leave the existing ticket in place.
                AtomicSaveFile.Commit(tmp, path, preserveBackup: true);
            }
            catch
            {
                TryDelete(tmp);
                throw;
            }
        }

        private static string ComputeSha256Hex(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(data);
                var sb = new StringBuilder(hash.Length * 2);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2", CultureInfo.InvariantCulture));
                return sb.ToString();
            }
        }

        private static string SerializeTicket(SupportTicketRecord t)
        {
            var dict = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["id"] = t.Id ?? "",
                ["reportId"] = t.ReportId ?? "",
                ["createdUtcMs"] = t.CreatedUtcMs,
                ["status"] = t.Status ?? "open",
                ["playerCancelled"] = t.PlayerCancelled,
                ["worldId"] = t.WorldId ?? "",
                ["worldName"] = t.WorldName ?? "",
                ["playerId"] = t.PlayerId ?? "",
                ["playerName"] = t.PlayerName ?? "",
                ["netId"] = (long)t.NetId,
                ["crewId"] = t.CrewId ?? "",
                ["crewName"] = t.CrewName ?? "",
                ["hasPosition"] = t.HasPosition,
                ["boatIndex"] = (long)t.BoatIndex,
                ["bubbleId"] = (long)t.BubbleId,
                ["clientVersion"] = t.ClientVersion ?? "",
                ["clientEdition"] = t.ClientEdition ?? "",
                ["description"] = t.Description ?? "",
                ["hasLogs"] = t.HasLogs,
                ["logsFile"] = t.LogsFile ?? "",
                ["logsBytes"] = t.LogsBytes,
                ["logsSha256"] = t.LogsSha256 ?? "",
            };
            if (t.HasPosition)
            {
                dict["position"] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["x"] = Math.Round(t.PosX, 2),
                    ["y"] = Math.Round(t.PosY, 2),
                    ["z"] = Math.Round(t.PosZ, 2),
                };
            }
            return SimpleJson.SerializeObject(dict, false);
        }
    }
}
