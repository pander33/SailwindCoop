using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestHostExactResumeGate(string root)
    {
        using var a = new TestUdpClient { SupportsInteractiveSpawn = true };
        using var b = new TestUdpClient { SupportsInteractiveSpawn = true };
        string worldId = Guid.NewGuid().ToString("N"), path = Path.Combine(root, "resume-gate");
        Directory.CreateDirectory(path);
        var config = new ServerConfig { WorldId = worldId, Port = 0, ImportOwnerPlayerId = a.Identity.PlayerId,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice };
        var db = WorldDatabase.CreateDefault(worldId);
        db.IsNewWorld = false;
        db.ImportedCurrencyClaimed = true;
        db.PersistSpawnSidecar();
        Guid escrow = Guid.NewGuid();
        db.Crews[escrow] = new CrewRecord { CrewId = escrow, Name = "Pending import", IsExplicitTeam = true };
        var saved = new PlayerRecord { PlayerId = a.Identity.PlayerId, SupportPos = new Vector3(-11822f, 3f, 4441f),
            SupportRot = new Quaternion(0f, .6f, 0f, .8f), Food = 74f };
        VanillaOwnerImport.Capture(db, saved, Array.Empty<MissionEntry>(), privateWallet: true,
            pendingAssetCrewId: escrow, hostResume: true);
        using (var checkpoint = new CheckpointWriter(path))
        {
            checkpoint.EnsureTemplate(System.Text.Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n"), overwrite: true);
            checkpoint.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        using var udp = new LiteNetLibWorldTransport(10, 10000);
        Assert(udp.Start("127.0.0.1", 0, 4), "resume gate bind");
        using var host = new WorldServerHost(path, udp, config);
        a.Connect(udp.BoundPort, worldId, "Owner");
        b.Connect(udp.BoundPort, worldId, "Guest");
        PumpUntilAll(() => a.Peer.ConnectionState == LiteNetLib.ConnectionState.Connected &&
            b.Peer.ConnectionState == LiteNetLib.ConnectionState.Connected, 5000, host, a, b);
        a.SendHello(worldId, "Owner", host.Checkpoints.TemplateSha256);
        PumpUntilAll(() => a.BootstrapEnds == 1 || a.ReceivedSpawnOptions.Count > 0, 5000, host, a, b);
        Assert(a.ReceivedSpawnOptions.Count == 0 && a.BootstrapEnds == 1,
            "T08 owner must enter bootstrap without an interactive spawn request");
        var owner = host.Database.Players[a.Identity.PlayerId];
        Assert(owner.HasCompletedInitialSpawn && owner.SupportPos.Equals(saved.SupportPos) &&
            owner.SupportRot.Equals(saved.SupportRot) && owner.Food == 74f, "owner bootstrap location/profile did not match private save");
        b.SendHello(worldId, "Guest", host.Checkpoints.TemplateSha256);
        PumpUntilAll(() => b.ReceivedSpawnOptions.Count == 1 || b.BootstrapBegins != 0, 5000, host, a, b);
        Assert(b.ReceivedSpawnOptions.Count == 1 && b.BootstrapBegins == 0 &&
            !host.Database.Players[b.Identity.PlayerId].HasCompletedInitialSpawn,
            "guest must still choose and must not consume owner resume");
    }

    private static void TestHostExactResume(string root)
    {
        foreach (bool aboard in new[] { false, true })
        {
            string path = Path.Combine(root, aboard ? "exact-resume-v" : "exact-resume-s");
            Directory.CreateDirectory(path);
            var db = WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
            db.IsNewWorld = false;
            db.ImportedCurrencyClaimed = true;
            db.Vessels.Clear();
            db.VesselByBoatIndex.Clear();
            Guid ownerId = Guid.NewGuid(), vesselId = Guid.NewGuid(), escrowId = Guid.NewGuid();
            var escrow = new CrewRecord { CrewId = escrowId, Name = "Pending import", IsExplicitTeam = true };
            db.Crews[escrowId] = escrow;
            var vessel = new VesselRecord { VesselId = vesselId, BoatIndex = 5, OwnerCrewId = escrowId,
                OriginalOwnerPlayerId = escrowId, RealPos = new Vector3(755f, 4f, -880f), Rot = Quaternion.identity };
            db.Vessels[vesselId] = vessel;
            db.VesselByBoatIndex[vessel.BoatIndex] = vesselId;
            escrow.OwnedVesselIds.Add(vesselId);
            var imported = new PlayerRecord { PlayerId = ownerId, SupportKind = aboard ? SupportAnchorKind.Vessel : SupportAnchorKind.Shore,
                SupportVesselId = aboard ? vesselId : Guid.Empty, SupportBoatIndex = aboard ? vessel.BoatIndex : (ushort)0,
                SupportPos = aboard ? new Vector3(2f, 3f, -5f) : new Vector3(755f, 2f, -880f),
                SupportRot = new Quaternion(0f, .6f, 0f, .8f), Food = 74f, Currencies = new[] { 777, 0, 0, 0 } };
            VanillaOwnerImport.Capture(db, imported, Array.Empty<MissionEntry>(), privateWallet: true,
                pendingAssetCrewId: escrowId, hostResume: true);
            Assert(db.Sidecars["vanilla_owner"][0] == 5, "the bound-resume carrier must not be readable as an old ordinary private import");
            var owner = db.GetOrCreatePlayerWithOptions(ownerId, "Owner", "", false, true);
            using var checkpoints = new CheckpointWriter(path);
            checkpoints.AcquireWorldLock();
            checkpoints.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            using (var wal = new WalJournal(path))
            {
                wal.OpenAndScan(0, out _);
                var e = new EconomyEngine(db, wal, new ReceiptCache());
                Assert(e.CompleteInitialPlayerSpawn(ownerId, 0, 0, Guid.Empty, 2, out bool created, out _,
                    claimPrivateImport: true), "owner resume accepted");
                Assert(!created && db.Vessels.Count == 1 && db.Vessels[vesselId].OwnerCrewId == owner.CrewId,
                    "resume never creates a starter vessel or drops the imported vessel");
                Assert(owner.HasCompletedInitialSpawn && owner.SupportKind == imported.SupportKind &&
                    owner.SupportVesselId == imported.SupportVesselId && owner.SupportBoatIndex == imported.SupportBoatIndex &&
                    owner.SupportPos.Equals(imported.SupportPos) && owner.SupportRot.Equals(imported.SupportRot) &&
                    owner.Currencies[0] == 777 && owner.Food == 74f && !VanillaOwnerImport.HasPending(db),
                    "exact imported owner support and profile restored in one spawn");
                owner.SupportPos = new Vector3(1f, 2f, 3f);
                Assert(e.CompleteInitialPlayerSpawn(ownerId, 0, 2, Guid.Empty, 3, out _, out _, claimPrivateImport: true) &&
                    owner.SupportPos.Equals(new Vector3(1f, 2f, 3f)), "returning spawn must not reset newer support");
            }
            Assert(checkpoints.TryLoadLatestValid(out var reboot, out _, out var manifest), "resume fixture checkpoint");
            using var replayWal = new WalJournal(path);
            replayWal.OpenAndScan(manifest.LastOperationId, out var replay);
            var recovered = new EconomyEngine(reboot, replayWal, new ReceiptCache());
            foreach (var entry in replay) recovered.ApplyWalReplay(entry);
            Assert(reboot.Players[ownerId].SupportKind == imported.SupportKind &&
                reboot.Players[ownerId].SupportPos.Equals(imported.SupportPos) && reboot.Players[ownerId].SupportRot.Equals(imported.SupportRot) &&
                reboot.Players[ownerId].SupportVesselId == imported.SupportVesselId &&
                reboot.Vessels.Count == 1 && !VanillaOwnerImport.HasPending(reboot), "exact support survives WAL replay");
        }
    }

    private static void TestVanillaOwnerImportClaim(string tempRoot)
    {
        const string privateName = "owner-import-fixture";
        var db = WorldDatabase.CreateDefault(privateName);
        Guid guestId = Guid.Parse("81319b08-165f-4ecf-8f0f-410494e5ed77");
        Guid ownerId = Guid.Parse("f2b74241-fc40-47c6-9613-ab94dbd69bed");
        var profile = new PlayerRecord { Food = 74f, Water = 69f, Sleep = 55f, Vitamins = 81f,
            Protein = 82f, Alcohol = 0.1f, CurrentCurrency = 2, LastVisitedPort = 6 };
        profile.Reputation[7] = 77;
        const uint beltId = 1234;
        profile.BeltItemIds[1] = beltId;
        db.Items[beltId] = new ItemRecord { ItemId = beltId, PrefabIndex = 5, SlotKey = 1, Placement = ItemPlacementKind.PlayerBelt };
        var importedJournal = new[]
        {
            new MissionEntry { MissionIndex = 2, GoodCount = 8 },
            new MissionEntry { MissionIndex = 3, GoodCount = 12 },
        };
        // Early private-sidecar checkpoints had this duplicate in the public
        // spawn template. The canonical private profile, not a guest, owns it.
        db.ImportedPlayerReputation[0] = 45;
        profile.Reputation[0] = 45;
        // Prior version stored the imported PlayerRecord immediately after a
        // one-byte version; exercise compatibility and quarantine its duplicated
        // public reputation, while retries will write the new bound format.
        using (var v1 = new MemoryStream())
        using (var writer = new BinaryWriter(v1))
        {
            writer.Write((byte)1);
            WorldDatabase.WritePlayer(writer, profile, version: 5);
            writer.Write((byte)importedJournal.Length);
            foreach (MissionEntry entry in importedJournal) WorldDatabase.WriteSavedMission(writer, entry);
            db.Sidecars["vanilla_owner"] = v1.ToArray();
        }
        var config = ServerConfig.FromJson(new ServerConfig { ImportOwnerPlayerId = ownerId }.ToJson());
        Assert(config.ImportOwnerPlayerId == ownerId && new ServerConfig().ImportOwnerPlayerId == Guid.Empty,
            "Explicit owner UUID configuration must round-trip and remain opt-in");

        string world = Path.Combine(tempRoot, privateName);
        using var checkpoints = new CheckpointWriter(world);
        checkpoints.AcquireWorldLock();
        var guest = db.GetOrCreatePlayerWithOptions(guestId, "Guest", "", false, true);
        var owner = db.GetOrCreatePlayerWithOptions(ownerId, "Owner", "", false, true);
        db.Crews[owner.CrewId].SavedMissions.Add(new MissionEntry { MissionIndex = 3, GoodCount = 99 });
        checkpoints.WriteCheckpoint(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        using (var wal = new WalJournal(world))
        {
            wal.OpenAndScan(0, out _);
            var engine = new EconomyEngine(db, wal, new ReceiptCache());
            Assert(engine.CompleteInitialPlayerSpawn(guestId, 0, 0, Guid.Empty, 10, out _, out _, preserveExistingWorldSpawn: true),
                "Guest world spawn should be unchanged");
            var guestView = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(guestId, 1));
            Assert(guest.Food == 100f && guest.Reputation[0] == 0 && guest.Reputation[7] == 0 && guest.BeltItemIds[1] == 0 &&
                   guestView.Items.All(i => i.ItemId != beltId),
                "The first visitor must not claim or see private owner import fields");
            Assert(engine.CompleteInitialPlayerSpawn(ownerId, 0, 1, Guid.Empty, 11, out _, out _, claimPrivateImport: true),
                "The explicitly configured owner should claim their import");
            Assert(owner.Food == 74f && owner.CurrentCurrency == 2 && owner.LastVisitedPort == 6 &&
                   owner.Reputation[0] == 45 && owner.Reputation[7] == 77 && owner.BeltItemIds[1] == beltId &&
                   db.Crews[owner.CrewId].SavedMissions.Any(m => m.MissionIndex == 2 && m.GoodCount == 8) &&
                   db.Crews[owner.CrewId].SavedMissions.Any(m => m.MissionIndex == 3 && m.GoodCount == 99),
                "Claimed profile, belt or non-conflicting mission is incomplete");
            Assert(VanillaOwnerImport.HasPending(db) && !engine.TryCompletePendingVanillaOwnerImport(ownerId, 12) &&
                   !engine.TryCompletePendingVanillaOwnerImport(guestId, 12),
                "Conflict must remain private and must not generate a no-op WAL record");
            engine.SyncCrewMissions(ownerId, owner.CrewId, new[] { importedJournal[0] }, 13);
            owner.Food = 92f;
            owner.Reputation[0] = 63;
            Assert(engine.TryCompletePendingVanillaOwnerImport(ownerId, 14) &&
                   db.Crews[owner.CrewId].SavedMissions.Any(m => m.MissionIndex == 3 && m.GoodCount == 12) &&
                   owner.Food == 92f && owner.Reputation[0] == 63 && !VanillaOwnerImport.HasPending(db),
                "Resolving a mission conflict must not repeat the profile import");
        }

        Assert(checkpoints.TryLoadLatestValid(out var reboot, out _, out var manifest), "Could not reload the pre-claim fixture");
        using var recoveredWal = new WalJournal(world);
        recoveredWal.OpenAndScan(manifest.LastOperationId, out var replay);
        var recoveredEngine = new EconomyEngine(reboot, recoveredWal, new ReceiptCache());
        foreach (var record in replay) recoveredEngine.ApplyWalReplay(record);
        Assert(reboot.Players[guestId].BeltItemIds[1] == 0 &&
               reboot.Players[ownerId].BeltItemIds[1] == beltId &&
               reboot.Items[beltId].HolderPlayerId == ownerId && !VanillaOwnerImport.HasPending(reboot) &&
               reboot.Players[guestId].Reputation[0] == 0 && reboot.Players[ownerId].Reputation[0] == 45 &&
               reboot.Crews[reboot.Players[ownerId].CrewId].SavedMissions
                   .OrderBy(m => m.MissionIndex).Select(m => m.GoodCount).SequenceEqual(new[] { 8, 12 }),
            "Claim and subsequent conflict resolution must replay together exactly once");
    }
}
