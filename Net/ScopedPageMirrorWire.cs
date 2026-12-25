using System;
using System.IO;

namespace SailwindCoop.Net
{
    // Private application envelope carried only over negotiated ModApi reliable packets.
    // No MsgType change, no native item fields or persistent state. The display body
    // belongs to the registered Herald viewer (opaque to the WorldServer).
    internal static class ScopedPageMirrorWire
    {
        internal const string ModGuid = "com.pander33.sailwind.heraldchat.page-view";
        internal const ushort Schema = 1, RequestId = 1, ResponseId = 2;
        internal static readonly uint ModId = ModIdHasher.ComputeModId(ModGuid);
        internal const int Header = 60, MaxBody = 12288;
        internal enum Kind : byte { Probe, Ready, Begin, ReaderGrant, Watch, WatchGrant, Snapshot, Touch, Ack, End, Unwatch, Revoke, Demand }
        internal sealed class Frame
        {
            internal Kind Op;
            internal ulong World, Challenge, Token;
            internal uint Bubble, Epoch, Item, Revision, Life, Seq, Actor;
            internal int Prefab;
            internal byte[] Body = Array.Empty<byte>();
            internal byte[] Pack()
            {
                if (Body == null || Body.Length > MaxBody) throw new InvalidDataException("Invalid mirror body size.");
                using (var ms = new MemoryStream(Header + Body.Length))
                using (var w = new BinaryWriter(ms))
                {
                    w.Write((byte)1); w.Write((byte)Op); w.Write((ushort)Body.Length); w.Write(World); w.Write(Challenge);
                    w.Write(Bubble); w.Write(Epoch); w.Write(Item); w.Write(Prefab); w.Write(Revision); w.Write(Life);
                    w.Write(Token); w.Write(Seq); w.Write(Actor); w.Write(Body); return ms.ToArray();
                }
            }
        }

        internal static bool IsRegistration(ModRegistrationRecord row) =>
            row != null && row.ModId == ModId && string.Equals(row.ModGuid, ModGuid, StringComparison.Ordinal) &&
            row.SchemaVersion == Schema && row.Requirement == ModRequirementPolicy.ClientOptional;

        internal static bool ReadRequest(byte[] data, out Frame f)
        {
            f = null;
            if (data == null || data.Length < Header || data.Length > Header + MaxBody) return false;
            using (var ms = new MemoryStream(data, false))
            using (var r = new BinaryReader(ms))
            {
                if (r.ReadByte() != 1) return false;
                var x = new Frame { Op = (Kind)r.ReadByte() };
                int len = r.ReadUInt16();
                if (data.Length != Header + len || len > MaxBody) return false;
                x.World=r.ReadUInt64(); x.Challenge=r.ReadUInt64(); x.Bubble=r.ReadUInt32(); x.Epoch=r.ReadUInt32();
                x.Item=r.ReadUInt32(); x.Prefab=r.ReadInt32(); x.Revision=r.ReadUInt32(); x.Life=r.ReadUInt32();
                x.Token=r.ReadUInt64(); x.Seq=r.ReadUInt32(); x.Actor=r.ReadUInt32();
                if (x.Challenge == 0 || x.Actor != 0) return false;
                if (x.Op == Kind.Probe)
                {
                    if (len != 0 || x.World != 0 || x.Bubble != 0 || x.Epoch != 0 || x.Item != 0 ||
                        x.Prefab != 0 || x.Revision != 0 || x.Life != 0 || x.Token != 0 || x.Seq != 0) return false;
                }
                else
                {
                    if (x.World == 0 || x.Bubble == 0 || x.Epoch == 0 || x.Item == 0 ||
                        x.Item > int.MaxValue || x.Prefab <= 0 || x.Revision == 0) return false;
                    switch (x.Op)
                    {
                        case Kind.Begin: case Kind.Watch:
                            if (len != 0 || x.Life != 0 || x.Token != 0 || x.Seq == 0) return false;
                            break;
                        case Kind.Snapshot:
                            if (len == 0 || x.Life == 0 || x.Token == 0 || x.Seq == 0) return false;
                            break;
                        case Kind.Ack:
                            if (len != 0 || x.Life == 0 || x.Token == 0 || x.Seq == 0) return false;
                            break;
                        case Kind.Touch: case Kind.End: case Kind.Unwatch:
                            if (len != 0 || x.Life == 0 || x.Token == 0 || x.Seq != 0) return false;
                            break;
                        default: return false;
                    }
                }
                x.Body = len == 0 ? Array.Empty<byte>() : r.ReadBytes(len);
                f = x;
                return true;
            }
        }
    }
}