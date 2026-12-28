using System;
using System.IO;

namespace SailwindCoop.Net
{
    internal readonly struct AdminFreeFlightSupport
    {
        internal readonly Guid Token;
        internal readonly uint Link,Epoch,Sequence;
        internal readonly ushort Boat;
        internal readonly bool Stop;
        internal AdminFreeFlightSupport(Guid token,uint link,uint epoch,uint sequence,ushort boat,bool stop)
        {Token=token;Link=link;Epoch=epoch;Sequence=sequence;Boat=boat;Stop=stop;}
    }
    // Distinct LIVE aliases: older projected clients cannot misinterpret a grant.
    // Support reports attest a grounded ordinary pose by sequence, never a new position.
    internal static class AdminFreeBodyFlightWire
    {
        internal const string Fly="body.live.free",Noclip="body.live.freenoclip";
        internal const ushort SupportSubtype=0x6a96;
        internal static bool IsAction(string action)=>action==Fly||action==Noclip;
        internal static WorldAdminEnvelopeMsg Support(Guid token,uint link,uint epoch,uint sequence,ushort boat,bool stop)
        {
            using(var m=new MemoryStream())using(var w=new BinaryWriter(m))
            {
                w.Write(token.ToByteArray());w.Write(link);w.Write(epoch);w.Write(sequence);w.Write(boat);w.Write((byte)(stop?1:0));
                return new WorldAdminEnvelopeMsg{SubType=SupportSubtype,Payload=m.ToArray()};
            }
        }
        internal static bool TrySupport(WorldAdminEnvelopeMsg msg,out AdminFreeFlightSupport witness)
        {
            witness=default;
            if(msg?.SubType!=SupportSubtype||msg.Payload?.Length!=31)return false;
            using(var r=new BinaryReader(new MemoryStream(msg.Payload,false)))
            {
                var token=new Guid(r.ReadBytes(16));uint link=r.ReadUInt32(),epoch=r.ReadUInt32(),seq=r.ReadUInt32();
                ushort boat=r.ReadUInt16();byte stop=r.ReadByte();
                if(token==Guid.Empty||link==0||seq==0||stop>1||boat>=AdminBodyFlightWire.ProjectionMarker)return false;
                witness=new AdminFreeFlightSupport(token,link,epoch,seq,boat,stop==1);return true;
            }
        }
    }
}
