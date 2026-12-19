using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDurableChartSnapshot()
    {
        const int prefab = 7; // Synthetic trusted chart catalog entry.
        var world = Guid.NewGuid();
        var vessel = new VesselRecord { VesselId = Guid.NewGuid(), Generation = 3 };
        var item = new ItemRecord
        {
            ItemId = 19, PrefabIndex = prefab, LifecycleRevision = 4,
            AccessMode = ItemAccessMode.Public, Placement = ItemPlacementKind.VesselDeck, VesselId = vessel.VesselId,
        };
        var stamp = new DurableChartSnapshot.Witness(world, 99, item.ItemId, prefab, item.LifecycleRevision, vessel.VesselId, vessel.Generation);
        var marks = new ChartMark[]
        {
            new ChartMark { Id = 300, Order = 1, Point = true, X = 1, Y = -3 },
            new ChartMark { Id = 200, Order = 1, X = 2, Y = 4, EndX = -2, EndY = 3, Color = 8 },
        };
        Assert(DurableChartSnapshot.TryEncode(stamp, 6, marks, out var saved), "encode a public full snapshot");
        marks[1].EndY = 99;
        Assert(DurableChartSnapshot.TryDecode(saved, out var key, out var revision, out var restored) &&
            key.Matches(world, 99, prefab, item, vessel) && revision == 6 &&
            restored.Length == 2 && restored[0].Point && restored[0].Id == 300 &&
            restored[1].Id == 200 && restored[1].Color == 8 && restored[1].EndY == 3,
            "round-trip preserves exact order, detached coordinates and reply identity");
        foreach (var placement in new[] { ItemPlacementKind.PlayerHand, ItemPlacementKind.PlayerBelt,
                     ItemPlacementKind.WorldShore, ItemPlacementKind.Container, ItemPlacementKind.Tombstone })
        {
            item.Placement = placement;
            Assert(!key.Matches(world, 99, prefab, item, vessel), "non-deck storage is ineligible");
        }
        item.Placement = ItemPlacementKind.VesselDeck;
        item.AccessMode = ItemAccessMode.Crew;
        Assert(!key.Matches(world, 99, prefab, item, vessel), "crew-owned/private charts never match the public witness");
        item.AccessMode = ItemAccessMode.Public;
        item.ParentItemId = 55;
        Assert(!key.Matches(world, 99, prefab, item, vessel), "nested deck items are not public charts");
        item.ParentItemId = 0;
        Assert(!key.Matches(Guid.NewGuid(), 99, prefab, item, vessel) && !key.Matches(world, 100, prefab, item, vessel) && !key.Matches(world, 99, prefab + 1, item, vessel), "world and native catalog are exact");
        item.LifecycleRevision++;
        Assert(!key.Matches(world, 99, prefab, item, vessel), "item lifecycle invalidates an old chart");
        item.LifecycleRevision--;
        vessel.Generation++;
        Assert(!key.Matches(world, 99, prefab, item, vessel), "replaced vessel invalidates the old chart witness");
        Assert(DurableChartSnapshot.TryEncode(stamp, 7, Array.Empty<ChartMark>(), out var empty) &&
            DurableChartSnapshot.TryDecode(empty, out _, out var emptyRevision, out var cleared) &&
            emptyRevision == 7 && cleared.Length == 0, "intentional clear is a real revision");
        Assert(!DurableChartSnapshot.TryDecode(saved.Take(saved.Length - 1).ToArray(), out _, out _, out _) &&
            !DurableChartSnapshot.TryDecode(saved.Concat(new byte[] { 0 }).ToArray(), out _, out _, out _), "reject incomplete or extended payload");
        Assert(!DurableChartSnapshot.TryEncode(stamp, 6, new[] { marks[0], marks[0] }, out _) &&
            !DurableChartSnapshot.TryEncode(stamp, 6, new[] { new ChartMark { Id = 1, X = float.NaN } }, out _) &&
            !DurableChartSnapshot.TryEncode(stamp, 6, new ChartMark[DurableChartSnapshot.MaxMarks + 1], out _),
            "reject duplicate ids, nonfinite geometry and oversized snapshots");
    }

    private static void TestDurableChartCheckpoint(string tempRoot)
    {
        const int prefab = 7; // Synthetic native chart catalog entry.
        Guid world = Guid.NewGuid(), vesselId = Guid.NewGuid();
        var db = WorldDatabase.CreateDefault(world.ToString("N"));
        db.InitializeDurableCommandWorld(DurableWorldFeatures.NativeConsumptionV1);
        var vessel = new VesselRecord { VesselId = vesselId, BoatIndex = 99, Generation = 3 };
        db.Vessels.Add(vessel.VesselId, vessel);
        db.VesselByBoatIndex.Add(vessel.BoatIndex, vesselId);
        var item = new ItemRecord
        {
            ItemId = 19, PrefabIndex = prefab, LifecycleRevision = 4,
            AccessMode = ItemAccessMode.Public, Placement = ItemPlacementKind.VesselDeck, VesselId = vesselId,
        };
        db.Items.Add(item.ItemId, item);
        var witness = new DurableChartSnapshot.Witness(world, db.WorldEpoch, item.ItemId, prefab,
            item.LifecycleRevision, vesselId, vessel.Generation);
        var marks = new ChartMark[] { new ChartMark { Id = 300, Order = 1, Point = true, X = 1, Y = -3 } };
        Assert(DurableChartCheckpoint.Read(db, item.ItemId, prefab, out _, out _) == DurableChartCheckpoint.ReadStatus.Missing,
            "absence is not an authoritative empty baseline");
        Assert(DurableChartCheckpoint.TryRecordCommitted(db, witness, prefab, 15, marks),
            "record canonical chart in the real checkpoint carrier");
        Assert(!DurableChartCheckpoint.TryRecordCommitted(db, witness, prefab, 14, Array.Empty<ChartMark>()),
            "a delayed pre-commit revision cannot clear the canonical chart");

        var directory = Path.Combine(tempRoot, "durable-chart");
        WorldDatabase Reopen()
        {
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(directory, out var loaded, out _, out _),
                "reopen real checkpoint");
            return loaded;
        }
        void Save(WorldDatabase snapshot)
        {
            using var writer = new CheckpointWriter(directory);
            writer.AcquireWorldLock();
            if (!File.Exists(Path.Combine(directory, "current.manifest")))
                writer.CreateFreshDurableCommandLayout(snapshot.RequiredDurableFeatures);
            writer.EnsureTemplate();
            writer.TryLoadLatestValid(out _, out _, out _); // Sets the next generation on an existing directory.
            writer.WriteCheckpoint(snapshot, Array.Empty<OperationReceiptRecord>());
        }

        Save(db);
        var restored = Reopen();
        Assert(DurableChartCheckpoint.Read(restored, item.ItemId, prefab, out ulong revision, out var found) ==
            DurableChartCheckpoint.ReadStatus.Available && revision == 15 && found.Single().Y == -3,
            "a new checkpoint reader restores the detached chart exactly");
        var recoveredItem = restored.Items[item.ItemId];
        recoveredItem.AccessMode = ItemAccessMode.Personal;
        Assert(DurableChartCheckpoint.Read(restored, item.ItemId, prefab, out var deniedRevision, out var denied) ==
            DurableChartCheckpoint.ReadStatus.StaleOrPrivate && deniedRevision == 0 && denied == null,
            "do not leak even revision metadata after the chart becomes private");
        recoveredItem.AccessMode = ItemAccessMode.Public;
        var moved = restored.CloneSnapshot();
        var live = moved.Items[item.ItemId];
        var ship = moved.Vessels[vesselId];
        ship.Generation++;
        var current = new DurableChartSnapshot.Witness(world, moved.WorldEpoch, item.ItemId, prefab,
            live.LifecycleRevision, vesselId, ship.Generation);
        live.AccessMode = ItemAccessMode.Personal;
        Assert(!DurableChartCheckpoint.TryRebind(moved, current, out _), "cannot rebind a private chart");
        live.AccessMode = ItemAccessMode.Public;
        Assert(DurableChartCheckpoint.TryRebind(moved, current, out var updated), "rescue rebinds the same public chart");
        moved.Sidecars[DurableChartCheckpoint.Sidecar] = updated;
        Assert(DurableChartCheckpoint.Read(moved, item.ItemId, prefab, out var rev, out var recovered) ==
            DurableChartCheckpoint.ReadStatus.Available && rev == 16 && recovered.Single().Id == 300 &&
            !DurableChartCheckpoint.TryRecordCommitted(moved, witness, prefab, 17, marks),
            "rescue preserves marks and invalidates the old generation");
        bool AddChart(uint id)
        {
            var extra = moved.Items[id] = new ItemRecord { ItemId = id, PrefabIndex = prefab,
                Placement = ItemPlacementKind.VesselDeck, VesselId = vesselId };
            return DurableChartCheckpoint.TryRecordCommitted(moved, new DurableChartSnapshot.Witness(world,
                moved.WorldEpoch, id, prefab, extra.LifecycleRevision, vesselId, ship.Generation), prefab, 1, marks);
        }
        for (uint id = 100; id < 227; id++) Assert(AddChart(id), "fill chart quota");
        live.AccessMode = ItemAccessMode.Personal;
        Assert(!AddChart(227), "do not reclaim private documents");
        for (uint id = 100; id < 227; id++) moved.Items[id].Placement = ItemPlacementKind.Tombstone;
        Assert(AddChart(227), "retired charts do not consume the next checkpoint's quota");
        live.AccessMode = ItemAccessMode.Public;
        Assert(DurableChartCheckpoint.Read(moved, item.ItemId, prefab, out _, out var retained) ==
            DurableChartCheckpoint.ReadStatus.Available && retained.Single().Id == 300, "private marks survive compaction");
        var other = moved.AddStarterVessel(101, new UnityEngine.Vector3(10000, 0, 25000));
        live.VesselId = other.VesselId;
        var transferred = new DurableChartSnapshot.Witness(world, moved.WorldEpoch, item.ItemId, prefab,
            live.LifecycleRevision, other.VesselId, other.Generation);
        Assert(DurableChartCheckpoint.TryRebind(moved, transferred, out updated), "public transfer binds new vessel");
        moved.Sidecars[DurableChartCheckpoint.Sidecar] = updated;
        Assert(DurableChartCheckpoint.Read(moved, item.ItemId, prefab, out rev, out retained) ==
            DurableChartCheckpoint.ReadStatus.Available && rev == 17 && retained.Single().Id == 300 &&
            !DurableChartCheckpoint.TryRebind(moved, current, out _), "previous vessel cannot reclaim the public chart");
        Assert(DurableChartCheckpoint.TryRecordCommitted(restored, witness, prefab, 16, Array.Empty<ChartMark>()),
            "a canonical clear supersedes the earlier snapshot");
        Save(restored);
        var afterClear = Reopen();
        Assert(DurableChartCheckpoint.Read(afterClear, item.ItemId, prefab, out var clearedRevision, out var cleared) ==
            DurableChartCheckpoint.ReadStatus.Available && clearedRevision == 16 && cleared.Length == 0,
            "intentional clear remains distinguishable from missing after restart");
        afterClear.Sidecars[DurableChartCheckpoint.Sidecar] =
            afterClear.Sidecars[DurableChartCheckpoint.Sidecar].Concat(new byte[] { 1 }).ToArray();
        Assert(DurableChartCheckpoint.Read(afterClear, item.ItemId, prefab, out _, out _) == DurableChartCheckpoint.ReadStatus.Invalid &&
            !DurableChartCheckpoint.TryRecordCommitted(afterClear, witness, prefab, 17, marks),
            "corrupt carrier cannot be interpreted as empty or silently overwritten");
    }
}
