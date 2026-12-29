using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class VanillaBerthResetTests
{
    public static void Run(Action<string, Action> test)
    {
        test("vanilla sale: missing home or failed placement anchors locally, successful placement stows detached anchor before mooring",
            () => Program.WithRuntimeAssembly(TestHomePlacement));
        test("vanilla conflict: remote restore then sale transfers storage, ordinary departure releases only the temporary hide",
            () => Program.WithRuntimeAssembly(TestConflictLifetime));
        test("vanilla sale: remove incoming vessel targets from saved handovers without touching adjacent boats or pier hashes",
            () => Program.WithRuntimeAssembly(TestIncomingMoorings));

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
                    setPose.Invoke(mgrPool, new[] { (object)270, pos40, rot40 });
                    setPose.Invoke(mgrPool, new[] { (object)271, Vec3(float.NaN, 0, 0), rot40 });
                    setPose.Invoke(mgrPool, new[] { (object)272, pos40, Quat(0, 0, 0, 0) });
                    var candidates = (HashSet<ushort>)mgrType.GetMethod("VanillaBerthCandidates", staticPriv).Invoke(null, null);
                    Require(candidates.Contains(270) && !candidates.Contains(271) && !candidates.Contains(272),
                        "A non-starter home must participate in both spawn paths, invalid poses must not");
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

            var sync = dll.MainModule.GetType("SailwindCoop.Sync.MooringSync");
            var incoming = Method(sync, "ReleaseIncomingMoorings");
            var release = Method(sync, "ReleaseRopesTo");
            Require(CalledBefore(incoming, "ResolveSaveableBody", "MooringNodes"),
                "Distance-disabled source hulls keep their ropes on the inactive body, which GetComponentInParent skips");
            Require(CalledBefore(core, "ReleaseIncomingMoorings", "UnmoorAndResetAnchor") &&
                    Calls(incoming, "ForgetIncomingMoorings") && Calls(incoming, "ReleaseRopesTo") &&
                    Calls(release, "GetMooredSpring") && CalledBefore(release, "IsChildOf", "Unmoor") &&
                    CalledBefore(release, "Unmoor", "ResetRopePos"),
                "Incoming cleat links must be released before moving or hiding the destination");

            var moorHome = Method(binder, "MoorToNativeHomeBerthOrAnchor");
            var fallback = Method(binder, "AnchorInPlace");
            Require(Calls(moorHome, "Begin") &&
                    CalledBefore(moorHome, "ApplyAuthoritativeAnchorState", "MoorClosestRope") &&
                    moorHome.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "mooringFront") &&
                    moorHome.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "mooringBack") &&
                    Calls(moorHome, "HomeMooringComplete") && !Calls(moorHome, "AnyRopeMoored") &&
                    Calls(moorHome, "AnchorInPlace") && Calls(fallback, "ApplyAuthoritativeAnchorState") &&
                    fallback.Body.Instructions.Any(i => i.OpCode.Code == Code.Ldc_R4 && i.Operand is float fv && Math.Abs(fv - 0.35f) < 0.001f),
                "Native home mooring must stow the detached body before attaching, with a 0.35f anchor fallback");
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

            // The native switcher calls SetActive(true) every frame for each listed hull within 10 km.
            var unhide = Method(cloneMgr, "UnhideStoredVanillaVessel");
            var restoreAll = Method(cloneMgr, "RestoreAllHiddenStoredVanillaVessels");
            var horizon = Method(cloneMgr, "SetHorizonManaged");
            Require(FindCalls(hideStored, "SetHorizonManaged").Select(c => LastBoolArg(hideStored, c)).SequenceEqual(new bool?[] { false }) &&
                    FindCalls(unhide, "SetHorizonManaged").Select(c => LastBoolArg(unhide, c)).SequenceEqual(new bool?[] { true }) &&
                    FindCalls(restoreAll, "SetHorizonManaged").Select(c => LastBoolArg(restoreAll, c)).SequenceEqual(new bool?[] { true }) &&
                    Calls(horizon, "RegisterHorizonInSwitcher") && Calls(horizon, "PruneHorizonSwitcher") &&
                    WritesField(horizon, "distanceToPlayer") &&
                    CalledBefore(horizon, "ClearCooldown", "RegisterHorizonInSwitcher"),
                "Hidden hulls must leave the native horizon switcher and reset stale distance/cooldown when rejoining it");

            // BoatLocator also finds inactive hulls, so finding one does not mean it is awake.
            var bubbles = dll.MainModule.GetType("SailwindCoop.Sync.BubbleClientController");
            foreach (string name in new[] { "EnsureAssignedClones", "ProcessPendingColdWakeups", "UpdateRelocatedVesselInPlace" })
                Require(CalledBefore(Method(bubbles, name), "IsHiddenStoredVanillaBoat", "ApplyManifestToVanillaVesselIfLoaded"),
                    name + " must wake a registered stock hull that was hidden when this peer was far away");

            var regPurchase = Method(bubbles, "RegisterPurchasedVessel");
            var regApplyCall = FindCalls(regPurchase, "ApplyManifestToVanillaVesselIfLoaded").FirstOrDefault();
            Require(CalledBefore(regPurchase, "OnVanillaVesselRegistered", "ApplyManifestToVanillaVesselIfLoaded") &&
                    regApplyCall != null &&
                    !regPurchase.Body.Instructions.Any(i =>
                        (i.OpCode == OpCodes.Ldarg_2 ||
                         (i.OpCode == OpCodes.Ldarg_S && i.Operand is ParameterDefinition pd && pd.Name == "instantiateNow")) &&
                        i.Offset < regApplyCall.Offset),
                "RegisterPurchasedVessel must apply manifests to stock hulls regardless of distance so hidden hulls rejoin the horizon switcher");

            // Storage is confirmed again by the server after each join. A sale missed offline is not.
            Require(!Method(cloneMgr, "ReconcileVanillaVesselsInPlace").Body.Instructions.Any(i =>
                    i.Operand is FieldReference f && f.Name == "_hiddenStoredVanillaBoats"),
                "An in-place reconnect must not keep a stale storage hide for an unregistered hull");

            // JoinRefresh must also wake hidden stock hulls in Moved/Equal and drop stale storage hides.
            var joinRefresh = Method(cloneMgr, "ReconcileJoinRefreshInPlace");
            Require(Calls(joinRefresh, "IsHiddenStoredVanillaBoat") &&
                    Calls(joinRefresh, "get_Equal") &&
                    FindCalls(joinRefresh, "ApplyJoinRefreshRebuildSet").Count >= 3 &&
                    joinRefresh.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_hiddenStoredVanillaBoats"),
                "ReconcileJoinRefreshInPlace must wake hidden active stock hulls in Moved/Equal and drop stale storage hides");

            // Retiring a clone must also release incoming boat-to-boat mooring ropes from live hulls.
            var destroyClone = Method(cloneMgr, "DestroyCloneEntry");
            Require(CalledBefore(destroyClone, "EvacuateAndDisembarkVessel", "ReleaseIncomingMoorings"),
                "DestroyCloneEntry must release incoming mooring ropes before destroying the clone hull");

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
            var secured = Method(binder, "IsSecured");
            Require(CalledBefore(liveConflict, "WithinDepartureClearance", "IsSecured") &&
                    Calls(secured, "IsMoored") && Calls(secured, "IsSet"),
                "A loaded hull still casting off must clear the berth before a stock hull wakes on top of it");

            var hideNear = Method(cloneMgr, "HideConflictingUnownedVanillaStarterNear");
            Require(Calls(hideNear, "VanillaBerthCandidates") &&
                    Calls(Method(cloneMgr, "HideConflictingUnownedStarterVanillaVessels"), "VanillaBerthCandidates") &&
                    Calls(hideNear, "TryResolveVanillaHomeRealPos") && Calls(hideNear, "HideForBerthConflict"),
                "HideConflictingUnownedVanillaStarterNear must use HomeRealPos and HideForBerthConflict");

            var tick = Method(cloneMgr, "TickVanillaBerths");
            Require(Calls(Method(dll.MainModule.GetType("SailwindCoop.Sync.BubbleClientController"), "Tick"), "TickVanillaBerths") &&
                    CalledBefore(tick, "BerthCheckDue", "ReevaluateConflictHiddenVanillaVesselsLive") &&
                    CalledBefore(tick, "IsNear", "MoorToNativeHomeBerthOrAnchor") &&
                    CalledBefore(tick, "HasLiveBerthConflict", "MoorToNativeHomeBerthOrAnchor"),
                "Ordinary departures and streamed-in bollards need throttled checks on the bubble tick");
            var dispatch = Method(coop, "HandleVesselLifecycleState");
            Require(Calls(dispatch, "ReevaluateConflictHiddenVanillaVesselsLive"),
                "CoopBehaviour.HandleVesselLifecycleState must re-evaluate conflict-hidden vanilla vessels after removal");
        });
    }

    private const BindingFlags Hidden = BindingFlags.Static | BindingFlags.NonPublic;

    // Execute the built restore/binder branches headlessly. Substitute engine calls only
    // in this in-memory copy, keeping the production pose lookup and controller resolution.
    private static void TestHomePlacement(Assembly _)
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(AppDomain.CurrentDomain.BaseDirectory);
        resolver.AddSearchDirectory(Path.GetDirectoryName(Assembly.Load("Assembly-CSharp").Location));
        using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath(), new ReaderParameters { AssemblyResolver = resolver });
        var module = dll.MainModule;
        var manager = module.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");
        var binder = module.GetType("SailwindCoop.Sync.BoatCloneMooringAnchorBinder");
        var scene = new TypeDefinition("", "BerthScene", Mono.Cecil.TypeAttributes.Public, module.TypeSystem.Object);
        module.Types.Add(scene);
        FieldDefinition Field(string name, TypeReference type)
        {
            var field = scene.Fields.FirstOrDefault(f => f.Name == name);
            if (field == null)
                scene.Fields.Add(field = new FieldDefinition(name, Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, type));
            return field;
        }
        var trace = Field("trace", module.TypeSystem.String);
        var concat = module.ImportReference(typeof(string).GetMethod("Concat", new[] { typeof(string), typeof(string) }));
        void Stub(MethodDefinition caller, string name, Action<ILProcessor, MethodDefinition> emit)
        {
            foreach (var instruction in FindCalls(caller, name))
            {
                var call = (MethodReference)instruction.Operand;
                var result = call is GenericInstanceMethod generic ? generic.GenericArguments[0] : call.ReturnType;
                var stub = new MethodDefinition(name + scene.Methods.Count,
                    Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, result);
                scene.Methods.Add(stub);
                if (call.HasThis) stub.Parameters.Add(new ParameterDefinition(call.DeclaringType));
                foreach (var p in call.Parameters) stub.Parameters.Add(new ParameterDefinition(p.ParameterType));
                var il = stub.Body.GetILProcessor();
                emit(il, stub);
                il.Emit(OpCodes.Ret);
                instruction.OpCode = OpCodes.Call;
                instruction.Operand = stub;
            }
        }
        void Record(ILProcessor il, string action)
        {
            il.Emit(OpCodes.Ldsfld, trace);
            il.Emit(OpCodes.Ldstr, action);
            il.Emit(OpCodes.Call, concat);
            il.Emit(OpCodes.Stsfld, trace);
        }
        var restore = Method(manager, "RestoreVanillaToHomeBerthAndMoor");
        var moor = Method(binder, "MoorToNativeHomeBerthOrAnchor");
        var fallback = Method(binder, "AnchorInPlace");
        var resolve = Method(binder, "ResolveAnchorComponents");
        var complete = Method(binder, "HomeMooringComplete");
        var live = Method(manager, "ReevaluateConflictHiddenVanillaVesselsLive");
        var unhide = Method(manager, "UnhideStoredVanillaVessel");
        var incoming = Method(module.GetType("SailwindCoop.Sync.MooringSync"), "ReleaseRopesTo");
        foreach (var method in new[] { restore, moor, fallback, resolve, complete, live, unhide, incoming })
        {
            Stub(method, "op_Equality", (il, _) => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ceq); });
            Stub(method, "op_Inequality", (il, _) => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Cgt_Un); });
            foreach (string name in new[] { "GetComponent", "GetComponentInChildren", "GetAnchorController", "get_position",
                                          "get_Ready", "get_transform", "RegisteredObject", "GetMooredSpring" })
                Stub(method, name, (il, stub) => il.Emit(OpCodes.Ldsfld, Field(stub.ReturnType.Name, stub.ReturnType)));
            Stub(method, "get_gameObject", (il, _) => il.Emit(OpCodes.Ldnull));
            Stub(method, "get_activeSelf", (il, _) =>
            {
                il.Emit(OpCodes.Ldsfld, Field("asleep", module.TypeSystem.Boolean));
                il.Emit(OpCodes.Ldc_I4_0);
                il.Emit(OpCodes.Ceq);
            });
            Stub(method, "SetActive", (il, _) => { });
            Stub(method, "ApplyAuthoritativeAnchorState", (il, stub) =>
            {
                il.Emit(OpCodes.Ldarg_1);
                il.Emit(OpCodes.Stsfld, Field("appliedAnchor", stub.Parameters[1].ParameterType));
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Stsfld, Field("set", module.TypeSystem.Boolean));
                il.Emit(OpCodes.Ldarg, stub.Parameters[4]);
                il.Emit(OpCodes.Stsfld, Field("length", module.TypeSystem.Single));
                Record(il, "anchor ");
            });
        }
        Stub(live, "BerthSceneReady", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(live, "HasLiveBerthConflict", (il, _) => il.Emit(OpCodes.Ldsfld, Field("occupied", module.TypeSystem.Boolean)));
        Stub(live, "SetPurchaseUiVisible", (il, _) => Record(il, "sale "));
        foreach (string name in new[] { "ReleaseIncomingMoorings", "UnmoorAndResetAnchor", "ReefAllSails", "set_isKinematic", "SetHorizonManaged" })
            Stub(unhide, name, (il, _) => { });
        Stub(incoming, "IsMoored", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(incoming, "DockFor", (il, _) => il.Emit(OpCodes.Ldnull));
        Stub(incoming, "IsChildOf", (il, _) => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ceq); });
        Stub(incoming, "Unmoor", (il, _) => Record(il, "release "));
        Stub(incoming, "ResetRopePos", (il, _) => Record(il, "deck "));
        Stub(restore, "get_isKinematic", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        foreach (string name in new[] { "set_velocity", "set_angularVelocity" })
            Stub(restore, name, (il, _) => { });
        Stub(restore, "ClearBoatPhysicsPaused", (il, _) => { });
        Stub(restore, "ApplyVesselPoseAndAnchor", (il, _) => Record(il, "move "));
        Stub(restore, "SyncTransforms", (il, _) => Record(il, "sync "));
        Stub(restore, "LocalToReal", (il, _) => il.Emit(OpCodes.Ldarg_0));
        void Loaded(ILProcessor il, bool attach)
        {
            il.Emit(attach ? OpCodes.Ldarg_1 : OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldsfld, Field("Transform", module.TypeSystem.Object));
            il.Emit(OpCodes.Ceq);
            il.Emit(OpCodes.Ldsfld, Field("loaded", module.TypeSystem.Boolean));
            il.Emit(OpCodes.Or);
        }
        Stub(moor, "CanAttach", (il, _) => Loaded(il, true));
        Stub(moor, "MoorClosestRope", (il, _) => Record(il, "rope "));
        foreach (var method in new[] { moor, complete })
            Stub(method, "AttachedTo", (il, _) => Loaded(il, false));

        using var bytes = new MemoryStream();
        dll.Write(bytes);
        var runtime = Assembly.Load(bytes.ToArray());
        var native = runtime.GetType(scene.FullName, true);
        var mgr = runtime.GetType(manager.FullName, true);
        object Get(string name) => native.GetField(name).GetValue(null);
        void Set(string name, object value) => native.GetField(name).SetValue(null, value);
        object Fake(string name)
        {
            var fake = FormatterServices.GetUninitializedObject(native.GetField(name).FieldType);
            Set(name, fake);
            return fake;
        }
        var gear = Fake("BoatMooringRopes");
        var bow = Fake("Transform");
        var stern = FormatterServices.GetUninitializedObject(bow.GetType());
        gear.GetType().GetField("mooringFront").SetValue(gear, bow);
        gear.GetType().GetField("mooringBack").SetValue(gear, stern);
        var controller = Fake("RopeControllerAnchor");
        var joint = controller.GetType().GetField("joint");
        joint.SetValue(controller, FormatterServices.GetUninitializedObject(joint.FieldType));
        var detached = Fake("Anchor");
        var run = mgr.GetMethod(restore.Name, Hidden);
        var hull = Fake("SaveableObject");
        var pending = (HashSet<ushort>)mgr.GetField("_pendingHomeMoorings", Hidden).GetValue(null);
        const ushort slot = 270;
        void Check(string expected, bool anchored, bool retry)
        {
            Set("trace", "");
            run.Invoke(null, new object[] { slot, hull });
            Require((string)Get("trace") == expected && (bool)Get("set") == anchored &&
                    (float)Get("length") == (anchored ? 0.35f : 0f) && Get("appliedAnchor") == detached &&
                    pending.Contains(slot) == retry, "Unexpected placement or detached anchor sequence: " + Get("trace"));
        }
        Set("Boolean", true);
        Set("loaded", true);
        Check("anchor ", true, false);
        var pool = mgr.GetField("_prototypePool", Hidden).GetValue(null);
        var setPose = pool.GetType().GetMethod("SetVanillaHomePose");
        var rotation = Activator.CreateInstance(setPose.GetParameters()[2].ParameterType, 0f, 0f, 0f, 1f);
        var home = Activator.CreateInstance(setPose.GetParameters()[1].ParameterType, 9000f, 0f, 0f);
        setPose.Invoke(pool, new object[] { (int)slot, home, rotation });
        Set("Boolean", false);
        Check("anchor ", true, false);
        Set("Boolean", true);
        Check("move sync anchor ", true, false);
        Set("Vector3", home);
        Set("loaded", false);
        Set("Transform", null);
        Check("move sync anchor anchor ", true, true);
        var retryMoor = runtime.GetType(binder.FullName, true).GetMethod(moor.Name, Hidden);
        Set("trace", "");
        Require(!(bool)retryMoor.Invoke(null, new object[] { hull, true }) && (string)Get("trace") == "",
            "Distant retry must leave the fallback anchor untouched while bollards are unloaded");
        Set("Transform", bow);
        Check("move sync anchor rope ", false, true);
        Set("loaded", true);
        Set("trace", "");
        Require((bool)retryMoor.Invoke(null, new object[] { hull, true }) && (string)Get("trace") == "anchor rope rope ",
            "Retry must attach once home bollards become available");
        Check("move sync anchor rope rope ", false, false);

        Fake("PurchasableBoat");
        var hidden = (Dictionary<ushort, bool>)mgr.GetField("_conflictHiddenStarters", Hidden).GetValue(null);
        hidden.Add(slot, false);
        Set("trace", "");
        Set("occupied", true);
        mgr.GetMethod(live.Name, Hidden).Invoke(null, null);
        Require(hidden.ContainsKey(slot) && (string)Get("trace") == "", "Do not wake into an occupied berth");
        Set("occupied", false);
        mgr.GetMethod(live.Name, Hidden).Invoke(null, null);
        Require(!hidden.ContainsKey(slot) && (string)Get("trace") == "move sync anchor rope rope sale ",
            "Departure must restore and moor the hidden hull before displaying the purchase sign");

        Set("trace", "");
        Set("asleep", true);
        Require((bool)mgr.GetMethod(unhide.Name, Hidden).Invoke(null, new object[] { slot, hull, true }) && (string)Get("trace") == "",
            "A hull disabled only by distance must keep its native berth moorings on reconnect");

        Fake("SpringJoint");
        var release = runtime.GetType(incoming.DeclaringType.FullName).GetMethod(incoming.Name, Hidden);
        var ropeType = release.GetParameters()[0].ParameterType.GetElementType();
        var ropes = Array.CreateInstance(ropeType, 1);
        ropes.SetValue(FormatterServices.GetUninitializedObject(ropeType), 0);
        Set("trace", "");
        release.Invoke(null, new object[] { ropes, stern });
        Require((string)Get("trace") == "", "An unrelated spring must remain attached");
        release.Invoke(null, new object[] { ropes, bow });
        Require((string)Get("trace") == "release deck ", "An incoming spring must be released and returned to its deck");
    }

    private static void TestConflictLifetime(Assembly asm)
    {
        var manager = asm.GetType("SailwindCoop.Sync.DynamicBoatCloneManager", true);
        object Call(string method, params object[] args) => manager.GetMethod(method, Hidden).Invoke(null, args);
        var stored = (Dictionary<ushort, bool>)manager.GetField("_hiddenStoredVanillaBoats", Hidden).GetValue(null);
        var temporary = (Dictionary<ushort, bool>)manager.GetField("_conflictHiddenStarters", Hidden).GetValue(null);
        const ushort slot = 270;
        stored.Add(slot, false);
        stored.Add(40, true);
        Require(!(bool)Call("BerthCheckDue", 5f), "Explicit storage should never trigger berth scans");
        Call("HideForBerthConflict", slot, null, null, null, false);
        Require(!stored.ContainsKey(slot) && !temporary[slot] && stored[40],
            "Sale before local wake-up must transfer the pre-storage kinematic state");
        // Bought and resold by a distant crew while the temporary hide stays in force.
        var book = asm.GetType("SailwindCoop.Net.BoatGenerationBook", true);
        var session = book.GetField("Session").GetValue(null);
        book.GetMethod("Set").Invoke(session, new object[] { slot, 3u });
        Call("HideForBerthConflict", slot, null, null, null, false);
        Require(!temporary[slot] && (uint)book.GetMethod("Get").Invoke(session, new object[] { slot }) == 0u,
            "Resale of a conflict-hidden hull must retire its generation and keep the original kinematic state");
        Require((bool)Call("WithinDepartureClearance", 7.1f, 0f) && !(bool)Call("WithinDepartureClearance", 20f, 0f),
            "Departure clearance must cover overlapping hull lengths, not only the berth centre");
        Require(!(bool)Call("BerthCheckDue", 2f) && (bool)Call("BerthCheckDue", 0.5f) &&
                (bool)Call("SameStarterBerth", 1f, 1f), "An occupied berth must remain hidden on the first scan");
        Require((bool)Call("BerthCheckDue", 2.5f) && !(bool)Call("SameStarterBerth", 8.1f, 0f),
            "The next scan must see an ordinary departure without a sale message");
        object[] take = { slot, null };
        Require((bool)Call("TakeHiddenVanillaState", take) && !(bool)take[1] && temporary.Count == 0 &&
                stored[40] && !(bool)Call("BerthCheckDue", 3f), "Restoration must retire just the temporary hide");
    }

    private static void TestIncomingMoorings(Assembly asm)
    {
        var sync = asm.GetType("SailwindCoop.Sync.MooringSync", true);
        var link = asm.GetType("SailwindCoop.Net.MooringLinkDto", true);
        var links = Array.CreateInstance(link, 3);
        for (byte i = 0; i < 3; i++)
        {
            object item = Activator.CreateInstance(link);
            link.GetField("MooringIndex").SetValue(item, i);
            link.GetField("IsVesselTarget").SetValue(item, i != 1);
            link.GetField("IsActive").SetValue(item, true);
            link.GetField("TargetBoatIndex").SetValue(item, (ushort)(i == 2 ? 90 : 40));
            links.SetValue(item, i);
        }
        var kept = (Array)sync.GetMethod("WithoutVesselTarget", Hidden).Invoke(null, new object[] { links, (ushort)40 });
        Require(kept.Length == 2 && kept.GetValue(0) == links.GetValue(1) && kept.GetValue(1) == links.GetValue(2),
            "Cached handover must lose only the sold vessel target");

        const BindingFlags instance = BindingFlags.NonPublic | BindingFlags.Instance;
        var fleet = FormatterServices.GetUninitializedObject(sync);
        var field = sync.GetField("_recoveries", instance);
        var ledgers = (System.Collections.IDictionary)Activator.CreateInstance(field.FieldType);
        field.SetValue(fleet, ledgers);
        var recovery = asm.GetType("SailwindCoop.Sync.MooringRecovery", true);
        var ledger = Activator.CreateInstance(recovery);
        ledgers.Add((ushort)10020, ledger);
        recovery.GetMethod("Replace", instance).Invoke(ledger, new object[] { links });
        sync.GetMethod("ForgetIncomingMoorings", instance).Invoke(fleet, new object[] { (ushort)40 });
        bool Pending(ushort index) => (bool)recovery.GetMethod("ContainsKey", instance).Invoke(ledger, new object[] { index });
        Require(!Pending(0) && Pending(1) && Pending(2), "An unloaded hull must not retry a retired cleat");

        var handovers = asm.GetType("SailwindCoop.Sync.VesselHandoverClient", true);
        var client = FormatterServices.GetUninitializedObject(handovers);
        var pendingField = handovers.GetField("_pendingTakeovers", instance);
        var pendingList = (System.Collections.IList)Activator.CreateInstance(pendingField.FieldType);
        pendingField.SetValue(client, pendingList);
        var itemType = pendingField.FieldType.GetGenericArguments()[0];
        var itemObj = Activator.CreateInstance(itemType);
        var snapField = itemType.GetField("Snapshot", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        var snap = Activator.CreateInstance(snapField.FieldType);
        snapField.FieldType.GetField("BoatIndex").SetValue(snap, (ushort)10020);
        snapField.FieldType.GetField("Moorings").SetValue(snap, links);
        snapField.SetValue(itemObj, snap);
        pendingList.Add(itemObj);
        handovers.GetMethod("ForgetIncomingMoorings", instance).Invoke(client, new object[] { (ushort)40 });
        var remaining = (Array)snapField.FieldType.GetField("Moorings").GetValue(snap);
        Require(remaining.Length == 2 && remaining.GetValue(0) == links.GetValue(1) && remaining.GetValue(1) == links.GetValue(2),
            "Pending handover snapshot must drop only the retired vessel cleat target");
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
