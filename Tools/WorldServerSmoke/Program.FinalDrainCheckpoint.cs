using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using SailwindCoop.Net;
using LiteNetLib;
using UnityEngine;

internal static partial class Program
{
    private static void TestFinalDrainCheckpointRetry(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "final-drain-retry");
        var cfg = new ServerConfig { WorldId = "final-drain-retry", UseRealStarterWorld = false, PauseWhenEmpty = false };
        var plugin = new FinalDrainProbePlugin();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            VesselRecord vessel = host.Database.AddStarterVessel(101, new Vector3(10f, 0f, 10f));
            var previous = host.WriteEmbeddedCheckpoint();
            uint occupiedNetId = 7;
            vessel.RealPos = new Vector3(23f, 0f, 31f);
            vessel.AssignedBubbleId = occupiedNetId;
            host.OnPeerConnected(1, "test-peer");
            host.RegisterServerPlugin(plugin);
            int writes = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                if (++writes == 1) throw new IOException("injected final manifest publication failure");
                Assert(plugin.ShutdownCount == 1 && host.IsDraining && host.ConnectedPeerCount == 0,
                    "cleanup must have completed once before the retry");
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var oldWorld, out _, out var oldManifest) &&
                       oldManifest.Generation == previous.Generation && oldWorld.Vessels[vessel.VesselId].RealPos.x == 10f,
                    "failed publication must not replace the previous valid pointer");
            };

            Assert(host.TryFinalizeShutdown(out string error) && error == "" && writes == 2,
                "stop entry point must complete a transient checkpoint failure: " + error);
            long serverTick = host.Database.ServerTick;
            host.Tick(host.ClockMs + 6000L);
            host.DrainAndSave();
            Assert(host.Database.ServerTick == serverTick && writes == 2,
                "a final drain must stop ticks and repeated stop must not save again");
        }
        Assert(plugin.ShutdownCount == 1, "Dispose must not repeat plugin shutdown");
        using (var restarted = new WorldServerHost(world, new NullTransport(), cfg))
        {
            foreach (VesselRecord v in restarted.Database.Vessels.Values)
                if (v.RealPos.x == 23f && v.RealPos.z == 31f) return;
            throw new Exception("restart did not load the final vessel position");
        }
    }

    private static void TestFinalDrainCheckpointFailure(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "final-drain-failure");
        var cfg = new ServerConfig { WorldId = "final-drain-failure", UseRealStarterWorld = false };
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        long oldGeneration;
        int writes = 0;
        using (host)
        {
            oldGeneration = host.WriteEmbeddedCheckpoint().Generation;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                writes++;
                throw new IOException("injected persistent checkpoint failure");
            };
            Assert(!host.TryFinalizeShutdown(out string error) && error.Contains("injected persistent checkpoint failure"),
                "do not report successful shutdown after both writes fail: " + error);
            Assert(host.ExecuteAdminCommand("save").StartsWith("Final shutdown", StringComparison.Ordinal) &&
                   host.ExecuteAdminCommand("status").StartsWith("World=", StringComparison.Ordinal),
                "failed final drain must still allow status but must not accept a later admin save");
        }

        Assert(writes == 2, "Dispose must not silently retry after the terminal shutdown report");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest) &&
               manifest.Generation == oldGeneration, "persistent failure must preserve the previous checkpoint");
    }

    private static void TestExactEmbeddedFinalSample(string root)
    {
        const uint sid = 73;
        var wire = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "embedded-exact-sample", Port = 0, UseRealStarterWorld = false,
            RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);
        var ship = host.Database.AddStarterVessel(101, new Vector3(10, 0, 10));
        var second = host.Database.AddStarterVessel(101, new Vector3(14, 0, 10));
        var join = ScopedBegin(host, cfg, wire, sid, ship.RealPos, ship);
        ScopedSceneReady(host, join);
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, join)));
        host.Tick(100);
        var peer = host.Sessions.ById[sid];
        host.EmbeddedOwnerPlayerId = peer.PlayerId;
        var leases = ScopedSent(wire, sid, ScopedAuthorityOp.LeasePrepare).Select(e =>
        {
            Assert(ScopedAuthorityWire.TryLease(e, out var l), "fixture returned a real lease offer");
            return l;
        }).ToArray();
        Assert(leases.Any(l => l.Vessel == ship.VesselId) && leases.Any(l => l.Vessel == second.VesselId),
            "both boats in the authenticated owner's bubble");
        foreach (var lease in leases) ScopedSend(host, sid, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        var bubble = host.Clusterer.CurrentBubbles[peer.Routing.BubbleId];
        Assert(leases.Length == bubble.SimulatedBoatIndices.Count && leases.All(l => host.CanPublishScopedVessel(peer, l.Boat)),
            "fixture has every current vessel lease");
        var deck = new ItemRecord { ItemId = 99111, PrefabIndex = 5, Placement = ItemPlacementKind.VesselDeck,
            VesselId = ship.VesselId, ItemRevision = 4, NativeConsumeRevision = 4, Health = 16f, Amount = 2f };
        var belt = new ItemRecord { ItemId = 99112, Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = peer.PlayerId };
        var nested = new ItemRecord { ItemId = 99113, Placement = ItemPlacementKind.Container, ParentItemId = 99000 };
        var socket = new ItemRecord { ItemId = 99114, Placement = ItemPlacementKind.Fixture, ParentItemId = 98999 };
        foreach (var i in new[] { deck, belt, nested, socket }) host.Database.Items[i.ItemId] = i;

        long tick = Math.Max(10000L, leases.Max(l => l.SampleTick) + 10);
        BubbleCheckpointMsg Capture() => new BubbleCheckpointMsg
        {
            BubbleId = bubble.BubbleId, BubbleEpoch = bubble.BubbleEpoch, Tick = tick,
            Vessels = leases.Select(l => new VesselCheckpointDto { BoatIndex = l.Boat, VesselId = l.Vessel, Generation = l.Generation,
                RealPos = new Vector3(l.Boat + 90, 0, 10), Rot = Quaternion.identity, RudderInput = .25f,
                RopeLengths = new[] { .75f } }).ToArray(),
            ScopedStamps = leases.Select(l => new ScopedPoseStamp(l)).ToArray(),
            SettledItems = new[] { new SettledItemPoseDto { ItemId = deck.ItemId, VesselId = ship.VesselId, ItemRevision = 4,
                LocalPos = new Vector3(2, 1, -3), LocalRot = Quaternion.identity, Health = 80f, Amount = 11f } }
        };
        var needs = new PlayerCharacterStateMsg { Food = 71f };
        bool Apply(BubbleCheckpointMsg cp) => host.ApplyDirectEmbeddedClientFlush(peer.PlayerId, cp, needs, sid);
        var player = host.Database.Players[peer.PlayerId];
        var firstPos = ship.RealPos;
        var noDeck = Capture();
        noDeck.SettledItems = Array.Empty<SettledItemPoseDto>();
        bool Diagnose(BubbleCheckpointMsg cp, PlayerCharacterStateMsg sample, EmbeddedOwnerSaveRefusal expected) =>
            !host.TryApplyEmbeddedClientFlush(peer.PlayerId, cp, sample, sid, null, out var why) && why == expected;
        Assert(Diagnose(null, needs, EmbeddedOwnerSaveRefusal.CheckpointPresence) &&
               Diagnose(noDeck, needs, EmbeddedOwnerSaveRefusal.DeckCoverage) &&
               player.Food != 71f && ship.RealPos.Equals(firstPos),
            "an exact local diagnostic distinguishes missing vessel or required deck without a write");
        var missing = Capture();
        missing.Vessels = missing.Vessels.Take(1).ToArray();
        missing.ScopedStamps = missing.ScopedStamps.Take(1).ToArray();
        Assert(!Apply(missing), "a valid subset of the leased boats is insufficient");
        var dup = Capture();
        dup.Vessels[1] = dup.Vessels[0]; dup.ScopedStamps[1] = dup.ScopedStamps[0];
        Assert(!Apply(dup), "repeated vessel cannot count in place of another");
        var wrongItem = Capture();
        wrongItem.SettledItems[0].VesselId = second.VesselId;
        Assert(!Apply(wrongItem), "an unrelated body-local frame cannot confirm a required deck item");
        var duplicateItem = Capture();
        duplicateItem.SettledItems = new[] { duplicateItem.SettledItems[0], duplicateItem.SettledItems[0] };
        Assert(!Apply(duplicateItem), "a duplicate deck item fails the entire cut");
        var old = Capture();
        old.SettledItems[0].ItemRevision--;
        Assert(!Apply(old), "stale item revision cannot acknowledge missing current data");
        old = Capture(); old.Vessels[0].Generation++;
        Assert(!Apply(old), "old berth or changed vessel generation cannot publish");
        old = Capture(); old.BubbleEpoch++;
        Assert(!Apply(old) && !host.ApplyDirectEmbeddedClientFlush(peer.PlayerId, Capture(), needs, sid + 1),
            "stale bubble or replaced session cannot publish");
        var superseded = Capture();
        var held = leases[0];
        superseded.ScopedStamps[0] = new ScopedPoseStamp(new ScopedLease(held.Holder, held.Vessel, held.Boat,
            held.Generation, held.Bubble, held.Epoch, held.Transfer + 1, held.SampleTick));
        Assert(!Apply(superseded), "same session, epoch and vessel generation do not excuse a different lease transfer");
        Assert(Diagnose(Capture(), new PlayerCharacterStateMsg { RecoveryEpoch = 444 }, EmbeddedOwnerSaveRefusal.CharacterRecovery) &&
               Diagnose(Capture(), new PlayerCharacterStateMsg { ConsumeEpoch = 444 }, EmbeddedOwnerSaveRefusal.CharacterConsumption) &&
               Diagnose(Capture(), new PlayerCharacterStateMsg { MushroomOperation = 444, MushroomRemaining = .25f },
                   EmbeddedOwnerSaveRefusal.CharacterMushroom) &&
               player.Food != 71f && ship.RealPos.Equals(firstPos),
            "the rejecting character subsystem is identified without applying the staged poses");

        var incompleteHeartbeat = Capture();
        incompleteHeartbeat.Tick = tick - 1;
        incompleteHeartbeat.SettledItems = Array.Empty<SettledItemPoseDto>();
        ScopedSend(host, sid, incompleteHeartbeat, stamps: incompleteHeartbeat.ScopedStamps);
        host.GetEmbeddedClientFlushCounters(peer.PlayerId, out long cpCount, out _);
        Assert(cpCount > 0 && !Apply(noDeck) && player.Food != 71f,
            "a real periodic checkpoint counter increase cannot confirm the exact final sample");
        var full = Capture();
        full.SettledItems = full.SettledItems.Concat(new[] { belt, nested, socket }.Select(i =>
            new SettledItemPoseDto { ItemId = i.ItemId, VesselId = ship.VesselId })).ToArray();
        Assert(Apply(full) && player.Food == 71f && deck.LocalPos.Equals(new Vector3(2, 1, -3)) &&
            deck.Health == 16f && deck.Amount == 2f && belt.Placement == ItemPlacementKind.PlayerBelt &&
            nested.ParentItemId == 99000 && socket.ParentItemId == 98999,
            "all owned poses applied; native consumption and other owners are not replayed");
        host.ExecuteAdminCommand("pause on");
        Assert(host.IsPaused && Apply(Capture()),
            "a fresh exact character capture can confirm unchanged ship and item state while the server is paused");
        var conflict = Capture(); conflict.Vessels[0].RudderInput = -.5f;
        Assert(Diagnose(conflict, needs, EmbeddedOwnerSaveRefusal.VesselOrder),
            "the local diagnostic distinguishes a same-tick vessel conflict without overwriting it");
        var itemConflict = Capture(); itemConflict.SettledItems[0].LocalPos = Vector3.zero;
        Assert(!Apply(itemConflict) && !deck.LocalPos.Equals(Vector3.zero), "same-tick deck conflict cannot overwrite");

        // A projected vanilla map can have an attached proxy but fail the
        // passive wall support check. The local cut must account for that
        // exact item without replacing its canonical body-local bytes.
        var wall = new ItemRecord { ItemId = 99115, PrefabIndex = 116, Placement = ItemPlacementKind.VesselDeck,
            VesselId = ship.VesselId, ItemRevision = 3, LocalPos = new Vector3(4f, 1f, -2f), Health = 98f, Amount = 2f,
            LastLoosePose = new ItemRecord.LoosePoseClock { BubbleId = bubble.BubbleId, Epoch = bubble.BubbleEpoch,
                Leader = peer.NetId, Revision = 3, SampleTick = tick, Attached = true } };
        host.Database.Items[wall.ItemId] = wall;
        tick += 10;
        needs.Food = 84f;
        var position = wall.LocalPos;
        var observed = position + new Vector3(.000012f, 0f, 0f);
        var rotation = new Quaternion(0f, 0f, 0f, -1f);
        long previousWallTick = wall.LastLoosePose.SampleTick;
        EmbeddedWallDeckRetention Witness(uint id, int prefab, Guid vessel, uint revision,
            Vector3 pos, Quaternion rot, float health = 98f, float amount = 2f)
                => new EmbeddedWallDeckRetention(id, prefab, vessel, revision, pos, rot, health, amount);
        var match = Witness(wall.ItemId, 116, ship.VesselId, 3, observed, rotation);
        bool Retain(BubbleCheckpointMsg cp, params EmbeddedWallDeckRetention[] evidence) =>
            host.ApplyDirectEmbeddedClientFlush(peer.PlayerId, cp, needs, sid, evidence);

        Assert(!Apply(Capture()) && !Retain(Capture(), match, match),
            "missing or duplicated local witness still fails complete deck coverage");
        Assert(!Retain(Capture(), Witness(wall.ItemId, 116, ship.VesselId, 2, observed, rotation)) &&
               !Retain(Capture(), Witness(wall.ItemId, 117, ship.VesselId, 3, observed, rotation)) &&
               !Retain(Capture(), Witness(wall.ItemId, 116, second.VesselId, 3, observed, rotation)),
            "wrong revision, prefab or vessel cannot account for this canonical map");
        Assert(!Retain(Capture(), Witness(wall.ItemId, 116, ship.VesselId, 3, position + Vector3.one, rotation)) &&
               !Retain(Capture(), Witness(wall.ItemId, 116, ship.VesselId, 3, observed, new Quaternion(0, 0, 1, 0))) &&
               !Retain(Capture(), Witness(wall.ItemId, 116, ship.VesselId, 3, observed, rotation, 1f)) &&
               !Retain(Capture(), Witness(wall.ItemId, 116, ship.VesselId, 3, observed, rotation, amount: 1f)),
            "a moved map or changed item meters cannot be silently retained");
        var alreadySupplied = Capture();
        alreadySupplied.SettledItems = alreadySupplied.SettledItems.Concat(new[] { new SettledItemPoseDto
        {
            ItemId = wall.ItemId, VesselId = ship.VesselId, ItemRevision = 3, LocalPos = position,
            LocalRot = Quaternion.identity, Health = wall.Health, Amount = wall.Amount
        } }).ToArray();
        Assert(!Retain(alreadySupplied, match), "a retained replica cannot also supply a pose");
        var futureWall = wall.LastLoosePose;
        futureWall.SampleTick = tick + 1;
        wall.LastLoosePose = futureWall;
        Assert(!Retain(Capture(), match), "a newer authoritative wall cut cannot be accounted for by an older sample");
        futureWall.SampleTick = previousWallTick;
        wall.LastLoosePose = futureWall;
        host.EmbeddedOwnerPlayerId = Guid.Empty;
        Assert(!Retain(Capture(), match), "only a bound Embedded owner can submit the in-process evidence");
        host.EmbeddedOwnerPlayerId = peer.PlayerId;
        wall.Placement = ItemPlacementKind.PlayerBelt;
        Assert(!Retain(Capture(), match), "a retained wall observation does not replace another subsystem's custody");
        wall.Placement = ItemPlacementKind.VesselDeck;
        Assert(player.Food == 71f && wall.LocalPos.Equals(position) && wall.LastLoosePose.SampleTick == previousWallTick,
            "none of the rejected evidence touched character or wall state");
        Assert(Retain(Capture(), match) && player.Food == 84f && wall.LocalPos.Equals(position) &&
            wall.LocalRot.Equals(Quaternion.identity) && wall.Health == 98f && wall.Amount == 2f &&
            wall.ItemRevision == 3 && wall.LastLoosePose.SampleTick == previousWallTick,
            "the exact stationary map counts for the cut without changing any canonical wall facts");
    }

    private sealed class ThrowingOwnedMenuTransport : MainMenuExitTransport, IDisposable
    {
        internal int DisposeCalls;
        public void Dispose() { DisposeCalls++; throw new IOException("injected owned transport dispose"); }
    }

    private static void TestOwnedMenuDispose(string root)
    {
        var cfg = new ServerConfig { WorldId = "embedded-owned-dispose", UseRealStarterWorld = false };
        string world = Path.Combine(root, cfg.WorldId);
        var transport = new ThrowingOwnedMenuTransport();
        var host = new WorldServerHost(world, transport, cfg);
        try { host.Dispose(); throw new Exception("injected dispose fault was swallowed"); }
        catch (IOException e) when (e.Message == "injected owned transport dispose") { }
        host.Dispose();
        Assert(transport.DisposeCalls == 1, "failed transport disposal is never retried");
        using var reopened = new WorldServerHost(world, new MainMenuExitTransport(), cfg);
        Assert(reopened.Database.WorldId == cfg.WorldId, "the world lock was released even when transport disposal failed");
    }

    private static void TestEmbeddedMainMenuExitSaveBeforeDrain(string tempRoot)
    {
        TestExactEmbeddedFinalSample(tempRoot);
        TestOwnedMenuDispose(tempRoot);
        string world = Path.Combine(tempRoot, "embedded-menu-exit");
        var cfg = new ServerConfig { WorldId = "embedded-menu-exit", UseRealStarterWorld = false, PauseWhenEmpty = false };
        var admission = new MainMenuExitTransport();
        using (var preparing = new WorldServerHost(world + "-admission", admission, cfg))
        {
            preparing.OnPeerConnected(1, "existing");
            Assert(preparing.TryPrepareMenuStop() && !preparing.TryPrepareMenuStop() && !preparing.IsDraining,
                "one reversible stop may own the final exchange");
            preparing.OnPeerConnected(2, "127.0.0.1:7777");
            Assert(preparing.ConnectedPeerCount == 1 && admission.Disconnects == 1,
                "a new loopback peer cannot enter during a stop");
            preparing.CancelMenuStop();
            preparing.OnPeerConnected(3, "new");
            Assert(!preparing.PreparingStop && preparing.ConnectedPeerCount == 2,
                "reversible failure reopens admission and retains the original connection");
            preparing.SetSessionLocked(true);
            Assert(preparing.TryPrepareMenuStop(), "a locked world can also be saved");
            preparing.CancelMenuStop();
            Assert(preparing.IsSessionLocked, "cancelling the stop cannot unlock an operator lock");
        }
        string slots = Directory.CreateDirectory(Path.Combine(tempRoot, "embedded-menu-test-slots")).FullName;
        string slotPath = Path.Combine(slots, "slot7.save");
        byte[] CompressedSlot(byte seed)
        {
            using var output = new MemoryStream();
            using (var gzip = new GZipStream(output, CompressionLevel.NoCompression, leaveOpen: true))
            {
                byte[] payload = Enumerable.Repeat(seed, 192).ToArray();
                gzip.Write(payload, 0, payload.Length);
            }
            return output.ToArray();
        }
        byte[] originalSlot = CompressedSlot(1);
        byte[] competingSlot = CompressedSlot(2);
        byte[] projectedSlot = CompressedSlot(3);
        byte[] originalBackup = CompressedSlot(4);
        byte[] expectedSlot = originalSlot;
        File.WriteAllBytes(slotPath, originalSlot);
        File.WriteAllBytes(slotPath + ".bak", originalBackup);
        using var sha = SHA256.Create();
        string currentOverlay = AtomicSaveFile.VanillaCargoCheckpointPath(slotPath, sha.ComputeHash(originalSlot));
        string shadow = AtomicSaveFile.VanillaCargoCheckpointPath(slotPath, sha.ComputeHash(projectedSlot));
        string otherSlotOverlay = AtomicSaveFile.VanillaCargoCheckpointPath(Path.Combine(slots, "slot70.save"), sha.ComputeHash(projectedSlot));
        string overlayBackup = shadow + ".bak";
        string customFile = slotPath + ".coopsave-not-a-digest";
        byte[] overlay = CompressedSlot(5);
        foreach (string file in new[] { currentOverlay, shadow, otherSlotOverlay, overlayBackup, customFile })
            File.WriteAllBytes(file, overlay);
        Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slotPath) == currentOverlay,
            "fixture must have a current cargo save and a stale overlay that matches the future export");
        bool UnrelatedFilesPreserved() => new[] { otherSlotOverlay, overlayBackup, customFile }
            .All(file => File.ReadAllBytes(file).SequenceEqual(overlay));
        AtomicSaveFile.PreparedSlot StageSlot() => AtomicSaveFile.PreparedSlot.Stage(slotPath,
            keepPersonalBytes: true, source =>
            {
                Assert(source != null && source.SequenceEqual(expectedSlot), "projection must use the captured source");
                return projectedSlot;
            }, preserveBackup: false);
        bool UnchangedFiles() => File.ReadAllBytes(slotPath).SequenceEqual(expectedSlot) &&
            File.ReadAllBytes(slotPath + ".bak").SequenceEqual(originalBackup) &&
            File.ReadAllBytes(currentOverlay).SequenceEqual(overlay) && File.ReadAllBytes(shadow).SequenceEqual(overlay) &&
            UnrelatedFilesPreserved() &&
            Directory.GetFiles(slots, "slot7.save.coop-retired-*").Length == 0 &&
            Directory.GetFiles(slots, "slot7.save.*.tmp").Length == 0;
        var plugin = new FinalDrainProbePlugin();
        var transport = new MainMenuExitTransport();
        Guid vesselId;
        long parkedAt = 0;
        double parkedHours = 0;
        int writes = 0;
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            Assert(!host.TrySaveAndDrainEmbeddedForMenu(null, out _),
                "a VPS / standalone server must never take this exit path");
            host.EmbeddedOwnerPlayerId = Guid.NewGuid();
            var vessel = host.Database.AddStarterVessel(101, new Vector3(10f, 0f, 10f));
            vesselId = vessel.VesselId;
            var old = host.WriteEmbeddedCheckpoint();
            vessel.RealPos = new Vector3(21f, 0f, 34f);
            vessel.SimState = VesselSimState.Simulated;
            vessel.AssignedBubbleId = 3;
            parkedHours = ModStateStore.TotalGameHours(host.Database.GameDay, host.Database.TimeOfDay);
            host.Database.Items[99900] = new ItemRecord
            {
                ItemId = 99900, PrefabIndex = 5, Placement = ItemPlacementKind.PlayerHand,
                HolderPlayerId = Guid.NewGuid(), LastConfirmedKind = SupportAnchorKind.Vessel,
                LastConfirmedVesselId = vesselId, LastConfirmedPos = new Vector3(1f, 2f, 3f),
                LastConfirmedRot = Quaternion.identity,
            };
            host.OnPeerConnected(1, "first");
            host.OnPeerConnected(2, "second");
            host.RegisterServerPlugin(plugin);
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                writes++;
                throw new IOException("injected menu checkpoint failure");
            };

            Assert(!host.TrySaveAndDrainEmbeddedForMenu(() => throw new Exception("projection must not run"),
                    out string diskError) && diskError.Contains("injected menu checkpoint failure") &&
                !host.IsDraining && host.ConnectedPeerCount == 2 && transport.Disconnects == 0 && plugin.ShutdownCount == 0,
                "failed publication must not stop or disconnect the world");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var previous, out _, out var prevManifest) &&
                prevManifest.Generation == old.Generation && previous.Vessels[vesselId].RealPos.x == 10f,
                "failed publication must retain the old readable checkpoint");

            host.Checkpoints.BeforeCurrentManifestPublishForTest = () => writes++;
            Assert(!host.TrySaveAndDrainEmbeddedForMenu(() => throw new IOException("injected vanilla projection failure"),
                    out string projectionError) && projectionError.Contains("injected vanilla projection failure") &&
                !host.IsDraining && host.ConnectedPeerCount == 2 && transport.Disconnects == 0 && plugin.ShutdownCount == 0,
                "optional vanilla projection failure must leave the session live too");

            int finalWrites = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                writes++;
                if (++finalWrites == 2)
                {
                    Assert(Directory.GetFiles(slots, "slot7.save.*.tmp").Length == 1 &&
                        File.ReadAllBytes(slotPath).SequenceEqual(originalSlot), "the projected slot must be staged, not published");
                    throw new IOException("injected final parked checkpoint failure");
                }
            };
            Assert(!host.TrySaveAndDrainEmbeddedForMenu(StageSlot, out string parkedError)
                && parkedError.Contains("injected final parked checkpoint failure") && finalWrites == 2 && UnchangedFiles() &&
                !host.IsDraining && host.ConnectedPeerCount == 2 && transport.Disconnects == 0 &&
                vessel.SimState == VesselSimState.Simulated && vessel.AssignedBubbleId == 3 && vessel.ParkedAtUtcMs == 0 &&
                !host.ModApi.HasParkedVessel(vesselId), "failed stop generation must not park a live ship or disconnect its crew");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var continuing, out _, out _) &&
                continuing.Vessels[vesselId].ParkedAtUtcMs == 0 && !new ModStateStore(continuing).HasParkedVessel(vesselId),
                "failed stop keeps the last unparked checkpoint, without a premature offline clock");

            // Same slot, same AppData, independent native save as seen from this export.
            // Change the real file after Stage, before the parked-generation publish returns.
            // Give the replacement the same timestamp and length; only its bytes changed.
            int conflictWrites = 0;
            DateTime originalWriteTime = File.GetLastWriteTimeUtc(slotPath);
            string RollingBackup(int index) => Path.Combine(slots, "slot7_backup" + index + ".save");
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                writes++;
                if (++conflictWrites != 2) return;
                Assert(Directory.GetFiles(slots, "slot7.save.*.tmp").Length == 1, "the native save must race after staging");
                AtomicSaveFile.WriteWorld(slotPath, RollingBackup, stream => stream.Write(competingSlot, 0, competingSlot.Length));
                File.SetLastWriteTimeUtc(slotPath, originalWriteTime);
                Assert(competingSlot.Length == originalSlot.Length && File.GetLastWriteTimeUtc(slotPath) == originalWriteTime,
                    "the replacement must be indistinguishable by size / timestamp alone");
                expectedSlot = competingSlot;
            };
            Assert(!host.TrySaveAndDrainEmbeddedForMenu(StageSlot, out string conflictError) &&
                conflictWrites == 3 && conflictError.Contains(AtomicSaveFile.PreparedSlot.StaleSlotMessage) &&
                UnchangedFiles() && File.ReadAllBytes(RollingBackup(1)).SequenceEqual(originalSlot) &&
                !host.IsDraining && host.ConnectedPeerCount == 2 && transport.Disconnects == 0 && plugin.ShutdownCount == 0 &&
                vessel.SimState == VesselSimState.Simulated && vessel.AssignedBubbleId == 3 && vessel.ParkedAtUtcMs == 0,
                "a native save made after staging must keep its primary and both backup schemes, with no exit: " + conflictError);
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var afterConflict, out _, out _) &&
                !new ModStateStore(afterConflict).HasParkedVessel(vesselId) && afterConflict.Vessels[vesselId].ParkedAtUtcMs == 0,
                "a stale slot publication must restore the live checkpoint");

            // Windows denies Replace on an open slot without delete sharing. Platforms
            // without mandatory locks exercise the same failure by removing only our candidate.
            void FailSlotRename(bool failRestore)
            {
                int count = 0;
                using var lockSlot = Environment.OSVersion.Platform == PlatformID.Win32NT
                    ? new FileStream(slotPath, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
                host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
                {
                    writes++;
                    if (++count == 2 && lockSlot == null) File.Delete(Directory.GetFiles(slots, "slot7.save.*.tmp").Single());
                    if (failRestore && count == 3) throw new IOException("injected continuing checkpoint failure");
                };
                Assert(!host.TrySaveAndDrainEmbeddedForMenu(StageSlot, out string reason) &&
                    count == 3 && reason.Contains(slotPath) && UnchangedFiles() && !host.IsDraining &&
                    host.ConnectedPeerCount == 2 && transport.Disconnects == 0 && plugin.ShutdownCount == 0 &&
                    vessel.SimState == VesselSimState.Simulated && vessel.AssignedBubbleId == 3 &&
                    vessel.ParkedAtUtcMs == 0 && !host.ModApi.HasParkedVessel(vesselId),
                    "a real rename failure must leave the slot and backup unchanged and the host fully live: " + reason);
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var current) &&
                    (saved.Vessels[vesselId].ParkedAtUtcMs != 0) == failRestore &&
                    new ModStateStore(saved).HasParkedVessel(vesselId) == failRestore &&
                    (!failRestore || (reason.Contains("generation " + current.Generation) &&
                        reason.Contains("injected continuing checkpoint failure"))),
                    "restore a continuing checkpoint or identify the exact durable stop generation: " + reason);
            }
            FailSlotRename(false);
            FailSlotRename(true);

            host.Checkpoints.BeforeCurrentManifestPublishForTest = () => writes++;
            bool projected = false;
            transport.OnDisconnect = () =>
            {
                Assert(projected && File.ReadAllBytes(slotPath).SequenceEqual(projectedSlot) &&
                    File.ReadAllBytes(slotPath + ".bak").SequenceEqual(originalBackup),
                    "a peer was disconnected before configured export and backup preservation");
                Assert(AtomicSaveFile.ResolveVanillaSlotReadPath(slotPath) == slotPath &&
                    !File.Exists(shadow) && !File.Exists(currentOverlay) &&
                    Directory.GetFiles(slots, "slot7.save.coop-retired-*").Length == 0 &&
                    UnrelatedFilesPreserved(), "the successful saved slot must be the one the game can reload");

                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var final, out _, out _) &&
                       final.Vessels[vesselId].SimState == VesselSimState.Parked &&
                       final.Vessels[vesselId].AssignedBubbleId == 0 && final.Vessels[vesselId].ParkedAtUtcMs > 0 &&
                       new ModStateStore(final).HasParkedVessel(vesselId),
                       "both park clocks must be durable before any disconnect");
                parkedAt = final.Vessels[vesselId].ParkedAtUtcMs;
            };
            Assert(host.TrySaveAndDrainEmbeddedForMenu(() =>
                {
                    Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
                        manifest.Generation > old.Generation && saved.Vessels[vesselId].RealPos.x == 21f,
                        "the current world must be readable before disconnect");
                    Assert(host.ConnectedPeerCount == 2 && transport.Disconnects == 0 && plugin.ShutdownCount == 0,
                        "checkpoint and export must complete while clients and plugins are still live");
                    projected = true;
                    return StageSlot();
                }, out string exitError) && exitError == "" && projected &&
                host.IsDraining && host.ConnectedPeerCount == 0 && transport.Disconnects == 2 &&
                plugin.ShutdownCount == 1 && vessel.ParkedAtUtcMs == parkedAt,
                "successful close must disconnect everyone after saving");
            Assert(host.TryFinalizeShutdown(out _) && writes == 15, "normal stop must not re-open final writes after commit");
        }

        Assert(writes == 15 && plugin.ShutdownCount == 1, "Dispose must not repeat checkpoint or shutdown");
        using var reopened = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(reopened.Database.Vessels[vesselId].RealPos.x == 21f &&
            reopened.Database.Items[99900].Placement == ItemPlacementKind.VesselDeck &&
            reopened.Database.Items[99900].VesselId == vesselId,
            "restart must retain the saved world and release old hands onto their last confirmed support");
        reopened.ModApi.ClearVesselParked(vesselId, parkedHours + 2.0, parkedAt + 9000L,
            out double gameElapsed, out double realElapsed);
        Assert(gameElapsed == 2.0 && realElapsed == 9.0, "wake after restarting must recover game and wall clocks");
        TestEmbeddedMenuWithOpenDice(tempRoot);
    }

    private static void TestEmbeddedMenuWithOpenDice(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "embedded-menu-open-dice");
        var cfg = new ServerConfig { WorldId = "embedded-menu-open-dice", UseRealStarterWorld = false };
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), crewId = Guid.NewGuid();
        var tx = new MainMenuExitTransport();
        using (var host = new WorldServerHost(world, tx, cfg))
        {
            host.EmbeddedOwnerPlayerId = a;
            host.OnPeerConnected(1, "owner");
            var crew = new CrewRecord { CrewId = crewId, LeaderPlayerId = a, IsExplicitTeam = true, UseSharedTreasury = true };
            crew.MemberPlayerIds.AddRange(new[] { a, b });
            host.Database.Crews[crewId] = crew;
            host.Database.GetOrCreatePlayer(a, "A", "").CrewId = crewId;
            host.Database.GetOrCreatePlayer(b, "B", "").CrewId = crewId;
            crew.Treasury[0] = 50;
            Assert(host.Economy.TryFundDiceEscrow(Guid.NewGuid(), 0, 10, new[] { a, b },
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), "seed an ordinary funded round");
            ulong cut = host.Database.LastOperationId;
            int writes = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () => writes++;
            Assert(!host.TrySaveAndDrainEmbeddedForMenu(() => throw new Exception("export must not run"), out string reason) &&
                reason == WorldServerHost.PendingDiceExportMessage && writes == 0 && host.Database.LastOperationId == cut &&
                crew.Treasury[0] == 30 && host.Economy.HasUnsettledDiceEscrow() && tx.Disconnects == 0 &&
                !host.IsDraining && host.ConnectedPeerCount == 1,
                "a configured vanilla export explains active stakes without refunding or leaving the session");

            Assert(host.TrySaveAndDrainEmbeddedForMenu(null, out _) && writes == 1 && tx.Disconnects == 1 &&
                !host.Economy.HasUnsettledDiceEscrow() && crew.Treasury[0] == 50,
                "a world without vanilla export can stop after its checkpoint and refund normally");
        }
        using var restarted = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(restarted.Database.Crews[crewId].Treasury[0] == 50 && !restarted.Economy.HasUnsettledDiceEscrow(),
            "a restart never refunds the already resolved round twice");
    }

    private class MainMenuExitTransport : IWorldServerTransport
    {
        public int Disconnects;
        public Action OnDisconnect;
        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg) { }
        public void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload) { }
        public void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload) { }
        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail)
        {
            OnDisconnect?.Invoke();
            Disconnects++;
        }
    }

    private sealed class FinalDrainProbePlugin : ISailwindServerPlugin
    {
        public int ShutdownCount;
        public ISailwindServerContext Context;
        public int TargetServerPluginApiVersion => 3;
        public string PluginGuid => "com.smoke.finaldrain";
        public string DisplayName => "Final drain probe";
        public string Version => "1.0.0";
        public void Initialize(ISailwindServerContext context) { Context = context; }
        public void Shutdown() => ShutdownCount++;
        public void OnServerTick(long serverTick, double deltaSeconds) { }
        public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
        public void OnPeerJoined(PeerSessionSnapshot peer) { }
        public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }
        public bool OnConsoleOrAdminCommand(AdminCommandContext cmd) => false;
        public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();
    }
}
