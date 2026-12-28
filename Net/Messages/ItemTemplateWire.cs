using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    /// <summary>What an untouched copy of one game prefab is saved as: the start state of a given item.</summary>
    internal sealed class ItemTemplate
    {
        internal int Prefab, SavedId;
        internal string Component = "", Name = "", Category = "";
        internal float Health, Amount;
        /// <summary>Larger horizontal side in metres.</summary>
        internal float Footprint;
        /// <summary>One of the five extra saved values is not zero.</summary>
        internal bool HasExtras;

        internal bool SameAs(ItemTemplate other) =>
            other != null && Prefab == other.Prefab && SavedId == other.SavedId && Component == other.Component &&
            Name == other.Name && Health.Equals(other.Health) && Amount.Equals(other.Amount) && HasExtras == other.HasExtras;
    }

    /// <summary>
    /// A client's list of the items whose start state differs from the unmodified game, in parts of
    /// <see cref="RowsPerPart"/>. It travels in <see cref="MsgType.WorldAdminEnvelope"/>, client to server.
    /// </summary>
    internal static class ItemTemplateWire
    {
        internal const ushort Subtype = 0x6ac0;
        internal const int MaxRows = 1024, RowsPerPart = 64;
        private const int MaxParts = MaxRows / RowsPerPart, MaxComponentBytes = 64, MaxNameBytes = 96;
        private const byte Version = 1;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        /// <summary>An empty list gives one empty part: "I have nothing the server does not know".</summary>
        internal static List<byte[]> Encode(IReadOnlyList<ItemTemplate> rows)
        {
            if (rows.Count > MaxRows) throw new ArgumentException("Too many items: " + rows.Count);
            int parts = Math.Max(1, (rows.Count + RowsPerPart - 1) / RowsPerPart);
            var result = new List<byte[]>(parts);
            for (int part = 0; part < parts; part++)
            {
                int first = part * RowsPerPart, count = Math.Min(RowsPerPart, rows.Count - first);
                using (var stream = new MemoryStream())
                using (var writer = new BinaryWriter(stream, Utf8))
                {
                    writer.Write(Version); writer.Write((byte)part); writer.Write((byte)parts); writer.Write((byte)count);
                    for (int i = 0; i < count; i++) WriteRow(writer, rows[first + i]);
                    writer.Flush();
                    result.Add(stream.ToArray());
                }
            }
            return result;
        }

        /// <summary>One row as it is sent. Equal rows give equal bytes.</summary>
        internal static byte[] RowBytes(ItemTemplate row)
        {
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Utf8))
            {
                WriteRow(writer, row);
                writer.Flush();
                return stream.ToArray();
            }
        }

        // A value the format cannot carry makes the start state unknown. It must not spoil the whole report.
        private static void WriteRow(BinaryWriter writer, ItemTemplate row)
        {
            bool known = Valid(row.Health) && Valid(row.Amount) && !row.HasExtras;
            writer.Write(checked((ushort)row.Prefab));
            writer.Write((ushort)(row.SavedId > 0 && row.SavedId <= ushort.MaxValue ? row.SavedId : 0));
            writer.Write((byte)(known ? 0 : 1));
            writer.Write(Valid(row.Health) ? row.Health : 0f);
            writer.Write(Valid(row.Amount) ? row.Amount : 0f);
            writer.Write(Valid(row.Footprint) ? row.Footprint : 1f);
            WriteText(writer, row.Component, MaxComponentBytes);
            WriteText(writer, row.Name, MaxNameBytes);
        }

        internal static bool TryRead(byte[] payload, out int part, out int parts, out ItemTemplate[] rows)
        {
            part = parts = 0; rows = null;
            if (payload == null || payload.Length < 4) return false;
            try
            {
                using (var reader = new BinaryReader(new MemoryStream(payload, false), Utf8))
                {
                    if (reader.ReadByte() != Version) return false;
                    int index = reader.ReadByte(), total = reader.ReadByte(), count = reader.ReadByte();
                    if (total < 1 || total > MaxParts || index >= total || count > RowsPerPart) return false;
                    var read = new ItemTemplate[count];
                    var seen = new HashSet<int>();
                    for (int i = 0; i < count; i++)
                    {
                        var row = new ItemTemplate { Prefab = reader.ReadUInt16(), SavedId = reader.ReadUInt16() };
                        byte extras = reader.ReadByte();
                        row.HasExtras = extras != 0;
                        row.Health = reader.ReadSingle(); row.Amount = reader.ReadSingle(); row.Footprint = reader.ReadSingle();
                        row.Component = ReadText(reader, MaxComponentBytes);
                        row.Name = ReadText(reader, MaxNameBytes);
                        if (row.Prefab == 0 || extras > 1 || !Valid(row.Health) || !Valid(row.Amount) || !Valid(row.Footprint) || !seen.Add(row.Prefab))
                            return false;
                        read[i] = row;
                    }
                    if (reader.BaseStream.Position != payload.Length) return false;
                    part = index; parts = total; rows = read;
                    return true;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException) { return false; }
        }

        private static bool Valid(float value) => value >= 0f && !float.IsInfinity(value); // false for NaN

        private static void WriteText(BinaryWriter writer, string text, int maxBytes)
        {
            // Lossy on purpose: an unpaired surrogate in a mod's text becomes a replacement character.
            byte[] bytes = Encoding.UTF8.GetBytes(text ?? "");
            int length = Math.Min(bytes.Length, maxBytes);
            while (length < bytes.Length && length > 0 && (bytes[length] & 0xC0) == 0x80) length--;
            writer.Write((ushort)length);
            writer.Write(bytes, 0, length);
        }

        private static string ReadText(BinaryReader reader, int maxBytes)
        {
            int length = reader.ReadUInt16();
            if (length > maxBytes) throw new InvalidDataException("Item text is too long.");
            byte[] bytes = reader.ReadBytes(length);
            if (bytes.Length != length) throw new EndOfStreamException();
            return Utf8.GetString(bytes);
        }
    }
}
