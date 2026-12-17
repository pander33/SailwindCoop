using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeWallStorage(string tempRoot)
    {
        const DurableWorldFeatures features = DurableWorldFeatures.NativeLampSocketsV1 | DurableWorldFeatures.NativeWallsV1;
        string world = Path.Combine(tempRoot, "d5-wall-storage");
        var db = WorldDatabase.CreateDefault("d5-wall-storage");
        db.InitializeDurableCommandWorld(features);
        var vessel = db.AddStarterVessel(90, Vector3.zero);
        vessel.SimState = VesselSimState.Simulated;
        vessel.AssignedBubbleId = 12;
        Guid actor = Guid.NewGuid(), request = Guid.NewGuid();
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        void Aboard(WorldDatabase database)
        {
            var profile = database.GetOrCreatePlayer(actor, "Sailor", "");
            profile.CurrentBubbleId = 12;
            profile.CurrentNetId = 1;
            profile.IsOnline = true;
            profile.SupportKind = SupportAnchorKind.Vessel;
            profile.SupportVesselId = vessel.VesselId;
            profile.SupportBoatIndex = vessel.BoatIndex;
        }
        Aboard(db);
        var held = new ItemRecord
        {
            ItemId = 3100, PrefabIndex = 79, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor,
            VesselId = vessel.VesselId, OwnerPlayerId = Guid.NewGuid(), AccessMode = ItemAccessMode.Personal, Health = 61,
        };
        var legacy = new ItemRecord
        {
            ItemId = 3101, PrefabIndex = 79, Placement = ItemPlacementKind.Fixture, VesselId = vessel.VesselId,
            LocalPos = new Vector3(3, 5, 9), LastConfirmedKind = SupportAnchorKind.Vessel,
            LastConfirmedVesselId = vessel.VesselId, LastConfirmedPos = new Vector3(3, 5, 9),
        };
        db.Items.Add(held.ItemId, held);
        db.Items.Add(legacy.ItemId, legacy);
        NativeWallBasis Basis(ItemRecord item, ulong session = 4) =>
            new NativeWallBasis(session, db.WorldEpoch, vessel.VesselId, vessel.BoatIndex, vessel.Generation, 12, 4,
                (int)item.ItemId, item.PrefabIndex, item.ItemRevision, item.LifecycleRevision);
        var pose = new NativeWallHullPose(new Vector3(1, 1, 2), Quaternion.identity);
        var basis = Basis(held);
        var place = new NativeWallChange(NativeWallAction.Place, NativeWallFrame.VesselWalkColV1, basis, pose);
        byte[] raw = NativeWallFacts.Encode(place);
        Assert(NativeWallFacts.TryDecode(raw, out var decoded) && decoded.Basis.Matches(basis) &&
            decoded.Pose.Matches(pose) && !NativeWallFacts.TryDecode(raw.Skip(1).ToArray(), out _) &&
            !NativeWallFacts.TryDecode(raw.Concat(new byte[] { 1 }).ToArray(), out _), "strict native wall facts");
        using (var cp = new CheckpointWriter(world))
        {
            cp.AcquireWorldLock();
            cp.CreateFreshDurableCommandLayout(features);
            cp.EnsureTemplate();
            using var log = new WalJournal(world);
            log.OpenAndScan(db.LastOperationId, out _);
            log.BindDurableCommandGate(() => cp.HasDurableCommandLayout && cp.CurrentGeneration > 0,
                () => db.RequiredDurableFeatures);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, log, new ReceiptCache(), null, null);
            var walls = new NativeWallWal(tx);
            bool Seal() { cp.WriteAdminBaseline(db.CloneSnapshot(), tx.Receipts.Snapshot()); return true; }
            Assert(!walls.TryCommit(actor, request, utc, basis, place, Seal, out _), "no unsealed durable writer");
            Seal();
            Assert(!walls.TryCommit(actor, request, utc, Basis(held, 5), place, Seal, out _) &&
                !walls.TryCommit(actor, request, utc, basis, place, () => false, out _) && db.LastOperationId == 0,
                "wrong current scope or lost native evidence cannot append");
            log.AfterFrameFlushForTest = () => throw new IOException("lost wall reply after durable flush");
            ExpectWalFence(() => walls.TryCommit(actor, request, utc, basis, place, Seal, out _));
            Assert(!db.Items[held.ItemId].NativeWall.HasValue && db.LastOperationId == 0,
                "crash before apply cannot move the visible hand");
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var recovered, out var receipts, out var manifest) &&
            recovered.RequiresNativeWalls && !recovered.Players[actor].IsOnline, "restart with no live authority");
        using (var cp = new CheckpointWriter(world))
        {
            cp.AcquireWorldLock();
            Assert(cp.TryLoadLatestValid(out _, out _, out _), "verified predecessor checkpoint");
            cp.VerifyCommandLayoutOnOpen(recovered, manifest);
            cp.LoadCheckpointTemplate(manifest);
            using var log = new WalJournal(world);
            log.OpenAndScan(recovered.LastOperationId, out var frames);
            log.BindDurableCommandGate(() => cp.HasDurableCommandLayout && cp.CurrentGeneration > 0,
                () => recovered.RequiredDurableFeatures);
            var remembered = new ReceiptCache();
            foreach (var receipt in receipts) remembered.Add(receipt);
            var tx = WalTransactionService.CreateStandardReplayRouter(recovered, log, remembered, null, null);
            var strictCopy = recovered.CloneSnapshot();
            var reader = WalTransactionService.CreateStandardReplayRouter(strictCopy, null, new ReceiptCache(), null, null, true);
            reader.StrictTransferReplay = true;
            Assert(reader.ReplayAll(frames) == 1 && strictCopy.IsNativeLampSocketEndpoint(held.ItemId) &&
                tx.ReplayAll(frames) == 1 && tx.ReplayAll(frames) == 0 && recovered.LastOperationId == 1,
                "strict offline reader and restart each apply the exact operation once");
            var mounted = recovered.Items[held.ItemId];
            Assert(recovered.NativeLampSocketOwnership.HasVessel(vessel.VesselId) &&
                NativeWallPlacementPlanner.TryResolveMount(recovered, held.ItemId, mounted.NativeWall, out var projected) &&
                projected.Matches(pose) && mounted.OwnerPlayerId == held.OwnerPlayerId && mounted.Health == 61 &&
                !recovered.Items[legacy.ItemId].NativeWall.HasValue && recovered.Items[legacy.ItemId].LocalPos.Equals(legacy.LocalPos),
                "only a typed new wall mark projects; an existing unknown item is untouched");
            var walls = new NativeWallWal(tx);
            Assert(walls.TryCommit(actor, request, utc, basis, place, () => throw new Exception("duplicate write"), out var duplicate) &&
                duplicate.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                !walls.TryCommit(actor, request, utc, basis, new NativeWallChange(place.Action, place.Frame, basis,
                new NativeWallHullPose(Vector3.zero, Quaternion.identity)), () => true, out _),
                "same receipt survives restart; different facts cannot borrow it");
            bool Seal() { cp.WriteAdminBaseline(recovered.CloneSnapshot(), tx.Receipts.Snapshot()); return true; }
            Seal();
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var cold, out _, out _) &&
                cold.Items[held.ItemId].NativeWall.HasValue && cold.IsNativeLampSocketEndpoint(held.ItemId) &&
                cold.NativeLampSocketOwnership.WallCount == 1 && !cold.IsNativeLampSocketEndpoint(legacy.ItemId),
                "cold checkpoint restores the exact endpoint and ownership index");
            var downgraded = cold.CloneSnapshot();
            downgraded.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode((DurableWorldFeatures)7);
            Assert(!NativeWallPlacementPlanner.TryResolveMount(downgraded, held.ItemId, mounted.NativeWall, out _),
                "a marker-7 world cannot acquire a wall from the item table");
            AssertLayoutRefused(() => downgraded.SerializeWorldState());
            cold.Vessels[vessel.VesselId].Generation++;
            AssertLayoutRefused(() => cold.SerializeWorldState());
            var invalid = recovered.SerializeWorldState();
            // The final wall lifecycle is followed by the empty lamp header and count.
            invalid[invalid.Length - 12] ^= 1;
            AssertLayoutRefused(() => new WorldDatabase().LoadWorldState(invalid));
            Aboard(recovered);
            var current = Basis(mounted, 7);
            var detach = new NativeWallChange(NativeWallAction.Detach, place.Frame, current, pose);
            Assert(walls.TryCommit(actor, Guid.NewGuid(), utc + 1, current, detach, Seal, out _) &&
                recovered.Items[held.ItemId].HolderPlayerId == actor && recovered.Items[held.ItemId].NativeWall == null &&
                !recovered.NativeLampSocketOwnership.HasVessel(vessel.VesselId) &&
                !walls.TryCommit(actor, Guid.NewGuid(), utc + 2, current, detach, Seal, out _),
                "only a new live actor scope may detach once from a verified checkpoint");
            Seal();
        }
        AssertLayoutRefused(() => { using var host = new WorldServerHost(world, new NullTransport(),
            new ServerConfig { WorldId = db.WorldId, RequireScopedAuthorityV1 = true, DurableCommandWorld = true }); });
    }
}
