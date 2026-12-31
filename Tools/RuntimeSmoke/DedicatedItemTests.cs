using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static class DedicatedItemTests
{
    private static void VerifyNativeRangeEvictionWiring()
    {
        string game = typeof(DedicatedItemTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
            .Cast<System.Reflection.AssemblyMetadataAttribute>().First(x => x.Key == "GameDir").Value;
        using var vanilla = AssemblyDefinition.ReadAssembly(System.IO.Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
        var fixedUpdate = vanilla.MainModule.GetType("ItemRigidbody").Methods.Single(m => m.Name == "FixedUpdate");
        var instr = fixedUpdate.Body.Instructions.ToList();
        int marker = instr.FindIndex(i => Equals(i.Operand, " is out of range and not on boat, destroying!"));
        var destroySites = Enumerable.Range(0, instr.Count).Where(i =>
            instr[i].Operand is MethodReference call && call.DeclaringType.Name == "ShipItem" && call.Name == "DestroyItem").ToArray();
        Check(marker >= 4 && destroySites.Length == 1 && destroySites[0] == marker + 5 &&
              instr[marker - 4].OpCode == Mono.Cecil.Cil.OpCodes.Ldarg_0 &&
              instr[marker - 3].OpCode == Mono.Cecil.Cil.OpCodes.Ldfld &&
              instr[marker + 2].Operand is MethodReference debug && debug.Name == "Log",
            "installed native distance eviction no longer matches the guarded call");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var patches = plugin.MainModule.GetType("SailwindCoop.Sync.ItemPatches");
        var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
        MethodDefinition Method(TypeDefinition type, string name) => type.Methods.Single(m => m.Name == name);
        int Call(MethodDefinition m, string name) => m.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference c && c.Name == name);
        var eviction = Method(patches, "NativeItemRangeEviction");
        var retain = Method(items, "RetainAuthoritativeProjection");
        Check(Call(retain, "IsBubbleLeader") >= 0 && Call(retain, "LocalFinanced") >= 0 &&
              Call(retain, "IsCurrentItemEntry") >= 0 && Call(retain, "IsCurrentItemEntry") < Call(retain, "LocalFinanced") &&
              Call(eviction, "RetainAuthoritativeProjection") < Call(eviction, "Invoke") &&
              eviction.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally),
            "range guard must run before loan collection, protect locally financed replicas and unwind the eviction marker");
        Check(Method(patches, "Apply").Body.Instructions.Any(i => Equals(i.Operand, "BindNativeItemRangeEviction")) &&
              Call(Method(patches, "NativeItemRangeEviction"), "RetainAuthoritativeProjection") >= 0 &&
              Call(Method(patches, "NativeItemRangeEviction"), "RetainAuthoritativeProjection") <
                  Call(Method(patches, "NativeItemRangeEviction"), "DestroyItem") &&
              Call(Method(patches, "PostWarehouseDestroy"), "ObserveCompletedItemDestruction") >= 0,
            "game hook must record only actual eviction/destruction and preserve the authority copy");
        var depart = Method(items, "ObserveItemLeavingRegistry");
        Check(Call(depart, "RetiresSharedIdentity") >= 0 && Call(depart, "RetiresSharedIdentity") < Call(depart, "BroadcastDespawn") &&
              Call(Method(items, "RetryItemProjectionLosses"), "SendReadyPing") >= 0 &&
              Call(Method(items, "ResolveClient"), "MayRecreateLostProjection") >= 0,
            "scene disappearance bypassed the retire fence or lost bounded same-ID manifest recovery");
    }

    internal static void Run(Action<string, Action> test)
    {
        test("A stored crate or cart replica completes collision suppression when its native body starts late", () =>
        {
            string game = typeof(DedicatedItemTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .Cast<System.Reflection.AssemblyMetadataAttribute>().First(x => x.Key == "GameDir").Value;
            using var vanilla = AssemblyDefinition.ReadAssembly(System.IO.Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var nativeStart = vanilla.MainModule.GetType("ItemRigidbody").Methods.Single(m => m.Name == "Start");
            var sync = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            MethodDefinition Method(string name) => sync.Methods.SingleOrDefault(m => m.Name == name);
            bool Calls(MethodDefinition m, string name) => m != null &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
            Check(nativeStart.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld &&
                      i.Operand is FieldReference f && f.Name == "rigidbody") && Calls(nativeStart, "AddCollider"),
                "native Start must still create the delayed body and its collision shapes");
            var finish = Method("FinishStoredReplicaStart");
            Check(Calls(Method("OnItemRigidbodyStart"), "FinishStoredReplicaStart") &&
                Calls(finish, "TryGetValue") && Calls(finish, "CrateIdOf") && Calls(finish, "CargoPortOf") &&
                finish.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "NativeContainerReplica") &&
                Calls(finish, "ApplyNativeContainerReplica"),
                "the new rigidbody never resumes its already-accepted native container projection");
            var apply = Method("ApplyNativeContainerReplica");
            Check(Calls(apply, "SetKinematic") && Calls(apply, "set_detectCollisions") && Calls(apply, "ToggleCollider"),
                "the resumed path must suppress the real body and proxy colliders, not just the item renderer");
        });
        test("Given deck restoration consumes canonical body pose before native hull projection", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            MethodDefinition Method(string name) => items.Methods.Single(m => m.Name == name);
            string[] Calls(MethodDefinition m) => m.Body.Instructions.Select(i => i.Operand as MethodReference)
                .Where(mr => mr != null).Select(mr => mr.Name).ToArray();
            bool Before(MethodDefinition m, string first, string second)
            {
                var calls = Calls(m);
                return Array.IndexOf(calls, first) >= 0 && Array.IndexOf(calls, first) < Array.IndexOf(calls, second);
            }
            var on = Method("OnSpawnObject");
            var queue = Method("QueueRestoredItem");
            var flush = Method("FlushRestoredItems");
            var reconcile = Method("ReconcileDedicatedBootstrapItemsInPlace");
            var native = Method("ConvertBodyLocalToHullLocal");
            Check(Before(on, "IsDedicatedServerRestorePush", "TryAcceptServerRestore") &&
                Before(on, "TryAcceptServerRestore", "QueueRestoredItem") &&
                queue.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "_restoringItems") &&
                Calls(queue).Contains("set_Item") &&
                !Calls(queue).Contains("ConvertBodyLocalToHullLocal") &&
                !Calls(queue).Contains("ConvertHullLocalToBodyLocal"),
                "signed restore must queue the original snapshot, not convert live-item coordinates");
            Check(Before(flush, "ResolveRestoredItemPlacement", "FromSnapshot") &&
                Before(flush, "FromSnapshot", "ReconcileDedicatedBootstrapItemsInPlace"),
                "actual direct restore flush must use tested canonical mapper and the normal bootstrap projection");
            var convert = reconcile.Body.Instructions.Single(i => i.Operand is MethodReference mr && mr.Name == "ConvertBodyLocalToHullLocal");
            var before = reconcile.Body.Instructions.Take(reconcile.Body.Instructions.IndexOf(convert)).Reverse().Take(14).ToList();
            Check(before.Any(i => i.Operand is FieldReference f && f.Name == "LocalPos") &&
                before.Any(i => i.Operand is FieldReference f && f.Name == "LocalRot") &&
                Before(reconcile, "ConvertBodyLocalToHullLocal", "ApplyWirePose") &&
                Before(reconcile, "ConvertBodyLocalToHullLocal", "SpawnClientItem"),
                "actual restored record body pose is passed to the native hull projection before materialization");
            Check(Before(native, "ResolveSaveableBody", "TransformPoint") &&
                Before(native, "TransformPoint", "InverseTransformPoint"),
                "native hull projection must use the saveable body and actual hull transforms, not confuse their frames");
        });

        test("Nearby stationary shore snapshots hydrate only a missing authoritative item", () =>
        {
            var policy = typeof(ItemDisappearancePolicy).GetMethod("CanHydrateColdShore",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            Check(policy != null, "missing cold-shore hydration policy");
            bool Eligible(params object[] args) => (bool)policy.Invoke(null, args);
            Check(Eligible(true, true, true, false), "near live shore row with no replica must hydrate");
            Check(!Eligible(false, true, true, false) && !Eligible(true, false, true, false) &&
                  !Eligible(true, true, false, false) && !Eligible(true, true, true, true),
                "foreign, stale/tombstoned, far or already reserved replica must not hydrate");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => items.Methods.Any(m => m.Name == method &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target));
            Check(Calls("OnSpawnObject", "TryApplyNearbyShoreSnapshot") &&
                  Calls("TryApplyNearbyShoreSnapshot", "IsServerPushInDedicated") &&
                  Calls("TryApplyNearbyShoreSnapshot", "CanHydrateColdShore") &&
                  Calls("TryApplyNearbyShoreSnapshot", "CachedLocalItemIds") &&
                  Calls("TryApplyNearbyShoreSnapshot", "Active") &&
                  Calls("TryApplyNearbyShoreSnapshot", "MayRecreateLostProjection") &&
                  Calls("TryApplyNearbyShoreSnapshot", "BindClientSpawn") &&
                  Calls("TryApplyNearbyShoreSnapshot", "SpawnClientItem"),
                "cold recovery must be wired to the actual dedicated snapshot dispatch and preserve native identities");
        });
        test("Verified current spawn repairs an evicted replica at its new position, not its old one", () =>
        {
            Check(ItemDisappearancePolicy.ProjectionPoseInReach(true, true, false), "near current authority spawn blocked by distant eviction");
            Check(!ItemDisappearancePolicy.ProjectionPoseInReach(false, true, false), "unverified pose bypassed distant eviction");
            Check(!ItemDisappearancePolicy.ProjectionPoseInReach(true, false, true), "old location recreated a currently distant item");
            Check(ItemDisappearancePolicy.SpawnNotOlder(12, 31, 12, 30) &&
                  ItemDisappearancePolicy.SpawnNotOlder(13, 1, 12, 30) &&
                  !ItemDisappearancePolicy.SpawnNotOlder(12, 29, 12, 30) &&
                  !ItemDisappearancePolicy.SpawnNotOlder(11, 99, 12, 30), "projection freshness must order revision then tick");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => items.Methods.Single(m => m.Name == method).Body.Instructions.Any(
                i => i.Operand is MethodReference call && call.Name == target);
            Check(Calls("OnSpawnObject", "ObserveProjectionSpawn") && Calls("ObserveProjectionSpawn", "IsFromServer") &&
                  Calls("MayRecreateLostProjection", "ProjectionSpawnSourceCurrent") &&
                  Calls("MayRecreateLostProjection", "CachedLocalItemIds") &&
                  Calls("RetryItemProjectionLosses", "ProjectionInReach"), "recovery must preserve source, cache and original manifest checks");
        });
        test("Native replica eviction is never retirement; confirmed gameplay and a private belt stay authorized", () =>
        {
            Check(ItemDisappearancePolicy.FromNativeDestroy(true, true, true) == ItemDisappearance.RangeEviction,
                "range cause was overwritten by a generic native call");
            Check(!ItemDisappearancePolicy.RetiresSharedIdentity(true, ItemDisappearance.RangeEviction) &&
                  !ItemDisappearancePolicy.RetiresSharedIdentity(true, ItemDisappearance.Unknown),
                "authority retired a mere scene disappearance");
            Check(ItemDisappearancePolicy.FromNativeDestroy(false, false, false) == ItemDisappearance.Unknown &&
                  ItemDisappearancePolicy.FromNativeDestroy(false, false, true) == ItemDisappearance.NativeDestruction &&
                  ItemDisappearancePolicy.FromNativeDestroy(false, true, false) == ItemDisappearance.NativeDestruction,
                "unrecognized game build must fail closed without blocking an explicit game action");
            Check(ItemDisappearancePolicy.RetiresSharedIdentity(true, ItemDisappearance.NativeDestruction) &&
                  ItemDisappearancePolicy.RetiresSharedIdentity(true, ItemDisappearance.PrivateBelt) &&
                  !ItemDisappearancePolicy.RetiresSharedIdentity(false, ItemDisappearance.NativeDestruction),
                "explicit retirement/private belt was lost or leaked through a guest");
            VerifyNativeRangeEvictionWiring();
        });
        test("BoatLocalItems cache-pack is never retirement and foreign-bubble boat items never publish world spawns", () =>
        {
            Check(ItemDisappearancePolicy.IsNativeCacheParent(-2, sinkingPackWindow: false) &&
                  ItemDisappearancePolicy.IsNativeCacheParent(-2, sinkingPackWindow: true),
                "BoatLocalItems out-of-range (-2) cache marker must always be recognized");
            Check(ItemDisappearancePolicy.IsNativeCacheParent(-3, sinkingPackWindow: true) &&
                  !ItemDisappearancePolicy.IsNativeCacheParent(-3, sinkingPackWindow: false),
                "sinking marker (-3) must only count as cache pack during recovery blackout, never for salvaged live items");
            Check(!ItemDisappearancePolicy.IsNativeCacheParent(-1, true) &&
                  !ItemDisappearancePolicy.IsNativeCacheParent(0, true) &&
                  !ItemDisappearancePolicy.IsNativeCacheParent(10080, true),
                "ordinary world/boat parentObject values must not be treated as cache packs");
            Check(ItemDisappearancePolicy.FromNativeDestroy(false, true, true, true) == ItemDisappearance.LocalCachePack &&
                  ItemDisappearancePolicy.FromNativeDestroy(true, true, true, true) == ItemDisappearance.LocalCachePack,
                "native cache pack must classify as LocalCachePack even with range hook bound or input active");
            Check(!ItemDisappearancePolicy.RetiresSharedIdentity(true, ItemDisappearance.LocalCachePack) &&
                  !ItemDisappearancePolicy.RetiresSharedIdentity(false, ItemDisappearance.LocalCachePack),
                "BoatLocalItems cache pack must never retire or tombstone shared item identity");
            const ushort noBoat = ushort.MaxValue;
            Check(!ItemDisappearancePolicy.CanAuthorPassiveBoatSpawn(true, 10080, noBoat, false, true),
                "unsimulated foreign/prewarming boat must not publish passive spawns or world-frame poses");
            Check(ItemDisappearancePolicy.CanAuthorPassiveBoatSpawn(true, 10080, noBoat, true, true) &&
                  ItemDisappearancePolicy.CanAuthorPassiveBoatSpawn(true, noBoat, noBoat, false, false) &&
                  ItemDisappearancePolicy.CanAuthorPassiveBoatSpawn(false, 10080, noBoat, false, true),
                "simulated boats, loose shore items and non-dedicated sessions must remain publishable");
            Check(ItemDisappearancePolicy.CanAuthorPassiveBoatSpawn(true, 40, noBoat, false, false),
                "items on an unpurchased showroom hull, which no bubble simulates, must still publish in World frame");
            Check(ItemDisappearancePolicy.HoldsForeignBoatPose(true, false, 0) &&
                  ItemDisappearancePolicy.HoldsForeignBoatPose(true, true, 0) &&
                  !ItemDisappearancePolicy.HoldsForeignBoatPose(true, true, 7) &&
                  !ItemDisappearancePolicy.HoldsForeignBoatPose(false, true, 0),
                "a release from the hand must be sent even from a boat outside the bubble");

            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var patches = plugin.MainModule.GetType("SailwindCoop.Sync.ItemPatches");
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            bool Calls(TypeDefinition type, string method, string target) => type.Methods.Any(m => m.Name == method &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target));
            Check(Calls(patches, "PreDestroy", "IsNativeCacheParent") &&
                  Calls(patches, "PreDestroy", "PatchParentObject") &&
                  Calls(patches, "PreDestroy", "TryCapturePreDestroyEvictionPos") &&
                  Calls(patches, "PostWarehouseDestroy", "ObserveCompletedItemDestruction"),
                "PreDestroy must capture parentObject and pre-ExitBoat eviction pose before ExitBoat mutates them");
            Check(Calls(items, "SpawnSupportIndex", "GetParentObject") &&
                  Calls(items, "SpawnSupportIndex", "FindByIndex"),
                "SpawnSupportIndex must read SaveablePrefab.GetParentObject() on frame-0 BoatLocalItems unpack");
            Check(Calls(items, "IsForeignDedicatedBoat", "IsDedicatedKnownVessel") &&
                  Calls(items, "IsForeignDedicatedBoat", "CanAuthorPassiveBoatSpawn") &&
                  Calls(items, "Tick", "HoldsForeignBoatPose") &&
                  Calls(items, "RefreshItems", "IsStaleForeignCopy") &&
                  Calls(items, "RefreshItems", "RemoveStaleForeignCopies"),
                "foreign means a server vessel outside the bubble, and its stale cached copies are removed instead of re-identified");
            Check(Calls(items, "BroadcastSpawn", "IsForeignDedicatedBoat") &&
                  Calls(items, "SendManifest", "IsOnForeignDedicatedBoat") &&
                  Calls(items, "Tick", "IsOnForeignDedicatedBoat") &&
                  Calls(items, "SendExtraState", "IsOnForeignDedicatedBoat") &&
                  Calls(items, "RefreshItems", "IsOnForeignDedicatedBoat") &&
                  Calls(items, "TryPublishAuthor", "IsOnForeignDedicatedBoat"),
                "foreign-bubble boat guard must cover BroadcastSpawn, SendManifest, Tick, SendExtraState, RefreshItems and TryPublishAuthor");
        });
        test("A deck item being packed into the boat cache is no longer published", () =>
        {
            Check(ItemDisappearancePolicy.IsLeavingScene(false, -2) && ItemDisappearancePolicy.IsLeavingScene(true, -1),
                "an item marked for the cache, or already taken off its boat by DestroyItem, must not be sent");
            Check(!ItemDisappearancePolicy.IsLeavingScene(false, -1) && !ItemDisappearancePolicy.IsLeavingScene(false, 0) &&
                  !ItemDisappearancePolicy.IsLeavingScene(false, 10080) && !ItemDisappearancePolicy.IsLeavingScene(false, -3),
                "shore items, deck items and cargo salvaged from a wreck must stay publishable");

            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            int Call(string method, string target) => items.Methods.Single(m => m.Name == method).Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference call && call.Name == target);
            Check(Call("Tick", "IsLeavingScene") >= 0 && Call("Tick", "IsLeavingScene") < Call("Tick", "PeekWirePose") &&
                  Call("SendExtraState", "IsLeavingScene") >= 0 &&
                  Call("SendExtraState", "IsLeavingScene") < Call("SendExtraState", "BuildSemanticProbe"),
                "both leader streams must skip a leaving item before they read its pose or lost hook");
            bool Destroying(string method) => items.Methods.Single(m => m.Name == method).Body.Instructions
                .Any(i => i.Operand is FieldReference f && f.Name == "_destroyingItems");
            Check(Destroying("ObserveCompletedItemDestruction") && Destroying("BroadcastSpawn") && Destroying("SendCrateBeforeContents"),
                "a packed item must be marked at once and refused by spawns and by a crate sent before its contents");
        });
        test("Shore items on a wall or a hook follow the origin shift of their hook", () =>
        {
            using var game = AssemblyDefinition.ReadAssembly(System.IO.Path.Combine(
                typeof(DedicatedItemTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                    .Cast<System.Reflection.AssemblyMetadataAttribute>().First(x => x.Key == "GameDir").Value,
                "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
            bool Sets(string type, string method, string field) => game.MainModule.GetType(type).Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.Name == field);
            Check(Sets("ShipItem", "OnDrop", "attached") && !Sets("ShipItem", "OnDrop", "inStove") &&
                  Sets("HangableItem", "ConnectJoint", "attached") && Sets("HangableItem", "ConnectJoint", "inStove"),
                "the game no longer marks wall items as attached only, and hung lamps as attached and inStove");
            Check(game.MainModule.GetType("HangableItem").Methods.Single(m => m.Name == "LateUpdate").Body.Instructions
                    .Any(i => i.Operand is float offset && offset == -0.128f),
                "the native lamp offset from its hook changed");

            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var hooks = plugin.MainModule.GetType("SailwindCoop.Sync.HooksHangMoreCompat");
            bool Calls(TypeDefinition type, string method, string target) => type.Methods.Any(m => m.Name == method &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target));
            Check(Calls(items, "ResolveWorldPoseTransform", "FollowShoreLampHook") &&
                  Calls(items, "FollowShoreLampHook", "ReadVanillaLampSocketClaim") &&
                  Calls(items, "FollowShoreLampHook", "ResolveWorldPoseTransform") &&
                  Calls(items, "FollowShoreLampHook", "NativeHangPosition"),
                "a hung shore lamp must be placed from its hook after the hook itself is resolved");
            Check(Calls(hooks, "Project", "ResolveWorldPoseTransform"),
                "a tool must not copy a stale hook visual into its own body");
        });
        test("Out-of-range unparented WorldShore items read and sync origin-shifted itemRigidbody pose", () =>
        {
            Check(ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(
                    usePlayerFrame: false, held: false, sold: true, onBoat: false, hasVisualParent: false,
                    proxyEnabled: true, proxyShiftedByOrigin: true, outOfRange: true,
                    inBox: false, inSlot: false, inStove: false),
                "unparented out-of-range loose shore item must use its origin-shifted itemRigidbody");
            Check(!ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, false, true, true, false, false, false, false),
                "in-range item must stay on item.transform");
            Check(!ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, false, false, true, true, false, false, false),
                "disabled puppet proxy must never override item.transform");
            Check(!ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, true, true, true, true, false, false, false),
                "already-parented item shifts with its parent and must not override item.transform");
            Check(!ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, false, true, false, true, false, false, false),
                "proxy outside FloatingOriginManager must not be treated as shifted");
            Check(!ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(true, false, true, false, false, true, true, true, false, false, false) &&
                  !ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, true, true, false, false, true, true, true, false, false, false) &&
                  !ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, false, false, false, true, true, true, false, false, false) &&
                  !ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, true, false, true, true, true, false, false, false) &&
                  !ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, false, true, true, true, true, false, false) &&
                  !ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, false, true, true, true, false, true, false) &&
                  !ItemDisappearancePolicy.ShouldUseShiftedWorldProxy(false, false, true, false, false, true, true, true, false, false, true),
                "held, unsold, boat, container, slot or stove items must not use shifted world proxy");

            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => items.Methods.Any(m => m.Name == method &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target));
            Check(Calls("RetainAuthoritativeProjection", "ResolveWorldPoseTransform") &&
                  Calls("TryCapturePreDestroyEvictionPos", "ResolveWorldPoseTransform") &&
                  Calls("ObserveCompletedItemDestruction", "ResolveWorldPoseTransform") &&
                  Calls("PeekWirePose", "ResolveWorldPoseTransform") &&
                  Calls("BuildPose", "ResolveWorldPoseTransform") &&
                  Calls("ResolveWorldPoseTransform", "ShouldUseShiftedWorldProxy") &&
                  Calls("ResolveWorldPoseTransform", "ReadItemRigidbodyKinematicGuards") &&
                  Calls("ResolveWorldPoseTransform", "SetPositionAndRotation"),
                "origin-shifted proxy resolution must reuse ReadItemRigidbodyKinematicGuards and cover retain, pre-destroy eviction and wire pose builders");
            Check(items.Fields.All(f => f.Name != "ProxyOutOfRangeRef"),
                "duplicate ProxyOutOfRangeRef reflection cache must not exist");
            Check(items.Methods.Any(m => m.Name == "SpawnClientItem" &&
                m.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.DeclaringType.Name == "FloatingOriginManager" && fr.Name == "instance")),
                "SpawnClientItem must parent world-frame spawns to FloatingOriginManager.instance.transform");
        });
        test("Faulted stored replica baseline requests coalesce and survive cooldown or loading", () =>
        {
            var request = new ItemMembershipReconcileRequest();
            request.Queue();
            Check(!request.TakeWhenReady(2, true, false), "loading or host cannot send its own baseline request");
            request.Queue();
            Check(request.TakeWhenReady(3, true, true) && !request.TakeWhenReady(3, true, true), "coalesced request missed or sent twice");
            request.Queue();
            Check(!request.TakeWhenReady(4, true, true) && !request.TakeWhenReady(9, true, false) &&
                  request.TakeWhenReady(10, true, true), "cooldown or changed authority lost the pending request");
            request.Queue();
            Check(!request.TakeWhenReady(11, false, false) && !request.TakeWhenReady(16, true, true),
                "already restored items request a second baseline after becoming ready");
        });
        test("Dedicated crate retry rejects expiry, replaced custody, and inactive authority before native mutation", () =>
        {
            Check(CrateRetryFence.Decide(true, true, true, 1, 2) == CrateRetryDecision.Apply, "current crate command blocked");
            Check(CrateRetryFence.Decide(true, true, true, 2, 2) == CrateRetryDecision.Reject, "expired crate command reached physics");
            Check(CrateRetryFence.Decide(true, true, false, 1, 2) == CrateRetryDecision.Reject, "changed hand/source reached physics");
            Check(CrateRetryFence.Decide(true, false, true, 1, 2) == CrateRetryDecision.Discard &&
                  CrateRetryFence.Decide(false, true, true, 1, 2) == CrateRetryDecision.Discard,
                "old authority or replaced item can still apply or acknowledge a stale command");
            int faults = 0;
            for (int wait = 0; wait < 40; wait++)
                Check(!CrateRetryFence.RecordProjectionFault(ref faults, false, 8), "late source exhausted the retry budget");
            Check(faults == 0, "source or native wait consumed fault budget");
            for (int failed = 1; failed <= 8; failed++)
                Check(CrateRetryFence.RecordProjectionFault(ref faults, true, 8) == (failed == 8), "native fault threshold");
            Check(!CrateRetryFence.RecordProjectionFault(ref faults, true, 8) && faults == 8, "resync repeats without a newer baseline");
        });
        test("D1-1 Dedicated item control waits for BubbleAssign before and after authority reset", () =>
        {
            var auth = new CoopSessionContext();
            bool Controls(bool dedicated) => auth.HasBubbleAssignment ? auth.SimulatesBoat(12) :
                DedicatedItemPolicy.CanControlUnassigned(dedicated);
            Check(!Controls(true) && Controls(false), "unassigned network items must not use solo control");
            auth.ApplyBubbleAssign(1, 1, 42, 42, new ushort[] { 12 }, Array.Empty<ushort>(), true);
            Check(Controls(true), "assigned leader lost boat item control");
            auth.Reset();
            Check(!Controls(true) && Controls(false), "authority reset re-enabled Dedicated item control");
        });

        test("D1-3 Dedicated applied trades survive retry as reconciliation, never as a local commit", () =>
        {
            var journal = new Dictionary<string, string>();
            var world = Guid.NewGuid();
            var trade = Guid.NewGuid();
            TradeSaleJournal.CommitCargo(journal, world, trade);
            var reloaded = new Dictionary<string, string>(journal);
            Check(TradeSaleJournal.IsCargoCommitted(reloaded, world, trade) &&
                  !TradeSaleJournal.IsCargoCommitted(reloaded, Guid.NewGuid(), trade), "trade identity crossed worlds");
            var pending = new List<Guid> { trade, Guid.NewGuid() };
            var review = new List<Guid>();
            Check(!DedicatedItemPolicy.StageForReconciliation(false, pending, review, trade) &&
                  pending.Count == 2 && review.Count == 0, "a removal awaiting its receipt must stay pending");
            Check(DedicatedItemPolicy.StageForReconciliation(true, pending, review, trade) &&
                  !DedicatedItemPolicy.StageForReconciliation(true, pending, review, trade) &&
                  pending.Count == 1 && !pending.Contains(trade) && review.SequenceEqual(new[] { trade }),
                  "a reconnect would resubmit the applied batch or duplicate review");
        });

        test("D1-7 unloaded houses do not starve ready boats; retry, replacement, cancellation and reset are bounded", () =>
        {
            var queue = new DeferredBootstrapSpawns<string>(4097);
            Check(queue.Enqueue(1, "house") && queue.Enqueue(2, "boat") && queue.Enqueue(1, "house2") &&
                  queue.Count == 2, "duplicate queue entry");
            for (int i = 0; i < 1000; i++)
            {
                Check(queue.Rotate(out var home) == 1 && home == "house2", "lost distant house");
                Check(queue.Rotate(out var hull) == 2 && hull == "boat", "starved boat");
            }
            Check(queue.BeginAttempt(2), "waiting for boat consumed retry budget");
            queue.Remove(2);
            Check(!queue.TryGet(2, out _) && queue.Count == 1, "successful spawn not removed");
            for (int i = 0; i < DeferredBootstrapSpawns<string>.MaxAttempts; i++)
                Check(queue.BeginAttempt(1), "premature expiry while attempting spawn");
            Check(!queue.BeginAttempt(1) && queue.Count == 0, "unbounded failing spawn");
            for (int i = 1; i <= queue.Capacity; i++)
                Check(queue.Enqueue(i, "wait"), "capacity lower than advertised");
            Check(!queue.Enqueue(int.MaxValue, "overflow") && queue.Enqueue(2, "new"), "capacity bypass or update lost");
            for (int i = 1; i <= queue.Capacity; i++)
                Check(queue.Rotate(out var row) == i && row == (i == 2 ? "new" : "wait"),
                    "round-robin lost or reordered a stored item across the old 4096 limit");
            queue.Clear();
            Check(queue.Count == 0 && !queue.TryGet(2, out _), "old world survived clear");
            var ledger = new ClientItemLedger();
            ledger.TryAcceptSnapshot(1, 3, 0, 0, true);
            Check(!DedicatedItemPolicy.Superseded(ledger, 1, 3, 3), "valid baseline was dropped");
            Check(DedicatedItemPolicy.Superseded(ledger, 1, 2, 2) &&
                  DedicatedItemPolicy.Superseded(ledger, 1, 3, 4), "newer snapshot ignored");
            ledger.MarkTombstone(1);
            Check(DedicatedItemPolicy.Superseded(ledger, 1, 3, 3), "tombstoned item could respawn");
        });

        test("Large-world bootstrap: cold join retains 65537 stored items through save staging and deferred queues", () => Program.WithRuntimeAssembly(asm =>
        {
            const int count = 65537;
            const System.Reflection.BindingFlags hidden = System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
            Type RuntimeType(string name) => asm.GetType("SailwindCoop." + name, true);
            int limit = (int)RuntimeType("WorldServer.JoinBootstrapCodec").GetField("MaxItems").GetRawConstantValue();
            var data = Activator.CreateInstance(RuntimeType("WorldServer.JoinBootstrapData"));
            data.GetType().GetField("WorldId").SetValue(data, "cold-join-large-storage");
            var rows = (System.Collections.IList)data.GetType().GetField("Items").GetValue(data);
            var itemType = RuntimeType("WorldServer.ItemRecord");
            for (uint id = 1; id <= count; id++)
            {
                var row = Activator.CreateInstance(itemType);
                itemType.GetField("ItemId").SetValue(row, id);
                itemType.GetField("PrefabIndex").SetValue(row, 1);
                itemType.GetField("SceneKey").SetValue(row, "inv:100");
                rows.Add(row);
            }
            var synth = RuntimeType("Sync.ClientBootstrapSynthesizer");
            var build = synth.GetMethods(hidden).Single(m => m.Name == "SynthesizeSaveContainer" && m.GetParameters().Length == 3);
            var template = System.Text.Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n");
            var deferred = (System.Collections.IList)Activator.CreateInstance(rows.GetType());
            var save = build.Invoke(null, new object[] { template, data, deferred });
            var complete = synth.GetMethod("CompleteJoinSaveBytes", hidden);
            var bytes = (byte[])complete.Invoke(null, new object[] { save, deferred, null, null });
            Check(bytes.Length > 0 && deferred.Count == count && deferred[count - 1] == rows[count - 1] &&
                  ((System.Collections.IList)save.GetType().GetField("savedPrefabs").GetValue(save)).Count == 0,
                "stored item lost or passed to the native loader");

            var syncType = RuntimeType("Sync.ItemSync");
            var sync = Activator.CreateInstance(syncType, System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null, new[] {
                Activator.CreateInstance(RuntimeType("Net.NetClock")), Activator.CreateInstance(RuntimeType("Net.NetRegistry"))
            }, null);
            string[] queues = { "_pendingDedicatedBootstrapSpawns", "_pendingSpawns", "_pendingBootstrapMemberships", "_projectionLosses" };
            int Budget(string name)
            {
                var queue = syncType.GetField(name, hidden).GetValue(sync);
                return (int)queue.GetType().GetField("Capacity", hidden).GetValue(queue);
            }
            int legacy = (int)RuntimeType("WorldServer.JoinBootstrapCodec").GetField("LegacyMaxItems").GetRawConstantValue();
            Check(queues.All(n => Budget(n) == legacy), "ordinary P2P / unnegotiated queues inherited the larger budget");
            var setBudget = syncType.GetMethod("SetWorldSnapshotItemBudget", hidden);
            setBudget.Invoke(sync, new object[] { true });
            syncType.GetMethod("QueueColdBootstrapMemberships", hidden).Invoke(sync, new[] { data, deferred });
            var queueSpawn = syncType.GetMethod("QueuePendingSpawn", hidden);
            var spawnType = RuntimeType("Net.SpawnObjectMsg");
            for (int id = 1; id <= count; id++)
            {
                var spawn = Activator.CreateInstance(spawnType);
                spawnType.GetField("InstanceId").SetValue(spawn, id);
                queueSpawn.Invoke(sync, new[] { spawn });
            }
            foreach (string name in new[] { "_pendingDedicatedBootstrapSpawns", "_pendingSpawns",
                "_pendingBootstrapMemberships", "_projectionLosses" })
            {
                var queue = syncType.GetField(name, hidden).GetValue(sync);
                Check((int)queue.GetType().GetField("Capacity", hidden).GetValue(queue) == limit,
                    name + " cannot hold the full bootstrap");
                if (name == "_pendingDedicatedBootstrapSpawns" || name == "_pendingSpawns")
                    Check((int)queue.GetType().GetProperty("Count", hidden).GetValue(queue) == count &&
                          (bool)queue.GetType().GetMethod("ContainsKey", hidden).Invoke(queue, new object[] { count }),
                        name + " silently lost a deferred item");
            }
            setBudget.Invoke(sync, new object[] { false });
            Check(queues.All(n => Budget(n) == legacy), "a new legacy connection retained the previous larger queue cap");
            rows.Add(rows[0]);
            try
            {
                build.Invoke(null, new[] { template, data, Activator.CreateInstance(rows.GetType()) });
                Check(false, "duplicate item identity would overwrite a deferred item");
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is System.IO.InvalidDataException) { }
            while (deferred.Count <= limit) deferred.Add(rows[0]);
            try
            {
                complete.Invoke(null, new object[] { save, deferred, null, null });
                Check(false, "deferred list larger than the wire limit was accepted");
            }
            catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is System.IO.InvalidDataException) { }
        }));

        test("Restored wall support requires matching walk pose and contact, not merely a nearby wall", () =>
        {
            Check(DedicatedItemPolicy.WallProxyAligned(0.0001f, -1f) &&
                  DedicatedItemPolicy.WallContactMatches(0.0001f, 0.999f),
                  "equivalent quaternion or rounded support rejected");
            Check(!DedicatedItemPolicy.WallProxyAligned(0.01f, 1f) &&
                  !DedicatedItemPolicy.WallProxyAligned(0f, 0.9f) &&
                  !DedicatedItemPolicy.WallContactMatches(0.01f, 1f) &&
                  !DedicatedItemPolicy.WallContactMatches(0f, -1f) &&
                  !DedicatedItemPolicy.WallContactMatches(0f, 0.8f) &&
                  !DedicatedItemPolicy.WallContactMatches(float.NaN, 1f) &&
                  !DedicatedItemPolicy.WallProxyAligned(0f, float.PositiveInfinity),
                  "stale, invalid or wrong-facing support accepted");
        });

        test("Wall checks precede passive writes but do not move, release or classify an old holder", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            string[] Calls(string method) => items.Methods.Single(m => m.Name == method)
                .Body.Instructions.Select(i => i.Operand as MethodReference).Where(m => m != null)
                .Select(m => m.Name).ToArray();
            const string gate = "CanPublishRestoredWallPose";
            bool Before(string method, string target)
            {
                var calls = Calls(method);
                return Array.IndexOf(calls, gate) >= 0 && Array.IndexOf(calls, gate) < Array.IndexOf(calls, target);
            }
            Check(Calls("IsSharedSaveableItem").Contains(gate) && Calls("CanPublishPassiveSpawn").Contains(gate) &&
                Calls("CanPublishPassiveSpawn").Contains("IsAuthoritativeLiveItem") &&
                Calls("SendManifest").Contains("CanPublishPassiveSpawn") &&
                items.Methods.Any(m => m.Name == "RefreshItems" && m.Body.Instructions.Any(i =>
                    i.Operand is MethodReference call && call.Name == "CanPublishPassiveSpawn")) &&
                !Calls("BroadcastSpawn").Contains(gate) &&
                Before("Tick", "BuildStateReusable") && Before("SendExtraState", "BuildSemanticProbe"),
                "unverified wall pose can be re-authored after bootstrap or takeover");
            var body = Calls(gate);
            Check(body.Contains("get_IsDedicatedActive") && body.Contains("IsAttached") &&
                body.Contains("IsHanging") && body.Contains("CrateIdOf") && body.Contains("CargoPortOf") &&
                body.Contains("ParentBoat") && body.Contains("IsDedicatedBubbleBoat") &&
                !body.Contains("GetItemRigidbody") &&
                body.Contains("ComputeProxyPoseForItem") && body.Contains("RaycastNonAlloc") &&
                body.Contains("WallProxyAligned") && body.Contains("WallContactMatches") &&
                !body.Any(n => n.StartsWith("set_") || n == "SetProxyAttached" || n == "MoveProxyToItem" ||
                    n == "MoveItemToProxy" || n == "SetPositionAndRotation"),
                "geometry missing, non-wall attachment conflated or old pose changed");
            Check(Before2("OnSpawnObject", "NoteGivenItem", "IsDedicatedServerRestorePush") &&
                Before2("OnSpawnObject", "NoteGivenItem", "TryApplyNearbyShoreSnapshot") &&
                Before2("OnItemRigidbodyStart", "ReleaseGivenItem", "PuppetStarted") &&
                Calls("ReleaseGivenItem").Contains("SetProxyAttached") && !Calls("ReleaseGivenItem").Contains("MoveProxyToItem"),
                "a wall instrument given by an administrator stays in the air until somebody takes it");
            bool Before2(string method, string first, string second) => Calls(method).Contains(first) &&
                Array.IndexOf(Calls(method), first) < Array.IndexOf(Calls(method), second);
            Check(!Calls("NotifyDrop").Contains(gate) && !Calls("NotifyPickup").Contains(gate) &&
                Calls("IsLooseHandoverItem").Contains("CanEnterPendingDynamic"),
                "the guard must not block explicit player actions or add mounted hooks to loose handover");
            // CaptureSettledItems passes GetComponent<ShipItem>() here. Static
            // scenery can still be a valid positive-ID SaveablePrefab; prove the
            // compiled Unity overloaded null check returns before HasStableIdentity.
            var observer = items.Methods.Single(m => m.Name == "TryObserveRetainedEmbeddedWall").Body.Instructions;
            var nullCheck = observer.FirstOrDefault(i =>
                i.Operand is MethodReference called && called.Name == "op_Equality" &&
                called.DeclaringType.FullName == "UnityEngine.Object" &&
                i.Previous?.OpCode.Code == Mono.Cecil.Cil.Code.Ldnull &&
                i.Previous?.Previous?.OpCode.Code == Mono.Cecil.Cil.Code.Ldarg_0);
            var nullBranch = nullCheck?.Next;
            var nullReturn = nullBranch?.OpCode.Code == Mono.Cecil.Cil.Code.Brtrue ||
                nullBranch?.OpCode.Code == Mono.Cecil.Cil.Code.Brtrue_S
                ? nullBranch.Operand as Mono.Cecil.Cil.Instruction
                : nullBranch?.OpCode.Code == Mono.Cecil.Cil.Code.Brfalse ||
                    nullBranch?.OpCode.Code == Mono.Cecil.Cil.Code.Brfalse_S
                    ? nullBranch.Next : null;
            var identity = observer.Single(i => i.Operand is MethodReference called && called.Name == "HasStableIdentity");
            Check(nullCheck != null && observer.IndexOf(nullCheck) < observer.IndexOf(identity) &&
                nullReturn?.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_0 && nullReturn.Next?.OpCode.Code == Mono.Cecil.Cil.Code.Ret,
                "a valid scenery saveable with no live ShipItem must short-circuit before dereferencing item identity");
            var retain = Calls("TryObserveRetainedEmbeddedWall");
            Check(retain.Contains(gate) && retain.Contains("GuardsNativeLampPlacement") &&
                retain.Contains("CaptureSnapshot") && retain.Contains("get_ItemLedger") &&
                !retain.Any(n => n.StartsWith("set_") || n == "SetPositionAndRotation" || n == "Send"),
                "the Embedded fallback can observe a current passive wall, but cannot move or publish it");

            var bubbles = plugin.MainModule.GetType("SailwindCoop.Sync.BubbleClientController");
            var periodic = bubbles.Methods.Single(m => m.Name == "CaptureCurrentCheckpoint").Body.Instructions;
            var embedded = bubbles.Methods.Single(m => m.Name == "CaptureEmbeddedOwnerCheckpoint").Body.Instructions;
            Check(periodic.Any(i => i.Operand is MethodReference called && called.Name == "CaptureCheckpoint" &&
                    i.Previous.OpCode.Code == Mono.Cecil.Cil.Code.Ldnull) &&
                embedded.Any(i => i.Operand is MethodReference called && called.Name == "CaptureCheckpoint" &&
                    i.Previous.OpCode.Code != Mono.Cecil.Cil.Code.Ldnull),
                "only the Embedded in-process checkpoint capture collects retention witnesses");
        });

        test("A blocked first deck spawn resumes only for its original item under current authority", () =>
        {
            var ledger = new ClientItemLedger();
            var original = new object();
            bool Resume(object current, ushort boat = 10, bool authority = true) =>
                DedicatedItemPolicy.MayResumeDeckSpawn(ledger, 501, original, current, 10, boat, authority);
            Check(Resume(original), "lost a new item after deck release");
            Check(!Resume(new object()) && !Resume(null) && !Resume(original, 1000) && !Resume(original, 10, false),
                "replayed a replaced item or a previous deck assignment");
            ledger.TryAcceptSnapshot(501, 1, 10, 0, true);
            Check(!Resume(original), "server restore was published as a new item");
            ledger.MarkTombstone(501);
            Check(!Resume(original), "retired item was recreated");
        });

        test("Cold wake merges partial native cargo with absent deck IDs exactly once", () =>
        {
            var represented = new HashSet<int> { 11 };
            var spawned = new List<int>();
            foreach (int id in new[] { 11, 12, 12, 13, 14 })
                if (DedicatedItemPolicy.ReserveColdDeckSpawn(represented, id, id == 13, id == 14))
                    spawned.Add(id);
            Check(spawned.SequenceEqual(new[] { 12 }) && represented.SetEquals(new[] { 11, 12 }),
                "cached A must not suppress missing B or respawn live C or an unavailable item");
            Check(!DedicatedItemPolicy.ReserveColdDeckSpawn(new HashSet<int>(), 11, true, false),
                "after native unpack a second wake must keep the original A");
        });

        test("In-place rejoin retries a delayed hull or house only on the unclaimed original item", () =>
        {
            var original = new object();
            var replacement = new object();
            Check(DedicatedItemPolicy.MayRetryPlacement(original, original, 79, 79, false, false),
                "live identity was mistaken for a completed placement");
            Check(!DedicatedItemPolicy.MayRetryPlacement(original, replacement, 79, 79, false, false) &&
                  !DedicatedItemPolicy.MayRetryPlacement(original, original, 79, 81, false, false) &&
                  !DedicatedItemPolicy.MayRetryPlacement(original, original, 79, 79, true, false) &&
                  !DedicatedItemPolicy.MayRetryPlacement(original, original, 79, 79, false, true),
                "delayed parent replaced a newer attachment, claim or different prefab");
        });

        test("D4-1 Steam invites do not turn on peer networking; Dedicated still verifies Steam identity", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.FullName == type).Methods.Single(m => m.Name == name);
            var steamNative = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Net.SteamNative");
            Check(!steamNative.Methods.Where(m => m.HasBody).SelectMany(m => m.Body.Instructions)
                    .Any(i => i.Operand is MethodReference called && called.DeclaringType.FullName == "Steamworks.SteamNetworking") &&
                  plugin.MainModule.Types.All(t => t.FullName != "SailwindCoop.Net.SteamRelay"),
                "the player client must not enable or handle Steam peer networking");
            Check(Find("SailwindCoop.Net.SteamNative", "Init").Body.Instructions.Any(i =>
                    i.Operand is MethodReference called && called.Name == "add_OnGameRichPresenceJoinRequested"),
                "the Steam invite callback must still be registered");
            var auth = Find("SailwindCoop.WorldServer.IdentityStore", "AuthorizeJoin").Body.Instructions;
            int keyProof = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "Verify"));
            int resolve = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "TryResolveVerifiedSteamAccount"));
            int ban = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "IsVerifiedSteamAccountBanned"));
            int bind = auth.IndexOf(auth.Single(i => i.Operand is MethodReference called && called.Name == "TryBindVerifiedSteamAccount"));
            Check(keyProof < resolve && resolve < ban && ban < bind,
                "Steam binding or moderation must follow successful identity and resolver checks");
        });

        test("Dedicated demotion keeps local hands and repromotion advances remote playback without rewinding", () =>
        {
            var tracked = new Dictionary<string, uint> { ["right"] = 7, ["left"] = 7, ["belt"] = 7, ["visitor"] = 9 };
            var scratch = new List<string> { "old" };
            DedicatedItemPolicy.RetainOwnHandTracking(tracked, 7, scratch);
            Check(tracked.Keys.OrderBy(x => x).SequenceEqual(new[] { "belt", "left", "right" }) && scratch.Count == 0,
                "demotion lost local pointer or belt tracking or retained the previous remote holder");
            Check(DedicatedItemPolicy.MaySeedRemoteHand(9, -1, null, 9, 20) &&
                  DedicatedItemPolicy.MaySeedRemoteHand(9, -1, 10, 9, 20) &&
                  !DedicatedItemPolicy.MaySeedRemoteHand(9, -1, 20, 9, 20) &&
                  !DedicatedItemPolicy.MaySeedRemoteHand(9, -1, 30, 9, 20) &&
                  !DedicatedItemPolicy.MaySeedRemoteHand(7, -1, null, 9, 20) &&
                  !DedicatedItemPolicy.MaySeedRemoteHand(9, 0, null, 9, 20),
                "the latest source sample seeds an empty/older remote stream only");
            Check(!DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(3, 9, null, 3, 9, 20) &&
                  !DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(3, 9, 10, 3, 9, 20) &&
                  DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(3, 9, 20, 3, 9, 20) &&
                  DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(3, 9, 30, 3, 9, 20) &&
                  !DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(3, 9, 30, 4, 9, 20) &&
                  !DedicatedItemPolicy.IsDuplicateLeaderHandSnapshot(3, 9, 30, 3, 10, 20),
                "first/newer playback and a changed hand revision/holder reach state admission; duplicate or older replay does not");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            string[] Calls(string method) => items.Methods.Single(m => m.Name == method).Body.Instructions
                .Select(i => i.Operand as MethodReference).Where(m => m != null).Select(m => m.Name).ToArray();
            Check(Calls("OnBubbleAuthorityChanged").Contains("RetainOwnHandTracking") &&
                Calls("OnBubbleAuthorityChanged").Contains("ClearClientHeldPose") &&
                Calls("TryApplyItemState").Count(s => s == "StartLeaderHandPlayback") == 2 &&
                !items.Methods.Single(m => m.Name == "TryApplyItemState").Body.Instructions.Any(
                    i => i.Operand is FieldReference f && f.Name == "HeldSample") &&
                Calls("TryApplyItemState").Contains("LeaderHandSnapshotAlreadyBuffered") &&
                Calls("LeaderHandSnapshotAlreadyBuffered").Contains("IsDuplicateLeaderHandSnapshot") &&
                Calls("StartLeaderHandPlayback").Contains("MaySeedRemoteHand"),
                "both new and already-observed server hand snapshots must reach the same tick guard on promotion");
            var policy = plugin.MainModule.GetType("SailwindCoop.Sync.DedicatedItemPolicy");
            Check(new[] { "MaySeedRemoteHand", "IsDuplicateLeaderHandSnapshot" }.All(name =>
                    policy.Methods.Single(m => m.Name == name).Body.Instructions.Any(
                        i => i.Operand is MethodReference called && called.Name == "AdvancesRemoteHandSample")),
                "early duplicate suppression and promotion playback use one shared tick comparison");
            var role = Calls("OnBubbleAuthorityChanged");
            Check(Array.IndexOf(role, "SendUnpublishedItems") >= 0 && Array.IndexOf(role, "PublishUnansweredItems") >= 0 &&
                Calls("SendUnpublishedItems").Contains("TryPublishAuthor") && Calls("SendUnpublishedItems").Contains("KnownServerItem") &&
                Calls("SendUnpublishedItems").Contains("RefreshItems") &&
                Calls("PublishUnansweredItems").Contains("TakeUnanswered") && Calls("PublishUnansweredItems").Contains("RefreshItems") && Calls("PublishUnansweredItems").Contains("TryPublishAuthor"),
                "a change of leader must not forget items the server has not heard of");
            var receive = Calls("OnSpawnObject");
            int apply = Array.IndexOf(receive, "TryApplyItemState");
            int committed = Array.IndexOf(receive, "CommittedObserverPose");
            int playback = Array.IndexOf(receive, "PushRemoteItemPose");
            Check(apply >= 0 && committed > apply && playback > committed &&
                Array.IndexOf(receive, "StartLeaderHandPlayback") < 0,
                "demoted observers rehydrate only presentation after normal item state admission");
        });

        test("Dedicated promotion keeps hidden and stored replicas out of loose physics", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            string Called(Mono.Cecil.Cil.Instruction i) => (i.Operand as MethodReference)?.Name;
            var promote = Find("OnBubbleAuthorityChanged").Body.Instructions;
            var stored = promote.Single(i => Called(i) == "PreserveStoredItemOnPromotion");
            var branch = stored.Next;
            var setPuppets = promote.Where(i => Called(i) == "SetPuppet").ToList();
            Check((branch.OpCode.Code == Mono.Cecil.Cil.Code.Brtrue || branch.OpCode.Code == Mono.Cecil.Cil.Code.Brtrue_S) &&
                branch.Operand is Mono.Cecil.Cil.Instruction skip && setPuppets.Count > 0 &&
                setPuppets.All(s => promote.IndexOf(skip) > promote.IndexOf(s)),
                "the actual promotion callback must not unpuppet a protected stored object");
            var preserve = Find("PreserveStoredItemOnPromotion").Body.Instructions;
            Check(preserve.Any(i => Called(i) == "TryGet") &&
                preserve.Any(i => Called(i) == "ReferenceEquals" ||
                    i.OpCode.Code == Mono.Cecil.Cil.Code.Bne_Un || i.OpCode.Code == Mono.Cecil.Cil.Code.Bne_Un_S) &&
                preserve.Any(i => Called(i) == "FreezePendingStoredReplica") &&
                preserve.Any(i => Called(i) == "ApplyNativeContainerReplica"),
                "pending identity and actual native container both protect promotion");
            var frozen = Find("FreezePendingStoredReplica").Body.Instructions;
            Check(frozen.Any(i => Called(i) == "ResetItemPose") &&
                frozen.Any(i => Called(i) == "SetRemoteInventoryVisual") && frozen.Any(i => Called(i) == "SetPuppet") &&
                frozen.Any(i => Called(i) == "MoveProxyToItem") &&
                Find("RetryPendingBootstrapMemberships").Body.Instructions.Any(i => Called(i) == "FreezePendingStoredReplica"),
                "unready replicas must suppress renderers and physical proxy even if the body starts late");
            var finish = Find("FinishBootstrapMembershipVisual").Body.Instructions;
            Check(finish.Any(i => Called(i) == "ApplyNativeContainerReplica") &&
                finish.Any(i => Called(i) == "IsBubbleLeader") && finish.Any(i => Called(i) == "SetPuppet"),
                "actual resolved membership uses native storage; a resolved loose item restores the current role");
        });

        test("Vanilla lamp hook accepts only its exact connected native body", () =>
        {
            string game = typeof(DedicatedItemTests).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyMetadataAttribute), false)
                .Cast<System.Reflection.AssemblyMetadataAttribute>().First(x => x.Key == "GameDir").Value;
            using var native = AssemblyDefinition.ReadAssembly(System.IO.Path.Combine(game, "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
            var hanging = native.MainModule.GetType("HangableItem");
            var ordinaryIsHanging = hanging.Methods.Single(m => m.Name == "IsHanging");
            var ordinaryConnect = hanging.Methods.Single(m => m.Name == "ConnectJoint");
            Check(ordinaryIsHanging.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "currentHook") &&
                  !ordinaryIsHanging.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == "get_connectedBody"),
                "native IsHanging is no longer just the untrusted collider claim");
            Check(ordinaryConnect.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == "set_connectedBody"),
                "the verified native socket must actually connect the expected body");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            int CallAt(string method, string target) => items.Methods.Single(m => m.Name == method).Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference call && call.Name == target);
            Check(CallAt("HasVerifiedNativeLampHook", "ReadVanillaLampSocketClaim") >= 0 &&
                  CallAt("HasVerifiedNativeLampHook", "get_connectedBody") >= 0 &&
                  CallAt("HasVerifiedNativeLampHook", "GetBody") >= 0, "native verification must check exact socket and body");
            Check(CallAt("NotifyLampHook", "HasVerifiedNativeLampHook") >= 0 &&
                  CallAt("NotifyLampHook", "HasVerifiedNativeLampHook") < CallAt("NotifyLampHook", "SnapHangableToHook") &&
                  CallAt("ApplyAcceptedItemRequest", "TryReplayVanillaLampSocket") >= 0 &&
                  CallAt("TryReplayVanillaLampSocket", "HasVerifiedNativeLampHook") < CallAt("TryReplayVanillaLampSocket", "OnItemClick") &&
                  CallAt("DisconnectHangable", "ClearUnbackedNativeLampClaim") < CallAt("DisconnectHangable", "DisconnectJoint"),
                "native click, replay and detach must not accept a wrong socket or clear another occupant");

            var replay = items.Methods.Single(m => m.Name == "TryReplayVanillaLampSocket");
            var clickOffset = replay.Body.Instructions[CallAt(replay.Name, "OnItemClick")].Offset;
            var cleanupOffset = replay.Body.Instructions[CallAt(replay.Name, "RestoreFailedNativeLampAttempt")].Offset;
            Check(replay.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally &&
                    h.TryStart.Offset <= clickOffset && clickOffset < h.TryEnd.Offset &&
                    h.HandlerStart.Offset <= cleanupOffset && cleanupOffset < h.HandlerEnd.Offset) &&
                  CallAt("RestoreFailedNativeLampAttempt", "get_connectedBody") >= 0 &&
                  CallAt("RestoreFailedNativeLampAttempt", "get_connectedBody") < CallAt("RestoreFailedNativeLampAttempt", "RemoveJoint") &&
                  CallAt("RestoreFailedNativeLampAttempt", "ClearUnbackedNativeLampClaim") >= 0,
                "failed replay, including native exceptions, must clear only a new empty joint");
            var hhm = plugin.MainModule.GetType("SailwindCoop.Sync.HooksHangMoreCompat");
            Check(CallAt("NotifyLampHook", "IsAttached") >= 0 &&
                  CallAt("NotifyLampHook", "IsAttached") < CallAt("NotifyLampHook", "HasVerifiedNativeLampHook") &&
                  hhm.Methods.Single(m => m.Name == "AttachPostfixCore").Body.Instructions.Any(i =>
                      i.Operand is MethodReference call && call.Name == "Send"),
                "an explicit HHM bond bypasses native-joint rejection and keeps its own publication path");
        });
        test("Native lamp lab uses read-only witness and only projects an authoritative receipt", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            var patches = plugin.MainModule.GetType("SailwindCoop.Sync.ItemPatches");
            var session = plugin.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            int CallAt(TypeDefinition t, string method, string target) =>
                t.Methods.Single(m => m.Name == method).Body.Instructions.ToList()
                    .FindIndex(i => i.Operand is MethodReference call && call.Name == target);
            var yard = plugin.MainModule.GetType("SailwindCoop.Sync.ShipyardSync");
            Check(session.Methods.Single(m => m.Name == "HandleNativeLampDelivery").Body.Instructions.Count(i =>
                    i.Operand is MethodReference call && call.Name == "MatchesLease") == 2 &&
                  CallAt(yard, "OnRefitRequest", "BlocksNativeFittingRefit") >= 0 &&
                  CallAt(yard, "OnRefitRequest", "BlocksNativeFittingRefit") < CallAt(yard, "OnRefitRequest", "ReplaceConfiguration"),
                "both fitting probes use the activated lease and queued refits recheck before applying");
            Check(CallAt(items, "WitnessNativeLampSocket", "HasVerifiedNativeLampHook") >= 0 &&
                  CallAt(items, "WitnessNativeLampSocket", "TryReplayVanillaLampSocket") < 0 &&
                  CallAt(items, "WitnessNativeLampSocket", "DropItem") < 0 &&
                  CallAt(items, "WitnessNativeLampSocket", "OnDrop") < 0,
                "holder evidence must not attach an item or clear the hand before WAL confirmation");
            Check(CallAt(items, "NativeLampChildReady", "GetTrackedRevision") >= 0 &&
                  CallAt(items, "ProjectNativeLampSocket", "NativeLampChildReady") >= 0 &&
                  CallAt(items, "ProjectNativeLampSocket", "NativeLampChildReady") < CallAt(items, "ProjectNativeLampSocket", "TryReplayVanillaLampSocket") &&
                  CallAt(items, "ProjectNativeLampSocket", "TryReplayVanillaLampSocket") >= 0 &&
                  CallAt(items, "ProjectNativeLampSocket", "TryReplayVanillaLampSocket") < CallAt(items, "ProjectNativeLampSocket", "OnDrop") &&
                  CallAt(items, "ProjectNativeLampSocket", "OnDrop") < CallAt(items, "ProjectNativeLampSocket", "DropItem") &&
                  CallAt(items, "ProjectNativeLampSocket", "DisconnectJoint") >= 0 &&
                  CallAt(items, "ProjectNativeLampSocket", "NoteNativeLampProjected") > CallAt(items, "ProjectNativeLampSocket", "DropItem"),
                "projection makes the exact joint, runs native same-hand drop order, and records the verified result");
            Check(CallAt(patches, "PreLampHookItemClick", "TakeNativeLampLocalClick") >= 0 &&
                  CallAt(patches, "PrePickup", "TakeNativeLampLocalPickup") >= 0 &&
                  CallAt(session, "PumpNativeLampProjection", "Tick") >= 0 &&
                  CallAt(session, "ReplayScoped", "HandleNativeLampDelivery") >= 0 &&
                  CallAt(items, "ObserveItemLeavingRegistry", "RestageNativeLampLocalEviction") >= 0,
                "real native inputs, scoped projection cut, readiness retries and local cull must connect without enabling qualification");
        });
        test("Cold, fast and late crate projections stage at the exact current parent", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => items.Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == target);
            Check(Calls("ResolveDedicatedBootstrapItemFrame", "TraceRoot") &&
                  Calls("QueueColdBootstrapMemberships", "ResolveDedicatedBootstrapItemFrame") &&
                  Calls("ReconcileDedicatedBootstrapItemsInPlace", "ResolveDedicatedBootstrapItemFrame") &&
                  Calls("ReconcileDedicatedBootstrapItemsInPlace", "TryGetBootstrapCrateStage") &&
                  Calls("RetryDeferredBootstrapSpawns", "TryGetBootstrapCrateStage") &&
                  Calls("OnSpawnObject", "TryGetBootstrapCrateStage") &&
                  Calls("TryMaterializeDeferredState", "TryGetBootstrapCrateStage") &&
                  Calls("TryGetBootstrapCrateStage", "IsCurrentItemEntry") &&
                  Calls("TryGetBootstrapCrateStage", "InverseTransformPoint"),
                "staging must find the same live crate after root motion, not apply the child's old coordinates");
        });
        test("An equal-revision retransmission cannot move an unresolved item out of its saved container", () =>
        {
            const uint saved = 17;
            bool Matches(uint revision, int crate, int cargo, bool anchor = true) =>
                DedicatedItemPolicy.MatchesDeferredPlacement(saved, revision, 21, -1, crate, cargo, anchor);
            Check(Matches(saved, 21, -1) && !Matches(saved, 0, -1) && !Matches(saved, 22, -1) &&
                  !Matches(saved, 21, 3) && !Matches(saved, 21, -1, false) &&
                  !Matches(saved - 1, 21, -1) && Matches(saved + 1, 0, -1) &&
                  Matches(saved + 1, 22, -1),
                "only a newer revision may supersede stored membership, not another lane retransmitting it");
            Check(!DedicatedItemPolicy.MatchesDeferredPlacement(saved, saved, 0, 3, 0, 5, true),
                "cargo carrier is a structural edge, not optional pose data");

            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            int CallAt(string method, string target) => items.Methods.Single(m => m.Name == method).Body.Instructions.ToList()
                .FindIndex(i => i.Operand is MethodReference call && call.Name == target);
            Check(CallAt("OnSpawnObject", "MatchesDeferredBootstrapPlacement") >= 0 &&
                  CallAt("OnSpawnObject", "MatchesDeferredBootstrapPlacement") < CallAt("OnSpawnObject", "ObserveProjectionSpawn") &&
                  CallAt("OnSpawnObject", "MatchesDeferredBootstrapPlacement") < CallAt("OnSpawnObject", "ResolveClient") &&
                  CallAt("TryApplyItemState", "MatchesDeferredBootstrapPlacement") >= 0 &&
                  CallAt("TryApplyItemState", "MatchesDeferredBootstrapPlacement") < CallAt("TryApplyItemState", "SetHolder") &&
                  CallAt("TryMaterializeDeferredState", "MatchesDeferredBootstrapPlacement") >= 0 &&
                  CallAt("TryMaterializeDeferredState", "MatchesDeferredBootstrapPlacement") < CallAt("TryMaterializeDeferredState", "SpawnClientItem") &&
                  CallAt("TryGetBootstrapCrateStage", "RestingHouseOf") >= 0 &&
                  CallAt("TryGetBootstrapCrateStage", "ParentBoat") >= 0,
                "all real materializers must check the same pending placement before changing proof, pose or ownership");
        });
        test("D1 item gates are wired into the live client", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            bool Calls(string method, string target) => items.Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == target);
            Check(Calls("CanLocalControlItem", "CanControlUnassigned") &&
                  Calls("CanLocalControlItem", "get_HasWorldServerItemContext"), "missing control gate for active or detached WorldServer scenes");
            Check(Calls("ReceiveCargoTradeReceipt", "StageForReconciliation") &&
                  !Calls("OnTradePurchase", "SaveGame") && !Calls("TickCargoTrades", "SaveGame"),
                "a bubble leader must not save its native world to confirm a trade");
            bool ReadsClassicMarker(string method) => items.Methods.Single(m => m.Name == method)
                .Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "ClassicCurrency");
            Check(ReadsClassicMarker("PendingCargoTrade") && ReadsClassicMarker("OnTradePurchase"),
                "an order kept from an older version must not be sent or applied as an ordinary trade");
            Check(Calls("Tick", "FlushBlockedDeckSpawns") && Calls("BroadcastSpawn", "DeckSpawnPending") &&
                  Calls("FlushBlockedDeckSpawns", "MayResumeDeckSpawn") &&
                  Calls("FlushBlockedDeckSpawns", "TryPublishAuthor") &&
                  Calls("TryPublishAuthor", "BroadcastSpawn") &&
                  Calls("ReconcileColdWakeupDeckItems", "DeferBootstrapSpawn") &&
                  Calls("ReconcileColdWakeupDeckItems", "EnsureBoatParentState") &&
                  !Calls("ApplyRemote", "GetItemRigidbody") && !Calls("ReconcileHandoverDeck", "GetItemRigidbody"),
                  "deck release or early replica safety bypassed");
            Check(Calls("ReconcileDedicatedBootstrapItemsInPlace", "DeferBootstrapSpawn") &&
                  Calls("Tick", "RetryDeferredBootstrapSpawns") &&
                  Calls("RetryDeferredBootstrapSpawns", "ReconcileDedicatedBootstrapItemsInPlace") &&
                  Calls("RetryDeferredBootstrapSpawns", "BootstrapAttachmentReady") &&
                  Calls("ReconcileColdWakeupDeckItems", "ReserveColdDeckSpawn") &&
                  items.Methods.Single(m => m.Name == "ReconcileColdWakeupDeckItems").Body.Instructions.Count(
                      i => i.Operand is Mono.Cecil.MethodReference called && called.Name == "ColdDeckProjectionSuperseded") == 2 &&
                  Calls("ColdDeckProjectionSuperseded", "ConfirmedHandoverRevision") &&
                  Calls("ColdDeckProjectionSuperseded", "Superseded") &&
                  Calls("SupersededBootstrapSpawn", "MayRetryPlacement") &&
                  Calls("TryApplyItemState", "PlacementPending") &&
                  Calls("BroadcastSpawn", "PlacementPending") &&
                  Calls("BroadcastDespawn", "PlacementPending") &&
                  Calls("IsSharedSaveableItem", "HasResolvedSharedDeckPlacement") &&
                  Calls("TryObserveRetainedEmbeddedWall", "HasResolvedSharedDeckPlacement") &&
                  items.Methods.Single(m => m.Name == "HasResolvedSharedDeckPlacement").Body.Instructions.Count(
                      i => i.Operand is MethodReference called && called.Name == "TryGet") == 2 &&
                  Calls("ReconcileDedicatedBootstrapItemsInPlace", "FreezePendingStoredReplica") &&
                  Calls("ReconcileDedicatedBootstrapItemsInPlace", "BootstrapAttachmentReady") &&
                  Calls("ReconcileBootstrapMembership", "FreezePendingStoredReplica") &&
                  Calls("RetryPendingBootstrapMemberships", "Rotate") &&
                  Calls("TryApplyItemState", "TryMaterializeDeferredState") &&
                  Calls("PrepareInPlaceRejoin", "ClearDeferredBootstrapSpawns") &&
                  Calls("ResetLoadedWorldBaseline", "ClearDeferredBootstrapSpawns") &&
                  Calls("Clear", "ClearDeferredBootstrapSpawns"), "missing bootstrap lifecycle");
        });
        test("NativeContainerReplica releases root collider and proxy collisions on container exit and pickup", () =>
        {
            // Behavioral: crate children inherit their outermost crate's support boat for MayResumeDeckSpawn.
            var rootCrate = new object();
            var innerCrate = new object();
            var sausage = new object();
            var cycleA = new object();
            var cycleB = new object();
            var parentIds = new Dictionary<object, int>
            {
                [rootCrate] = 0,
                [innerCrate] = 100,
                [sausage] = 200,
                [cycleA] = 302,
                [cycleB] = 301,
            };
            var byId = new Dictionary<int, object>
            {
                [100] = rootCrate,
                [200] = innerCrate,
                [301] = cycleA,
                [302] = cycleB,
            };
            var resolved = DedicatedItemPolicy.ResolveCrateRoot(sausage, o => parentIds[o], id => byId.TryGetValue(id, out var p) ? p : null);
            Check(ReferenceEquals(resolved, rootCrate), "nested crate child must resolve to outermost enclosing crate");
            var cycleResolved = DedicatedItemPolicy.ResolveCrateRoot(cycleA, o => parentIds[o], id => byId.TryGetValue(id, out var p) ? p : null);
            Check(cycleResolved != null, "cyclic crate graph must terminate within depth bound");
            var missingParent = new object();
            parentIds[missingParent] = 999;
            Check(ReferenceEquals(DedicatedItemPolicy.ResolveCrateRoot(missingParent, o => parentIds[o], id => byId.TryGetValue(id, out var p) ? p : null), missingParent),
                "missing parent crate must fall back to the item itself");
            var ledger = new ClientItemLedger();
            ushort crateBoat = 7;
            ushort effectiveBoat = ReferenceEquals(resolved, rootCrate) ? crateBoat : ushort.MaxValue;
            Check(DedicatedItemPolicy.MayResumeDeckSpawn(ledger, 501, sausage, sausage, crateBoat, effectiveBoat, simulatesBoat: true),
                "crate child whose parent crate sits on boat B must resume deck spawn once B unlocks");
            Check(!DedicatedItemPolicy.MayResumeDeckSpawn(ledger, 501, sausage, sausage, crateBoat, ushort.MaxValue, simulatesBoat: true),
                "raw NoBoat support would silently drop the child without ResolveCrateRoot");

            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            bool AnyCalls(string method, string target) => items.Methods.Any(m => m.Name == method && m.HasBody &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == target));
            Check(AnyCalls("ReleaseNativeContainerReplica", "SetRootCollider") &&
                  AnyCalls("ReleaseNativeContainerReplica", "set_detectCollisions") &&
                  AnyCalls("OnLocalCrate", "ReleaseNativeContainerReplica") &&
                  AnyCalls("OnLocalCargo", "ReleaseNativeContainerReplica") &&
                  AnyCalls("NotifyPickup", "ReleaseNativeContainerReplica") &&
                  AnyCalls("SendCrateResult", "ReleaseNativeContainerReplica") &&
                  AnyCalls("TryApplyItemState", "ReleaseNativeContainerReplica") &&
                  AnyCalls("PublishCargoRequest", "ReleaseNativeContainerReplica") &&
                  AnyCalls("ApplyOperationChange", "ReleaseNativeContainerReplica") &&
                  AnyCalls("ReleaseHandoverDeckItems", "ReleaseNativeContainerReplica") &&
                  AnyCalls("DetachFromContainersBeforeDestroy", "ReleaseNativeContainerReplica") &&
                  AnyCalls("FinishBootstrapMembershipVisual", "ReleaseNativeContainerReplica") &&
                  AnyCalls("OnBubbleAuthorityChanged", "ReleaseNativeContainerReplica") &&
                  !AnyCalls("TryApplyCrateMembership", "ReleaseNativeContainerReplica") &&
                  AnyCalls("RestoreTeardownItem", "SetRootCollider"),
                "withdrawn crate/cart items must release NativeContainerReplica at caller boundaries without breaking TryApplyItemState");
            Check(AnyCalls("SendCrateBeforeContents", "BroadcastSpawn") &&
                  AnyCalls("SpawnSupportIndex", "ResolveCrateRoot") &&
                  AnyCalls("RefreshItems", "QueueAuthorSpawnRetry") &&
                  AnyCalls("FlushReceivedItems", "QueueAuthorSpawnRetry") &&
                  AnyCalls("SendManifest", "CrateIdOf") &&
                  items.Methods.Any(m => m.Name == "SendCrateBeforeContents" && m.HasBody &&
                      m.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "HasHostSentSpawn")) &&
                  items.Methods.Any(m => m.Name == "BroadcastSpawn" && m.HasBody &&
                      m.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "HasHostSentSpawn")),
                "crate spawn must precede freshly unsealed child spawns, retry failed non-snapshot publishes, and resolve parent support boat");
        });
    }

    private static void Check(bool success, string reason)
    {
        if (!success) throw new Exception(reason);
    }
}
