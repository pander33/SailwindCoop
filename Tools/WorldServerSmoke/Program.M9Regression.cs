using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Collections;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static void TestM9Grid()
    {
        var grid = new SpatialGrid();
        for (int i = 0; i < 1000; i++)
        {
            grid.Clear();
            grid.Add(0, -0.5f, 2000 * i);
            grid.Add(1, 0.5f, 2000 * i);
            grid.Add(2, 0.6f, 2000 * i);
            grid.Add(3, 5000, 2000 * i);
            int pairs = 0, count = 0;
            grid.ForEachNeighborCandidatePair((a, b) =>
            {
                Assert(a < b && b < 3, "stale or distant grid pair");
                count++;
                pairs |= 1 << (4 * a + b);
            });
            Assert(count == 3 && pairs == ((1 << 1) | (1 << 2) | (1 << 6)), "incorrect grid pairs across zero");
        }
        var cells = (IDictionary)typeof(SpatialGrid).GetField("_cells", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(grid);
        Assert(cells.Count == 3, "grid retained historical cell keys: " + cells.Count);
    }

    private static void TestM9History()
    {
        var db = new WorldDatabase();
        Guid actor = Guid.NewGuid(), other = Guid.NewGuid();
        var hash = Enumerable.Range(0, 32).Select(x => (byte)x).ToArray();
        const uint mod = 0xabcdef01;
        var reply = new Wire.Reply { Id = Guid.Parse("12345600-1234-5678-90ab-0123456789ab"),
            Intent = hash, Durable = true, Status = OperationReceiptStatus.Applied, Created = new uint[] { 17 } };
        const string key = "mod_ops_v1_00";
        var first = Guid.Parse("22345600-1234-5678-90ab-0123456789ab");
        // Construct the legacy bytes independently, including a nonmatching entry before the hit.
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        foreach (var id in new[] { first, reply.Id })
        {
            reply.Id = id;
            byte[] outcome = Wire.Encode(reply);
            writer.Write(actor.ToByteArray());
            writer.Write(mod);
            writer.Write(id.ToByteArray());
            writer.Write(hash);
            writer.Write((ushort)outcome.Length);
            writer.Write(outcome);
            ModWorldOperationHistory.Record(db, actor, mod, hash, reply);
        }
        var original = db.Sidecars[key];
        Assert(original.SequenceEqual(buffer.ToArray()), "history format changed");
        Wire.Reply Find(Guid id) => ModWorldOperationHistory.Find(db, actor, mod, id, hash);
        Assert(Find(first).Id == first && Find(reply.Id).Created.Single() == 17, "history hit");
        Assert(ModWorldOperationHistory.Find(db, other, mod, reply.Id, hash) == null &&
            ModWorldOperationHistory.Find(db, actor, mod + 1, reply.Id, hash) == null, "history ownership");
        Assert(ModWorldOperationHistory.Find(db, actor, mod, reply.Id, new byte[31]).Status ==
            OperationReceiptStatus.Conflict, "history conflict");
        Assert(ModWorldOperationHistory.Find(db, actor, mod, reply.Id, new byte[32]).Status ==
            OperationReceiptStatus.Conflict, "history identity mismatch");
        try
        {
            ModWorldOperationHistory.Record(db, actor, mod, hash, reply);
            throw new Exception("duplicate history entry was appended");
        }
        catch (InvalidDataException) { }
        Assert(ReferenceEquals(original, db.Sidecars[key]), "duplicate replaced the segment");
        foreach (int length in new[] { 1, 69, 70, original.Length - 1, 256 * 1024 + 1 })
        {
            byte[] broken = new byte[length];
            Array.Copy(original, broken, Math.Min(length, original.Length));
            db.Sidecars[key] = broken;
            try { Find(reply.Id); }
            catch (InvalidDataException) { continue; }
            throw new Exception("accepted bad history length " + length);
        }
    }
}
