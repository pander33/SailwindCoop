using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class VanillaBerthResetTests
{
    public static void Run(Action<string, Action> test)
    {
        test("vanilla home pose pool: stores, retrieves, ignores non-positive indices, and clears on ClearStockRigs", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                var unityCore = AppDomain.CurrentDomain.GetAssemblies()
                    .FirstOrDefault(a => string.Equals(a.GetName().Name, "UnityEngine.CoreModule", StringComparison.OrdinalIgnoreCase))
                    ?? Assembly.Load("UnityEngine.CoreModule");
                var vec3Type = unityCore.GetType("UnityEngine.Vector3", throwOnError: true);
                var quatType = unityCore.GetType("UnityEngine.Quaternion", throwOnError: true);

                object Vec3(float x, float y, float z) => Activator.CreateInstance(vec3Type, x, y, z);
                object Quat(float x, float y, float z, float w) => Activator.CreateInstance(quatType, x, y, z, w);

                var poolType = asm.GetType("SailwindCoop.Sync.BoatPrototypePool", throwOnError: true);
                var poseType = asm.GetType("SailwindCoop.Sync.VanillaHomePose", throwOnError: true);
                var pool = Activator.CreateInstance(poolType);

                var setPose = poolType.GetMethod("SetVanillaHomePose", BindingFlags.Instance | BindingFlags.Public);
                var hasPose = poolType.GetMethod("HasVanillaHomePose", BindingFlags.Instance | BindingFlags.Public);
                var tryGetPose = poolType.GetMethod("TryGetVanillaHomePose", BindingFlags.Instance | BindingFlags.Public);
                var countProp = poolType.GetProperty("VanillaHomePoseCount", BindingFlags.Instance | BindingFlags.Public);
                var clearMethod = poolType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.Public);
                var realPosField = poseType.GetField("RealPos", BindingFlags.Instance | BindingFlags.Public);
                var rotField = poseType.GetField("Rot", BindingFlags.Instance | BindingFlags.Public);
                Require(setPose != null && hasPose != null && tryGetPose != null && countProp != null &&
                        clearMethod != null && realPosField != null && rotField != null,
                    "BoatPrototypePool VanillaHomePose API missing");

                object pos40 = Vec3(123.5f, 1.25f, -456.75f);
                object rot40 = Quat(0f, 0.7071068f, 0f, 0.7071068f);
                setPose.Invoke(pool, new[] { (object)0, pos40, rot40 });
                setPose.Invoke(pool, new[] { (object)(-5), pos40, rot40 });
                Require((int)countProp.GetValue(pool) == 0 && !(bool)hasPose.Invoke(pool, new object[] { 0 }),
                    "Non-positive scene indices must be ignored");

                setPose.Invoke(pool, new[] { (object)40, pos40, rot40 });
                Require((int)countProp.GetValue(pool) == 1 && (bool)hasPose.Invoke(pool, new object[] { 40 }),
                    "VanillaHomePose must be stored for scene index 40");

                object[] outArgs = { 40, null };
                Require((bool)tryGetPose.Invoke(pool, outArgs), "TryGetVanillaHomePose must succeed for stored scene index");
                Require(Equals(realPosField.GetValue(outArgs[1]), pos40) && Equals(rotField.GetValue(outArgs[1]), rot40),
                    "Stored RealPos and Rot must round-trip exactly");

                clearMethod.Invoke(pool, null);
                Require((int)countProp.GetValue(pool) == 0 && !(bool)hasPose.Invoke(pool, new object[] { 40 }),
                    "BoatPrototypePool.Clear must clear all stored vanilla home poses");

                // Verify DynamicBoatCloneManager.TryResolveVanillaHomeRealPos uses stored VanillaHomePose
                // even when SaveableObject is null and CoordSpace is not ready, and ClearStockRigs clears it.
                var mgrType = asm.GetType("SailwindCoop.Sync.DynamicBoatCloneManager", throwOnError: true);
                const BindingFlags staticPriv = BindingFlags.Static | BindingFlags.NonPublic;
                var mgrPool = mgrType.GetField("_prototypePool", staticPriv).GetValue(null);
                var clearStockRigs = mgrType.GetMethod("ClearStockRigs", BindingFlags.Static | BindingFlags.Public);
                var tryResolve = mgrType.GetMethod("TryResolveVanillaHomeRealPos", staticPriv);
                var mgrTryGet = mgrType.GetMethod("TryGetVanillaHomePose", staticPriv);
                Require(mgrPool != null && clearStockRigs != null && tryResolve != null && mgrTryGet != null,
                    "DynamicBoatCloneManager home pose helpers missing");

                try
                {
                    setPose.Invoke(mgrPool, new[] { (object)40, pos40, rot40 });
                    object[] mgrOut = { 40, null };
                    Require((bool)mgrTryGet.Invoke(null, mgrOut) && Equals(realPosField.GetValue(mgrOut[1]), pos40),
                        "DynamicBoatCloneManager.TryGetVanillaHomePose must expose pool home pose");

                    object[] resolveArgs = { (ushort)40, null, null };
                    Require((bool)tryResolve.Invoke(null, resolveArgs) && Equals(resolveArgs[2], pos40),
                        "TryResolveVanillaHomeRealPos must prefer stored VanillaHomePose.RealPos over live transform");

                    clearStockRigs.Invoke(null, null);
                    object[] afterClear = { 40, null };
                    Require(!(bool)mgrTryGet.Invoke(null, afterClear),
                        "ClearStockRigs must clear stored VanillaHomePose entries");
                }
                finally
                {
                    clearStockRigs.Invoke(null, null);
                }
            }));

        test("vanilla home pose capture: CaptureAllVanillaStockRigsIfNeeded gates on pre-load/CoordSpace.Ready before HasPendingMastStartSails", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var cloneMgr = dll.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");
            var capture = Method(cloneMgr, "CaptureAllVanillaStockRigsIfNeeded");
            var ops = capture.Body.Instructions.ToList();

            int anyLoadedIdx = ops.FindIndex(i => i.Operand is FieldReference f && f.Name == "_anySaveLoadedInScene");
            int playingIdx = ops.FindIndex(i => i.Operand is FieldReference f && f.DeclaringType.Name == "GameState" && f.Name == "playing");
            int coordReadyIdx = ops.FindIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "CoordSpace" && m.Name == "get_Ready");
            int localToRealIdx = ops.FindIndex(i => i.Operand is MethodReference m && m.DeclaringType.Name == "CoordSpace" && m.Name == "LocalToReal");
            int setHomeIdx = ops.FindIndex(i => i.Operand is MethodReference m && m.Name == "SetVanillaHomePose");
            int pendingMastIdx = ops.FindIndex(i => i.Operand is MethodReference m && m.Name == "HasPendingMastStartSails");

            Require(anyLoadedIdx >= 0 && playingIdx >= 0 && coordReadyIdx >= 0 &&
                    localToRealIdx > coordReadyIdx && setHomeIdx > localToRealIdx &&
                    pendingMastIdx > setHomeIdx,
                "CaptureAllVanillaStockRigsIfNeeded must gate on !_anySaveLoadedInScene && !GameState.playing && CoordSpace.Ready and capture VanillaHomePose BEFORE HasPendingMastStartSails");
        });

        test("vanilla sale reset: preserves UnownAndResetVanillaVessel signature, checks conflict, resets damage/rig/sails, moves to home pose, moors, then unowns", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var cloneMgr = dll.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");
            var binder = dll.MainModule.GetType("SailwindCoop.Sync.BoatCloneMooringAnchorBinder");

            // Exact signature preserved for existing IL tests.
            var unown = Method(cloneMgr, "UnownAndResetVanillaVessel");
            Require(unown.Parameters.Count == 5 &&
                    unown.Parameters[0].ParameterType.Name == "UInt16" &&
                    unown.Parameters[1].ParameterType.Name == "SaveableObject" &&
                    unown.Parameters[2].ParameterType.Name == "PurchasableBoat" &&
                    unown.Parameters[3].ParameterType.Name == "ShipyardSync" &&
                    unown.Parameters[4].ParameterType.Name == "Boolean" &&
                    unown.Parameters[4].Name == "notifyNetwork",
                "UnownAndResetVanillaVessel must preserve its exact 5-parameter signature with bool notifyNetwork");

            // Conflict check routes to HideForBerthConflict; otherwise ResetVanillaVesselCore(..., restoreToHomeBerth: true).
            var unownResetCalls = FindCalls(unown, "ResetVanillaVesselCore");
            Require(Calls(unown, "HasActiveStarterConflict") &&
                    Calls(unown, "HasLiveBerthConflict") &&
                    Calls(unown, "HideForBerthConflict") &&
                    unownResetCalls.Count == 1 &&
                    LastBoolArg(unown, unownResetCalls[0]) == true,
                "UnownAndResetVanillaVessel must check berth conflict (hiding via HideForBerthConflict if occupied) and otherwise call ResetVanillaVesselCore with restoreToHomeBerth: true");

            // Verify ResetVanillaVesselCore exact ordering.
            var core = Method(cloneMgr, "ResetVanillaVesselCore");
            Require(CalledBefore(core, "EvacuateAndDisembarkVessel", "UnmoorAndResetAnchor") &&
                    CalledBefore(core, "UnmoorAndResetAnchor", "ResetVanillaDamageAndFlooding") &&
                    CalledBefore(core, "ResetVanillaDamageAndFlooding", "RestoreVanillaStockAppearanceAndRig") &&
                    CalledBefore(core, "RestoreVanillaStockAppearanceAndRig", "ReefAllSails") &&
                    CalledBefore(core, "ReefAllSails", "RestoreVanillaToHomeBerthAndMoor") &&
                    CalledBefore(core, "RestoreVanillaToHomeBerthAndMoor", "UnownSceneVessel") &&
                    CalledBefore(core, "UnownSceneVessel", "Set"),
                "ResetVanillaVesselCore must evacuate -> unmoor/reset anchor -> reset damage -> restore stock rig -> reef sails -> move & moor -> unown -> clear generation");

            // Verify damage reset clears flooding and extraValues.
            var resetDmg = Method(cloneMgr, "ResetVanillaDamageAndFlooding");
            Require(WritesField(resetDmg, "waterLevel") &&
                    WritesField(resetDmg, "hullDamage") &&
                    WritesField(resetDmg, "oakum") &&
                    WritesField(resetDmg, "extraValue") &&
                    WritesField(resetDmg, "extraValue1") &&
                    WritesField(resetDmg, "extraValue2") &&
                    Calls(resetDmg, "ResetFlooding"),
                "ResetVanillaDamageAndFlooding must clear BoatDamage fields, SaveableObject.extraValue*, and call BoatDamageSync.ResetFlooding");

            // Verify stock rig restore does NOT mark extraSetting = true or bump BoatGenerationBook.
            var restoreRig = Method(cloneMgr, "RestoreVanillaStockAppearanceAndRig");
            Require(Calls(restoreRig, "TryGetStockRig") &&
                    Calls(restoreRig, "Begin") &&
                    Calls(restoreRig, "RefreshParts") &&
                    Calls(restoreRig, "LoadColors") &&
                    Calls(restoreRig, "ApplyRigFromConfig") &&
                    !WritesField(restoreRig, "extraSetting") &&
                    !restoreRig.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                        mr.DeclaringType.Name == "BoatGenerationBook"),
                "RestoreVanillaStockAppearanceAndRig must restore parts/colors/sails from StockRigSnapshot without setting extraSetting or bumping BoatGenerationBook");

            // Verify ReefAllSails reefs every sail via ControlsSync.ApplyReplicatedRopeLength respecting reverseReefing.
            var reefSails = Method(cloneMgr, "ReefAllSails");
            Require(Calls(reefSails, "ApplyReplicatedRopeLength") &&
                    reefSails.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                        f.DeclaringType.Name == "RopeControllerSailReef" && f.Name == "reverseReefing"),
                "ReefAllSails must call ControlsSync.ApplyReplicatedRopeLength respecting RopeControllerSailReef.reverseReefing");

            // Verify RestoreVanillaToHomeBerthAndMoor clears BoatPhysicsSwitcher.paused, moves hull, syncs transforms, then moors.
            var restoreBerth = Method(cloneMgr, "RestoreVanillaToHomeBerthAndMoor");
            var clearPaused = Method(cloneMgr, "ClearBoatPhysicsPaused");
            Require(WritesField(clearPaused, "paused") &&
                    CalledBefore(restoreBerth, "ClearBoatPhysicsPaused", "ApplyVesselPoseAndAnchor") &&
                    Calls(restoreBerth, "TryGetVanillaHomePose") &&
                    CalledBefore(restoreBerth, "ApplyVesselPoseAndAnchor", "SyncTransforms") &&
                    CalledBefore(restoreBerth, "SyncTransforms", "MoorToNativeHomeBerthOrAnchor"),
                "RestoreVanillaToHomeBerthAndMoor must clear BoatPhysicsSwitcher.paused, move to VanillaHomePose, SyncTransforms, then moor");

            // Verify MoorToNativeHomeBerthOrAnchor moors mooringFront/mooringBack under RemoteApply with 0.35f anchor fallback.
            var moorHome = Method(binder, "MoorToNativeHomeBerthOrAnchor");
            Require(Calls(moorHome, "Begin") &&
                    Calls(moorHome, "MoorClosestRope") &&
                    moorHome.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "mooringFront") &&
                    moorHome.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "mooringBack") &&
                    Calls(moorHome, "AnyRopeMoored") &&
                    Calls(moorHome, "ApplyAuthoritativeAnchorState") &&
                    moorHome.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldc_R4 && i.Operand is float fv && Math.Abs(fv - 0.35f) < 0.001f),
                "MoorToNativeHomeBerthOrAnchor must moor mooringFront/mooringBack inside InteractionContext.Begin and fall back to ApplyAuthoritativeAnchorState(0.35f)");
        });

        test("hidden vanilla vessels: HideStoredVanillaVessel never occupies bollards while inactive, and conflict unhide restores & re-moors", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var cloneMgr = dll.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");

            var hideStored = Method(cloneMgr, "HideStoredVanillaVessel");
            var hideCoreCalls = FindCalls(hideStored, "ResetVanillaVesselCore");
            Require(hideCoreCalls.Count == 1 &&
                    LastBoolArg(hideStored, hideCoreCalls[0]) == false &&
                    !Calls(hideStored, "UnownAndResetVanillaVessel") &&
                    !Calls(hideStored, "MoorToNativeHomeBerthOrAnchor") &&
                    !Calls(hideStored, "MoorClosestRope") &&
                    Calls(hideStored, "SetPurchaseUiVisible") &&
                    Calls(hideStored, "SetActive"),
                "HideStoredVanillaVessel must call ResetVanillaVesselCore(..., restoreToHomeBerth: false) and never moor to pier bollards while inactive");

            var unhide = Method(cloneMgr, "UnhideStoredVanillaVessel");
            Require(CalledBefore(unhide, "SetActive", "RestoreVanillaToHomeBerthAndMoor") &&
                    Calls(unhide, "UnmoorAndResetAnchor") &&
                    Calls(unhide, "ReefAllSails"),
                "UnhideStoredVanillaVessel must activate, unmoor/reef, and restore/re-moor to home berth when restoreToHomeBerth is true");

            var hideConflicting = Method(cloneMgr, "HideConflictingUnownedStarterVanillaVessels");
            var conflictUnhideCalls = FindCalls(hideConflicting, "UnhideStoredVanillaVessel");
            Require(conflictUnhideCalls.Count == 1 && LastBoolArg(hideConflicting, conflictUnhideCalls[0]) == true,
                "HideConflictingUnownedStarterVanillaVessels must pass restoreToHomeBerth: true when conflict clears");

            var reevalLive = Method(cloneMgr, "ReevaluateConflictHiddenVanillaVesselsLive");
            var liveUnhideCalls = FindCalls(reevalLive, "UnhideStoredVanillaVessel");
            Require(liveUnhideCalls.Count == 1 && LastBoolArg(reevalLive, liveUnhideCalls[0]) == true,
                "ReevaluateConflictHiddenVanillaVesselsLive must pass restoreToHomeBerth: true when conflict clears");

            // Manifest/owned restoration callers must NOT pass restoreToHomeBerth: true.
            var applyManifest = Method(cloneMgr, "ApplyManifestToVanillaVesselIfLoaded");
            var manifestUnhide = FindCalls(applyManifest, "UnhideStoredVanillaVessel");
            Require(manifestUnhide.Count == 1 && LastBoolArg(applyManifest, manifestUnhide[0]) == false,
                "ApplyManifestToVanillaVesselIfLoaded must unhide without restoring to home berth");

            var joinRebuild = Method(cloneMgr, "ApplyJoinRefreshRebuildSet");
            var rebuildUnhide = FindCalls(joinRebuild, "UnhideStoredVanillaVessel");
            Require(rebuildUnhide.Count == 1 && LastBoolArg(joinRebuild, rebuildUnhide[0]) == false,
                "ApplyJoinRefreshRebuildSet must unhide owned vessels without restoring to home berth");
        });

        test("vanilla berth conflict detection: uses HomeRealPos, bollard occupancy, and live Dedicated.Bubbles active vessels", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var cloneMgr = dll.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");
            var binder = dll.MainModule.GetType("SailwindCoop.Sync.BoatCloneMooringAnchorBinder");
            var coop = dll.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");

            var starterConflict = Method(cloneMgr, "HasActiveStarterConflict");
            Require(Calls(starterConflict, "HasHomeBollardConflict") &&
                    Calls(starterConflict, "TryResolveVanillaHomeRealPos") &&
                    Calls(starterConflict, "SameStarterBerth") &&
                    !starterConflict.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "StarterIndices"),
                "HasActiveStarterConflict must check bollard occupancy and HomeRealPos for any vanilla vessel (not only StarterIndices)");

            var bollardConflict = Method(binder, "HasHomeBollardConflict");
            var bollardHelper = Method(binder, "IsBollardOccupiedByOtherHull");
            Require(bollardConflict.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "mooringFront") &&
                    bollardConflict.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "mooringBack") &&
                    bollardHelper.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "spring") &&
                    Calls(bollardHelper, "get_connectedBody"),
                "HasHomeBollardConflict must inspect mooringFront/mooringBack GPButtonDockMooring.spring.connectedBody");

            var liveConflict = Method(cloneMgr, "HasLiveBerthConflict");
            Require(Calls(liveConflict, "HasHomeBollardConflict") &&
                    Calls(liveConflict, "TryResolveVanillaHomeRealPos") &&
                    Calls(liveConflict, "get_KnownVesselStates") &&
                    Calls(liveConflict, "SameStarterBerth"),
                "HasLiveBerthConflict must check bollards and active Dedicated.Bubbles.KnownVesselStates against HomeRealPos");

            var hideNear = Method(cloneMgr, "HideConflictingUnownedVanillaStarterNear");
            Require(Calls(hideNear, "TryResolveVanillaHomeRealPos") && Calls(hideNear, "HideForBerthConflict"),
                "HideConflictingUnownedVanillaStarterNear must use HomeRealPos and HideForBerthConflict");

            var dispatch = Method(coop, "HandleVesselLifecycleState");
            Require(Calls(dispatch, "ReevaluateConflictHiddenVanillaVesselsLive"),
                "CoopBehaviour.HandleVesselLifecycleState must re-evaluate conflict-hidden vanilla vessels after removal");
        });
    }

    private static MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);

    private static bool Calls(MethodDefinition method, string targetName)
        => method.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == targetName);

    private static bool WritesField(MethodDefinition method, string fieldName)
        => method.Body.Instructions.Any(i =>
            (i.OpCode.Code == Code.Stfld || i.OpCode.Code == Code.Stsfld) &&
            i.Operand is FieldReference fr && fr.Name == fieldName);

    private static bool CalledBefore(MethodDefinition method, string first, string second)
    {
        var calls = method.Body.Instructions.Select(i => i.Operand as MethodReference).ToList();
        int a = calls.FindIndex(c => c?.Name == first);
        return a >= 0 && calls.FindIndex(a + 1, c => c?.Name == second) > a;
    }

    private static List<Instruction> FindCalls(MethodDefinition method, string targetName)
        => method.Body.Instructions.Where(i => i.Operand is MethodReference mr && mr.Name == targetName).ToList();

    private static bool? LastBoolArg(MethodDefinition method, Instruction call)
    {
        var cur = call.Previous;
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
