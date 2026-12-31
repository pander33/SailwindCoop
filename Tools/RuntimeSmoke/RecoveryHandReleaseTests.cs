using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

public static class RecoveryHandReleaseTests
{
    public static void Run() => Run((name, body) => body());

    public static void Run(Action<string, Action> test)
    {
        test("forced hand drop policy: resolves silent, hook-notified, and suppressed-fallback modes", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.ForcedHandDropPolicy");
                Require(policy != null, "SailwindCoop.Sync.ForcedHandDropPolicy missing");

                var resolve = policy.GetMethod("ResolveDropMode", BindingFlags.Static | BindingFlags.NonPublic);
                var wrapRemote = policy.GetMethod("ShouldWrapRemoteApply", BindingFlags.Static | BindingFlags.NonPublic);
                var fallback = policy.GetMethod("ShouldInvokeSuppressedFallback", BindingFlags.Static | BindingFlags.NonPublic);
                var vesselItem = policy.GetMethod("ShouldDropVesselHeldItem", BindingFlags.Static | BindingFlags.NonPublic);
                var preRecover = policy.GetMethod("ShouldDropOnPreRecover", BindingFlags.Static | BindingFlags.NonPublic);
                var notifyEvict = policy.GetMethod("ShouldNotifyNetworkOnEviction", BindingFlags.Static | BindingFlags.NonPublic);
                Require(resolve != null && wrapRemote != null && fallback != null &&
                        vesselItem != null && preRecover != null && notifyEvict != null,
                    "ForcedHandDropPolicy methods missing");

                // ForcedDropMode: SilentLocal = 0, NotifyThroughHooks = 1, NotifySuppressedFallback = 2
                byte Mode(bool notify, bool suppressed) =>
                    Convert.ToByte(resolve.Invoke(null, new object[] { notify, suppressed }));
                Require(Mode(false, false) == 0 && Mode(false, true) == 0 &&
                        Mode(true, false) == 1 && Mode(true, true) == 2,
                    "ResolveDropMode must map !notify -> SilentLocal, notify+!suppressed -> NotifyThroughHooks, notify+suppressed -> NotifySuppressedFallback");

                Require((bool)wrapRemote.Invoke(null, new object[] { false }) &&
                        !(bool)wrapRemote.Invoke(null, new object[] { true }),
                    "RemoteApply wrapper must only be used when notifyNetwork is false");

                Require(!(bool)fallback.Invoke(null, new object[] { false, false }) &&
                        !(bool)fallback.Invoke(null, new object[] { false, true }) &&
                        !(bool)fallback.Invoke(null, new object[] { true, false }) &&
                        (bool)fallback.Invoke(null, new object[] { true, true }),
                    "Suppressed fallback must run only when notifyNetwork && contextSuppressed");

                bool VesselDrop(bool forceAll, bool body, bool walkCol, bool anchor, bool mooring) =>
                    (bool)vesselItem.Invoke(null, new object[] { forceAll, body, walkCol, anchor, mooring });
                Require(!VesselDrop(false, false, false, false, false) &&
                        VesselDrop(true, false, false, false, false) &&
                        VesselDrop(false, true, false, false, false) &&
                        VesselDrop(false, false, true, false, false) &&
                        VesselDrop(false, false, false, true, false) &&
                        VesselDrop(false, false, false, false, true),
                    "ShouldDropVesselHeldItem must match forceAll or any vessel/anchor/mooring ownership");

                bool PreRecover(bool connected, bool hasNative, bool started) =>
                    (bool)preRecover.Invoke(null, new object[] { connected, hasNative, started });
                Require(!PreRecover(false, false, false) &&
                        !PreRecover(false, true, true) &&
                        PreRecover(true, false, false) &&
                        !PreRecover(true, true, false) &&
                        PreRecover(true, true, true),
                    "PreRecover must drop for connected legacy/host recoveries and started native rescues, never for solo or refused native rescues");

                Require((bool)notifyEvict.Invoke(null, new object[] { false }) &&
                        !(bool)notifyEvict.Invoke(null, new object[] { true }),
                    "Live gameplay evictions must notify network; bootstrap/teardown must stay silent");

                var dropType = asm.GetType("SailwindCoop.Sync.ForcedHandDrop");
                var inProgress = dropType?.GetProperty("InProgress", BindingFlags.Static | BindingFlags.NonPublic);
                Require(inProgress != null && !(bool)inProgress.GetValue(null),
                    "ForcedHandDrop.InProgress must exist and default to false at rest");
            }));

        test("forced hand drop coordinator: clears throw power, exposes ShipItem hook, and dispatches suppressed fallbacks", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var dropType = dll.MainModule.GetType("SailwindCoop.Sync.ForcedHandDrop");
            Require(dropType != null, "SailwindCoop.Sync.ForcedHandDrop missing");

            var hook = dropType.Fields.SingleOrDefault(f => f.Name == "OnSuppressedShipItemDrop");
            Require(hook != null && hook.IsStatic && hook.FieldType is GenericInstanceType git &&
                    git.ElementType.FullName == "System.Action`2" &&
                    git.GenericArguments.Count == 2 &&
                    git.GenericArguments[0].Name == "GoPointer" &&
                    git.GenericArguments[1].Name == "ShipItem",
                "ForcedHandDrop.OnSuppressedShipItemDrop must be static Action<GoPointer, ShipItem>");

            var cctor = dropType.Methods.Single(m => m.Name == ".cctor");
            Require(cctor.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "currentThrowPower") &&
                    cctor.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldstr && (string)i.Operand == "inRangeOfWall"),
                "ForcedHandDrop must cache GoPointer.currentThrowPower and ShipItem.inRangeOfWall FieldInfos");

            var dropPtr = dropType.Methods.Single(m => m.Name == "DropPointerItem");
            var dropPtrOps = dropPtr.Body.Instructions.ToList();
            int wallResetIdx = dropPtrOps.FindIndex(i => i.Operand is FieldReference f && f.Name == "ShipItemInRangeOfWallField");
            int firstReleaseIdx = dropPtrOps.FindIndex(i => i.Operand is MethodReference m && m.Name == "ReleasePointerLocal");
            int depthStoreIdx = dropPtrOps.FindIndex(i => i.OpCode.Code == Code.Stsfld && i.Operand is FieldReference f && f.Name == "_inProgressDepth");
            bool decrementsDepthInFinally = dropPtr.Body.ExceptionHandlers.Any(h =>
                h.HandlerType == ExceptionHandlerType.Finally &&
                dropPtrOps.Skip(dropPtrOps.IndexOf(h.HandlerStart))
                    .Take(Math.Max(0, dropPtrOps.IndexOf(h.HandlerEnd) - dropPtrOps.IndexOf(h.HandlerStart)))
                    .Any(i => i.OpCode.Code == Code.Stsfld && i.Operand is FieldReference f && f.Name == "_inProgressDepth"));
            Require(Calls(dropPtr, "ResolveDropMode") &&
                    Calls(dropPtr, "get_Suppressed") &&
                    Calls(dropPtr, "SetValue") &&
                    Calls(dropPtr, "Begin") &&
                    Calls(dropPtr, "ReleasePointerLocal") &&
                    Calls(dropPtr, "NotifySuppressedDrop") &&
                    wallResetIdx >= 0 && firstReleaseIdx > wallResetIdx &&
                    depthStoreIdx >= 0 && depthStoreIdx < firstReleaseIdx &&
                    decrementsDepthInFinally,
                "DropPointerItem must zero throw power, clear ShipItem.inRangeOfWall before OnDrop/DropItem, guard _inProgressDepth in try/finally, branch on ForcedHandDropPolicy.ResolveDropMode, and invoke suppressed fallback");

            var itemPatches = dll.MainModule.GetType("SailwindCoop.Sync.ItemPatches");
            var preDrop = itemPatches.Methods.Single(m => m.Name == "PreDrop");
            var preDropOps = preDrop.Body.Instructions.ToList();
            int inProgIdx = preDropOps.FindIndex(i => i.Operand is MethodReference mr &&
                mr.DeclaringType.Name == "ForcedHandDrop" && mr.Name == "get_InProgress");
            int surfIdx = preDropOps.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "IsSurfacePlacement");
            Require(inProgIdx >= 0 && surfIdx > inProgIdx,
                "ItemPatches.PreDrop must gate IsSurfacePlacement with !ForcedHandDrop.InProgress");

            var releaseLocal = dropType.Methods.Single(m => m.Name == "ReleasePointerLocal");
            Require(Calls(releaseLocal, "OnDrop") && Calls(releaseLocal, "DropItem") && !Calls(releaseLocal, "Begin"),
                "ReleasePointerLocal must call OnDrop and DropItem without wrapping in RemoteApply");

            var notifySuppressed = dropType.Methods.Single(m => m.Name == "NotifySuppressedDrop");
            Require(notifySuppressed.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "OnSuppressedShipItemDrop") &&
                    Calls(notifySuppressed, "ForceNotifyDrop") &&
                    notifySuppressed.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                        mr.DeclaringType.Name == "WindTotemSync" && mr.Name == "ForceNotifyOrbDrop"),
                "NotifySuppressedDrop must dispatch ShipItem hook, AnchorSync.ForceNotifyDrop, MooringSync.ForceNotifyDrop, and WindTotemSync.ForceNotifyOrbDrop");
            var forceDropTargets = notifySuppressed.Body.Instructions
                .Where(i => i.Operand is MethodReference mr && mr.Name == "ForceNotifyDrop")
                .Select(i => ((MethodReference)i.Operand).DeclaringType.Name)
                .Distinct()
                .ToList();
            Require(forceDropTargets.Contains("AnchorSync") && forceDropTargets.Contains("MooringSync"),
                "NotifySuppressedDrop must target both AnchorSync.ForceNotifyDrop and MooringSync.ForceNotifyDrop");

            var windTotemSync = dll.MainModule.GetType("SailwindCoop.Sync.WindTotemSync");
            var orbNotify = windTotemSync.Methods.Single(m => m.Name == "NotifyOrb");
            var orbForce = windTotemSync.Methods.Single(m => m.Name == "ForceNotifyOrbDrop");
            var orbCore = windTotemSync.Methods.Single(m => m.Name == "NotifyOrbCore");
            Require(Calls(orbNotify, "get_Suppressed") && Calls(orbNotify, "NotifyOrbCore") &&
                    !Calls(orbForce, "get_Suppressed") && Calls(orbForce, "NotifyOrbCore") &&
                    !Calls(orbCore, "get_Suppressed"),
                "WindTotemSync.ForceNotifyOrbDrop must bypass InteractionContext.Suppressed via NotifyOrbCore while NotifyOrb stays guarded");

            var anchorSync = dll.MainModule.GetType("SailwindCoop.Sync.AnchorSync");
            var anchorNotify = anchorSync.Methods.Single(m => m.Name == "NotifyDrop");
            var anchorForce = anchorSync.Methods.Single(m => m.Name == "ForceNotifyDrop");
            var anchorCore = anchorSync.Methods.Single(m => m.Name == "NotifyDropCore");
            Require(Calls(anchorNotify, "get_Suppressed") && Calls(anchorNotify, "NotifyDropCore") &&
                    !Calls(anchorForce, "get_Suppressed") && Calls(anchorForce, "NotifyDropCore") &&
                    !Calls(anchorCore, "get_Suppressed") &&
                    Calls(anchorCore, "SimulatesBoat") && Calls(anchorCore, "DrivesRemoteBoat"),
                "AnchorSync.ForceNotifyDrop must bypass InteractionContext.Suppressed via NotifyDropCore, guard both SimulatesBoat and DrivesRemoteBoat, and keep NotifyDrop guarded");

            var mooringSync = dll.MainModule.GetType("SailwindCoop.Sync.MooringSync");
            var mooringNotify = mooringSync.Methods.Single(m => m.Name == "NotifyCarry");
            var mooringForce = mooringSync.Methods.Single(m => m.Name == "ForceNotifyDrop");
            var mooringCore = mooringSync.Methods.Single(m => m.Name == "NotifyCarryCore");
            Require(Calls(mooringNotify, "get_Suppressed") && Calls(mooringNotify, "NotifyCarryCore") &&
                    !Calls(mooringForce, "get_Suppressed") && Calls(mooringForce, "NotifyCarryCore") &&
                    !Calls(mooringCore, "get_Suppressed"),
                "MooringSync.ForceNotifyDrop must bypass InteractionContext.Suppressed via NotifyCarryCore while NotifyCarry stays guarded");
        });

        test("vessel lifecycle: DropHeldItemsForVessel removes RemoteApply wrapper and routes silent vs live callers", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var cloneMgr = dll.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");

            var dropVessel = cloneMgr.Methods.Single(m => m.Name == "DropHeldItemsForVessel");
            bool resolvesWalkCol = dropVessel.Body.Instructions.Any(i =>
                    i.Operand is GenericInstanceMethod gim &&
                    gim.Name == "GetComponentInChildren" &&
                    gim.GenericArguments.Any(a => a.Name == "BoatEmbarkCollider")) &&
                dropVessel.Body.Instructions.Any(i =>
                    i.Operand is FieldReference f &&
                    f.DeclaringType.Name == "BoatEmbarkCollider" &&
                    f.Name == "walkCollider");
            Require(!Calls(dropVessel, "Begin") &&
                    !Calls(dropVessel, "DropItem") &&
                    Calls(dropVessel, "DropAllLocalHeld") &&
                    Calls(dropVessel, "DropPointerItem") &&
                    Calls(dropVessel, "ShouldDropVesselHeldItem") &&
                    resolvesWalkCol &&
                    dropVessel.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentActualBoat") &&
                    dropVessel.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentWalkCol"),
                "DropHeldItemsForVessel must not wrap DropItem in InteractionContext.Begin(RemoteApply), must resolve BoatEmbarkCollider.walkCollider when null, must check ShipItem boat membership, and must delegate to ForcedHandDrop");

            var nativeShore = cloneMgr.Methods.Single(m => m.Name == "ProjectNativeRescueShore");
            var shoreCalls = FindCalls(nativeShore, "DropHeldItemsForVessel");
            Require(shoreCalls.Count == 1 &&
                    LastBoolArg(nativeShore, shoreCalls[0]) == true &&
                    BoolArgBefore(nativeShore, shoreCalls[0], 1) == true,
                "ProjectNativeRescueShore must call DropHeldItemsForVessel(..., forceAll: true, notifyNetwork: true)");
            int shoreDropIdx = nativeShore.Body.Instructions.IndexOf(shoreCalls[0]);
            int shoreEvacIdx = nativeShore.Body.Instructions.IndexOf(FindCalls(nativeShore, "EvacuateVesselCore").Single());
            Require(shoreDropIdx < shoreEvacIdx,
                "ProjectNativeRescueShore must drop held items before evacuating/teleporting the player");

            var clearAll = cloneMgr.Methods.Single(m => m.Name == "ClearAllClones");
            var clearDestroyCalls = FindCalls(clearAll, "DestroyCloneEntry");
            Require(clearDestroyCalls.Count == 1 && LastBoolArg(clearAll, clearDestroyCalls[0]) == false,
                "ClearAllClones teardown must pass notifyNetwork: false");

            var joinReconcile = cloneMgr.Methods.Single(m => m.Name == "ReconcileJoinRefreshInPlace");
            var jrRemove = FindCalls(joinReconcile, "RemoveClone");
            var jrUnown = FindCalls(joinReconcile, "UnownAndResetVanillaVessel");
            Require(jrRemove.Count == 1 && LastBoolArg(joinReconcile, jrRemove[0]) == false &&
                    jrUnown.Count == 1 && LastBoolArg(joinReconcile, jrUnown[0]) == false,
                "ReconcileJoinRefreshInPlace must pass notifyNetwork: false to RemoveClone and UnownAndResetVanillaVessel");

            var vanillaReconcile = cloneMgr.Methods.Single(m => m.Name == "ReconcileVanillaVesselsInPlace");
            var vrUnown = FindCalls(vanillaReconcile, "UnownAndResetVanillaVessel");
            Require(vrUnown.Count == 1 && LastBoolArg(vanillaReconcile, vrUnown[0]) == false,
                "ReconcileVanillaVesselsInPlace must pass notifyNetwork: false to UnownAndResetVanillaVessel");
        });

        test("recovery and dispatch wiring: PreRecover drops before teleport, Dispatch notifies, JoinRefresh stays silent", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());

            var recovery = dll.MainModule.GetType("SailwindCoop.Sync.RecoveryPatches");
            var preRecover = recovery.Methods.Single(m => m.Name == "PreRecover");
            var dropHelper = recovery.Methods.Single(m => m.Name == "DropHeldForRecovery");
            var dropHelperCalls = FindCalls(dropHelper, "DropAllLocalHeld");
            Require(dropHelperCalls.Count == 1 && LastBoolArg(dropHelper, dropHelperCalls[0]) == true,
                "RecoveryPatches.DropHeldForRecovery must invoke ForcedHandDrop.DropAllLocalHeld(notifyNetwork: true)");

            var preRecoverOps = preRecover.Body.Instructions.ToList();
            int beginNative = preRecoverOps.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "BeginNativeRescue");
            int firstRet = preRecoverOps.FindIndex(beginNative + 1, i => i.OpCode.Code == Code.Ret);
            int nativePolicyCheck = preRecoverOps.FindIndex(beginNative + 1, i => i.Operand is MethodReference mr && mr.Name == "ShouldDropOnPreRecover");
            int nativeDropRef = preRecoverOps.FindIndex(beginNative + 1, i => i.Operand is MethodReference mr && mr.Name == "DropHeldForRecovery");
            int legacyPolicyCheck = preRecoverOps.FindIndex(firstRet + 1, i => i.Operand is MethodReference mr && mr.Name == "ShouldDropOnPreRecover");
            int legacyDropRef = preRecoverOps.FindIndex(firstRet + 1, i => i.Operand is MethodReference mr && mr.Name == "DropHeldForRecovery");
            Require(beginNative >= 0 && nativePolicyCheck > beginNative && nativeDropRef > nativePolicyCheck && nativeDropRef < firstRet &&
                    legacyPolicyCheck > firstRet && legacyDropRef > legacyPolicyCheck,
                "PreRecover must guard and invoke DropHeldForRecovery in both native rescue (after BeginNativeRescue) and legacy/host recovery paths");

            var debugTp = recovery.Methods.Single(m => m.Name == "DebugPrepareTeleport");
            var debugOps = debugTp.Body.Instructions.ToList();
            int dbgDrop = debugOps.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "DropHeldForRecovery");
            int dbgDisembark = debugOps.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "ForceDisembarkAndPlacePlayer");
            Require(dbgDrop >= 0 && dbgDisembark > dbgDrop,
                "DebugPrepareTeleport must drop held items before ForceDisembarkAndPlacePlayer");

            var forceDisembark = recovery.Methods.Single(m => m.Name == "ForceDisembarkAndPlacePlayer");
            var fdEvac = FindCalls(forceDisembark, "EvacuateAndDisembarkVessel");
            Require(fdEvac.Count == 1 && LastBoolArg(forceDisembark, fdEvac[0]) == true,
                "ForceDisembarkAndPlacePlayer must pass notifyNetwork: true");

            var dedicated = dll.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var joinRefresh = dedicated.Methods.Single(m => m.Name == "ApplyScopedRefreshSnapshot");
            var jrEvac = FindCalls(joinRefresh, "EvacuateAndDisembarkVessel");
            Require(jrEvac.Count == 1 && LastBoolArg(joinRefresh, jrEvac[0]) == false,
                "DedicatedClientSession.ApplyScopedRefreshSnapshot must pass notifyNetwork: false");

            var coop = dll.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var dispatch = coop.Methods.Single(m => m.Name == "HandleVesselLifecycleState");
            var dRemove = FindCalls(dispatch, "RemoveClone");
            var dUnown = FindCalls(dispatch, "UnownAndResetVanillaVessel");
            var dEvac = FindCalls(dispatch, "EvacuateAndDisembarkVessel");
            var dDrop = FindCalls(dispatch, "DropHeldItemsForVessel");
            Require(dRemove.Count == 1 && LastBoolArg(dispatch, dRemove[0]) == true &&
                    dUnown.Count == 1 && LastBoolArg(dispatch, dUnown[0]) == true &&
                    dEvac.Count == 2 && dEvac.All(c => LastBoolArg(dispatch, c) == true) &&
                    dDrop.Count == 1 && LastBoolArg(dispatch, dDrop[0]) == true,
                "CoopBehaviour.HandleVesselLifecycleState must pass notifyNetwork: true for all live vessel removal/recovery hand drops");
        });

        test("pass-out policy: default wakes on non-sunk boat with survival floor and reduced fee; port toggle and menu/worldBorder go to port", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var policy = asm.GetType("SailwindCoop.Sync.PassOutPolicy");
                Require(policy != null, "SailwindCoop.Sync.PassOutPolicy missing");

                var decide = policy.GetMethod("Decide", BindingFlags.Static | BindingFlags.NonPublic);
                var fee = policy.GetMethod("ComputeOnBoatPassOutFeePercent", BindingFlags.Static | BindingFlags.NonPublic);
                var floor = policy.GetMethod("ApplyWakeSurvivalFloor", BindingFlags.Static | BindingFlags.NonPublic);
                Require(decide != null && fee != null && floor != null, "PassOutPolicy methods missing");
                var loss = policy.GetMethod("SunkCargoLossChance", BindingFlags.Static | BindingFlags.NonPublic);
                Require(loss != null && (float)loss.Invoke(null, new object[] { true, 100f }) < 0f &&
                        (float)loss.Invoke(null, new object[] { false, 40f }) == 40f,
                    "a shared world must keep all sunk goods and Solo must keep the game's loss chance");
                Require(asm.GetType("SailwindCoop.Sync.RecoveryPatches")?.GetMethod("PostCargoLossChance",
                    BindingFlags.Static | BindingFlags.NonPublic) != null, "the sunk cargo loss patch is missing");
                Type reasonType = decide.GetParameters()[0].ParameterType;

                byte Decide(string reasonName, bool toPort, bool aboard, bool sunk) =>
                    Convert.ToByte(decide.Invoke(null, new object[] { Enum.Parse(reasonType, reasonName), toPort, aboard, sunk }));

                // Default mode (passOutRecoverToPort = false): needs pass-out on non-sunk boat wakes in place (1).
                Require(Decide("water", false, true, false) == 1 &&
                        Decide("food", false, true, false) == 1 &&
                        Decide("vitamins", false, true, false) == 1 &&
                        Decide("protein", false, true, false) == 1,
                    "Default mode must wake in place on non-sunk boat for all needs pass-out reasons");

                // Default mode off-boat or on sunk boat falls back to port recovery (0).
                Require(Decide("water", false, false, false) == 0 &&
                        Decide("water", false, true, true) == 0,
                    "Default mode must recover to port when off-boat or boat is sunk");

                // Explicit menu Recover Boat and WorldBorder ALWAYS recover to port (0).
                Require(Decide("requested", false, true, false) == 0 &&
                        Decide("worldBorder", false, true, false) == 0,
                    "Menu recovery and worldBorder must always recover to port");

                // Vanilla port mode (passOutRecoverToPort = true) always recovers to port (0).
                Require(Decide("water", true, true, false) == 0 &&
                        Decide("food", true, true, false) == 0,
                    "PassOutRecoverToPort=true must recover to port like vanilla");

                // Reduced fee is half of vanilla (minimum 2%).
                Require((int)fee.Invoke(null, new object[] { 5 }) == 2 &&
                        (int)fee.Invoke(null, new object[] { 10 }) == 5 &&
                        (int)fee.Invoke(null, new object[] { 15 }) == 7 &&
                        (int)fee.Invoke(null, new object[] { 20 }) == 10 &&
                        (int)fee.Invoke(null, new object[] { 0 }) == 2,
                    "On-boat pass-out fee must be half of vanilla (2/5/7/10%, min 2%)");

                // Survival floor lifts depleted values without lowering healthy ones.
                object[] needs = { 0f, 80f, 0f, 5f, 90f, 10f, 50f };
                floor.Invoke(null, needs);
                Require((float)needs[0] == 25f && (float)needs[1] == 80f && (float)needs[2] == 35f &&
                        (float)needs[3] == 25f && (float)needs[4] == 90f && (float)needs[5] == 25f && (float)needs[6] == 50f,
                    "ApplyWakeSurvivalFloor must lift depleted needs to survival floor while preserving higher values");
            }));
    }

    private static bool Calls(MethodDefinition method, string targetName)
        => method.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == targetName);

    private static List<Instruction> FindCalls(MethodDefinition method, string targetName)
        => method.Body.Instructions.Where(i => i.Operand is MethodReference mr && mr.Name == targetName).ToList();

    private static bool? LastBoolArg(MethodDefinition method, Instruction call)
        => BoolArgBefore(method, call, 0);

    private static bool? BoolArgBefore(MethodDefinition method, Instruction call, int stepsBackFromLastArg)
    {
        var cur = call.Previous;
        for (int i = 0; i < stepsBackFromLastArg && cur != null; i++)
            cur = cur.Previous;
        if (cur == null) return null;
        if (cur.OpCode.Code == Code.Ldc_I4_1) return true;
        if (cur.OpCode.Code == Code.Ldc_I4_0) return false;
        return null;
    }

    private static void Require(bool ok, string error)
    {
        if (!ok) throw new InvalidOperationException(error);
    }
}
