using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using SailwindCoop.Server;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestPortableWorldTransfer(string tempRoot)
    {
        TestPortableOwnerTransfer(tempRoot);
        string world = Path.Combine(tempRoot, "transfer-world");
        string output = Path.Combine(tempRoot, "portable-world.json");
        var db = WorldDatabase.CreateDefault("transfer-world");
        var nativeHull = db.AddStarterVessel(10, new Vector3(12, 0, 7));
        const int west = -1993032000, east = 174026777; // real CaptureBoatMoorings hash algorithm; also asserted in RuntimeSmoke
        nativeHull.Moorings.Add(new MooringLinkDto { IsActive = true, MooringIndex = 0, TargetDockId = west,
            TargetRealPos = new Vector3(14, 0, 7), SpringLength = 6.25f });
        nativeHull.Moorings.Add(new MooringLinkDto { IsActive = true, MooringIndex = 1, TargetDockId = east,
            TargetRealPos = new Vector3(17, 0, 7), SpringLength = 8.5f });
        nativeHull.Moorings.Add(new MooringLinkDto { IsActive = true, MooringIndex = 2, TargetDockId = -1,
            TargetRealPos = new Vector3(17, 0, 8), SpringLength = 3.5f });
        db.AddStarterVessel(300, new Vector3(60, 0, 7)); // a ship mod's hull, in no catalogue
        db.AddStarterVessel(0, new Vector3(70, 0, 7)); // an old record without a scene number stays out of the file
        // Duplicates of a native scene never belong in a world-only handoff, whichever range they came from.
        foreach (ushort cloneSlot in new ushort[] { 1010, 10000 })
        {
            var clone = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = cloneSlot, PrefabIndex = 10, RealPos = new Vector3(90, 0, cloneSlot) };
            db.Vessels.Add(clone.VesselId, clone);
            db.VesselByBoatIndex.Add(cloneSlot, clone.VesselId);
        }
        var cfg = new ServerConfig { WorldId = db.WorldId };
        Guid ownerId = Guid.NewGuid(), secondId = Guid.NewGuid();
        var owner = db.GetOrCreatePlayer(ownerId, "private-profile", "private-avatar");
        var second = db.GetOrCreatePlayer(secondId, "second-profile", "");
        owner.Currencies[0] = 123456;
        second.Currencies[0] = 0;
        db.Sidecars["vanilla_moddata"] = Encoding.UTF8.GetBytes("private-sidecar-sentinel");
        db.Items[11] = new ItemRecord { ItemId = 11, PrefabIndex = 10, Placement = ItemPlacementKind.WorldShore };
        db.Items[12] = new ItemRecord { ItemId = 12, PrefabIndex = 10, Placement = ItemPlacementKind.PlayerBelt,
            HolderPlayerId = ownerId, OwnerPlayerId = ownerId, AccessMode = ItemAccessMode.Personal };
        using (var cp = new CheckpointWriter(world))
        {
            cp.AcquireWorldLock();
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            bool refused = false;
            try { PortableWorldTransfer.ReadSnapshot(world, cfg); }
            catch (IOException) { refused = true; }
            Assert(refused, "A world with its normal writer lock cannot be exported.");
        }

        using (var journal = new WalJournal(world))
        {
            journal.OpenAndScan(0, out _);
            using var facts = new MemoryStream();
            using var w = new BinaryWriter(facts, Encoding.UTF8, leaveOpen: true);
            w.Write((byte)1); // Ordinary wallet transfer facts, committed after checkpoint.
            w.Write(ownerId.ToByteArray());
            w.Write(secondId.ToByteArray());
            w.Write(0);
            w.Write(9);
            w.Flush();
            journal.Append(new WalRecord
            {
                OpKind = (ushort)WalOpKind.WalletTransfer, PlayerId = ownerId,
                ClientRequestGuid = Guid.NewGuid(), Facts = facts.ToArray(),
            });
        }

        Dictionary<string, string> Hashes() => Directory.GetFiles(world, "*", SearchOption.AllDirectories)
            .ToDictionary(p => p, p => CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(p)));
        bool Same(Dictionary<string, string> first, Dictionary<string, string> other) =>
            first.Count == other.Count && first.All(x => other.TryGetValue(x.Key, out string hash) && hash == x.Value);
        var before = Hashes();
        var loaded = PortableWorldTransfer.ReadSnapshot(world, cfg);
        Assert(loaded.Manifest.Generation == 2 && loaded.ThroughOperationId == 1 &&
            loaded.Database.Players[ownerId].Currencies[0] == 123447, "Replayed checkpoint plus committed WAL.");
        string configPath = Path.Combine(world, "server.config.json");
        cfg.Save(configPath);
        before = Hashes();
        var entry = typeof(PortableWorldTransferCli).Assembly.GetType("SailwindCoop.Server.Program", throwOnError: true)
            .GetMethod("Main", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        Assert(entry != null && (int)entry.Invoke(null, new object[] { new[]
            { "--world", world, "--export-transfer", output, "--world-only", "--no-pause" } }) == 0,
            "The public CLI must route the verified handoff without starting a server.");
        string text = File.ReadAllText(output);
        Assert(!text.Contains("private-avatar") && !text.Contains("private-profile") && !text.Contains("private-sidecar-sentinel") &&
               !text.Contains("123447") && !text.Contains(ownerId.ToString()), "World-only pack must not contain private fields.");
        using (var json = JsonDocument.Parse(text))
        {
            var payload = json.RootElement.GetProperty("payload");
            Assert(payload.GetProperty("throughOperationId").GetUInt64() == 1 &&
                payload.GetProperty("items").GetArrayLength() == 1, "Only public world items belong in a handoff.");
        }
        var transfer = PortableTransferReader.Parse(File.ReadAllBytes(output));
        Assert(transfer.ThroughOperationId == 1 && transfer.Bootstrap.Items.Single().ItemId == 11 &&
            transfer.Bootstrap.Vessels.Select(v => (int)v.PrefabIndex).SequenceEqual(new[] { 101, 10, 300 }) && transfer.Rates.Length == 4 &&
            transfer.Bootstrap.Player.Currencies.All(c => c == 0), "Unity typed handoff must not inherit profiles: " + string.Join(",", transfer.Bootstrap.Vessels.Select(v => v.BoatIndex + "=" + v.PrefabIndex)));
        var docks = transfer.Bootstrap.Vessels.Single(v => v.PrefabIndex == 10).Moorings;
        Assert(docks.Select(d => d.TargetDockId).SequenceEqual(new[] { west, east, -1 }) &&
            docks.Select(d => d.SpringLength).SequenceEqual(new[] { 6.25f, 8.5f, 3.5f }) &&
            docks[0].TargetRealPos.Equals(new Vector3(14, 0, 7)) && docks[1].TargetRealPos.Equals(new Vector3(17, 0, 7)),
            "A real CLI handoff must preserve signed opaque dock identities, not coerce them into native indices.");
        byte[] Corrupt(string changed)
        {
            int begin = changed.IndexOf("\"payload\":", StringComparison.Ordinal) + 10;
            byte[] data = Encoding.UTF8.GetBytes(changed.Substring(begin, changed.Length - begin - 1));
            return Encoding.UTF8.GetBytes(changed.Replace(transfer.Digest,
                Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(data))));
        }
        Refused(() => PortableTransferReader.Parse(Encoding.UTF8.GetBytes(text.Replace("transfer-world", "altered"))), "Checksum mismatch");
        Refused(() => PortableTransferReader.Parse(Corrupt(text.Replace("\"ItemId\":11", "\"ItemId\":11,\"ItemId\":11"))), "Duplicate field");
        Refused(() => PortableTransferReader.Parse(Corrupt(text.Replace("\"ParentItemId\":0", "\"ParentItemId\":11"))), "Invalid parent");
        Refused(() => PortableTransferReader.Parse(Corrupt(text.Replace("\"Placement\":0", "\"Placement\":4"))), "Private item placement");
        Assert(PortableTransferReader.Parse(Corrupt(text.Replace("transfer-world", "\\u041C\\u0438\\u0440"))).Bootstrap.WorldId == "Мир",
            "Escaped world identity.");
        Refused(() => PortableTransferReader.Parse(Corrupt(text.Replace("\"ItemId\":11", "\"ItemId\":2147483648"))), "Native ID overflow");
        Refused(() => PortableTransferReader.Parse(Corrupt(text.Replace("\"TargetDockId\":-1993032000", "\"TargetDockId\":-2147483649"))),
            "Signed dock identity is an Int32, not an arbitrary number");
        Assert(Same(before, Hashes()), "Transfer must leave every source file byte-identical.");
        Refused(() => PortableWorldTransferCli.WriteWorldOnly(world, output, cfg), "Existing destination");
        Refused(() => PortableWorldTransferCli.WriteWorldOnly(world, Path.Combine(world, "transfer.json"), cfg), "Destination under source");
        Refused(() => PortableWorldTransferCli.WriteWorldOnly(world, Path.Combine(tempRoot, "transfer.save"), cfg), "Native save extension");
        Assert(File.ReadAllText(output) == text && Same(before, Hashes()), "Failed output requests change neither source nor output.");

        string current = Path.Combine(world, "current.manifest");
        byte[] manifest = File.ReadAllBytes(current);
        File.WriteAllText(current, "{}");
        var brokenPointer = Hashes();
        Refused(() => PortableWorldTransfer.ReadSnapshot(world, cfg), "Broken current pointer must not silently fall back");
        Assert(Same(brokenPointer, Hashes()), "Broken pointer must stay untouched.");
        File.WriteAllBytes(current, manifest);

        using (var journal = new WalJournal(world))
        {
            journal.OpenAndScan(0, out _);
            journal.Append(new WalRecord
            {
                OpKind = (ushort)WalOpKind.WalletTransfer, PlayerId = ownerId,
                ClientRequestGuid = Guid.NewGuid(), Facts = new byte[] { 200 },
            });
        }
        var unsupportedRecord = Hashes();
        Refused(() => PortableWorldTransfer.ReadSnapshot(world, cfg), "Unsupported facts cannot advance watermark");
        Assert(Same(unsupportedRecord, Hashes()), "Unsupported operation must not be repaired during export.");
        using (var fs = new FileStream(WalJournal.SegmentPath(world, 1), FileMode.Append, FileAccess.Write))
            fs.WriteByte(0);
        var incompleteTail = Hashes();
        Refused(() => PortableWorldTransfer.ReadSnapshot(world, cfg), "Incomplete WAL tail");
        Assert(Same(incompleteTail, Hashes()), "Incomplete WAL tail must not be truncated.");
    }

    private static void Refused(Action run, string purpose)
    {
        try { run(); }
        catch (Exception ex) when (ex is IOException || ex is ArgumentException || ex is InvalidDataException) { return; }
        throw new Exception("Expected refusal: " + purpose);
    }

    private static void TestPrivateVanillaImportTransfer(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "private-vanilla-import");
        var cfg = new ServerConfig { WorldId = "private-vanilla-transfer", Port = 0 };
        Directory.CreateDirectory(world);
        byte[] sample = new byte[24];
        sample[5] = sample[6] = sample[7] = sample[8] = 255;
        sample[9] = 1;
        string rawSave = Path.Combine(world, "slot2.save");
        File.WriteAllBytes(rawSave, sample);
        Refused(() => new WorldServerHost(world, new ModApiSmokeTransport(), cfg).Dispose(), "Raw source on new Dedicated world");
        Assert(!File.Exists(Path.Combine(world, "template.save")) && !File.Exists(Path.Combine(world, "current.manifest")) &&
            File.ReadAllBytes(rawSave).SequenceEqual(sample), "Raw save must not become a guest template.");

        var db = new WorldDatabase();
        var imported = new PlayerRecord();
        imported.Currencies[0] = 456;
        imported.Currencies[1] = 100;
        CheckPrivateWalletOverflow(db, imported);
    }

    private static void CheckPrivateWalletOverflow(WorldDatabase db, PlayerRecord imported)
    {
        var escrow = new CrewRecord { CrewId = Guid.NewGuid(), IsExplicitTeam = true, JoinPolicy = CrewJoinPolicy.InviteOnly };
        db.Crews[escrow.CrewId] = escrow;
        var vessel = db.AddStarterVessel(10, Vector3.zero);
        vessel.OwnerCrewId = vessel.OriginalOwnerPlayerId = escrow.CrewId;
        vessel.PrivateControls = true;
        escrow.OwnedVesselIds.Add(vessel.VesselId);
        db.OwnedHouses[201] = escrow.CrewId;
        VanillaOwnerImport.Capture(db, imported, Array.Empty<MissionEntry>(),
            privateWallet: true, pendingAssetCrewId: escrow.CrewId);
        var owner = db.GetOrCreatePlayer(Guid.NewGuid(), "owner", "");
        var crew = db.Crews[owner.CrewId];
        crew.IsGlobalSingleCrew = true;
        crew.UseSharedTreasury = true;
        crew.Treasury[0] = 111;
        owner.PersonalReserve[1] = int.MaxValue;
        VanillaOwnerImport.Apply(db, owner, crew);
        Assert(owner.PersonalReserve[0] == 456 && crew.Treasury[0] == 111 &&
            VanillaOwnerImport.HasPending(db), "Only the private balance is credited; overflow stays pending.");
        Assert(vessel.OwnerCrewId == crew.CrewId && vessel.OriginalOwnerPlayerId == owner.PlayerId &&
               !vessel.PrivateControls && db.OwnedHouses[201] == crew.CrewId &&
               db.OwnedHouseOriginalBuyers[201] == owner.PlayerId && !db.Crews.ContainsKey(escrow.CrewId),
            "Only the authorized pending-profile claim releases imported boats and houses.");
        owner.PersonalReserve[1] -= 100;
        VanillaOwnerImport.Apply(db, owner, crew);
        Assert(owner.PersonalReserve[0] == 456 && owner.PersonalReserve[1] == int.MaxValue &&
            !VanillaOwnerImport.HasPending(db), "Restore overflow exactly once without double credit.");
    }
}
