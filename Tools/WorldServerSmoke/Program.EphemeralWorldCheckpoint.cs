using System;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestEphemeralWorldCheckpoint(string tempRoot)
    {
        const string sidecar = "world_ephemeral";
        var config = new ServerConfig { WorldId = "ephemeral", UseRealStarterWorld = false, PauseWhenEmpty = true, SecretItemRespawnDays = 0 };
        string world = Path.Combine(tempRoot, "ephemeral-checkpoint");
        string restored = Path.Combine(tempRoot, "ephemeral-restored");
        long oldUptime = 2000000;
        var vessel = new VesselRecord { Sails = new[] { new NetSailConfiguration { Height = 4 }, null } };
        var clone = vessel.Clone();
        vessel.Sails[0].Height = 6;
        Assert(clone.Sails.Length == 2 && clone.Sails[0].Height == 4 && clone.Sails[1] == null,
            "Vessel snapshot clones sails and preserves null slots");

        using (var seed = new WorldServerHost(world, new NullTransport(), config))
        {
            Assert(!seed.Database.Sidecars.ContainsKey(sidecar), "Legacy checkpoint without ephemeral sidecar must boot");
            seed.Tick(oldUptime);
            long nowMs = oldUptime + 100;
            double hours = ModStateStore.TotalGameHours(seed.Database.GameDay, seed.Database.TimeOfDay);
            var earlier = new ShopTakenMsg { PrefabIndex = 8, Pos = Vector3.zero };
            seed.RecordRecentShopTakenExternal(earlier, nowMs - 3L * ShopTakenMsg.RespawnMs);
            Assert(seed.RecordRecentShopTakenExternal(earlier, nowMs - 2L * ShopTakenMsg.RespawnMs - 1) == 1 &&
                seed.RecordRecentShopTakenExternal(earlier, nowMs - 2L * ShopTakenMsg.RespawnMs) == ShopTakenMsg.RespawnMs,
                "Only a report after the original cooldown expired starts a new shelf cycle");
            seed.RecordRecentShopTakenExternal(new ShopTakenMsg { PrefabIndex = 5, Pos = Vector3.zero }, nowMs - 2 * ShopTakenMsg.RespawnMs);
            var shelf = new ShopTakenMsg { PrefabIndex = 7, Pos = Vector3.one };
            Assert(seed.RecordRecentShopTakenExternal(shelf, nowMs - 12000) == ShopTakenMsg.RespawnMs &&
                seed.RecordRecentShopTakenExternal(shelf, nowMs) == ShopTakenMsg.RespawnMs - 12000,
                "Repeated vanilla report must not extend an existing shelf deadline");
            seed.ForageRespawnHoursInternal[2] = hours - 1;
            seed.ForageRespawnHoursInternal[4] = hours + 1;
            seed.ForageRespawnHoursInternal[5] = double.PositiveInfinity;
            seed.HouseDoorStatesInternal[42] = true;
            seed.HouseDoorStatesInternal[64] = false;
            seed.Database.Sidecars["test_sibling"] = new byte[] { 42 };
            seed.ExecuteAdminCommand("save");
            seed.SimulateCrashDispose();
        }
        // Copy only the allowlisted files used by WorldBackupService; no WAL, config or loose sidecars.
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest), "Saved checkpoint is valid");
        string gen = "generations/" + manifest.Generation.ToString("D6", System.Globalization.CultureInfo.InvariantCulture) + "/";
        foreach (string file in new[] { "template.save", "current.manifest", gen + "manifest.json", gen + "world-state.bin",
            gen + "profiles.bin", gen + "markets.bin", gen + "sidecars/sidecars.pack" })
        {
            string target = Path.Combine(restored, file);
            Directory.CreateDirectory(Path.GetDirectoryName(target));
            File.Copy(Path.Combine(world, file), target);
        }

        var transport = new CapturingTransport();
        using (var restart = new WorldServerHost(restored, transport, config))
        {
            byte[] data = restart.Database.Sidecars[sidecar];
            Assert(restart.Database.Sidecars["test_sibling"].SequenceEqual(new byte[] { 42 }), "Must preserve other sidecars");
            Assert(restart.HouseDoorStatesInternal.Count == 2 && restart.HouseDoorStatesInternal[42] &&
                !restart.HouseDoorStatesInternal[64], "Open and closed door states must survive");
            Assert(restart.ForageRespawnHoursInternal.Count == 2 && restart.ForageRespawnHoursInternal.ContainsKey(4) &&
                double.IsPositiveInfinity(restart.ForageRespawnHoursInternal[5]), "Only active and permanent forage states survive");

            var receiver = new WorldClientSession { SessionId = 123 };
            var replay = typeof(WorldServerHost).GetMethod("ReplayBubbleWorldState", BindingFlags.Instance | BindingFlags.NonPublic);
            replay.Invoke(restart, new object[] { receiver, restart.ClockMs + 100L });
            var shop = transport.Sent.Select(p => p.Msg).OfType<ShopTakenMsg>().Single();
            Assert(shop.PrefabIndex == 7 && shop.RemainingMs > 0 && shop.RemainingMs < ShopTakenMsg.RespawnMs - 10000,
                "Store cooldown must restore remaining duration, not old process uptime or full respawn");
            transport.Sent.Clear();
            restart.Database.TimeOfDay += 1.5f;
            replay.Invoke(restart, new object[] { receiver, restart.ClockMs + ShopTakenMsg.RespawnMs });
            Assert(!transport.Sent.Any(p => p.Msg is ShopTakenMsg), "Shop entry must expire after restart");
            Assert(transport.Sent.Select(p => p.Msg).OfType<ForageTakenMsg>().Single().Spawner == 5,
                "Elapsed in-game hours expire normal forage, not the permanent marker");

            // A valid older binary must not partially restore or clobber future optional sidecar contents.
            byte[] unknown = (byte[])data.Clone();
            unknown[0] ^= 0x80;
            string futureWorld = Path.Combine(tempRoot, "ephemeral-future");
            var snapshot = restart.Database.CloneSnapshot();
            snapshot.Sidecars[sidecar] = unknown;
            using (var writer = new CheckpointWriter(futureWorld))
                writer.WriteCheckpoint(snapshot, Array.Empty<OperationReceiptRecord>());
            using (var future = new WorldServerHost(futureWorld, new NullTransport(), config))
            {
                Assert(future.HouseDoorStatesInternal.Count == 0 && future.ForageRespawnHoursInternal.Count == 0,
                    "Unknown sidecar version must be ignored");
                future.ExecuteAdminCommand("save");
                Assert(future.Database.Sidecars[sidecar].SequenceEqual(unknown), "Unknown sidecar bytes must survive saving");
            }
        }

        // Legacy permanent entries (PositiveInfinity) migrate to SecretItemRespawnDays when > 0.
        var timedCfg = new ServerConfig { WorldId = "ephemeral", UseRealStarterWorld = false, PauseWhenEmpty = true, SecretItemRespawnDays = 100 };
        using (var migrated = new WorldServerHost(restored, new NullTransport(), timedCfg))
        {
            double migratedNow = ModStateStore.TotalGameHours(migrated.Database.GameDay, migrated.Database.TimeOfDay);
            Assert(migrated.ForageRespawnHoursInternal.ContainsKey(5) &&
                !double.IsPositiveInfinity(migrated.ForageRespawnHoursInternal[5]) &&
                Math.Abs(migrated.ForageRespawnHoursInternal[5] - (migratedNow + 2400.0)) < 0.01,
                "Legacy PositiveInfinity spot migrates to 100 game days when SecretItemRespawnDays=100");
        }

        // Solo save cooldown seeding: imports -999f and >0.1f while skipping unused (-5f) and >300m poll (<=0.1f).
        var seededDb = WorldDatabase.CreateDefault("ephemeral-seed");
        seededDb.GameDay = 10;
        seededDb.TimeOfDay = 12f;
        WorldServerHost.SeedForageIntoEphemeralSidecar(seededDb, new[]
        {
            0f,         // ready
            -5f,        // unused slot in vanilla ItemSpawners.cooldowns
            0.062f,     // >300m polling backoff
            21.5f,      // active forage cooldown
            -999f,      // taken one-time/secret world spawn
            float.NaN,  // malformed
            1e30f,      // unbounded corrupt positive cooldown
        });
        string seededDir = Path.Combine(tempRoot, "ephemeral-seeded-import");
        using (var writer = new CheckpointWriter(seededDir))
            writer.WriteCheckpoint(seededDb, Array.Empty<OperationReceiptRecord>());
        var importCfg = new ServerConfig { WorldId = "ephemeral-seed", UseRealStarterWorld = false, PauseWhenEmpty = true, SecretItemRespawnDays = 100 };
        using (var imported = new WorldServerHost(seededDir, new NullTransport(), importCfg))
        {
            double importHours = ModStateStore.TotalGameHours(10, 12f);
            Assert(imported.ForageRespawnHoursInternal.Count == 2 &&
                !imported.ForageRespawnHoursInternal.ContainsKey(0) &&
                !imported.ForageRespawnHoursInternal.ContainsKey(1) &&
                !imported.ForageRespawnHoursInternal.ContainsKey(2) &&
                !imported.ForageRespawnHoursInternal.ContainsKey(5) &&
                !imported.ForageRespawnHoursInternal.ContainsKey(6) &&
                Math.Abs(imported.ForageRespawnHoursInternal[3] - (importHours + 21.5)) < 0.01 &&
                Math.Abs(imported.ForageRespawnHoursInternal[4] - (importHours + 2400.0)) < 0.01,
                "Solo save import keeps only bounded active forage (>0.1f) and taken secret (-999f) spawners");
        }
    }
}
