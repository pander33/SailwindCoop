using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestSleepClockPacer()
    {
        var pacer = new SleepClockPacer();

        SleepBubbleLeaderSample Leader(byte max, byte sust, byte prox, bool blackout = true, bool fresh = true, byte hazard = 0)
            => new SleepBubbleLeaderSample(max, sust, prox, blackout, fresh, hazard);

        // 1. Single leader: FadingOut holds at 4x until BlackoutReady, then steps up after StepUpDwellMs.
        var fading = new[] { Leader(16, 16, 16, blackout: false) };
        float r0 = pacer.Evaluate(0L, true, 16f, 4f, 16f, fading);
        Assert(r0 == 4f, "FadingOut must start at 4x, got " + r0);
        float r1 = pacer.Evaluate(5000L, true, 16f, 4f, 16f, fading);
        Assert(r1 == 4f, "FadingOut must remain at 4x while !BlackoutReady, got " + r1);

        var cruising = new[] { Leader(16, 8, 16, blackout: true) };
        Assert(pacer.Evaluate(6000L, true, 16f, 4f, 16f, cruising) == 4f, "Step-up must wait for StepUpDwellMs");
        Assert(pacer.Evaluate(7999L, true, 16f, 4f, 16f, cruising) == 4f, "Step-up must not trigger before 2000ms");
        Assert(pacer.Evaluate(8000L, true, 16f, 4f, 16f, cruising) == 8f, "Step-up to 8x after 2000ms dwell");

        var fast = new[] { Leader(16, 16, 16, blackout: true) };
        Assert(pacer.Evaluate(8500L, true, 16f, 4f, 16f, fast) == 8f, "Step-up to 16x starts dwell timer");
        Assert(pacer.Evaluate(10500L, true, 16f, 4f, 16f, fast) == 16f, "Step-up to 16x after 2000ms dwell");

        // 2. ProximityCap = 2 drops rate IMMEDIATELY and BELOW MinSeaSleepRate (4x).
        var nearLand = new[] { Leader(16, 16, 2, blackout: true) };
        float rLand = pacer.Evaluate(10600L, true, 16f, 4f, 16f, nearLand);
        Assert(rLand == 2f, "ProximityCap=2 must drop immediately below MinSeaSleepRate=4, got " + rLand);

        // 2b. Stale telemetry while near land (ProximityCap=2) MUST NOT relax up to 4x or step up!
        var staleNearLand = new[] { Leader(16, 16, 2, blackout: true, fresh: false) };
        Assert(pacer.Evaluate(11000L, true, 16f, 4f, 16f, staleNearLand) == 2f, "Stale telemetry must preserve 2x land cap");
        Assert(pacer.Evaluate(15000L, true, 16f, 4f, 16f, staleNearLand) == 2f, "Stale telemetry must never step up from 2x to 4x");

        // 2c. ProximityCapRate == 0 fails closed to 4x (never opens to 16x).
        pacer.Reset();
        var zeroProx = new[] { Leader(16, 16, 0, blackout: true) };
        Assert(pacer.Evaluate(16000L, true, 16f, 4f, 16f, zeroProx) == 4f, "Zero ProximityCapRate starts at 4x");
        Assert(pacer.Evaluate(19000L, true, 16f, 4f, 16f, zeroProx) == 4f, "Zero ProximityCapRate must fail closed at 4x");

        // 3. Weak leader (SustainableSeaRate = 2) is floored at MinSeaSleepRate = 4; two sea bubbles ramp via dwell.
        pacer.Reset();
        var weak = new[] { Leader(16, 2, 16, blackout: true) };
        Assert(pacer.Evaluate(20000L, true, 16f, 4f, 16f, weak) == 4f, "CPU saturation must respect MinSeaSleepRate=4");

        pacer.Reset();
        var twoSea = new[] { Leader(16, 16, 16, blackout: true), Leader(16, 8, 16, blackout: true) };
        Assert(pacer.Evaluate(30000L, true, 16f, 4f, 16f, twoSea) == 4f, "New sea sleep starts capped at 4x even when BlackoutReady");
        Assert(pacer.Evaluate(30100L, true, 16f, 4f, 16f, twoSea) == 4f, "Step-up begins dwell timer");
        Assert(pacer.Evaluate(32100L, true, 16f, 4f, 16f, twoSea) == 8f, "Two sea bubbles ramp to min sustainable rate (8x)");

        // 4. Pure CPU dip from 16x to 8x debounces for PerfStepDownDwellMs (500ms).
        pacer.Reset();
        Assert(pacer.Evaluate(40000L, true, 16f, 4f, 16f, fast) == 4f, "Start at <=4x on fresh pacer");
        Assert(pacer.Evaluate(40100L, true, 16f, 4f, 16f, fast) == 4f, "Begin dwell toward 16x");
        Assert(pacer.Evaluate(42100L, true, 16f, 4f, 16f, fast) == 16f, "Promote to 16x after 2000ms dwell");
        Assert(pacer.Evaluate(42200L, true, 16f, 4f, 16f, twoSea) == 16f, "CPU dip starts 500ms debounce");
        Assert(pacer.Evaluate(42699L, true, 16f, 4f, 16f, twoSea) == 16f, "CPU dip holds before 500ms");
        Assert(pacer.Evaluate(42700L, true, 16f, 4f, 16f, twoSea) == 8f, "CPU dip applies after 500ms");

        // 5. Stale telemetry (> 3s) fails safe to 4x immediately.
        var stale = new[] { Leader(16, 16, 16, blackout: true, fresh: false) };
        Assert(pacer.Evaluate(43000L, true, 16f, 4f, 16f, stale) == 4f, "Stale telemetry must fail safe to 4x immediately");

        // 6. Plugin SleepWarpValidatingEvent cap (e.g. 6x) limits rate after ramp.
        pacer.Reset();
        Assert(pacer.Evaluate(50000L, true, 16f, 4f, 6f, fast) == 4f, "Starts at 4x");
        Assert(pacer.Evaluate(50100L, true, 16f, 4f, 6f, fast) == 4f, "Starts dwell to 6x");
        Assert(pacer.Evaluate(52100L, true, 16f, 4f, 6f, fast) == 6f, "Plugin cap 6x caps sea sleep");

        // 6b. Single-tick 16x spike inside a 6x dwell promotes only to min sustained target (6x), not 16x.
        pacer.Reset();
        var six = new[] { Leader(16, 6, 16, blackout: true) };
        Assert(pacer.Evaluate(55000L, true, 16f, 4f, 16f, six) == 4f, "Start at 4x");
        Assert(pacer.Evaluate(55100L, true, 16f, 4f, 16f, six) == 4f, "Dwell starts at 6x");
        Assert(pacer.Evaluate(57050L, true, 16f, 4f, 16f, fast) == 4f, "Single spike to 16x before dwell ends");
        Assert(pacer.Evaluate(57100L, true, 16f, 4f, 16f, fast) == 6f, "Must promote only to sustained minimum 6x, not 16x");

        // 6c. Sleeping follower not yet BlackoutReady holds fadeCap at 4x.
        pacer.Reset();
        Assert(pacer.Evaluate(58000L, true, 16f, 4f, 16f, fast, allFollowersBlackoutReady: false) == 4f, "Follower fading holds 4x");
        Assert(pacer.Evaluate(61000L, true, 16f, 4f, 16f, fast, allFollowersBlackoutReady: false) == 4f, "Follower still fading holds 4x");

        // 7. Adaptive pacing disabled ignores low cpuCap while still honoring ProximityCap.
        pacer.Reset();
        Assert(pacer.Evaluate(62000L, false, 16f, 4f, 16f, weak) == 4f, "Adaptive=false starts at 4x");
        Assert(pacer.Evaluate(62100L, false, 16f, 4f, 16f, weak) == 4f, "Adaptive=false dwells");
        Assert(pacer.Evaluate(64100L, false, 16f, 4f, 16f, weak) == 16f, "Adaptive=false ignores low cpuCap after dwell");
        Assert(pacer.Evaluate(64200L, false, 16f, 4f, 16f, nearLand) == 2f, "Adaptive=false still honors ProximityCap=2");

        // 8. Empty leader list falls back safely to 4x (or lower if config/plugin < 4x).
        pacer.Reset();
        Assert(pacer.Evaluate(70000L, true, 16f, 4f, 16f, Array.Empty<SleepBubbleLeaderSample>()) == 4f,
            "No active sea leaders falls back safely to 4x");
    }

    private static void TestWorldServerAdaptiveSeaSleep(string root)
    {
        const uint a = 81, b = 82, follower = 83;
        const byte sleeping = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants;
        const byte blackout = sleeping | SleepPresenceMsg.BlackoutReady;
        const byte moored = sleeping | SleepPresenceMsg.Timeskip | SleepPresenceMsg.BlackoutReady;

        var wire = new CapturingTransport();
        var cfg = new ServerConfig
        {
            WorldId = "sleep-adaptive-sea",
            Port = 0,
            RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = false,
            TicksPerSecond = 20,
            MaxSeaSleepRate = 16f,
            MinSeaSleepRate = 4f,
            EnableAdaptiveSleepPacing = true,
        };
        using var host = new WorldServerHost(System.IO.Path.Combine(root, cfg.WorldId), wire, cfg);
        host.Tick(50);

        void Join(ScopedJoinKey key)
        {
            ScopedSceneReady(host, key);
            ScopedSend(host, key.Session, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.ById[key.Session].Stage == PeerJoinStage.Playing, "Adaptive sleep peer playing");
        }

        WorldClockStateMsg Clock(uint sid) => wire.Sent
            .Where(p => p.SessionId == sid)
            .Select(p => p.Msg)
            .OfType<WorldClockStateMsg>()
            .Last();

        Join(ScopedBegin(host, cfg, wire, a, UnityEngine.Vector3.zero));
        Join(ScopedBegin(host, cfg, wire, follower, new UnityEngine.Vector3(5f, 0f, 0f)));
        Join(ScopedBegin(host, cfg, wire, b, new UnityEngine.Vector3(6400f, 0f, 0f)));
        Assert(host.Sessions.ById[a].Routing.IsBubbleLeader && !host.Sessions.ById[follower].Routing.IsBubbleLeader,
            "Follower in same bubble must not be leader");

        // All peers start fading out: A is sea leader, follower is in A's bubble with 0 leader telemetry, B is moored.
        ScopedSend(host, a, new SleepPresenceMsg
        {
            Flags = sleeping, MaxSupportedSeaRate = 16, SustainableSeaRate = 16, ProximityCapRate = 16,
        });
        ScopedSend(host, follower, new SleepPresenceMsg
        {
            Flags = blackout, MaxSupportedSeaRate = 0, SustainableSeaRate = 0, ProximityCapRate = 0,
        });
        ScopedSend(host, b, new SleepPresenceMsg
        {
            Flags = moored, MaxSupportedSeaRate = 4, SustainableSeaRate = 4, ProximityCapRate = 4,
        });
        Assert(host.Sessions.ById[a].LastSleepTelemetryMs > 0L,
            "Leader packet with telemetry must stamp LastSleepTelemetryMs");
        Assert(host.Sessions.ById[follower].LastSleepPresenceMs > 0L && host.Sessions.ById[follower].LastSleepTelemetryMs == 0L,
            "Follower packet without telemetry must refresh presence TTL without stamping LastSleepTelemetryMs");
        var c0 = Clock(a);
        Assert(c0.WarpActive && c0.WarpMode == SleepWarpMode.SeaPhysics && c0.TimeScale == 4f,
            "Sea sleep starts in SeaPhysics at 4x while fading out, got mode=" + c0.WarpMode + " rate=" + c0.TimeScale);

        // Once A reaches BlackoutReady, neither follower (with BlackoutReady + 0 rates) nor moored B throttles sea A;
        // after StepUpDwellMs, rate ramps to 16x!
        long t = host.ClockMs + 50;
        var update = typeof(WorldServerHost).GetMethods(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single(m => m.Name == "UpdateServerSleepState" && m.GetParameters().Length == 6);
        var broadcast = typeof(WorldServerHost).GetMethod("BroadcastWorldClockState",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

        void UpdateAt(long ms, byte flagsA, byte sustA, byte proxA)
        {
            var sA = host.Sessions.ById[a];
            sA.SleepPresenceFlags = flagsA;
            sA.SleepMaxSupportedRate = 16;
            sA.SleepSustainableRate = sustA;
            sA.SleepProximityCapRate = proxA;
            sA.LastSleepPresenceMs = ms;
            sA.LastSleepTelemetryMs = ms;
            var sF = host.Sessions.ById[follower];
            sF.SleepPresenceFlags = blackout;
            sF.SleepMaxSupportedRate = 0;
            sF.SleepSustainableRate = 0;
            sF.SleepProximityCapRate = 0;
            sF.LastSleepPresenceMs = ms;
            sF.LastSleepTelemetryMs = ms;
            var sB = host.Sessions.ById[b];
            sB.SleepPresenceFlags = moored;
            sB.SleepMaxSupportedRate = 4;
            sB.SleepSustainableRate = 4;
            sB.SleepProximityCapRate = 4;
            sB.LastSleepPresenceMs = ms;
            sB.LastSleepTelemetryMs = ms;
            update.Invoke(host, new object[] { ms, false, false, false, false, false });
            broadcast.Invoke(host, new object[] { ms });
        }

        UpdateAt(t, blackout, 16, 16);
        Assert(Clock(a).TimeScale == 4f, "Must hold 4x before dwell elapses");
        UpdateAt(t + 2050, blackout, 16, 16);
        var cFast = Clock(a);
        Assert(cFast.WarpMode == SleepWarpMode.SeaPhysics && cFast.TimeScale == 16f,
            "Sea bubble must ramp to 16x unthrottled by moored bubble B, got " + cFast.TimeScale);

        // Proximity drop to 2x applies IMMEDIATELY even below MinSeaSleepRate (4x).
        UpdateAt(t + 2100, blackout, 16, 2);
        var cLand = Clock(a);
        Assert(cLand.WarpMode == SleepWarpMode.SeaPhysics && cLand.TimeScale == 2f,
            "Land proximity must drop sea sleep to 2x immediately, got " + cLand.TimeScale);

        // Panel status exposes new sleepWarpMode and sleepWarpRate fields.
        var status = host.BuildPanelStatusObject("running", 7777, 10, "0.20.2");
        Assert(status.TryGetValue("sleepWarpMode", out object mObj) && Equals(mObj, "SeaPhysics") &&
               status.TryGetValue("sleepWarpRate", out object rObj) && Math.Abs(Convert.ToSingle(rObj) - 2f) < 0.01f,
            "Panel status must report sleepWarpMode and sleepWarpRate");

        // Live handover hold keeps WarpActive=true (no rested wake flash / PersonalWarp 4x switch)
        // while dropping TimeScale=1f and WarpMode=None so clients exit BlackoutCruise cleanly.
        host.Handovers.BeginHandover(999, Guid.NewGuid(), 1u, 2u, 2u, 3u, t + 2150, isColdWakeup: false);
        Assert(host.Handovers.HasLiveLeaderHandover, "Live takeover handover must trip HasLiveLeaderHandover");
        UpdateAt(t + 2200, blackout, 16, 16);
        var cHold = Clock(a);
        Assert(cHold.WarpActive && cHold.TimeScale == 1f && cHold.WarpMode == SleepWarpMode.None,
            "Live handover hold must keep WarpActive=true with TimeScale=1f and WarpMode=None, got active=" +
            cHold.WarpActive + " scale=" + cHold.TimeScale + " mode=" + cHold.WarpMode);

        // Cold wakeup handover does NOT trip HasLiveLeaderHandover.
        var coldCoord = new HandoverCoordinator();
        coldCoord.BeginHandover(998, Guid.NewGuid(), 1u, 2u, 0u, 2u, t + 2200, isColdWakeup: true);
        Assert(!coldCoord.HasLiveLeaderHandover, "Cold wakeup from Parked must not hold sea sleep at 1x");
    }
}
