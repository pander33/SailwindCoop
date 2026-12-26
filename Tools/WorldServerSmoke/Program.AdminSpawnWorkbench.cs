using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminSpawnCatalogAndBatch(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "admin-spawn-batch");
        var cfg = new ServerConfig { WorldId = "admin-spawn-batch", Port = 0, CheckpointIntervalSeconds = 600 };
        var actor = Guid.NewGuid();
        var run = Guid.NewGuid();
        var op = Guid.NewGuid();
        uint[] ids;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var db = host.Database;
            db.Players[actor] = new PlayerRecord { PlayerId = actor, HasCompletedInitialSpawn = true };
            uint initial = db.NextItemId;
            int count = db.Items.Count;
            var catalog = AdminSpawnCatalog.Build(host.ItemCatalog, db, null, false, false);
            Assert(catalog.Any(e => e.Key == "vanilla:oakum" && !e.CanSpawn), "unqualified native catalog was accepted");
            Assert(catalog.All(e => !e.CanSpawn), "descriptive item catalog was used as permission");
            var list = AdminSpawnCatalog.Build(host.ItemCatalog, db, null, true, true);
            var entry = list.Single(e => e.Key == "vanilla:oakum");
            Assert(entry.CanSpawn && entry.NativeId == NativeCaulkCatalog.OakumPrefab, "qualified native row unavailable");
            var input = new AdminSpawnInput { Key = entry.Key, Count = 2, Owner = AdminSpawnOwner.Personal };
            Assert(AdminSpawnWire.TryReadSpawn(AdminSpawnWire.EncodeSpawn(input), out var decoded) &&
                decoded.Key == input.Key && decoded.Count == input.Count, "spawn DTO round trip");
            var bad = AdminSpawnWire.EncodeSpawn(input).Concat(new byte[] { 0 }).ToArray();
            Assert(!AdminSpawnWire.TryReadSpawn(bad, out _), "trailing spawn bytes accepted");
            var plan = new AdminSpawnPlan(entry, ItemPlacementKind.WorldShore, Guid.Empty, 0,
                actor, Guid.Empty, ItemAccessMode.Personal, new Vector3[] { new Vector3(100, 1, 100), new Vector3(102, 1, 100) });
            Assert(!host.Economy.CommitAdminSpawnBatch(actor, Guid.Empty, op, plan, 123, out _, out _, out _),
                "missing run identity accepted");
            Assert(db.NextItemId == initial && db.Items.Count == count, "rejected spawn changed items");
            Assert(host.Economy.CommitAdminSpawnBatch(actor, run, op, plan, 123, out var receipt, out var isNew, out var error) &&
                isNew && receipt.Ids.Length == 2, "atomic spawn failed: " + error);
            ids = receipt.Ids;
            Assert(ids.Distinct().Count() == 2 && ids.All(id => db.Items[id].OwnerPlayerId == actor &&
                db.Items[id].PrefabIndex == entry.NativeId && db.Items[id].MissionIndex == -1), "canonical spawn facts lost");
            Assert(host.Economy.CommitAdminSpawnBatch(actor, run, op, plan, 124, out var replay, out isNew, out error) &&
                !isNew && replay.Ids.SequenceEqual(ids) && db.Items.Count == count + 2, "retry duplicated spawn");
            var changed = new AdminSpawnPlan(entry, ItemPlacementKind.WorldShore, Guid.Empty, 0,
                actor, Guid.Empty, ItemAccessMode.Personal, new Vector3[] { new Vector3(100, 1, 101) });
            Assert(!host.Economy.CommitAdminSpawnBatch(actor, run, op, changed, 125, out _, out _, out _),
                "changed operation payload accepted");
            Assert(AdminSpawnLedger.TryGetProvenance(db, ids[0], out var batch) && batch.Actor == actor && batch.OperationId == op,
                "spawn provenance not persisted");
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(AdminSpawnLedger.TryGet(host.Database, op, out var receipt) && receipt.RunId == run &&
                receipt.Actor == actor && receipt.Ids.SequenceEqual(ids) && ids.All(host.Database.Items.ContainsKey),
                "durable receipt and item IDs did not survive restart");
        }
    }
}
