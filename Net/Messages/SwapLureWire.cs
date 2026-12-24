using System;
using System.IO;

namespace SailwindCoop.Net
{
    // Reserved private ModPacket payload. It does not add a MsgType or change v144 layouts.
    internal static class SwapLureWire
    {
        // Enabled for controlled live acceptance; Unity gameplay is not qualified yet.
        internal static readonly bool NativeProjectionQualified = true;
        internal const string ModGuid = "com.pander33.sailwind.betterfishing.swaplure";
        internal const ushort Schema = 1, RequestId = 0xFB14, ResponseId = 0xFB15, QueryId = 0xFB16, ProjectionId = 0xFB17, StatusId = 0xFB18, ProjectionAckId = 0xFB19;
        internal const uint Flag = 0x1000u;
        internal static readonly uint ModId = ModIdHasher.ComputeModId(ModGuid);
        internal const int RodPrefab = 95;
        internal static bool IsLure(int prefab) => prefab == 99 || prefab >= 803 && prefab <= 805;
        internal static bool ValidId(uint id) => id > 0 && id < int.MaxValue;
        internal static bool ValidScalar(float n) => !float.IsNaN(n) && !float.IsInfinity(n) && n >= 0f;
        internal static bool IsCompatible(ModRegistrationRecord row) => row != null && row.ModId == ModId &&
            row.ModGuid == ModGuid && row.SchemaVersion == Schema && row.ModVersion == "1.7.2" &&
            row.Requirement == ModRequirementPolicy.ClientOptional && (row.Flags & Flag) != 0 &&
            row.PrefabFingerprint == 0x21D1A590u;
        // Network-only scope witness; stored WAL request bytes remain the original 44-byte terms.
        internal static byte[] WrapIngress(uint bubble,uint epoch,byte[] payload) => Write(w=>{w.Write(bubble);w.Write(epoch);w.Write(payload);});
        internal static bool TryUnwrapIngress(byte[] wrapped,uint bubble,uint epoch,int payloadBytes,out byte[] payload)
        {
            payload=null;
            if(payloadBytes<0||wrapped?.Length!=8+payloadBytes||bubble==0||epoch==0)return false;
            using(var r=new BinaryReader(new MemoryStream(wrapped,false)))
            {if(r.ReadUInt32()!=bubble||r.ReadUInt32()!=epoch)return false;payload=r.ReadBytes(payloadBytes);return true;}
        }
        internal static byte[] EncodeProjectionAck(uint rod,uint slot,uint observed) => Write(w=>{w.Write(rod);w.Write(slot);w.Write(observed);});
        internal readonly struct Request
        {
            public readonly Guid Id;
            public readonly ulong Epoch;
            public readonly uint Rod, RodRevision, Incoming, IncomingRevision, SlotRevision;
            internal Request(Guid id, ulong epoch, uint rod, uint rodRevision, uint incoming, uint incomingRevision, uint slotRevision)
            { Id = id; Epoch = epoch; Rod = rod; RodRevision = rodRevision; Incoming = incoming; IncomingRevision = incomingRevision; SlotRevision = slotRevision; }
            internal bool Valid => Id != Guid.Empty && Epoch != 0 && ValidId(Rod) && ValidId(Incoming) && Rod != Incoming &&
                RodRevision > 0 && RodRevision < uint.MaxValue && IncomingRevision > 0 && IncomingRevision < uint.MaxValue && SlotRevision < uint.MaxValue;
            internal byte[] Encode() { var q=this; return Write(w => { w.Write(q.Id.ToByteArray()); w.Write(q.Epoch); w.Write(q.Rod); w.Write(q.RodRevision); w.Write(q.Incoming); w.Write(q.IncomingRevision); w.Write(q.SlotRevision); }); }
        }
        internal readonly struct Projection
        {
            public readonly ulong Epoch;
            public readonly uint Rod, RodRevision, SlotRevision;
            public readonly int LurePrefab;
            public readonly float Health, Amount, RodHealth;
            internal Projection(ulong epoch, uint rod, uint rodRevision, uint slotRevision, int prefab, float health, float amount, float rodHealth)
            { Epoch=epoch; Rod=rod; RodRevision=rodRevision; SlotRevision=slotRevision; LurePrefab=prefab; Health=health; Amount=amount; RodHealth=rodHealth; }
            internal bool Valid => Epoch != 0 && ValidId(Rod) && RodRevision != 0 && SlotRevision > 0 && IsLure(LurePrefab) && ValidScalar(Health) && ValidScalar(Amount) && ValidScalar(RodHealth);
            internal void Write(BinaryWriter w) { w.Write(Epoch); w.Write(Rod); w.Write(RodRevision); w.Write(SlotRevision); w.Write(LurePrefab); w.Write(Health); w.Write(Amount); w.Write(RodHealth); }
            internal byte[] Encode() => SwapLureWire.Write(Write);
            internal static Projection Read(BinaryReader r) => new Projection(r.ReadUInt64(),r.ReadUInt32(),r.ReadUInt32(),r.ReadUInt32(),r.ReadInt32(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
        }
        internal static bool IsNewProjection(ulong epoch, Projection previous, Projection incoming) =>
            incoming.Valid && incoming.Epoch==epoch && (!previous.Valid || previous.Epoch!=epoch ||
            previous.Rod==incoming.Rod && incoming.RodRevision>=previous.RodRevision && (incoming.SlotRevision>previous.SlotRevision ||
            incoming.SlotRevision==previous.SlotRevision && incoming.RodRevision>previous.RodRevision));
        internal sealed class Reply
        {
            internal Guid Id;
            internal bool Applied, GrantAvailable;
            internal uint Returned;
            internal Projection Projection;
            internal byte[] Encode() => Write(w => { w.Write(Id.ToByteArray());w.Write(Applied);w.Write(Returned);w.Write(GrantAvailable); if(Applied)Projection.Write(w); });
        }
        private static byte[] Write(Action<BinaryWriter> write) { using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){write(w);return m.ToArray();} }
        internal static bool TryRead(byte[] b,out Request q)
        {
            q=default; if(b?.Length!=44)return false;
            using(var r=new BinaryReader(new MemoryStream(b,false))) q=new Request(new Guid(r.ReadBytes(16)),r.ReadUInt64(),r.ReadUInt32(),r.ReadUInt32(),r.ReadUInt32(),r.ReadUInt32(),r.ReadUInt32());
            return q.Valid;
        }
        internal static bool TryRead(byte[] b,out Projection p)
        {
            p=default; if(b?.Length!=36)return false;
            using(var r=new BinaryReader(new MemoryStream(b,false))) p=Projection.Read(r);
            return p.Valid;
        }
        internal static bool TryRead(byte[] b,out Reply answer)
        {
            answer=null; if(b==null || b.Length!=22 && b.Length!=58 || b[16]>1 || b[21]>1)return false;
            using(var r=new BinaryReader(new MemoryStream(b,false)))
            {
                var a=new Reply{Id=new Guid(r.ReadBytes(16)),Applied=r.ReadBoolean(),Returned=r.ReadUInt32(),GrantAvailable=r.ReadBoolean()};
                if(a.Id==Guid.Empty || a.Applied!=(b.Length==58) || !a.Applied && a.Returned!=0 || a.GrantAvailable && a.Returned==0 || a.Returned!=0&&!ValidId(a.Returned))return false;
                if(a.Applied){a.Projection=Projection.Read(r);if(!a.Projection.Valid)return false;} answer=a;return true;
            }
        }
    }
}
