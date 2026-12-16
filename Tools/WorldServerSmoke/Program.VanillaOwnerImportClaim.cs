using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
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
