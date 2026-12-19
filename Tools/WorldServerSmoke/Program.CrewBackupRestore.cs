using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestCrewBackupRestore(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "crew-backup-source");
        string restored = Path.Combine(tempRoot, "crew-backup-destination");
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams };
        Guid actor = Guid.NewGuid(), partner = Guid.NewGuid(), crewId = Guid.NewGuid();
        string zip;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true))
        {
            var a = host.Database.GetOrCreatePlayer(actor, "Crew A", "");
            var b = host.Database.GetOrCreatePlayer(partner, "Crew B", "");
            host.Database.Crews.Remove(a.CrewId);
            host.Database.Crews.Remove(b.CrewId);
            a.CrewId = b.CrewId = crewId;
            a.CanonicalAcceptRevision = 7;
            b.CanonicalAcceptRevision = 12;
            a.Currencies[0] = 45;
            b.Currencies[0] = 67;
            var crew = new CrewRecord { CrewId = crewId, IsExplicitTeam = true,
                UseSharedTreasury = true, Treasury = new[] { 2000, 0, 0, 0 } };
            crew.MemberPlayerIds.Add(actor);
            crew.MemberPlayerIds.Add(partner);
            crew.SavedMissions.Add(new MissionEntry { MissionIndex = 3, OriginPort = 0, DestinationPort = 1,
                GoodPrefabIndex = 8, GoodCount = 1, DueDay = 15, TotalPrice = 80 });
            host.Database.Crews.Add(crewId, crew);
            host.Database.Items[10327] = new ItemRecord { ItemId = 10327, PrefabIndex = 8, IsSold = true,
                MissionIndex = 3, OwnerPlayerId = actor, AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.WorldShore };
            File.WriteAllText(Path.Combine(world, "private.key"), "test-only key");
            string failure = null;
            using (var service = new WorldBackupService(host, _ => { }, msg => failure = msg)) service.Request();
            Assert(failure == null, "archive publication: " + failure);
            zip = Directory.GetFiles(Path.Combine(world, "backups"), "*.zip").Single();
        }

        Assert(ServerCliOptions.TryParse(new[] { "--restore-backup", zip, "--world", restored }, out var opts, out _) &&
            WorldBackupRestoreCli.Run(opts) == 0, "CLI restores a verified backup");
        Assert(!File.Exists(Path.Combine(restored, "private.key")) && !File.Exists(Path.Combine(restored, "server.config.json")) &&
            !Directory.Exists(Path.Combine(restored, "operations")), "portable archive excludes private keys, config and WAL");
        using (var host = new WorldServerHost(restored, new NullTransport(), cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true))
        {
            var db = host.Database;
            Assert(db.RequiredDurableFeatures == DedicatedWorldProfile.RequiredFeatures && host.ReplayedWalRecords == 0 &&
                db.Players[actor].Currencies[0] == 45 && db.Players[partner].Currencies[0] == 67 &&
                db.Players[actor].CrewId == crewId && db.Players[partner].CrewId == crewId &&
                db.Crews[crewId].UseSharedTreasury && db.Crews[crewId].Treasury[0] == 2000 &&
                db.Crews[crewId].MemberPlayerIds.Count == 2 &&
                db.Crews[crewId].SavedMissions.Single().MissionIndex == 3 &&
                db.Crews[crewId].SavedMissions.Single().TotalPrice == 80 &&
                db.Players[actor].CanonicalAcceptRevision == 7 && db.Players[partner].CanonicalAcceptRevision == 12 &&
                db.Items[10327].OwnerPlayerId == actor && db.Items[10327].MissionIndex == 3,
                "roster, separate wallets, treasury, mission fences and cargo survive opening the restored world");
        }

        void Refused(string source, string destination)
        {
            bool refused = false;
            try { WorldBackupRestoreCli.Restore(source, destination); }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException) { refused = true; }
            Assert(refused, "invalid or overlapping restore expected to fail");
        }
        Assert(ServerCliOptions.TryParse(new[] { "--world", restored, "--name", "Temporary launch name",
            "--port", "18776", "--bind", "127.0.0.1", "--smoke-boot", "--no-pause" }, out var launchOpts, out _) &&
            DedicatedServerApp.Run(launchOpts, "0.20.0") == 0, "CLI boots a restored directory without any copied config");
        string configPath = Path.Combine(restored, "server.config.json");
        Assert(ServerConfig.TryLoadReadOnlyFromFile(configPath, out var generated, out _) &&
            generated.WorldId == cfg.WorldId && generated.Port == 7777 &&
            generated.WorldName == new ServerConfig().WorldName && !File.Exists(configPath + ".bak"),
            "the first generated config uses the verified UUID in one write and does not persist run-only CLI overrides");

        byte[] current = File.ReadAllBytes(Path.Combine(restored, "current.manifest"));
        Refused(zip, restored);
        Refused(zip, Path.Combine(world, "nested-restore"));
        Assert(File.ReadAllBytes(Path.Combine(restored, "current.manifest")).SequenceEqual(current),
            "an existing destination is never modified");

        string corrupt = Path.Combine(tempRoot, "crew-bad-backup.zip");
        File.Copy(zip, corrupt);
        using (var rewrite = ZipFile.Open(corrupt, ZipArchiveMode.Update))
        {
            var e = rewrite.Entries.Single(x => x.FullName.StartsWith("template.", StringComparison.Ordinal));
            using var stream = e.Open();
            int first = stream.ReadByte();
            stream.Position = 0;
            stream.WriteByte((byte)(first ^ 1));
        }
        string failed = Path.Combine(tempRoot, "crew-restore-must-not-publish");
        Refused(corrupt, failed);
        Assert(!Directory.Exists(failed), "bad checksum does not publish a world");

        foreach (string field in new[] { "WorldStateSha256", "ProfilesSha256", "MarketsSha256",
            "SidecarsSha256", "TemplateSha256" })
        {
            string missingHash = Path.Combine(tempRoot, "crew-backup-no-" + field + ".zip");
            File.Copy(zip, missingHash);
            using (var rewrite = ZipFile.Open(missingHash, ZipArchiveMode.Update))
            {
                var pointer = rewrite.GetEntry("current.manifest");
                var generation = rewrite.Entries.Single(e => e.FullName.EndsWith("/manifest.json", StringComparison.Ordinal));
                var names = new[] { pointer.FullName, generation.FullName };
                System.Text.Json.Nodes.JsonObject manifest;
                using (var input = pointer.Open())
                    manifest = System.Text.Json.Nodes.JsonNode.Parse(input).AsObject();
                Assert(manifest.Remove(field), "official writer supplies " + field);
                pointer.Delete();
                generation.Delete();
                var bytes = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(manifest);
                foreach (string name in names)
                {
                    using var output = rewrite.CreateEntry(name).Open();
                    output.Write(bytes);
                }
            }

            bool invalidManifest = false;
            try { WorldBackupRestoreCli.Restore(missingHash, failed); }
            catch (InvalidDataException ex)
            {
                invalidManifest = ex.Message == "Backup manifest is missing a valid checkpoint checksum.";
            }
            Assert(invalidManifest && !Directory.Exists(failed),
                "matching backup manifests without " + field + " cannot publish an incomplete checkpoint");
        }
        string unexpected = Path.Combine(tempRoot, "crew-unexpected-backup.zip");
        File.Copy(zip, unexpected);
        using (var rewrite = ZipFile.Open(unexpected, ZipArchiveMode.Update))
        using (var entry = rewrite.CreateEntry("../not-a-world-file").Open())
            entry.WriteByte(1);
        Refused(unexpected, failed);
        Assert(!Directory.Exists(failed) && !File.Exists(Path.Combine(tempRoot, "not-a-world-file")),
            "unexpected archive path is rejected before extraction");
    }
}
