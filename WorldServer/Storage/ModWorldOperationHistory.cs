using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    // The ordinary receipt cache evicts by age/count. A previously paid mod effect must never become
    // payable again merely because of eviction. Keep immutable terminal results in bounded checkpoint buckets.
    internal static class ModWorldOperationHistory
    {
        private const int BucketBytes = 256 * 1024;
        private static string Key(Guid id) => "mod_ops_v1_" + id.ToByteArray()[0].ToString("x2", System.Globalization.CultureInfo.InvariantCulture);
        internal static ModWorldOperationWire.Reply Find(WorldDatabase db, Guid actor, uint mod, Guid id, byte[] hash)
        {
            if (!db.Sidecars.TryGetValue(Key(id), out byte[] bucket)) return null;
            if (bucket == null || bucket.Length > BucketBytes) throw new InvalidDataException("Invalid mod operation history.");
            using (var stream = new MemoryStream(bucket,false))
            using (var r = new BinaryReader(stream))
            {
                while (stream.Position < stream.Length)
                {
                    if (stream.Length - stream.Position < 69) throw new InvalidDataException("Truncated mod operation history.");
                    Guid who = new Guid(r.ReadBytes(16)); uint m = r.ReadUInt32(); Guid key = new Guid(r.ReadBytes(16));
                    byte[] identity = r.ReadBytes(32); int count = r.ReadByte();
                    if (count > ModWorldOperationWire.Limit || count * 4 > stream.Length-stream.Position)
                        throw new InvalidDataException("Invalid mod operation receipt.");
                    if (who != actor || m != mod || key != id) { stream.Position += count * 4; continue; }
                    if (hash != null && !hash.SequenceEqual(identity))
                        return new ModWorldOperationWire.Reply {Id = id, Status = OperationReceiptStatus.Conflict, Error = "This request ID was used for different terms."};
                    var ids = new uint[count]; for(int i=0;i<ids.Length;++i) ids[i]=r.ReadUInt32();
                    return new ModWorldOperationWire.Reply {Id = id, Status = OperationReceiptStatus.Applied, Created = ids};
                }
            }
            return null;
        }
        internal static bool HasRoom(WorldDatabase db, Guid id, int outputs)
        {
            if(!db.Sidecars.TryGetValue(Key(id), out byte[] old)) return CheckpointWriter.HasSidecarRoom(db, 1);
            return old != null && old.Length + 69 + outputs * 4 <= BucketBytes;
        }
        internal static void Record(WorldDatabase db, Guid actor, uint mod, Guid id, byte[] hash, uint[] created)
        {
            if (hash.Length != 32 || !HasRoom(db,id,created.Length) || Find(db,actor,mod,id,null) != null)
                throw new InvalidDataException("Invalid duplicate or full mod operation history.");
            string key = Key(id);
            db.Sidecars.TryGetValue(key,out byte[] prior);
            using (var stream = new MemoryStream((prior?.Length ?? 0) + 69 + created.Length*4))
            using (var w = new BinaryWriter(stream))
            {
                if (prior!=null) w.Write(prior);
                w.Write(actor.ToByteArray()); w.Write(mod); w.Write(id.ToByteArray()); w.Write(hash); w.Write((byte)created.Length);
                foreach(uint item in created) w.Write(item);
                db.Sidecars[key]=stream.ToArray();
            }
        }
    }
}
