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
            byte[] actorBytes = actor.ToByteArray(), idBytes = id.ToByteArray();
            // The v1 header is actor(16), mod(4), id(16), intent(32), size(2), little endian.
            for (int offset = 0; offset < b.Length;)
            {
                if (b.Length - offset < HeaderBytes) throw new InvalidDataException("Truncated mod operation history.");
                int payload = offset + HeaderBytes;
                int size = b[payload - 2] | b[payload - 1] << 8;
                if (size < 21 || size > MaxResultBytes || size > b.Length - payload)
                    throw new InvalidDataException("Invalid mod receipt length.");
                uint storedMod = (uint)(b[offset + 16] | b[offset + 17] << 8 | b[offset + 18] << 16 | b[offset + 19] << 24);
                if (storedMod == mod && Matches(b, offset, actorBytes) && Matches(b, offset + 20, idBytes))
                {
                    if (hash != null && (hash.Length != 32 || !Matches(b, offset + 36, hash)))
                        return new Wire.Reply { Id = id, Status = OperationReceiptStatus.Conflict, Error = Wire.KeyConflictError };
                    var outcome = new byte[size];
                    Buffer.BlockCopy(b, payload, outcome, 0, size);
                    if (!Wire.TryRead(outcome, out Wire.Reply reply) || reply.Attempt != Guid.Empty || reply.Id != id ||
                        !reply.Durable || reply.Intent.Length != 32 || !Matches(b, offset + 36, reply.Intent) || !Terminal(reply.Status))
                        throw new InvalidDataException("Invalid terminal mod operation receipt.");
                    return reply;
                }
                offset = payload + size;
            }
            return null;
        }

        private const int HeaderBytes = 70;

        private static bool Matches(byte[] source, int offset, byte[] value)
        {
            for (int i = 0; i < value.Length; i++)
                if (source[offset + i] != value[i]) return false;
            return true;
        }

        internal static bool Terminal(OperationReceiptStatus s) => s==OperationReceiptStatus.Applied ||
            s==OperationReceiptStatus.Rejected || s==OperationReceiptStatus.Conflict;
        // Reserve the largest possible terminal outcome, not just the successful reply.
        internal static bool HasRoom(WorldDatabase db,Guid id)
        {
            if (!db.Sidecars.TryGetValue(Key(id),out byte[] old)) return CheckpointWriter.HasSidecarRoom(db,
                db.Sidecars.ContainsKey(DurableWorldLayout.FeatureSidecar)?1:2);
            return old!=null && old.Length+HeaderBytes+MaxResultBytes<=BucketBytes;
        }
        internal static void Record(WorldDatabase db,Guid actor,uint mod,byte[] hash,Wire.Reply result)
        {
            byte[] outcome=Wire.Encode(result);Guid id=result.Id;
            if(!result.Durable || !Terminal(result.Status) || hash.Length!=32 || !result.Intent.SequenceEqual(hash) || !HasRoom(db,id) || Find(db,actor,mod,id,null)!=null)
                throw new InvalidDataException("Invalid duplicate or full mod operation history.");
            string key=Key(id);db.Sidecars.TryGetValue(key,out byte[] prior);
            var segment = new byte[(prior?.Length ?? 0) + HeaderBytes + outcome.Length];
            using(var stream=new MemoryStream(segment, writable: true))
            using(var w=new BinaryWriter(stream))
            {
                if(prior!=null) w.Write(prior);
                w.Write(actor.ToByteArray());w.Write(mod);w.Write(id.ToByteArray());w.Write(hash);
                w.Write((ushort)outcome.Length);w.Write(outcome);
            }
            db.Sidecars[key] = segment;
        }
    }
}
