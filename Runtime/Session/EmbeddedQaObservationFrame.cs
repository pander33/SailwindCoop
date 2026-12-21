#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Globalization;
using System.IO;

namespace SailwindCoop.Runtime
{
    // Private QA fixture format only. Kept byte-identical between the net46
    // endpoint and the net10 supervisor; never used by a game session packet.
    internal static class EmbeddedQaObservationFrame
    {
        internal const int RequestBytes = 64, ReplyBytes = 116;
        internal const byte ObservationComplete = 0xA7;

        internal static byte[] Request(EmbeddedQaObservationContext context, long observation)
        {
            var bytes = new byte[RequestBytes];
            using (var writer = new BinaryWriter(new MemoryStream(bytes, writable: true)))
                WriteRequest(writer, context, observation);
            return bytes;
        }

        internal static bool TryReadRequest(byte[] bytes, out EmbeddedQaObservationContext context, out long observation)
        {
            context = default;
            observation = 0;
            if (bytes?.Length != RequestBytes) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes, writable: false)))
                return ReadRequest(reader, out context, out observation);
        }

        internal static byte[] Reply(EmbeddedQaPublicObservation cut, long observation, int pid)
        {
            if (pid <= 0 || cut.Player == Guid.Empty || cut.PublicKey == null)
                throw new ArgumentException("Expected public diagnostic evidence from this process.");
            var bytes = new byte[ReplyBytes];
            using (var writer = new BinaryWriter(new MemoryStream(bytes, writable: true)))
            {
                WriteRequest(writer, cut.Context, observation);
                writer.Write(pid);
                writer.Write(cut.Player.ToByteArray());
                WriteHex(writer, cut.PublicKey);
            }
            return bytes;
        }

        internal static bool TryReadReply(byte[] bytes, EmbeddedQaObservationContext expected, long observation,
            int trackedPid, out EmbeddedQaPublicObservation cut)
        {
            cut = default;
            if (bytes?.Length != ReplyBytes || trackedPid <= 0) return false;
            using (var reader = new BinaryReader(new MemoryStream(bytes, writable: false)))
                return ReadRequest(reader, out var context, out long actual) && actual == observation &&
                    context.Matches(expected) && reader.ReadInt32() == trackedPid &&
                    EmbeddedQaPublicObservation.TryCreate(context, new Guid(reader.ReadBytes(16)),
                        ReadHex(reader), out cut);
        }

        private static void WriteRequest(BinaryWriter writer, EmbeddedQaObservationContext context, long observation)
        {
            if (context.ManifestSha256 == null || observation <= 0) throw new ArgumentException("Expected a pinned request.");
            writer.Write((byte)'S');
            writer.Write((byte)'W');
            writer.Write((byte)1);
            writer.Write((byte)context.Role);
            writer.Write(observation);
            writer.Write(context.Run.ToByteArray());
            WriteHex(writer, context.ManifestSha256);
            writer.Write(context.Slot);
        }

        private static bool ReadRequest(BinaryReader reader, out EmbeddedQaObservationContext context, out long observation)
        {
            context = default;
            observation = 0;
            if (reader.ReadByte() != (byte)'S' || reader.ReadByte() != (byte)'W' || reader.ReadByte() != 1) return false;
            var role = (EmbeddedQaObservationRole)reader.ReadByte();
            long correlation = reader.ReadInt64();
            if (correlation <= 0 || !EmbeddedQaObservationContext.TryCreate(role, new Guid(reader.ReadBytes(16)),
                ReadHex(reader), reader.ReadInt32(), out context)) return false;
            observation = correlation;
            return true;
        }

        private static string ReadHex(BinaryReader reader) => BitConverter.ToString(reader.ReadBytes(32)).Replace("-", "");

        private static void WriteHex(BinaryWriter writer, string hex)
        {
            for (int i = 0; i < 64; i += 2)
                writer.Write(byte.Parse(hex.Substring(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
    }
}
#endif
