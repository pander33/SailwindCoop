using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.Net
{
    // Private AWB projection lane. No arbitrary admin coordinates in the intent;
    // a signed, exact current actor returns a bounded native landing witness.
    internal static class AdminPlayerTeleportWire
    {
        internal const string Action="support.teleport";
        internal const ushort DirectiveSubtype=0x6aa1,AckSubtype=0x6aa2,ResultSubtype=0x6aa3;
        internal const float MaxRange=80f,MinOffset=1f,MaxOffset=4f,MaxHeightDelta=1.5f,TargetDrift=1f;
        internal sealed class Directive
        {
            internal Guid Run,Operation,Token;
            internal ulong WorldEpoch;
            internal uint OldPoseEpoch,TargetNetId;
            internal Vector3 Source,Target;
        }
        internal static bool IsSubtype(ushort t)=>t>=DirectiveSubtype&&t<=ResultSubtype;
        internal static bool Finite(Vector3 v)=>Finite(v.x)&&Finite(v.y)&&Finite(v.z);
        private static bool Finite(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
        internal static bool Bounded(Vector3 target,Vector3 landing){
            if(!Finite(target)||!Finite(landing))return false;
            Vector3 delta=landing-target;
            float xz=delta.x*delta.x+delta.z*delta.z;
            return xz>=MinOffset*MinOffset&&xz<=MaxOffset*MaxOffset&&Math.Abs(delta.y)<=MaxHeightDelta;
        }
        internal static bool Occupied(Vector3 landing,Vector3 other){
            Vector3 delta=landing-other;
            return Finite(landing)&&Finite(other)&&delta.x*delta.x+delta.z*delta.z<1.44f&&Math.Abs(delta.y)<2.5f;
        }
        private static void Put(BinaryWriter w,Vector3 v){w.Write(v.x);w.Write(v.y);w.Write(v.z);}
        private static Vector3 Get(BinaryReader r)=>new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
        private static WorldAdminEnvelopeMsg Pack(ushort kind,Action<BinaryWriter> write){
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){write(w);return new WorldAdminEnvelopeMsg{SubType=kind,Payload=m.ToArray()};}
        }
        internal static WorldAdminEnvelopeMsg PackDirective(Directive d)=>Pack(DirectiveSubtype,w=>{
            w.Write(d.Run.ToByteArray());w.Write(d.Operation.ToByteArray());w.Write(d.Token.ToByteArray());
            w.Write(d.WorldEpoch);w.Write(d.OldPoseEpoch);w.Write(d.TargetNetId);Put(w,d.Source);Put(w,d.Target);
        });
        internal static bool ReadDirective(WorldAdminEnvelopeMsg p,out Directive d){
            d=null;if(p?.SubType!=DirectiveSubtype||p.Payload?.Length!=88)return false;
            using(var r=new BinaryReader(new MemoryStream(p.Payload,false))){
                var q=new Directive{Run=new Guid(r.ReadBytes(16)),Operation=new Guid(r.ReadBytes(16)),Token=new Guid(r.ReadBytes(16)),
                    WorldEpoch=r.ReadUInt64(),OldPoseEpoch=r.ReadUInt32(),TargetNetId=r.ReadUInt32(),Source=Get(r),Target=Get(r)};
                if(q.Run==Guid.Empty||q.Operation==Guid.Empty||q.Token==Guid.Empty||q.WorldEpoch==0||q.TargetNetId<=1||
                    !AdminWorkbenchWire.IsOperationForRun(q.Operation,q.Run)||!Finite(q.Source)||!Finite(q.Target)||(q.Source-q.Target).sqrMagnitude>MaxRange*MaxRange)return false;
                d=q;return true;
            }
        }
        internal static WorldAdminEnvelopeMsg Ack(Guid token,bool ok,Vector3 pos)=>Pack(AckSubtype,w=>{w.Write(token.ToByteArray());w.Write((byte)(ok?1:0));Put(w,pos);});
        internal static bool ReadAck(WorldAdminEnvelopeMsg p,out Guid token,out bool ok,out Vector3 pos){
            token=Guid.Empty;ok=false;pos=default;if(p?.SubType!=AckSubtype||p.Payload?.Length!=29)return false;
            using(var r=new BinaryReader(new MemoryStream(p.Payload,false))){
                token=new Guid(r.ReadBytes(16));byte flag=r.ReadByte();pos=Get(r);
                if(token==Guid.Empty||flag>1||!Finite(pos)||flag==0&&pos!=Vector3.zero)return false;
                ok=flag==1;return true;
            }
        }
        internal static WorldAdminEnvelopeMsg Result(Guid token,byte result,uint epoch)=>Pack(ResultSubtype,w=>{w.Write(token.ToByteArray());w.Write(result);w.Write(epoch);});
        internal static bool ReadResult(WorldAdminEnvelopeMsg p,out Guid token,out byte result,out uint epoch){
            token=Guid.Empty;result=0;epoch=0;if(p?.SubType!=ResultSubtype||p.Payload?.Length!=21)return false;
            using(var r=new BinaryReader(new MemoryStream(p.Payload,false))){
                token=new Guid(r.ReadBytes(16));result=r.ReadByte();epoch=r.ReadUInt32();return token!=Guid.Empty&&result<=2;
            }
        }
    }
}
