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
        MooringPhysicsTests.Run(test);
        test("native boat materials: unified BoatCloneMaterials coordinates paint, dirt, sail, and rope lifecycle", () =>
        {
            using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var manager = dll.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");
            var materials = dll.MainModule.GetType("SailwindCoop.Sync.BoatCloneMaterials");
            var paint = dll.MainModule.GetType("SailwindCoop.Sync.BoatClonePaint");
            var dirt = dll.MainModule.GetType("SailwindCoop.Sync.BoatCloneDirt");
            var pool = dll.MainModule.GetType("SailwindCoop.Sync.BoatPrototypePool");
            var dirtPatches = dll.MainModule.GetType("SailwindCoop.Sync.DirtPatches");
            var dirtSync = dll.MainModule.GetType("SailwindCoop.Sync.DirtSync");
            var sailPatches = dll.MainModule.GetType("SailwindCoop.Sync.SailColorLifecyclePatches");
            var ropePatches = dll.MainModule.GetType("SailwindCoop.Sync.RopeMaterialIsolationPatches");
            var coop = dll.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var mooringSync = dll.MainModule.GetType("SailwindCoop.Sync.MooringSync");

            Require(materials != null && paint != null && dirt != null && sailPatches != null && ropePatches != null,
                "Boat material lifecycle types missing");

            foreach (var path in new[] { "CloneTemplateCore", "CloneFromPrototype" })
            {
                var build = Method(manager, path);
                Require(CalledBefore(build, "PrepareClone", "CacheClone") && Calls(build, "ReleaseBeforeDestroy"),
                    path + " must prepare clone materials before mod caches and release inactive copies on failure");
            }
            var ensureProto = Method(manager, "EnsurePrototypeCaptured");
            Require(Calls(ensureProto, "PreparePrototype") && Calls(ensureProto, "ReleaseBeforeDestroy"),
                "Prototype capture must detach saved paint/dirt and release on failure");
            Require(Calls(Method(pool, "Clear"), "ReleaseBeforeDestroy"),
                "Clearing prototype pool must release any prototype-owned materials");

            var prepareProto = Method(materials, "PreparePrototype");
            Require(Calls(prepareProto, "StripInherited") && Calls(prepareProto, "RestoreDefaults") &&
                    Calls(prepareProto, "DetachSavedTextures"),
                "PreparePrototype must strip inherited components, restore stock paint, and detach template dirt textures");

            var prepareClone = Method(materials, "PrepareClone");
            Require(CalledBefore(prepareClone, "RestoreDefaults", "Isolate") && Calls(prepareClone, "Attach"),
                "PrepareClone must restore defaults before isolating paint and attaching dirt owner");

            var releaseAll = Method(materials, "ReleaseBeforeDestroy");
            Require(Calls(releaseAll, "ReleaseBeforeDestroy") && Calls(releaseAll, "ReleaseMaterialsUnder") &&
                    Calls(releaseAll, "ClearOverridesUnder") &&
                    releaseAll.Body.Instructions.Where(i => i.Operand is MethodReference mr && mr.Name == "ReleaseBeforeDestroy")
                        .Select(i => ((MethodReference)i.Operand).DeclaringType.Name)
                        .SequenceEqual(new[] { "BoatCloneDirt", "BoatClonePaint" }),
                "BoatCloneMaterials.ReleaseBeforeDestroy must release dirt before paint, plus sail materials and rope overrides");

            var writes = Method(paint, "Isolate").Body.Instructions.Where(i => i.OpCode == OpCodes.Stfld &&
                i.Operand is FieldReference f && f.DeclaringType.Name == "BoatCustomColors" &&
                i.Previous.Operand is MethodReference call && call.Name == "Copy");
            Require(new HashSet<string>(writes.Select(i => ((FieldReference)i.Operand).Name)).SetEquals(new[] {
                "paintedTrimMat", "paintedMainHullMat", "paintedMainHullExtraMat",
                "paintedUpperHullMat", "paintedRoofMat", "paintedMastMat" }),
                "A shared color material lets the last loaded vessel repaint earlier clones");

            var destroyClone = Method(manager, "DestroyCloneEntry");
            Require(Calls(destroyClone, "ReleaseBeforeDestroy") && Calls(destroyClone, "RemoveVessel"),
                "DestroyCloneEntry must release clone materials and unbind destroyed cleanables from DirtSync");
            var destroySail = Method(dll.MainModule.GetType("SailwindCoop.Sync.BoatCloneRigBuilder"), "DestroySailAndSatellites");
            Require(Calls(destroySail, "ReleaseMaterialsUnder") && Calls(destroySail, "ClearOverridesUnder"),
                "DestroySailAndSatellites must release runtime sail materials and clear rope overrides before destroying sails");
            Require(CalledBefore(Method(manager, "ClearAllClones"), "Clear", "RestoreAllHiddenStoredVanillaVessels"),
                "ClearAllClones must reset active rope overrides even when no dynamic clones are present");
            Require(Calls(Method(paint, "OnDestroy"), "Release") && Calls(Method(paint, "Release"), "Destroy"),
                "BoatClonePaint must free its paint materials");
            Require(Calls(Method(dirt, "OnDestroy"), "Release") && Calls(Method(dirt, "Release"), "Destroy") &&
                    Calls(Method(dirt, "PrepareBeforeCleanableStart"), "TrackOwned") &&
                    Calls(Method(dirt, "FinishAfterCleanableStart"), "Destroy"),
                "BoatCloneDirt must isolate Start, clean unwanted extra-slot clones, and destroy owned dirt resources");
            Require(Calls(Method(dirtPatches, "PreCleanableStart"), "PrepareBeforeCleanableStart") &&
                    Calls(Method(dirtPatches, "EndCleanableStart"), "FinishAfterCleanableStart") &&
                    Method(dirtPatches, "PreApplyColorMaterial") != null &&
                    Method(dirtSync, "RemoveVessel") != null,
                "DirtPatches Start/ApplyMaterial hooks and DirtSync.RemoveVessel must be wired");

            // Sail color lifecycle and rope material isolation hooks
            Require(Method(sailPatches, "PreChangeSailColor") != null &&
                    Method(sailPatches, "PostChangeSailColor") != null &&
                    Method(sailPatches, "PreFurl") != null &&
                    Method(sailPatches, "PostFurl") != null &&
                    !sailPatches.Methods.Any(m => m.Name == "PostUnfurl" && Calls(m, "set_color")),
                "SailColorLifecyclePatches hooks missing");
            Require(Method(ropePatches, "PreWinchUpdateMaterial") != null &&
                    Method(ropePatches, "PreWinchAttachToController") != null &&
                    Method(ropePatches, "PreAdjusterAwake") != null &&
                    Method(ropePatches, "EndAdjusterAwake") != null &&
                    Method(ropePatches, "PostAdjusterOnPickup") != null &&
                    Method(ropePatches, "PostAdjusterUpdate") != null,
                "RopeMaterialIsolationPatches hooks missing");
            Require(Calls(Method(mooringSync, "ResetAdjusterVisual"), "ClearRendererOverride"),
                "MooringSync.ResetAdjusterVisual must release the temporary owned rope UV material");
            Require(coop.Methods.Any(m => m.HasBody && (Calls(m, "Apply") || m.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "SailColorLifecyclePatches" && mr.Name == "Apply"))) &&
                    coop.Methods.Any(m => m.HasBody && m.Body.Instructions.Any(i =>
                    i.Operand is MethodReference mr && mr.DeclaringType.Name == "RopeMaterialIsolationPatches" && mr.Name == "Apply")),
                "CoopBehaviour must install SailColorLifecyclePatches and RopeMaterialIsolationPatches");
        });
        test("mooring wake: SetHidden installs stateful prefix and postfix, same-dock leader apply rebinds in place", TestWakeHooks);
        test("mooring handover: deferred snapshots replace stale dock and ship links even when empty",
            () => Program.WithRuntimeAssembly(TestDeferredLinks));
        test("mooring handover: a second snapshot preserves the timeout and unresolved links allow settled checkpoints",
            () => Program.WithRuntimeAssembly(TestDockPublication));
        test("mooring relocation: cold wake preserves only the matching pier fallback and retries a refused takeover",
            () => Program.WithRuntimeAssembly(TestRelocationWake));
        test("mooring relocation: deferred tow requests and replica states cannot follow a moving cleat",
            () => Program.WithRuntimeAssembly(TestDeferredTow));
        test("mooring sale: a reused slot cannot retry the previous vessel's deferred snapshot",
            () => Program.WithRuntimeAssembly(TestRetiredMoorings));
        test("NPC handover: a paused join baseline preserves physical velocity",
            () => Program.WithRuntimeAssembly(TestPausedNpcBaseline));
        test("vanilla sale: missing home or failed placement anchors locally, successful placement stows detached anchor before mooring",
            () => Program.WithRuntimeAssembly(asm => TestHomePlacement(asm, false)));
        test("vanilla refresh: a departing loaded hull keeps the adjacent stock berth clear across fast reconnect",
            () => Program.WithRuntimeAssembly(asm => TestHomePlacement(asm, true)));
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
                    Calls(restoreAll, "RestoreVanillaToHomeBerthAndMoor") &&
                    Calls(restoreAll, "HasLiveBerthConflict") &&
                    FindCalls(Method(cloneMgr, "ClearAllClones"), "RestoreAllHiddenStoredVanillaVessels")
                        .All(c => LastBoolArg(Method(cloneMgr, "ClearAllClones"), c) == true) &&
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
                    FindCalls(joinRefresh, "NeedsOwnershipRestore").Count == 2 &&
                    joinRefresh.Body.Instructions.TakeWhile(i => i.OpCode != OpCodes.Ret)
                        .Any(i => i.Operand is MethodReference m && m.Name == "get_Equal") &&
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
            Require(CalledBefore(joinRebuild, "get_IsStored", "HideStoredVanillaVessel") &&
                    CalledBefore(joinRebuild, "HideStoredVanillaVessel", "UnhideStoredVanillaVessel"),
                "Refresh must keep stored stock hulls hidden even if their snapshot is unchanged");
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
            Require(CalledBefore(liveConflict, "GetLoadedBerthBody", "LoadedHullBlocksBerth") &&
                    CalledBefore(starterConflict, "GetLoadedBerthBody", "LoadedHullBlocksBerth") &&
                    CalledBefore(Method(cloneMgr, "LoadedHullBlocksBerth"), "WithinDepartureClearance", "IsSecured") &&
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
    private static void TestWakeHooks()
    {
        using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        TypeDefinition Sync(string name) => dll.MainModule.GetType("SailwindCoop.Sync." + name);
        var activity = Sync("BoatActivityPatches");
        var install = Method(activity, "Apply").Body.Instructions;
        var target = install.Single(i => i.OpCode == OpCodes.Ldstr && (string)i.Operand == "SetHidden");
        var hook = install.SkipWhile(i => i != target).TakeWhile(i => !(i.Operand is MethodReference m && m.Name == "Install")).ToList();
        var callback = (MethodDefinition)hook.Single(i => i.OpCode == OpCodes.Ldftn).Operand;
        Require(target.Previous.Previous.Operand is TypeReference t && t.Name == "BoatHorizonPerformanceSwitcher" &&
                hook.Where(i => i.OpCode == OpCodes.Ldtoken).Select(i => ((TypeReference)i.Operand).Name)
                    .SequenceEqual(new[] { "BoatHorizon", "Boolean" }) &&
                callback.Body.Instructions.Where(i => i.OpCode == OpCodes.Ldstr).Select(i => (string)i.Operand)
                    .SequenceEqual(new[] { "PreSetHidden", "PostSetHidden" }) && Calls(callback, "Patch"),
            "SetHidden(BoatHorizon, bool) must install both hook methods in the same patch");
        var pre = Method(activity, "PreSetHidden");
        var post = Method(activity, "PostSetHidden");
        Require(pre.Parameters.Select(p => p.Name + "/" + p.ParameterType.Name)
                    .SequenceEqual(new[] { "horizon/BoatHorizon", "newState/Boolean&", "__state/Boolean&" }) &&
                pre.Parameters.Last().IsOut && Calls(pre, "get_activeSelf") &&
                post.Parameters.Select(p => p.Name + "/" + p.ParameterType.Name)
                    .SequenceEqual(new[] { "horizon/BoatHorizon", "__state/Boolean" }) &&
                CalledBefore(post, "get_activeInHierarchy", "RebindForBody") &&
                pre.Body.HasExceptionHandlers && post.Body.HasExceptionHandlers, "Wake hook must check the actual activation transition");
        var apply = Method(Sync("MooringSync"), "Apply");
        var rebind = FindCalls(apply, "RebindSpringJoint").Single();
        Require(((MethodReference)rebind.Operand).DeclaringType.Name == "MooringSpringRebinder" &&
                CalledBefore(apply, "DockFor", "MoorTo") && CalledBefore(apply, "MoorTo", "RebindSpringJoint") &&
                apply.Body.Instructions.SkipWhile(i => i != FindCalls(apply, "MoorTo").Single()).TakeWhile(i => i != rebind)
                    .Any(i => i.Operand is MethodReference m && m.Name == "SimulatesBoat"),
            "The same-dock rebind must be gated on simulation after the new mooring branch");
        var handover = Method(Sync("MooringSync"), "ApplyHandoverLink");
        foreach (var link in new[] { apply, handover })
            Require(!Calls(link, "get_UsesVerifiedNativeThrow") &&
                    CalledBefore(link, "FindBody", "DockAvailable") &&
                    CalledBefore(link, "DockAvailable", "MoorTo") &&
                    CalledBefore(link, "MoorTo", "GetMooredSpring") && CalledBefore(link, "GetMooredSpring", "ApplyLength"),
                "A network mooring must validate the hull, occupied cleat and completed attachment on every game build");
        var takeover = Method(Sync("MooringSync"), "ApplyHandoverMoorings");
        Require(CalledBefore(Method(Sync("MooringSync"), "ApplyLength"), "get_connectedBody", "Invoke") &&
                CalledBefore(Method(Sync("MooringSync"), "TryAttachStarterDockMoorings"), "get_connectedBody", "ResetRopePos") &&
                CalledBefore(Method(Sync("MooringSync"), "TryMoorClosestFreeRope"), "GetMooredSpring", "SendRopeState"),
            "Neither a starter berth nor a delayed length update can rely on a dangling rope reference");
        Require(Calls(takeover, "IsLocalPierPreview") && Calls(takeover, "HoldsPierBody") && Calls(takeover, "Defer") &&
                Calls(Method(Sync("MooringSync"), "RetryHandoverMoorings"), "ApplyHandoverMoorings") &&
                Calls(Method(Sync("MooringSync"), "SendRopeState"), "get_NeedsProjection"),
            "Suspended previews and delayed hulls must retain the full handover before periodic publication");
        var promotion = Method(Sync("BoatSync"), "PromoteToDynamicLeader");
        var releaseDock = Method(Sync("MooringSync"), "ReleaseMooringKinematicHold");
        Require(CalledBefore(handover, "MoorTo", "RebindSpringJoint") &&
                CalledBefore(handover, "RebindSpringJoint", "ApplyLength") &&
                CalledBefore(promotion, "set_position", "set_isKinematic") &&
                CalledBefore(promotion, "set_rotation", "set_isKinematic") &&
                CalledBefore(promotion, "set_isKinematic", "set_velocity") &&
                CalledBefore(promotion, "set_angularVelocity", "ReleaseForPromotion") &&
                CalledBefore(promotion, "ReleaseForPromotion", "ResetSafetyMonitor") &&
                CalledBefore(releaseDock, "IsHeld", "set_isKinematic") &&
                CalledBefore(releaseDock, "HoldsPierBody", "set_isKinematic") &&
                CalledBefore(releaseDock, "WaitingForCargo", "set_isKinematic") &&
                Calls(Method(Sync("MooringSync"), "HoldKinematicWhileWaitingDock"), "WaitingForCargo") &&
                CalledBefore(releaseDock, "set_isKinematic", "RebindForBody"),
            "Handover must reconnect retained links and rebind after the promotion physics transition");
        var npc = Method(Sync("NpcBoatSync"), "ApplyRemote");
        Require(Calls(Method(Sync("NpcBoatSync"), "Capture"), "get_velocity") &&
                !Calls(Method(Sync("NpcBoatSync"), "Capture"), "CaptureMotionRate") &&
                Calls(Method(Sync("NpcBoatSync"), "SendNpcBatch"), "CaptureMotionRate") &&
                Calls(Method(Sync("NpcBoatSync"), "DrainNpcBaseline"), "CaptureMotionRate"),
            "The join baseline must preserve native velocity even when its separate presentation rate is zero");
        var receive = Method(Sync("NpcBoatSync"), "OnNpcBoatState");
        var resume = Method(Sync("NpcBoatSync"), "ReleaseSlavedBoat");
        Require(!Calls(npc, "get_timeScale") && !npc.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld &&
                    i.Operand is FieldReference f && (f.Name == "Velocity" || f.Name == "MotionRate")) &&
                receive.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
                    f.Name == "Velocity" && i.Previous.Operand is FieldReference source && source.Name == "RealVel") &&
                receive.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "MotionRate") &&
                !resume.Body.Instructions.Any(i => i.OpCode == OpCodes.Div ||
                    i.Operand is FieldReference f && f.Name == "MotionRate") &&
                resume.Body.Instructions.Any(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f &&
                    f.Name == "paused" && i.Previous.OpCode == OpCodes.Ldc_I4_0) &&
                CalledBefore(resume, "set_isKinematic", "set_velocity") && Calls(resume, "ClearCooldown") &&
                CalledBefore(Method(Sync("BoatSync"), "SetMotion"), "HoldsScopedNearBoat", "set_velocity") &&
                CalledBefore(Method(Sync("BoatSync"), "SetMotion"), "IsHeldBy", "set_velocity"),
            "Pause must preserve the sample, and staging must not publish slaved motion");
        Require(!Calls(Method(Sync("NpcBoatSync"), "ApplyRemote"), "set_velocity") &&
                !Calls(Method(Sync("NpcBoatSync"), "ApplyRemote"), "set_angularVelocity") &&
                Method(Sync("ShipyardPatches"), "PostRegisterUI").Body.Instructions.Any(i =>
                    i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "extraSetting"),
            "Replica velocity must stay managed and late purchase UI must respect ownership");
        var manager = Sync("DynamicBoatCloneManager");
        var coop = dll.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
        Require(Method(coop, "CompleteDedicatedJoin").Body.Instructions.Any(i => i.OpCode == OpCodes.Ldftn &&
                i.Operand is MethodDefinition callbackMethod && Calls(callbackMethod, "HoldAfterJoin")),
            "The committed join must guard the loaded fleet before resuming play");
        Require(FindCalls(Method(Sync("BubbleClientController"), "RemoveVessel"), "RemoveVessel")
                .Any(i => ((MethodReference)i.Operand).DeclaringType.Name == "CoopSessionContext"),
            "Removal must retire the matching authority assignment");
        Require(CalledBefore(Method(Sync("BubbleClientController"), "RemoveVessel"), "RetireVessel", "RemoveVessel") &&
                Calls(Method(Sync("MooringSync"), "RetireVessel"), "Invalidate"),
            "Retire the mooring context and its dock hold before revoking simulation");
        foreach (var builder in new[] { "CloneTemplateCore", "CloneFromPrototype" })
            Require(CalledBefore(Method(manager, builder), "ClearBoatPhysicsPaused", "RegisterHorizonInSwitcher") &&
                    CalledBefore(Method(manager, builder), "ResetCloneHorizon", "RegisterHorizonInSwitcher"),
                "A clone must reset the template's switcher and distance before registration");
        var preKinematic = Method(Sync("NpcBoatPatches"), "PreUpdateKinematic");
        var postKinematic = Method(Sync("NpcBoatPatches"), "PostUpdateKinematic");
        Require(Calls(preKinematic, "HoldsPierBody") && Calls(postKinematic, "HoldsPierBody") &&
                CalledBefore(preKinematic, "get_isKinematic", "HoldsDockBody") &&
                CalledBefore(postKinematic, "HoldsDockBody", "RebindForBody") &&
                CalledBefore(releaseDock, "FindBody", "set_isKinematic") && Calls(releaseDock, "ClearCooldown"),
            "BoatHorizon must not undo the dock wait, and release must target the original body");
        Require(CalledBefore(Method(Sync("ShipyardSync"), "ReleasePier"), "HoldsDockBody", "set_isKinematic") &&
                CalledBefore(Method(Sync("ShipyardSync"), "ReleasePier"), "set_isKinematic", "RebindForBody") &&
                CalledBefore(Method(Sync("ShipyardSync"), "OnBoatPurchase"), "ReleaseBoat", "EnsureHeldIfShowroom") &&
                CalledBefore(handover, "get_connectedBody", "Unmoor") && CalledBefore(apply, "DockFor", "get_connectedBody"),
            "Pier releases, sale and orphaned dock references need a physics transition");
        Require(CalledBefore(Method(manager, "ResetVanillaVesselCore"), "UnownSceneVessel", "EnsureHeldIfShowroom") &&
                Calls(Method(manager, "ApplyVesselAppearanceAndDamage"), "ReleaseShowroomIfHeld") &&
                Calls(Method(manager, "RestoreAllHiddenStoredVanillaVessels"), "RebindForBody") &&
                Calls(Method(Sync("ShipyardSync"), "OnBoatPurchase"), "ReleaseShowroomIfHeld") &&
                CalledBefore(Method(Sync("NpcBoatPatches"), "PreUpdateKinematic"), "EnsureHeldIfShowroom", "IsHeld"),
            "Showroom ownership must follow horizon, sale, manifest and purchase transitions");
    }

    private static void TestHomePlacement(Assembly _, bool refreshOnly)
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
        var hide = Method(manager, "HideStoredVanillaVessel");
        var incoming = Method(module.GetType("SailwindCoop.Sync.MooringSync"), "ReleaseRopesTo");
        var handover = Method(incoming.DeclaringType, "ApplyHandoverMoorings");
        var retryLinks = Method(incoming.DeclaringType, "RetryHandoverMoorings");
        var retryReach = Method(incoming.DeclaringType, "WithinRetryReach");
        var snapshot = Method(manager, "HasActiveStarterConflict");
        var periodic = Method(manager, "HasLiveBerthConflict");
        var activity = module.GetType("SailwindCoop.Sync.BoatActivityPatches");
        var pre = Method(activity, "PreSetHidden");
        var post = Method(activity, "PostSetHidden");
        var ownership = Method(manager, "NeedsOwnershipRestore");
        var nativeCalls = new List<MethodDefinition> { restore, moor, fallback, resolve, complete, live, hide, unhide, incoming, handover, retryLinks, retryReach, snapshot, periodic, pre, post, ownership };
        nativeCalls.AddRange(manager.Methods.Where(m => m.Name == "GetLoadedBerthBody" || m.Name == "LoadedHullBlocksBerth"));
        foreach (var method in nativeCalls)
        {
            Stub(method, "op_Equality", (il, _) => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ceq); });
            Stub(method, "op_Inequality", (il, _) => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Cgt_Un); });
            foreach (string name in new[] { "GetComponent", "GetComponentInChildren", "GetAnchorController", "get_position",
                                          "get_Ready", "get_transform", "get_parent", "RegisteredObject", "GetMooredSpring" })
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
        Stub(ownership, "IsHeldBy", (il, _) => il.Emit(OpCodes.Ldc_I4_0));
        Stub(post, "get_activeInHierarchy", (il, _) => il.Emit(OpCodes.Ldsfld, Field("active", module.TypeSystem.Boolean)));
        Stub(post, "EnsureHeldIfShowroom", (il, _) => { Record(il, "guard "); il.Emit(OpCodes.Ldc_I4_0); });
        Stub(post, "RebindForBody", (il, _) => { Record(il, "wake "); il.Emit(OpCodes.Ldc_I4_1); });
        foreach (var method in new[] { snapshot, periodic })
            Stub(method, "HasHomeBollardConflict", (il, _) => il.Emit(OpCodes.Ldc_I4_0));
        foreach (var method in nativeCalls.Where(m => m.Name == "LoadedHullBlocksBerth"))
        {
            Stub(method, "LocalToReal", (il, _) => il.Emit(OpCodes.Ldarg_0));
            Stub(method, "IsSecured", (il, _) => il.Emit(OpCodes.Ldsfld, Field("secured", module.TypeSystem.Boolean)));
        }
        Stub(live, "BerthSceneReady", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(live, "HasLiveBerthConflict", (il, _) => il.Emit(OpCodes.Ldsfld, Field("occupied", module.TypeSystem.Boolean)));
        Stub(live, "SetPurchaseUiVisible", (il, _) => Record(il, "sale "));
        foreach (string name in new[] { "ResetVanillaVesselCore", "SetPurchaseUiVisible", "SetHorizonManaged",
                                      "set_velocity", "set_angularVelocity", "set_isKinematic" })
            Stub(hide, name, (il, _) => { });
        Stub(hide, "get_isKinematic", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(hide, "TryReleaseOwner", (il, _) =>
        {
            // The held body reads true, but its original flag was false.
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldc_I4_5);
            il.Emit(OpCodes.Ceq);
        });
        foreach (string name in new[] { "ReleaseIncomingMoorings", "UnmoorAndResetAnchor", "ReefAllSails", "SetHorizonManaged" })
            Stub(unhide, name, (il, _) => { });
        Stub(unhide, "set_isKinematic", (il, _) =>
        {
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Stsfld, Field("restoredKinematic", module.TypeSystem.Boolean));
        });
        Stub(unhide, "EnsureHeldIfShowroom", (il, _) => { Record(il, "hold "); il.Emit(OpCodes.Ldc_I4_1); });
        Stub(unhide, "RebindForBody", (il, _) => { Record(il, "rebind "); il.Emit(OpCodes.Ldc_I4_1); });
        Stub(incoming, "IsMoored", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(incoming, "DockFor", (il, _) => il.Emit(OpCodes.Ldnull));
        Stub(incoming, "IsChildOf", (il, _) => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ceq); });
        Stub(incoming, "Unmoor", (il, _) => Record(il, "release "));
        Stub(incoming, "ResetRopePos", (il, _) => Record(il, "deck "));
        var contextCtor = incoming.DeclaringType.Methods.Single(m => m.IsConstructor && m.Parameters.Count == 4);
        Stub(contextCtor, "Suspended", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(retryLinks, "IsConnected", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(retryLinks, "SimulatesBoat", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(retryLinks, "get_unscaledTime", (il, _) => il.Emit(OpCodes.Ldc_R4, 10f));
        Stub(handover, "get_unscaledTime", (il, _) => il.Emit(OpCodes.Ldc_R4, 1f));
        Stub(handover, "PopulateRopesFromMooringSet", (il, _) => { });
        Stub(handover, "FindHandoverDock", (il, stub) => il.Emit(OpCodes.Ldsfld, Field("retryDock", stub.ReturnType)));
        Stub(handover, "ApplyHandoverLink", (il, _) => Record(il, "attach "));
        Stub(retryReach, "TryGetRopeAnchorPos", (il, stub) =>
        {
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Initobj, stub.Parameters[2].ParameterType.GetElementType());
            il.Emit(OpCodes.Ldarg_3);
            il.Emit(OpCodes.Ldc_I4_1);
            il.Emit(OpCodes.Stind_I1);
            il.Emit(OpCodes.Ldc_I4_1);
        });
        Stub(handover, "HoldKinematicWhileWaitingDock", (il, _) => Record(il, "wait "));
        Stub(handover, "IsMoored", (il, _) => il.Emit(OpCodes.Ldc_I4_1));
        Stub(handover, "Unmoor", (il, _) => Record(il, "release "));
        Stub(handover, "ResetRopePos", (il, _) => Record(il, "deck "));
        Stub(handover, "SendRopeState", (il, _) => Record(il, "publish "));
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
        var patchType = runtime.GetType(activity.FullName, true);
        var prefix = patchType.GetMethod(pre.Name, Hidden);
        var postfix = patchType.GetMethod(post.Name, Hidden);
        var horizon = FormatterServices.GetUninitializedObject(prefix.GetParameters()[0].ParameterType);
        foreach (bool wasActive in new[] { false, true })
        foreach (bool active in new[] { false, true })
        {
            Set("asleep", !wasActive);
            Set("active", active);
            Set("trace", "");
            var args = new object[] { horizon, active, null };
            prefix.Invoke(null, args);
            postfix.Invoke(null, new object[] { horizon, args[2] });
            Require((bool)args[2] == wasActive && (string)Get("trace") == (!wasActive && active ? "guard wake " : ""),
                "Only a real inactive-to-active transition may reconnect a hull");
        }
        var objects = Array.CreateInstance(hull.GetType(), 2);
        objects.SetValue(hull, 1);
        bool NeedsRestore() => (bool)mgr.GetMethod(ownership.Name, Hidden).Invoke(null, new object[] { objects, (ushort)1 });
        Require(NeedsRestore(), "A sale remains visible to equal-snapshot refresh after the hold table clears");
        hull.GetType().GetField("extraSetting").SetValue(hull, true);
        Require(!NeedsRestore(), "An unchanged owned hull should not be rebuilt");
        hull.GetType().GetField("extraSetting").SetValue(hull, false);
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
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        if (refreshOnly)
        {
            var coopType = runtime.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var session = FormatterServices.GetUninitializedObject(coopType.GetProperty("Dedicated").PropertyType);
            var bubblesType = session.GetType().GetProperty("Bubbles").PropertyType;
            var ctor = bubblesType.GetConstructors().Single(c => c.GetParameters().Length == 2);
            var bubbles = ctor.Invoke(new[] { FormatterServices.GetUninitializedObject(ctor.GetParameters()[0].ParameterType), null });
            session.GetType().GetField("<Bubbles>k__BackingField", instance).SetValue(session, bubbles);
            coopType.GetProperty("Dedicated").SetValue(coop, session);
            coopType.GetProperty("Instance").SetValue(null, coop);
            var states = (System.Collections.IDictionary)bubblesType.GetField("_knownVesselStates", instance).GetValue(bubbles);
            var recType = runtime.GetType("SailwindCoop.WorldServer.VesselRecord", true);
            var record = Activator.CreateInstance(recType);
            var state = Activator.CreateInstance(states.GetType().GetGenericArguments()[1]);
            var id = Guid.NewGuid();
            const ushort neighbour = 275;
            object Position(float dx) => Activator.CreateInstance(home.GetType(), 9000f + dx, 0f, 0f);
            foreach (var obj in new[] { record, state })
            {
                obj.GetType().GetField("BoatIndex").SetValue(obj, neighbour);
                obj.GetType().GetField("PrefabIndex").SetValue(obj, (int)neighbour);
                obj.GetType().GetField("VesselId").SetValue(obj, id);
                obj.GetType().GetField("Generation").SetValue(obj, 1u);
                obj.GetType().GetField("RealPos").SetValue(obj, Position(60f));
            }
            states.Add(neighbour, state);
            var ownedBody = FormatterServices.GetUninitializedObject(hull.GetType());
            hull.GetType().GetField("extraSetting").SetValue(ownedBody, true);
            Set("SaveableObject", ownedBody);
            Set("Boolean", true);
            Set("Vector3", Position(12f));
            var records = Array.CreateInstance(recType, 1);
            records.SetValue(record, 0);
            bool Blocked() => (bool)mgr.GetMethod(snapshot.Name, Hidden).Invoke(null, new object[] { slot, hull, records });
            Require(!Blocked(), "A passing boat outside this berth must not hide an already visible stock hull");
            var returningStock = (Dictionary<ushort, bool>)mgr.GetField("_conflictHiddenStarters", Hidden).GetValue(null);
            returningStock.Add(slot, false);
            Require(Blocked(), "Fast refresh woke a stock hull while an unsecured neighbour was still only 12 m away");
            Set("secured", true);
            Require(!Blocked(), "A secured adjacent hull must leave its neighbour's berth available");
            Set("secured", false);
            Set("Vector3", Position(20f));
            Require(!Blocked(), "A departing hull which cleared 20 m must not keep the stock hull hidden");
            Set("Vector3", Position(12f));
            // Fast reconnect restores native bodies before RegisterBootstrapVessels fills the new cache.
            recType.GetField("RealPos").SetValue(record, Position(12f));
            states.Clear();
            Require(Blocked(), "Fast refresh woke the hidden hull before its new manifest cache had been seeded");
            recType.GetField("AnchorSet").SetValue(record, true);
            Require(!Blocked(), "A secured adjacent hull in the fresh snapshot must not block a cleared berth");
            recType.GetField("AnchorSet").SetValue(record, false);
            var moorings = (System.Collections.IList)recType.GetField("Moorings").GetValue(record);
            var mooring = Activator.CreateInstance(moorings.GetType().GetGenericArguments()[0]);
            mooring.GetType().GetField("IsActive").SetValue(mooring, true);
            moorings.Add(mooring);
            Require(!Blocked(), "An adjacent hull secured with an active line need not clear both berths");
            mooring.GetType().GetField("IsActive").SetValue(mooring, false);
            Require(Blocked(), "A released line does not secure a departing hull");
            recType.GetField("RealPos").SetValue(record, Position(60f));
            states.Add(neighbour, state);
            state.GetType().GetField("VesselId").SetValue(state, Guid.NewGuid());
            Require(!Blocked(), "A stale local slot occupant must not overrule the fresh vessel list");
            recType.GetField("StorageKind").SetValue(record, (byte)1);
            recType.GetField("RealPos").SetValue(record, Position(3f));
            Require(!Blocked(), "A stored vessel does not occupy a berth");
            recType.GetField("StorageKind").SetValue(record, (byte)0);
            Require(Blocked(), "Even before its local body exists, a snapshot bound for this berth must keep it clear");

            // The first periodic check (2.5 s) can precede the cold-wake fallback. Execute its
            // real conflict predicate, not the stubbed high-level scheduler used by the placement test.
            state.GetType().GetField("VesselId").SetValue(state, id);
            state.GetType().GetField("RealPos").SetValue(state, Position(12f));
            var cold = (HashSet<ushort>)bubblesType.GetField("_freshColdWakeupBoats", instance).GetValue(bubbles);
            cold.Add(neighbour);
            bool StillBlocked() => (bool)mgr.GetMethod(periodic.Name, Hidden).Invoke(null, new object[] { slot, hull });
            Require(StillBlocked(), "First periodic check woke the stock hull at 12 m while its neighbour was pending cold wake");
            cold.Remove(neighbour);
            Set("SaveableObject", null);
            Require(StillBlocked(), "An unavailable body cannot cancel clearance from a current unsecured manifest");
            var anchor = state.GetType().GetField("Anchor").GetValue(state);
            anchor.GetType().GetField("Set").SetValue(anchor, true);
            Require(!StillBlocked(), "A secured adjacent manifest must release the berth without waiting for its body");
            anchor.GetType().GetField("Set").SetValue(anchor, false);
            var lines = Array.CreateInstance(mooring.GetType(), 1);
            mooring.GetType().GetField("IsActive").SetValue(mooring, true);
            lines.SetValue(mooring, 0);
            state.GetType().GetField("Moorings").SetValue(state, lines);
            Require(!StillBlocked(), "A current active mooring secures the adjacent missing hull");
            mooring.GetType().GetField("IsActive").SetValue(mooring, false);
            state.GetType().GetField("RealPos").SetValue(state, Position(20f));
            Require(!StillBlocked(), "Periodic clearance ends at 20 m, including before a body wakes");
            return;
        }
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

        var purchasable = Fake("PurchasableBoat");
        Fake("Rigidbody");
        var hidden = (Dictionary<ushort, bool>)mgr.GetField("_conflictHiddenStarters", Hidden).GetValue(null);
        mgr.GetMethod("HideForBerthConflict", Hidden).Invoke(null, new object[] { slot, hull, purchasable, null, false });
        Require(!hidden[slot], "Conflict hide must record the original dynamic flag from Showroom");
        Set("restoredKinematic", true);
        Set("trace", "");
        Set("occupied", true);
        mgr.GetMethod(live.Name, Hidden).Invoke(null, null);
        Require(hidden.ContainsKey(slot) && (string)Get("trace") == "", "Do not wake into an occupied berth");
        Set("occupied", false);
        mgr.GetMethod(live.Name, Hidden).Invoke(null, null);
        Require(!hidden.ContainsKey(slot) && !(bool)Get("restoredKinematic") &&
                (string)Get("trace") == "move sync anchor rope rope hold sale ",
            "Departure must restore and moor the hidden hull before displaying the purchase sign");

        Set("trace", "");
        Set("asleep", true);
        Require((bool)mgr.GetMethod(unhide.Name, Hidden).Invoke(null, new object[] { slot, hull, true }) && (string)Get("trace") == "rebind ",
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

        var sync = runtime.GetType(incoming.DeclaringType.FullName);
        var recovery = runtime.GetType("SailwindCoop.Sync.MooringRecovery");
        var ledger = Activator.CreateInstance(recovery);
        var context = Activator.CreateInstance(sync, instance, null, new object[] { null, bow, slot, ledger }, null);
        gear.GetType().GetField("ropes").SetValue(gear, ropes);
        sync.GetField("_bm", instance).SetValue(context, gear);
        var apply = sync.GetMethod(handover.Name, instance);
        var link = apply.GetParameters()[1].ParameterType.GetElementType();
        var target = Activator.CreateInstance(link);
        var links = Array.CreateInstance(link, 1);
        links.SetValue(target, 0);
        foreach (bool active in new[] { true, false })
        {
            link.GetField("IsActive").SetValue(target, active);
            Set("trace", "");
            apply.Invoke(context, new object[] { slot, links });
            Require((string)Get("trace") == (active ? "wait release deck " : "release deck publish ") &&
                    (bool)recovery.GetMethod("ContainsKey", instance).Invoke(ledger, new object[] { (ushort)0 }) == active,
                "A missing replacement dock must drop the stale spring locally and retain the saved link without sending an unmoor");
            recovery.GetMethod("Defer", instance).Invoke(ledger, new object[] { links });
            Set("trace", "");
            sync.GetMethod(retryLinks.Name, instance).Invoke(context, null);
            Require((string)Get("trace") == (active ? "wait release deck " : "release deck publish ") &&
                    !(bool)recovery.GetMethod("get_NeedsProjection", instance).Invoke(ledger, null),
                "The first tick after suspension must also remove omitted links, including an empty snapshot");
            recovery.GetMethod("Defer", instance).Invoke(ledger, new object[] { links });
            sync.GetMethod("CancelHandoverRetry", instance).Invoke(context, new object[] { 0 });
            Set("trace", "");
            sync.GetMethod(retryLinks.Name, instance).Invoke(context, null);
            Require((string)Get("trace") == "" && !(bool)recovery.GetMethod("get_NeedsProjection", instance).Invoke(ledger, null),
                "A new mooring accepted before retry must survive a delayed full or empty snapshot");
        }
        Fake("retryDock");
        link.GetField("IsActive").SetValue(target, true);
        link.GetField("SpringLength").SetValue(target, 2f);
        foreach (float distance in new[] { 40f, 4f })
        {
            Set("Vector3", Activator.CreateInstance(home.GetType(), distance, 0f, 0f));
            recovery.GetMethod("Defer", instance).Invoke(ledger, new object[] { links });
            Set("trace", "");
            sync.GetMethod(retryLinks.Name, instance).Invoke(context, null);
            Require(((string)Get("trace")).Contains("attach ") == (distance == 4f),
                "The first deferred retry must not attach a short spring to a dock the vessel has left");
        }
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

    private static void TestPausedNpcBaseline(Assembly asm)
    {
        var rate = asm.GetType("SailwindCoop.Net.WorldClockRates", true).GetMethod("CaptureMotionRate", Hidden);
        var vec = asm.GetType("UnityEngine.Vector3") ?? Assembly.Load("UnityEngine.CoreModule").GetType("UnityEngine.Vector3", true);
        var msgType = asm.GetType("SailwindCoop.Net.NpcBoatStateMsg", true);
        var entryType = msgType.GetNestedType("Entry");
        foreach (float scale in new[] { 0f, 1f, 4f })
        {
            float motionRate = (float)rate.Invoke(null, new object[] { scale, scale * 0.02f, 0.02f });
            object entry = Activator.CreateInstance(entryType);
            entryType.GetField("RealVel").SetValue(entry, Activator.CreateInstance(vec, 3f, 0f, 0f));
            var entries = Array.CreateInstance(entryType, 1);
            entries.SetValue(entry, 0);
            object sent = Activator.CreateInstance(msgType);
            msgType.GetField("Boats").SetValue(sent, entries);
            msgType.GetField("MotionRate").SetValue(sent, motionRate);
            var writer = new LiteNetLib.Utils.NetDataWriter();
            msgType.GetMethod("Serialize").Invoke(sent, new object[] { writer });
            var reader = new LiteNetLib.Utils.NetDataReader(writer.CopyData());
            object received = Activator.CreateInstance(msgType);
            msgType.GetMethod("Deserialize").Invoke(received, new object[] { reader });
            object decoded = ((Array)msgType.GetField("Boats").GetValue(received)).GetValue(0);
            float native = (float)vec.GetField("x").GetValue(entryType.GetField("RealVel").GetValue(decoded));
            float rendered = native * (float)msgType.GetField("MotionRate").GetValue(received);
            Require(native == 3f && rendered == 3f * scale,
                "A paused baseline erased native momentum or failed to stop wall-clock presentation");
        }
    }

    private static void TestRetiredMoorings(Assembly asm)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        var sync = asm.GetType("SailwindCoop.Sync.MooringSync", true);
        var singleton = sync.GetProperty("Instance");
        var previous = singleton.GetValue(null);
        try
        {
            var fleet = Activator.CreateInstance(sync, Activator.CreateInstance(asm.GetType("SailwindCoop.Net.NetClock", true)));
            object Ledger(ushort slot) => sync.GetMethod("RecoveryFor", instance).Invoke(fleet, new object[] { slot });
            var old = Ledger(10020);
            var other = Ledger(10030);
            old.GetType().GetMethod("Defer", instance).Invoke(old, new object[] { null });
            sync.GetMethod("RetireVessel", instance).Invoke(fleet, new object[] { (ushort)10020 });
            var replacement = Ledger(10020);
            Require(replacement != old && Ledger(10030) == other &&
                    !(bool)replacement.GetType().GetMethod("get_NeedsProjection", instance).Invoke(replacement, null),
                "An unloaded sale must retire only the removed vessel's recovery");
        }
        finally { singleton.SetValue(null, previous); }
    }

    private static void TestRelocationWake(Assembly asm)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const ushort id = 40;
        var type = asm.GetType("SailwindCoop.Sync.BubbleClientController", true);
        var controller = Activator.CreateInstance(type, Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext")), null);
        var manifestType = asm.GetType("SailwindCoop.Net.VesselManifestDto", true);
        object state = Activator.CreateInstance(manifestType);
        object Field(string name) => type.GetField(name, flags).GetValue(controller);
        object Call(string name, params object[] args) => type.GetMethod(name, flags).Invoke(controller, args);
        var pending = (HashSet<ushort>)Field("_pendingRelocatedPierMoorings");
        ((System.Collections.IDictionary)Field("_knownVesselStates"))[id] = state;
        ((Dictionary<ushort, float>)Field("_pendingColdWakeupDeadlines"))[id] = 12f;
        void Check(object incoming, bool handled, bool preserve)
        {
            object[] args = { id, incoming, false };
            Require((bool)Call("ConsumeColdWakeupMooring", args) == handled && (bool)args[2] == preserve,
                "Cold wake skipped an authoritative anchor or lost a local fallback");
        }
        Check(state, false, false);
        Call("MarkColdWakeupMooringHandled", id, false);
        Check(state, true, false);
        Call("MarkColdWakeupMooringHandled", id, true);
        Check(state, true, true);
        Check(state, false, false);
        Call("MarkColdWakeupMooringHandled", id, true);
        Check(Activator.CreateInstance(manifestType), false, false);
        var anchor = manifestType.GetField("Anchor").GetValue(state);
        anchor.GetType().GetField("Set").SetValue(anchor, true);
        Call("MarkColdWakeupMooringHandled", id, true);
        Check(state, true, false);
        Call("RecordInitialDockAttempt", id, false);
        Call("NotifyHandoverPromoted", id);
        Require(pending.Contains(id), "Promotion consumed a refused pier attempt");
        Call("RecordInitialDockAttempt", id, true);
        Require(!pending.Contains(id), "An accepted attempt must not restart every frame");
        Call("RecordInitialDockAttempt", id, false);
        controller.GetType().GetMethod("Clear").Invoke(controller, null);
        Require(pending.Count == 0, "A deferred mooring crossed session teardown");
    }

    private static void TestDeferredTow(Assembly asm)
    {
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        const string hull = "Sea/World[0]/Tug[1]";
        var sync = asm.GetType("SailwindCoop.Sync.MooringSync", true);
        var context = FormatterServices.GetUninitializedObject(sync);
        object Initialize(string name)
        {
            var field = sync.GetField(name, flags);
            object value = Activator.CreateInstance(field.FieldType);
            field.SetValue(context, value);
            return value;
        }
        var requests = (System.Collections.IDictionary)Initialize("_dockRequests");
        var states = (System.Collections.IDictionary)Initialize("_clientStates");
        var missing = (HashSet<ushort>)Initialize("_missingApplyDock");
        string[] paths = { hull + "/cleat[0]", "Sea/World[0]/Tug[10]/cleat[0]", "Sea/Dock[0]" };
        for (ushort index = 0; index < paths.Length; index++)
        {
            var deferred = Activator.CreateInstance(requests.GetType().GetGenericArguments()[1]);
            var request = deferred.GetType().GetField("Request", flags);
            var message = Activator.CreateInstance(request.FieldType);
            request.FieldType.GetField("DockId").SetValue(message, paths[index]);
            request.SetValue(deferred, message);
            requests.Add(index, deferred);
            var state = Activator.CreateInstance(states.GetType().GetGenericArguments()[1]);
            var wireType = state.GetType().GetGenericArguments()[0];
            var wire = Activator.CreateInstance(wireType);
            wireType.GetField("DockId").SetValue(wire, paths[index]);
            var kind = wireType.GetField("Kind");
            kind.SetValue(wire, Enum.Parse(kind.FieldType, "Moor"));
            state.GetType().GetMethod("Receive").Invoke(state, new object[] { 0u, 0u, 0u, wire, false });
            states.Add(index, state);
            missing.Add(index);
        }
        sync.GetMethod("ForgetDeferredDocks", flags).Invoke(context, new object[] { hull });
        for (ushort index = 0; index < paths.Length; index++)
        {
            var state = states[index];
            bool queued = state.GetType().GetField("_state", flags).GetValue(state) != null;
            Require(queued == (index != 0) && requests.Contains(index) == queued && missing.Contains(index) == queued,
                "Only requests to the relocated tug should be retired");
        }
    }

    private static void TestDockPublication(Assembly asm)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic;
        const ushort boat = 40;
        var sync = asm.GetType("SailwindCoop.Sync.MooringSync", true);
        var context = FormatterServices.GetUninitializedObject(sync);
        var recovery = asm.GetType("SailwindCoop.Sync.MooringRecovery", true);
        var ledger = Activator.CreateInstance(recovery);
        var link = asm.GetType("SailwindCoop.Net.MooringLinkDto", true);
        var missing = Activator.CreateInstance(link);
        link.GetField("IsActive").SetValue(missing, true);
        var links = Array.CreateInstance(link, 1);
        links.SetValue(missing, 0);
        recovery.GetMethod("Replace", instance).Invoke(ledger, new object[] { links });
        sync.GetField("_boatId", instance).SetValue(context, boat);
        sync.GetField("_pendingHandoverMoorings", instance).SetValue(context, ledger);
        var hold = sync.GetField("_kinematicHoldDeadline", instance);
        var initial = sync.GetField("_pendingInitialMooringDeadline", instance);
        bool Check(string method) => (bool)sync.GetMethod(method, instance).Invoke(context, new object[] { boat });
        void Begin() => sync.GetMethod("BeginDockWait", instance).Invoke(context, null);
        bool Expired(float now) => (bool)sync.GetMethod("DockHoldExpired", instance).Invoke(context, new object[] { now });
        hold.SetValue(context, 14.5f);
        Begin();
        Require((float)hold.GetValue(context) == 14.5f && Check("BlocksVesselPublication"),
            "A replacement snapshot disabled the running timeout or published a frozen body");
        Require(!Expired(14f) && Expired(14.5f), "A missing handover dock must not pin the hull indefinitely");
        initial.SetValue(context, 16f);
        Require(!Expired(15f) && !Expired(17f),
            "The hull drifted before the starter retry could attach, extend for loading or drop its anchor");
        initial.SetValue(context, 0f);
        Require(Expired(17f), "Finishing the starter retry extended an unrelated handover hold");
        hold.SetValue(context, -1f);
        Require(!Check("BlocksVesselPublication") && Check("HasPendingInitialOrHandoverMooring"),
            "Retrying a missing dock must preserve the link without blocking an owner save");
        Begin();
        Require((float)hold.GetValue(context) == 0f, "An expired wait blocked the next hold");
        recovery.GetMethod("Replace", instance).Invoke(ledger, new object[] { null });
        initial.SetValue(context, 0.1f);
        Require(Check("BlocksVesselPublication") && Check("HasPendingInitialOrHandoverMooring"),
            "An initial retry must remain pending until the dock tick resolves it");
        initial.SetValue(context, 0f);
        Require(!Check("BlocksVesselPublication") && !Check("HasPendingInitialOrHandoverMooring"),
            "Finished dock wait leaked into the next checkpoint");
    }

    private static void TestDeferredLinks(Assembly asm)
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
        var recovery = asm.GetType("SailwindCoop.Sync.MooringRecovery", true);
        var ledger = Activator.CreateInstance(recovery);
        var link = asm.GetType("SailwindCoop.Net.MooringLinkDto", true);
        var capture = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(link));
        var saved = Activator.CreateInstance(link);
        link.GetField("IsActive").SetValue(saved, true);
        link.GetField("IsVesselTarget").SetValue(saved, true);
        link.GetField("MooringIndex").SetValue(saved, (byte)2);
        object Call(string method, params object[] args) => recovery.GetMethod(method, instance).Invoke(ledger, args);
        foreach (int count in new[] { 1, 0 })
        {
            var links = Array.CreateInstance(link, count);
            if (count != 0) links.SetValue(saved, 0);
            Call("Defer", links);
            capture.Add(Activator.CreateInstance(link));
            Call("MergeInto", capture);
            var pending = (Array)Call("PendingLinks");
            Require((bool)Call("get_NeedsProjection") && capture.Count == count && pending.Length == count &&
                    (count == 0 || capture[0] == saved && pending.GetValue(0) == saved),
                "A stale local spring escaped into a checkpoint before the deferred handover");
            Call("Replace", pending);
            Require(!(bool)Call("get_NeedsProjection"), "A consumed snapshot would replay on the next retry");
            Call("Defer", links);
            Call("Supersede", (ushort)2);
            capture.Clear();
            capture.Add(Activator.CreateInstance(link));
            capture.Add(saved);
            Call("MergeInto", capture);
            Require(capture.Count == 1 && capture[0] == saved && ((Array)Call("PendingLinks")).Length == 0,
                "A newer mooring must survive checkpoint capture without reviving an unrelated line");
            Call("Defer", null as object);
            Call("MergeInto", capture);
            Require(capture.Count == 0, "A later handover inherited an earlier rope exception");
        }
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
