using System;
using System.IO;
using System.Linq;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal static class AdminObjectEditWire
    {
        internal const string Inspect="objects.editor.target", Move="objects.edit.pose", Duplicate="objects.duplicate", Surface="objects.edit.surface";
        internal const int PoseBytes=AdminTargetRef.EncodedLength+29;
        internal readonly struct Pose
        {
            internal readonly AdminTargetRef Target;
            internal readonly Vector3 Position;
            internal readonly Quaternion Rotation;
            internal readonly bool Hidden;
            internal Pose(AdminTargetRef target,Vector3 position,Quaternion rotation,bool hidden)
            {Target=target;Position=position;Rotation=rotation;Hidden=hidden;}
        }
        internal static byte[] Encode(Pose p)
        {
            using var ms=new MemoryStream();using var w=new BinaryWriter(ms);
            w.Write(p.Target.Encode());w.Write(p.Position.x);w.Write(p.Position.y);w.Write(p.Position.z);
            w.Write(p.Rotation.x);w.Write(p.Rotation.y);w.Write(p.Rotation.z);w.Write(p.Rotation.w);w.Write((byte)(p.Hidden?1:0));
            return ms.ToArray();
        }
        internal static bool Read(byte[] data,out Pose pose)
        {
            pose=default;if(data==null||data.Length!=PoseBytes)return false;
            using var r=new BinaryReader(new MemoryStream(data,false));
            if(!AdminTargetRef.TryRead(r.ReadBytes(AdminTargetRef.EncodedLength),out var t)||t.Kind!=AdminTargetKind.Item)return false;
            var p=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            var q=new Quaternion(r.ReadSingle(),r.ReadSingle(),r.ReadSingle(),r.ReadSingle());var hidden=r.ReadByte();
            bool F(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
            if(hidden>1||!F(p.x)||!F(p.y)||!F(p.z)||!F(q.x)||!F(q.y)||!F(q.z)||!F(q.w)||Math.Abs(q.x*q.x+q.y*q.y+q.z*q.z+q.w*q.w-1f)>.02f)return false;
            pose=new Pose(t,p,q,hidden==1);return true;
        }
        internal const int ChallengeBytes=PoseBytes+48, ProofBytes=ChallengeBytes+25;
        internal readonly struct Challenge
        {
            internal readonly Pose Pose;
            internal readonly Guid Run,Operation,Nonce;
            internal Challenge(Pose pose,Guid run,Guid op,Guid nonce){Pose=pose;Run=run;Operation=op;Nonce=nonce;}
        }
        internal readonly struct SurfaceProof
        {
            internal readonly Challenge Challenge;
            internal readonly byte Support;
            internal readonly Vector3 Hit,Normal;
            internal SurfaceProof(Challenge challenge,byte support,Vector3 hit,Vector3 normal){Challenge=challenge;Support=support;Hit=hit;Normal=normal;}
        }
        internal static byte[] EncodeChallenge(Challenge c)
        {
            using var ms=new MemoryStream();using var w=new BinaryWriter(ms);
            w.Write(Encode(c.Pose));w.Write(c.Run.ToByteArray());w.Write(c.Operation.ToByteArray());w.Write(c.Nonce.ToByteArray());return ms.ToArray();
        }
        internal static bool ReadChallenge(byte[] bytes,out Challenge c)
        {
            c=default;if(bytes==null||bytes.Length!=ChallengeBytes)return false;
            using var r=new BinaryReader(new MemoryStream(bytes,false));if(!Read(r.ReadBytes(PoseBytes),out var pose)||!pose.Hidden)return false;
            var run=new Guid(r.ReadBytes(16));var op=new Guid(r.ReadBytes(16));var nonce=new Guid(r.ReadBytes(16));
            if(nonce==Guid.Empty||!AdminWorkbenchWire.IsOperationForRun(op,run))return false;
            c=new Challenge(pose,run,op,nonce);return true;
        }
        internal static byte[] EncodeProof(SurfaceProof p)
        {
            using var ms=new MemoryStream();using var w=new BinaryWriter(ms);
            w.Write(EncodeChallenge(p.Challenge));w.Write(p.Support);w.Write(p.Hit.x);w.Write(p.Hit.y);w.Write(p.Hit.z);
            w.Write(p.Normal.x);w.Write(p.Normal.y);w.Write(p.Normal.z);return ms.ToArray();
        }
        internal static bool ReadProof(byte[] bytes,out SurfaceProof p)
        {
            p=default;if(bytes==null||bytes.Length!=ProofBytes)return false;
            using var r=new BinaryReader(new MemoryStream(bytes,false));if(!ReadChallenge(r.ReadBytes(ChallengeBytes),out var c))return false;
            byte support=r.ReadByte();var hit=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());var normal=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            bool F(float v)=>!float.IsNaN(v)&&!float.IsInfinity(v);
            if((support!=1&&support!=2)||!F(hit.x)||!F(hit.y)||!F(hit.z)||!F(normal.x)||!F(normal.y)||!F(normal.z)||Math.Abs(normal.sqrMagnitude-1f)>.03f)return false;
            p=new SurfaceProof(c,support,hit,normal);return true;
        }
        internal static byte[] EncodeDuplicatePreview(AdminTargetRef target,byte[] spawn)
        {
            using var ms=new MemoryStream();using var w=new BinaryWriter(ms);w.Write(target.Encode());w.Write(spawn);return ms.ToArray();
        }
        internal static bool ReadDuplicatePreview(byte[] data,out AdminTargetRef target,out AdminSpawnPreview spawn)
        {
            target=default;spawn=null;if(data==null||data.Length<=AdminTargetRef.EncodedLength||data.Length>AdminWorkbenchWire.MaxPayloadBytes)return false;
            using var r=new BinaryReader(new MemoryStream(data,false));
            return AdminTargetRef.TryRead(r.ReadBytes(AdminTargetRef.EncodedLength),out target)&&target.Kind==AdminTargetKind.Item&&
                AdminSpawnWire.TryReadPreview(r.ReadBytes(data.Length-AdminTargetRef.EncodedLength),out spawn)&&spawn.Positions.Length==1&&
                spawn.Owner==AdminSpawnOwner.Personal&&spawn.VesselId==target.VesselId&&spawn.Generation==target.Generation&&
                spawn.Key==(target.PrefabIndex==166?"vanilla:oakum":"vanilla:chart-"+target.PrefabIndex);
        }
        internal static bool MatchesMovePreview(byte[] payload,byte[] intent,Guid run,Guid op,out Challenge c)
            =>ReadChallenge(payload,out c)&&c.Run==run&&c.Operation==op&&intent!=null&&Encode(c.Pose).SequenceEqual(intent);
        internal static bool MatchesDuplicatePreview(byte[] payload,byte[] intent,out AdminSpawnPreview spawn)
            =>ReadDuplicatePreview(payload,out var target,out spawn)&&intent!=null&&target.Encode().SequenceEqual(intent);
        internal static bool MatchesMoveInspection(AdminTargetRef original,Pose observed)
        {
            var t=observed.Target;
            return original.IsValid&&t.IsValid&&original.WorldId==t.WorldId&&original.WorldEpoch==t.WorldEpoch&&
                original.Kind==AdminTargetKind.Item&&t.Kind==AdminTargetKind.Item&&original.NumericId==t.NumericId&&
                original.PrefabIndex==t.PrefabIndex&&t.Revision>=original.Revision&&t.LifecycleRevision>=original.LifecycleRevision;
        }
    }
}
