using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ModStateStore
    {
        internal bool HasOpaqueQuarantineRefs
        {
            get {lock(SyncRoot)return _entries.Values.Any(e=>!e.Deleted);}
        }
        internal bool HasItemEntry(uint itemId)
        {
            lock(SyncRoot)return _entries.Values.Any(e=>!e.Deleted&&e.Key.Scope==ModStateScope.Item&&e.Key.EntityUInt==itemId);
        }
        // Only accept the existing SMA1 layout when it contains no opaque values.
        // Per-mod revision counters and parked vessel hour counters cannot reference items.
        internal static bool QuarantineSafeSidecar(byte[] bytes)
        {
            if(bytes==null||bytes.Length<22||bytes.Length>1024*1024)return false;
            using var r=new BinaryReader(new MemoryStream(bytes,false));
            if(r.ReadUInt32()!=MagicSma1||r.ReadUInt16()!=FormatVersion)return false;
            int waters=r.ReadInt32();if(waters<0||waters>MaxEntriesTotal)return false;
            long parkedOffset=r.BaseStream.Position+waters*8L;
            if(parkedOffset>bytes.Length-12)return false;
            r.BaseStream.Position=parkedOffset;int parked=r.ReadInt32();
            if(parked<0||r.BaseStream.Position+parked*24L!=bytes.Length-8)return false;
            r.BaseStream.Position=bytes.Length-8;
            if(r.ReadInt32()!=0)return false;
            var body=new byte[bytes.Length-8];Buffer.BlockCopy(bytes,4,body,0,body.Length);
            return r.ReadUInt32()==Crc32.Compute(body);
        }
    }
}
