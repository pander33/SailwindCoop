using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVanillaWorldClockRate(string tempRoot)
    {
        const int tps = 20;
        const float initialHour = 6f;
        const float tolerance = 0.0005f;
        var cfg = new ServerConfig
        {
            WorldId = "vanilla-world-clock",
            Port = 0,
            TicksPerSecond = tps,
            CheckpointIntervalSeconds = 600,
            UseRealStarterWorld = false,
            PauseWhenEmpty = false,
            AllowAllOnlineSleepFastForward = true,
        };
        var transport = new CapturingTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        long now = host.ClockMs;
        void Tick(int count)
        {
            for (int i = 0; i < count; i++)
            {
                now += 1000 / tps;
                host.Tick(now);
            }
        }

        host.Database.TimeOfDay = initialHour;
        Tick(125 * tps);
        Assert(Math.Abs(host.Database.TimeOfDay - (initialHour + 1f)) < tolerance,
            "125 real seconds at 1x must advance exactly one game hour within float tolerance");

        const uint sid = 1u;
        host.OnPeerConnected(sid, "localhost");
        var sessions = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
            .GetField("_sessionsById", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
        var peer = sessions[sid];
        peer.Stage = PeerJoinStage.Playing;
        peer.NetId = 1u;

        void CheckWarp(byte flags, float expectedScale, float expectedHours)
        {
            transport.Sent.Clear();
            float start = host.Database.TimeOfDay;
            peer.SleepPresenceFlags = flags;
            peer.LastSleepPresenceMs = now;
            Tick(tps);
            var clock = transport.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
                .OfType<WorldClockStateMsg>().LastOrDefault();
            Assert(clock != null && clock.WarpActive && clock.TimeScale == expectedScale,
                "Shared sleep must keep its clock multiplier on the wire");
            Assert(Math.Abs(host.Database.TimeOfDay - start - expectedHours) < tolerance,
                "Shared sleep must advance at its multiplier times the vanilla clock rate");
        }

        const byte asleep = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants;
        CheckWarp(asleep, 16f, 0.128f);
        CheckWarp(asleep | SleepPresenceMsg.Timeskip, 144f, 1.152f);

        host.EnvironmentService.SetPaused(true);
        float pausedHour = host.Database.TimeOfDay;
        Tick(tps);
        Assert(host.IsPaused && host.Database.TimeOfDay == pausedHour,
            "Paused world must not advance, even with sleep requested");
        peer.SleepPresenceFlags = 0;
        host.EnvironmentService.SetPaused(false);

        int startDay = host.Database.GameDay;
        host.Database.TimeOfDay = 23.9998f;
        Tick(tps);
        Assert(!host.IsPaused && host.Database.GameDay == startDay + 1 &&
            Math.Abs(host.Database.TimeOfDay - 0.0078f) < tolerance,
            "Normal clock must resume and cross midnight exactly once");
    }
}
