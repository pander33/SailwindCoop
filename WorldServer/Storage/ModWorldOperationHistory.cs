using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

namespace SailwindCoop.WorldServer
{
    // The usual receipt cache evicts by age/count. A paid effect (or a refused purchase) must not
    // become payable because of eviction. Bounded checkpoint buckets never evict existing outcomes.
    internal static class ModWorldOperationHistory
    {
        private const int BucketBytes = 256 * 1024, MaxResultBytes = 600;
        private const string Prefix = "mod_ops_v1_";
        internal static bool IsReserved(string key) => key != null && (key.StartsWith(Prefix,StringComparison.OrdinalIgnoreCase) ||
            string.Equals(key,DurableWorldLayout.FeatureSidecar,StringComparison.OrdinalIgnoreCase));
        private static string Key(Guid id) => Prefix + id.ToByteArray()[0].ToString("x2", System.Globalization.CultureInfo.InvariantCulture);
        internal static Wire.Reply Find(WorldDatabase db,Guid actor,uint mod,Guid id,byte[] hash)
        {
            if (!db.Sidecars.TryGetValue(Key(id),out byte[] b)) return null;
            if (b==null || b.Length>BucketBytes) throw new InvalidDataException("Invalid mod operation history.");
            using (var stream=new MemoryStream(b,false))
            using (var r=new BinaryReader(stream))
            {
                while(stream.Position<stream.Length)
                {
                    if(stream.Length-stream.Position<70)throw new InvalidDataException("Truncated mod operation history.");
                    Guid who=new Guid(r.ReadBytes(16)); uint m=r.ReadUInt32(); Guid key=new Guid(r.ReadBytes(16));
                    byte[] identity=r.ReadBytes(32); int size=r.ReadUInt16();
                    if(size<21 || size>MaxResultBytes || size>stream.Length-stream.Position)throw new InvalidDataException("Invalid mod receipt length.");
                    if(who!=actor || m!=mod || key!=id){stream.Position+=size;continue;}
                    if(hash!=null && !hash.SequenceEqual(identity))
                        return new Wire.Reply{Id=id,Status=OperationReceiptStatus.Conflict,Error="This request ID was used for different terms."};
                    if(!Wire.TryRead(r.ReadBytes(size),out Wire.Reply reply) || reply.Attempt!=Guid.Empty || reply.Id!=id || !reply.Durable || !reply.Intent.SequenceEqual(identity) || !Terminal(reply.Status))
                        throw new InvalidDataException("Invalid terminal mod operation receipt.");
                    return reply;
                }
            }
            return null;
        }
        internal static bool Terminal(OperationReceiptStatus s) => s==OperationReceiptStatus.Applied ||
            s==OperationReceiptStatus.Rejected || s==OperationReceiptStatus.Conflict;
        // Reserve the largest possible terminal outcome, not just the successful reply.
        internal static bool HasRoom(WorldDatabase db,Guid id)
        {
            if (!db.Sidecars.TryGetValue(Key(id),out byte[] old)) return CheckpointWriter.HasSidecarRoom(db,
                db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?1:2);
            return old!=null && old.Length+70+MaxResultBytes<=BucketBytes;
        }
        internal static void Record(WorldDatabase db,Guid actor,uint mod,byte[] hash,Wire.Reply result)
        {
            byte[] outcome=Wire.Encode(result);Guid id=result.Id;
            if(!result.Durable || !Terminal(result.Status) || hash.Length!=32 || !result.Intent.SequenceEqual(hash) || !HasRoom(db,id) || Find(db,actor,mod,id,null)!=null)
                throw new InvalidDataException("Invalid duplicate or full mod operation history.");
            string key=Key(id);db.Sidecars.TryGetValue(key,out byte[] prior);
            using(var stream=new MemoryStream((prior?.Length??0)+70+outcome.Length))
            using(var w=new BinaryWriter(stream))
            {
                if(prior!=null) w.Write(prior);
                w.Write(actor.ToByteArray());w.Write(mod);w.Write(id.ToByteArray());w.Write(hash);
                w.Write((ushort)outcome.Length);w.Write(outcome);db.Sidecars[key]=stream.ToArray();
            }
        }
    }
}
