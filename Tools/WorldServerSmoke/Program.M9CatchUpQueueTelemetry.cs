using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static int RunCatchUpQueueMonitorOnly()
    {
        var temp = Directory.CreateTempSubdirectory("sailwind-m9-catchup-");
        try
        {
            Test("Catch-up mailbox telemetry observes pending messages and oldest backlog age without consuming them",
                TestCatchUpQueueTelemetry);
            Test("Catch-up enqueue stamps a fresh backlog and its committed status is read only",
                () => TestRealCatchUpQueueTelemetry(temp.FullName));
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            if ((File.GetAttributes(temp.FullName) & FileAttributes.ReparsePoint) == 0)
                temp.Delete(recursive: true);
        }
    }

    private static void TestRealCatchUpQueueTelemetry(string root)
    {
        using var host = new WorldServerHost(Path.Combine(root, "queue-telemetry"), new NullTransport(),
            new ServerConfig { WorldId = "queue-telemetry", Port = 0, CatchUpMaxPendingDeltas = 64, RequireScopedAuthorityV1 = false });
        const uint peer = 28;
        host.OnPeerConnected(peer, "inproc:queue-telemetry");
        const BindingFlags flags = BindingFlags.NonPublic | BindingFlags.Instance;
        var sessions = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
            .GetField("_sessionsById", flags).GetValue(host);
        var enqueue = typeof(WorldServerHost).GetMethod("EnqueueCatchUp", flags);
        var session = sessions[peer];
        void Enqueue() => enqueue.Invoke(host, new object[] { session, (byte)0, new PlayerStateMsg() });
        void CheckStatus(long count)
        {
            var status = host.BuildPanelStatusObject(null, 0, 0, null);
            var metrics = (Dictionary<string, object>)status["serverPerformance"];
            Assert((long)metrics["catchUpQueuedMessages"] == count && session.CatchUpQueue.Count == count &&
                (double)metrics["catchUpOldestBacklogAgeMs"] >= 0d, "panel snapshot must not mutate catch-up backlog");
            if (count == 0)
                Assert((double)metrics["catchUpOldestBacklogAgeMs"] == 0d, "empty backlog has no age");
        }

        CheckStatus(0);
        long before = Stopwatch.GetTimestamp();
        Enqueue();
        long first = session.CatchUpBacklogStartedTimestamp.Value;
        Assert(first >= before && first <= Stopwatch.GetTimestamp(), "the real first enqueue must stamp the monotonic clock");
        long oldStamp = Math.Max(0L, first - Stopwatch.Frequency);
        session.CatchUpBacklogStartedTimestamp = oldStamp;
        Enqueue();
        Assert(session.CatchUpBacklogStartedTimestamp == oldStamp && session.Stage == PeerJoinStage.Connected,
            "a second enqueue keeps the first interval and does not change admission");
        CheckStatus(2);
        session.CatchUpQueue.Clear();
        CheckStatus(0);
        session.CatchUpBacklogStartedTimestamp = 0L; // Model an old stamp independently of wall-time granularity.
        before = Stopwatch.GetTimestamp();
        Enqueue();
        Assert(session.CatchUpBacklogStartedTimestamp >= before, "the real refill must replace any prior interval");
        CheckStatus(1);
        for (int i = 1; i < 64; i++) Enqueue();
        CheckStatus(64);
        Enqueue();
        Enqueue(); // A second message for the same captured session must not count twice.
        var rejects = (Dictionary<string, long>)host.Storage.Performance.ToStatus()["joinRejectsByReason"];
        Assert(!sessions.ContainsKey(peer) && rejects[nameof(RejectReason.SessionLocked)] == 1,
            "An overflow disconnects and records exactly one rejection per joining peer");
    }

    private static void TestCatchUpQueueTelemetry()
    {
        long second = Stopwatch.Frequency;
        var a = new WorldClientSession { CatchUpBacklogStartedTimestamp = second };
        var b = new WorldClientSession { CatchUpBacklogStartedTimestamp = 4 * second };
        var empty = new WorldClientSession { CatchUpBacklogStartedTimestamp = 0L };
        var future = new WorldClientSession { CatchUpBacklogStartedTimestamp = 9 * second };
        var metrics = new Dictionary<string, object>();
        var sessions = new[] { a, b, empty, future };
        var message = new KeyValuePair<byte, INetMessage>(0, new PlayerStateMsg());
        void Check(long count, double age)
        {
            WorldServerHost.AppendCatchUpQueueStatus(metrics, sessions, 6 * second);
            Assert((long)metrics["catchUpQueuedMessages"] == count &&
                (int)metrics["catchUpMaxPeerDepth"] == sessions.Max(s => s.CatchUpQueue.Count) &&
                (long)metrics["catchUpScopedQueuedBytes"] ==
                    sessions.Where(s => s.CatchUpQueue.Count != 0).Sum(s => (long)s.ScopedQueueBytes) &&
                Math.Abs((double)metrics["catchUpOldestBacklogAgeMs"] - age) < .001,
                "unexpected catch-up message count or oldest backlog age");
        }

        empty.ScopedQueueBytes = 50; // Empty queues must not report stale bytes.
        Check(0, 0);
        a.CatchUpQueue.Enqueue(message);
        a.CatchUpQueue.Enqueue(message);
        b.CatchUpQueue.Enqueue(message);
        b.ScopedQueueBytes = 182;
        future.CatchUpQueue.Enqueue(message);
        Check(4, 5000);
        Check(4, 5000); // Status does not consume, expire, or retag messages.
        a.CatchUpQueue.Clear();
        Check(2, 2000);
        b.CatchUpQueue.Clear();
        Check(1, 0); // Invalid clock sample cannot produce a negative age.
        b.CatchUpBacklogStartedTimestamp = 5 * second;
        b.CatchUpQueue.Enqueue(message);
        b.ScopedQueueBytes = 182;
        Check(2, 1000); // A later refill starts a fresh backlog interval.
    }
}