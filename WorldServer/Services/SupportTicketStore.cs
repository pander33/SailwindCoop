using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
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

    internal sealed class SupportTicketPendingReply
    {
        internal string TicketId = "";
        internal string ReplyId = "";
        internal string PlayerId = "";
        internal string WorldId = "";
        internal string Text = "";
        internal long CreatedUtcMs;
    }

    internal sealed class SupportTicketDeliverySnapshot
    {
        internal List<SupportTicketPendingReply> PendingReplies = new List<SupportTicketPendingReply>();
        internal HashSet<string> ResolvedTicketIds = new HashSet<string>(StringComparer.Ordinal);
    }

    /// <summary>
    /// Durable store for player-submitted admin help tickets and optional client diagnostic archives.
    /// Written by the dedicated server into <c>logs/support-tickets/</c> and read by the web panel.
    /// </summary>
    internal sealed class SupportTicketStore
    {
        internal const int DefaultMaxTickets = 100;
        internal const long DefaultMaxTotalBytes = 150L * 1024L * 1024L;
        internal const int MaxReplyChars = 500;
        internal const int MaxReplyNoticeParts = 6;

        private readonly string _directory;
        private readonly Action<string> _warn;
        private readonly int _maxTickets;
        private readonly long _maxTotalBytes;
        private readonly object _gate = new object();
        private long _openCheckedUtcTicks;
        private long _openScannedUtcTicks;
        private DateTime _openScannedStamp;
        private int _cachedOpenCount;
        private long _deliveryScannedUtcTicks;
        private DateTime _deliveryScannedStamp;
        private SupportTicketDeliverySnapshot _cachedDelivery = new SupportTicketDeliverySnapshot();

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

                    PruneLocked();
                    _openCheckedUtcTicks = _openScannedUtcTicks = 0;
                    _deliveryScannedUtcTicks = 0;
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

        // id is the store-generated filename returned when this exact request was saved, never a wire value.
        internal void MarkPlayerCancelled(Guid playerId, string id)
        {
            if (playerId == Guid.Empty || string.IsNullOrEmpty(id) || string.IsNullOrWhiteSpace(_directory)) return;
            lock (_gate)
            {
                string jsonPath = Path.Combine(_directory, id + ".json");
                if (!File.Exists(jsonPath)) return;
                try
                {
                    var obj = SimpleJson.ParseObject(File.ReadAllText(jsonPath, Encoding.UTF8));
                    if (obj == null || !string.Equals(SimpleJson.GetString(obj, "playerId", ""),
                        playerId.ToString("N"), StringComparison.OrdinalIgnoreCase)) return;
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

        /// <summary>
        /// Reads recent tickets submitted by one exact player in one world, newest first,
        /// including explicit admin replies sent to the player.
        /// </summary>
        internal List<SupportReportWire.HistoryTicket> ReadPlayerHistory(
            Guid playerId, string worldId, int maxTickets = SupportReportWire.MaxHistoryTickets)
        {
            var result = new List<SupportReportWire.HistoryTicket>();
            if (playerId == Guid.Empty || string.IsNullOrWhiteSpace(_directory) || maxTickets <= 0)
                return result;

            string pidHex = playerId.ToString("N");
            int limit = Math.Min(maxTickets, SupportReportWire.MaxHistoryTickets);

            lock (_gate)
            {
                try
                {
                    if (!Directory.Exists(_directory)) return result;
                    string[] files = Directory.GetFiles(_directory, "*.json");
                    Array.Sort(files, StringComparer.Ordinal);

                    for (int i = files.Length - 1; i >= 0; i--)
                    {
                        string file = files[i];
                        try
                        {
                            string ticketId = Path.GetFileNameWithoutExtension(file);
                            if (string.IsNullOrEmpty(ticketId) || !IsSafeTicketFileStem(ticketId)) continue;
                            var obj = SimpleJson.ParseObject(ReadAllTextShared(file));
                            if (obj == null) continue;

                            string filePid = SimpleJson.GetString(obj, "playerId", "");
                            if (!string.Equals(filePid, pidHex, StringComparison.OrdinalIgnoreCase)) continue;

                            string fileWorld = SimpleJson.GetString(obj, "worldId", "");
                            if (!string.IsNullOrEmpty(fileWorld) && !string.IsNullOrEmpty(worldId) &&
                                !string.Equals(fileWorld, worldId, StringComparison.OrdinalIgnoreCase))
                                continue;

                            string desc = SimpleJson.GetString(obj, "description", "");
                            if (string.IsNullOrWhiteSpace(desc)) continue;

                            string status = SimpleJson.GetString(obj, "status", "open");
                            var replyList = new List<SupportReportWire.HistoryReply>();
                            var rawReplies = SimpleJson.GetObjectList(obj, "replies");
                            if (rawReplies != null)
                            {
                                for (int r = 0; r < rawReplies.Count; r++)
                                {
                                    var rep = rawReplies[r];
                                    if (rep == null) continue;
                                    string rText = SimpleJson.GetString(rep, "text", "");
                                    if (string.IsNullOrWhiteSpace(rText)) continue;
                                    replyList.Add(new SupportReportWire.HistoryReply
                                    {
                                        CreatedUtcMs = SimpleJson.GetLong(rep, "createdUtcMs", 0L),
                                        Text = rText,
                                    });
                                }
                            }
                            if (replyList.Count > SupportReportWire.MaxHistoryRepliesPerTicket)
                                replyList.RemoveRange(0, replyList.Count - SupportReportWire.MaxHistoryRepliesPerTicket);

                            result.Add(new SupportReportWire.HistoryTicket
                            {
                                Id = ticketId,
                                CreatedUtcMs = SimpleJson.GetLong(obj, "createdUtcMs", 0L),
                                ResolvedUtcMs = SimpleJson.GetLong(obj, "resolvedUtcMs", 0L),
                                IsResolved = string.Equals(status, "resolved", StringComparison.OrdinalIgnoreCase),
                                PlayerCancelled = SimpleJson.GetBool(obj, "playerCancelled", false),
                                HasLogs = SimpleJson.GetBool(obj, "hasLogs", false),
                                Description = desc,
                                Replies = replyList.ToArray(),
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }

            result.Sort((a, b) =>
            {
                int cmp = b.CreatedUtcMs.CompareTo(a.CreatedUtcMs);
                return cmp != 0 ? cmp : string.CompareOrdinal(b.Id, a.Id);
            });
            if (result.Count > limit)
                result.RemoveRange(limit, result.Count - limit);
            return result;
        }

        /// <summary>
        /// Reads pending admin replies and resolved ticket IDs written by the web panel.
        /// Uses the directory write timestamp so idle ticks do zero file reads.
        /// </summary>
        internal SupportTicketDeliverySnapshot ReadDeliverySnapshot(bool forceScan = false)
        {
            if (string.IsNullOrWhiteSpace(_directory))
                return new SupportTicketDeliverySnapshot();

            lock (_gate)
            {
                long nowTicks = DateTime.UtcNow.Ticks;
                DateTime stamp = default;
                try { stamp = Directory.GetLastWriteTimeUtc(_directory); } catch { }

                if (!forceScan && _deliveryScannedUtcTicks != 0 && stamp == _deliveryScannedStamp &&
                    (nowTicks - _deliveryScannedUtcTicks) < TimeSpan.TicksPerSecond * 15)
                {
                    return _cachedDelivery;
                }

                var snap = new SupportTicketDeliverySnapshot();
                bool complete = true;
                try
                {
                    if (Directory.Exists(_directory))
                    {
                        foreach (string file in Directory.GetFiles(_directory, "*.json"))
                        {
                            try
                            {
                                string ticketId = Path.GetFileNameWithoutExtension(file);
                                if (string.IsNullOrEmpty(ticketId)) continue;
                                var obj = SimpleJson.ParseObject(ReadAllTextShared(file));
                                if (obj == null) continue;

                                string status = SimpleJson.GetString(obj, "status", "open");
                                if (string.Equals(status, "resolved", StringComparison.OrdinalIgnoreCase))
                                    snap.ResolvedTicketIds.Add(ticketId);

                                var replies = SimpleJson.GetObjectList(obj, "replies");
                                if (replies == null || replies.Count == 0) continue;

                                string playerId = SimpleJson.GetString(obj, "playerId", "");
                                if (string.IsNullOrEmpty(playerId)) continue;
                                string worldId = SimpleJson.GetString(obj, "worldId", "");

                                if (!TryReadAckMapLocked(ticketId, out Dictionary<string, long> delivered))
                                {
                                    complete = false;
                                    continue;
                                }
                                for (int i = 0; i < replies.Count; i++)
                                {
                                    var r = replies[i];
                                    if (r == null) continue;
                                    string replyId = SimpleJson.GetString(r, "id", "");
                                    string text = SimpleJson.GetString(r, "text", "");
                                    if (string.IsNullOrEmpty(replyId) || string.IsNullOrWhiteSpace(text)) continue;
                                    if (delivered.ContainsKey(replyId)) continue;

                                    snap.PendingReplies.Add(new SupportTicketPendingReply
                                    {
                                        TicketId = ticketId,
                                        ReplyId = replyId,
                                        PlayerId = playerId,
                                        WorldId = worldId,
                                        Text = text,
                                        CreatedUtcMs = SimpleJson.GetLong(r, "createdUtcMs", 0L),
                                    });
                                }
                            }
                            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException) { complete = false; }
                            catch { } // ignore malformed/foreign json
                        }
                    }
                }
                catch { complete = false; }

                snap.PendingReplies.Sort((a, b) =>
                {
                    int cmp = a.CreatedUtcMs.CompareTo(b.CreatedUtcMs);
                    if (cmp != 0) return cmp;
                    cmp = string.CompareOrdinal(a.TicketId, b.TicketId);
                    return cmp != 0 ? cmp : string.CompareOrdinal(a.ReplyId, b.ReplyId);
                });

                _cachedDelivery = snap;
                _deliveryScannedStamp = stamp;
                _deliveryScannedUtcTicks = complete ? nowTicks : 0;
                return snap;
            }
        }

        /// <summary>
        /// Records delivery of an admin reply in a server-owned <c>.ack</c> sidecar so the server never
        /// races with the web panel writing <c>.json</c>. Returns <c>true</c> only on the first durable mark.
        /// </summary>
        internal bool MarkReplyDelivered(string ticketId, string replyId, long deliveredUtcMs)
        {
            if (string.IsNullOrWhiteSpace(_directory) || string.IsNullOrWhiteSpace(ticketId) ||
                string.IsNullOrWhiteSpace(replyId) || !IsSafeTicketFileStem(ticketId))
                return false;

            lock (_gate)
            {
                string jsonPath = Path.Combine(_directory, ticketId + ".json");
                if (!File.Exists(jsonPath)) return false;

                try
                {
                    if (!TryReadAckMapLocked(ticketId, out Dictionary<string, long> delivered))
                        return false;
                    if (delivered.ContainsKey(replyId)) return false;

                    delivered[replyId] = deliveredUtcMs;

                    var deliveredObj = new Dictionary<string, object>(StringComparer.Ordinal);
                    foreach (var pair in delivered)
                        deliveredObj[pair.Key] = pair.Value;

                    var root = new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["delivered"] = deliveredObj,
                    };

                    string ackPath = Path.Combine(_directory, ticketId + ".ack");
                    WriteAtomicText(ackPath, SimpleJson.SerializeObject(root, false));

                    // Remove from in-memory cache immediately so consecutive deliveries stay consistent.
                    if (_cachedDelivery?.PendingReplies != null)
                    {
                        _cachedDelivery.PendingReplies.RemoveAll(r =>
                            string.Equals(r.TicketId, ticketId, StringComparison.Ordinal) &&
                            string.Equals(r.ReplyId, replyId, StringComparison.Ordinal));
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    _warn?.Invoke("[Support] Failed to record reply delivery: " + ex.Message);
                    return false;
                }
            }
        }

        /// <summary>
        /// Sanitizes an admin reply and splits it into valid <see cref="AdminSupportWire"/> Notice parts
        /// (each at most <see cref="AdminSupportWire.MaxText"/> chars, up to <see cref="MaxReplyNoticeParts"/> parts).
        /// </summary>
        internal static List<string> SplitReplyForNotice(string rawText)
        {
            var result = new List<string>();
            string clean = SanitizeReplyText(rawText, MaxReplyChars);
            if (clean.Length == 0) return result;

            const string SinglePrefix = "Admin: ";
            if (SinglePrefix.Length + clean.Length <= AdminSupportWire.MaxText)
            {
                string one = SinglePrefix + clean;
                if (AdminSupportWire.ValidText(one))
                    result.Add(one);
                return result;
            }

            // Multi-part: "[1/N] Admin: " (13 chars) on part 1, "[k/N] " (6 chars) on parts 2..N.
            const int FirstBudget = AdminSupportWire.MaxText - 13;
            const int NextBudget = AdminSupportWire.MaxText - 6;

            var bodies = new List<string>(MaxReplyNoticeParts);
            int pos = 0;
            while (pos < clean.Length && bodies.Count < MaxReplyNoticeParts)
            {
                int budget = bodies.Count == 0 ? FirstBudget : NextBudget;
                bool isLastSlot = bodies.Count == MaxReplyNoticeParts - 1;
                int remaining = clean.Length - pos;

                if (remaining <= budget)
                {
                    bodies.Add(clean.Substring(pos).Trim());
                    pos = clean.Length;
                    break;
                }

                if (isLastSlot)
                {
                    int take = Math.Max(1, budget - 3);
                    int end = ClampEndOutsideSurrogate(clean, pos, take);
                    int space = FindSplitSpace(clean, pos, end);
                    if (space > pos) end = space;
                    bodies.Add(clean.Substring(pos, end - pos).TrimEnd() + "...");
                    pos = clean.Length;
                    break;
                }

                int splitEnd = ClampEndOutsideSurrogate(clean, pos, budget);
                int wordSpace = FindSplitSpace(clean, pos, splitEnd);
                if (wordSpace > pos)
                {
                    bodies.Add(clean.Substring(pos, wordSpace - pos).TrimEnd());
                    pos = wordSpace + 1;
                    while (pos < clean.Length && clean[pos] == ' ') pos++;
                }
                else
                {
                    bodies.Add(clean.Substring(pos, splitEnd - pos));
                    pos = splitEnd;
                }
            }

            int total = bodies.Count;
            if (total == 1)
            {
                string one = SinglePrefix + bodies[0];
                if (AdminSupportWire.ValidText(one)) result.Add(one);
                return result;
            }

            for (int i = 0; i < total; i++)
            {
                string prefix = i == 0
                    ? "[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "] Admin: "
                    : "[" + (i + 1).ToString(CultureInfo.InvariantCulture) + "/" + total.ToString(CultureInfo.InvariantCulture) + "] ";
                string part = prefix + bodies[i];
                if (AdminSupportWire.ValidText(part))
                    result.Add(part);
            }
            return result;
        }

        private static string SanitizeReplyText(string raw, int maxChars)
        {
            if (string.IsNullOrWhiteSpace(raw) || maxChars <= 0) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, maxChars));
            bool lastSpace = false;
            for (int i = 0; i < raw.Length && sb.Length < maxChars; i++)
            {
                char c = raw[i];
                if (c == '<' || c == '>') continue;
                if (c == '\r' || c == '\n' || c == '\t' || char.IsWhiteSpace(c))
                {
                    if (sb.Length > 0 && !lastSpace)
                    {
                        sb.Append(' ');
                        lastSpace = true;
                    }
                    continue;
                }
                if (char.IsHighSurrogate(c))
                {
                    if (i + 1 < raw.Length && char.IsLowSurrogate(raw[i + 1]) && sb.Length + 2 <= maxChars)
                    {
                        sb.Append(c).Append(raw[++i]);
                        lastSpace = false;
                    }
                    continue;
                }
                if (char.IsLowSurrogate(c) || char.IsControl(c)) continue;
                sb.Append(c);
                lastSpace = false;
            }
            return sb.ToString().Trim();
        }

        private static int ClampEndOutsideSurrogate(string text, int start, int maxLen)
        {
            int end = Math.Min(text.Length, start + maxLen);
            if (end > start + 1 && end < text.Length && char.IsHighSurrogate(text[end - 1]))
                end--;
            return end;
        }

        private static int FindSplitSpace(string text, int start, int end)
        {
            int minSpace = start + Math.Max(1, (end - start) / 2);
            for (int i = end; i >= minSpace; i--)
            {
                if (i < text.Length && text[i] == ' ')
                    return i;
            }
            return -1;
        }

        private static bool IsSafeTicketFileStem(string stem)
        {
            if (string.IsNullOrEmpty(stem) || stem.Length > 80) return false;
            for (int i = 0; i < stem.Length; i++)
            {
                char c = stem[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '-' || c == '_';
                if (!ok) return false;
            }
            return true;
        }

        private bool TryReadAckMapLocked(string ticketId, out Dictionary<string, long> map)
        {
            map = new Dictionary<string, long>(StringComparer.Ordinal);
            string ackPath = Path.Combine(_directory, ticketId + ".ack");
            if (!File.Exists(ackPath)) return true;
            try
            {
                var obj = SimpleJson.ParseObject(ReadAllTextShared(ackPath));
                if (obj != null && obj.TryGetValue("delivered", out object raw) &&
                    raw is Dictionary<string, object> del)
                {
                    foreach (var pair in del)
                    {
                        if (string.IsNullOrEmpty(pair.Key)) continue;
                        long ts = SimpleJson.GetLong(del, pair.Key, 0L);
                        map[pair.Key] = ts;
                    }
                }
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            {
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static string ReadAllTextShared(string path)
        {
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8))
                return sr.ReadToEnd();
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
                    string ackPath = Path.Combine(_directory, stem + ".ack");
                    long pairBytes = jf.Length + (File.Exists(zipPath) ? new FileInfo(zipPath).Length : 0L);

                    bool exceedCount = i >= _maxTickets;
                    bool exceedSize = i > 0 && (totalBytes + pairBytes) > _maxTotalBytes;
                    if (exceedCount || exceedSize)
                    {
                        // Archive first: while the panel is sending it the pair stays and a later prune retries.
                        TryDelete(zipPath);
                        if (!File.Exists(zipPath))
                        {
                            TryDelete(ackPath);
                            TryDelete(jf.FullName);
                        }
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
