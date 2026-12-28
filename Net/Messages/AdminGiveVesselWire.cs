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
        internal static WorldAdminEnvelopeMsg Witness(string assemblyHash,byte mask,Guid requestId=default(Guid))
        {
            byte[] hash=string.Equals(assemblyHash,SailwindBuildProfile.Assembly107,StringComparison.OrdinalIgnoreCase)?
                Encoding.ASCII.GetBytes(SailwindBuildProfile.Assembly107):new byte[64];
            var payload=new byte[66];payload[0]=Version;payload[1]=mask;Buffer.BlockCopy(hash,0,payload,2,64);
            return AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,
                RunId=WitnessFamily,ActionId=WitnessAction,RequestId=requestId==Guid.Empty?Guid.NewGuid():requestId,Payload=payload});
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
        internal static WorldAdminEnvelopeMsg WitnessAck(Guid requestId,bool accepted,byte mask)
            =>AdminWorkbenchWire.PackReply(new AdminWorkbenchReply(accepted?AdminWorkbenchCode.Ok:AdminWorkbenchCode.Invalid,
                payload:new[]{accepted?mask:(byte)0}){RequestId=requestId,RunId=WitnessFamily,ActionId=WitnessAction});
        internal static bool IsWitnessAck(AdminWorkbenchReply reply)=>reply!=null&&
            reply.RunId==WitnessFamily&&reply.ActionId==WitnessAction;
        internal static bool MatchesWitnessAck(AdminWorkbenchReply reply,Guid requestId,byte mask)=>IsWitnessAck(reply)&&
            requestId!=Guid.Empty&&reply.RequestId==requestId&&reply.OperationId==Guid.Empty&&reply.PreviewId==Guid.Empty&&
            reply.Role==AdminWorkbenchRole.None&&reply.Actions.Length==0&&!reply.IsLab&&reply.Message.Length==0&&reply.Payload.Length==1&&
            (reply.Code==AdminWorkbenchCode.Ok&&reply.Payload[0]==mask||reply.Code==AdminWorkbenchCode.Invalid&&reply.Payload[0]==0);
        internal static byte HullMask(int prefab)
        {
            int bit=Array.IndexOf(AdminNativeVesselSpawnWire.NativeHullIds,prefab);
            return bit<0?(byte)0:(byte)(1<<bit);
        }
    }
    // Per joined connection, at most eight attempts with backoff. Once a native
    // survey succeeds the byte-identical result is reused; no active-frame scans.
    internal sealed class AdminGiveVesselWitnessRetry
    {
        private const int MaxAttempts=8;
        private long _ticket=long.MinValue;
        private float _next;
        private int _attempts;
        private bool _acknowledged;
        private Guid _request;
        private byte _mask;
        internal WorldAdminEnvelopeMsg Packet {get;private set;}
        internal void Reset()
        {
            _ticket=long.MinValue;_next=0;_attempts=0;_acknowledged=false;
            _request=Guid.Empty;_mask=0;Packet=null;
        }
        internal bool TakeAttempt(long ticket,float now)
        {
            if(_ticket!=ticket){Reset();_ticket=ticket;}
            if(_acknowledged||_attempts>=MaxAttempts||now<_next)return false;
            _next=now+Math.Min(30,1<<_attempts++);return true;
        }
        internal void Observe(string hash,byte mask)
        {
            if(Packet!=null)return;
            _request=Guid.NewGuid();_mask=mask;Packet=AdminGiveVesselWire.Witness(hash,mask,_request);
        }
        internal bool Receive(long ticket,AdminWorkbenchReply reply)
        {
            if(!AdminGiveVesselWire.IsWitnessAck(reply))return false;
            if(_ticket==ticket&&AdminGiveVesselWire.MatchesWitnessAck(reply,_request,_mask))
            {
                _acknowledged=true;Packet=null;
            }
            return true;
        }
    }
}

