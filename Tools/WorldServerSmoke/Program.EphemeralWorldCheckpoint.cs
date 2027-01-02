using System;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static byte[] BuildForageTemplate(int day, float hour, float[] cooldowns)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write((byte)0); writer.Write(1); writer.Write(-1); writer.Write(1); writer.Write(0);
        writer.Write((byte)12); writer.Write(2); writer.Write("Assembly-CSharp");
        writer.Write((byte)5); writer.Write(1); writer.Write("SaveContainer"); writer.Write(3);
        writer.Write("day"); writer.Write("time"); writer.Write("itemSpawnerCooldowns");
        writer.Write((byte)0); writer.Write((byte)0); writer.Write((byte)7);
        writer.Write((byte)8); writer.Write((byte)11); writer.Write((byte)11); writer.Write(2);
        writer.Write(day); writer.Write(hour);
        writer.Write((byte)15); writer.Write(3); writer.Write(cooldowns.Length); writer.Write((byte)11);
        foreach (float cd in cooldowns) writer.Write(cd);
        writer.Write((byte)11);
        return stream.ToArray();
    }

    private static void TestFullForageCheckpointCapacity(string tempRoot, bool legacy)
    {
        const string key = "world_ephemeral", marker = "world_forage_seed_v1";
        string name = legacy ? "full-forage-legacy" : "full-forage-blank";
        string world = Path.Combine(tempRoot, name);
        var cfg = new ServerConfig { WorldId = name, UseRealStarterWorld = false, PauseWhenEmpty = true, SecretItemRespawnDays = 1 };
        var db = WorldDatabase.CreateDefault(name);
        db.GameDay = 11;
        db.TimeOfDay = 12f;
        double now = ModStateStore.TotalGameHours(db.GameDay, db.TimeOfDay);
        byte[] originalEphemeral = null;
        if (legacy)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(0x45504831u); writer.Write(0); writer.Write(1);
            writer.Write(0); writer.Write(now - 1); // already-proven expired record beats the original permanent timer
            writer.Write(0);
            originalEphemeral = stream.ToArray();
            db.Sidecars[key] = originalEphemeral;
        }
        // Match a checkpoint previously saved by a real server (Capture
        // materializes even an empty ModStateStore independently of forage).
        new ModStateStore(db).SaveToSidecar(db);
        int n = 0;
        while (CheckpointWriter.HasSidecarRoom(db, 1))
            db.Sidecars.Add("full:forage:" + n++, new byte[] { 17 });
        Assert(!CheckpointWriter.HasSidecarRoom(db, 1) && CheckpointWriter.HasSidecarRoom(db, 0),
            "Fixture occupies exactly the full effective sidecar capacity");
        using (var writer = new CheckpointWriter(world))
        {
            writer.EnsureTemplate(legacy ? BuildForageTemplate(10, 12f, new[] { -999f, -999f, 30f, -5f }) : null);
            writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(CheckpointWriter.HasSidecarRoom(host.Database, 0) && !host.Database.Sidecars.ContainsKey(marker),
                "A full valid checkpoint must remain open and must not allocate a new marker past capacity");
            if (legacy)
            {
                Assert(host.ForageRespawnHoursInternal.Count == 2 &&
                    double.IsPositiveInfinity(host.ForageRespawnHoursInternal[1]) &&
                    Math.Abs(host.ForageRespawnHoursInternal[2] - (now + 6)) < 0.01,
                    "Deferred migration keeps source timers conservative and existing expired canonical evidence wins");
            }
            var staleSlot = new[] { -999f, 60f, 30f, -5f };
            if (!legacy)
            {
                var snap = host.CaptureVanillaExportSnapshot(shuttingDown: false);
                Assert(WorldServerHost.ProjectForageCooldownsForNativeSave(snap, staleSlot, host.Checkpoints.TemplateBytes)
                    .SequenceEqual(new[] { 0f, 0f, 0f, -5f }),
                    "A full blank template proves the empty baseline on export without allocating a row");
                host.ForageRespawnHoursInternal[1] = now + 2;
                long generation = host.Checkpoints.CurrentGeneration;
                host.ExecuteAdminCommand("save");
                Assert(host.Checkpoints.CurrentGeneration > generation &&
                    !host.Database.Sidecars.ContainsKey(key), "An unrepresentable new optional row cannot break the ordinary save");
            }
            bool exportRefused = false;
            try { host.CaptureVanillaExportSnapshot(shuttingDown: false); }
            catch (InvalidDataException) { exportRefused = true; }
            Assert(exportRefused, "Native export cannot claim complete timers while the full pack cannot store them");
            if (!legacy)
                host.PruneAndSyncForageRespawns(now + 3, rebroadcastActive: false);
            host.ExecuteAdminCommand("save");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out _) &&
                saved.Sidecars.Count == CheckpointWriter.MaxSidecarEntries &&
                !saved.Sidecars.ContainsKey(marker) &&
                (!legacy || saved.Sidecars[key].SequenceEqual(originalEphemeral)),
                "Ordinary checkpoint remains valid without rewriting source or existing ephemeral evidence");
        }
        using (var restart = new WorldServerHost(world, new NullTransport(), cfg))
        {
            Assert(CheckpointWriter.HasSidecarRoom(restart.Database, 0) && !restart.Database.Sidecars.ContainsKey(marker),
                "Full pack cold-reopens without a newly allocated marker");
            if (legacy)
            {
                Assert(double.IsPositiveInfinity(restart.ForageRespawnHoursInternal[1]) &&
                    !restart.ForageRespawnHoursInternal.ContainsKey(0),
                    "Deferred permanent timer is not repeatedly extended, and a known expired source override is not reintroduced");
                restart.Database.Sidecars.Remove("full:forage:0");
                restart.ExecuteAdminCommand("save");
            }
            else
            {
                var projected = WorldServerHost.ProjectForageCooldownsForNativeSave(
                    restart.CaptureVanillaExportSnapshot(shuttingDown: false), new[] { -999f, 24f, -5f }, restart.Checkpoints.TemplateBytes);
                Assert(projected.SequenceEqual(new[] { 0f, 0f, -5f }), "Blank source proof survives a cold reopen without a marker");
            }
        }
        if (legacy)
        {
            using var migrated = new WorldServerHost(world, new NullTransport(), cfg);
            Assert(migrated.Database.Sidecars.ContainsKey(marker) && CheckpointWriter.HasSidecarRoom(migrated.Database, 0) &&
                Math.Abs(migrated.ForageRespawnHoursInternal[1] - (now + 24)) < 0.01 &&
                !migrated.ForageRespawnHoursInternal.ContainsKey(0),
                "A later cold reopen with one free slot completes migration into the existing ephemeral row and durable marker");
            var projection = WorldServerHost.ProjectForageCooldownsForNativeSave(
                migrated.CaptureVanillaExportSnapshot(shuttingDown: false), new[] { -999f, -999f, 30f, -5f });
            Assert(projection.SequenceEqual(new[] { 0f, 24f, 6f, -5f }),
                "After capacity is available, native export includes all known remaining timers");
        }
    }

    private static void TestLegacyForageTemplateMigration(string tempRoot)
    {
        const string sidecar = "world_ephemeral";
        var config = new ServerConfig { WorldId = "legacy-forage", UseRealStarterWorld = false, PauseWhenEmpty = true, SecretItemRespawnDays = 1 };
        string world = Path.Combine(tempRoot, "legacy-forage-template");
        var db = WorldDatabase.CreateDefault(config.WorldId);
        db.GameDay = 11;
        db.TimeOfDay = 12f;
        double now = ModStateStore.TotalGameHours(db.GameDay, db.TimeOfDay);
        var source = new float[] { -999f, 30f, -999f, -5f, 1f, 30f };
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write(0x45504831u); writer.Write(0); writer.Write(2);
            writer.Write(2); writer.Write(now - 1); // a server record wins even when already expired
            writer.Write(5); writer.Write(now + 3); // a newer active server timer wins over the template
            writer.Write(0);
            db.Sidecars[sidecar] = stream.ToArray();
        }
        byte[] template = BuildForageTemplate(10, 12f, source);
        Assert(VanillaSaveImporter.TryParse(template, out var parsed, out _) &&
            parsed.ItemSpawnerCooldowns.SequenceEqual(source), "Fixture must be a genuine parsed legacy SaveContainer");
        using (var writer = new CheckpointWriter(world))
        {
            writer.EnsureTemplate(template);
            writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        using (var host = new WorldServerHost(world, new NullTransport(), config))
        {
            var forage = host.ForageRespawnHoursInternal;
            Assert(forage.Count == 3 && Math.Abs(forage[0] - (now + 24)) < 0.01 &&
                Math.Abs(forage[1] - (now + 6)) < 0.01 && Math.Abs(forage[5] - (now + 3)) < 0.01,
                "Legacy template seeds missing spots once, retaining newer and expired server records, preserving elapsed game hours");
            // Capture an active update before checkpointing, not just the previous disk sidecar.
            host.ForageRespawnHoursInternal[3] = now + 5;
            var liveExport = host.CaptureVanillaExportSnapshot(shuttingDown: false);
            var liveTimers = WorldServerHost.ProjectForageCooldownsForNativeSave(liveExport, new float[6]);
            Assert(liveTimers[3] == 5f, "An immediate live export includes the current shared forage state");
            host.Database.GameDay += 2;
            host.PruneAndSyncForageRespawns(now + 48, rebroadcastActive: false);
            host.ExecuteAdminCommand("save");
        }
        using (var restarted = new WorldServerHost(world, new NullTransport(), config))
        {
            Assert(restarted.ForageRespawnHoursInternal.Count == 0,
                "An expired migrated timer never reappears from the unchanged template on restart");
            var exported = restarted.CaptureVanillaExportSnapshot(shuttingDown: false);
            var cleared = WorldServerHost.ProjectForageCooldownsForNativeSave(exported, source);
            Assert(cleared.SequenceEqual(new[] { 0f, 0f, 0f, -5f, 0f, 0f }),
                "An empty authoritative sidecar clears stale persisted timers without losing the native unused slot");
        }
        // A genuine old native template can omit the field entirely. It is not the
        // same as an unreadable or unqualified template whose baseline is unknown.
        var bareTemplate = BuildSyntheticNrbfSave(10, 12f, 10);
        Assert(VanillaSaveImporter.TryParse(bareTemplate, out var bareSource, out _) &&
            bareSource.ItemSpawnerCooldowns == null, "Old template fixture intentionally lacks cooldown field");
        void RequireBaselineQualification(string name, byte[] raw, bool expectedKnown)
        {
            string target = Path.Combine(tempRoot, name);
            using (var writer = new CheckpointWriter(target))
            {
                writer.EnsureTemplate(raw);
                writer.WriteCheckpoint(WorldDatabase.CreateDefault(name), Array.Empty<OperationReceiptRecord>());
            }
            var localCfg = new ServerConfig { WorldId = name, UseRealStarterWorld = false, SecretItemRespawnDays = 0 };
            using (var host = new WorldServerHost(target, new NullTransport(), localCfg))
            {
                var oldSlot = new[] { -999f, -5f, 12f };
                var projected = WorldServerHost.ProjectForageCooldownsForNativeSave(
                    host.CaptureVanillaExportSnapshot(shuttingDown: false), oldSlot);
                Assert(projected.SequenceEqual(expectedKnown ? new[] { 0f, -5f, 0f } : oldSlot),
                    "Only a verified neutral/native baseline can clear stale slots: " + name);
            }
        }
        RequireBaselineQualification("legacy-forage-old-native", bareTemplate, true);
        RequireBaselineQualification("legacy-forage-unknown-template", System.Text.Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\nunknown"), false);
        RequireBaselineQualification("legacy-forage-damaged-template", bareTemplate.Take(24).ToArray(), false);
        byte[] wrongField;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream))
        {
            writer.Write((byte)0); writer.Write(1); writer.Write(-1); writer.Write(1); writer.Write(0);
            writer.Write((byte)12); writer.Write(2); writer.Write("Assembly-CSharp");
            writer.Write((byte)5); writer.Write(1); writer.Write("SaveContainer"); writer.Write(3);
            writer.Write("day"); writer.Write("time"); writer.Write("itemSpawnerCooldowns");
            writer.Write((byte)0); writer.Write((byte)0); writer.Write((byte)1);
            writer.Write((byte)8); writer.Write((byte)11); writer.Write(2);
            writer.Write(10); writer.Write(12f);
            writer.Write((byte)6); writer.Write(3); writer.Write("not a native timer array");
            writer.Write((byte)11);
            wrongField = stream.ToArray();
        }
        Assert(VanillaSaveImporter.TryParse(wrongField, out var wrongSource, out _) &&
            wrongSource.ItemSpawnerCooldowns == null, "Wrong-type fixture must pass general save parsing");
        RequireBaselineQualification("legacy-forage-wrong-field", wrongField, false);
        string badRaw = Path.Combine(tempRoot, "wrong-forage-field.save");
        File.WriteAllBytes(badRaw, wrongField);
        bool refusedRaw = false;
        try { RawSaveWorldImport.Read(badRaw); }
        catch (InvalidDataException ex) { refusedRaw = ex.Message.Contains("forage", StringComparison.OrdinalIgnoreCase); }
        Assert(refusedRaw && File.ReadAllBytes(badRaw).SequenceEqual(wrongField),
            "Raw import refuses malformed forage state before creating an authoritative empty baseline");
        string validRaw = Path.Combine(tempRoot, "valid-forage-field.save");
        File.WriteAllBytes(validRaw, template);
        var importedWithTimers = RawSaveWorldImport.Read(validRaw).CreateWorld("valid-forage-import");
        Assert(importedWithTimers.Sidecars.ContainsKey("world_forage_seed_v1") && importedWithTimers.Sidecars.ContainsKey(sidecar),
            "Raw import with actual native float[] retains its canonical timers and proof");
        File.WriteAllBytes(validRaw, bareTemplate);
        var importedWithoutTimers = RawSaveWorldImport.Read(validRaw).CreateWorld("valid-forage-empty-import");
        Assert(importedWithoutTimers.Sidecars.ContainsKey("world_forage_seed_v1") && !importedWithoutTimers.Sidecars.ContainsKey(sidecar),
            "An old but readable save with no timer field can still be imported normally");
    }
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
            // A known version with a truncated body is not an authoritative empty set either.
            byte[] damaged = data.Take(data.Length - 1).ToArray();
            string damagedWorld = Path.Combine(tempRoot, "ephemeral-damaged");
            snapshot.Sidecars[sidecar] = damaged;
            using (var writer = new CheckpointWriter(damagedWorld))
                writer.WriteCheckpoint(snapshot, Array.Empty<OperationReceiptRecord>());
            using (var broken = new WorldServerHost(damagedWorld, new NullTransport(), config))
            {
                var detached = broken.CaptureVanillaExportSnapshot(shuttingDown: false);
                Assert(detached.Sidecars.TryGetValue(sidecar, out var retained) && retained.SequenceEqual(damaged),
                    "Malformed known EPH1 body must survive snapshot capture instead of becoming empty");
                bool refused = false;
                try { WorldServerHost.ProjectForageCooldownsForNativeSave(detached, new float[64]); }
                catch (InvalidDataException) { refused = true; }
                Assert(refused, "Native export must refuse unreadable world cooldown state");
                broken.ExecuteAdminCommand("save");
                Assert(broken.Database.Sidecars[sidecar].SequenceEqual(damaged), "Damaged sidecar must survive saving");
            }
            using (var brokenRestart = new WorldServerHost(damagedWorld, new NullTransport(), config))
                Assert(brokenRestart.Database.Sidecars[sidecar].SequenceEqual(damaged), "Damaged sidecar must survive restart");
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
