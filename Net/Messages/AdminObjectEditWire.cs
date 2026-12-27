using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.Net
{
    internal static class AdminObjectEditWire
    {
        internal const string Inspect="objects.editor.target", Move="objects.edit.pose", Duplicate="objects.duplicate";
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
    }
}
