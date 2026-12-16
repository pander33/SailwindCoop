using System.IO;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEmbeddedManualCheckpointSidecar(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "embedded-manual-sidecar");
        var cfg = new ServerConfig { WorldId = "embedded-manual-sidecar", UseRealStarterWorld = false };
        long generation;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            host.HouseDoorStatesInternal[42] = true;
            host.HouseDoorStatesInternal[64] = false;
            host.Database.Sidecars["fixture-sibling"] = new byte[] { 5 };
            generation = host.WriteEmbeddedCheckpoint().Generation;
            // Do not exercise the shutdown save: reload the manual snapshot alone.
            host.SimulateCrashDispose();
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out var manifest) &&
               manifest.Generation == generation && saved.Sidecars.ContainsKey("world_ephemeral") &&
               saved.Sidecars.TryGetValue("fixture-sibling", out byte[] marker) && marker.Length == 1 && marker[0] == 5,
            "manual embedded checkpoint must refresh ephemeral state and preserve sibling sidecars");
        using (var restarted = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(restarted.HouseDoorStatesInternal[42] && !restarted.HouseDoorStatesInternal[64],
                "manual embedded checkpoint must restore both open and closed doors");
    }
}
