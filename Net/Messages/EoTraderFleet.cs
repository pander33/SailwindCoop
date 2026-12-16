using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using LiteNetLib.Utils;

namespace SailwindCoop.Net
{
    // Full native logical fleet; unrelated to the limited observer-centered pose stream.
    public sealed class EoTraderFleetMsg : INetMessage
    {
        public const int MaxPayload = 196608;
        internal const ModFeatures Feature = ModFeatures.EconomyOverhaul | ModFeatures.EoTraderFleet124;
        public enum Phase : byte { Query, Seed, Publish, View }
        public Phase Stage;
        public Guid Lease;
        public ulong Sequence;
        public byte[] Data = Array.Empty<byte>();
        public MsgType Type => MsgType.EoTraderFleet;

        private bool HeaderValid() => Data != null && Data.Length <= MaxPayload &&
            (Stage == Phase.Query ? Lease == Guid.Empty && Sequence == 0 && Data.Length == 0 :
                Lease != Guid.Empty && (Stage == Phase.Seed ? Sequence == 0 :
                    (Stage == Phase.Publish || Stage == Phase.View) && Sequence != 0 && Data.Length != 0));

        public void Serialize(NetDataWriter writer)
        {
            if (!HeaderValid()) throw new InvalidDataException("Invalid logical fleet envelope.");
            writer.Put((byte)Stage);
            writer.Put(Lease.ToByteArray());
            writer.Put(Sequence);
            writer.Put(Data.Length);
            writer.Put(Data);
        }

        public void Deserialize(NetDataReader reader)
        {
            Stage = (Phase)reader.GetByte();
            var token = new byte[16];
            reader.GetBytes(token, token.Length);
            Lease = new Guid(token);
            Sequence = reader.GetULong();
            int len = reader.GetInt();
            if (len < 0 || len > MaxPayload || len != reader.AvailableBytes) throw new InvalidDataException("Invalid logical fleet length.");
            Data = new byte[len];
            reader.GetBytes(Data, len);
            if (!HeaderValid()) throw new InvalidDataException("Invalid logical fleet envelope.");
        }
    }

    // Only the native NPC boats, their route clock and their shared trader-book/report
    // references. Never reflects or serializes player treasury, rental or saved credentials.
    internal sealed class EoTraderFleetState
    {
        internal const int Version = 1, MaxBoats = 1024, MaxReports = 4096, MaxBooks = 4096;
        private const int MaxDecoded = 2097152, MaxVector = 256, MaxGroup = 96;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

        internal sealed class Boat
        {
            internal int Id, Home, Origin, Destination, Units, Weight, Lane;
            internal string Group;
            internal float Speed, Wait;
            internal double Remaining, Trip;
            internal int[] Network, Goods, Books, Known, Reports;
        }
        internal sealed class Report
        {
            internal int Port, Day;
            internal bool Approved;
            internal float Cap, Surplus, Deficit;
            internal float[] Supply, Values;
            internal int[] Buy, Sell;
        }
        internal sealed class Book
        {
            internal int Id, Port, Day;
            internal double Seen;
            internal int[] Buy, Sell;
        }

        internal double TrafficTime;
        internal int NextBook;
        internal Boat[] Boats = Array.Empty<Boat>();
        internal Report[] Reports = Array.Empty<Report>();
        internal Book[] Books = Array.Empty<Book>();

        internal byte[] Encode()
        {
            using var raw = new MemoryStream();
            using (var writer = new BinaryWriter(raw, Utf8, true)) Transfer(new Sink(writer));
            if (raw.Length > MaxDecoded) throw Invalid("uncompressed size");
            using var compressed = new MemoryStream();
            using (var zip = new DeflateStream(compressed, CompressionLevel.Fastest, true))
            {
                raw.Position = 0;
                raw.CopyTo(zip);
            }
            if (compressed.Length > EoTraderFleetMsg.MaxPayload)
                throw Invalid("compressed size");
            return compressed.ToArray();
        }

        internal static EoTraderFleetState Decode(byte[] payload)
        {
            if (payload == null || payload.Length == 0 || payload.Length > EoTraderFleetMsg.MaxPayload)
                throw Invalid("encoded size");
            using var compressed = new MemoryStream(payload, false);
            using var zip = new DeflateStream(compressed, CompressionMode.Decompress);
            using var bytes = new MemoryStream();
            var scratch = new byte[8192];
            int actual;
            while ((actual = zip.Read(scratch, 0, scratch.Length)) > 0)
            {
                if (bytes.Length + actual > MaxDecoded) throw Invalid("uncompressed size");
                bytes.Write(scratch, 0, actual);
            }
            bytes.Position = 0;
            using var reader = new BinaryReader(bytes, Utf8, true);
            var result = new EoTraderFleetState();
            result.Transfer(new Sink(reader));
            if (bytes.Position != bytes.Length) throw Invalid("trailing data");
            return result;
        }

        private void Transfer(Sink io)
        {
            if (io.Int(Version, Version, Version) != Version) throw Invalid("version");
            TrafficTime = io.Double(TrafficTime, 0, 1e15);
            NextBook = io.Int(NextBook, 0, int.MaxValue - 1);

            int count = io.Count(Reports, MaxReports);
            if (io.Reading) Reports = new Report[count];
            for (int i = 0; i < count; i++)
            {
                var report = Reports[i] ?? (io.Reading ? Reports[i] = new Report() : throw Invalid("missing report"));
                report.Port = io.Int(report.Port, 0, 4095); report.Day = io.Int(report.Day, -1, 2000000);
                report.Approved = io.Byte(report.Approved ? (byte)1 : (byte)0, 1) != 0;
                report.Cap = io.Float(report.Cap); report.Surplus = io.Float(report.Surplus); report.Deficit = io.Float(report.Deficit);
                report.Supply = io.Floats(report.Supply); report.Values = io.Floats(report.Values);
                report.Buy = io.Ints(report.Buy); report.Sell = io.Ints(report.Sell);
            }

            count = io.Count(Books, MaxBooks);
            if (io.Reading) Books = new Book[count];
            var ids = new HashSet<int>();
            for (int i = 0; i < count; i++)
            {
                var book = Books[i] ?? (io.Reading ? Books[i] = new Book() : throw Invalid("missing book"));
                book.Id = io.Int(book.Id, 0, int.MaxValue - 1);
                if (!ids.Add(book.Id)) throw Invalid("duplicate book id");
                book.Port = io.Int(book.Port, 0, 4095); book.Day = io.Int(book.Day, -1, 2000000);
                book.Seen = io.Double(book.Seen, -1, 1e15); book.Buy = io.Ints(book.Buy); book.Sell = io.Ints(book.Sell);
            }

            count = io.Count(Boats, MaxBoats);
            if (io.Reading) Boats = new Boat[count];
            ids.Clear();
            for (int i = 0; i < count; i++)
            {
                var boat = Boats[i] ?? (io.Reading ? Boats[i] = new Boat() : throw Invalid("missing boat"));
                boat.Id = io.Int(boat.Id, 0, 99999); // reserved first ID of office-owned ships is 100000
                if (!ids.Add(boat.Id)) throw Invalid("duplicate NPC id");
                boat.Group = io.Group(boat.Group);
                boat.Home = io.Int(boat.Home, -1, 4095);
                boat.Origin = io.Int(boat.Origin, -1, 4095);
                boat.Destination = io.Int(boat.Destination, -1, 4095);
                boat.Units = io.Int(boat.Units, 0, 100000); boat.Weight = io.Int(boat.Weight, 0, 10000000);
                boat.Lane = io.Int(boat.Lane, -1, 100000);
                boat.Speed = io.Float(boat.Speed, 0, 1000); boat.Wait = io.Float(boat.Wait, 0, 1e7f);
                boat.Remaining = io.Double(boat.Remaining, -1e8, 1e12); boat.Trip = io.Double(boat.Trip, 0, 1e12);
                boat.Network = io.Ints(boat.Network, -1, 4095);
                boat.Goods = io.Ints(boat.Goods);
                boat.Books = io.Ints(boat.Books);
                boat.Known = io.Ints(boat.Known);
                boat.Reports = io.Ints(boat.Reports, 0, Reports.Length - 1) ?? Array.Empty<int>();
            }
        }

        private static InvalidDataException Invalid(string name) =>
            new InvalidDataException("Invalid native NPC fleet " + name + ".");

        private sealed class Sink
        {
            private readonly BinaryReader _r;
            private readonly BinaryWriter _w;
            internal bool Reading => _r != null;
            internal Sink(BinaryReader reader) { _r = reader; }
            internal Sink(BinaryWriter writer) { _w = writer; }
            internal int Count(Array data, int max)
            {
                int count = Reading ? _r.ReadUInt16() : data?.Length ?? 0;
                if (count > max) throw Invalid("record count");
                if (!Reading) _w.Write((ushort)count);
                return count;
            }
            internal int Int(int value, int lo = -1, int hi = int.MaxValue - 1)
            {
                if (Reading) value = _r.ReadInt32();
                if (value < lo || value > hi) throw Invalid("integer range");
                if (!Reading) _w.Write(value);
                return value;
            }
            internal byte Byte(byte value, byte max)
            {
                if (Reading) value = _r.ReadByte();
                if (value > max) throw Invalid("flag");
                if (!Reading) _w.Write(value);
                return value;
            }
            internal double Double(double value, double lo, double hi)
            {
                if (Reading) value = _r.ReadDouble();
                if (!(value >= lo && value <= hi)) throw Invalid("clock range");
                if (!Reading) _w.Write(value);
                return value;
            }
            internal float Float(float value, float lo = -1e9f, float hi = 1e9f)
            {
                if (Reading) value = _r.ReadSingle();
                if (!(value >= lo && value <= hi)) throw Invalid("number range");
                if (!Reading) _w.Write(value);
                return value;
            }
            internal int[] Ints(int[] data, int lo = -1, int hi = int.MaxValue - 1)
            {
                int n = VectorCount(data);
                if (n < 0) return null;
                if (Reading) data = new int[n];
                for (int i = 0; i < n; i++) data[i] = Int(data[i], lo, hi);
                return data ?? Array.Empty<int>();
            }
            internal float[] Floats(float[] data)
            {
                int n = VectorCount(data);
                if (n < 0) return null;
                if (Reading) data = new float[n];
                for (int i = 0; i < n; i++) data[i] = Float(data[i]);
                return data ?? Array.Empty<float>();
            }
            private int VectorCount(Array data)
            {
                int n = Reading ? _r.ReadUInt16() : data?.Length ?? ushort.MaxValue;
                if (n > MaxVector && n != ushort.MaxValue) throw Invalid("native vector count");
                if (!Reading) _w.Write((ushort)n);
                return n == ushort.MaxValue ? -1 : n;
            }
            internal string Group(string value)
            {
                if (!Reading && string.IsNullOrEmpty(value)) throw Invalid("group");
                byte[] bytes = Reading ? null : Utf8.GetBytes(value);
                int n = Byte(Reading ? (byte)0 : (byte)Math.Min(byte.MaxValue, bytes.Length), MaxGroup);
                if (n == 0) throw Invalid("group");
                if (Reading)
                {
                    bytes = _r.ReadBytes(n);
                    if (bytes.Length != n) throw Invalid("group length");
                    value = Utf8.GetString(bytes);
                }
                else _w.Write(bytes);
                if (value.IndexOf('\0') >= 0) throw Invalid("group");
                return value;
            }
        }
    }
}
