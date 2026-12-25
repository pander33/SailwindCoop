using System;
using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Threading;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    // Opt-in microbenchmarks. CSV rows are individual samples, not acceptance thresholds.
    private static int RunM9Profile()
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine("phase,size,sample,ms,bytes,detail");
        var root = Directory.CreateTempSubdirectory("sw-m9-");
        try
        {
            foreach (int count in new[] { 1500, 15000, 50000 })
                ProfileWorld(root.FullName, count);
            ProfileGrid();
            ProfileHistory();
            var cache = new ReceiptCache(16384, 24);
            for (int i = 16384; i > 0; i--)
                cache.Add(new OperationReceiptRecord { OperationId = (ulong)i, ClientRequestGuid = Guid.NewGuid() });
            M9Samples("receipts", cache.Count, 100, () => cache.Snapshot());
            var queue = new EmbeddedRelayQueue();
            foreach (int length in new[] { 128, 1200 })
            {
                var packet = new byte[length];
                M9Samples("relay1000", length, 100, () =>
                {
                    for (int i = 0; i < 1000; i++)
                    {
                        Assert(queue.Add(packet, IntPtr.Zero, length, i), "relay enqueue");
                        Assert(queue.Take(i).Length == length, "relay dequeue");
                    }
                });
            }
        }
        finally { root.Delete(true); }
        return 0;
    }

    private static void M9Samples(string phase, int size, int count, Action action)
    {
        for (int i = 0; i < 10; i++) action();
        for (int i = 0; i < count; i++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            action();
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            Console.WriteLine($"{phase},{size},{i},{ms},{bytes},");
        }
    }

    private static void ProfileWorld(string root, int count)
    {
        int players = count == 50000 ? 250 : 16;
        var cfg = new ServerConfig { WorldId = "profile-" + count, UseRealStarterWorld = false,
            MaxClients = players, ShareMods = false, CheckpointKeepGenerations = 3, Port = 0 };
        var transport = new LoadPerfTransport();
        string dir = Path.Combine(root, cfg.WorldId);
        using var host = new WorldServerHost(dir, transport, cfg);
        var ids = new ClientIdentity[players];
        for (int i = 0; i < players; i++) ids[i] = IdentityCrypto.GenerateIdentity();
        SeedLoadPerfWorld(host, players, count, players == 250 ? 10 : 1, ids, new Vector3[players], out _);
        var storage = host.Storage;
        for (int i = -2; i < 30; i++)
        {
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            Assert(storage.TryBeginPeriodicCheckpoint(cfg, host.ModApi, null), "start periodic");
            double begin = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            bytes = GC.GetAllocatedBytesForCurrentThread() - bytes;
            long settle;
            do
            {
                Thread.Sleep(1);
                settle = Stopwatch.GetTimestamp();
            } while (storage.TakeFinishedPeriodicCheckpoint() == null);
            double end = Stopwatch.GetElapsedTime(settle).TotalMilliseconds;
            var status = storage.Performance.ToStatus();
            if (i < 0) continue;
            Console.WriteLine($"capture,{count},{i},{status["lastSnapshotMs"]},{bytes},{begin}");
            Console.WriteLine($"finalize,{count},{i},{end},,");
            Console.WriteLine($"save,{count},{i},{status["lastCheckpointMs"]},,{status["lastCheckpointBlockedMs"]}");
        }
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(dir, out var saved, out _, out _) &&
            saved.Items.Count == count && saved.Sidecars["perf"].Length == 256 * 1024, "checkpoint roundtrip");
        if (count == 15000) return;
        for (int i = 0; i < players; i++)
            AuthenticateLoadClient(host, transport, (uint)(100 + i), ids[i], "player-" + i);
        Assert(host.PlayingCount == players, "profile clients");
        string path = Path.Combine(dir, "server.status.json"), temp = path + ".tmp";
        var utf8 = new System.Text.UTF8Encoding(false);
        for (int i = -10; i < 150; i++)
        {
            host.PollNetwork();
            long b = GC.GetAllocatedBytesForCurrentThread();
            long a = Stopwatch.GetTimestamp();
            var payload = host.BuildPanelStatusObject("running", 7777, 42, "profile");
            long c = Stopwatch.GetTimestamp();
            string json = SimpleJson.SerializeObject(payload, pretty: true);
            long d = Stopwatch.GetTimestamp();
            File.WriteAllText(temp, json, utf8);
            File.Move(temp, path, overwrite: true);
            long e = Stopwatch.GetTimestamp();
            b = GC.GetAllocatedBytesForCurrentThread() - b;
            host.PollNetwork();
            long f = Stopwatch.GetTimestamp();
            if (i < 0) continue;
            Console.WriteLine($"collect,{players},{i},{Stopwatch.GetElapsedTime(a,c).TotalMilliseconds},,");
            Console.WriteLine($"json,{players},{i},{Stopwatch.GetElapsedTime(c,d).TotalMilliseconds},,");
            Console.WriteLine($"disk,{players},{i},{Stopwatch.GetElapsedTime(d,e).TotalMilliseconds},,");
            Console.WriteLine($"status,{players},{i},{Stopwatch.GetElapsedTime(a,e).TotalMilliseconds},{b},{json.Length}");
            Console.WriteLine($"poll,{players},{i},{Stopwatch.GetElapsedTime(e,f).TotalMilliseconds},,");
        }
    }

    private static void ProfileGrid()
    {
        var grid = new SpatialGrid();
        var cells = (IDictionary)typeof(SpatialGrid).GetField("_cells", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(grid);
        long baseline = GC.GetTotalMemory(true);
        foreach (int distance in new[] { 1, 100, 1000, 1000 })
        {
            for (int i = 0; i < distance; i++)
            {
                grid.Clear();
                for (int j = 0; j < 16; j++) grid.Add(j, i * 2000, j * 2000);
            }
            long retained = GC.GetTotalMemory(true) - baseline;
            Console.WriteLine($"route,{distance},0,,{retained},{cells.Count}");
            M9Samples("grid", distance, 200, () =>
            {
                grid.Clear();
                for (int j = 0; j < 16; j++) grid.Add(j, 0, j * 2000);
            });
        }
        foreach (int spacing in new[] { 1, 5000 })
        {
            var cluster = new BubbleClusterer();
            var players = new ClusterPlayerInput[250];
            for (int i = 0; i < players.Length; i++)
                players[i] = new ClusterPlayerInput { NetId = (uint)i + 2, PlayerId = Guid.NewGuid(), RealPos = new Vector3(i * spacing, 0, 0) };
            long now = 0;
            M9Samples(spacing == 1 ? "dense" : "spread", players.Length, 200,
                () => cluster.Step(now += 250, players, Array.Empty<ClusterVesselInput>()));
        }
    }

    private static void ProfileHistory()
    {
        var db = new WorldDatabase();
        var hash = new byte[32];
        Guid actor = Guid.NewGuid();
        Guid Key(int i) => new Guid(i * 256, 1, 1, new byte[8]);
        var reply = new Wire.Reply { Durable = true, Status = OperationReceiptStatus.Applied, Intent = hash };
        foreach (int size in new[] { 1, 128, 1800 })
        {
            db.Sidecars.Clear();
            for (int i = 1; i <= size; i++)
            {
                reply.Id = Key(i);
                ModWorldOperationHistory.Record(db, actor, 1, hash, reply);
            }
            Guid last = reply.Id;
            M9Samples("find", size, 200, () => Assert(ModWorldOperationHistory.Find(db, actor, 1, last, hash) != null, "last"));
            const string key = "mod_ops_v1_00";
            byte[] prior = db.Sidecars[key];
            reply.Id = Key(size + 1);
            M9Samples("append", size, 200, () =>
            {
                db.Sidecars[key] = prior;
                ModWorldOperationHistory.Record(db, actor, 1, hash, reply);
            });
        }
    }
}
