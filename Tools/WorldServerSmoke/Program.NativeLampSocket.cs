using System;
using System.IO;
using System.Linq;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeLampSocketStorage(string tempRoot)
    {
        const DurableWorldFeatures feature = DurableWorldFeatures.NativeLampSocketsV1;
        string world = Path.Combine(tempRoot, "d5-native-lamp-layout");
        string ordinary = Path.Combine(tempRoot, "d5-durable-ordinary");
        var db = WorldDatabase.CreateDefault("d5-native-lamp-layout");
        db.InitializeDurableCommandWorld(feature);
        Guid actor = Guid.NewGuid(), request = Guid.NewGuid();
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.GetOrCreatePlayer(actor, "Sailor", "");
        var vessel = db.AddStarterVessel(101, new Vector3(1, 0, 3));
        var hook = new ItemRecord
        {
            ItemId = 3036, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck, Nailed = true,
            VesselId = vessel.VesselId, LocalPos = new Vector3(1, 2, 1),
        };
        var lamp = new ItemRecord
        {
            ItemId = 3037, PrefabIndex = 110, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor,
            VesselId = vessel.VesselId,
        };
        db.Items.Add(hook.ItemId, hook);
        db.Items.Add(lamp.ItemId, lamp);
        var attach = new NativeLampSocketChange(NativeLampSocketAction.AttachFromHand, vessel.VesselId, vessel.Generation,
            lamp.ItemId, lamp.PrefabIndex, lamp.ItemRevision, lamp.LifecycleRevision,
            hook.ItemId, hook.PrefabIndex, hook.ItemRevision, hook.LifecycleRevision);
        ulong operation;
        using (var checkpoints = new CheckpointWriter(world))
        {
            checkpoints.AcquireWorldLock();
            checkpoints.CreateFreshDurableCommandLayout(feature);
            checkpoints.EnsureTemplate();
            using var log = new WalJournal(world);
            log.OpenAndScan(db.LastOperationId, out _);
            log.BindDurableCommandGate(() => checkpoints.HasDurableCommandLayout && checkpoints.CurrentGeneration > 0,
                () => db.RequiredDurableFeatures);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, log, new ReceiptCache(), null, null);
            var sockets = new NativeLampSocketWal(tx);
            Assert(!sockets.TryCommit(actor, request, db.WorldEpoch, utc, attach, () => throw new Exception("unsafe callback"), out _),
                "no durable socket commands can follow a marker without an independently verified generation");
            checkpoints.WriteAdminBaseline(db.CloneSnapshot(), tx.Receipts.Snapshot());
            Assert(!sockets.TryCommit(actor, request, db.WorldEpoch + 1, utc, attach, () => true, out _) &&
                   !sockets.TryCommit(actor, request, db.WorldEpoch, utc, attach, () => false, out _) &&
                   log.LastOperationId == db.LastOperationId, "wrong world or failed predecessor seal must not append");
            operation = log.LastOperationId + 1;
            log.AfterFrameFlushForTest = () => throw new IOException("injected termination after durable lamp bond flush");
            ExpectWalFence(() => sockets.TryCommit(actor, request, db.WorldEpoch, utc, attach, () => {
                checkpoints.WriteAdminBaseline(db.CloneSnapshot(), tx.Receipts.Snapshot());
                return true;
            }, out _));
            Assert(db.LastOperationId < operation && lamp.Placement == ItemPlacementKind.PlayerHand &&
                   lamp.NativeSocket == NativeSocketKind.None, "do not mutate before durable append/apply or report success");
        }

        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var recovered, out var receipts, out var manifest) &&
               recovered.RequiresNativeLampSockets && recovered.Items[lamp.ItemId].NativeSocket == NativeSocketKind.None,
            "typed world marker and empty socket section must agree before the first committed replay");
        var remembered = new ReceiptCache();
        foreach (var receipt in receipts) remembered.Add(receipt);
        using (var checkpoints = new CheckpointWriter(world))
        {
            checkpoints.AcquireWorldLock();
            Assert(checkpoints.TryLoadLatestValid(out _, out _, out _), "recover pointer for the next checkpoint");
            checkpoints.VerifyCommandLayoutOnOpen(recovered, manifest);
            checkpoints.LoadCheckpointTemplate(manifest);
            using var log = new WalJournal(world);
            log.OpenAndScan(recovered.LastOperationId, out var pending);
            log.BindDurableCommandGate(() => checkpoints.HasDurableCommandLayout && checkpoints.CurrentGeneration > 0,
                () => recovered.RequiredDurableFeatures);
            var tx = WalTransactionService.CreateStandardReplayRouter(recovered, log, remembered, null, null);
            Assert(tx.ReplayAll(pending) == 1 && tx.ReplayAll(pending) == 0 &&
                   recovered.LastOperationId == operation && recovered.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
                   recovered.Items[lamp.ItemId].ParentItemId == hook.ItemId &&
                   recovered.IsNativeLampSocketEndpoint(lamp.ItemId) && recovered.IsNativeLampSocketEndpoint(hook.ItemId) &&
                   !recovered.IsNativeLampSocketEndpoint(hook.ItemId + 900) &&
                   recovered.Items[lamp.ItemId].ItemRevision == lamp.ItemRevision + 1,
                "same typed projector keeps exact item across crash replay, once");
            var sockets = new NativeLampSocketWal(tx);
            Assert(sockets.TryCommit(actor, request, recovered.WorldEpoch, utc, attach, () => throw new Exception("duplicate writes"), out var duplicate) &&
                   duplicate.Status == (byte)SailwindCoop.Net.OperationReceiptStatus.DuplicateCached &&
                   duplicate.OperationId == operation &&
                   !sockets.TryCommit(actor, Guid.NewGuid(), recovered.WorldEpoch, utc, attach, () => true, out _) &&
                   log.LastOperationId == operation, "same request resolves the stored receipt, stale new commands do not");
            checkpoints.WriteAdminBaseline(recovered.CloneSnapshot(), tx.Receipts.Snapshot());
        }

        var config = new ServerConfig { WorldId = db.WorldId };
        AssertLayoutRefused(() => { using var host = new WorldServerHost(world, new NullTransport(), config); });
        string[] SaveFingerprint() => Directory.GetFiles(world, "*", SearchOption.AllDirectories)
            .Where(file => Path.GetFileName(file) != "world.lock" && Path.GetFileName(file) != "server.config.json")
            .OrderBy(file => file, StringComparer.Ordinal).Select(file => file + ":" +
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(file)))).ToArray();
        var beforeOfflineCommands = SaveFingerprint();
        var preview = WorldServerHost.OfflineVesselAdmin(world, config, new System.Collections.Generic.Dictionary<string, object>
        {
            ["entity"] = "item", ["mode"] = "preview", ["action"] = "delete", ["id"] = lamp.ItemId.ToString(),
        });
        Assert(preview.ContainsKey("fingerprint"), "read-only item inspection still reaches the real stored item");
        var refusedDelete = WorldServerHost.OfflineVesselAdmin(world, config, new System.Collections.Generic.Dictionary<string, object>
        {
            ["entity"] = "item", ["mode"] = "apply", ["action"] = "delete", ["id"] = lamp.ItemId.ToString(),
            ["operationId"] = Guid.NewGuid().ToString("N"), ["fingerprint"] = preview["fingerprint"],
            ["confirm"] = "DELETE " + lamp.ItemId, ["backupId"] = "pre-cleanup-test.zip",
        });
        Assert((string)refusedDelete["error"] == "nativeLampSocketsReadOnly" &&
               WorldServerHost.RunOfflineResetPlayer(world, config, actor.ToString("N"), out _, out var resetError) == 2 &&
               resetError.Contains("cannot modify", StringComparison.Ordinal) && beforeOfflineCommands.SequenceEqual(SaveFingerprint()) &&
               CheckpointWriter.TryLoadLatestValidReadOnly(world, out var guarded, out _, out _) &&
               guarded.LastOperationId == operation && guarded.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp,
            "offline mutators must refuse the typed world before opening the writable journal or touching a checkpoint");
        string officialArchive = Path.Combine(tempRoot, "d5-native-lamp-archive");
        using (var offline = new WorldServerHost(world, new NullTransport(),
            new ServerConfig { WorldId = db.WorldId }, prelockedCheckpoints: null, offlineMaintenanceMode: true))
        {
            string backupError = null;
            using (var backups = new SailwindCoop.Server.WorldBackupService(offline, _ => { }, err => backupError = err))
                backups.Request();
            Assert(backupError == null, "native socket archive refused: " + backupError);
            System.IO.Compression.ZipFile.ExtractToDirectory(Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Single(), officialArchive);
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(officialArchive, out var archived, out _, out _) &&
               archived.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
               archived.IsNativeLampSocketEndpoint(hook.ItemId),
            "official archive preserves the typed socket snapshot and sticky feature marker");
        using (var host = new WorldServerHost(ordinary, new NullTransport(),
            new ServerConfig { WorldId = "d5-durable-ordinary", DurableCommandWorld = true, UseRealStarterWorld = false }))
            host.WriteEmbeddedCheckpoint();
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(ordinary, out var plain, out _, out _) &&
               plain.IsDurableCommandWorld && !plain.RequiresNativeLampSockets &&
               DurableWorldLayout.Decode(DurableWorldLayout.Encode(feature | DurableWorldFeatures.RescueV1)) ==
                   (feature | DurableWorldFeatures.RescueV1),
            "plain WST8 stays readable without sockets, combined marker is explicit and deterministic");

        string earlier = Environment.GetEnvironmentVariable("SAILWIND_D5_PRE_SOCKET_WST8_DLL");
        if (!string.IsNullOrWhiteSpace(earlier))
        {
            AssertOldServerRefuses(earlier, officialArchive);
            foreach (string pointer in new[] { "current.manifest", "current.manifest.bak", "previous.manifest", "previous.manifest.bak" })
            {
                string typedCopy = Path.Combine(tempRoot, "d5-native-lamp-only-" + pointer);
                CopyDurableFixture(world, typedCopy, pointer);
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(typedCopy, out var verified, out _, out _) &&
                       verified.Items[lamp.ItemId].NativeSocket == NativeSocketKind.VanillaLamp, "new reader must retain actual fallback: " + pointer);
                AssertOldServerRefuses(earlier, typedCopy);
                string otherwiseReadable = Path.Combine(tempRoot, "d5-native-lamp-marker-only-" + pointer);
                CopyDurableFixture(ordinary, otherwiseReadable, pointer);
                File.Copy(Path.Combine(world, CheckpointWriter.DurableCommandArchiveMarker),
                    Path.Combine(otherwiseReadable, CheckpointWriter.DurableCommandArchiveMarker), overwrite: true);
                AssertOldServerRefuses(earlier, otherwiseReadable, "exceeds transfer bounds");
                Assert(!CheckpointWriter.TryLoadLatestValidReadOnly(otherwiseReadable, out _, out _, out _),
                    "new reader must also reject the contradictory rollback pointer");
            }
        }
    }

    private static void TestNativeLampSocketPlans()
    {
        var world = new WorldDatabase { SchemaVersion = WorldDatabase.DurableCommandSchemaVersion };
        Guid actor = Guid.NewGuid(), vesselId = Guid.NewGuid(), owner = Guid.NewGuid();
        world.GetOrCreatePlayer(actor, "Sailor", "");
        var vessel = new VesselRecord { VesselId = vesselId, BoatIndex = 21, Generation = 3 };
        world.Vessels.Add(vesselId, vessel);
        var hook = new ItemRecord
        {
            ItemId = 12, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck, Nailed = true,
            VesselId = vesselId, LocalPos = new Vector3(1, 2, 3), LocalRot = Quaternion.identity,
        };
        var lamp = new ItemRecord
        {
            ItemId = 13, PrefabIndex = 136, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = actor,
            OwnerPlayerId = owner, VesselId = vesselId, Amount = 0.5f, Health = 84f,
        };
        world.Items.Add(hook.ItemId, hook);
        world.Items.Add(lamp.ItemId, lamp);
        NativeLampSocketChange Change(NativeLampSocketAction action, ItemRecord item) =>
            new NativeLampSocketChange(action, vesselId, vessel.Generation, item.ItemId, item.PrefabIndex,
                item.ItemRevision, item.LifecycleRevision, hook.ItemId, hook.PrefabIndex, hook.ItemRevision, hook.LifecycleRevision);

        var request = Change(NativeLampSocketAction.AttachFromHand, lamp);
        byte[] wire = request.Encode();
        Assert(NativeLampSocketChange.TryDecode(wire, out var decoded) && decoded.Encode().SequenceEqual(wire) &&
               !NativeLampSocketChange.TryDecode(wire.Take(wire.Length - 1).ToArray(), out _) &&
               !NativeLampSocketChange.TryDecode(wire.Concat(new byte[] { 0 }).ToArray(), out _),
            "typed facts accept only one exact version/size");
        var badVersion = (byte[])wire.Clone(); badVersion[0]++;
        Assert(!NativeLampSocketChange.TryDecode(badVersion, out _), "unknown facts version cannot write placement");

        world.SchemaVersion = WorldDatabase.CurrentSchemaVersion;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "legacy layout does not plan typed writes");
        world.SchemaVersion = WorldDatabase.DurableCommandSchemaVersion;
        vessel.Generation++;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "old hull generation cannot repair a socket");
        vessel.Generation--;
        hook.Nailed = false;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "a loose hook is not a mounted deck support");
        hook.Nailed = true;
        hook.PrefabIndex = 231;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.AttachFromHand, lamp), out _),
            "a nailed object with a matching identity receipt is not a native lamp socket");
        hook.PrefabIndex = NativeLampSocketCatalog.LampHook;
        lamp.PrefabIndex = 245;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.AttachFromHand, lamp), out _),
            "a mod or an unrelated item is not in the native hangable catalog");
        lamp.PrefabIndex = 136;
        Assert(!NativeLampSocketPlacement.TryPlan(world, owner, decoded, out _), "being the economic owner is not hand custody");
        Assert(NativeLampSocketPlacement.TryPlan(world, actor, decoded, out var attached) &&
               lamp.ParentItemId == 0 && lamp.Placement == ItemPlacementKind.PlayerHand &&
               attached.Placement == ItemPlacementKind.Fixture && attached.NativeSocket == NativeSocketKind.VanillaLamp &&
               attached.ParentItemId == hook.ItemId && attached.HolderPlayerId == Guid.Empty &&
               attached.OwnerPlayerId == owner && attached.Amount == 0.5f && attached.Health == 84f &&
               attached.ItemRevision == 2 && attached.LifecycleRevision == 2 && attached.LastConfirmedPos == hook.LocalPos,
            "attach must be side-effect free until commit and preserve the original item and ownership");
        world.Items[lamp.ItemId] = attached;
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, decoded, out _), "a stale detach-equivalent revision cannot reapply");
        var second = lamp.Clone();
        second.ItemId = 14;
        world.Items.Add(second.ItemId, second);
        Assert(!NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.AttachFromHand, second), out _) &&
               !NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.DetachToHand, attached), out _),
            "one native socket cannot take a second occupant and detach cannot steal a live hand");
        second.Placement = ItemPlacementKind.Tombstone;
        Assert(NativeLampSocketPlacement.TryPlan(world, actor, Change(NativeLampSocketAction.DetachToHand, attached), out var detached) &&
               detached.Placement == ItemPlacementKind.PlayerHand && detached.NativeSocket == NativeSocketKind.None &&
               detached.HolderPlayerId == actor && detached.ParentItemId == 0 && detached.ItemRevision == 3 &&
               detached.OwnerPlayerId == owner, "only exact detach moves the same item to the actual recipient's hand");
        byte[] section;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            NativeLampSocketSnapshot.Write(writer, world);
            section = stream.ToArray();
        }
        var restored = world.CloneSnapshot();
        restored.Items[attached.ItemId].NativeSocket = NativeSocketKind.None; // legacy-compatible item rows carry no typed declaration
        void Read(WorldDatabase db, byte[] bytes)
        {
            using var stream = new MemoryStream(bytes, false);
            using var reader = new BinaryReader(stream);
            NativeLampSocketSnapshot.Read(reader, db);
        }
        var corrupt = restored.CloneSnapshot();
        corrupt.Items[hook.ItemId].Placement = ItemPlacementKind.Tombstone;
        AssertLayoutRefused(() => Read(corrupt, section));
        AssertLayoutRefused(() => Read(restored, section.Take(section.Length - 1).ToArray()));
        Assert(restored.Items[attached.ItemId].NativeSocket == NativeSocketKind.None,
            "invalid snapshot cannot apply part of an attachment");
        Read(restored, section);
        Assert(restored.Items[attached.ItemId].NativeSocket == NativeSocketKind.VanillaLamp &&
               restored.Items[attached.ItemId].ParentItemId == hook.ItemId,
            "explicit typed section retains only the original stable attachment, with no inference");
    }
}
