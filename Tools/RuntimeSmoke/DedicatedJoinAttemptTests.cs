using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Runtime;

internal static partial class Program
{
    private static void RunDedicatedJoinAttemptTests()
    {
        Test("D4a pre-scene deadline closes the attempt, preserving automatic and explicit retry", VerifyDedicatedPreSceneTimeout);
        Test("D4a scene-created disconnect before the final barrier cannot reset the retry budget", VerifyDedicatedPreBarrierDrop);
        Test("D4a attempt fencing drops stale callbacks and reports one outcome through the native and transport entry points", VerifyDedicatedAttemptFencing);
        Test("D4c scoped post-projection grant is timed, exact and the sole route to native publication", VerifyDedicatedScopedLiveGrant);
    }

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
            Call(finish, "ReplayScoped") < Call(finish, "ReportJoinResult"),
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
                Calls(moveNext, "IsCurrentJoin") && Calls(moveNext, "NotifyWorldSceneStarted") &&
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
                CallIndex(disconnected, "ReportFailedReconnectAttempt") >= 0 &&
                CallIndex(disconnected, "ReportFailedReconnectAttempt") < CallIndex(disconnected, "Arm"),
                "the ready callback alone promotes the world and pending failures are counted before ever arming a new budget");
        }
    }
}
