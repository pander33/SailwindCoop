using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // --server-perf: real status and persistence implementations; synthetic data only.
    // No listener, Unity, real save or persisted player profile is accessed.
    private static int RunServerPerf()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        var cfg = new ServerConfig { CheckpointKeepGenerations = 3 };
        var identity = new IdentityStore(cfg);
        var sessions = new List<WorldClientSession>();
        Dictionary<string, object> Panel(WorldDatabase db) =>
            WorldServerHost.BuildPanelStatusObjectCore(db, cfg, identity, null, 1, 0,
                sessions, 0, 0, false, false, "loaded", "running", 7777, 0, "bench", null, null);
        var small = ServerPerfWorld(4, 16, 0);
        var db = ServerPerfWorld(64, 64, 1500);
        foreach (var world in new[] { small, db })
        {
            // Nonempty, stale, duplicate and cross-crew explicit IDs. Compute oracle
            // separately using the original union, including contracts with no link.
            var rows = (List<object>)Panel(world)["crews"];
            Assert(rows.Count == world.Crews.Count, "panel crew count");
            foreach (Dictionary<string, object> row in rows)
            {
                CrewRecord crew = world.Crews[Guid.Parse((string)row["crewId"])];
                var expected = new HashSet<Guid>();
                foreach (Guid id in crew.ActiveContracts)
                    if (world.Contracts.TryGetValue(id, out var c) && !c.Completed && !c.Abandoned)
                        expected.Add(id);
                foreach (var contract in world.Contracts.Values)
                    if (!contract.Completed && !contract.Abandoned && contract.CrewId == crew.CrewId)
                        expected.Add(contract.ContractId);
                Assert((int)row["activeMissionCount"] == expected.Count, "panel active mission count");
            }
        }
        Console.WriteLine("Synthetic offline server: " + Environment.Version
            + ", panel includes 2 profiles per crew; checkpoint 1500 items + 256 KiB sidecar");
        ServerPerfMeasure("panel 4 crews/64 contracts", 24, 100, 8, () => GC.KeepAlive(Panel(small)));
        ServerPerfMeasure("panel 64 crews/4096 contracts", 16, 80, 2, () => GC.KeepAlive(Panel(db)));
        DirectoryInfo temp = Directory.CreateTempSubdirectory("sailwind-server-perf-");
        try
        {
            using (var storage = new WorldStorageService(temp.FullName, cfg))
            {
                storage.BindLoadedState(db, "loaded", 0);
                GenerationManifest last = null;
                void Save()
                {
                    db.ServerTick++;
                    last = storage.WriteAndPruneCheckpoint(cfg, null);
                }
                ServerPerfMeasure("durable checkpoint+verify+prune", 4, 20, 1, Save);
                Console.WriteLine("fixture hashes world=" + last.WorldStateSha256
                    + " profiles=" + last.ProfilesSha256);
                // Public benchmark source also compiles against the pre-instrumented server.
                var stats = typeof(WorldStorageService).GetProperty("Performance",
                    BindingFlags.NonPublic | BindingFlags.Instance)?.GetValue(storage);
                if (stats != null)
                {
                    var metrics = (Dictionary<string, object>)stats.GetType().GetMethod("ToStatus",
                        BindingFlags.NonPublic | BindingFlags.Instance).Invoke(stats, null);
                    foreach (var kv in metrics)
                        if (kv.Key.StartsWith("last", StringComparison.Ordinal) || kv.Key == "maxCheckpointMs")
                            Console.WriteLine(kv.Key + "=" + kv.Value);
                    Assert(Convert.ToInt64(metrics["checkpointCount"]) == 24, "checkpoint metrics count");
                }
                void Load()
                {
                    Assert(CheckpointWriter.TryLoadLatestValidReadOnly(temp.FullName, out var loaded,
                        out _, out var manifest) && manifest.Generation == last.Generation
                        && loaded.Items.Count == db.Items.Count && loaded.Players.Count == db.Players.Count
                        && loaded.Contracts.Count == db.Contracts.Count
                        && loaded.Sidecars["perf"].Length == 256 * 1024, "verified roundtrip");
                }
                ServerPerfMeasure("verified read-only restore", 6, 40, 1, Load);
                // Simulate an interrupted write only in this freshly generated fixture.
                string worldPath = Path.Combine(temp.FullName, "generations",
                    last.Generation.ToString("D6"), "world-state.bin");
                using (var stream = new FileStream(worldPath, FileMode.Open, FileAccess.Write))
                    stream.SetLength(stream.Length - 1);
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(temp.FullName, out var previous,
                    out _, out var fallback) && fallback.Generation == last.Generation - 1
                    && previous.ServerTick == db.ServerTick - 1, "verified fallback to previous");
                Console.WriteLine("PASS panel union, checkpoint roundtrip and previous-generation recovery");
            }
        }
        finally
        {
            temp.Delete(recursive: true);
        }
        return 0;
    }

    private static WorldDatabase ServerPerfWorld(int crews, int perCrew, int items)
    {
        var db = new WorldDatabase { WorldId = "perf-world", NextItemId = (uint)items + 1000 };
        Guid Id(int n) => new Guid(n, 0, 1, 0, 0, 0, 0, 0, 0, 0, 1);
        for (int i = 0; i < crews; i++)
        {
            var crew = new CrewRecord { CrewId = Id(i + 1), Name = "crew-" + i };
            db.Crews.Add(crew.CrewId, crew);
            for (int j = 0; j < 2; j++)
            {
                Guid player = Id(1000 + 2 * i + j);
                db.Players.Add(player, new PlayerRecord { PlayerId = player, CrewId = crew.CrewId,
                    LastSeenUtcMs = i * 2 + j, Name = "player-" + (i * 2 + j) });
                crew.MemberPlayerIds.Add(player);
            }
            crew.LeaderPlayerId = crew.MemberPlayerIds[0];
            for (int j = 0; j < perCrew; j++)
            {
                Guid id = Id(10000 + i * perCrew + j);
                db.Contracts.Add(id, new ContractRecord { ContractId = id, CrewId = crew.CrewId,
                    Completed = j % 4 == 0, Abandoned = j % 4 == 1, IsCrewContract = true });
                if (j % 3 == 0) crew.ActiveContracts.Add(id);
            }
            crew.ActiveContracts.Add(Id(10003));
            crew.ActiveContracts.Add(Id(10003));
            crew.ActiveContracts.Add(Id(90000));
        }
        for (uint i = 0; i < items; i++)
            db.Items.Add(i + 1000, new ItemRecord { ItemId = i + 1000, PrefabIndex = 42 });
        db.Sidecars["perf"] = new byte[256 * 1024];
        return db;
    }

    private static void ServerPerfMeasure(string name, int warmup, int samples, int batch, Action run)
    {
        for (int i = 0; i < warmup; i++) run();
        var times = new double[samples];
        long bytes = 0;
        for (int i = 0; i < samples; i++)
        {
            long before = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int j = 0; j < batch; j++) run();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds / batch;
            bytes += GC.GetAllocatedBytesForCurrentThread() - before;
        }
        Array.Sort(times);
        Console.WriteLine($"{name} n={samples}x{batch} p50={times[(samples - 1) / 2]:F4}ms "
            + $"p95={times[(int)Math.Ceiling(samples * .95) - 1]:F4}ms max={times[samples - 1]:F4}ms "
            + $"B/op={bytes / samples / batch}");
    }
}
