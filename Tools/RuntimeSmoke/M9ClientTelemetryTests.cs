using System;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static class M9ClientTelemetryTests
{
    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }

    private static bool Approx(double actual, double expected, double tol = 0.01) =>
        Math.Abs(actual - expected) <= tol;

    internal static void Run(Action<string, Action> test)
    {
        test("M9 client join telemetry tracks monotonic stage breakdown, skipped stages, and ignores abandoned/stale attempts", TestJoinStageTelemetry);
        test("M9 TestJoinIntervalsWithoutBootstrap", TestJoinIntervalsWithoutBootstrap);
        test("M9 client join telemetry enforces bounded detached percentile window and NearestRank edge counts", TestJoinBoundedWindowAndPercentiles);
        test("M9 client operation telemetry tracks Applied, Conflict, Rejected, lost-reply recovery, and bounds", TestOperationTelemetry);
        test("M9 EmbeddedTickCadenceTracker tracks core duration, interval from t=0, catch-up, dropped ticks, rewind, and Unity load pauses", TestEmbeddedTickCadence);
        test("M9 compiled plugin wires telemetry into DedicatedClientSession, EmbeddedHostController, EmbeddedStartCandidates, and CoopReport", TestCompiledPluginWiring);
    }

    private static void TestJoinStageTelemetry()
    {
        long clock = 0L; // Start at 0L to prove zero-timestamp sentinel safety (P2-1)
        var tel = new ClientAcceptanceTelemetry(() => clock, 1000L);

        // NaN / Infinity / negative WorldOpenMs must be ignored
        tel.RecordPendingWorldOpenMs(1L, double.NaN);
        tel.RecordPendingWorldOpenMs(1L, double.PositiveInfinity);
        tel.RecordPendingWorldOpenMs(1L, -5.0);

        // Attempt 1: Canonical Embedded owner (IsLocalEmbeddedOwner == false, inferred Embedded from RecordPendingWorldOpenMs!)
        // Includes interactive spawn-choice pause before bootstrap ends; BootstrapMs excludes human spawn wait.
        tel.RecordPendingWorldOpenMs(1L, 45.0);
        tel.BeginJoinAttempt(1L, isEmbedded: false, isReconnect: false);
        clock += 20L; tel.MarkHandshakeAck(1L);
        clock += 10L; tel.MarkSpawnChoiceStarted(1L);
        clock += 50L; tel.MarkSpawnChoiceSelected(1L);
        clock += 25L; tel.MarkBootstrapReady(1L);
        tel.MarkSceneLoadStarted(1L);
        clock += 120L; tel.MarkSceneLoaded(1L);
        clock += 30L; tel.MarkCatchUpComplete(1L);
        tel.MarkPublishedPlaying(1L);
        // Duplicate MarkPublishedPlaying and post-publish AbandonJoinAttempt on the same ticket must be no-ops
        clock += 500L;
        tel.MarkPublishedPlaying(1L);
        tel.AbandonJoinAttempt(1L);

        // Stale ticket calls must all be ignored
        tel.RecordPendingWorldOpenMs(1L, 999.0);
        tel.BeginJoinAttempt(1L, isEmbedded: false, isReconnect: true);

        // Attempt 2: Embedded startup aborted BEFORE Connect() -> AbandonJoinAttempt clears pending openMs so
        // next unrelated remote join at ticket 2 does NOT inherit stale embedded WorldOpenMs (P1-1)!
        tel.RecordPendingWorldOpenMs(2L, 888.0);
        tel.AbandonJoinAttempt(2L);
        tel.BeginJoinAttempt(2L, isEmbedded: false, isReconnect: false);
        tel.MarkJoinReconnect(2L); // fast in-place reconnect armed after BeginJoinAttempt (P1-4)
        // Skip MarkHandshakeAck + MarkBootstrapReady to verify monotonic clamping (sum(stages) <= TotalMs, P1-2)
        clock += 40L; tel.MarkSceneLoadStarted(2L);
        tel.MarkSceneLoaded(2L); // fast in-place reconnect: 0 ms scene load
        clock += 25L; tel.MarkCatchUpComplete(2L);
        tel.MarkPublishedPlaying(2L);

        // Attempt 3: fails/abandons during bootstrap -> must increment AbandonedCount, NOT pollute PublishedCount or percentiles
        tel.RecordPendingWorldOpenMs(3L, 999.0);
        tel.BeginJoinAttempt(3L, isEmbedded: true, isReconnect: false);
        clock += 50L; tel.MarkHandshakeAck(3L);
        clock += 8000L;
        tel.AbandonJoinAttempt(3L);
        tel.MarkPublishedPlaying(3L);
        var abandonedAfter3 = tel.ReadJoinSnapshot();
        Assert(abandonedAfter3.LastAbandoned.HasValue &&
               abandonedAfter3.LastAbandoned.Value.JoinTicket == 3L &&
               abandonedAfter3.LastAbandoned.Value.LastStage == "bootstrap" &&
               Approx(abandonedAfter3.LastAbandoned.Value.HandshakeMs, 50.0) &&
               Approx(abandonedAfter3.LastAbandoned.Value.BootstrapMs, 8000.0) &&
               Approx(abandonedAfter3.LastAbandoned.Value.TotalMs, 8050.0),
            "Abandoned join attempt must preserve partial stage timings: " + abandonedAfter3.FormatSummary());

        // Attempt 4: superseded mid-flight without explicit Abandon -> implicitly counts as abandoned
        tel.BeginJoinAttempt(4L, isEmbedded: false, isReconnect: false);
        clock += 10L;
        tel.BeginJoinAttempt(5L, isEmbedded: false, isReconnect: true);
        clock += 15L; tel.MarkHandshakeAck(5L);
        clock += 25L; tel.MarkBootstrapReady(5L);
        tel.MarkSceneLoadStarted(5L);
        clock += 60L; tel.MarkSceneLoaded(5L);
        clock += 10L; tel.MarkCatchUpComplete(5L);
        tel.MarkPublishedPlaying(5L);

        var snap = tel.ReadJoinSnapshot();
        Assert(snap.PublishedCount == 3, "Expected PublishedCount=3, got " + snap.PublishedCount);
        Assert(snap.AbandonedCount == 2, "Expected AbandonedCount=2, got " + snap.AbandonedCount);
        Assert(snap.Samples.Length == 3, "Expected 3 detached samples");

        // Sample 0: inferred IsEmbedded=true from RecordPendingWorldOpenMs; SpawnWaitMs excluded from BootstrapMs
        Assert(snap.Samples[0].JoinTicket == 1L && snap.Samples[0].IsEmbedded && !snap.Samples[0].IsReconnect, "Sample 0 metadata mismatch");
        Assert(Approx(snap.Samples[0].WorldOpenMs, 45.0) &&
               Approx(snap.Samples[0].HandshakeMs, 20.0) &&
               Approx(snap.Samples[0].BootstrapMs, 35.0) &&
               Approx(snap.Samples[0].SpawnWaitMs, 50.0) &&
               Approx(snap.Samples[0].SceneLoadMs, 120.0) &&
               Approx(snap.Samples[0].CatchUpMs, 30.0) &&
               Approx(snap.Samples[0].TotalMs, 255.0),
            "Sample 0 stage timings mismatch: " + snap.FormatSummary());

        // Sample 1: aborted Embedded openMs did NOT leak, IsReconnect=true via MarkJoinReconnect, skipped HandshakeMs==0 and sum(stages) <= TotalMs
        var s1 = snap.Samples[1];
        Assert(s1.JoinTicket == 2L && !s1.IsEmbedded && s1.IsReconnect && Approx(s1.WorldOpenMs, 0.0),
            "Sample 1 must not inherit cancelled WorldOpenMs and must mark IsReconnect");
        Assert(Approx(s1.HandshakeMs, 0.0) && Approx(s1.BootstrapMs, 0.0) && Approx(s1.SpawnWaitMs, 0.0) &&
               Approx(s1.SceneLoadMs, 0.0) && Approx(s1.CatchUpMs, 25.0) && Approx(s1.TotalMs, 65.0) &&
               s1.HandshakeMs + s1.BootstrapMs + s1.SpawnWaitMs + s1.SceneLoadMs + s1.CatchUpMs <= s1.TotalMs + 0.001,
            "Sample 1 skipped stages must stay monotonically bounded within TotalMs");

        // Sample 2: ticket 5 (110 ms, returning player without spawn picker -> SpawnWaitMs=0)
        Assert(snap.Samples[2].JoinTicket == 5L && Approx(snap.Samples[2].TotalMs, 110.0) &&
               Approx(snap.Samples[2].SpawnWaitMs, 0.0) &&
               snap.LastAbandoned.HasValue && snap.LastAbandoned.Value.JoinTicket == 4L &&
               snap.LastAbandoned.Value.LastStage == "handshake" &&
               Approx(snap.LastAbandoned.Value.HandshakeMs, 10.0) &&
               snap.FormatSummary().Contains("spawnWait=") && snap.FormatSummary().Contains("lastAbandoned("),
            "Sample 2 and abandoned summary mismatch: " + snap.FormatSummary());

        // Attempt 6: abandoned on second spawn-picker round -> accumulates both rounds and reports "spawn_choice"
        tel.BeginJoinAttempt(6L, isEmbedded: false, isReconnect: false);
        clock += 20L; tel.MarkHandshakeAck(6L);
        clock += 10L; tel.MarkSpawnChoiceStarted(6L);
        clock += 10L; tel.MarkSpawnChoiceSelected(6L); // rejected by server -> SpawnOptionsMsg resent
        clock += 10L; tel.MarkSpawnChoiceStarted(6L);
        clock += 300000L;
        tel.AbandonJoinAttempt(6L);
        var abandonedSpawnChoice = tel.ReadJoinSnapshot();
        Assert(abandonedSpawnChoice.LastAbandoned.HasValue &&
               abandonedSpawnChoice.LastAbandoned.Value.JoinTicket == 6L &&
               abandonedSpawnChoice.LastAbandoned.Value.LastStage == "spawn_choice" &&
               Approx(abandonedSpawnChoice.LastAbandoned.Value.HandshakeMs, 20.0) &&
               Approx(abandonedSpawnChoice.LastAbandoned.Value.BootstrapMs, 20.0) &&
               Approx(abandonedSpawnChoice.LastAbandoned.Value.SpawnWaitMs, 300010.0) &&
               Approx(abandonedSpawnChoice.LastAbandoned.Value.TotalMs, 300050.0),
            "Abandoned join on retried spawn picker must report spawn_choice stage and accumulated SpawnWaitMs: " + abandonedSpawnChoice.FormatSummary());

        // Attempt 7: abandoned after scene load (during catchup) -> LastStage must report "catchup"
        tel.BeginJoinAttempt(7L, isEmbedded: false, isReconnect: false);
        clock += 20L; tel.MarkHandshakeAck(7L);
        clock += 5L;  tel.MarkSpawnChoiceStarted(7L);
        clock += 15L; tel.MarkSpawnChoiceSelected(7L);
        clock += 25L; tel.MarkBootstrapReady(7L);
        tel.MarkSceneLoadStarted(7L);
        clock += 100L; tel.MarkSceneLoaded(7L);
        clock += 40L;
        tel.AbandonJoinAttempt(7L);
        var abandonedCatchup = tel.ReadJoinSnapshot();
        Assert(abandonedCatchup.LastAbandoned.HasValue &&
               abandonedCatchup.LastAbandoned.Value.JoinTicket == 7L &&
               abandonedCatchup.LastAbandoned.Value.LastStage == "catchup" &&
               Approx(abandonedCatchup.LastAbandoned.Value.BootstrapMs, 30.0) &&
               Approx(abandonedCatchup.LastAbandoned.Value.SpawnWaitMs, 15.0) &&
               Approx(abandonedCatchup.LastAbandoned.Value.SceneLoadMs, 100.0) &&
               Approx(abandonedCatchup.LastAbandoned.Value.CatchUpMs, 40.0) &&
               Approx(abandonedCatchup.LastAbandoned.Value.TotalMs, 205.0),
            "Abandoned join during catchup must report catchup stage and completed prior stages: " + abandonedCatchup.FormatSummary());
        Assert(abandonedCatchup.PublishedCount == 3 && abandonedCatchup.AbandonedCount == 4,
            "Abandoned attempts 6-7 increment AbandonedCount without changing PublishedCount");

        // Sorted totals: [65, 110, 255] -> p50=110, p95=255, max=255
        Assert(Approx(snap.LastTotalMs, 110.0) && Approx(snap.TotalP50Ms, 110.0) &&
               Approx(snap.TotalP95Ms, 255.0) && Approx(snap.TotalMaxMs, 255.0),
            "Percentile summary mismatch: " + snap.FormatSummary());

        // Detached snapshot array mutation cannot affect internal telemetry state
        snap.Samples[0] = default;
        Assert(tel.ReadJoinSnapshot().Samples[0].JoinTicket == 1L, "Join telemetry snapshot must be detached");
    }

    private static void TestJoinBoundedWindowAndPercentiles()
    {
        // Verify NearestRank exact indexing across counts 1, 2, 10, 64, 256, 512 and TicksToMs negative/zero guards
        Assert(Approx(TelemetryPercentiles.TicksToMs(-10L, 1000L), 0.0) &&
               Approx(TelemetryPercentiles.TicksToMs(10L, 0L), 0.0),
            "TicksToMs must clamp negative delta and non-positive frequency to 0");
        foreach (int n in new[] { 1, 2, 10, 64, 256, 512 })
        {
            var arr = Enumerable.Range(1, n).Select(x => (double)x).ToArray();
            Assert(Approx(TelemetryPercentiles.NearestRank(arr, n, 50), ((n * 50 + 99) / 100)),
                "NearestRank p50 mismatch for n=" + n);
            Assert(Approx(TelemetryPercentiles.NearestRank(arr, n, 95), ((n * 95 + 99) / 100)),
                "NearestRank p95 mismatch for n=" + n);
            Assert(Approx(TelemetryPercentiles.NearestRank(arr, n, 99), ((n * 99 + 99) / 100)),
                "NearestRank p99 mismatch for n=" + n);
        }

        long clock = 0L;
        var tel = new ClientAcceptanceTelemetry(() => clock, 1000L);
        int cap = ClientAcceptanceTelemetry.MaxJoinSamples;
        for (int i = 1; i <= cap + 10; i++)
        {
            tel.BeginJoinAttempt(i, isEmbedded: false, isReconnect: false);
            clock += i;
            tel.MarkPublishedPlaying(i);
        }
        var snap = tel.ReadJoinSnapshot();
        Assert(snap.PublishedCount == cap + 10 && snap.Samples.Length == cap,
            "Expected bounded window of " + cap + " samples, got " + snap.Samples.Length);
        int p50Expected = 10 + ((cap * 50 + 99) / 100);
        int p95Expected = 10 + ((cap * 95 + 99) / 100);
        int p99Expected = 10 + ((cap * 99 + 99) / 100);
        Assert(Approx(snap.TotalP50Ms, p50Expected) &&
               Approx(snap.TotalP95Ms, p95Expected) &&
               Approx(snap.TotalP99Ms, p99Expected) &&
               Approx(snap.TotalMaxMs, cap + 10),
            "Bounded nearest-rank percentiles mismatch: " + snap.FormatSummary());
    }

    private static void TestOperationTelemetry()
    {
        long clock = 1000L;
        var tel = new ClientAcceptanceTelemetry(() => clock, 1000L);

        // 1. Normal Applied operation (25 ms)
        Guid op1 = Guid.NewGuid();
        tel.BeginOperation(op1);
        clock += 25L;
        tel.CompleteOperation(op1, ClientOperationOutcome.Applied);

        // 2. Conflict (10 ms) and Rejected (5 ms)
        Guid op2 = Guid.NewGuid();
        tel.BeginOperation(op2);
        clock += 10L;
        tel.CompleteOperation(op2, ClientOperationOutcome.Conflict);

        Guid op3 = Guid.NewGuid();
        tel.BeginOperation(op3);
        clock += 5L;
        tel.CompleteOperation(op3, ClientOperationOutcome.Rejected);

        // 3. Lost reply across disconnect -> later recovered via DuplicateCached: measures from FIRST request!
        Guid opLost = Guid.NewGuid();
        tel.BeginOperation(opLost);
        clock += 100L;
        tel.MarkAllActiveOperationsUncertain();
        // Calling UnknownOrArchived on already-uncertain key must NOT double-count LostOrUncertainCount
        tel.CompleteOperation(opLost, ClientOperationOutcome.UnknownOrArchived);
        clock += 400L;
        tel.BeginOperation(opLost); // must preserve first-request start timestamp
        clock += 50L;
        tel.CompleteOperation(opLost, ClientOperationOutcome.DuplicateCached);
        // Second DuplicateCached for already-completed key must be ignored
        tel.CompleteOperation(opLost, ClientOperationOutcome.DuplicateCached);

        // 4. Uncertain operation later retried and Applied -> counted consistently in RecoveredCount (P1-4)
        Guid opUncertainApplied = Guid.NewGuid();
        tel.BeginOperation(opUncertainApplied);
        clock += 30L;
        tel.CompleteOperation(opUncertainApplied, ClientOperationOutcome.UnknownOrArchived);
        clock += 70L;
        tel.CompleteOperation(opUncertainApplied, ClientOperationOutcome.Applied);

        // 5. Unsolicited / foreign receipt (never begun locally) and out-of-range raw byte must be handled safely
        tel.CompleteOperation(Guid.NewGuid(), ClientOperationOutcome.Applied);
        tel.CompleteOperation(Guid.NewGuid(), (byte)99);

        // 6. Pending status must not close the operation
        Guid opPending = Guid.NewGuid();
        tel.BeginOperation(opPending);
        clock += 15L;
        tel.CompleteOperation(opPending, ClientOperationOutcome.Pending);
        clock += 20L;
        tel.CompleteOperation(opPending, ClientOperationOutcome.Applied);

        var snap = tel.ReadOperationSnapshot();
        Assert(snap.SampleCount == 6 && snap.AppliedCount == 2 && snap.RecoveredCount == 2 &&
               snap.ConflictCount == 1 && snap.RejectedCount == 1 && snap.LostOrUncertainCount == 2 &&
               snap.AppliedCount + snap.RecoveredCount + snap.ConflictCount + snap.RejectedCount == snap.SampleCount,
            "Operation telemetry counts mismatch: " + snap.FormatSummary());
        // Sorted latencies: [5, 10, 25, 35, 100, 550] -> p50=25, p95=550, max=550, recovered=[100,550] -> recP95=550
        Assert(Approx(snap.P50Ms, 25.0) && Approx(snap.P95Ms, 550.0) && Approx(snap.MaxMs, 550.0) &&
               Approx(snap.RecoveredP95Ms, 550.0),
            "Operation telemetry latency mismatch: " + snap.FormatSummary());

        // 7. Bounded eviction (> MaxTrackedOperations) never grows unbounded
        for (int i = 0; i < ClientAcceptanceTelemetry.MaxTrackedOperations + 32; i++)
            tel.BeginOperation(Guid.NewGuid());
        tel.MarkAllActiveOperationsUncertain();
        Assert(tel.ReadOperationSnapshot().LostOrUncertainCount == 2 + ClientAcceptanceTelemetry.MaxTrackedOperations,
            "Active op map must stay bounded at " + ClientAcceptanceTelemetry.MaxTrackedOperations);
    }

    private static void TestEmbeddedTickCadence()
    {
        long clock = 0L;
        var tracker = new EmbeddedTickCadenceTracker(() => clock, 1000L);

        // NaN/Infinity/negative unityFrameMs must be ignored; zero-step poll still counts droppedSteps and load pauses
        tracker.RecordRealtimeCall(0L, 1L, stepsExecuted: 0, droppedSteps: 2, unityFrameMs: 300.0, isLoading: true);
        tracker.RecordRealtimeCall(1L, 2L, stepsExecuted: 0, droppedSteps: 0, unityFrameMs: double.NaN, isLoading: true);

        // First tick batch at timestamp 0L (proves _hasLastTickBatch sentinel works at t=0, P2-1!)
        tracker.RecordRealtimeCall(0L, 2L, stepsExecuted: 1, droppedSteps: 0, unityFrameMs: 16.0, isLoading: false);
        tracker.RecordRealtimeCall(50L, 53L, stepsExecuted: 1, droppedSteps: 0, unityFrameMs: 16.5, isLoading: false);

        // Catch-up batch after stall: 5 steps executed, 3 dropped, 150 ms interval, 8 ms core work
        tracker.RecordRealtimeCall(200L, 208L, stepsExecuted: 5, droppedSteps: 3, unityFrameMs: 150.0, isLoading: false);

        // Clock rewind (startTimestamp < last): skips negative interval without crashing
        tracker.RecordRealtimeCall(100L, 104L, stepsExecuted: 1, droppedSteps: 0, unityFrameMs: 12.0, isLoading: false);

        var snap = tracker.ReadSnapshot();
        Assert(snap.TickBatches == 4 && snap.CoreTicksTotal == 8 && snap.CatchUpBatches == 1 &&
               snap.SkippedTicks == 5 && snap.LoadPauseCount == 1,
            "Embedded tick counters mismatch: " + snap.FormatSummary());
        // Core durations: [2, 3, 4, 8] -> p50=3, max=8; Intervals: [50, 150] -> p50=50, max=150; Frames: [12, 16, 16.5, 150, 300]
        Assert(Approx(snap.CoreDurationP50Ms, 3.0) && Approx(snap.CoreDurationMaxMs, 8.0) &&
               Approx(snap.IntervalP50Ms, 50.0) && Approx(snap.IntervalMaxMs, 150.0) &&
               Approx(snap.UnityFrameMaxMs, 300.0),
            "Embedded tick percentiles mismatch: " + snap.FormatSummary());

        // Bounded 512-sample window eviction
        for (int i = 0; i < EmbeddedTickCadenceTracker.MaxSamples + 40; i++)
            tracker.RecordRealtimeCall(300L + i * 50L, 301L + i * 50L, stepsExecuted: 1, droppedSteps: 0, unityFrameMs: 10.0, isLoading: false);
        Assert(tracker.ReadSnapshot().TickBatches == 4 + EmbeddedTickCadenceTracker.MaxSamples + 40,
            "TickBatches counter must continue advancing past bounded window");

        tracker.Reset();
        var afterReset = tracker.ReadSnapshot();
        Assert(afterReset.TickBatches == 0 && afterReset.CoreTicksTotal == 0 && afterReset.LoadPauseCount == 0 && afterReset.SkippedTicks == 0,
            "EmbeddedTickCadenceTracker.Reset must clear all counters and windows");
    }

    private static void TestCompiledPluginWiring()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        bool Calls(MethodDefinition m, string name) =>
            m != null && m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == name);

        var dcs = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
        Assert(Calls(dcs.Methods.Single(m => m.Name == "ConnectCore"), "BeginJoinAttempt") &&
               Calls(dcs.Methods.Single(m => m.Name == "PrepareEmbeddedRelayLocalSocket"), "BeginJoinAttempt") &&
               Calls(dcs.Methods.Single(m => m.Name == "ArmInPlaceReconnect"), "MarkJoinReconnect"),
            "DedicatedClientSession must record BeginJoinAttempt on UDP/Relay connect and MarkJoinReconnect on in-place reconnect");
        Assert(Calls(dcs.Methods.Single(m => m.Name == "HandleHelloExtAck"), "MarkHandshakeAck") &&
               Calls(dcs.Methods.Single(m => m.Name == "HandleMessage"), "MarkSpawnChoiceStarted") &&
               Calls(dcs.Methods.Single(m => m.Name == "SelectSpawnOption"), "MarkSpawnChoiceSelected") &&
               Calls(dcs.Methods.Single(m => m.Name == "HandleJoinBootstrapEnd"), "MarkBootstrapReady") &&
               Calls(dcs.Methods.Single(m => m.Name == "HandleMessage"), "MarkSceneLoadStarted") &&
               Calls(dcs.Methods.Single(m => m.Name == "NotifyWorldSceneLoaded" && m.Parameters.Count == 1), "MarkSceneLoaded"),
            "DedicatedClientSession must record HandshakeAck, SpawnChoice, BootstrapReady, SceneLoadStarted, and SceneLoaded");
        Assert(Calls(dcs.Methods.Single(m => m.Name == "TryCompleteCatchUp"), "MarkPublishedPlaying") &&
               Calls(dcs.Methods.Single(m => m.Name == "FinishScopedGrant"), "MarkPublishedPlaying"),
            "DedicatedClientSession must record MarkPublishedPlaying on both legacy and scoped join publication");
        Assert(Calls(dcs.Methods.Single(m => m.Name == "StopCore"), "AbandonJoinAttempt") &&
               Calls(dcs.Methods.Single(m => m.Name == "StopCore"), "MarkAllActiveOperationsUncertain"),
            "DedicatedClientSession.StopCore must abandon unpublished joins and mark in-flight ops uncertain");
        Assert(Calls(dcs.Methods.Single(m => m.Name == "Send"), "BeginOperation") &&
               Calls(dcs.Methods.Single(m => m.Name == "CommitNativeShelfQuote"), "BeginOperation") &&
               dcs.Methods.Any(m => m.Name.Contains("OnNetworkReceive") && Calls(m, "CompleteOperation")) &&
               Calls(dcs.Methods.Single(m => m.Name == "ReceiveNativeShelfCheckout"), "CompleteOperation"),
            "DedicatedClientSession must record BeginOperation and CompleteOperation for ModStateWrite and NativeShelfCheckout");

        var ehc = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.EmbeddedHostController");
        var stdLink = ehc.NestedTypes.Single(nt => nt.Name == "StandardOwnerLink");
        var stdLinkMethods = stdLink.Methods.Concat(stdLink.NestedTypes.SelectMany(nt => nt.Methods)).Where(m => m.HasBody).ToArray();
        Assert(Calls(ehc.Methods.Single(m => m.Name == "TickRealtime"), "RecordRealtimeCall") &&
               Calls(ehc.Methods.Single(m => m.Name == "TryStartOwnerListener"), "RecordPendingWorldOpenMs") &&
               Calls(ehc.Methods.Single(m => m.Name == "TryStartOwnerListener"), "Reset") &&
               Calls(ehc.Methods.Single(m => m.Name == "DetachOwnerAttempt"), "AbandonJoinAttempt") &&
               stdLinkMethods.Any(m => Calls(m, "RecordRealtimeCall")),
            "EmbeddedHostController must record TickCadence on both legacy and canonical StandardOwnerLink paths, reset on start, and clear pending WorldOpenMs on detach");

        var report = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopReport");
        var reportMethods = report.Methods.Concat(report.NestedTypes.SelectMany(nt => nt.Methods)).Where(m => m.HasBody).ToArray();
        Assert(reportMethods.Any(m => Calls(m, "ReadJoinSnapshot")) &&
               reportMethods.Any(m => Calls(m, "ReadOperationSnapshot")) &&
               reportMethods.Any(m => Calls(m, "ReadTickCadenceSnapshot")),
            "CoopReport must export join, operation, and embedded tick acceptance telemetry");
    }

    private static void TestJoinIntervalsWithoutBootstrap()
    {
        // 1. Exact scenario from #29: freq=1000, connect=0, hs=10, spawn=15..25, scene=40..70, abandon=90 (no BootstrapReady).
        long clock = 0L;
        var tel = new ClientAcceptanceTelemetry(() => clock, 1000L);
        tel.RecordPendingWorldOpenMs(1L, 500.0);
        tel.BeginJoinAttempt(1L, isEmbedded: true, isReconnect: false);
        clock = 10L; tel.MarkHandshakeAck(1L);
        clock = 15L; tel.MarkSpawnChoiceStarted(1L);
        clock = 25L; tel.MarkSpawnChoiceSelected(1L);
        clock = 40L; tel.MarkSceneLoadStarted(1L);
        clock = 70L; tel.MarkSceneLoaded(1L);
        clock = 90L; tel.AbandonJoinAttempt(1L);

        var ab = tel.ReadJoinSnapshot().LastAbandoned;
        Assert(ab.HasValue &&
               Approx(ab.Value.TotalMs, 90.0) &&
               Approx(ab.Value.HandshakeMs, 10.0) &&
               Approx(ab.Value.SpawnWaitMs, 10.0) &&
               Approx(ab.Value.BootstrapMs, 20.0) &&
               Approx(ab.Value.SceneLoadMs, 30.0) &&
               Approx(ab.Value.CatchUpMs, 20.0),
            "Abandoned join without BootstrapReady must report 10/10/20/30/20 ms: " + tel.ReadJoinSnapshot().FormatSummary());

        // 2. Same sequence for published join: BootstrapMs must stay 0, WorldOpenMs stays outside stage sum.
        clock = 0L;
        tel.RecordPendingWorldOpenMs(2L, 500.0);
        tel.BeginJoinAttempt(2L, isEmbedded: true, isReconnect: false);
        clock = 10L; tel.MarkHandshakeAck(2L);
        clock = 15L; tel.MarkSpawnChoiceStarted(2L);
        clock = 25L; tel.MarkSpawnChoiceSelected(2L);
        clock = 40L; tel.MarkSceneLoadStarted(2L);
        clock = 70L; tel.MarkSceneLoaded(2L);
        clock = 90L; tel.MarkPublishedPlaying(2L);

        var pub = tel.ReadJoinSnapshot().Samples.Single(s => s.JoinTicket == 2L);
        Assert(Approx(pub.WorldOpenMs, 500.0) &&
               Approx(pub.TotalMs, 90.0) &&
               Approx(pub.HandshakeMs, 10.0) &&
               Approx(pub.SpawnWaitMs, 10.0) &&
               Approx(pub.BootstrapMs, 0.0) &&
               Approx(pub.SceneLoadMs, 30.0) &&
               Approx(pub.CatchUpMs, 20.0),
            "Published join without BootstrapReady must keep BootstrapMs=0 and non-overlapping 10/10/0/30/20 ms");

        // 3. Open spawn picker without BootstrapReady must not overlap scene load or catch-up.
        clock = 0L;
        tel.BeginJoinAttempt(3L, isEmbedded: false, isReconnect: false);
        clock = 10L; tel.MarkHandshakeAck(3L);
        clock = 15L; tel.MarkSpawnChoiceStarted(3L);
        clock = 40L; tel.MarkSceneLoadStarted(3L);
        clock = 70L; tel.MarkSceneLoaded(3L);
        clock = 90L; tel.MarkPublishedPlaying(3L);

        var openPub = tel.ReadJoinSnapshot().Samples.Single(s => s.JoinTicket == 3L);
        Assert(Approx(openPub.HandshakeMs, 10.0) &&
               Approx(openPub.SpawnWaitMs, 25.0) &&
               Approx(openPub.BootstrapMs, 0.0) &&
               Approx(openPub.SceneLoadMs, 30.0) &&
               Approx(openPub.CatchUpMs, 20.0) &&
               openPub.HandshakeMs + openPub.SpawnWaitMs + openPub.BootstrapMs + openPub.SceneLoadMs + openPub.CatchUpMs <= openPub.TotalMs + 0.001,
            "Open spawn picker without BootstrapReady must be bounded by sceneStart");

        // 4. Exhaustive matrix: all combinations of skipped marks, spawn modes (none/closed/open/retried),
        // published vs abandoned, and forward vs reversed clock -> every interval >= 0 and sum <= TotalMs.
        long ticket = 10L;
        for (int mask = 0; mask < 32; mask++)
        {
            bool hasHs = (mask & 1) != 0;
            bool hasBoot = (mask & 2) != 0;
            bool hasSceneStart = (mask & 4) != 0;
            bool hasSceneEnd = (mask & 8) != 0;
            bool hasCatchUp = (mask & 16) != 0;

            for (int spawnMode = 0; spawnMode < 4; spawnMode++)
            {
                for (int clockMode = 0; clockMode < 2; clockMode++)
                {
                    bool reverse = clockMode == 1;
                    for (int abMode = 0; abMode < 2; abMode++)
                    {
                        bool abandoned = abMode == 1;
                        long t = 1000L;
                        var m = new ClientAcceptanceTelemetry(() => t, 1000L);
                        long cur = ticket++;
                        m.RecordPendingWorldOpenMs(cur, 777.0);
                        m.BeginJoinAttempt(cur, isEmbedded: true, isReconnect: false);
                        t += reverse ? -5L : 10L; if (hasHs) m.MarkHandshakeAck(cur);
                        if (spawnMode >= 1)
                        {
                            t += reverse ? 15L : 5L; m.MarkSpawnChoiceStarted(cur);
                            if (spawnMode == 1 || spawnMode == 3)
                            {
                                t += reverse ? -20L : 10L; m.MarkSpawnChoiceSelected(cur);
                            }
                            if (spawnMode == 3)
                            {
                                t += 5L; m.MarkSpawnChoiceStarted(cur);
                                t += reverse ? -10L : 8L;
                            }
                        }
                        t += reverse ? -10L : 12L; if (hasBoot) m.MarkBootstrapReady(cur);
                        t += reverse ? 25L : 15L; if (hasSceneStart) m.MarkSceneLoadStarted(cur);
                        t += reverse ? -30L : 30L; if (hasSceneEnd) m.MarkSceneLoaded(cur);
                        t += reverse ? 40L : 20L; if (hasCatchUp) m.MarkCatchUpComplete(cur);
                        t += reverse ? -15L : 10L;

                        if (abandoned)
                        {
                            m.AbandonJoinAttempt(cur);
                            var s = m.ReadJoinSnapshot().LastAbandoned.Value;
                            double sum = s.HandshakeMs + s.SpawnWaitMs + s.BootstrapMs + s.SceneLoadMs + s.CatchUpMs;
                            Assert(s.TotalMs >= 0.0 && s.HandshakeMs >= 0.0 && s.SpawnWaitMs >= 0.0 &&
                                   s.BootstrapMs >= 0.0 && s.SceneLoadMs >= 0.0 && s.CatchUpMs >= 0.0 &&
                                   sum <= s.TotalMs + 0.0001,
                                "Abandoned matrix overflow mask=" + mask + " spawn=" + spawnMode + " rev=" + reverse +
                                " sum=" + sum + " total=" + s.TotalMs);
                        }
                        else
                        {
                            m.MarkPublishedPlaying(cur);
                            var s = m.ReadJoinSnapshot().Samples.Single();
                            double sum = s.HandshakeMs + s.SpawnWaitMs + s.BootstrapMs + s.SceneLoadMs + s.CatchUpMs;
                            Assert(Approx(s.WorldOpenMs, 777.0) &&
                                   s.TotalMs >= 0.0 && s.HandshakeMs >= 0.0 && s.SpawnWaitMs >= 0.0 &&
                                   s.BootstrapMs >= 0.0 && s.SceneLoadMs >= 0.0 && s.CatchUpMs >= 0.0 &&
                                   (!hasBoot ? Approx(s.BootstrapMs, 0.0) : true) &&
                                   sum <= s.TotalMs + 0.0001,
                                "Published matrix overflow mask=" + mask + " spawn=" + spawnMode + " rev=" + reverse +
                                " sum=" + sum + " total=" + s.TotalMs);
                        }
                    }
                }
            }
        }
    }
}
