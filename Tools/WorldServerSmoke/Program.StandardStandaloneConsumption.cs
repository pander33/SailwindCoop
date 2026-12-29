using System;
using System.Linq;
using System.IO;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestStandardStandaloneConsumption(string tempRoot)
    {
        ServerConfig ConfigFor(string name) => new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), Port = 0, ShareMods = false };
        WorldServerHost Open(string world, ServerConfig config, bool offline = false) =>
            new WorldServerHost(world, new NullTransport(), config, prelockedCheckpoints: null,
                offlineMaintenanceMode: offline, standardStandaloneWorlds: true);

        const DurableWorldFeatures standardFeatures = DedicatedWorldProfile.RequiredFeatures;
        Assert((int)standardFeatures == 3056, "one production mask including durable native mushroom delivery");
        AssertLayoutRefused(() => DurableWorldLayout.Encode(DurableWorldFeatures.CompleteNativeConsumptionV1));
        string Witness(string root) => string.Join("\n", Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .OrderBy(f => f, StringComparer.Ordinal).Select(f => f + ":" + CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(f))));

        foreach (bool copiedOldSettings in new[] { false, true })
        {
            string key = copiedOldSettings ? "standard-consume-copied-config" : "standard-consume-default";
            string world = Path.Combine(tempRoot, key);
            var cfg = ConfigFor(key);
            if (copiedOldSettings)
            {
                cfg.DurableCommandWorld = cfg.DurableNativeConsumptionV1 = cfg.DurableHandTransfersV1 = false;
                cfg.NativeOnsenPurchases = cfg.VanillaWarehouseCheckout = cfg.AtomicNativeShipyard = true;
                cfg.VanillaShelfReservations = cfg.AllowCargoMarketReseed = true;
                cfg.CrewMode = ServerConfig.CrewModeSingleCrew;
                cfg.SpawnPolicy = ServerConfig.SpawnPolicyServerRegion;
                cfg.MissionTimerMode = ServerConfig.CrewOnlineTime; // An explicit server gameplay policy, not a retired protocol switch.
                cfg.AllowAllOnlineSleepFastForward = false;
                cfg.Port = 17777;
                cfg.LockVesselsToCrew = true; // An explicit server access policy, not a second protocol.
            }
            using (var created = Open(world, cfg))
            {
                Assert(created.Database.IsDurableCommandWorld && created.Database.RequiresNativeConsumption && created.Database.RequiresMushroomDelivery && created.RequiresScopedAuthorityV1 &&
                    created.Checkpoints.CurrentGeneration > 0 &&
                    DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(world)) == standardFeatures,
                    "fresh standalone world publishes the required layout even with copied pre-release flags");
                Assert(!cfg.DurableCommandWorld.HasValue && !cfg.DurableNativeConsumptionV1.HasValue &&
                    !cfg.DurableHandTransfersV1.HasValue && !cfg.AtomicNativeWater && !cfg.RequireScopedAuthorityV1 &&
                    !cfg.NativeOnsenPurchases && !cfg.VanillaWarehouseCheckout && !cfg.AtomicNativeShipyard &&
                    !cfg.AuthoritativeCargoTrade && !cfg.AuthoritativeCargoCarrierFees && !cfg.OwnerBoundFinancedCargo &&
                    !cfg.VanillaShelfReservations && !cfg.AllowCargoMarketReseed &&
                    cfg.CrewMode == ServerConfig.CrewModeSoloTeams && cfg.SpawnPolicy == ServerConfig.SpawnPolicyPlayerChoice &&
                    cfg.AllowAllOnlineSleepFastForward,
                    "copied settings cannot select an alternative gameplay path");
                string rendered = cfg.ToJson();
                Assert(!rendered.Contains("CrewMode") &&
                    !rendered.Contains("SpawnPolicy") && !rendered.Contains("DurableNativeConsumptionV1") &&
                    rendered.Contains("MissionTimerMode") &&
                    rendered.Contains("Port"), "current config output contains operator controls, not retired gameplay switches");
                if (copiedOldSettings)
                    Assert(cfg.Port == 17777 && cfg.LockVesselsToCrew && cfg.MissionTimerMode == ServerConfig.CrewOnlineTime,
                        "operator and access settings remain effective");
            }
            using (var reopened = Open(world, cfg))
                Assert(reopened.Database.RequiredDurableFeatures == standardFeatures && reopened.RequiresScopedAuthorityV1 && reopened.WorldBootstrapOrigin.StartsWith("checkpoint-gen-"),
                    "saved layout is used on restart without config changes");
            using (var maintenance = Open(world, cfg, offline: true))
                Assert(maintenance.Database.RequiredDurableFeatures == standardFeatures && maintenance.RequiresScopedAuthorityV1, "offline maintenance reads that same stored layout");
        }

        foreach (bool previousDurable in new[] { false, true })
        {
            string key = previousDurable ? "standard-consume-existing-wst8" : "standard-consume-existing-wst7";
            string world = Path.Combine(tempRoot, key);
            var cfg = ConfigFor(key);
            if (previousDurable) cfg.DurableCommandWorld = true;
            using (var previous = new WorldServerHost(world, new NullTransport(), cfg))
                Assert(previous.Database.IsDurableCommandWorld == previousDurable && !previous.Database.RequiresNativeConsumption,
                    "existing fixture uses its original layout");
            cfg.DurableNativeConsumptionV1 = true; // An obsolete opt-in cannot migrate an existing world.
            string before = Witness(world);
            AssertLayoutRefused(() => { using var unsupported = Open(world, cfg); });
            Assert(before == Witness(world), "refusing an old world cannot write, release items or replay its WAL");
            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out _) &&
                saved.IsDurableCommandWorld == previousDurable, "operators can still inspect the old checkpoint offline");
        }

        // Even a previously complete pre-update Dedicated world (1008) is not relabeled.
        string partial = Path.Combine(tempRoot, "standard-consume-before-complete");
        var oldConfig = ConfigFor("old");
        using (var writer = new CheckpointWriter(partial))
        {
            writer.AcquireWorldLock();
            const DurableWorldFeatures former = standardFeatures & ~DurableWorldFeatures.StrangeMushroomDeliveryV1;
            var db = WorldDatabase.CreateDefault(oldConfig.WorldId);
            db.InitializeDurableCommandWorld(former);
            writer.CreateFreshDurableCommandLayout(former);
            writer.EnsureTemplate();
            writer.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        using (var older = new WorldServerHost(partial, new NullTransport(), oldConfig,
            prelockedCheckpoints: null, offlineMaintenanceMode: true))
            Assert(older.Database.RequiresCompleteNativeConsumption && !older.Database.RequiresMushroomDelivery &&
                !older.CompleteNativeConsumptionEnabled, "an older readable layout does not advertise CNC3 recovery");
        var original = Witness(partial);
        AssertLayoutRefused(() => { using var unsupported = Open(partial, oldConfig); });
        Assert(original == Witness(partial), "previous Dedicated profile is not opened, upgraded or overwritten");

        var interrupted = ConfigFor("standard-consume-interrupted");
        string interruptedPath = Path.Combine(tempRoot, interrupted.WorldId);
        using (var prelocked = new CheckpointWriter(interruptedPath))
        {
            prelocked.AcquireWorldLock();
            prelocked.AfterDurableLayoutFenceForTest = () => throw new IOException("injected first-layout restart");
            bool fault = false;
            try
            {
                using var stopped = new WorldServerHost(interruptedPath, new NullTransport(), interrupted,
                    prelocked, standardStandaloneWorlds: true);
            }
            catch (IOException e) when (e.Message == "injected first-layout restart") { fault = true; }
            Assert(fault, "the interruption occurs after writing the required marker");
        }
        AssertLayoutRefused(() => { using var host = Open(interruptedPath, interrupted); });
        Assert(DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(interruptedPath)) == standardFeatures &&
            !File.Exists(Path.Combine(interruptedPath, "current.manifest")) && !File.Exists(Path.Combine(interruptedPath, "template.save")),
            "an interrupted first layout must not initialize a second world or replace its marker");

        foreach (string relativeArtifact in new[] { "current.manifest", Path.Combine("operations", "orphan.journal") })
        {
            var damaged = ConfigFor("standard-consume-existing-artifact-" + Path.GetFileName(relativeArtifact));
            string damagedPath = Path.Combine(tempRoot, damaged.WorldId);
            string existing = Path.Combine(damagedPath, relativeArtifact);
            Directory.CreateDirectory(Path.GetDirectoryName(existing));
            File.WriteAllText(existing, "not a usable checkpoint");
            AssertLayoutRefused(() => { using var host = Open(damagedPath, damaged); });
            Assert(File.ReadAllText(existing) == "not a usable checkpoint" &&
                !CheckpointWriter.HasDurableCommandLayoutIn(damagedPath),
                "an unreadable manifest or orphan journal cannot be replaced with a fresh world");
        }

        void ConfigRefusal(string world, ServerConfig cfg, string reason)
        {
            var broken = Path.Combine(world, "server.config.json");
            var good = broken + ".bak";
            File.WriteAllText(broken, "broken JSON");
            File.WriteAllText(good, "{\"WorldDirectory\":\".\",\"WorldId\":\"\"}");
            string before = Witness(world);
            var options = new SailwindCoop.Server.ServerCliOptions { BaseDir = world, ConfigArg = broken, WorldArg = world };
            AssertLayoutRefused(() => SailwindCoop.Server.DedicatedServerApp.ResolveStartupConfig(options, out _, out _, out _, out _));
            AssertLayoutRefused(() => { using var host = Open(world, cfg); });
            Assert(before == Witness(world), reason + ": no config recovery, world-lock rewrite or gameplay state changes");
        }

        foreach (string remnant in new[] { "template.save", "plugin_data", "marker-only" })
        {
            string dir = Path.Combine(tempRoot, "preflight-" + remnant);
            Directory.CreateDirectory(dir);
            if (remnant == "marker-only")
            {
                Directory.CreateDirectory(Path.Combine(dir, "generations"));
                File.WriteAllBytes(Path.Combine(dir, CheckpointWriter.DurableCommandArchiveMarker), DurableWorldLayout.Encode(standardFeatures));
            }
            else if (remnant == "plugin_data") Directory.CreateDirectory(Path.Combine(dir, remnant));
            else File.WriteAllText(Path.Combine(dir, remnant), "partial fixture");
            ConfigRefusal(dir, ConfigFor("partial"), remnant);
            Assert(!Directory.Exists(Path.Combine(dir, "operations")), "no WAL opened on refusal");
        }

        string conflict = Path.Combine(tempRoot, "preflight-conflicting-pointers");
        var firstConfig = ConfigFor("pointer-world");
        using (var host = Open(conflict, firstConfig))
        {
            // A second host must not rewrite a live lock or run against a stale validated snapshot.
            string ReadLiveLock() { if (!OperatingSystem.IsWindows()) return ""; using var f = new FileStream(Path.Combine(conflict, "world.lock"), FileMode.Open, FileAccess.Read, FileShare.ReadWrite); using var r = new StreamReader(f); return r.ReadToEnd(); }
            string liveLock = ReadLiveLock();
            bool locked = false;
            try { using var contender = Open(conflict, firstConfig); } catch (IOException) { locked = true; }
            Assert(locked && ReadLiveLock() == liveLock, "only the lock owner may open the WAL");
        }
        var previousPointer = Path.Combine(conflict, "previous.manifest");
        var alternate = GenerationManifest.FromJson(File.ReadAllText(Path.Combine(conflict, "current.manifest")));
        alternate.WorldId = Guid.NewGuid().ToString("N"); // same format but a different world
        File.WriteAllText(previousPointer, alternate.ToJson());
        ConfigRefusal(conflict, firstConfig, "conflicting fallback");
        alternate.WorldId = firstConfig.WorldId;
        alternate.SchemaVersion = WorldDatabase.CurrentSchemaVersion;
        File.WriteAllText(previousPointer, alternate.ToJson());
        ConfigRefusal(conflict, firstConfig, "fallback to an incompatible format");

        var staged = ConfigFor("standard-consume-reject-rescue");
        staged.DurableCommandWorld = staged.DurableRescueV1 = true;
        string stagedPath = Path.Combine(tempRoot, staged.WorldId);
        using (var host = Open(stagedPath, staged))
            Assert(host.Database.RequiredDurableFeatures == standardFeatures && !staged.DurableRescueV1.HasValue,
                "a retired recovery flag cannot select a second fresh-world profile");
    }
}
