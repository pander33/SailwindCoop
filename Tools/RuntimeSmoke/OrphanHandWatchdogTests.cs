using System;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

public static class OrphanHandWatchdogTests
{
    private const byte Healthy = 0;
    private const byte PruneOnly = 1;
    private const byte Strike = 2;
    private const byte SynthesizeDrop = 3;

    public static void Run(Action<string, Action> test)
    {
        test("orphan hand watchdog: global CanRun gate requires connected playing non-loading session with net id", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.OrphanHandWatchdogPolicy");
                var canRun = policy?.GetMethod("CanRun", BindingFlags.Static | BindingFlags.NonPublic);
                Require(canRun != null, "OrphanHandWatchdogPolicy.CanRun missing");
                bool Check(bool connected, bool playing, bool loading, uint netId) =>
                    (bool)canRun.Invoke(null, new object[] { connected, playing, loading, netId });

                Require(Check(true, true, false, 7u), "connected playing non-loading peer with netId should run");
                Require(!Check(false, true, false, 7u), "disconnected session must pause watchdog");
                Require(!Check(true, false, false, 7u), "not playing must pause watchdog");
                Require(!Check(true, true, true, 7u), "currentlyLoading must pause watchdog");
                Require(!Check(true, true, false, 0u), "zero localNetId must pause watchdog");
            }));

        test("orphan hand watchdog: leader drop kinematic safety policy respects recovery, sleep, shipyard, and item guards", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.OrphanHandWatchdogPolicy");
                var check = policy?.GetMethod("ShouldReleaseLeaderDropToVanilla", BindingFlags.Static | BindingFlags.NonPublic);
                Require(check != null, "OrphanHandWatchdogPolicy.ShouldReleaseLeaderDropToVanilla missing");
                bool ReleaseToVanilla(
                    bool ignoreSuppressed = false,
                    bool sold = true, bool nailed = false, bool attached = false, bool holdsSleepingCargo = false,
                    bool playing = true, bool currentlyLoading = false, bool recovering = false,
                    bool sleeping = false, bool inBed = false, bool inShipyard = false,
                    float kinematicItemsTimer = 0f) =>
                    (bool)check.Invoke(null, new object[]
                    {
                        ignoreSuppressed, sold, nailed, attached, holdsSleepingCargo,
                        playing, currentlyLoading, recovering, sleeping, inBed, inShipyard, kinematicItemsTimer
                    });

                Require(!ReleaseToVanilla(), "ordinary playing leader drop of a free sold item may unlock physics");
                Require(ReleaseToVanilla(ignoreSuppressed: true), "forced/suppressed leader drop must release to vanilla kinematic");
                Require(ReleaseToVanilla(recovering: true), "leader drop during GameState.recovering must stay kinematic");
                Require(ReleaseToVanilla(playing: false), "leader drop when !playing must stay kinematic");
                Require(ReleaseToVanilla(currentlyLoading: true), "leader drop during loading must stay kinematic");
                Require(ReleaseToVanilla(sleeping: true), "leader drop while sleeping must stay kinematic");
                Require(ReleaseToVanilla(inBed: true), "leader drop while inBed must stay kinematic");
                Require(ReleaseToVanilla(inShipyard: true), "leader drop in shipyard must stay kinematic");
                Require(ReleaseToVanilla(kinematicItemsTimer: 0.25f), "leader drop during kinematicItemsTimer must stay kinematic");
                Require(ReleaseToVanilla(sold: false), "leader drop of unsold item must stay kinematic");
                Require(ReleaseToVanilla(nailed: true), "leader drop of nailed item must stay kinematic");
                Require(ReleaseToVanilla(attached: true), "leader drop of attached item must stay kinematic");
                Require(ReleaseToVanilla(holdsSleepingCargo: true), "leader drop of sleeping cargo must stay kinematic");
            }));

        test("orphan hand watchdog: strike threshold, min duration, and reset when held again", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var watchdogType = asm.GetType("SailwindCoop.Sync.OrphanHandWatchdog`1")
                    ?.MakeGenericType(typeof(string));
                Require(watchdogType != null, "OrphanHandWatchdog<T> missing");
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var beginSweep = watchdogType.GetMethod("BeginSweep", flags);
                var observe = watchdogType.GetMethod("Observe", flags);
                var endSweep = watchdogType.GetMethod("EndSweep", flags);
                var getStrikes = watchdogType.GetMethod("GetStrikes", flags);
                var trackedCount = watchdogType.GetProperty("TrackedCount", flags);
                Require(beginSweep != null && observe != null && endSweep != null && getStrikes != null && trackedCount != null,
                    "OrphanHandWatchdog<T> members missing");

                var w = Activator.CreateInstance(watchdogType);
                byte ObserveOrphan(string key, float dt,
                    bool destroyed = false, bool pointerHeld = false, bool hasHeld = false,
                    bool inBelt = false, bool pendingTransition = false, bool pendingDrop = false,
                    uint holder = 42u, uint local = 42u, bool inContainer = false)
                {
                    beginSweep.Invoke(w, null);
                    byte d = Convert.ToByte(observe.Invoke(w, new object[]
                    {
                        key, dt, destroyed, pointerHeld, hasHeld,
                        inBelt, pendingTransition, pendingDrop,
                        holder, local, inContainer
                    }));
                    endSweep.Invoke(w, null);
                    return d;
                }

                // 3 consecutive 15Hz ticks (~0.067s each -> 0.201s >= 0.18s) synthesize drop on tick 3.
                Require(ObserveOrphan("lantern", 0.067f) == Strike && (int)getStrikes.Invoke(w, new object[] { "lantern" }) == 1,
                    "tick 1 should record strike 1");
                Require(ObserveOrphan("lantern", 0.067f) == Strike && (int)getStrikes.Invoke(w, new object[] { "lantern" }) == 2,
                    "tick 2 should record strike 2");
                Require(ObserveOrphan("lantern", 0.067f) == SynthesizeDrop &&
                    (int)getStrikes.Invoke(w, new object[] { "lantern" }) == 0 &&
                    (int)trackedCount.GetValue(w) == 0,
                    "tick 3 meeting strike + duration threshold must synthesize drop and clear entry");

                // Single huge hitch frame (dt = 1.0s) must NOT trigger before StrikeThreshold consecutive ticks.
                Require(ObserveOrphan("compass", 1.0f) == Strike, "single hitch frame must not synthesize drop");
                Require(ObserveOrphan("compass", 0.067f) == Strike, "second tick still below 3-strike threshold");
                // Becoming held again resets strikes back to 0.
                Require(ObserveOrphan("compass", 0.067f, pointerHeld: true) == Healthy &&
                    (int)getStrikes.Invoke(w, new object[] { "compass" }) == 0,
                    "re-acquiring pointer hold must reset strikes");
                Require(ObserveOrphan("compass", 0.067f) == Strike &&
                    (int)getStrikes.Invoke(w, new object[] { "compass" }) == 1,
                    "subsequent orphan observation must start fresh from strike 1");
                Require(ObserveOrphan("compass", 0.067f, hasHeld: true) == Healthy &&
                    (int)getStrikes.Invoke(w, new object[] { "compass" }) == 0,
                    "non-null item.held must reset strikes");

                // High-Hz rapid ticks (tiny dt) must wait until MinOrphanSeconds elapses even after 3 strikes.
                Require(ObserveOrphan("mug", 0.02f) == Strike, "high-Hz tick 1");
                Require(ObserveOrphan("mug", 0.02f) == Strike, "high-Hz tick 2");
                Require(ObserveOrphan("mug", 0.02f) == Strike, "high-Hz tick 3 (0.06s) must wait for min elapsed window");
                Require(ObserveOrphan("mug", 0.15f) == SynthesizeDrop, "once min elapsed window is reached, synthesize drop");
            }));

        test("orphan hand watchdog: belt, pending transitions, pending drop, foreign holder, containers, and Clear/EndSweep", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var watchdogType = asm.GetType("SailwindCoop.Sync.OrphanHandWatchdog`1")
                    ?.MakeGenericType(typeof(string));
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                var beginSweep = watchdogType.GetMethod("BeginSweep", flags);
                var observe = watchdogType.GetMethod("Observe", flags);
                var endSweep = watchdogType.GetMethod("EndSweep", flags);
                var forget = watchdogType.GetMethod("Forget", flags);
                var clear = watchdogType.GetMethod("Clear", flags);
                var getStrikes = watchdogType.GetMethod("GetStrikes", flags);
                var trackedCount = watchdogType.GetProperty("TrackedCount", flags);

                var w = Activator.CreateInstance(watchdogType);
                byte Step(string key, float dt,
                    bool destroyed = false, bool pointerHeld = false, bool hasHeld = false,
                    bool inBelt = false, bool pendingTransition = false, bool pendingDrop = false,
                    uint holder = 9u, uint local = 9u, bool inContainer = false)
                {
                    return Convert.ToByte(observe.Invoke(w, new object[]
                    {
                        key, dt, destroyed, pointerHeld, hasHeld,
                        inBelt, pendingTransition, pendingDrop,
                        holder, local, inContainer
                    }));
                }

                // Build up 2 strikes on an item, then verify every legitimate exclusion clears strikes without Drop.
                void ArmTwoStrikes(string key)
                {
                    for (int i = 0; i < 2; i++)
                    {
                        beginSweep.Invoke(w, null);
                        Require(Step(key, 0.07f) == Strike, "expected strike while arming " + key);
                        endSweep.Invoke(w, null);
                    }
                    Require((int)getStrikes.Invoke(w, new object[] { key }) == 2, "expected 2 armed strikes on " + key);
                }

                ArmTwoStrikes("belt");
                beginSweep.Invoke(w, null);
                Require(Step("belt", 0.07f, inBelt: true) == Healthy, "belted item must be Healthy");
                endSweep.Invoke(w, null);
                Require((int)getStrikes.Invoke(w, new object[] { "belt" }) == 0, "belted item must clear strikes");

                ArmTwoStrikes("pending-transition");
                beginSweep.Invoke(w, null);
                Require(Step("pending-transition", 0.07f, pendingTransition: true) == Healthy,
                    "belt projection / withdrawal / local claimed / pending held must be Healthy");
                endSweep.Invoke(w, null);
                Require((int)getStrikes.Invoke(w, new object[] { "pending-transition" }) == 0,
                    "pending transition must clear strikes");

                ArmTwoStrikes("pending-drop");
                beginSweep.Invoke(w, null);
                Require(Step("pending-drop", 0.07f, pendingDrop: true) == Healthy,
                    "PendingDrop must be Healthy and never double-drop");
                endSweep.Invoke(w, null);

                ArmTwoStrikes("foreign-holder");
                beginSweep.Invoke(w, null);
                Require(Step("foreign-holder", 0.07f, holder: 12u, local: 9u) == Healthy,
                    "item owned by another net id must be Healthy");
                endSweep.Invoke(w, null);

                ArmTwoStrikes("already-free");
                beginSweep.Invoke(w, null);
                Require(Step("already-free", 0.07f, holder: 0u, local: 9u) == Healthy,
                    "item with HolderNetId == 0 must not synthesize drop");
                endSweep.Invoke(w, null);

                // Container / cart / stove / hook and destroyed items must PruneOnly (never SynthesizeDrop).
                ArmTwoStrikes("in-crate");
                beginSweep.Invoke(w, null);
                Require(Step("in-crate", 0.07f, inContainer: true) == PruneOnly,
                    "container/cart/stove item must return PruneOnly");
                endSweep.Invoke(w, null);
                Require((int)getStrikes.Invoke(w, new object[] { "in-crate" }) == 0, "pruned container item must clear strikes");

                ArmTwoStrikes("destroyed");
                beginSweep.Invoke(w, null);
                Require(Step("destroyed", 0.07f, destroyed: true) == PruneOnly,
                    "destroyed item must return PruneOnly");
                endSweep.Invoke(w, null);

                // EndSweep prunes entries that disappeared from _localHeld; Forget and Clear wipe tracked strikes.
                ArmTwoStrikes("vanished");
                beginSweep.Invoke(w, null);
                endSweep.Invoke(w, null);
                Require((int)getStrikes.Invoke(w, new object[] { "vanished" }) == 0 && (int)trackedCount.GetValue(w) == 0,
                    "EndSweep must drop strike state for items no longer present in _localHeld");

                ArmTwoStrikes("forgotten");
                forget.Invoke(w, new object[] { "forgotten" });
                Require((int)getStrikes.Invoke(w, new object[] { "forgotten" }) == 0, "Forget must remove single item");

                ArmTwoStrikes("auth-a");
                ArmTwoStrikes("auth-b");
                Require((int)trackedCount.GetValue(w) >= 1, "expected tracked entries before Clear");
                clear.Invoke(w, null);
                Require((int)trackedCount.GetValue(w) == 0 &&
                    (int)getStrikes.Invoke(w, new object[] { "auth-a" }) == 0 &&
                    (int)getStrikes.Invoke(w, new object[] { "auth-b" }) == 0,
                    "Clear must wipe all strike state on session reset / authority change");
            }));

        test("orphan hand watchdog IL: NotifyDrop keeps Suppressed guard, NotifyForcedLocalDrop bypasses via NotifyDropCore", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync = dll.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var probe = dll.MainModule.GetType("SailwindCoop.Sync.HeldItemProbe");
            Require(sync != null && probe != null, "ItemSync or HeldItemProbe missing from SailwindCoop.dll");

            var notifyDrop = sync.Methods.Single(m => m.Name == "NotifyDrop");
            var notifyForced = sync.Methods.Single(m => m.Name == "NotifyForcedLocalDrop");
            var notifyCore = sync.Methods.Single(m => m.Name == "NotifyDropCore");
            var sendPose = sync.Methods.Single(m => m.Name == "SendLocalHeldPose");
            var stepWatchdog = sync.Methods.Single(m => m.Name == "StepOrphanHandWatchdog");
            var clearWatchdog = sync.Methods.Single(m => m.Name == "ClearOrphanHandWatchdog");

            // 1. NotifyDrop checks InteractionContext.Suppressed and ItemOperationCapture.Absorb, releases HeldProbe,
            //    and calls NotifyDropCore(..., ignoreSuppressed: false).
            var dropOps = notifyDrop.Body.Instructions.ToList();
            int suppressedIdx = dropOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "get_Suppressed");
            int absorbIdx = dropOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "Absorb");
            int releaseInDrop = dropOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "ReleaseIfHolding");
            int coreCallInDrop = dropOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "NotifyDropCore");
            Require(suppressedIdx >= 0 && absorbIdx > suppressedIdx && releaseInDrop > absorbIdx && coreCallInDrop > releaseInDrop &&
                dropOps[coreCallInDrop - 1].OpCode.Code == Code.Ldc_I4_0,
                "NotifyDrop must preserve InteractionContext.Suppressed and ItemOperationCapture.Absorb guards, release HeldProbe, and call NotifyDropCore(..., ignoreSuppressed: false)");

            // 2. NotifyForcedLocalDrop does NOT check Suppressed or Absorb, releases HeldProbe, forgets watchdog entry,
            //    and calls NotifyDropCore(..., ignoreSuppressed: true).
            var forcedOps = notifyForced.Body.Instructions.ToList();
            Require(forcedOps.All(i => (i.Operand as MethodReference)?.Name != "get_Suppressed" &&
                (i.Operand as MethodReference)?.Name != "Absorb"),
                "NotifyForcedLocalDrop must not be blocked by InteractionContext.Suppressed or ItemOperationCapture.Absorb");
            int releaseProbeIdx = forcedOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "ReleaseIfHolding");
            int forgetIdx = forcedOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "ForgetOrphanHandItem");
            int coreCallInForced = forcedOps.FindIndex(i => (i.Operand as MethodReference)?.Name == "NotifyDropCore");
            Require(releaseProbeIdx >= 0 && forgetIdx >= 0 && coreCallInForced > releaseProbeIdx &&
                forcedOps[coreCallInForced - 1].OpCode.Code == Code.Ldc_I4_1,
                "NotifyForcedLocalDrop must release HeldProbe before calling NotifyDropCore(..., ignoreSuppressed: true)");

            // 3. NotifyDropCore handles both member (MoveProxyToItem + Drop + ForcedHandDrop.InProgress/recovering vel guard)
            //    and leader (itemRigidbodyC + wallAttachment puppet detection + ShouldReleaseLeaderDropToVanilla +
            //    EnsureDynamicColTimer + kinematic MoveProxyToItem with preserveCollisionMode).
            var coreOps = notifyCore.Body.Instructions.ToList();
            var leaderMoveCalls = coreOps.Where(i =>
                i.Operand is MethodReference mr && mr.Name == "MoveProxyToItem" &&
                i.Previous != null && i.Previous.OpCode.Code == Code.Ldc_I4_1).ToList();
            Require(coreOps.Any(i => (i.Operand as MethodReference)?.Name == "IsBubbleMember") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "get_InProgress") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "MoveProxyToItem") &&
                coreOps.Any(i => (i.Operand as FieldReference)?.Name == "recovering") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "IsBubbleLeader") &&
                coreOps.Any(i => (i.Operand as FieldReference)?.Name == "itemRigidbodyC") &&
                coreOps.All(i => (i.Operand as MethodReference)?.Name != "GetItemRigidbody") &&
                coreOps.Any(i => (i.Operand as FieldReference)?.Name == "PuppetApplied") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "get_detectCollisions") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "ShouldReleaseLeaderDropToVanilla") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "EnsureDynamicColTimer") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "SetHolder") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "SetPuppet") &&
                coreOps.Any(i => (i.Operand as MethodReference)?.Name == "BuildState") &&
                leaderMoveCalls.Count >= 1,
                "NotifyDropCore must support both member and bubble-leader drop paths with ForcedHandDrop.InProgress, safe itemRigidbodyC, wallAttachment puppet detection, EnsureDynamicColTimer, and kinematic safety");

            // 4. SendLocalHeldPose invokes StepOrphanHandWatchdog.
            Require(sendPose.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == "StepOrphanHandWatchdog"),
                "SendLocalHeldPose must invoke StepOrphanHandWatchdog");

            // 5. StepOrphanHandWatchdog checks CanRun, exclusions, and synthesizes via NotifyForcedLocalDrop.
            var stepOps = stepWatchdog.Body.Instructions.ToList();
            Require(stepOps.Any(i => (i.Operand as MethodReference)?.Name == "CanRun") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "InPersonalInventory") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "IsBeltProjectionPending") &&
                stepOps.Any(i => (i.Operand as FieldReference)?.Name == "_pendingBeltWithdrawals") &&
                stepOps.Any(i => (i.Operand as FieldReference)?.Name == "_pendingHeldItem") &&
                stepOps.Any(i => (i.Operand as FieldReference)?.Name == "_localClaimed") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "CrateIdOf") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "CargoPortOf") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "InStove") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "GetCurrentBox") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "GetCurrentInventorySlot") &&
                stepOps.Any(i => (i.Operand as FieldReference)?.Name == "inStove") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "IsHung") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "get_PendingDrop") &&
                stepOps.Any(i => (i.Operand as MethodReference)?.Name == "NotifyForcedLocalDrop"),
                "StepOrphanHandWatchdog must enforce all exclusions (including GetCurrentBox/GetCurrentInventorySlot/inStove/IsHung) and recover via NotifyForcedLocalDrop");

            // 6. ClearOrphanHandWatchdog is internal and clears _orphanHandWatchdog.
            Require(clearWatchdog.IsAssembly &&
                clearWatchdog.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == "Clear"),
                "ClearOrphanHandWatchdog must be internal and clear watchdog state");

            // 7. HeldItemProbe has ReleaseIfHolding and Release re-aligns the puppet proxy via Place.
            var releaseIfHolding = probe.Methods.Single(m => m.Name == "ReleaseIfHolding");
            var release = probe.Methods.Single(m => m.Name == "Release");
            Require(releaseIfHolding.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == "Release") &&
                release.Body.Instructions.Any(i => (i.Operand as MethodReference)?.Name == "Place"),
                "HeldItemProbe.ReleaseIfHolding must delegate to Release and Release must re-align dropped puppet proxies via Place");
        });
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }
}
