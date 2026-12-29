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
    private static void TestPortableAttachmentTransfer(string root)
    {
        const DurableWorldFeatures features = DurableWorldFeatures.NativeWallsV1 | DurableWorldFeatures.NativeLampSocketsV1 | DurableWorldFeatures.ScopedAuthorityV1;
        string world = Path.Combine(root, "wall-transfer");
        var db = WorldDatabase.CreateDefault("wall-transfer");
        db.InitializeDurableCommandWorld(features);
        Guid owner = Guid.NewGuid(), foreign = Guid.NewGuid();
        var cfg = new ServerConfig { WorldId = db.WorldId, ImportOwnerPlayerId = owner, DurableCommandWorld = true };
        db.GetOrCreatePlayer(owner, "Owner", "");
        db.GetOrCreatePlayer(foreign, "Other", "");
        var ship = db.AddStarterVessel(10, new Vector3(12, 0, 7));
        var hook = new ItemRecord
        {
            ItemId = 401, PrefabIndex = NativeLampSocketCatalog.LampHook, Placement = ItemPlacementKind.VesselDeck,
            Nailed = true, VesselId = ship.VesselId, LocalPos = new Vector3(1, 1, 1),
        };
        db.Items[401] = hook;
        db.Items[402] = new ItemRecord
        {
            ItemId = 402, PrefabIndex = 110, ParentItemId = 401, Placement = ItemPlacementKind.Fixture,
            VesselId = ship.VesselId, NativeSocket = NativeSocketKind.VanillaLamp, ItemRevision = 2,
            LifecycleRevision = 2, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = foreign,
        };
        db.Items[403] = new ItemRecord
        {
            ItemId = 403, PrefabIndex = 79, Placement = ItemPlacementKind.Fixture, VesselId = ship.VesselId,
            ItemRevision = 2, LifecycleRevision = 2, LocalPos = hook.LocalPos, LastConfirmedPos = hook.LocalPos,
            LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = ship.VesselId,
            NativeWall = new NativeWallMountMark(NativeWallFrame.VesselWalkColV1, ship.VesselId, ship.Generation,
                403, 79, 2, ship.BoatIndex, ship.PrefabIndex),
        };
        // A public descendant cannot smuggle an unrelated owner's crate into the
        // selected tree. A neutral child of the selected owner's crate is allowed.
        db.Items[404] = new ItemRecord { ItemId = 404, PrefabIndex = 1, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = foreign };
        db.Items[405] = new ItemRecord { ItemId = 405, PrefabIndex = 1, Placement = ItemPlacementKind.Container, ParentItemId = 404 };
        db.Items[406] = new ItemRecord { ItemId = 406, PrefabIndex = 80, Placement = ItemPlacementKind.Container, ParentItemId = 405 };
        db.Items[407] = new ItemRecord { ItemId = 407, PrefabIndex = 104, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = owner };
        db.Items[408] = new ItemRecord { ItemId = 408, PrefabIndex = 80, Placement = ItemPlacementKind.Container, ParentItemId = 407 };
        void Save(bool initial = false)
        {
            using var cp = new CheckpointWriter(world);
            cp.AcquireWorldLock();
            if (initial) cp.CreateFreshDurableCommandLayout(features);
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        Save(true);
        using (var journal = new WalJournal(world)) journal.OpenAndScan(0, out _);
        string all = Path.Combine(root, "wall-public.json"), own = Path.Combine(root, "wall-owner.json");
        PortableWorldTransferCli.WriteWorldOnly(world, all, cfg);
        PortableWorldTransferCli.WriteCopy(world, own, cfg, owner);
        var publicCopy = PortableTransferReader.Parse(File.ReadAllBytes(all));
        var privateCopy = PortableTransferReader.Parse(File.ReadAllBytes(own));
        Assert(publicCopy.RequiredFeatures == features && privateCopy.RequiredFeatures == features &&
            publicCopy.Bootstrap.Items.Count == 0 &&
            privateCopy.Bootstrap.Items.Select(i => i.ItemId).SequenceEqual(new uint[] { 407, 408 }),
            "Parent and occupant stay together; no foreign or pinned ancestry in either scope.");
        string denied = Path.Combine(root, "wall-denied.json");
        hook.AccessMode = ItemAccessMode.Personal;
        hook.OwnerPlayerId = owner;
        Save();
        Refused(() => PortableWorldTransferCli.WriteCopy(world, denied, cfg, owner), "Owner hook has a foreign occupant");
        hook.OwnerPlayerId = foreign;
        db.Items[406].OwnerPlayerId = owner;
        db.Items[406].AccessMode = ItemAccessMode.Personal;
        Save();
        Refused(() => PortableWorldTransferCli.WriteCopy(world, denied, cfg, owner), "Owner child under a foreign root");
        Assert(!File.Exists(denied), "A failed private projection cannot publish partial data.");
    }

    private static void TestPortableOwnerTransfer(string root)
    {
        // SHA-256 of ASCII "slot:concreteType\n", ascending, from the pinned 1.0.3 game metadata.
        var ids = Enumerable.Range(0, 390).Where(i => PortableItemCatalog103.ItemType(i) != null).ToArray();
        var rows = string.Concat(ids.Select(i => FormattableString.Invariant($"{i}:{PortableItemCatalog103.ItemType(i)}\n")));
        Assert(ids.Length == 306 && ids.Count(PortableItemCatalog103.IsMissionGood) == 63 &&
            Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(rows))) ==
            "212CDB506CAC59FA15521F7A74735135D789575D8D447A8EB24558472C3EB46C" &&
            PortableItemCatalog103.IsCrate(104) && !PortableItemCatalog103.IsCrate(10) &&
            PortableItemCatalog103.ItemType(370) == "ShipItemKnife" && !PortableItemCatalog103.IsMissionGood(370),
            "Portable item identities or mission cargo have diverged from Sailwind 1.0.3.");
        TestPortableAttachmentTransfer(root);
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
            ItemId = 71, PrefabIndex = 370, Placement = ItemPlacementKind.PlayerBelt,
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
            copy.Bootstrap.Items[0].PrefabIndex == 370 &&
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
        Reject("\"PrefabIndex\":370", "\"PrefabIndex\":59");
        Reject("\"PrefabIndex\":370", "\"PrefabIndex\":169");
        Reject("\"PrefabIndex\":370", "\"PrefabIndex\":800");
        Reject("\"GoodPrefabIndex\":10", "\"GoodPrefabIndex\":370");
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":" + (uint)(features | DurableWorldFeatures.CargoBatchCreditV1)); // A well-formed old partial transfer cannot represent per-crate balances.
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":"+(3u|(uint)DurableWorldFeatures.VirtualCrewPayrollV1)); // A correctly checksummed file still cannot claim to carry the server crew roster.
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":1024"); // Native shelf checkout requires scoped authority.
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":4096"); // First unassigned feature bit.
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":131075"); // Unknown wide bit; must not wrap to 3.
        Reject("\"requiredFeatures\":3", "\"requiredFeatures\":4294967299"); // Must not wrap the 32-bit mask either.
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
        // A stored hull has no native Solo equivalent, even if it is empty and the player is on another boat.
        // Follow the current crew rather than a historical buyer when the hull was reassigned.
        var stored = db.AddStarterVessel(40, Vector3.zero);
        string previousCopyHash = CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(output));
        const string restore = "restore the vessel";
        const string personalScope = "Crew ownership alone does not grant personal export rights.";
        void StoredScenario(Guid crew, Guid buyer, byte kind, string scenario, string refusal = null,
            bool included = false, bool privateControls = false)
        {
            stored.OwnerCrewId = crew;
            stored.OriginalOwnerPlayerId = buyer;
            stored.StorageKind = kind;
            stored.PrivateControls = privateControls;
            Checkpoint(false);
            string[] oldSource = SourceHashes();
            string target = Path.Combine(root, scenario + ".json");
            var previousError = Console.Error;
            using var error = new StringWriter();
            int exit;
            try
            {
                Console.SetError(error);
                exit = Invoke("--world", world, "--export-transfer", target, "--owner-copy", id.ToString("D"), "--no-pause");
            }
            finally { Console.SetError(previousError); }
            if (refusal != null)
            {
                string reason = error.ToString();
                Assert(exit == 3 && !File.Exists(target) && reason.Contains(refusal, StringComparison.Ordinal) &&
                    (refusal == restore || !reason.Contains(restore, StringComparison.OrdinalIgnoreCase)),
                    scenario + ": expected the correct CLI refusal without publishing a partial copy.");
            }
            else
            {
                Assert(exit == 0, scenario + ": a supported private projection must succeed.");
                var result = PortableTransferReader.Parse(File.ReadAllBytes(target));
                result.RequireOwner(id);
                Assert(result.Bootstrap.Vessels.Any(v => v.VesselId == ship.VesselId) &&
                    result.Bootstrap.Vessels.Any(v => v.VesselId == stored.VesselId) == included,
                    scenario + ": preserve the active ship and include only vessels eligible for the owner copy.");
            }
            Assert(oldSource.SequenceEqual(SourceHashes()) &&
                previousCopyHash == CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(output)) &&
                !Directory.GetFiles(root, "*.stage-*").Any(), scenario + ": source, prior copy or staging changed.");
        }
        StoredScenario(Guid.Empty, id, 1, "stored-personal", restore);
        StoredScenario(Guid.Empty, id, 0, "restored-personal", included: true);
        StoredScenario(player.CrewId, otherId, 1, "stored-crew", personalScope);
        StoredScenario(player.CrewId, otherId, 0, "restored-crew", personalScope);
        StoredScenario(player.CrewId, Guid.Empty, 1, "stored-crew-private-unassigned", personalScope, privateControls: true);
        StoredScenario(player.CrewId, Guid.Empty, 1, "stored-crew-unrestricted", restore);
        StoredScenario(player.CrewId, id, 2, "stored-quarantined", restore);
        StoredScenario(player.CrewId, id, 3, "stored-trash", restore);
        StoredScenario(other.CrewId, id, 1, "stored-former-owner");
        StoredScenario(Guid.Empty, otherId, 1, "stored-other-personal");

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
