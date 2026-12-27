using System;
using System.IO;
using System.Collections.Generic;

namespace SailwindCoop.Net
{
    internal static class AdminQuarantineWire
    {
        internal const string Inspect="item.vault.inspect", Hide="item.vault.hide", Restore="item.vault.restore";
        // Closed server->client lifecycle update. Never an admin command: the client
        // does not submit a delete packet, a replacement prefab or a pose.
        internal const ushort ProjectionSubtype=0x6a9c;
        internal readonly struct Target
        {
            internal readonly uint Id, Revision, Life;
            internal readonly bool Hidden;
            internal Target(uint id,uint revision,uint life,bool hidden){Id=id;Revision=revision;Life=life;Hidden=hidden;}
        }
        internal static byte[] TargetBytes(Target t)
        {
            using var ms=new MemoryStream();using var w=new BinaryWriter(ms);
            w.Write((byte)1);w.Write(t.Id);w.Write(t.Revision);w.Write(t.Life);w.Write((byte)(t.Hidden?1:0));return ms.ToArray();
        }
        internal static bool ReadTarget(byte[] raw,out Target target)
        {
            target=default;if(raw==null||raw.Length!=14||raw[0]!=1||raw[13]>1)return false;
            using var r=new BinaryReader(new MemoryStream(raw,false));r.ReadByte();
            target=new Target(r.ReadUInt32(),r.ReadUInt32(),r.ReadUInt32(),r.ReadByte()!=0);
            return target.Id<=int.MaxValue;
        }
        internal static WorldAdminEnvelopeMsg Project(uint id,uint floor,bool hidden)
            =>new WorldAdminEnvelopeMsg{SubType=ProjectionSubtype,Payload=TargetBytes(new Target(id,floor,0,hidden))};
        internal static bool ReadProjection(WorldAdminEnvelopeMsg m,out Target target)
        {
            target=default;return m!=null&&m.SubType==ProjectionSubtype&&ReadTarget(m.Payload,out target)&&
                target.Id!=0&&target.Revision>1&&target.Life==0;
        }
    }
}
