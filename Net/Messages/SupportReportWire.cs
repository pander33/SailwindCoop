using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    /// <summary>
    /// Wire framing for player-submitted admin help reports with optional compressed diagnostic logs
    /// over <see cref="WorldAdminEnvelopeMsg"/> (<see cref="Subtype"/>).
    /// </summary>
    internal static class SupportReportWire
    {
        internal const ushort Subtype = 0x6ac4;
        internal const int MaxDescriptionChars = 500;
        internal const int MaxMetaChars = 48;
        internal const int MaxAckMessageChars = 128;
        internal const int MaxBundleBytes = 2 * 1024 * 1024;
        internal const int MaxChunkBytes = 32 * 1024;
        internal const int MaxChunks = (MaxBundleBytes + MaxChunkBytes - 1) / MaxChunkBytes;
        internal const int Sha256Bytes = 32;
        internal const int MaxHistoryTickets = 15;
        internal const int MaxHistoryRepliesPerTicket = 10;
        internal const int MaxHistoryIdChars = 80;
        internal const int MaxHistoryPayloadBytes = 64 * 1024;

        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal enum Kind : byte
        {
            Ready = 1,
            Begin = 2,
            Chunk = 3,
            Ack = 4,
            HistoryReady = 5,
            HistoryRequest = 6,
            HistoryResponse = 7,
        }

        internal sealed class HistoryReply
        {
            internal long CreatedUtcMs;
            internal string Text = "";
        }

        internal sealed class HistoryTicket
        {
            internal string Id = "";
            internal long CreatedUtcMs;
            internal long ResolvedUtcMs;
            internal bool IsResolved;
            internal bool PlayerCancelled;
            internal bool HasLogs;
            internal string Description = "";
            internal HistoryReply[] Replies = Array.Empty<HistoryReply>();
        }

        internal enum AckCode : byte
        {
            Accepted = 0,
            Rejected = 1,
            RateLimited = 2,
            TooLarge = 3,
            Invalid = 4,
        }

        internal sealed class Frame
        {
            internal Kind Type;
            internal Guid ReportId;
            internal string Description = "";
            internal string ClientEdition = "";
            internal string ClientVersion = "";
            internal bool HasLogs;
            internal int TotalLogBytes;
            internal ushort ChunkCount;
            internal byte[] Sha256 = Array.Empty<byte>();
            internal ushort ChunkIndex;
            internal byte[] Data = Array.Empty<byte>();
            internal AckCode Status;
            internal string Message = "";
            internal HistoryTicket[] Tickets = Array.Empty<HistoryTicket>();
        }

        internal static bool ValidDescription(string text)
        {
            if (string.IsNullOrWhiteSpace(text) || text.Length > MaxDescriptionChars) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<' || c == '>') return false;
                if (char.IsControl(c) && c != '\n') return false;
            }
            try { return Utf8.GetByteCount(text) <= MaxDescriptionChars * 4; }
            catch (EncoderFallbackException) { return false; }
        }

        internal static string NormalizeDescription(string text, int limit = MaxDescriptionChars)
        {
            if (string.IsNullOrEmpty(text) || limit <= 0) return "";
            var sb = new StringBuilder(Math.Min(text.Length, limit));
            for (int i = 0; i < text.Length && sb.Length < limit; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    sb.Append('\n');
                    continue;
                }
                if (c == '<' || c == '>') continue;
                if (c == '\n') { sb.Append('\n'); continue; }
                if (c == '\t') { sb.Append(' '); continue; }
                if (char.IsHighSurrogate(c))
                {
                    // Half a pair (cut by the length limit or by Backspace) is not valid UTF-8 and would refuse the report.
                    if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]) && sb.Length + 2 <= limit)
                        sb.Append(c).Append(text[++i]);
                    continue;
                }
                if (char.IsLowSurrogate(c)) continue;
                if (!char.IsControl(c)) sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        internal static bool ValidShortText(string text, int maxChars)
        {
            if (text == null || text.Length > maxChars) return false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '<' || c == '>' || char.IsControl(c)) return false;
            }
            try { return Utf8.GetByteCount(text) <= maxChars * 4; }
            catch (EncoderFallbackException) { return false; }
        }

        internal static string SanitizeShortText(string text, int maxChars)
        {
            if (string.IsNullOrEmpty(text) || maxChars <= 0) return "";
            var sb = new StringBuilder(Math.Min(text.Length, maxChars));
            for (int i = 0; i < text.Length && sb.Length < maxChars; i++)
            {
                char c = text[i];
                if (c == '<' || c == '>' || char.IsControl(c)) continue;
                sb.Append(c);
            }
            return sb.ToString().Trim();
        }

        internal static ushort ComputeChunkCount(int totalLogBytes)
        {
            if (totalLogBytes <= 0) return 0;
            return (ushort)((totalLogBytes + MaxChunkBytes - 1) / MaxChunkBytes);
        }

        internal static WorldAdminEnvelopeMsg Ready()
        {
            return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = new[] { (byte)Kind.Ready } };
        }

        internal static WorldAdminEnvelopeMsg HistoryReady()
        {
            return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = new[] { (byte)Kind.HistoryReady } };
        }

        internal static WorldAdminEnvelopeMsg PackHistoryRequest(Guid requestId)
        {
            if (requestId == Guid.Empty) throw new ArgumentException("RequestId required.", nameof(requestId));
            using (var ms = new MemoryStream(17))
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)Kind.HistoryRequest);
                w.Write(requestId.ToByteArray());
                return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = ms.ToArray() };
            }
        }

        internal static WorldAdminEnvelopeMsg PackHistoryResponse(Guid requestId, System.Collections.Generic.IList<HistoryTicket> tickets)
        {
            if (requestId == Guid.Empty) throw new ArgumentException("RequestId required.", nameof(requestId));
            var encoded = new System.Collections.Generic.List<byte[]>();
            int totalBytes = 1 + 16 + 1;
            int maxCount = tickets != null ? Math.Min(tickets.Count, MaxHistoryTickets) : 0;

            for (int i = 0; i < maxCount; i++)
            {
                HistoryTicket t = tickets[i];
                if (t == null) continue;
                string id = SanitizeShortText(t.Id, MaxHistoryIdChars);
                string desc = NormalizeDescription(t.Description, MaxDescriptionChars);
                if (id.Length == 0 || desc.Length == 0) continue;

                byte flags = 0;
                if (t.IsResolved) flags |= 1;
                if (t.PlayerCancelled) flags |= 2;
                if (t.HasLogs) flags |= 4;

                var validReplies = new System.Collections.Generic.List<HistoryReply>();
                if (t.Replies != null)
                {
                    for (int r = 0; r < t.Replies.Length && validReplies.Count < MaxHistoryRepliesPerTicket; r++)
                    {
                        HistoryReply rep = t.Replies[r];
                        if (rep == null) continue;
                        string rText = NormalizeDescription(rep.Text, MaxDescriptionChars);
                        if (rText.Length == 0) continue;
                        validReplies.Add(new HistoryReply { CreatedUtcMs = rep.CreatedUtcMs, Text = rText });
                    }
                }

                byte[] rowBytes;
                using (var rms = new MemoryStream())
                using (var rw = new BinaryWriter(rms))
                {
                    PutUtf8(rw, id, MaxHistoryIdChars);
                    rw.Write(t.CreatedUtcMs);
                    rw.Write(t.ResolvedUtcMs);
                    rw.Write(flags);
                    PutUtf8(rw, desc, MaxDescriptionChars);
                    rw.Write((byte)validReplies.Count);
                    for (int r = 0; r < validReplies.Count; r++)
                    {
                        rw.Write(validReplies[r].CreatedUtcMs);
                        PutUtf8(rw, validReplies[r].Text, MaxDescriptionChars);
                    }
                    rowBytes = rms.ToArray();
                }

                if (totalBytes + rowBytes.Length > MaxHistoryPayloadBytes)
                    break;

                encoded.Add(rowBytes);
                totalBytes += rowBytes.Length;
            }

            using (var ms = new MemoryStream(totalBytes))
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)Kind.HistoryResponse);
                w.Write(requestId.ToByteArray());
                w.Write((byte)encoded.Count);
                for (int i = 0; i < encoded.Count; i++)
                    w.Write(encoded[i]);
                return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = ms.ToArray() };
            }
        }

        internal static WorldAdminEnvelopeMsg PackBegin(
            Guid reportId,
            string description,
            string clientEdition,
            string clientVersion,
            bool hasLogs,
            int totalLogBytes,
            byte[] sha256)
        {
            if (reportId == Guid.Empty) throw new ArgumentException("ReportId required.", nameof(reportId));
            if (!ValidDescription(description)) throw new InvalidDataException("Invalid support description.");
            string edition = SanitizeShortText(clientEdition, MaxMetaChars);
            string version = SanitizeShortText(clientVersion, MaxMetaChars);
            ushort chunks = 0;
            byte[] hash = Array.Empty<byte>();
            if (hasLogs)
            {
                if (totalLogBytes <= 0 || totalLogBytes > MaxBundleBytes)
                    throw new InvalidDataException("Invalid log bundle size.");
                if (sha256 == null || sha256.Length != Sha256Bytes)
                    throw new InvalidDataException("Invalid log bundle hash.");
                chunks = ComputeChunkCount(totalLogBytes);
                hash = sha256;
            }
            else
            {
                totalLogBytes = 0;
            }

            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)Kind.Begin);
                w.Write(reportId.ToByteArray());
                PutUtf8(w, description, MaxDescriptionChars);
                PutUtf8(w, edition, MaxMetaChars);
                PutUtf8(w, version, MaxMetaChars);
                w.Write((byte)(hasLogs ? 1 : 0));
                w.Write(totalLogBytes);
                w.Write(chunks);
                w.Write((byte)hash.Length);
                if (hash.Length > 0) w.Write(hash);
                return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = ms.ToArray() };
            }
        }

        internal static WorldAdminEnvelopeMsg PackChunk(Guid reportId, ushort chunkIndex, byte[] buffer, int offset, int count)
        {
            if (reportId == Guid.Empty) throw new ArgumentException("ReportId required.", nameof(reportId));
            if (buffer == null || offset < 0 || count <= 0 || count > MaxChunkBytes || offset + count > buffer.Length)
                throw new ArgumentOutOfRangeException(nameof(count));

            using (var ms = new MemoryStream(1 + 16 + 2 + 4 + count))
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)Kind.Chunk);
                w.Write(reportId.ToByteArray());
                w.Write(chunkIndex);
                w.Write(count);
                w.Write(buffer, offset, count);
                return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = ms.ToArray() };
            }
        }

        internal static WorldAdminEnvelopeMsg PackAck(Guid reportId, AckCode status, string message)
        {
            string safe = SanitizeShortText(message ?? "", MaxAckMessageChars);
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write((byte)Kind.Ack);
                w.Write(reportId.ToByteArray());
                w.Write((byte)status);
                PutUtf8(w, safe, MaxAckMessageChars);
                return new WorldAdminEnvelopeMsg { SubType = Subtype, Payload = ms.ToArray() };
            }
        }

        internal static bool TryRead(WorldAdminEnvelopeMsg packet, out Frame frame)
        {
            frame = null;
            if (packet == null || packet.SubType != Subtype || packet.Payload == null || packet.Payload.Length < 1 ||
                packet.Payload.Length > BubbleWire.MaxEnvelopeBytes)
                return false;
            try
            {
                using (var ms = new MemoryStream(packet.Payload, false))
                using (var r = new BinaryReader(ms))
                {
                    var kind = (Kind)r.ReadByte();
                    switch (kind)
                    {
                        case Kind.Ready:
                            if (ms.Position != ms.Length) return false;
                            frame = new Frame { Type = Kind.Ready };
                            return true;

                        case Kind.HistoryReady:
                            if (ms.Position != ms.Length) return false;
                            frame = new Frame { Type = Kind.HistoryReady };
                            return true;

                        case Kind.HistoryRequest:
                        {
                            Guid reqId = ReadGuid(r);
                            if (reqId == Guid.Empty || ms.Position != ms.Length) return false;
                            frame = new Frame { Type = Kind.HistoryRequest, ReportId = reqId };
                            return true;
                        }

                        case Kind.HistoryResponse:
                        {
                            if (packet.Payload.Length > MaxHistoryPayloadBytes) return false;
                            Guid reqId = ReadGuid(r);
                            if (reqId == Guid.Empty) return false;
                            byte count = r.ReadByte();
                            if (count > MaxHistoryTickets) return false;
                            var tickets = new HistoryTicket[count];
                            for (int i = 0; i < count; i++)
                            {
                                string id = GetUtf8(r, MaxHistoryIdChars);
                                if (string.IsNullOrEmpty(id) || !ValidShortText(id, MaxHistoryIdChars)) return false;
                                long created = r.ReadInt64();
                                long resolved = r.ReadInt64();
                                byte flags = r.ReadByte();
                                if ((flags & ~7) != 0) return false;
                                string desc = GetUtf8(r, MaxDescriptionChars);
                                if (!ValidDescription(desc)) return false;
                                byte replyCount = r.ReadByte();
                                if (replyCount > MaxHistoryRepliesPerTicket) return false;
                                var replies = new HistoryReply[replyCount];
                                for (int j = 0; j < replyCount; j++)
                                {
                                    long rCreated = r.ReadInt64();
                                    string rText = GetUtf8(r, MaxDescriptionChars);
                                    if (!ValidDescription(rText)) return false;
                                    replies[j] = new HistoryReply { CreatedUtcMs = rCreated, Text = rText };
                                }
                                tickets[i] = new HistoryTicket
                                {
                                    Id = id,
                                    CreatedUtcMs = created,
                                    ResolvedUtcMs = resolved,
                                    IsResolved = (flags & 1) != 0,
                                    PlayerCancelled = (flags & 2) != 0,
                                    HasLogs = (flags & 4) != 0,
                                    Description = desc,
                                    Replies = replies,
                                };
                            }
                            if (ms.Position != ms.Length) return false;
                            frame = new Frame
                            {
                                Type = Kind.HistoryResponse,
                                ReportId = reqId,
                                Tickets = tickets,
                            };
                            return true;
                        }

                        case Kind.Begin:
                        {
                            Guid reportId = ReadGuid(r);
                            if (reportId == Guid.Empty) return false;
                            string desc = GetUtf8(r, MaxDescriptionChars);
                            if (!ValidDescription(desc)) return false;
                            string edition = GetUtf8(r, MaxMetaChars);
                            string version = GetUtf8(r, MaxMetaChars);
                            if (!ValidShortText(edition, MaxMetaChars) || !ValidShortText(version, MaxMetaChars))
                                return false;
                            byte hasLogsByte = r.ReadByte();
                            if (hasLogsByte > 1) return false;
                            bool hasLogs = hasLogsByte == 1;
                            int totalBytes = r.ReadInt32();
                            ushort chunkCount = r.ReadUInt16();
                            byte hashLen = r.ReadByte();
                            byte[] sha = hashLen > 0 ? r.ReadBytes(hashLen) : Array.Empty<byte>();
                            if (sha.Length != hashLen || ms.Position != ms.Length) return false;
                            if (hasLogs)
                            {
                                if (totalBytes <= 0 || totalBytes > MaxBundleBytes) return false;
                                if (chunkCount != ComputeChunkCount(totalBytes) || chunkCount > MaxChunks) return false;
                                if (hashLen != Sha256Bytes) return false;
                            }
                            else
                            {
                                if (totalBytes != 0 || chunkCount != 0 || hashLen != 0) return false;
                            }
                            frame = new Frame
                            {
                                Type = Kind.Begin,
                                ReportId = reportId,
                                Description = desc,
                                ClientEdition = edition,
                                ClientVersion = version,
                                HasLogs = hasLogs,
                                TotalLogBytes = totalBytes,
                                ChunkCount = chunkCount,
                                Sha256 = sha,
                            };
                            return true;
                        }

                        case Kind.Chunk:
                        {
                            Guid reportId = ReadGuid(r);
                            if (reportId == Guid.Empty) return false;
                            ushort index = r.ReadUInt16();
                            int count = r.ReadInt32();
                            if (index >= MaxChunks || count <= 0 || count > MaxChunkBytes) return false;
                            byte[] data = r.ReadBytes(count);
                            if (data.Length != count || ms.Position != ms.Length) return false;
                            frame = new Frame
                            {
                                Type = Kind.Chunk,
                                ReportId = reportId,
                                ChunkIndex = index,
                                Data = data,
                            };
                            return true;
                        }

                        case Kind.Ack:
                        {
                            Guid reportId = ReadGuid(r);
                            byte statusByte = r.ReadByte();
                            if (!Enum.IsDefined(typeof(AckCode), statusByte)) return false;
                            string message = GetUtf8(r, MaxAckMessageChars);
                            if (!ValidShortText(message, MaxAckMessageChars) || ms.Position != ms.Length) return false;
                            frame = new Frame
                            {
                                Type = Kind.Ack,
                                ReportId = reportId,
                                Status = (AckCode)statusByte,
                                Message = message,
                            };
                            return true;
                        }

                        default:
                            return false;
                    }
                }
            }
            catch (Exception e) when (e is InvalidDataException || e is IOException || e is ArgumentException)
            {
                return false;
            }
        }

        private static Guid ReadGuid(BinaryReader r)
        {
            byte[] b = r.ReadBytes(16);
            if (b.Length != 16) throw new EndOfStreamException();
            return new Guid(b);
        }

        private static void PutUtf8(BinaryWriter w, string text, int maxChars)
        {
            byte[] bytes = Utf8.GetBytes(text ?? "");
            if (bytes.Length > maxChars * 4 || bytes.Length > ushort.MaxValue)
                throw new InvalidDataException("UTF-8 field too long.");
            w.Write((ushort)bytes.Length);
            w.Write(bytes);
        }

        private static string GetUtf8(BinaryReader r, int maxChars)
        {
            int len = r.ReadUInt16();
            if (len > maxChars * 4) throw new InvalidDataException("UTF-8 field exceeds limit.");
            byte[] bytes = r.ReadBytes(len);
            if (bytes.Length != len) throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }
    }
}
