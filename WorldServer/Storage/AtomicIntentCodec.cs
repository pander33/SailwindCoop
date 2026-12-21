using System;
using System.IO;
using System.Text;

namespace SailwindCoop.WorldServer
{
    internal enum AtomicFrame : byte { Open = 1, Applied = 2, NoEffect = 3 }

    // Canonical durable frame: never records a ticket, route, delegate, TTL or mutable quote.
    internal sealed class AtomicIntentFrame
    {
        internal AtomicFrame Frame;
        internal AtomicIntentKey Key;
        internal ushort Kind;
        internal AtomicNoEffect Reason;
        internal byte[] Request = Array.Empty<byte>(), Terms = Array.Empty<byte>(), Facts = Array.Empty<byte>();
    }

    internal sealed class AtomicStreamRow
    {
        internal ulong LastClosed, ClosedOperation, OpenOperation;
        internal Guid LastId;
        internal ushort ClosedKind;
        internal AtomicFrame ClosedAs;
        internal AtomicNoEffect Reason;
        internal byte[] Result = Array.Empty<byte>();
        internal byte[] ClosedRequest; // absent for all legacy domains and cancel-before-open
        internal AtomicIntentFrame Open;
    }

    internal static class AtomicIntentCodec
    {
        internal const int MaxRequest = 1024, MaxTerms = 2048, MaxResult = 2048, MaxFacts = 16 * 1024;
        private const byte Version = 1;
        internal static InvalidDataException Bad() => new InvalidDataException("Invalid atomic intent state or WAL facts.");
        internal static bool Fits(byte[] value, int cap) => value != null && value.Length <= cap;
        internal static byte[] Copy(byte[] value) => (byte[])value.Clone();
        internal static bool Same(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; ++i) if (a[i] != b[i]) return false;
            return true;
        }

        private static byte[] Encode(Action<BinaryWriter> action)
        {
            using var stream = new MemoryStream();
            using (var w = new BinaryWriter(stream, Encoding.UTF8, true)) action(w);
            return stream.ToArray();
        }
        private static T Decode<T>(byte[] value, int cap, Func<BinaryReader, T> action)
        {
            if (!Fits(value, cap)) throw Bad();
            using var stream = new MemoryStream(value, false);
            using var r = new BinaryReader(stream);
            if (r.ReadByte() != Version) throw Bad();
            T result = action(r);
            if (stream.Position != stream.Length) throw Bad();
            return result;
        }
        private static void Blob(BinaryWriter w, byte[] value, int cap)
        {
            if (!Fits(value, cap)) throw Bad();
            w.Write((ushort)value.Length);
            w.Write(value);
        }
        private static byte[] Bytes(BinaryReader r, int len)
        {
            var value = r.ReadBytes(len);
            if (value.Length != len) throw Bad();
            return value;
        }
        private static byte[] Blob(BinaryReader r, int cap)
        {
            int len = r.ReadUInt16();
            if (len > cap) throw Bad();
            return Bytes(r, len);
        }
        private static void Key(BinaryWriter w, AtomicIntentKey k)
        {
            w.Write(k.WorldId.ToByteArray()); w.Write(k.WorldEpoch); w.Write(k.Lineage.ToByteArray());
            w.Write(k.Actor.ToByteArray()); w.Write(k.Sequence); w.Write(k.IntentId.ToByteArray());
        }
        private static AtomicIntentKey Key(BinaryReader r) => new AtomicIntentKey(new Guid(Bytes(r, 16)),
            r.ReadUInt64(), new Guid(Bytes(r, 16)), new Guid(Bytes(r, 16)), r.ReadUInt64(), new Guid(Bytes(r, 16)));

        internal static byte[] Frame(AtomicIntentFrame f) => Encode(w =>
        {
            w.Write(Version); w.Write((byte)f.Frame); Key(w, f.Key); w.Write(f.Kind); w.Write((byte)f.Reason);
            Blob(w, f.Request, MaxRequest); Blob(w, f.Terms, MaxTerms); Blob(w, f.Facts, MaxFacts);
        });
        internal static AtomicIntentFrame Frame(byte[] data) => Decode(data, MaxRequest + MaxTerms + MaxFacts + 128, r =>
        {
            var f = new AtomicIntentFrame { Frame = (AtomicFrame)r.ReadByte(), Key = Key(r), Kind = r.ReadUInt16(),
                Reason = (AtomicNoEffect)r.ReadByte(), Request = Blob(r, MaxRequest), Terms = Blob(r, MaxTerms), Facts = Blob(r, MaxFacts) };
            if (!f.Key.Valid || f.Frame < AtomicFrame.Open || f.Frame > AtomicFrame.NoEffect ||
                f.Reason > AtomicNoEffect.Expired ||
                (f.Frame == AtomicFrame.NoEffect) != (f.Reason != AtomicNoEffect.None) ||
                (f.Frame != AtomicFrame.NoEffect && f.Kind == 0) ||
                (f.Frame == AtomicFrame.Open && (f.Request.Length == 0 || f.Terms.Length == 0)) ||
                (f.Frame != AtomicFrame.Open && (f.Request.Length != 0 || f.Terms.Length != 0)) ||
                (f.Frame != AtomicFrame.Applied && f.Facts.Length != 0)) throw Bad();
            return f;
        });

        internal static byte[] Row(AtomicStreamRow row) => Encode(w =>
        {
            w.Write(row.ClosedRequest == null ? Version : (byte)2); w.Write(row.LastClosed);
            if (row.LastClosed != 0)
            {
                w.Write(row.LastId.ToByteArray()); w.Write(row.ClosedOperation); w.Write(row.ClosedKind);
                w.Write((byte)row.ClosedAs); w.Write((byte)row.Reason); Blob(w, row.Result, MaxResult);
                if (row.ClosedRequest != null) Blob(w, row.ClosedRequest, MaxRequest);
            }
            w.Write(row.OpenOperation);
            if (row.OpenOperation != 0) Blob(w, Frame(row.Open), MaxRequest + MaxTerms + 128);
        });

        internal static AtomicStreamRow Row(byte[] data, Guid world, ulong epoch, Guid lineage, Guid actor, ulong cut)
        {
            if (!Fits(data, 2 * MaxRequest + MaxTerms + MaxResult + 256)) throw Bad();
            using var stream = new MemoryStream(data, false);
            using var r = new BinaryReader(stream);
            byte version = r.ReadByte();
            if (version != Version && version != 2) throw Bad();
            var row = new AtomicStreamRow { LastClosed = r.ReadUInt64() };
            if (version == 2 && row.LastClosed == 0) throw Bad();
            if (row.LastClosed != 0)
            {
                row.LastId = new Guid(Bytes(r, 16)); row.ClosedOperation = r.ReadUInt64(); row.ClosedKind = r.ReadUInt16();
                row.ClosedAs = (AtomicFrame)r.ReadByte(); row.Reason = (AtomicNoEffect)r.ReadByte();
                row.Result = Blob(r, MaxResult);
                if (version == 2)
                {
                    row.ClosedRequest = Blob(r, MaxRequest);
                    if (row.ClosedRequest.Length == 0 || row.ClosedKind == 0) throw Bad();
                }
                if (row.LastId == Guid.Empty || row.ClosedOperation < row.LastClosed || row.ClosedOperation > cut ||
                    (row.ClosedAs != AtomicFrame.Applied && row.ClosedAs != AtomicFrame.NoEffect) ||
                    (row.ClosedAs == AtomicFrame.Applied && row.ClosedKind == 0) ||
                    (row.ClosedAs == AtomicFrame.NoEffect) != (row.Reason != AtomicNoEffect.None) ||
                    row.Reason > AtomicNoEffect.Expired || (row.ClosedAs == AtomicFrame.NoEffect && row.Result.Length != 0) ||
                    (row.ClosedKind == 0 && row.Reason != AtomicNoEffect.Cancelled)) throw Bad();
            }
            row.OpenOperation = r.ReadUInt64();
            if (row.OpenOperation != 0)
            {
                row.Open = Frame(Blob(r, MaxRequest + MaxTerms + 128));
                var k = row.Open.Key;
                if (row.Open.Frame != AtomicFrame.Open || row.OpenOperation <= row.ClosedOperation || row.OpenOperation > cut ||
                    k.WorldId != world || k.WorldEpoch != epoch || k.Lineage != lineage || k.Actor != actor ||
                    row.LastClosed == ulong.MaxValue || k.Sequence != row.LastClosed + 1) throw Bad();
            }
            if (row.Open == null && row.LastClosed == 0 || stream.Position != stream.Length) throw Bad();
            return row;
        }
    }
}
