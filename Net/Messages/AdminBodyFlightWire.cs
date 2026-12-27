using System;
using System.IO;
using UnityEngine;

namespace SailwindCoop.Net
{
    // WORLD poses normally carry NoBoat. This reserved WORLD-only marker never reaches
    // normal support/routing/physics. The actor and EVERY receiver must opt in on this link.
    internal static class AdminBodyFlightWire
    {
        internal const ushort ProjectionMarker = 65534, ReturnNotice = 0x6a92, Released = 0x6a93, MarketFence = 0x6a94, ReleaseRequest = 0x6a95;
        internal const int DurationMs = 60000, Radius = 72, Height = 36;
        internal const string Fly = "body.fly", Noclip = "body.noclip", Yield = "body.yield";
        internal const string Peer = "body.presentation", Release = "body.release";
        internal static readonly Guid Family = new Guid("d23476dd-bd8a-4543-a28b-264166620001");
        internal static bool Projected(PlayerStateMsg p) => p.Frame == CoordFrame.World && p.BoatIndex == ProjectionMarker;
        // A legal, private query for every AWB1 server. Older servers refuse it normally.
        // This is a per-link renderer offer, not an admin capability or privilege.
        internal static WorldAdminEnvelopeMsg PeerHello() => Control(Peer, Array.Empty<byte>());
        internal static WorldAdminEnvelopeMsg End(Guid id,uint link,uint normalEpoch)
        {
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
            {w.Write(id.ToByteArray());w.Write(link);w.Write(normalEpoch);return new WorldAdminEnvelopeMsg{SubType=ReleaseRequest,Payload=m.ToArray()};}
        }
        internal static bool IsRelease(byte[] payload,Guid op,uint link,uint epoch)
        {
            if(op==Guid.Empty||payload==null||payload.Length!=24)return false;
            using(var r=new BinaryReader(new MemoryStream(payload,false)))
                return new Guid(r.ReadBytes(16))==op&&r.ReadUInt32()==link&&r.ReadUInt32()==epoch;
        }
        private static WorldAdminEnvelopeMsg Control(string action, byte[] payload) => AdminWorkbenchWire.PackRequest(
            new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Query,RequestId=Guid.NewGuid(),RunId=Family,ActionId=action,Payload=payload});
        internal static byte[] Point(Vector3 v)
        {
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m)){w.Write(v.x);w.Write(v.y);w.Write(v.z);return m.ToArray();}
        }
        internal static bool TryPoint(byte[] b,out Vector3 v)
        {
            v=default;if(b==null || b.Length!=12)return false;
            using(var r=new BinaryReader(new MemoryStream(b,false)))v=new Vector3(r.ReadSingle(),r.ReadSingle(),r.ReadSingle());
            return Finite(v.x)&&Finite(v.y)&&Finite(v.z);
        }
        internal static bool Finite(float n)=>!float.IsNaN(n)&&!float.IsInfinity(n);
        internal static byte[] Grant(Guid id,uint serial,Vector3 anchor,bool noclip)
        {
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
            {w.Write(id.ToByteArray());w.Write(serial);w.Write(Point(anchor));w.Write((byte)(noclip?1:0));return m.ToArray();}
        }
        internal static bool TryGrant(byte[] b,out Guid id,out uint serial,out Vector3 anchor,out bool noclip)
        {
            id=Guid.Empty;serial=0;anchor=default;noclip=false;if(b==null||b.Length!=33)return false;
            using(var r=new BinaryReader(new MemoryStream(b,false)))
            {id=new Guid(r.ReadBytes(16));serial=r.ReadUInt32();if(!TryPoint(r.ReadBytes(12),out anchor))return false;
             byte mode=r.ReadByte();noclip=mode==1;return id!=Guid.Empty&&serial!=0&&mode<=1;}
        }
    }
}
