using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Security.Cryptography;
using SailwindCoop.Server;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPortableOwnerTransfer(string root)
    {
        const DurableWorldFeatures features = DurableWorldFeatures.RescueV1 | DurableWorldFeatures.NativeLampSocketsV1;
        string world = Path.Combine(root, "private-owner-world");
        string output = Path.Combine(root, "owner-copy.json");
        string extra = Path.Combine(root, "unexpected-owner-copy.json");
        Guid id = Guid.NewGuid(), otherId = Guid.NewGuid();
        var db = WorldDatabase.CreateDefault("private-owner");
        db.InitializeDurableCommandWorld(features);
        var cfg = new ServerConfig { WorldId = db.WorldId, ImportOwnerPlayerId = id, DurableCommandWorld = true };
        var ship = db.AddStarterVessel(10, new Vector3(12, 0, 7));
        var player = db.GetOrCreatePlayer(id, "private-name", "private-avatar");
        var other = db.GetOrCreatePlayer(otherId, "third-party", "");
        other.Currencies[0] = 876543;
        player.Currencies[1] = 1200;
        player.PersonalReserve[1] = 13;
        player.Food = 71;
        player.TobaccoBrown = 0.25f;
        player.Reputation[2] = 942;
        player.SupportPos = new Vector3(0, 2, 1);
        player.SupportKind = SupportAnchorKind.Vessel;
        player.SupportVesselId = ship.VesselId;
        player.SupportBoatIndex = ship.BoatIndex;
        ship.OwnerCrewId = player.CrewId;
        ship.OriginalOwnerPlayerId = id;
        ship.PrivateControls = true;
        db.Crews[player.CrewId].OwnedVesselIds.Add(ship.VesselId);
        player.BeltItemIds[3] = 71;
        db.Items[71] = new ItemRecord
        {
            ItemId = 71, PrefabIndex = 10, Placement = ItemPlacementKind.PlayerBelt,
            HolderPlayerId = id, OwnerPlayerId = id, AccessMode = ItemAccessMode.Personal, SlotKey = 3,
            LocalPos = new Vector3(200000, 1, 0), ExtraValues = new float[] { 4, 3, 2, 1, 0 },
        };
        db.Items[72] = new ItemRecord { ItemId = 72, PrefabIndex = 10, Placement = ItemPlacementKind.WorldShore,
            OwnerPlayerId = otherId, AccessMode = ItemAccessMode.Personal, Amount = 1234567 };
        db.Items[73] = new ItemRecord { ItemId = 73, PrefabIndex = 10, Placement = ItemPlacementKind.VesselDeck,
            VesselId = ship.VesselId, OwnerCrewId = player.CrewId, AccessMode = ItemAccessMode.Crew, MissionIndex = 1 };
        db.Crews[player.CrewId].SavedMissions.Add(new MissionEntry
        {
            MissionIndex = 1, OriginPort = 2, DestinationPort = 3, GoodPrefabIndex = 10,
            GoodCount = 2, TotalPrice = 580, Distance = 15f, DeliveredGoods = 1, DueDay = 9,
        });
        db.OwnedHouses[201] = player.CrewId;
        db.PersistHousesSidecar();
        db.Sidecars["vanilla_moddata"] = Encoding.UTF8.GetBytes("private-sidecar-sentinel");
        void Checkpoint(bool fresh)
        {
            using var cp = new CheckpointWriter(world);
            cp.AcquireWorldLock();
            if (fresh) cp.CreateFreshDurableCommandLayout(features);
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        Checkpoint(true);
        using (var journal = new WalJournal(world)) journal.OpenAndScan(0, out _);
        cfg.Save(Path.Combine(world, "server.config.json"));
        var entry = typeof(PortableWorldTransferCli).Assembly.GetType("SailwindCoop.Server.Program", true)
            .GetMethod("Main", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        int Invoke(params string[] args) => (int)entry.Invoke(null, new object[] { args });
        string[] SourceHashes() => Directory.GetFiles(world, "*", SearchOption.AllDirectories)
            .OrderBy(x => x).Select(x => x + CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(x))).ToArray();
        var before = SourceHashes();
        Assert(Invoke("--owner-copy", id.ToString("D"), "--no-pause") != 0 &&
            Invoke("--world", world, "--export-transfer", extra, "--owner-copy", id.ToString("D"), "--world-only", "--no-pause") != 0 &&
            Invoke("--world", world, "--export-transfer", extra, "--owner-copy", otherId.ToString("D"), "--no-pause") != 0 &&
            !File.Exists(extra), "Owner scope cannot be ambiguous, inferred or selected by another UUID.");
        Assert(Invoke("--world", world, "--export-transfer", output, "--owner-copy", id.ToString("D"), "--no-pause") == 0,
            "The public CLI must route explicit owner copy.");
        var copy = PortableTransferReader.Parse(File.ReadAllBytes(output));
        copy.RequireOwner(id);
        Refused(() => copy.RequireOwner(otherId), "Wrong local player");
        Refused(() => copy.RequireOwner(Guid.Empty), "Absent local player");
        string text = File.ReadAllText(output);
        Assert(!text.Contains(id.ToString()) && !text.Contains(otherId.ToString()) && !text.Contains("private-avatar") &&
            !text.Contains("private-name") && !text.Contains("private-sidecar") && !text.Contains("third-party") &&
            !text.Contains("876543") && !text.Contains("1234567"), "Never copy unrelated profiles, names, IDs or plugin files.");
        var p = copy.Bootstrap.Player;
        Assert(copy.HasOwner && copy.RequiredFeatures == features && copy.Bootstrap.SchemaVersion == 8 &&
            p.Currencies[1] == 1213 && p.Food == 71 && p.TobaccoBrown == 0.25f && p.Reputation[2] == 942 &&
            p.SupportKind == SupportAnchorKind.Vessel && p.SupportVesselId == ship.VesselId &&
            p.BeltItemIds[3] == 71 && copy.Bootstrap.Items.Count == 2 && copy.Bootstrap.Items[0].SlotKey == 3 &&
            copy.Bootstrap.Items[0].LocalPos.sqrMagnitude == 0 && copy.Bootstrap.Items[0].ExtraValues[2] == 2 &&
            copy.Bootstrap.PlayerCrewHouses.Single() == 201 && copy.Missions.Single().DeliveredGoods == 1 &&
            copy.Bootstrap.Items[1].MissionIndex == 1, "Owner state did not round-trip.");
        void Reject(string from, string to)
        {
            string body = text.Replace(from, to);
            Assert(body != text, "Mutation target missing: " + from);
            int start = body.IndexOf("\"payload\":", StringComparison.Ordinal) + 10;
            byte[] data = Encoding.UTF8.GetBytes(body.Substring(start, body.Length - start - 1));
            string changed = body.Replace(copy.Digest, Convert.ToHexString(SHA256.HashData(data)));
            Refused(() => PortableTransferReader.Parse(Encoding.UTF8.GetBytes(changed)), "Invalid private transfer: " + from);
        }
        Reject("\"slot\":3", "\"slot\":4");
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":128");
        Reject("\"sourceSchema\":8", "\"sourceSchema\":7");
        Reject("\"DeliveredGoods\":1", "\"DeliveredGoods\":0");
        Reject("\"ExtraValues\":[4,3,2,1,0]", "\"ExtraValues\":[4,3,2,1]");
        Reject("owner-copy", "world-only-partial");
        string safe = Path.Combine(root, "durable-public.json");
        PortableWorldTransferCli.WriteWorldOnly(world, safe, cfg);
        var publicCopy = PortableTransferReader.Parse(File.ReadAllBytes(safe));
        Assert(!publicCopy.HasOwner && publicCopy.Bootstrap.Items.Count == 0 && publicCopy.RequiredFeatures == features &&
            !File.ReadAllText(safe).Contains("\"balances\""), "World-only must remain private-free.");
        Assert(before.SequenceEqual(SourceHashes()), "No input file may change during export.");
        player.BeltItemIds[3] = 0;
        Checkpoint(false);
        Refused(() => PortableWorldTransferCli.WriteCopy(world, extra, cfg, id), "Orphan belt");
        player.BeltItemIds[3] = 71;
        db.Crews[player.CrewId].UseSharedTreasury = true;
        Checkpoint(false);
        Refused(() => PortableWorldTransferCli.WriteCopy(world, extra, cfg, id), "Shared treasury");
        db.Crews[player.CrewId].UseSharedTreasury = false;
        db.Items[71].ExtraValues[3] = 5000000f;
        Checkpoint(false);
        before = SourceHashes();
        Refused(() => PortableWorldTransferCli.WriteCopy(world, extra, cfg, id), "Invalid staged copy");
        Assert(!File.Exists(extra) && !Directory.GetFiles(root, "*.stage-*").Any() && before.SequenceEqual(SourceHashes()) &&
            File.ReadAllText(output) == text, "Refusal must remove only its own stage and preserve the source and prior copy.");
    }
}
