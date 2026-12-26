using System;
using System.IO;
using System.Text;

namespace SailwindCoop.Net
{
    internal sealed class AdminNativeVesselSpawn
    {
        internal int PrefabIndex,TemplateSceneIndex,PortIndex;
        internal Guid CrewId,OwnerId;
        internal string GameBuild="",AssemblyHash="";
    }
    internal static class AdminNativeVesselSpawnWire
    {
        internal static readonly int[] NativeHullIds={10,20,30,40,50,70,80,90};
        internal static byte[] Encode(AdminNativeVesselSpawn d)
        {
            if(d.GameBuild==null || d.GameBuild.Length>16 || d.AssemblyHash==null || d.AssemblyHash.Length>64)
                throw new InvalidDataException("Invalid template witness.");
            using(var s=new MemoryStream())
            using(var w=new BinaryWriter(s,Encoding.ASCII))
            {
                w.Write((byte)1);w.Write(d.PrefabIndex);w.Write(d.TemplateSceneIndex);w.Write(d.PortIndex);
                w.Write(d.CrewId.ToByteArray());w.Write(d.OwnerId.ToByteArray());w.Write(d.GameBuild);w.Write(d.AssemblyHash);
                return s.ToArray();
            }
        }
        internal static AdminNativeVesselSpawn Decode(byte[] b)
        {
            if(b==null || b.Length<47 || b.Length>130)throw new InvalidDataException("Invalid spawn payload.");
            using(var s=new MemoryStream(b,false))
            using(var r=new BinaryReader(s,Encoding.ASCII))
            {
                try
                {
                    if(r.ReadByte()!=1)throw new InvalidDataException("Unknown spawn version.");
                    var result=new AdminNativeVesselSpawn{PrefabIndex=r.ReadInt32(),TemplateSceneIndex=r.ReadInt32(),PortIndex=r.ReadInt32(),
                        CrewId=new Guid(r.ReadBytes(16)),OwnerId=new Guid(r.ReadBytes(16)),GameBuild=r.ReadString(),AssemblyHash=r.ReadString()};
                    if(result.GameBuild.Length>16 || result.AssemblyHash.Length>64 || s.Position!=s.Length)
                        throw new InvalidDataException("Invalid spawn witness.");
                    return result;
                }
                catch(Exception e) when(e is EndOfStreamException || e is FormatException || e is ArgumentException)
                {throw new InvalidDataException("Malformed spawn payload.",e);}
            }
        }
    }
}
