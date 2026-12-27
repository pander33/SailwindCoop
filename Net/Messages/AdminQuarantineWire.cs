using System;
using System.IO;
using System.Collections.Generic;

namespace SailwindCoop.Net
{
    internal sealed class AdminQuarantineReceiptGate
    {
        internal Guid Operation,Run;
        internal string Action;
        internal AdminQuarantineWire.Target Target;
        internal bool Unresolved {get;private set;}
        internal bool Submit(Guid run,Guid op,string action,AdminQuarantineWire.Target target)
        {
            if(Unresolved||run==Guid.Empty||op==Guid.Empty||target.Id==0||action!=(target.Hidden?AdminQuarantineWire.Restore:AdminQuarantineWire.Hide))return false;
            Operation=op;Run=run;Action=action;Target=target;Unresolved=true;return true;
        }
        internal void Observe(AdminWorkbenchPhase phase,AdminWorkbenchReply reply)
        {
            if(!Unresolved||reply==null||reply.OperationId!=Operation||reply.ActionId!=Action||
                phase!=AdminWorkbenchPhase.Apply&&phase!=AdminWorkbenchPhase.Status||
                phase==AdminWorkbenchPhase.Apply&&reply.RunId!=Run)return;
            if(reply.Code==AdminWorkbenchCode.Applied&&AdminQuarantineWire.ReadTarget(reply.Payload,out var t)&&
                t.Id==Target.Id&&t.Revision==Target.Revision+1&&t.Life==Target.Life+1&&t.Hidden!=Target.Hidden)Unresolved=false;
            // Unknown, transport errors or conflicting durable identities do NOT permit resubmission.
        }
        internal void DismissAfterInspection(uint id){if(Unresolved&&id==Target.Id)Unresolved=false;}
    }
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
