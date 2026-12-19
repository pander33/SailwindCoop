using System.IO;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestStandardStandaloneConsumption(string tempRoot)
    {
        ServerConfig ConfigFor(string name) => new ServerConfig { WorldId = name, Port = 0, ShareMods = false };
        WorldServerHost Open(string world, ServerConfig config, bool offline = false) =>
            new WorldServerHost(world, new NullTransport(), config, prelockedCheckpoints: null,
                offlineMaintenanceMode: offline, standardStandaloneWorlds: true);

        const DurableWorldFeatures standardFeatures =
            DurableWorldFeatures.NativeConsumptionV1 | DurableWorldFeatures.HandTransfersV1 |
            DurableWorldFeatures.NativeWaterV1 | DurableWorldFeatures.ScopedAuthorityV1;

        foreach (bool copiedOldSettings in new[] { false, true })
        {
            string key = copiedOldSettings ? "standard-consume-copied-config" : "standard-consume-default";
            string world = Path.Combine(tempRoot, key);
            var cfg = ConfigFor(key);
            if (copiedOldSettings)
                cfg.DurableCommandWorld = cfg.DurableNativeConsumptionV1 = cfg.DurableHandTransfersV1 = false;
            using (var created = Open(world, cfg))
            {
                Assert(created.Database.IsDurableCommandWorld && created.Database.RequiresNativeConsumption && created.RequiresScopedAuthorityV1 &&
                    created.Checkpoints.CurrentGeneration > 0 &&
                    DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(world)) == standardFeatures,
                    "fresh standalone world publishes the required layout even with copied pre-release flags");
                Assert(cfg.DurableCommandWorld == (copiedOldSettings ? (bool?)false : null) &&
                    cfg.DurableNativeConsumptionV1 == (copiedOldSettings ? (bool?)false : null) &&
                    cfg.DurableHandTransfersV1 == (copiedOldSettings ? (bool?)false : null) &&
                    !cfg.AtomicNativeWater && !cfg.RequireScopedAuthorityV1,
                    "layout creation must not mutate or seed config flags");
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
            using (var reopened = Open(world, cfg))
                Assert(reopened.Database.IsDurableCommandWorld == previousDurable && reopened.Database.RequiredDurableFeatures == DurableWorldFeatures.None && !reopened.RequiresScopedAuthorityV1 &&
                    CheckpointWriter.HasDurableCommandLayoutIn(world) == previousDurable,
                    "open an existing WST7 or WST8 without converting or requiring a new client feature");
        }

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

        var staged = ConfigFor("standard-consume-reject-rescue");
        staged.DurableCommandWorld = staged.DurableRescueV1 = true;
        string stagedPath = Path.Combine(tempRoot, staged.WorldId);
        AssertLayoutRefused(() => { using var host = Open(stagedPath, staged); });
        Assert(!CheckpointWriter.HasDurableCommandLayoutIn(stagedPath), "incompatible staged mode fails before writing a marker");
    }
}
