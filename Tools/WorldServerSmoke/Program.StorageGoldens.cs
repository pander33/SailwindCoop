using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static readonly Guid GoldenPlayer = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid GoldenVessel = Guid.Parse("10112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid GoldenCrew = Guid.Parse("20112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid GoldenOldRequest = Guid.Parse("30112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid GoldenNewRequest = Guid.Parse("40112233-4455-6677-8899-aabbccddeeff");
    private const long GoldenNow = 1770000000000L;
    private const string GoldenWorld = "storage-golden";

    private static WorldDatabase StorageGoldenWorld()
    {
        var db = new WorldDatabase
        {
            WorldId = GoldenWorld, WorldEpoch = 5, ServerTick = 8000, GameDay = 3, TimeOfDay = 15.5f,
            LastOperationId = 4, DomainRevision = 3, NextItemId = 1001, NextBoatIndex = 1010,
        };
        db.Vessels.Add(GoldenVessel, new VesselRecord
        {
            VesselId = GoldenVessel, BoatIndex = 1000, Generation = 7, PrefabIndex = 101,
            OwnerCrewId = GoldenCrew, RealPos = new Vector3(50f, 1f, -40f), LastManualRestoreUtcMs = 1234,
        });
        db.VesselByBoatIndex.Add(1000, GoldenVessel);
        db.Items.Add(1000, new ItemRecord
        {
            ItemId = 1000, PrefabIndex = 122, OwnerPlayerId = GoldenPlayer, OwnerCrewId = GoldenCrew,
            Placement = ItemPlacementKind.VesselDeck, VesselId = GoldenVessel, IsSold = false, DaysInStorage = 9,
            LifecycleRevision = 8, ItemRevision = 15, LocalPos = new Vector3(2f, 3f, 4f),
        });
        db.Players.Add(GoldenPlayer, new PlayerRecord
        {
            PlayerId = GoldenPlayer, Name = "Test Sailor", Currencies = new[] { 105, 4, 3, 2 },
            CrewId = GoldenCrew, LastVisitedPort = 5,
        });
        db.Crews.Add(GoldenCrew, new CrewRecord
        {
            CrewId = GoldenCrew, LeaderPlayerId = GoldenPlayer, Name = "Test Crew",
            MemberPlayerIds = new List<Guid> { GoldenPlayer }, OwnedVesselIds = new List<Guid> { GoldenVessel },
        });
        db.Sidecars.Add("golden_notes", new byte[] { 5, 4, 3, 2, 1 });
        return db;
    }

    private static OperationReceiptRecord StorageGoldenReceipt() => new OperationReceiptRecord
    {
        PlayerId = GoldenPlayer, ClientRequestGuid = GoldenOldRequest, UtcMs = GoldenNow - 500,
        OperationId = 4, DomainRevision = 3, OpKind = (ushort)WalOpKind.WalletDelta,
        Status = (byte)OperationReceiptStatus.Applied, ResultPayload = new byte[] { 105, 0, 0, 0 },
    };

    private static void StorageGoldenWrite(WorldDatabase db, string dir)
    {
        var cache = new ReceiptCache();
        var originalReceipt = StorageGoldenReceipt();
        using (var checkpoint = new CheckpointWriter(dir))
        {
            checkpoint.EnsureTemplate();
            checkpoint.WriteCheckpoint(db, new[] { originalReceipt });
        }
        using var log = new WalJournal(dir);
        log.OpenAndScan(db.LastOperationId, out _);
        cache.Add(originalReceipt);
        var economy = new EconomyEngine(db, log, cache);
        var result = economy.ApplyWalletDeltaExplicit(GoldenPlayer, GoldenNewRequest, 0, 41, false, GoldenNow);
        Assert(result.OperationId == 5 && db.Players[GoldenPlayer].Currencies[0] == 146,
            "fixture wallet update should emit exactly operation 5");
    }

    // Synthetic checkpoint + uncovered SWOP wallet frame captured from 7f4b868.
    // Keep literal input bytes independent of the current production serializers.
    private static readonly Dictionary<string, string> StorageGoldenBytes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        { "WST6", "NlRTVwYAAAAOc3RvcmFnZS1nb2xkZW5AHwAAAAAAAAMAAAAAAHhBBAAAAAAAAAADAAAA6QMAAPIDAQAAADMiERBVRHdmiJmq" +
            "u8zd7v/oAwcAAABlAAAAMyIRIFVEd2aImaq7zN3u/wAAAAAAAABIQgAAgD8AACDCAAAAAAAAAAAAAAAAAACAPwAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAOgDAAB6AAAA" +
            "CAAAAA8AAAABMyIREFVEd2aImaq7zN3u/wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAABAQAAAgEAAAAAAAAAAAAAAAAAA" +
            "AIA/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgD8AAMhCAACAPwAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAP////8AAAAAAQAAADMiERBVRHdmiJmqu8zd7v/SBAAAAAAAAA==" },
        { "current.manifest", "ew0KICAiV29ybGRJZCI6ICJzdG9yYWdlLWdvbGRlbiIsDQogICJTY2hlbWFWZXJzaW9uIjogNywNCiAgIkdlbmVyYXRpb24i" +
            "OiAxLA0KICAiU2VydmVyVGljayI6IDgwMDAsDQogICJMYXN0T3BlcmF0aW9uSWQiOiAiNCIsDQogICJXb3JsZFN0YXRlU2hh" +
            "MjU2IjogImI3NTYxZmEzNTVkODUzODZkMjljNmQ3ZjVmMDBkMTFmMDFlMmE5ZTA3YmIyY2I1MjAxZjU5YmM5NTRhMzg0Mjki" +
            "LA0KICAiUHJvZmlsZXNTaGEyNTYiOiAiN2IyZDg1MTZlMDc0NDUxYzU5NDhiOGQ5YmI3OTUyZTYyN2QyZTcxYmMzOWUyM2Y1" +
            "NjcwNGE2ZjcyYWMwYWEyZSIsDQogICJNYXJrZXRzU2hhMjU2IjogImM1NmZiYTYzMmNkYTQ4ZTY0NzdiYTIxOTI2ZTc3ZDk2" +
            "Y2FiMjg5MjFhMjVjMDNiMmE5MjA0MTYzNWNmY2U2MzAiLA0KICAiU2lkZWNhcnNTaGEyNTYiOiAiYTczNDVjZjVlODhhYTcw" +
            "ZDc3ZjBmOWE5MWM0YzVjODc5NmI0ZjkxZTVlOGY1NDZhMTg2NTgyYjUyNjBiNzBjNyIsDQogICJUZW1wbGF0ZVNoYTI1NiI6" +
            "ICJhYWMxNGY2MjI3MjE2MmZkNjBkZTY0ZmYxNjQ3N2U1YjNmNDM2YWRiZTM0M2E4MWIzZDhkOTYxYjllMzNjMDEzIg0KfQ0K" },
        { "generations/000001/markets.bin", "MVRLTQEAAAAEAAAAAAAAAAAA8D8AAAAAAADQPwAAAAAAAOA/AAAAAAAAAEAAAAAAAAAAAA==" },
        { "generations/000001/profiles.bin", "NU9SUAEAAAAzIhEAVUR3ZoiZqrvM3e7/C1Rlc3QgU2FpbG9yAGkAAAAEAAAAAwAAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAMhCAADIQgAAyEIAAMhCAADIQgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAzIhEgVUR3" +
            "ZoiZqrvM3e7/AAAAAAAAAAAAAAAAAAAAAAAAAAZBbEFua2gAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIA/AAAAAAAAAAAA" +
            "AAAAAAAAAAAAAMhCAADIQgAAAAAAAAAAAAAAAAUAAAAAAAAAAAAAAQAAADMiESBVRHdmiJmqu8zd7v8JVGVzdCBDcmV3AAAA" +
            "AAAAAAAAAAAAAAAAAAABAAAAMyIRAFVEd2aImaq7zN3u/wEAAAAzIhEQVUR3ZoiZqrvM3e7/AAAAADMiEQBVRHdmiJmqu8zd" +
            "7v8AAAAAAAAAAAAAAAAAAAAAAQAAAAQAAAAAAAAAMyIRAFVEd2aImaq7zN3u/zMiETBVRHdmiJmqu8zd7v8TAAADAAAADKI4" +
            "HJwBAAAEAAAAaQAAAA==" },
        { "generations/000001/sidecars/golden_notes.bin", "BQQDAgE=" },
        { "generations/000001/sidecars/sidecars.pack", "AwAAAAxnb2xkZW5fbm90ZXMFAAAABQQDAgEMd29ybGRfaG91c2VzBQAAAAIAAAAAC3dvcmxkX3NwYXduQwAAAAIAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA=" },
        { "generations/000001/sidecars/world_houses.bin", "AgAAAAA=" },
        { "generations/000001/sidecars/world_spawn.bin", "AgAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAACAPwAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA==" },
        { "generations/000001/world-state.bin", "N1RTVwcAAAAOc3RvcmFnZS1nb2xkZW5AHwAAAAAAAAMAAAAAAHhBBAAAAAAAAAADAAAA6QMAAPIDAQAAADMiERBVRHdmiJmq" +
            "u8zd7v/oAwcAAABlAAAAMyIRIFVEd2aImaq7zN3u/wAAAAAAAABIQgAAgD8AACDCAAAAAAAAAAAAAAAAAACAPwAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgD8AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAQAAAOgDAAB6AAAA" +
            "CAAAAA8AAAABMyIREFVEd2aImaq7zN3u/wAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAABAAABAQAAAgEAAAAAAAAAAAAAAAAAA" +
            "AIA/AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAgD8AAMhCAACAPwAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAAAAAP////8ACQAAAAMAAAAMZ29sZGVuX25vdGVzBQAAAAUEAwIBDHdvcmxkX2hvdXNlcwUAAAACAAAA" +
            "AAt3b3JsZF9zcGF3bkMAAAACAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAIA/AAAAAAAAAAAAAAAAAAAAAAAAAAAA" +
            "AAAAAAAAAAAAAAAAAQAAADMiERBVRHdmiJmqu8zd7v/SBAAAAAAAAAUAAAAAAAAA" },
        { "operations/000001.journal", "UE9XU1gAAACBVRUvBQAAAAAAAAATADMiEQBVRHdmiJmqu8zd7v8zIhFAVUR3ZoiZqrvM3e7/AKQ4HJwBAAAaAAAACTMiEQBV" +
            "RHdmiJmqu8zd7v8AAAAAKQAAAAEEAAAAkgAAAA==" },
        { "template.save", "U1dfTkVVVFJBTF9URU1QTEFURV9WMQo=" },
    };

    private static void TestStorageGoldens(string tempRoot)
    {
        string generated = Path.Combine(tempRoot, "storage-golden-current-writer");
        StorageGoldenWrite(StorageGoldenWorld(), generated);
        string legacy = Path.Combine(tempRoot, "storage-golden-old-reader");
        foreach (var fixture in StorageGoldenBytes)
        {
            if (fixture.Key == "WST6") continue;
            byte[] baseline = Convert.FromBase64String(fixture.Value);
            string historical = Path.Combine(legacy, fixture.Key);
            Directory.CreateDirectory(Path.GetDirectoryName(historical)!);
            File.WriteAllBytes(historical, baseline);
            if (fixture.Key != "current.manifest")
            {
                Assert(File.ReadAllBytes(Path.Combine(generated, fixture.Key)).SequenceEqual(baseline),
                    "Default checkpoint/WAL writer changed legacy bytes: " + fixture.Key);
            }
        }
        // The generation and current pointers hold the same checked manifest in this fixture.
        byte[] manifestBytes = Convert.FromBase64String(StorageGoldenBytes["current.manifest"]);
        File.WriteAllBytes(Path.Combine(legacy, "generations", "000001", "manifest.json"), manifestBytes);
        // JSON newlines can differ by OS. Check the persisted contract, not whitespace.
        var emitted = GenerationManifest.FromJson(File.ReadAllText(Path.Combine(generated, "current.manifest")));
        var pinned = GenerationManifest.FromJson(Encoding.UTF8.GetString(manifestBytes));
        Assert(emitted.WorldId == pinned.WorldId && emitted.SchemaVersion == 7 &&
            emitted.LastOperationId == 4 && emitted.Generation == 1 && emitted.ServerTick == pinned.ServerTick &&
            emitted.WorldStateSha256 == pinned.WorldStateSha256 && emitted.ProfilesSha256 == pinned.ProfilesSha256 &&
            emitted.MarketsSha256 == pinned.MarketsSha256 && emitted.SidecarsSha256 == pinned.SidecarsSha256 &&
            emitted.TemplateSha256 == pinned.TemplateSha256,
            "Default output must still publish the original manifest cut and exact hashed bodies");

        var v6 = new WorldDatabase();
        v6.LoadWorldState(Convert.FromBase64String(StorageGoldenBytes["WST6"]), out int version);
        Assert(version == 6 && v6.WorldEpoch == 1UL && v6.Items[1000].IsSold && v6.Items[1000].DaysInStorage == 0 &&
            v6.Vessels[GoldenVessel].LastManualRestoreUtcMs == 1234L, "historical WST6 reader/defaults drifted");

        var cfg = new ServerConfig { WorldId = GoldenWorld, UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        using var host = new WorldServerHost(legacy, new NullTransport(), cfg);
        Assert(host.WorldBootstrapOrigin == "checkpoint-gen-1" && host.ReplayedWalRecords == 1 &&
            host.Database.LastOperationId == 5 && host.Database.WorldEpoch == 5 && host.Database.DomainRevision == 4 &&
            host.Database.Players[GoldenPlayer].Currencies[0] == 146 &&
            !host.Database.Items[1000].IsSold && host.Database.Items[1000].DaysInStorage == 9 &&
            host.Database.Sidecars["golden_notes"].SequenceEqual(new byte[] { 5, 4, 3, 2, 1 }),
            "fixture must load WST7/PRO5 and replay only one observed frame");
        Assert(host.Receipts.TryGet(GoldenPlayer, GoldenOldRequest, GoldenNow, out var saved) &&
            saved.OperationId == 4 && saved.DomainRevision == 3 && saved.ResultPayload.SequenceEqual(new byte[] { 105, 0, 0, 0 }),
            "checkpoint receipt must preserve the admitted operation and balance");
        Assert(host.Receipts.TryGet(GoldenPlayer, GoldenNewRequest, GoldenNow, out var replayed) &&
            replayed.OperationId == 5 && replayed.ResultPayload.SequenceEqual(new byte[] { 146, 0, 0, 0 }),
            "uncovered WAL receipt must preserve original operation and balance");
        host.SimulateCrashDispose();
    }
}
