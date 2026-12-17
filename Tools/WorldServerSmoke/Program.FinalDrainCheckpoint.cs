using System;
using System.IO;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestFinalDrainCheckpointRetry(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "final-drain-retry");
        var cfg = new ServerConfig { WorldId = "final-drain-retry", UseRealStarterWorld = false, PauseWhenEmpty = false };
        var plugin = new FinalDrainProbePlugin();
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            VesselRecord vessel = host.Database.AddStarterVessel(101, new Vector3(10f, 0f, 10f));
            var previous = host.WriteEmbeddedCheckpoint();
            uint occupiedNetId = 7;
            vessel.RealPos = new Vector3(23f, 0f, 31f);
            vessel.AssignedBubbleId = occupiedNetId;
            host.OnPeerConnected(1, "test-peer");
            host.RegisterServerPlugin(plugin);
            int writes = 0;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                if (++writes == 1) throw new IOException("injected final manifest publication failure");
                Assert(plugin.ShutdownCount == 1 && host.IsDraining && host.ConnectedPeerCount == 0,
                    "cleanup must have completed once before the retry");
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var oldWorld, out _, out var oldManifest) &&
                       oldManifest.Generation == previous.Generation && oldWorld.Vessels[vessel.VesselId].RealPos.x == 10f,
                    "failed publication must not replace the previous valid pointer");
            };

            Assert(host.TryFinalizeShutdown(out string error) && error == "" && writes == 2,
                "stop entry point must complete a transient checkpoint failure: " + error);
            long serverTick = host.Database.ServerTick;
            host.Tick(host.ClockMs + 6000L);
            host.DrainAndSave();
            Assert(host.Database.ServerTick == serverTick && writes == 2,
                "a final drain must stop ticks and repeated stop must not save again");
        }
        Assert(plugin.ShutdownCount == 1, "Dispose must not repeat plugin shutdown");
        using (var restarted = new WorldServerHost(world, new NullTransport(), cfg))
        {
            foreach (VesselRecord v in restarted.Database.Vessels.Values)
                if (v.RealPos.x == 23f && v.RealPos.z == 31f) return;
            throw new Exception("restart did not load the final vessel position");
        }
    }

    private static void TestFinalDrainCheckpointFailure(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "final-drain-failure");
        var cfg = new ServerConfig { WorldId = "final-drain-failure", UseRealStarterWorld = false };
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        long oldGeneration;
        int writes = 0;
        using (host)
        {
            oldGeneration = host.WriteEmbeddedCheckpoint().Generation;
            host.Checkpoints.BeforeCurrentManifestPublishForTest = () =>
            {
                writes++;
                throw new IOException("injected persistent checkpoint failure");
            };
            Assert(!host.TryFinalizeShutdown(out string error) && error.Contains("injected persistent checkpoint failure"),
                "do not report successful shutdown after both writes fail: " + error);
            Assert(host.ExecuteAdminCommand("save").StartsWith("Final shutdown", StringComparison.Ordinal) &&
                   host.ExecuteAdminCommand("status").StartsWith("World=", StringComparison.Ordinal),
                "failed final drain must still allow status but must not accept a later admin save");
        }

        Assert(writes == 2, "Dispose must not silently retry after the terminal shutdown report");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var manifest) &&
               manifest.Generation == oldGeneration, "persistent failure must preserve the previous checkpoint");
    }

    private sealed class FinalDrainProbePlugin : ISailwindServerPlugin
    {
        public int ShutdownCount;
        public int TargetServerPluginApiVersion => 3;
        public string PluginGuid => "com.smoke.finaldrain";
        public string DisplayName => "Final drain probe";
        public string Version => "1.0.0";
        public void Initialize(ISailwindServerContext context) { }
        public void Shutdown() => ShutdownCount++;
        public void OnServerTick(long serverTick, double deltaSeconds) { }
        public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
        public void OnPeerJoined(PeerSessionSnapshot peer) { }
        public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }
        public bool OnConsoleOrAdminCommand(AdminCommandContext cmd) => false;
        public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();
    }
}
