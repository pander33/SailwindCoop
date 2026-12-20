using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    // Private inner envelope, not a MsgType. Standard gameplay does not enable its dispatcher.
    // The host transport must authenticate the sender, playing route and private Market lane first.
    internal static class AtomicIntentWire
    {
        const uint Magic = 0x31574F41; // AOW1 in little endian
        internal const int MaxRequest = 1024, MaxTerms = 2048, MaxResult = 2048, MaxFrame = 2400;
        internal const int MaxLifetimeMs = 60 * 1000;

        internal enum Tag : byte
        {
            GetHead = 1, Preview, Prepare, Confirm, Status, CancelOrGetResult,
            Head = 32, Previewed, Quoted, Pending, PendingNoLiveTicket, NotOpenAtCut,
            Applied, NoEffect, Archived, Conflict, WrongLineage, Unavailable, Refused
        }

        internal readonly struct Scope : IEquatable<Scope>
        {
            internal readonly Guid World, Lineage, Actor;
            internal readonly ulong Epoch;
            internal Scope(Guid world, ulong epoch, Guid lineage, Guid actor)
            { World = world; Epoch = epoch; Lineage = lineage; Actor = actor; }
            internal bool Valid => World != Guid.Empty && Epoch != 0 && Lineage != Guid.Empty && Actor != Guid.Empty;
            internal bool SameActorWorld(Scope s) => World == s.World && Epoch == s.Epoch && Actor == s.Actor;
            public bool Equals(Scope s) => SameActorWorld(s) && Lineage == s.Lineage;
            public override bool Equals(object obj) => obj is Scope s && Equals(s);
            public override int GetHashCode() => World.GetHashCode() ^ Epoch.GetHashCode() ^ Lineage.GetHashCode() ^ Actor.GetHashCode();
        }

        internal readonly struct Key : IEquatable<Key>
        {
            internal readonly Scope Stream;
            internal readonly ulong Sequence;
            internal readonly Guid Id;
            // Sequence 0 is a fresh read-only query nonce, never an operation key.
            internal Key(Scope stream, ulong sequence, Guid id) { Stream = stream; Sequence = sequence; Id = id; }
            public bool Equals(Key k) => Stream.Equals(k.Stream) && Sequence == k.Sequence && Id == k.Id;
            public override bool Equals(object obj) => obj is Key k && Equals(k);
            public override int GetHashCode() => Stream.GetHashCode() ^ Sequence.GetHashCode() ^ Id.GetHashCode();
        }

        internal sealed class Frame
        {
            internal readonly Tag Type;
            internal readonly Guid Run, Handle; // Head: Open ID, Quoted/Confirm: volatile ticket, otherwise empty.
            internal readonly Key K;
            internal readonly ulong Cut, LastClosed, Operation;
            internal readonly ushort Kind, Reason;
            internal readonly int LifetimeMs;
            readonly byte[] body;
            internal byte[] CopyBody() => (byte[])body.Clone();
            internal int BodySize => body.Length;
            internal bool BodyEquals(byte[] other)
            {
                if (other == null || other.Length != body.Length) return false;
                for (int i = 0; i < other.Length; i++) if (other[i] != body[i]) return false;
                return true;
            }
            internal Frame(Tag type, Guid run, Key key, ulong cut = 0, ulong lastClosed = 0, ulong operation = 0,
                ushort kind = 0, byte[] payload = null, Guid handle = default(Guid), int lifetimeMs = 0, ushort reason = 0)
            {
                Type = type; Run = run; K = key; Cut = cut; LastClosed = lastClosed; Operation = operation;
                Kind = kind; Handle = handle; LifetimeMs = lifetimeMs; Reason = reason;
                if (payload != null && payload.Length > MaxTerms) throw new ArgumentOutOfRangeException(nameof(payload));
                body = payload == null ? Array.Empty<byte>() : (byte[])payload.Clone();
                if (!Valid(this)) throw new ArgumentException("Invalid atomic intent frame.");
            }
        }

        internal static bool IsRequest(Tag t) => t >= Tag.GetHead && t <= Tag.CancelOrGetResult;
        static bool Valid(Frame f)
        {
            if (!f.K.Stream.Valid || f.Run == Guid.Empty || f.K.Id == Guid.Empty) return false;
            if (!(IsRequest(f.Type) || (f.Type >= Tag.Head && f.Type <= Tag.Refused))) return false;
            bool query = f.K.Sequence == 0;
            bool queryOnly = f.Type == Tag.GetHead || f.Type == Tag.Preview || f.Type == Tag.Head || f.Type == Tag.Previewed;
            bool error = f.Type >= Tag.Conflict && f.Type <= Tag.Refused;
            if (!error && queryOnly != query) return false;
            if (IsRequest(f.Type) && (f.Cut != 0 || f.LastClosed != 0)) return false;
            bool receipt = f.Type == Tag.Applied || f.Type == Tag.NoEffect;
            if (receipt ? (f.Operation == 0 || f.Operation > f.Cut) : f.Operation != 0) return false;
            if ((receipt || f.Type == Tag.Archived) && (f.Cut == 0 || f.LastClosed < f.K.Sequence)) return false;
            if ((f.Type == Tag.Pending || f.Type == Tag.PendingNoLiveTicket || f.Type == Tag.NotOpenAtCut || f.Type == Tag.Quoted)
                && (f.LastClosed == ulong.MaxValue || f.LastClosed + 1 != f.K.Sequence)) return false;
            bool quote = f.Type == Tag.Quoted;
            bool headOpen = f.Type == Tag.Head && f.Handle != Guid.Empty;
            if (headOpen && f.LastClosed == ulong.MaxValue) return false;
            if (!headOpen && (f.Handle != Guid.Empty) != (quote || f.Type == Tag.Confirm)) return false;
            if (quote ? (f.LifetimeMs <= 0 || f.LifetimeMs > MaxLifetimeMs) : f.LifetimeMs != 0) return false;
            if (f.Type == Tag.NoEffect ? (f.Reason == 0 || f.Reason > 3) : (!error && f.Reason != 0)) return false;
            bool command = f.Type == Tag.Prepare || f.Type == Tag.Preview || headOpen;
            bool terms = quote || f.Type == Tag.Confirm || f.Type == Tag.Previewed;
            if ((f.Kind != 0) != (command || terms)) return false;
            int cap = command ? MaxRequest : terms ? MaxTerms : f.Type == Tag.Applied ? MaxResult : 0;
            return cap == 0 ? f.BodySize == 0 : (f.BodySize <= cap && (f.BodySize > 0 || f.Type == Tag.Applied));
        }

        // Every tag has a single representation; reject extra bytes rather than guessing future versions.
        internal static byte[] Encode(Frame f)
        {
            if (f == null) throw new ArgumentNullException(nameof(f));
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream, Encoding.UTF8, true))
            {
                w.Write(Magic); w.Write((byte)1); w.Write((byte)f.Type);
                w.Write(f.Run.ToByteArray()); WriteKey(w, f.K);
                if (!IsRequest(f.Type)) { w.Write(f.Cut); w.Write(f.LastClosed); }
                if (f.Type == Tag.Head || f.Type == Tag.Quoted || f.Type == Tag.Confirm) w.Write(f.Handle.ToByteArray());
                if (f.Type == Tag.Quoted) w.Write(f.LifetimeMs);
                if (f.Type == Tag.Applied || f.Type == Tag.NoEffect) w.Write(f.Operation);
                if (f.Type == Tag.NoEffect || f.Type >= Tag.Conflict) w.Write(f.Reason);
                if (HasKind(f.Type, f.Handle)) w.Write(f.Kind);
                if (HasKind(f.Type, f.Handle) || f.Type == Tag.Applied) WriteBytes(w, f.CopyBody());
                return stream.ToArray();
            }
        }
        static bool HasKind(Tag t, Guid handle) => t == Tag.Prepare || t == Tag.Preview || t == Tag.Confirm ||
            t == Tag.Quoted || t == Tag.Previewed || (t == Tag.Head && handle != Guid.Empty);
        internal static bool TryDecode(byte[] bytes, bool request, out Frame result)
        {
            result = null;
            if (bytes == null || bytes.Length > MaxFrame) return false;
            try
            {
                using (var r = new BinaryReader(new MemoryStream(bytes, false)))
                {
                    if (r.ReadUInt32() != Magic || r.ReadByte() != 1) return false;
                    Tag t = (Tag)r.ReadByte();
                    if (IsRequest(t) != request || (!request && (t < Tag.Head || t > Tag.Refused))) return false;
                    Guid run = ReadGuid(r); Key k = ReadKey(r);
                    ulong cut = request ? 0 : r.ReadUInt64(), closed = request ? 0 : r.ReadUInt64();
                    Guid handle = t == Tag.Head || t == Tag.Quoted || t == Tag.Confirm ? ReadGuid(r) : Guid.Empty;
                    int lifetime = t == Tag.Quoted ? r.ReadInt32() : 0;
                    ulong op = t == Tag.Applied || t == Tag.NoEffect ? r.ReadUInt64() : 0;
                    ushort reason = t == Tag.NoEffect || t >= Tag.Conflict ? r.ReadUInt16() : (ushort)0;
                    ushort kind = HasKind(t, handle) ? r.ReadUInt16() : (ushort)0;
                    byte[] data = HasKind(t, handle) || t == Tag.Applied ? ReadBytes(r, MaxTerms) : null;
                    if (r.BaseStream.Position != r.BaseStream.Length) return false;
                    result = new Frame(t, run, k, cut, closed, op, kind, data, handle, lifetime, reason);
                    return true;
                }
            }
            catch (Exception e) when (e is IOException || e is ArgumentException || e is InvalidDataException) { return false; }
        }
        internal static void WriteKey(BinaryWriter w, Key k)
        {
            w.Write(k.Stream.World.ToByteArray()); w.Write(k.Stream.Epoch); w.Write(k.Stream.Lineage.ToByteArray());
            w.Write(k.Stream.Actor.ToByteArray()); w.Write(k.Sequence); w.Write(k.Id.ToByteArray());
        }
        internal static Key ReadKey(BinaryReader r) => new Key(
            new Scope(ReadGuid(r), r.ReadUInt64(), ReadGuid(r), ReadGuid(r)), r.ReadUInt64(), ReadGuid(r));
        internal static Guid ReadGuid(BinaryReader r)
        {
            byte[] b = r.ReadBytes(16); if (b.Length != 16) throw new EndOfStreamException(); return new Guid(b);
        }
        internal static void WriteBytes(BinaryWriter w, byte[] b) { w.Write(checked((ushort)b.Length)); w.Write(b); }
        internal static byte[] ReadBytes(BinaryReader r, int cap)
        {
            int n = r.ReadUInt16();
            if (n > cap) throw new InvalidDataException("Atomic field exceeds its bound.");
            byte[] b = r.ReadBytes(n); if (b.Length != n) throw new EndOfStreamException(); return b;
        }
    }
}
