using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteNetLib;
using SailwindCoop.Net;
using K = SailwindCoop.Net.AdminSupportWire.Kind;
using RK = SailwindCoop.Net.SupportReportWire.Kind;
using Ack = SailwindCoop.Net.SupportReportWire.AckCode;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private const int MaxPendingSupportReports = 8;
        private const long SupportReportIdleTimeoutMs = 60000;
        private const long SupportReportBeginCooldownMs = 5000;

        private sealed class PendingSupportReport
        {
            internal Guid ReportId;
            internal string Description;
            internal string ClientEdition;
            internal string ClientVersion;
            internal int TotalLogBytes;
            internal ushort ChunkCount;
            internal ushort NextChunkIndex;
            internal int ReceivedBytes;
            internal byte[] ExpectedSha256;
            internal MemoryStream Buffer;
            internal long LastActivityMs;

            internal void Release()
            {
                Buffer?.Dispose();
                Buffer = null;
            }
        }

        // One normal Begin/Help per 350 ms admission window, plus at most one coalesced private
        // reply to throttled Begins in that window. The client can wait on only one report at a time:
        // keep its latest ID only, never its body. Repeats must not extend the deadline.
        private sealed class DeferredSupportReply
        {
            internal Guid ReportId;
            internal long DueMs;
        }
        private readonly Dictionary<WorldClientSession, DeferredSupportReply> _deferredSupportReplies =
            new Dictionary<WorldClientSession, DeferredSupportReply>();
        private readonly Dictionary<WorldClientSession, PendingSupportReport> _pendingSupportReports =
            new Dictionary<WorldClientSession, PendingSupportReport>();
        private readonly Dictionary<Guid, long> _nextSupportBeginByPlayer =
            new Dictionary<Guid, long>();

        internal SupportTicketStore SupportTickets { get; set; }

        private void SendSupportReportReady(WorldClientSession s)
        {
            if (SupportTickets == null || !SupportPeer(s)) return;
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                SupportReportWire.Ready());
        }

        private void SendSupportReportAck(WorldClientSession s, Guid reportId, Ack code, string message)
        {
            if (!SupportPeer(s)) return;
            _transport.SendToPeer(s.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                SupportReportWire.PackAck(reportId, code, message));
        }

        private void RemovePendingSupportReport(WorldClientSession s)
        {
            if (s != null && _pendingSupportReports.TryGetValue(s, out var pending))
            {
                pending.Release();
                _pendingSupportReports.Remove(s);
            }
        }

        private void RetireSupportReport(WorldClientSession s)
        {
            RemovePendingSupportReport(s);
            _deferredSupportReplies.Remove(s);
            s.ActiveSupportTicketId = null;
            s.LastAcceptedSupportReportId = Guid.Empty;
            s.LastAcceptedSupportReportAck = null;
        }

        private bool TryReplyToAcceptedReport(WorldClientSession s, Guid reportId)
        {
            if (s.LastAcceptedSupportReportId != reportId) return false;
            SendSupportReportAck(s, reportId, Ack.Accepted, s.LastAcceptedSupportReportAck);
            return true;
        }

        private void DeferSupportReply(WorldClientSession s, Guid reportId)
        {
            if (!_deferredSupportReplies.TryGetValue(s, out var reply))
            {
                reply = new DeferredSupportReply { DueMs = s.NextAdminSupportControlAt };
                _deferredSupportReplies.Add(s, reply);
            }
            reply.ReportId = reportId;
        }

        private void TickSupportReportReplies(long now)
        {
            if (_deferredSupportReplies.Count == 0) return;
            foreach (var pair in _deferredSupportReplies.ToArray())
            {
                if (now < pair.Value.DueMs) continue;
                _deferredSupportReplies.Remove(pair.Key);
                // SendSupportReportAck also rechecks the exact current authenticated session.
                if (SupportTickets != null && !TryReplyToAcceptedReport(pair.Key, pair.Value.ReportId))
                    SendSupportReportAck(pair.Key, pair.Value.ReportId, Ack.RateLimited, "Wait before requesting admin help again.");
            }
        }

        private void PruneSupportReports()
        {
            long now = ClockMs;
            if (_pendingSupportReports.Count > 0)
            {
                foreach (var pair in _pendingSupportReports.ToArray())
                {
                    if (!SupportPeer(pair.Key) || now - pair.Value.LastActivityMs >= SupportReportIdleTimeoutMs)
                    {
                        pair.Value.Release();
                        _pendingSupportReports.Remove(pair.Key);
                    }
                }
            }
            if (_nextSupportBeginByPlayer.Count > 0)
            {
                foreach (var expired in _nextSupportBeginByPlayer.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
                    _nextSupportBeginByPlayer.Remove(expired);
            }
        }

        internal void HandleSupportReport(WorldClientSession s, WorldAdminEnvelopeMsg packet)
        {
            PruneSupportReports();
            if (SupportTickets == null || !SupportPeer(s)) return;
            if (!SupportReportWire.TryRead(packet, out var frame)) return;
            long now = ClockMs;

            if (frame.Type == RK.Begin)
            {
                // A replay of an active Begin cannot replace its buffer or send a terminal refusal:
                // the one Ack for this ID belongs to the upload already in progress.
                if (_pendingSupportReports.TryGetValue(s, out var active) && active.ReportId == frame.ReportId) return;
                if (now < s.NextAdminSupportControlAt)
                {
                    DeferSupportReply(s, frame.ReportId);
                    return;
                }
                // This new request is now being processed. No queued reply (including one for a
                // replay of this same ID) may be delivered after its terminal answer.
                _deferredSupportReplies.Remove(s);
                s.NextAdminSupportControlAt = now + SupportControlWindowMs;
                if (TryReplyToAcceptedReport(s, frame.ReportId)) return;

                // Only a new report is refused here; dropping an active chunk would break its sequence.
                if (s.AdminBodyFlight != null || s.AdminDirectTeleportPending)
                {
                    SendSupportReportAck(s, frame.ReportId, Ack.Rejected, "Wait until the teleport finishes, then try again.");
                    return;
                }

                if (s.AdminSupportHelp)
                {
                    SendSupportReportAck(s, frame.ReportId, Ack.Rejected, "Help already requested.");
                    return;
                }

                foreach (var expired in _nextSupportHelpByPlayer.Where(p => p.Value <= now).Select(p => p.Key).ToArray())
                    _nextSupportHelpByPlayer.Remove(expired);

                if (_nextSupportHelpByPlayer.ContainsKey(s.PlayerId) || _nextSupportHelpByPlayer.Count >= 2048 ||
                    _nextSupportBeginByPlayer.ContainsKey(s.PlayerId) || _nextSupportBeginByPlayer.Count >= 2048)
                {
                    SendSupportReportAck(s, frame.ReportId, Ack.RateLimited, "Wait before requesting admin help again.");
                    return;
                }

                RemovePendingSupportReport(s);

                if (!frame.HasLogs)
                {
                    FinalizeSupportReport(s, frame.ReportId, frame.Description, frame.ClientEdition, frame.ClientVersion, null, now);
                    return;
                }

                if (_pendingSupportReports.Count >= MaxPendingSupportReports)
                {
                    SendSupportReportAck(s, frame.ReportId, Ack.RateLimited, "Server is busy receiving reports. Try again shortly.");
                    return;
                }

                _nextSupportBeginByPlayer[s.PlayerId] = now + SupportReportBeginCooldownMs;
                _pendingSupportReports[s] = new PendingSupportReport
                {
                    ReportId = frame.ReportId,
                    Description = frame.Description,
                    ClientEdition = frame.ClientEdition,
                    ClientVersion = frame.ClientVersion,
                    TotalLogBytes = frame.TotalLogBytes,
                    ChunkCount = frame.ChunkCount,
                    NextChunkIndex = 0,
                    ReceivedBytes = 0,
                    ExpectedSha256 = frame.Sha256,
                    Buffer = new MemoryStream(Math.Min(frame.TotalLogBytes, SupportReportWire.MaxChunkBytes)),
                    LastActivityMs = now,
                };
                return;
            }

            if (frame.Type == RK.Chunk)
            {
                if (!_pendingSupportReports.TryGetValue(s, out var pending) || pending.ReportId != frame.ReportId)
                    return;

                if (s.AdminSupportHelp)
                {
                    RemovePendingSupportReport(s);
                    SendSupportReportAck(s, frame.ReportId, Ack.Rejected, "Help already requested.");
                    return;
                }

                if (frame.ChunkIndex != pending.NextChunkIndex ||
                    pending.ReceivedBytes + frame.Data.Length > pending.TotalLogBytes)
                {
                    RemovePendingSupportReport(s);
                    SendSupportReportAck(s, frame.ReportId, Ack.Invalid, "Log transfer was corrupted. Please try again.");
                    return;
                }

                pending.Buffer.Write(frame.Data, 0, frame.Data.Length);
                pending.ReceivedBytes += frame.Data.Length;
                pending.NextChunkIndex++;
                pending.LastActivityMs = now;

                if (pending.NextChunkIndex < pending.ChunkCount)
                    return;

                byte[] archiveBytes = pending.Buffer.ToArray();
                RemovePendingSupportReport(s);

                if (archiveBytes.Length != pending.TotalLogBytes ||
                    !HasValidZipHeader(archiveBytes) ||
                    !MatchesSha256(archiveBytes, pending.ExpectedSha256))
                {
                    SendSupportReportAck(s, frame.ReportId, Ack.Invalid, "Log archive integrity check failed. Please try again.");
                    return;
                }

                FinalizeSupportReport(s, pending.ReportId, pending.Description, pending.ClientEdition, pending.ClientVersion, archiveBytes, now);
            }
        }

        private void FinalizeSupportReport(
            WorldClientSession s,
            Guid reportId,
            string description,
            string clientEdition,
            string clientVersion,
            byte[] logArchiveBytes,
            long now)
        {
            _nextSupportHelpByPlayer[s.PlayerId] = now + 20000;
            s.AdminSupportHelp = true;

            bool hasLogs = logArchiveBytes != null && logArchiveBytes.Length > 0;
            string savedId = "";
            bool saved = false;
            if (SupportTickets != null)
            {
                bool known = Database.Players.TryGetValue(s.PlayerId, out var playerRecord);
                Guid crewId = known ? playerRecord.CrewId : Guid.Empty;
                string crewName = crewId != Guid.Empty ? RosterCrewName(crewId) : "";
                bool hasPos = IsReasonablePos(s.Routing.RealPos);
                var record = new SupportTicketRecord
                {
                    ReportId = reportId.ToString("N"),
                    CreatedUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    Status = "open",
                    WorldId = Database.WorldId ?? "",
                    WorldName = Config?.WorldName ?? "",
                    PlayerId = s.PlayerId.ToString("N"),
                    PlayerName = SupportText(s.PlayerName, 48),
                    NetId = s.NetId,
                    CrewId = crewId != Guid.Empty ? crewId.ToString("N") : "",
                    CrewName = SupportText(crewName, 48),
                    HasPosition = hasPos,
                    PosX = hasPos ? s.Routing.RealPos.x : 0f,
                    PosY = hasPos ? s.Routing.RealPos.y : 0f,
                    PosZ = hasPos ? s.Routing.RealPos.z : 0f,
                    BoatIndex = s.AboardBoatIndex,
                    BubbleId = s.Routing.BubbleId,
                    ClientVersion = clientVersion ?? "",
                    ClientEdition = clientEdition ?? "",
                    Description = description ?? "",
                };
                saved = SupportTickets.SaveTicket(record, logArchiveBytes, out savedId);
            }

            s.ActiveSupportTicketId = saved ? savedId : null;

            // A ticket that is not on disk leaves the server log as the only copy of the message.
            string logPreview = description.Replace('\n', ' ');
            if (saved && logPreview.Length > 120) logPreview = logPreview.Substring(0, 120) + "...";
            EmitLog("[Support] Help request " + (savedId.Length > 0 ? savedId + " " : "") +
                "from " + SupportLabel(s) +
                (!saved ? " (ticket failed to save)" : hasLogs ? " (logs " + logArchiveBytes.Length + " B)" : " (no logs)") +
                ": " + logPreview);

            string helpCaption = !saved
                ? "Help requested, but your message was not saved."
                : (hasLogs ? "Help requested (logs attached)." : "Help requested.");
            string ackText = !saved
                ? "Admins were notified, but your message could not be saved."
                : (hasLogs ? "Help request and client logs sent to server admins." : "Help request sent to server admins.");
            s.LastAcceptedSupportReportId = reportId;
            s.LastAcceptedSupportReportAck = ackText;
            SupportSend(s, K.HelpOpen, helpCaption);
            SendSupportReportAck(s, reportId, Ack.Accepted, ackText);

            if (now >= _nextSupportAlertAt)
            {
                _nextSupportAlertAt = now + 500;
                foreach (var op in _sessionsById.Values.Where(SupportOperator))
                    SupportSend(op, K.Result, SupportText(s.PlayerName, 24) + " #" + s.NetId + " requests admin help.");
            }
        }

        private static bool HasValidZipHeader(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 22) return false;
            return bytes[0] == (byte)'P' && bytes[1] == (byte)'K' &&
                ((bytes[2] == 3 && bytes[3] == 4) || (bytes[2] == 5 && bytes[3] == 6));
        }

        private static bool MatchesSha256(byte[] bytes, byte[] expected)
        {
            if (bytes == null || expected == null || expected.Length != SupportReportWire.Sha256Bytes) return false;
            using (var sha = SHA256.Create())
            {
                byte[] actual = sha.ComputeHash(bytes);
                int diff = 0;
                for (int i = 0; i < actual.Length; i++) diff |= actual[i] ^ expected[i];
                return diff == 0;
            }
        }
    }
}
