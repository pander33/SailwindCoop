using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class M9UdpGuest
    {
        public int SceneLoadMs = 300, StayMs = 300, PeriodMs = 1000, PollMs = 0;
        public bool Drop;     // Leave with a drink in flight, every second time without a goodbye.
        public bool BadLink;
    }

    private sealed class M9UdpSeries
    {
        public string Name;
        public M9UdpGuest[] Guests = Array.Empty<M9UdpGuest>();
        public bool Crash;    // Reopen from the last checkpoint and the journal, not from a clean stop.
    }

    private static M9UdpSeries[] M9UdpPlan() => new[]
    {
        new M9UdpSeries { Name = "solo" },
        new M9UdpSeries { Name = "join", Guests = new[] { new M9UdpGuest() } },
        new M9UdpSeries { Name = "two-joins", Guests = new[] { new M9UdpGuest(), new M9UdpGuest() } },
        new M9UdpSeries { Name = "slow-guest", Guests = new[] { new M9UdpGuest { SceneLoadMs = 1200, PollMs = 250, PeriodMs = 2900 } } },
        new M9UdpSeries { Name = "rejoin", Crash = true,
            Guests = new[] { new M9UdpGuest { SceneLoadMs = 100, StayMs = 250, PeriodMs = 600, Drop = true } } },
        new M9UdpSeries { Name = "bad-link", Crash = true,
            Guests = new[] { new M9UdpGuest { StayMs = 600, PeriodMs = 2000, BadLink = true } } },
    };

    private const int M9UdpDelayMs = 40, M9UdpJitterMs = 20, M9UdpLossPercent = 5;
    private const float M9UdpSips = 5000;
    private const double M9UdpFrameMs = 1000.0 / 60;

    private sealed class M9UdpResult
    {
        public string Shell, Series;
        public readonly Dictionary<string, List<double>> Rows = new Dictionary<string, List<double>>();
        public readonly List<(long From, long To)> Joins = new List<(long, long)>();
        public readonly List<(long From, long To)> Checkpoints = new List<(long, long)>();
        public int Joined, Resnapshots, Unresolved, UnresolvedApplied, Applied;
        public long BytesUp, BytesDown, LinkForwarded, LinkDropped;
        public double Seconds;
        public string Rejects = "", Failure;
        public long CheckpointsUntil = long.MaxValue;

        public void Add(string name, double value)
        {
            if (!Rows.TryGetValue(name, out var list)) Rows[name] = list = new List<double>(4096);
            list.Add(value);
        }
    }

    // Drives one player on its own thread (or, for the Embedded owner, on the server's frame).
    private sealed class M9UdpActor : IDisposable
    {
        private readonly M9UdpSailor _sailor;
        private readonly M9UdpGuest _plan;      // null: the measured player, joins once and stays.
        private readonly Func<M9UdpClient> _connect;
        private readonly long _origin;
        private M9UdpClient _client;
        private long _joinStarted, _playingSince, _nextDrink;
        private int _slot, _left;
        public volatile bool Stopping;
        public volatile bool Done;
        public volatile bool Playing;
        public Exception Failure;
        public int Resnapshots;
        public long BytesUp, BytesDown, LinkForwarded, LinkDropped;
        public readonly List<(long Start, long Bootstrap, long Ready, long Playing)> Joins =
            new List<(long, long, long, long)>();

        public M9UdpActor(M9UdpSailor sailor, M9UdpGuest plan, Func<M9UdpClient> connect, long origin)
        {
            _sailor = sailor; _plan = plan; _connect = connect; _origin = origin;
        }

        public M9UdpSailor Sailor => _sailor;
        public bool Measured => _plan == null;

        public Thread Start()
        {
            var thread = new Thread(() =>
            {
                try
                {
                    double frame = _plan != null && _plan.PollMs > 0 ? _plan.PollMs : M9UdpFrameMs;
                    for (long next = Stopwatch.GetTimestamp(); !Done; next += M9Ticks(frame))
                    {
                        M9WaitUntil(next);
                        Frame();
                    }
                }
                catch (Exception ex) { Failure = ex; Done = true; }
            }) { IsBackground = true, Name = "M9 " + _sailor.Name };
            thread.Start();
            return thread;
        }

        public void Frame()
        {
            if (Done) return;
            long now = Stopwatch.GetTimestamp();
            if (_client == null)
            {
                if (Stopping) { Done = true; return; }
                if (_plan != null && now < _origin + M9Ticks((double)_slot * _plan.PeriodMs)) return;
                _joinStarted = now;
                _client = _connect();
            }
            _client.Frame();
            now = Stopwatch.GetTimestamp();
            if (_client.Resnapshot)
            {
                Assert(!_client.Playing, "M9 UDP: a playing client was asked for a new snapshot");
                Resnapshots++;
                Close(goodbye: true);
                _client = _connect(); // The game client starts a new cold attempt as well.
                return;
            }
            Assert(!_client.Disconnected, "M9 UDP: " + _sailor.Name + " lost its connection: " + _client.DisconnectDetail);
            if (!_client.Playing)
            {
                Assert(now - _joinStarted < M9Ticks(20000), "M9 UDP: the join of " + _sailor.Name + " hangs");
                return;
            }
            if (_playingSince == 0)
            {
                _playingSince = _nextDrink = now;
                Joins.Add((_joinStarted, _client.BootstrapAt, _client.ReadyAt, _client.PlayingAt));
                Playing = true;
            }
            bool leaving = Stopping || _plan != null && now >= _playingSince + M9Ticks(_plan.StayMs);
            if (!leaving)
            {
                if (now >= _nextDrink)
                {
                    _client.Drink();
                    _nextDrink = now + M9Ticks(Measured ? 50 : 100);
                }
                return;
            }
            bool drop = _plan != null && _plan.Drop;
            if (_client.Busy && !drop) return; // Wait for the last reply.
            if (drop)
            {
                _client.Drink();
                if (_left % 4 < 2) Thread.Sleep(20); // Let the datagram out in half of the cases, but not the reply in.
            }
            Close(goodbye: !drop || _left % 2 == 0);
            _left++;
            _playingSince = 0;
            Playing = false;
            if (_plan == null) Done = true;
            else
                while (_origin + M9Ticks((double)_slot * _plan.PeriodMs) <= now) _slot++;
        }

        private void Close(bool goodbye)
        {
            BytesUp += _client.Traffic.BytesSent;
            BytesDown += _client.Traffic.BytesReceived;
            _client.Leave(goodbye);
            if (_plan != null && _plan.BadLink)
            {
                // LagRelay restarts these process-wide counters for every connection.
                LinkForwarded += LinkSimulation.Forwarded;
                LinkDropped += LinkSimulation.Dropped;
            }
            _client = null;
        }

        public void Dispose() => _client?.Dispose();
    }

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    [DllImport("kernel32.dll")] private static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll")] private static extern bool SetProcessInformation(IntPtr process, int kind, uint[] value, int bytes);

    // Windows wakes a sleeping thread only every ~15.6 ms unless the process asks for more. The server
    // does not ask; this run shows what that costs. Elsewhere it equals the ordinary run.
    private static int RunM9UdpLoadWithFineTimer()
    {
        bool windows = OperatingSystem.IsWindows();
        // Windows 11 drops the request while the console window is hidden, unless the process opts out:
        // ProcessPowerThrottling { Version 1, ControlMask IGNORE_TIMER_RESOLUTION, StateMask off }.
        if (windows) Assert(SetProcessInformation(GetCurrentProcess(), 4, new uint[] { 1, 4, 0 }, 12) &&
            timeBeginPeriod(1) == 0, "M9 UDP: 1 ms timer");
        try { return RunM9UdpLoad(quick: false); }
        finally { if (windows) timeEndPeriod(1); }
    }

    private static int RunM9UdpLoad(bool quick)
    {
        var plan = M9UdpPlan();
        double seconds = quick ? 2.5 : 5;
        var work = new List<(string Shell, M9UdpSeries Series)>();
        foreach (var series in plan)
            foreach (string shell in new[] { "dedicated", "embedded" })
                work.Add((shell, series));
        var results = new M9UdpResult[work.Count];
        LinkSimulation.DelayMs = M9UdpDelayMs;
        LinkSimulation.JitterMs = M9UdpJitterMs;
        LinkSimulation.LossPercent = M9UdpLossPercent;
        long started = Stopwatch.GetTimestamp();
        // The smoke only checks correctness, so its worlds overlap. Measured series run alone.
        Parallel.For(0, work.Count, new ParallelOptions { MaxDegreeOfParallelism = quick ? 4 : 1 }, i =>
        {
            try { results[i] = RunM9UdpSeries(work[i].Shell, work[i].Series, seconds); }
            catch (Exception ex)
            {
                results[i] = new M9UdpResult { Shell = work[i].Shell, Series = work[i].Series.Name, Failure = ex.ToString() };
            }
        });
        int failed = 0;
        foreach (var result in results)
        {
            if (result.Failure != null)
            {
                failed++;
                Console.WriteLine("M9-UDP FAIL " + result.Series + "/" + result.Shell + ": " + result.Failure);
            }
            else if (quick)
                Console.WriteLine("M9-UDP PASS " + result.Series + "/" + result.Shell + ": joins " + result.Joined +
                    ", drinks " + result.Applied + ", unanswered " + result.Unresolved + " (applied " + result.UnresolvedApplied +
                    "), new snapshots " + result.Resnapshots);
        }
        if (!quick) PrintM9UdpReport(results.Where(r => r.Failure == null).ToArray());
        Console.WriteLine(FormattableString.Invariant(
            $"M9-UDP {results.Length - failed} passed, {failed} failed, {M9Ms(Stopwatch.GetTimestamp() - started) / 1000:F1} s"));
        return failed == 0 ? 0 : 1;
    }

    private static M9UdpResult RunM9UdpSeries(string shell, M9UdpSeries series, double seconds)
    {
        bool embedded = shell == "embedded";
        var result = new M9UdpResult { Shell = shell, Series = series.Name };
        using var temp = new M9ScopedLoadDirectory();
        string dir = Path.Combine(temp.Path, "world");
        ServerConfig Config()
        {
            var cfg = NativeConsumeConfig("m9-udp-" + series.Name + "-" + shell);
            cfg.RequireScopedAuthorityV1 = true;
            cfg.PauseWhenEmpty = false;
            cfg.BindAddress = "127.0.0.1";
            cfg.MaxClients = 8;
            return cfg;
        }
        var config = Config();
        var sailors = new List<M9UdpSailor> { new M9UdpSailor("Measured") };
        for (int i = 0; i < series.Guests.Length; i++) sailors.Add(new M9UdpSailor("Guest " + (i + 1)));

        // The transport settings of each shell: DedicatedServerApp and EmbeddedHostController.
        var transport = embedded ? new LiteNetLibWorldTransport(updateTimeMs: 15, disconnectTimeoutMs: 45000, mtuOverride: 0)
            : new LiteNetLibWorldTransport(2, 45000);
        Assert(transport.Start("127.0.0.1", 0, config.MaxClients), "M9 UDP: server socket");
        string before;
        using (var host = new WorldServerHost(dir, transport, config))
        {
            var logs = new Queue<string>();
            host.LogSink = line => { logs.Enqueue(line); if (logs.Count > 30) logs.Dequeue(); };
            SeedM9UdpWorld(host, sailors);
            ulong firstOperation = host.Database.LastOperationId;
            string sha = host.Checkpoints.TemplateSha256;
            int port = transport.BoundPort;
            long guestsFrom = Stopwatch.GetTimestamp() + M9Ticks(500);
            var actors = new List<M9UdpActor>();
            for (int i = 0; i < sailors.Count; i++)
            {
                var sailor = sailors[i];
                var guest = i == 0 ? null : series.Guests[i - 1];
                actors.Add(new M9UdpActor(sailor, guest,
                    () => new M9UdpClient(sailor, port, config.WorldId, sha, guest?.SceneLoadMs ?? 0, guest?.BadLink ?? false), guestsFrom));
            }
            var owner = actors[0];
            bool stopServer = false;
            Exception serverFailure = null;
            var server = new Thread(() =>
            {
                try { RunM9UdpServer(host, sailors, embedded, embedded ? owner : null, result, () => Volatile.Read(ref stopServer)); }
                catch (Exception ex) { serverFailure = ex; }
            }) { IsBackground = true, Name = "M9 server " + shell };
            var threads = new List<Thread>();
            try
            {
                server.Start();
                threads.AddRange(actors.Where(a => !embedded || a != owner).Select(a => a.Start()));
                void Wait(Func<bool> done, double limitMs, string what)
                {
                    long deadline = Stopwatch.GetTimestamp() + M9Ticks(limitMs);
                    while (!done())
                    {
                        var failure = serverFailure ?? actors.Select(a => a.Failure).FirstOrDefault(f => f != null);
                        if (failure != null || Stopwatch.GetTimestamp() > deadline)
                            throw new Exception("M9 UDP: " + what + "\n  " + string.Join("\n  ", logs.ToArray()), failure);
                        Thread.Sleep(5);
                    }
                }
                Wait(() => owner.Playing, 10000, "the measured player did not join");
                long measured = Stopwatch.GetTimestamp();
                // The last half second stays in the journal only, for the crash series.
                Volatile.Write(ref result.CheckpointsUntil, measured + M9Ticks(seconds * 1000 - 500));
                Wait(() => Stopwatch.GetTimestamp() >= measured + M9Ticks(seconds * 1000), seconds * 1000 + 5000, "measuring");
                foreach (var guest in actors.Skip(1)) guest.Stopping = true;
                Wait(() => actors.Skip(1).All(a => a.Done), 25000, "a guest did not finish");
                owner.Stopping = true;
                Wait(() => owner.Done, 5000, "the measured player did not finish");
                result.Seconds = M9Ms(Stopwatch.GetTimestamp() - measured) / 1000;
                // A killed guest, or one whose goodbye was lost, is only noticed by its next login or the 45 s timeout.
                foreach (var actor in actors.Skip(1).Where((a, i) => series.Guests[i].Drop || series.Guests[i].BadLink))
                {
                    var last = new M9UdpActor(actor.Sailor, null,
                        () => new M9UdpClient(actor.Sailor, port, config.WorldId, sha, 0), 0);
                    var lastThread = last.Start();
                    try
                    {
                        Wait(() => last.Playing || last.Failure != null, 10000, "the last login of a killed guest");
                        last.Stopping = true;
                        Wait(() => last.Done, 5000, "the last logout");
                        if (last.Failure != null) throw new Exception("M9 UDP: last login", last.Failure);
                    }
                    finally
                    {
                        last.Done = true;
                        lastThread.Join();
                        last.Dispose();
                    }
                }
                Thread.Sleep(300); // Goodbyes arrive and one more tick runs.
            }
            finally
            {
                Volatile.Write(ref stopServer, true);
                foreach (var actor in actors) actor.Done = true;
                server.Join();
                foreach (var thread in threads) thread.Join();
                foreach (var actor in actors) actor.Dispose();
            }
            if (serverFailure != null) throw new Exception("M9 UDP: server loop", serverFailure);

            // The server thread has ended; this thread now owns the host.
            var status = host.Storage.Performance.ToStatus();
            Assert(!host.RequiresStorageRecovery, "M9 UDP: storage stays healthy");
            Assert(host.Sessions.ById.Count == 0 && host.ConnectedPeerCount == 0,
                "M9 UDP: hung sessions: " + string.Join(", ", host.Sessions.ById.Values.Select(s => s.SessionId + " " + s.Stage)));
            result.Rejects = string.Join(" ", ((Dictionary<string, long>)status["joinRejectsByReason"]).Select(p => p.Key + "=" + p.Value));
            VerifyM9UdpDrinks(host, sailors, firstOperation, result);
            CollectM9Udp(actors, result);
            before = DescribeM9UdpWorld(host.Database, series.Crash);
            if (series.Crash) host.SimulateCrashDispose();
            else
            {
                Assert(host.TryFinalizeShutdown(out string error), "M9 UDP: clean stop: " + error);
            }
        }
        using (var reopened = new WorldServerHost(dir, new CapturingTransport(), Config()))
        {
            string after = DescribeM9UdpWorld(reopened.Database, series.Crash);
            if (series.Crash) Assert(reopened.ReplayedWalRecords > 0, "M9 UDP: the crash series must read the journal");
            if (before != after)
            {
                string[] x = before.Split('\n'), y = after.Split('\n');
                int at = Enumerable.Range(0, Math.Min(x.Length, y.Length)).FirstOrDefault(i => x[i] != y[i]);
                throw new Exception("M9 UDP: the reopened world differs: " + x[at] + " -> " + y[at]);
            }
        }
        return result;
    }

    private static ItemRecord M9UdpShoreItem(uint id, int prefab, Vector3 pos, float health) => new ItemRecord
    {
        ItemId = id, PrefabIndex = prefab, Placement = ItemPlacementKind.WorldShore, LocalPos = pos, LastConfirmedPos = pos,
        LocalRot = Quaternion.identity, LastConfirmedRot = Quaternion.identity, LastConfirmedKind = SupportAnchorKind.Shore,
        IsSold = true, ItemRevision = 1, LifecycleRevision = 1, Health = health, Amount = 1f,
    };

    private static void SeedM9UdpWorld(WorldServerHost host, List<M9UdpSailor> sailors)
    {
        var spot = WorldServerHost.GoldRockHandInCenter;
        foreach (var sailor in sailors)
        {
            var player = host.Database.GetOrCreatePlayer(sailor.Identity.PlayerId, sailor.Name, "npc:auto|scoped");
            player.SupportKind = SupportAnchorKind.Shore;
            player.SupportPos = spot;
            player.HasCompletedInitialSpawn = true;
            sailor.BottleId = host.Database.AllocateItemId();
            host.Database.Items[sailor.BottleId] = M9UdpShoreItem(sailor.BottleId, 55, spot, M9UdpSips);
        }
        // Weight for snapshots and checkpoints.
        for (int i = 0; i < 2000; i++)
        {
            uint id = host.Database.AllocateItemId();
            var pos = spot + new Vector3(i % 40 * 0.5f, 0f, i / 40 * 0.5f);
            host.Database.Items[id] = M9UdpShoreItem(id, 42, pos, 100);
        }
        var sidecar = new byte[256 * 1024];
        new System.Random(1).NextBytes(sidecar);
        host.Database.Sidecars["m9-udp"] = sidecar;
        Assert(host.WriteEmbeddedCheckpoint() != null, "M9 UDP: seeded checkpoint");
    }

    // The two production loops: DedicatedServerApp.RunInteractiveLoop and EmbeddedHostController.TickRealtime
    // called once per 60 Hz frame, followed by the local owner's client on the same thread.
    private static void RunM9UdpServer(WorldServerHost host, List<M9UdpSailor> sailors, bool embedded,
        M9UdpActor owner, M9UdpResult result, Func<bool> stop)
    {
        var performance = host.Storage.Performance;
        var wal = new Dictionary<string, object>();
        var queue = new Dictionary<string, object>();
        var clock = Stopwatch.StartNew();
        var cadence = new FixedTickCadence(Stopwatch.Frequency, host.Config.TicksPerSecond,
            embedded ? Stopwatch.GetTimestamp() : clock.ElapsedTicks, immediate: true);
        using var stopSignal = new ManualResetEventSlim(false);
        host.Storage.Wal.AppendPerformanceStatus(wal);
        long appends = (long)wal["walAppendCount"], lastPoll = 0, lastTick = 0;
        double appendMs = (double)wal["walTotalAppendMs"];
        long nextCheckpoint = Stopwatch.GetTimestamp() + M9Ticks(1500);
        long nextFrame = Stopwatch.GetTimestamp();
        var shore = host.Database.Items.Values.Where(i => i.PrefabIndex == 42).OrderBy(i => i.ItemId).ToArray();
        int changed = 0;

        void Tick()
        {
            // Shared items around the players keep changing; a loading guest has them queued.
            for (int i = 0; i < 2; i++)
            {
                var item = shore[changed++ % shore.Length];
                host.PublishScopedPluginItemSpawn(item, null, new SpawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item, IsSnapshot = true, IsBaselineItem = true,
                    InstanceId = (int)item.ItemId, PrefabIndex = item.PrefabIndex, Revision = item.ItemRevision,
                    Frame = CoordFrame.World, Pos = item.LocalPos, Rot = item.LocalRot, CargoPort = -1, Sold = true,
                    Health = item.Health, Amount = item.Amount,
                });
            }
            long start = Stopwatch.GetTimestamp();
            host.Tick(host.ClockMs);
            long end = Stopwatch.GetTimestamp();
            result.Add("tick-ms", M9Ms(end - start));
            if (lastTick != 0) result.Add("tick-interval-ms", M9Ms(start - lastTick));
            lastTick = start;
            WorldServerHost.AppendCatchUpQueueStatus(queue, host.Sessions.ById.Values.ToArray(), end);
            result.Add("queue-messages", (long)queue["catchUpQueuedMessages"]);
            result.Add("queue-age-ms", (double)queue["catchUpOldestBacklogAgeMs"]);
        }

        while (!stop() && !host.RequiresStorageRecovery)
        {
            long poll = Stopwatch.GetTimestamp();
            if (lastPoll != 0) result.Add("poll-gap-ms", M9Ms(poll - lastPoll));
            lastPoll = poll;
            if (embedded)
            {
                int steps = cadence.TakeEmbeddedTicks(poll, out int dropped);
                if (dropped > 0) result.Add("dropped-ticks", dropped);
                if (steps == 0) host.PollNetwork();
                for (int i = 0; i < steps; i++) Tick();
                owner.Frame();
            }
            else
            {
                host.PollNetwork();
                long now = clock.ElapsedTicks;
                if (cadence.IsDue(now))
                {
                    double late = cadence.LatenessMs(now);
                    long start = Stopwatch.GetTimestamp();
                    Tick();
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    performance.RecordTick(elapsed, cadence.PeriodMs, late, cadence.CompleteDedicatedTick(clock.ElapsedTicks));
                }
            }
            HandOutM9UdpBottles(host, sailors);
            host.Storage.Wal.AppendPerformanceStatus(wal);
            long count = (long)wal["walAppendCount"];
            if (count != appends)
            {
                double total = (double)wal["walTotalAppendMs"];
                result.Add("journal-ms", (total - appendMs) / (count - appends));
                appends = count;
                appendMs = total;
            }
            // Far more often than the 60 s of a real world, and outside the measured tick.
            if (Stopwatch.GetTimestamp() >= nextCheckpoint && nextCheckpoint < Volatile.Read(ref result.CheckpointsUntil))
            {
                long from = Stopwatch.GetTimestamp();
                Assert(host.WriteEmbeddedCheckpoint() != null, "M9 UDP: checkpoint");
                long to = Stopwatch.GetTimestamp();
                result.Checkpoints.Add((from, to));
                result.Add("checkpoint-ms", M9Ms(to - from));
                var phases = performance.ToStatus();
                foreach (string phase in new[] { "lastSnapshotMs", "lastWriteMs", "lastVerifyPreviousMs", "lastPruneMs" })
                    result.Add("checkpoint-" + phase, (double)phases[phase]);
                nextCheckpoint = to + M9Ticks(1500);
            }
            if (embedded)
            {
                nextFrame = Math.Max(nextFrame + M9Ticks(M9UdpFrameMs), Stopwatch.GetTimestamp());
                M9WaitUntil(nextFrame);
            }
            else stopSignal.Wait(cadence.WaitMilliseconds(clock.ElapsedTicks));
        }
    }

    // Leaving puts everything held down, so every connection gets its bottle anew, as after a pickup.
    private static void HandOutM9UdpBottles(WorldServerHost host, List<M9UdpSailor> sailors)
    {
        foreach (var session in host.Sessions.ById.Values)
        {
            if (session.Stage != PeerJoinStage.Playing) continue;
            var sailor = sailors.Find(s => s.Identity.PlayerId == session.PlayerId);
            if (sailor.Hand != null && sailor.Hand.Session == session.SessionId) continue;
            var bottle = host.Database.Items[sailor.BottleId];
            Assert(bottle.Placement == ItemPlacementKind.WorldShore, "M9 UDP: the previous connection still holds the bottle");
            bottle.Placement = ItemPlacementKind.PlayerHand;
            bottle.HolderPlayerId = session.PlayerId;
            bottle.ItemRevision++;
            var copy = M9UdpShoreItem(bottle.ItemId, bottle.PrefabIndex, bottle.LocalPos, bottle.Health);
            copy.Amount = bottle.Amount;
            copy.ItemRevision = bottle.ItemRevision;
            sailor.Hand = new M9UdpHand { Session = session.SessionId, Bottle = copy };
        }
    }

    private static void VerifyM9UdpDrinks(WorldServerHost host, List<M9UdpSailor> sailors, ulong firstOperation, M9UdpResult result)
    {
        long utc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var operations = new HashSet<ulong>();
        foreach (var sailor in sailors)
        {
            ulong last = 0;
            int applied = 0;
            foreach (var drink in sailor.Drinks)
            {
                bool written = host.Receipts.TryGet(sailor.Identity.PlayerId, drink.Id, utc, out var receipt);
                if (drink.Replies == 0)
                {
                    // Sent right before a drop: either never arrived or was applied once.
                    result.Unresolved++;
                    if (!written) continue;
                    result.UnresolvedApplied++;
                }
                else
                {
                    Assert(drink.Replies == 1, "M9 UDP: a drink was answered " + drink.Replies + " times");
                    Assert(drink.Outcome == NativeConsumptionWire.Outcome.Applied, "M9 UDP: a drink ended as " + drink.Outcome);
                    Assert(written && receipt.OperationId == drink.Fact.Operation, "M9 UDP: the reply must match the server's receipt");
                    Assert(drink.Fact.Health == M9UdpSips - applied - 1, "M9 UDP: every drink takes exactly one sip");
                    result.Applied++;
                }
                applied++;
                Assert(receipt.OperationId > last && operations.Add(receipt.OperationId), "M9 UDP: one operation per drink, in order");
                last = receipt.OperationId;
            }
            float left = host.Database.Items[sailor.BottleId].Health;
            Assert(left == M9UdpSips - applied, "M9 UDP: " + applied + " drinks left " + left + " of " + M9UdpSips + " sips");
        }
        Assert(result.Applied > 0, "M9 UDP: no drinks");
        ulong count = host.Database.LastOperationId - firstOperation;
        Assert(count == (ulong)operations.Count, "M9 UDP: " + count + " operations written for " + operations.Count + " drinks");
    }

    // After a crash the place of an item and its revision may be as old as the last checkpoint: picking up
    // and putting down are not journalled. The content of the bottle, the needs and the operation number are.
    private static string DescribeM9UdpWorld(WorldDatabase db, bool journalledOnly)
    {
        var text = new StringBuilder();
        text.Append(FormattableString.Invariant($"operation {db.LastOperationId} epoch {db.WorldEpoch}\n"));
        foreach (var i in db.Items.Values.OrderBy(i => i.ItemId))
            text.Append(FormattableString.Invariant($"item {i.ItemId} {i.PrefabIndex} {i.Amount:R} {i.Health:R}"))
                .Append(journalledOnly ? "\n" : " r" + i.ItemRevision + " " + i.Placement + " " + i.HolderPlayerId + "\n");
        foreach (var p in db.Players.Values.OrderBy(p => p.PlayerId))
            text.Append(FormattableString.Invariant(
                $"player {p.PlayerId} {p.Food:R} {p.Water:R} {p.Sleep:R} {p.Protein:R} {p.Vitamins:R} {p.Alcohol:R}\n"));
        return text.ToString();
    }
    private static void CollectM9Udp(List<M9UdpActor> actors, M9UdpResult result)
    {
        foreach (var guest in actors.Skip(1))
        {
            foreach (var join in guest.Joins)
            {
                result.Joined++;
                result.Joins.Add((join.Start, join.Playing));
                result.Add("join-ms", M9Ms(join.Playing - join.Start));
                result.Add("join-snapshot-ms", M9Ms(join.Bootstrap - join.Start));
                result.Add("join-catch-up-ms", M9Ms(join.Playing - join.Ready));
            }
            result.Resnapshots += guest.Resnapshots;
            foreach (var drink in guest.Sailor.Drinks.Where(d => d.Replies > 0))
                result.Add("guest-reply-ms", M9Ms(drink.Replied - drink.Sent));
        }
        foreach (var actor in actors)
        {
            result.BytesUp += actor.BytesUp;
            result.BytesDown += actor.BytesDown;
            result.LinkForwarded += actor.LinkForwarded;
            result.LinkDropped += actor.LinkDropped;
        }
        bool During(List<(long From, long To)> windows, M9UdpDrink d) => windows.Any(w => d.Sent <= w.To && d.Replied >= w.From);
        foreach (var drink in actors[0].Sailor.Drinks)
        {
            double ms = M9Ms(drink.Replied - drink.Sent);
            result.Add("reply-ms", ms);
            result.Add(During(result.Checkpoints, drink) ? "reply-checkpoint-ms" :
                During(result.Joins, drink) ? "reply-join-ms" : "reply-quiet-ms", ms);
        }
    }

    private static void PrintM9UdpReport(M9UdpResult[] results)
    {
        long from = Stopwatch.GetTimestamp();
        for (int i = 0; i < 50; i++) Thread.Sleep(1);
        Console.WriteLine(FormattableString.Invariant($"M9-UDP timer: Thread.Sleep(1) takes {M9Ms(Stopwatch.GetTimestamp() - from) / 50:F2} ms here"));
        Console.WriteLine("M9-UDP metric,series,shell,count,p50,p95,p99,max");
        foreach (string metric in results.SelectMany(r => r.Rows.Keys).Distinct().OrderBy(m => m))
            foreach (var r in results)
            {
                if (!r.Rows.TryGetValue(metric, out var values)) continue;
                var sorted = values.OrderBy(v => v).ToArray();
                double Rank(int p) => sorted[(sorted.Length * p + 99) / 100 - 1];
                Console.WriteLine(FormattableString.Invariant(
                    $"{metric},{r.Series},{r.Shell},{sorted.Length},{Rank(50):F2},{Rank(95):F2},{Rank(99):F2},{sorted[^1]:F2}"));
            }
        Console.WriteLine("M9-UDP series,shell,seconds,joins,newSnapshots,drinks,unanswered,unansweredApplied,upKBps,downKBps,linkLost,rejects");
        foreach (var r in results)
            Console.WriteLine(FormattableString.Invariant(
                $"{r.Series},{r.Shell},{r.Seconds:F1},{r.Joined},{r.Resnapshots},{r.Applied},{r.Unresolved},{r.UnresolvedApplied},{r.BytesUp / 1024.0 / r.Seconds:F1},{r.BytesDown / 1024.0 / r.Seconds:F1},{r.LinkDropped}/{r.LinkForwarded + r.LinkDropped},{r.Rejects}"));
    }
}
