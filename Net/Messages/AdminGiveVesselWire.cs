using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace SailwindCoop.Net
{
    internal sealed class AdminGiveVesselEntry
    {
        internal int PrefabIndex;
        internal string Label="", Provider="", BlockedReason="";
        internal bool CanGive => BlockedReason.Length==0;
    }

    internal sealed class AdminGiveVesselTarget
    {
        internal Guid PlayerId, CrewId;
        internal int PrefabIndex, PortIndex;
    }

    // One bounded stock catalog and exact selected-recipient intent; no client-supplied pose,
    // hash or template identifier can authorize the mutation.
    internal static class AdminGiveVesselWire
    {
        internal const string CatalogAction = "vessels.give.catalog", GiveAction = "players.gift.boat";
        internal const string WitnessAction = "vessels.give.witness";
        internal static readonly Guid WitnessFamily = new Guid("e68f5740-e615-4e15-8fde-9641e1ea66fc");
        private const byte Version = 1;
        private static readonly UTF8Encoding Utf8 = new UTF8Encoding(false,true);
        internal static byte[] EncodeTarget(Guid playerId,Guid crewId,int prefabIndex,int portIndex)
        {
            if(playerId==Guid.Empty||crewId==Guid.Empty||prefabIndex<1||prefabIndex>ushort.MaxValue||portIndex<0)
                throw new InvalidDataException("Invalid gift target.");
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
            {
                w.Write(Version);w.Write(playerId.ToByteArray());w.Write(crewId.ToByteArray());
                w.Write(prefabIndex);w.Write(portIndex);return m.ToArray();
            }
        }
        internal static AdminGiveVesselTarget ReadTarget(byte[] data)
        {
            if(data?.Length!=41)throw new InvalidDataException("Invalid gift target.");
            using(var r=new BinaryReader(new MemoryStream(data,false)))
            {
                if(r.ReadByte()!=Version)throw new InvalidDataException("Unknown gift version.");
                var result=new AdminGiveVesselTarget{PlayerId=new Guid(r.ReadBytes(16)),CrewId=new Guid(r.ReadBytes(16)),
                    PrefabIndex=r.ReadInt32(),PortIndex=r.ReadInt32()};
                EncodeTarget(result.PlayerId,result.CrewId,result.PrefabIndex,result.PortIndex);
                return result;
            }
        }
        internal static byte[] WriteCatalog(AdminGiveVesselEntry[] entries)
        {
            if(entries==null||entries.Length>AdminNativeVesselSpawnWire.NativeHullIds.Length||
                entries.Select(x=>x?.PrefabIndex).Distinct().Count()!=entries.Length)
                throw new InvalidDataException("Invalid hull catalog.");
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m,Utf8))
            {
                w.Write(Version);w.Write((byte)entries.Length);
                foreach(var e in entries)
                {
                    if(e==null||!AdminNativeVesselSpawnWire.NativeHullIds.Contains(e.PrefabIndex))
                        throw new InvalidDataException("Invalid stock hull.");
                    w.Write(e.PrefabIndex);WriteText(w,e.Label);WriteText(w,e.Provider);WriteText(w,e.BlockedReason);
                }
                return m.ToArray();
            }
        }
        internal static AdminGiveVesselEntry[] ReadCatalog(byte[] data)
        {
            if(data==null||data.Length<2||data.Length>8192)throw new InvalidDataException("Invalid hull catalog.");
            try
            {
                using(var m=new MemoryStream(data,false))using(var r=new BinaryReader(m,Utf8))
                {
                    if(r.ReadByte()!=Version)throw new InvalidDataException("Unknown catalog version.");
                    int n=r.ReadByte();
                    if(n>AdminNativeVesselSpawnWire.NativeHullIds.Length)throw new InvalidDataException("Invalid catalog count.");
                    var result=new AdminGiveVesselEntry[n];var seen=new HashSet<int>();
                    for(int i=0;i<n;i++)
                    {
                        var e=new AdminGiveVesselEntry {PrefabIndex=r.ReadInt32(),Label=ReadText(r),Provider=ReadText(r),BlockedReason=ReadText(r)};
                        if(!AdminNativeVesselSpawnWire.NativeHullIds.Contains(e.PrefabIndex)||!seen.Add(e.PrefabIndex))
                            throw new InvalidDataException("Invalid stock hull.");
                        result[i]=e;
                    }
                    if(m.Position!=m.Length)throw new InvalidDataException("Trailing hull catalog bytes.");
                    return result;
                }
            }
            catch(Exception e) when(e is IOException||e is ArgumentException)
            {throw new InvalidDataException("Malformed hull catalog.",e);}
        }
        private static void WriteText(BinaryWriter w,string s)
        {
            byte[] data=Utf8.GetBytes(s??"");if(data.Length>256)throw new InvalidDataException("Catalog text too long.");
            w.Write((ushort)data.Length);w.Write(data);
        }
        private static string ReadText(BinaryReader r)
        {
            int n=r.ReadUInt16();if(n>256)throw new InvalidDataException("Catalog text too long.");
            byte[] b=r.ReadBytes(n);if(b.Length!=n)throw new EndOfStreamException();return Utf8.GetString(b);
        }

        // Report only hulls actually resolved in the live native registry. This is a
        // per-authenticated-link compatibility witness, never an admin permission grant.
        internal static WorldAdminEnvelopeMsg Witness(string assemblyHash,byte mask)
        {
            byte[] hash=string.Equals(assemblyHash,SailwindBuildProfile.Assembly107,StringComparison.OrdinalIgnoreCase)?
                Encoding.ASCII.GetBytes(SailwindBuildProfile.Assembly107):new byte[64];
            var payload=new byte[66];payload[0]=Version;payload[1]=mask;Buffer.BlockCopy(hash,0,payload,2,64);
            return AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,
                RunId=WitnessFamily,ActionId=WitnessAction,RequestId=Guid.NewGuid(),Payload=payload});
        }
        internal static bool TryReadWitness(AdminWorkbenchRequest req,out byte mask)
        {
            mask=0;
            if(req==null||req.Phase!=AdminWorkbenchPhase.Query||req.RunId!=WitnessFamily||req.ActionId!=WitnessAction||
                req.Payload?.Length!=66||req.Payload[0]!=Version)return false;
            if(!string.Equals(Encoding.ASCII.GetString(req.Payload,2,64),SailwindBuildProfile.Assembly107,StringComparison.Ordinal))
                return false;
            mask=req.Payload[1];return true;
        }
        internal static byte HullMask(int prefab)
        {
            int bit=Array.IndexOf(AdminNativeVesselSpawnWire.NativeHullIds,prefab);
            return bit<0?(byte)0:(byte)(1<<bit);
        }
    }
}

