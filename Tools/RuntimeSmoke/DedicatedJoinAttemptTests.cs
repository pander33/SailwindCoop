using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunDedicatedJoinAttemptTests()
    {
        Test("A failed native staged load reports its actual terminal iterator, preserving the original exception", VerifyNativeBootstrapLoadObserver);
        Test("Native staged load recovery fences exact join before title reload and scene publication", VerifyNativeBootstrapRecoveryWiring);
        Test("D4a pre-scene deadline closes the attempt, preserving automatic and explicit retry", VerifyDedicatedPreSceneTimeout);
        Test("Scoped SpawnGrant wait covers two slow predecessors, but cannot be renewed", VerifyScopedSpawnGrantTimeout);
        Test("A join interrupted by world changes starts again, three times at most", VerifyWorldChangedJoin);
        Test("D4a scene-created disconnect before the final barrier cannot reset the retry budget", VerifyDedicatedPreBarrierDrop);
        Test("D4a attempt fencing drops stale callbacks and reports one outcome through the native and transport entry points", VerifyDedicatedAttemptFencing);
        Test("M3 late disconnect, manifest and scene callbacks cannot cross a retry", VerifyDedicatedCallbackOwnership);
        Test("D4c scoped post-projection grant is timed, exact and the sole route to native publication", VerifyDedicatedScopedLiveGrant);
        Test("D4c staged local hull excludes network interpolation while its lease is pending", VerifyScopedPendingPlaybackFence);
        Test("D4c scoped freeze relinquishes horizon physics before claiming the near body", VerifyScopedFarOwnershipTransfer);
        Test("Native rescue receipt is scoped to the current attempt, not replayed after a fresh bootstrap", VerifyNativeRescueClientAttempt);
        Test("Native consumption fences the actual pointer drop and click before changing custody", VerifyNativeConsumeCustodyInput);
        Test("Native recovery interception stops the original entry before any fee or teleport", VerifyNativeRescueEntry);
    }

    private static void VerifyNativeBootstrapLoadObserver() => WithRuntimeAssembly(assembly =>
    {
        var type = assembly.GetType("SailwindCoop.Runtime.NativeBootstrapLoadObserver", true);
        var constructor = type.GetConstructor(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public,
            null, new[] { typeof(System.Collections.IEnumerator), typeof(System.Action<System.Exception>) }, null);
        Assert(constructor != null, "native iterator observer must be independently testable");
        var marker = new object();
        var cause = new System.ArgumentNullException("key");
        int faults = 0;
        System.Exception received = null;
        var callback = new System.Action<System.Exception>(e => { faults++; received = e; });
        System.Collections.IEnumerator Make(bool fail)
        {
            yield return marker;
            if (fail) throw cause;
        }
        var success = (System.Collections.IEnumerator)constructor.Invoke(new object[] { Make(false), callback });
        Assert(success.MoveNext() && ReferenceEquals(success.Current, marker) && !success.MoveNext() && faults == 0,
            "successful native coroutine must retain exact progress and normal completion");
        var failed = (System.Collections.IEnumerator)constructor.Invoke(new object[] { Make(true), callback });
        Assert(failed.MoveNext() && ReferenceEquals(failed.Current, marker), "failed native coroutine must retain earlier progress");
        try { failed.MoveNext(); Assert(false, "native exception was swallowed"); }
        catch (System.Exception e) { Assert(ReferenceEquals(e, cause), "native exception identity changed"); }
        Assert(faults == 1 && ReferenceEquals(received, cause), "native failure must report once with exact cause");
        Assert(!failed.MoveNext() && faults == 1, "terminated iterator cannot execute or report again");
    });
    private static void VerifyNativeBootstrapRecoveryWiring()
    {
        using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Entry(string type, string method) => asm.MainModule.Types.Single(t => t.Name == type)
            .Methods.Single(m => m.Name == method);
        int Call(MethodDefinition m, string name) => m.Body.Instructions.ToList()
            .FindIndex(i => i.Operand is MethodReference c && c.Name == name);
        var bind = Entry("SavePatches", "ObserveNativeLoad");
        Assert(Call(bind, "ObserveDedicatedNativeLoad") >= 0, "native factory postfix must observe only the staged entry");
        var start = Entry("CoopBehaviour", "TryStartDedicatedScene");
        Assert(Call(start, "GetDedicatedStagedLoadPath") >= 0 && Call(start, "OwnsDedicatedAttempt") >= 0 &&
            Call(start, "IsCurrentJoin") >= 0 && Call(start, "get_SkipDiskStageForLocalHost") >= 0,
            "only a current staged guest attempt may arm the observer");
        var observe = Entry("CoopBehaviour", "ObserveDedicatedNativeLoad");
        Assert(Call(observe, "OwnsDedicatedAttempt") >= 0 && Call(observe, "IsCurrentJoin") >= 0,
            "factory callback must recheck the same attempt, not observe arbitrary native loads");
        var tick = Entry("CoopBehaviour", "TickFailedNativeBootstrapLoad");
        Assert(Call(tick, "get_JoinTicket") >= 0 && Call(tick, "OwnsDedicatedAttempt") >= 0 &&
            Call(tick, "BeginBorrowedTitleReturn") < Call(tick, "TryRunBorrowedTitleReload") &&
            Call(tick, "BeginBorrowedTitleReturn") >= 0 && Call(tick, "TryRunBorrowedTitleReload") >= 0 &&
            !tick.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "SaveGame"),
            "recovery must fence the exact join before existing borrowed-title reload; no native save");
        var stateMachine = asm.MainModule.Types.Single(t => t.Name == "CoopBehaviour").NestedTypes
            .Single(t => t.Name.StartsWith("<LoadDedicatedBootstrapWorld>"));
        var move = stateMachine.Methods.Single(m => m.Name == "MoveNext");
        Assert(Call(move, "HasNativeBootstrapFailure") >= 0 &&
            Call(move, "HasNativeBootstrapFailure") < Call(move, "NotifyWorldSceneLoaded"),
            "failed native iterator cannot publish a partially loaded scene");
    }

    private static void VerifyDedicatedCallbackOwnership() => WithRuntimeAssembly(assembly =>
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        System.Type Runtime(string name) => assembly.GetType("SailwindCoop.Runtime." + name, true);
        object Stub(string name) => System.Runtime.Serialization.FormatterServices.GetUninitializedObject(Runtime(name));
        var coop = Stub("CoopBehaviour");
        var client = Stub("DedicatedClientSession");
        var target = Stub("JoinTarget");
        var attempts = System.Activator.CreateInstance(Runtime("DedicatedJoinAttempt"), flags, null,
            new object[] { (System.Func<double>)(() => 0) }, null);
        void Set(object obj, string field, object value) => obj.GetType().GetField(field, flags).SetValue(obj, value);
        object Call(object obj, string method, params object[] args) =>
            obj.GetType().GetMethod(method, flags).Invoke(obj, args);
        System.Delegate Callback(string name) =>
            (System.Delegate)client.GetType().GetField(name, flags).GetValue(client);
        Set(client, "_joinAttempt", attempts);
        Set(coop, "<Dedicated>k__BackingField", client);
        Set(coop, "_sessionIsDedicated", true);
        Set(coop, "_activeJoinTarget", target);
        Call(coop, "BindDedicatedJoinCallbacks", client, target);
        long first = (long)Call(attempts, "Begin");
        var disconnect = Callback("OnDisconnected");
        var manifest = Callback("OnModManifestReceived");
        var scene = Callback("OnWorldLoadRequested");
        var finished = Callback("OnJoinFinished");
        var failure = Call(attempts, "End", first, System.Enum.Parse(Runtime("DedicatedJoinOutcome"), "Failed"), "late");
        Call(coop, "BindDedicatedJoinCallbacks", client, target);
        long second = (long)Call(attempts, "Begin");
        Assert((bool)Call(coop, "OwnsDedicatedAttempt", client, target, second) &&
            !(bool)Call(coop, "OwnsDedicatedAttempt", client, target, first) &&
            !(bool)Call(coop, "OwnsDedicatedAttempt", Stub("DedicatedClientSession"), target, second) &&
            !(bool)Call(coop, "OwnsDedicatedAttempt", client, Stub("JoinTarget"), second),
            "attempt ownership requires the same client, target instance and ticket");
        scene.DynamicInvoke(6, null);
        manifest.DynamicInvoke(new object[] { null });
        finished.DynamicInvoke(failure);
        Set(coop, "_activeJoinTarget", null);
        Set(coop, "_sessionJoinTarget", target);
        disconnect.DynamicInvoke("late disconnect");
        Assert((bool)Call(coop, "OwnsDedicatedSession", client, target, second) &&
            (bool)Call(attempts, "IsCurrent", second), "callbacks of A left B untouched");
    });

    private static void VerifyDedicatedPreSceneTimeout()
    {
        double clock = 0;
        var join = new DedicatedJoinAttempt(() => clock);
        var retry = new AutoReconnectController();
        var target = new JoinTarget(JoinTransport.Lan, "127.0.0.1", 7777, "Player", isDedicated: true);
        retry.Arm(target, 2, 1, clock);
        clock = 1;
        Assert(retry.Tick(clock, out var initial) && initial.SameHost(target), "the first attempt must use the original target");
        long oldAttempt = retry.AttemptTicket;
        long first = join.Begin();
        join.AwaitSpawnGrant();
        Assert(join.TryRequestScene() && !join.TryRequestScene(), "the native load must be requested once");
        clock = 15.99;
        Assert(join.DeadlineFailure() == null && retry.WaitingForResult, "the native load window ended too early");
        clock = 16;
        string failure = join.DeadlineFailure();
        Assert(failure != null, "an absent native scene must time out even if the socket remains open");
        var firstResult = join.End(first, DedicatedJoinOutcome.TimedOut, failure);
        Assert(firstResult.HasValue && firstResult.Value.Phase == DedicatedJoinPhase.AwaitingSceneStart &&
            retry.OnAttemptFailed(clock), "the pre-scene terminal result must schedule the next retry");
        Assert(join.End(first, DedicatedJoinOutcome.Failed, "late disconnect") == null &&
            !retry.OnAttemptFailed(clock) && retry.Active && !retry.WaitingForResult,
            "a duplicate failure cannot consume or re-arm the pending retry");
        clock = 17;
        Assert(retry.Tick(clock, out var next) && next.SameHost(target) && retry.Attempt == 2 &&
            !retry.IsCurrentAttempt(oldAttempt), "timeout stalled automatic retry or allowed its old continuation");

        long second = join.Begin();
        join.AwaitSpawnGrant();
        clock = 62;
        Assert(join.DeadlineFailure() != null, "a live link without a spawn grant must not wait forever");
        Assert(join.End(second, DedicatedJoinOutcome.TimedOut, join.DeadlineFailure()).HasValue &&
            !retry.OnAttemptFailed(clock) && !retry.Active, "the retry cap must remain in force");
        long manual = join.Begin();
        Assert(join.IsCurrent(manual) && manual != second, "manual Retry must start a fresh ticket after timeout/exhaustion");
        Assert(join.End(manual, DedicatedJoinOutcome.Cancelled, "cancelled").HasValue, "manual Retry can be cancelled");
    }

    private static void VerifyScopedSpawnGrantTimeout()
    {
        double clock = 0;
        var attempt = new DedicatedJoinAttempt(() => clock);
        attempt.Begin();
        attempt.AwaitSpawnGrant(scoped: true);
        clock = 2 * ScopedJoinTiming.SceneApplyMs / 1000.0;
        Assert(attempt.DeadlineFailure() == null, "two slow scoped predecessors fit inside the client window");
        attempt.AwaitSpawnGrant(scoped: true);
        clock = ScopedJoinTiming.ReadyQueueWaitMs / 1000.0 + 4.9;
        Assert(attempt.DeadlineFailure() == null, "the server's waiting budget has a little delivery margin");
        clock = ScopedJoinTiming.ReadyQueueWaitMs / 1000.0 + 5;
        Assert(attempt.DeadlineFailure() != null, "a repeat cannot renew the original bounded queue wait");

        // Every phase between SpawnGrant and JoinApplied used to its last moment still fits the server's wait.
        double granted = clock = 1000;
        attempt = new DedicatedJoinAttempt(() => clock);
        long slow = attempt.Begin();
        attempt.AwaitSpawnGrant(scoped: true);
        Assert(attempt.TryRequestScene(), "scene requested");
        clock += 14.9;
        Assert(attempt.DeadlineFailure() == null, "slow scene start");
        attempt.SceneStarted(slow);
        clock += 59.9;
        Assert(attempt.DeadlineFailure() == null && attempt.SceneLoaded(slow), "slow scene load");
        clock += 44.9;
        Assert(attempt.DeadlineFailure() == null && attempt.TryApplyCatchUp(slow, null, null), "slow catch-up");
        Assert((clock - granted) * 1000 < ScopedJoinTiming.SceneApplyMs, "the server gave up while the client was still loading");
    }

    private static void VerifyWorldChangedJoin()
    {
        Assert(AutoReconnectController.ShouldJoinAgain(true, true, false) &&
            !AutoReconnectController.ShouldJoinAgain(false, true, false) && // any other failure is shown to the player
            !AutoReconnectController.ShouldJoinAgain(true, false, false) &&
            !AutoReconnectController.ShouldJoinAgain(true, true, true), "only a joining guest of a changed world joins again");
        double clock = 0;
        var retry = new AutoReconnectController();
        var target = new JoinTarget(JoinTransport.Lan, "example.test", 7777, "Player", isDedicated: true);
        retry.Arm(target, AutoReconnectController.FreshJoinAttempts, 1, clock, AutoReconnectController.WorldChanged);
        Assert(retry.Lead == AutoReconnectController.WorldChanged, "the countdown names the real cause");
        for (int attempt = 1; attempt <= 3; attempt++)
        {
            clock += 1;
            Assert(retry.Tick(clock, out _) && retry.OnAttemptFailed(clock) == (attempt < 3), "three fresh joins at most");
        }
        Assert(!retry.Active, "a world that never settles ends in the ordinary failure screen");
        retry.Arm(target, 2, 1, clock);
        Assert(retry.Lead == AutoReconnectController.ConnectionLost, "a later drop is described as a drop");

        using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Entry(string type, string method) => asm.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == method);
        int Call(MethodDefinition m, string name, int from = 0) => m.Body.Instructions.ToList()
            .FindIndex(from, i => i.Operand is MethodReference c && c.Name == name);
        var fresh = Entry("DedicatedClientSession", "RequireFreshScopedBootstrap");
        Assert(Call(fresh, "set_WorldChangedDuringJoin") >= 0 && Call(fresh, "set_WorldChangedDuringJoin") < Call(fresh, "EndLink") &&
            Call(Entry("DedicatedClientSession", "ResetPerConnectSessionFields"), "set_WorldChangedDuringJoin") >= 0,
            "the cause is known before the failure is reported and belongs to one connection");
        var lost = Entry("CoopBehaviour", "HandleDedicatedDisconnected");
        int again = Call(lost, "ShouldJoinAgain");
        Assert(again > Call(lost, "ReportFailedReconnectAttempt") && Call(lost, "Arm", again) > again,
            "a running retry keeps its own limit; only a first join arms a new one");
    }

    private static void VerifyDedicatedPreBarrierDrop()
    {
        double clock = 10;
        var join = new DedicatedJoinAttempt(() => clock);
        var retry = new AutoReconnectController();
        var target = new JoinTarget(JoinTransport.Lan, "example.test", 7777, "Player", isDedicated: true);
        retry.Arm(target, 2, 1, clock);
        uint[] required = { 7, 8, 9 };
        var arrived = new HashSet<uint> { 7, 9 };

        for (int attempt = 1; attempt <= 2; attempt++)
        {
            clock += 1;
            Assert(retry.Tick(clock, out _) && retry.Attempt == attempt, "retry count regressed");
            long ticket = join.Begin();
            Assert(join.TryRequestScene(), "spawn grant was not accepted");
            join.SceneStarted(ticket);
            Assert(join.SceneLoaded(ticket) && join.HasScene && !join.SceneLoaded(ticket),
                "native scene readiness is provisional and idempotent");
            Assert(!join.TryApplyCatchUp(ticket, required, arrived) &&
                !join.End(ticket, DedicatedJoinOutcome.Ready, "").HasValue,
                "generation must not become a playing session without its last barrier");
            var ended = join.End(ticket, DedicatedJoinOutcome.Failed, "link lost");
            Assert(ended.HasValue && ended.Value.Phase == DedicatedJoinPhase.CatchingUp, "loss during catch-up must end the current attempt");
            Assert(!join.TryApplyCatchUp(ticket, required, new HashSet<uint>(required)), "late barrier must not revive the attempt");
            Assert(retry.OnAttemptFailed(clock) == (attempt < 2), "disconnect during catch-up must count as a retry failure");
            if (attempt < 2)
            {
                retry.Arm(target, 10, 1, clock);
                Assert(retry.Attempt == 1 && retry.MaxAttempts == 2, "a duplicate loss must not arm a new cycle");
            }
        }
        Assert(!retry.Active, "two scene-created disconnects must exhaust two retries");

        long successful = join.Begin();
        Assert(join.TryRequestScene() && join.SceneLoaded(successful), "in-place path reports the same scene boundary");
        Assert(join.TryApplyCatchUp(successful, required, new HashSet<uint>(required)) && join.IsApplyingCatchUp &&
            !join.TryApplyCatchUp(successful, required, new HashSet<uint>(required)), "barriers must apply exactly once");
        Assert(join.End(successful, DedicatedJoinOutcome.Ready, "").HasValue && !join.IsApplyingCatchUp &&
            !join.End(successful, DedicatedJoinOutcome.Failed, "duplicate").HasValue,
            "only the completed catch-up may report success");
        retry.Arm(target, 2, 1, clock);
        Assert(retry.Active && retry.Attempt == 0, "a future post-ready loss can start a new budget");
    }

    private static void VerifyDedicatedScopedLiveGrant()
    {
        double clock = 0;
        var join = new DedicatedJoinAttempt(() => clock);
        long old = join.Begin();
        Assert(join.TryRequestScene() && join.SceneLoaded(old) && join.TryApplyCatchUp(old, null, null) &&
            join.RequestLiveGrant(old) && join.HasScene && !join.IsApplyingCatchUp &&
            !join.End(old, DedicatedJoinOutcome.Ready, "").HasValue,
            "projection cannot finish or enable writes before negotiated server grant");
        clock = 30;
        Assert(join.DeadlineFailure() != null &&
            join.End(old, DedicatedJoinOutcome.TimedOut, join.DeadlineFailure()).HasValue,
            "missing server grant must finish the current attempt");
        long next = join.Begin();
        Assert(join.TryRequestScene() && join.SceneLoaded(next) && join.TryApplyCatchUp(next, null, null) &&
            join.RequestLiveGrant(next) && !join.AcceptLiveGrant(old) && join.AcceptLiveGrant(next) &&
            join.End(next, DedicatedJoinOutcome.Ready, "").HasValue && !join.AcceptLiveGrant(next),
            "old grant is ignored; the current grant yields one success");

        using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Entry(string type, string method) => asm.MainModule.Types.Single(t => t.Name == type)
            .Methods.Single(m => m.Name == method);
        int Call(MethodDefinition m, string name) => m.Body.Instructions.ToList()
            .FindIndex(i => i.Operand is MethodReference c && c.Name == name);
        var apply = Entry("DedicatedClientSession", "TryApplyScopedJoin");
        var finish = Entry("DedicatedClientSession", "FinishScopedGrant");
        Assert(Call(apply, "ReplayScoped") >= 0 && Call(apply, "ReplayScoped") < Call(apply, "RequestLiveGrant") &&
            Call(apply, "RequestLiveGrant") < Call(apply, "Send") && Call(apply, "ReportJoinResult") < 0,
            "Unity packet entry point projects all current prefix handlers before typed Applied, without UI success");
        Assert(Call(finish, "AcceptLiveGrant") >= 0 && Call(finish, "AcceptLiveGrant") < Call(finish, "ReplayScoped") &&
            Call(finish, "ReplayScoped") < Call(finish, "ReportJoinResult") &&
            Call(finish, "ReportJoinResult") < Call(finish, "IsPublishedJoin") &&
            Call(finish, "IsPublishedJoin") < Call(finish, "FlushDeferredDedicatedBeltConsumes") &&
            Call(Entry("CoopBehaviour", "get_IsDedicatedPlaying"), "get_HasPublishedWorldSession") >= 0 &&
            Call(Entry("SessionGateway", "SimulatesBoat"), "IsGameplayConnected") >= 0,
            "current grant, tail, then terminal success");
        Assert(Call(Entry("DedicatedClientSession", "Send"), "CanSendScopedMessage") >= 0 &&
            Call(Entry("DedicatedClientSession", "SendMarketEnvelope"), "CanSendScopedMessage") >= 0 &&
            Call(Entry("DedicatedClientSession", "Send"), "TrySendScopedPose") >= 0,
            "ordinary, market and pose send paths pass the dedicated gate");
        var engage = Entry("VesselHandoverClient", "TryActivateScopedLease");
        Assert(Call(engage, "TryPromoteScopedHandover") >= 0 &&
            Call(engage, "TryPromoteScopedHandover") < Call(engage, "RecordActivatedScopedLease"),
            "native prepared body is checked before the local authority record");
    }

    private static void VerifyScopedPendingPlaybackFence()
    {
        const ushort boat = 42;
        var scope = new CoopSessionContext();
        ushort[] self = { boat }, none = System.Array.Empty<ushort>();
        Assert(scope.ApplyBubbleAssign(1u, 10u, 2u, 2u, self, none, true), "local authority assignment applies");
        scope.ConfigureScopedLeases(true, null);
        Assert(scope.IsScopedLeasePending(boat) && scope.DrivesRemoteBoat(boat) && !scope.SimulatesBoat(boat),
            "a pending local lease must keep the near body, not expose it to horizon or native simulation");
        scope.RecordActivatedScopedLease(new LocalScopedVesselLease(System.Guid.NewGuid(), boat, 1u, 1u, 10u, 1u));
        Assert(!scope.IsScopedLeasePending(boat) && scope.SimulatesBoat(boat) && !scope.DrivesRemoteBoat(boat),
            "the exact active grant stops local holding without reopening follower playback");
        Assert(scope.ApplyBubbleAssign(1u, 11u, 3u, 2u, none, self, true) &&
            !scope.IsScopedLeasePending(boat) && scope.DrivesRemoteBoat(boat),
            "ordinary follower playback must work after a leadership change");
        scope.ConfigureScopedLeases(false, null);
        Assert(scope.DrivesRemoteBoat(boat) && !scope.IsScopedLeasePending(boat),
            "the legacy/P2P receive policy is independent of scoped staging");

        using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var boats = asm.MainModule.Types.Single(t => t.Name == "BoatSync");
        var receive = boats.Methods.Single(m => m.Name == "OnBoatState");
        var apply = boats.Methods.Single(m => m.Name == "ApplyRemote");
        var gate = boats.Methods.SingleOrDefault(m => m.Name == "HoldsScopedNearBoat");
        Assert(gate != null && IndexOfCall(gate, "IsScopedLeasePending") >= 0,
            "the actual receive gate must be scoped to locally pending authority, not every remote hull");
        Assert(IndexOfCall(receive, "HoldsScopedNearBoat") >= 0 &&
            IndexOfCall(receive, "HoldsScopedNearBoat") < IndexOfCall(receive, "EnsureClientBoat") &&
            IndexOfCall(receive, "EnsureClientBoat") < IndexOfCall(receive, "Push"),
            "an ordinary near pose delayed by the network cannot enter the staged hull's interpolation buffer");
        Assert(IndexOfCall(apply, "PinScopedNearBody") >= 0 &&
            IndexOfCall(apply, "PinScopedNearBody") < IndexOfCall(apply, "Advance") &&
            IndexOfCall(apply, "Advance") < IndexOfCall(apply, "Place") &&
            apply.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference m &&
                m.DeclaringType.Name == "NearGroupPlaybackClock" && m.Name == "Advance"),
            "a held hull keeps its staged transform while ordinary remote bodies still use the interpolator");
    }

    private static void VerifyScopedFarOwnershipTransfer()
    {
        using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var boats = asm.MainModule.Types.Single(t => t.Name == "BoatSync");
        var far = asm.MainModule.Types.Single(t => t.Name == "FarBoatRenderer");
        var freeze = boats.Methods.Single(m => m.Name == "FreezeForHandover");
        var release = far.Methods.SingleOrDefault(m => m.Name == "ReleasePhysicsForScopedNear");
        Assert(release != null && IndexOfCall(release, "Remove") >= 0 &&
            IndexOfCall(far.Methods.Single(m => m.Name == "Remove"), "RestorePhysics") >= 0,
            "near handoff must remove the old physics owner and restore its settings, not just hide its renderer");
        Assert(IndexOfCall(freeze, "get_SupportsScopedAuthorityV1") >= 0 &&
            IndexOfCall(freeze, "get_SupportsScopedAuthorityV1") < IndexOfCall(freeze, "ReleasePhysicsForScopedNear") &&
            IndexOfCall(freeze, "ReleasePhysicsForScopedNear") < IndexOfCall(freeze, "TryGetSimulatedBodyPose") &&
            IndexOfCall(freeze, "TryGetSimulatedBodyPose") < IndexOfCall(freeze, "TryClaimBody"),
            "restore Far physics before capturing or freezing the native body, only for negotiated Dedicated");
        var pin = boats.Methods.Single(m => m.Name == "PinScopedNearBody");
        Assert(IndexOfCall(pin, "FindBody") >= 0 && IndexOfCall(pin, "FindBody") < IndexOfCall(pin, "set_isKinematic") &&
            IndexOfCall(pin, "SetPositionAndRotation") < 0 && IndexOfCall(pin, "Place") < 0,
            "pending playback may reassert physics flags on the exact owned body but must not move it");
    }

    private static int IndexOfCall(MethodDefinition method, string target) =>
        method.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference call && call.Name == target);

    private static void VerifyDedicatedAttemptFencing()
    {
        double clock = 0;
        var join = new DedicatedJoinAttempt(() => clock);
        long old = join.Begin();
        Assert(join.TryRequestScene(), "request the old scene");
        Assert(join.End(old, DedicatedJoinOutcome.Cancelled, "cancel").HasValue, "one cancellation expected");
        long next = join.Begin();
        Assert(join.TryRequestScene() && !join.SceneLoaded(old) &&
            join.End(old, DedicatedJoinOutcome.TimedOut, "late timeout") == null && join.IsCurrent(next),
            "old native callbacks and timeout cannot mutate the next attempt");
        join.SceneStarted(next);
        clock = 60;
        Assert(join.DeadlineFailure() == "Dedicated world load timed out.", "native loading itself has a finite window");
        Assert(join.End(next, DedicatedJoinOutcome.TimedOut, join.DeadlineFailure()).HasValue, "native timeout result missing");
        long catchup = join.Begin();
        Assert(join.TryRequestScene() && join.SceneLoaded(catchup), "the next scene is staged");
        clock = 105;
        Assert(join.DeadlineFailure() == "Dedicated world synchronization timed out after loading.",
            "live link waiting on a missing barrier must still terminate");

        using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var coop = asm.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            var session = asm.MainModule.Types.Single(t => t.Name == "DedicatedClientSession");
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            MethodDefinition Entry(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);
            int CallIndex(MethodDefinition m, string name) => m.Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference call && call.Name == name);
            var loader = coop.NestedTypes.Single(t => t.Name.StartsWith("<LoadDedicatedBootstrapWorld>"));
            var moveNext = Entry(loader, "MoveNext");
            Assert(Calls(Entry(coop, "StartDedicatedWorldLoad"), "get_JoinTicket") &&
                Calls(moveNext, "OwnsDedicatedAttempt") && Calls(moveNext, "IsCurrentJoin") && Calls(moveNext, "NotifyWorldSceneStarted") &&
                Calls(moveNext, "NotifyWorldSceneLoaded") && !Calls(moveNext, "CommitStagedLoadFile") &&
                !moveNext.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_clientCoopWorldLoaded"),
                "the actual native load coroutine reports progress by ticket; it must not commit success");
            var poll = Entry(session, "PollAndTick");
            var end = Entry(session, "EndLink");
            Assert(Calls(poll, "DeadlineFailure") && Calls(poll, "EndLink") &&
                Calls(end, "End") && Calls(end, "ReportJoinResult") &&
                Calls(Entry(session, "Stop"), "End") && Calls(Entry(session, "Stop"), "ReportJoinResult"),
                "timeouts, disconnections and cancellation must use the same terminal gate");
            var applying = Entry(session, "IsApplyingJoinCatchUp");
            Assert(Calls(Entry(coop, "OnGameMessage"), "IsApplyingJoinCatchUp") &&
                Calls(applying, "get_IsApplyingCatchUp") && Calls(applying, "IsServerPeer"),
                "only the current Dedicated peer's validated catch-up projection bypasses the warm join gate");
            var onResult = Entry(coop, "HandleDedicatedJoinFinished");
            var complete = Entry(coop, "CompleteDedicatedJoin");
            var disconnected = Entry(coop, "HandleDedicatedDisconnected");
            Assert(Calls(Entry(session, "TryCompleteCatchUp"), "TryApplyCatchUp") &&
                Calls(onResult, "CompleteDedicatedJoin") && Calls(onResult, "HandleDedicatedDisconnected") &&
                Calls(complete, "CommitStagedLoadFile") &&
                CallIndex(complete, "OnGuestWorldLoaded") > CallIndex(complete, "CommitStagedLoadFile") &&
                CallIndex(disconnected, "ReportFailedReconnectAttempt") >= 0 &&
                CallIndex(disconnected, "ReportFailedReconnectAttempt") < CallIndex(disconnected, "Arm"),
                "the ready callback alone promotes the world and pending failures are counted before ever arming a new budget");
        }
    }
}
