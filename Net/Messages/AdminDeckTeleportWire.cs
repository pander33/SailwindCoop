using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Private operator projection; never an ordinary crew vessel join or a spawn grant.
    internal static class AdminDeckTeleportWire
    {
        internal const string Action = "support.teleport.deck";
        internal const ushort DirectiveSubtype = 0x6aa4, AckSubtype = 0x6aa5, ResultSubtype = 0x6aa6, DrainSubtype = 0x6aa7;
        internal const float MaxRange = 80f, MaxRemoteRange = 100000f;
        internal sealed class Directive
        {
            internal Guid Run, Operation, Token, Vessel, SourceVessel;
            internal ulong WorldEpoch;
            internal uint OldPoseEpoch, TargetNetId, Bubble, BubbleEpoch, Leader, Generation, SourceGeneration;
            internal ushort Boat, SourceBoat; internal bool Remote; internal byte Phase;
            internal Vector3 Source, Target;
        }
        internal static bool IsSubtype(ushort t) => t >= DirectiveSubtype && t <= DrainSubtype;
        internal static bool Bounded(Vector3 target, Vector3 landing) => AdminPlayerTeleportWire.Bounded(target, landing);
        internal static bool Rotation(Quaternion q)
        {
            float n=q.x*q.x+q.y*q.y+q.z*q.z+q.w*q.w;
            return n >= .99f && n <= 1.01f;
        }
        private static void Put(BinaryWriter w, Vector3 v) {w.Write(v.x);w.Write(v.y);w.Write(v.z);}
        private static Vector3 Get(BinaryReader r) => new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
        private static Guid Id(BinaryReader r) => new Guid(r.ReadBytes(16));
        private static WorldAdminEnvelopeMsg Pack(ushort kind, Action<BinaryWriter> write)
        {
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){write(w);return new WorldAdminEnvelopeMsg{SubType=kind,Payload=m.ToArray()};}
        }
        internal static WorldAdminEnvelopeMsg PackDirective(Directive d)=>Pack(DirectiveSubtype,w=>{
            w.Write(d.Run.ToByteArray());w.Write(d.Operation.ToByteArray());w.Write(d.Token.ToByteArray());
            w.Write(d.Vessel.ToByteArray());w.Write(d.SourceVessel.ToByteArray());w.Write(d.WorldEpoch);
            w.Write(d.OldPoseEpoch);w.Write(d.TargetNetId);w.Write(d.Bubble);w.Write(d.BubbleEpoch);w.Write(d.Leader);
            w.Write(d.Generation);w.Write(d.SourceGeneration);w.Write(d.Boat);w.Write(d.SourceBoat);Put(w,d.Source);Put(w,d.Target);w.Write((byte)(d.Remote?1:0));w.Write(d.Phase);
        });
        internal static bool ReadDirective(WorldAdminEnvelopeMsg p,out Directive d)
        {
            d=null;if(p?.SubType!=DirectiveSubtype||p.Payload?.Length!=146)return false;
            using(var r=new BinaryReader(new MemoryStream(p.Payload,false))){
                var q=new Directive{Run=Id(r),Operation=Id(r),Token=Id(r),Vessel=Id(r),SourceVessel=Id(r),WorldEpoch=r.ReadUInt64(),
                    OldPoseEpoch=r.ReadUInt32(),TargetNetId=r.ReadUInt32(),Bubble=r.ReadUInt32(),BubbleEpoch=r.ReadUInt32(),
                    Leader=r.ReadUInt32(),Generation=r.ReadUInt32(),SourceGeneration=r.ReadUInt32(),Boat=r.ReadUInt16(),SourceBoat=r.ReadUInt16(),Source=Get(r),Target=Get(r)}; byte remote=r.ReadByte();q.Remote=remote==1;q.Phase=r.ReadByte();
                if(remote>1||(q.Remote?(q.Phase<1||q.Phase>2||q.SourceVessel!=Guid.Empty):q.Phase!=0)||q.Run==Guid.Empty||q.Token==Guid.Empty||q.Vessel==Guid.Empty||q.WorldEpoch==0||q.TargetNetId<=1||q.Bubble==0||q.BubbleEpoch==0||
                    q.Leader==0||q.Generation==0||q.Boat==0||q.Boat==ushort.MaxValue||!AdminWorkbenchWire.IsOperationForRun(q.Operation,q.Run)||
                    !AdminPlayerTeleportWire.Finite(q.Source)||!AdminPlayerTeleportWire.Finite(q.Target)||q.Target.sqrMagnitude>=10000f||
                    (q.SourceVessel==Guid.Empty?(q.SourceBoat!=0||q.SourceGeneration!=0):(q.SourceBoat==0||q.SourceBoat==ushort.MaxValue||q.SourceGeneration==0||q.Source.sqrMagnitude>=10000f)))return false;
                d=q;return true;
            }
        }
        internal static WorldAdminEnvelopeMsg Drain(Guid token)=>new WorldAdminEnvelopeMsg{SubType=DrainSubtype,Payload=token.ToByteArray()};
        internal static bool ReadDrain(WorldAdminEnvelopeMsg p,out Guid token)
        {
            token=Guid.Empty;if(p?.SubType!=DrainSubtype||p.Payload?.Length!=16)return false;
            token=new Guid(p.Payload);return token!=Guid.Empty;
        }
        internal static WorldAdminEnvelopeMsg Ack(Guid token,bool ok,Vector3 pos,Quaternion rot)=>Pack(AckSubtype,w=>{
            w.Write(token.ToByteArray());w.Write((byte)(ok?1:0));Put(w,pos);w.Write(rot.x);w.Write(rot.y);w.Write(rot.z);w.Write(rot.w);
        });
        internal static bool ReadAck(WorldAdminEnvelopeMsg p,out Guid token,out bool ok,out Vector3 pos,out Quaternion rot)
        {
            token=Guid.Empty;ok=false;pos=default;rot=Quaternion.identity;
            if(p?.SubType!=AckSubtype||p.Payload?.Length!=45)return false;
            using(var r=new BinaryReader(new MemoryStream(p.Payload,false))){
                token=Id(r);byte flag=r.ReadByte();pos=Get(r);rot=new Quaternion(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
                if(token==Guid.Empty||flag>1||!AdminPlayerTeleportWire.Finite(pos)||!Rotation(rot)||
                    (flag==0&&(pos!=Vector3.zero||!rot.Equals(Quaternion.identity))))return false;
                ok=flag==1;return true;
            }
        }
        internal static WorldAdminEnvelopeMsg Result(Guid token,byte result,uint epoch)
        {
            var p=AdminPlayerTeleportWire.Result(token,result,epoch);p.SubType=ResultSubtype;return p;
        }
        internal static bool ReadResult(WorldAdminEnvelopeMsg p,out Guid token,out byte result,out uint epoch)=>
            AdminPlayerTeleportWire.ReadResult(p?.SubType==ResultSubtype?new WorldAdminEnvelopeMsg{SubType=AdminPlayerTeleportWire.ResultSubtype,Payload=p.Payload}:null,out token,out result,out epoch);
    }
}
