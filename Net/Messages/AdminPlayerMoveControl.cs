using System;
using System.IO;
using LiteNetLib.Utils;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal static class AdminPlayerMoveControl
    {
        internal const ushort Prepare=0x6ab8, Drain=0x6ab9, Ready=0x6aba, Result=0x6abb, Arrived=0x6abc, Probe=0x6abd;
        internal const byte Rider=1, Producer=2, Ashore=4;
        internal const string Peer="players.move.peer";
        internal static readonly Guid Family=new Guid("a7526242-d90a-4f34-bd6d-066895114002");
        internal sealed class Directive
        {
            internal Guid Token,Vessel;internal ulong World;internal uint Generation,PoseEpoch;internal ushort Boat;
            internal byte Roles;internal Vector3 Local;internal Quaternion Rotation;
        }
        // A real native chart bound to a deck surface is not a loose physics
        // overlay. Its exact observed identity/revision/pose is a separate
        // source-cut witness and never authorizes a dynamic release.
        internal sealed class BoundChart
        {
            internal uint ItemId,Revision;internal int PrefabIndex;
            internal Vector3 LocalPos;internal Quaternion LocalRot;internal float Health,Amount;
        }
        internal static bool IsSubtype(ushort t)=>t>=Prepare&&t<=Probe;
        internal static WorldAdminEnvelopeMsg Hello()=>AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{
            Phase=AdminWorkbenchPhase.Query,RequestId=Guid.NewGuid(),RunId=Family,ActionId=Peer,Payload=Array.Empty<byte>()});
        private static WorldAdminEnvelopeMsg Pack(ushort type,Action<BinaryWriter> payload)
        {
            using var m=new MemoryStream();using(var w=new BinaryWriter(m,System.Text.Encoding.UTF8,true))payload(w);
            return new WorldAdminEnvelopeMsg{SubType=type,Payload=m.ToArray()};
        }
        private static void Put(BinaryWriter w,Vector3 v){w.Write(v.x);w.Write(v.y);w.Write(v.z);}
        private static Vector3 Vec(BinaryReader r)=>new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
        private static void Put(BinaryWriter w,Quaternion v){w.Write(v.x);w.Write(v.y);w.Write(v.z);w.Write(v.w);}
        private static Quaternion Rot(BinaryReader r)=>new Quaternion(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
        private static Guid Id(BinaryReader r)=>new Guid(r.ReadBytes(16));
        internal static WorldAdminEnvelopeMsg Start(Directive d)=>Pack(Prepare,w=>{
            w.Write(d.Token.ToByteArray());w.Write(d.Vessel.ToByteArray());w.Write(d.World);w.Write(d.Generation);
            w.Write(d.PoseEpoch);w.Write(d.Boat);w.Write(d.Roles);Put(w,d.Local);Put(w,d.Rotation);
        });
        internal static bool ReadStart(WorldAdminEnvelopeMsg p,out Directive d)
        {
            d=null;if(p?.SubType!=Prepare||p.Payload?.Length!=79)return false;
            using var r=new BinaryReader(new MemoryStream(p.Payload,false));
            var q=new Directive{Token=Id(r),Vessel=Id(r),World=r.ReadUInt64(),Generation=r.ReadUInt32(),PoseEpoch=r.ReadUInt32(),
                Boat=r.ReadUInt16(),Roles=r.ReadByte(),Local=Vec(r),Rotation=Rot(r)};
            if(q.Token==Guid.Empty||q.Vessel==Guid.Empty||q.World==0||q.Generation==0||q.Boat==0||q.Boat==ushort.MaxValue||
                q.Roles==0||q.Roles>7||(q.Roles&(Rider|Ashore))==(Rider|Ashore)||
                !AdminPlayerTeleportWire.Finite(q.Local)||!AdminDeckTeleportWire.Rotation(q.Rotation))return false;
            d=q;return true;
        }
        internal static WorldAdminEnvelopeMsg QueryDecision(Guid token)=>new WorldAdminEnvelopeMsg{SubType=Probe,Payload=token.ToByteArray()};
        internal static bool ReadProbe(WorldAdminEnvelopeMsg p,out Guid token)
        {token=Guid.Empty;if(p?.SubType!=Probe||p.Payload?.Length!=16)return false;token=new Guid(p.Payload);return token!=Guid.Empty;}
        internal static WorldAdminEnvelopeMsg Drained(Guid token)=>new WorldAdminEnvelopeMsg{SubType=Drain,Payload=token.ToByteArray()};
        internal static bool ReadDrain(WorldAdminEnvelopeMsg p,out Guid token)
        {token=Guid.Empty;if(p?.SubType!=Drain||p.Payload?.Length!=16)return false;token=new Guid(p.Payload);return token!=Guid.Empty;}
        internal static WorldAdminEnvelopeMsg ReadyAt(Guid token,bool ok,Vector3 local,Quaternion rot,VesselHandoverSnapshotMsg snap,BoundChart[] charts=null)
        {
            byte[] data=Array.Empty<byte>();if(snap!=null){var w=new NetDataWriter();snap.Serialize(w);data=w.CopyData();}
            charts=charts??Array.Empty<BoundChart>();
            if(charts.Length>VesselHandoverSnapshotMsg.MaxLiveItems||charts.Length!=0&&snap==null)throw new InvalidDataException("Invalid bound chart witness count.");
            return Pack(Ready,w=>{
                w.Write(token.ToByteArray());w.Write(ok);Put(w,local);Put(w,rot);w.Write(data.Length);w.Write(data);w.Write((ushort)charts.Length);
                foreach(var chart in charts){w.Write(chart.ItemId);w.Write(chart.PrefabIndex);w.Write(chart.Revision);Put(w,chart.LocalPos);Put(w,chart.LocalRot);w.Write(chart.Health);w.Write(chart.Amount);}
            });
        }
        internal static bool ReadReady(WorldAdminEnvelopeMsg p,out Guid token,out bool ok,out Vector3 local,out Quaternion rot,out VesselHandoverSnapshotMsg snap,out BoundChart[] charts)
        {
            token=Guid.Empty;ok=false;local=default;rot=Quaternion.identity;snap=null;charts=Array.Empty<BoundChart>();
            const int chartBytes=48;
            if(p?.SubType!=Ready||p.Payload?.Length<51||p.Payload.Length>BubbleWire.MaxEnvelopeBytes)return false;
            try{
                using var r=new BinaryReader(new MemoryStream(p.Payload,false));
                token=Id(r);byte flag=r.ReadByte();local=Vec(r);rot=Rot(r);int n=r.ReadInt32();
                if(token==Guid.Empty||flag>1||n<0||n>r.BaseStream.Length-r.BaseStream.Position-2||
                    !AdminPlayerTeleportWire.Finite(local)||!AdminDeckTeleportWire.Rotation(rot)||flag==0&&n!=0)return false;
                if(n!=0){var nr=new NetDataReader(r.ReadBytes(n));snap=new VesselHandoverSnapshotMsg();snap.Deserialize(nr);if(!nr.EndOfData)return false;}
                int count=r.ReadUInt16();
                if(count>VesselHandoverSnapshotMsg.MaxLiveItems||count*chartBytes!=r.BaseStream.Length-r.BaseStream.Position||
                    count!=0&&(snap==null||flag==0)||count+(snap?.LiveItems?.Length??0)>VesselHandoverSnapshotMsg.MaxLiveItems)return false;
                charts=count==0?Array.Empty<BoundChart>():new BoundChart[count];
                var witnessed=new System.Collections.Generic.HashSet<uint>();
                for(int i=0;i<count;i++){
                    var row=new BoundChart{ItemId=r.ReadUInt32(),PrefabIndex=r.ReadInt32(),Revision=r.ReadUInt32(),LocalPos=Vec(r),LocalRot=Rot(r),Health=r.ReadSingle(),Amount=r.ReadSingle()};
                    if(row.ItemId==0||row.ItemId>int.MaxValue||!witnessed.Add(row.ItemId)||!DeckChartWire.Native(row.PrefabIndex)||row.Revision==0||
                        !AdminPlayerTeleportWire.Finite(row.LocalPos)||!AdminDeckTeleportWire.Rotation(row.LocalRot)||
                        float.IsNaN(row.Health)||float.IsInfinity(row.Health)||float.IsNaN(row.Amount)||float.IsInfinity(row.Amount))return false;
                    charts[i]=row;
                }
                ok=flag==1;return true;
            }catch(Exception e)when(e is IOException||e is InvalidDataException||e is ArgumentException||e is IndexOutOfRangeException){return false;}
        }
        internal static WorldAdminEnvelopeMsg Decision(Guid token,bool commit,uint generation,uint epoch=0,Vector3 destination=default,Vector3 hullReal=default)=>Pack(Result,w=>{w.Write(token.ToByteArray());w.Write(commit);w.Write(generation);w.Write(epoch);Put(w,destination);Put(w,hullReal);});
        internal static bool ReadDecision(WorldAdminEnvelopeMsg p,out Guid token,out bool commit,out uint generation,out uint epoch,out Vector3 destination,out Vector3 hullReal)
        {
            token=Guid.Empty;commit=false;generation=epoch=0;destination=hullReal=default;if(p?.SubType!=Result||p.Payload?.Length!=49)return false;
            using var r=new BinaryReader(new MemoryStream(p.Payload,false));token=Id(r);byte b=r.ReadByte();generation=r.ReadUInt32();epoch=r.ReadUInt32();destination=Vec(r);hullReal=Vec(r);
            commit=b==1;return token!=Guid.Empty&&b<=1&&AdminPlayerTeleportWire.Finite(destination)&&AdminPlayerTeleportWire.Finite(hullReal)&&(commit?generation>0:generation==0&&epoch==0&&destination==Vector3.zero&&hullReal==Vector3.zero);
        }
        internal static WorldAdminEnvelopeMsg Arrival(Guid token,uint epoch,bool ok,Vector3 local)=>Pack(Arrived,w=>{w.Write(token.ToByteArray());w.Write(epoch);w.Write(ok);Put(w,local);});
        internal static bool ReadArrival(WorldAdminEnvelopeMsg p,out Guid token,out uint epoch,out bool ok,out Vector3 local)
        {
            token=Guid.Empty;epoch=0;ok=false;local=default;if(p?.SubType!=Arrived||p.Payload?.Length!=33)return false;
            using var r=new BinaryReader(new MemoryStream(p.Payload,false));token=Id(r);epoch=r.ReadUInt32();byte b=r.ReadByte();local=Vec(r);
            ok=b==1;return token!=Guid.Empty&&b<=1&&AdminPlayerTeleportWire.Finite(local);
        }
    }
}
