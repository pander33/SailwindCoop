using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    internal static partial class AdminWorkbenchWire
    {
        private const byte Version = 1;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
        private const int MaxFrameBytes = MaxPayloadBytes + MaxMessageBytes + (MaxActionIdBytes + 2) * (MaxActions + 1) + 128;
        internal static bool IsSubtype(ushort subtype) => subtype == RequestSubtype || subtype == ReplySubtype;

        internal static bool IsValidActionId(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxActionIdBytes) return false;
            foreach (char c in value) if (!(c >= 'a' && c <= 'z') && !(c >= '0' && c <= '9') && c != '.') return false;
            return true;
        }

        internal static bool IsValidRequest(AdminWorkbenchRequest r)
        {
            if (r == null || r.RequestId == Guid.Empty || r.Payload == null || r.Payload.Length > MaxPayloadBytes ||
                !Enum.IsDefined(typeof(AdminWorkbenchPhase), r.Phase)) return false;
            if (r.Phase == AdminWorkbenchPhase.Discover)
                return r.RunId == Guid.Empty && r.OperationId == Guid.Empty && r.PreviewId == Guid.Empty &&
                    string.IsNullOrEmpty(r.ActionId) && r.Payload.Length == 0;
            if (r.RunId == Guid.Empty || !IsValidActionId(r.ActionId)) return false;
            switch (r.Phase)
            {
                case AdminWorkbenchPhase.Query:
                    return r.OperationId == Guid.Empty && r.PreviewId == Guid.Empty;
                case AdminWorkbenchPhase.Prepare:
                    return r.OperationId != Guid.Empty && r.PreviewId == Guid.Empty;
                case AdminWorkbenchPhase.Apply:
                    return r.OperationId != Guid.Empty && r.PreviewId != Guid.Empty && r.Payload.Length == 0;
                case AdminWorkbenchPhase.Status:
                    return r.OperationId != Guid.Empty && r.PreviewId == Guid.Empty && r.Payload.Length == 0;
                default: return false;
            }
        }

        private static bool ValidReply(AdminWorkbenchReply r)
        {
            if (r == null || r.RequestId == Guid.Empty || r.RunId == Guid.Empty ||
                r.Payload == null || r.Payload.Length > MaxPayloadBytes ||
                r.Message == null || Utf8.GetByteCount(r.Message) > MaxMessageBytes ||
                !Enum.IsDefined(typeof(AdminWorkbenchCode), r.Code) || !Enum.IsDefined(typeof(AdminWorkbenchRole), r.Role) ||
                (!string.IsNullOrEmpty(r.ActionId) && !IsValidActionId(r.ActionId)) ||
                r.Actions == null || r.Actions.Length > MaxActions ||
                (r.Role == AdminWorkbenchRole.None && r.Actions.Length != 0)) return false;
            string prior = null;
            foreach (string action in r.Actions)
            {
                if (!IsValidActionId(action) || prior != null && string.CompareOrdinal(prior, action) >= 0) return false;
                prior = action;
            }
            return true;
        }

        internal static WorldAdminEnvelopeMsg PackRequest(AdminWorkbenchRequest r)
        {
            if (!IsValidRequest(r)) throw new InvalidDataException("Invalid admin request.");
            return Write(RequestSubtype, w =>
            {
                w.Write((byte)r.Phase);
                WriteIds(w, r.RequestId, r.OperationId, r.RunId, r.PreviewId);
                WriteText(w, r.ActionId ?? "", MaxActionIdBytes);
                WritePayload(w, r.Payload);
            });
        }

        internal static WorldAdminEnvelopeMsg PackReply(AdminWorkbenchReply r)
        {
            if (!ValidReply(r)) throw new InvalidDataException("Invalid admin reply.");
            return Write(ReplySubtype, w =>
            {
                w.Write((byte)r.Code);
                WriteIds(w, r.RequestId, r.OperationId, r.RunId, r.PreviewId);
                WriteText(w, r.ActionId ?? "", MaxActionIdBytes);
                WriteText(w, r.Message, MaxMessageBytes);
                w.Write((byte)r.Role);
                w.Write(r.IsLab ? (byte)1 : (byte)0);
                w.Write((ushort)r.Actions.Length);
                foreach (string id in r.Actions) WriteText(w, id, MaxActionIdBytes);
                WritePayload(w, r.Payload);
            });
        }

        internal static bool TryReadRequest(WorldAdminEnvelopeMsg packet, out AdminWorkbenchRequest request)
        {
            request = null;
            if (!CanRead(packet, RequestSubtype)) return false;
            try
            {
                using var ms = new MemoryStream(packet.Payload, false);
                using var r = new BinaryReader(ms, Utf8);
                if (r.ReadByte() != Version) return false;
                var value = new AdminWorkbenchRequest { Phase = (AdminWorkbenchPhase)r.ReadByte(),
                    RequestId = ReadGuid(r), OperationId = ReadGuid(r), RunId = ReadGuid(r), PreviewId = ReadGuid(r),
                    ActionId = ReadText(r, MaxActionIdBytes), Payload = ReadPayload(r) };
                if (ms.Position != ms.Length || !IsValidRequest(value)) return false;
                request = value;
                return true;
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException) { return false; }
        }

        internal static bool TryReadReply(WorldAdminEnvelopeMsg packet, out AdminWorkbenchReply reply)
        {
            reply = null;
            if (!CanRead(packet, ReplySubtype)) return false;
            try
            {
                using var ms = new MemoryStream(packet.Payload, false);
                using var r = new BinaryReader(ms, Utf8);
                if (r.ReadByte() != Version) return false;
                var value = new AdminWorkbenchReply { Code = (AdminWorkbenchCode)r.ReadByte(),
                    RequestId = ReadGuid(r), OperationId = ReadGuid(r), RunId = ReadGuid(r), PreviewId = ReadGuid(r),
                    ActionId = ReadText(r, MaxActionIdBytes), Message = ReadText(r, MaxMessageBytes),
                    Role = (AdminWorkbenchRole)r.ReadByte() };
                byte lab = r.ReadByte();
                if (lab > 1) return false;
                value.IsLab = lab == 1;
                int count = r.ReadUInt16();
                if (count > MaxActions) return false;
                value.Actions = new string[count];
                for(int i=0;i<count;i++) value.Actions[i] = ReadText(r, MaxActionIdBytes);
                value.Payload = ReadPayload(r);
                if (ms.Position != ms.Length || !ValidReply(value)) return false;
                reply = value;
                return true;
            }
            catch (Exception e) when (e is IOException || e is InvalidDataException || e is ArgumentException) { return false; }
        }

        private static bool CanRead(WorldAdminEnvelopeMsg p, ushort subtype) =>
            p != null && p.SubType == subtype && p.Payload != null && p.Payload.Length > 0 && p.Payload.Length <= MaxFrameBytes;
        private static WorldAdminEnvelopeMsg Write(ushort subtype, Action<BinaryWriter> write)
        {
            using var ms = new MemoryStream();
            using (var w = new BinaryWriter(ms, Utf8, true)) { w.Write(Version); write(w); }
            return new WorldAdminEnvelopeMsg { SubType = subtype, Payload = ms.ToArray() };
        }
        private static void WriteIds(BinaryWriter w, params Guid[] ids)
        {
            foreach (var id in ids) w.Write(id.ToByteArray());
        }
        private static Guid ReadGuid(BinaryReader r) => new Guid(ReadExact(r, 16));
        private static byte[] ReadExact(BinaryReader r, int len)
        {
            if (len < 0 || len > r.BaseStream.Length - r.BaseStream.Position) throw new InvalidDataException("Truncated admin payload.");
            byte[] data = r.ReadBytes(len);
            if (data.Length != len) throw new EndOfStreamException();
            return data;
        }
        private static void WriteText(BinaryWriter w, string text, int limit)
        {
            var bytes = Utf8.GetBytes(text);
            if (bytes.Length > limit) throw new InvalidDataException("Admin text exceeds limit.");
            w.Write((ushort)bytes.Length);
            w.Write(bytes);
        }
        private static string ReadText(BinaryReader r, int limit)
        {
            int len = r.ReadUInt16();
            if (len > limit) throw new InvalidDataException("Admin text exceeds limit.");
            return Utf8.GetString(ReadExact(r, len));
        }
        private static void WritePayload(BinaryWriter w, byte[] payload)
        {
            w.Write((ushort)payload.Length);
            w.Write(payload);
        }
        private static byte[] ReadPayload(BinaryReader r)
        {
            int len = r.ReadUInt16();
            if (len > MaxPayloadBytes) throw new InvalidDataException("Admin payload exceeds limit.");
            return ReadExact(r, len);
        }
    }
}
