using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using SailwindCoop.Sync;
using EmbarkAction = SailwindCoop.Sync.ItemEmbarkPolicy.Action;
using Volume = SailwindCoop.Sync.ItemEmbarkPolicy.Volume;

internal static partial class Program
{
    private static void RunEmbarkGuardTests()
    {
        Test("Item embark keeps loose stern cargo on its deck as a neighbor enters and exits", () =>
        {
            Assert(ItemEmbarkPolicy.Enter(true, foreign: true, held: false, insideOwn: true, shifting: false)
                == EmbarkAction.KeepOwn, "neighbor bow must not hijack a loose item");
            Assert(!ItemEmbarkPolicy.ShouldResolveExit(true, matchesStayed: false, own: false),
                "neighbor moving away cannot clear the own trigger");
            Assert(ItemEmbarkPolicy.Resolve(false, true, true, false, true) == EmbarkAction.KeepOwn,
                "fixed update must recover an already overwritten trigger");
            Assert(ItemEmbarkPolicy.ShouldResolveExit(true, matchesStayed: true, own: false) &&
                ItemEmbarkPolicy.Resolve(false, false, true, false, false) == EmbarkAction.KeepOwn,
                "a previously stored foreign trigger exiting must restore the own trigger");
        });

        Test("Item embark allows carrying, throwing across overlapping decks and falling overboard", () =>
        {
            Assert(ItemEmbarkPolicy.Enter(true, true, true, true, false) == EmbarkAction.Vanilla &&
                ItemEmbarkPolicy.Resolve(true, true, true, false, true) == EmbarkAction.Vanilla,
                "held transfer must survive both trigger and fixed update");
            Assert(ItemEmbarkPolicy.Enter(true, true, false, false, false) == EmbarkAction.Vanilla,
                "a throw that cleared the first deck can enter a second");
            Assert(ItemEmbarkPolicy.ShouldResolveExit(true, true, true) &&
                ItemEmbarkPolicy.Resolve(false, false, false, false, true) == EmbarkAction.Transfer,
                "if neighbor entered first, recover that overlap after leaving own deck");
            Assert(ItemEmbarkPolicy.Resolve(false, false, false, false, false) == EmbarkAction.Leave,
                "outside both decks vanilla must be able to exit to water");
        });

        Test("Item embark keeps every active neighbor through overlapping enter and exit", () =>
        {
            // Exercise the same ledger as the compiled ShipItem guard without Unity physics.
            foreach (bool reverse in new[] { false, true })
            {
                var neighbors = new ItemEmbarkNeighbors<object>();
                var first = new object(); var second = new object();
                if (reverse) { neighbors.Remember(second); neighbors.Remember(first); }
                else { neighbors.Remember(first); neighbors.Remember(second); }
                neighbors.Forget(second);
                Assert(ReferenceEquals(neighbors.FindOverlap(c => c == first), first),
                    "B1 must survive enter B2, exit B2, and exit A in either order");
                Assert(neighbors.FindOverlap(c => false) == null, "stale geometry cannot transfer cargo");
                neighbors.Remember(second);
                Assert(ReferenceEquals(neighbors.FindOverlap(c => c == first), first),
                    "one non-overlapping candidate cannot hide an overlapping candidate");
                neighbors.Forget(first); neighbors.Forget(second);
                Assert(neighbors.FindOverlap(c => true) == null, "leaving every neighbor must allow falling overboard");
            }
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var sync = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                bool Calls(string method, string call) => sync.Methods.Single(m => m.Name == method)
                    .Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == call);
                Assert(Calls("AllowEmbarkEnter", "Remember") && Calls("AllowEmbarkExit", "Forget") &&
                    Calls("ResolveEmbark", "FindOverlap"),
                    "retain B1 after B2 enters/exits; do not reduce the neighbors to the last trigger");
            }
        });

        Test("Item embark preserves a second own volume and defers origin-shift exits", () =>
        {
            Assert(ItemEmbarkPolicy.ShouldResolveExit(true, false, true) &&
                ItemEmbarkPolicy.Resolve(false, false, true, false, false) == EmbarkAction.KeepOwn,
                "another cabin or deck trigger still contains the item");
            Assert(ItemEmbarkPolicy.Resolve(false, false, false, true, true) == EmbarkAction.KeepOwn &&
                ItemEmbarkPolicy.Enter(true, true, false, false, true) == EmbarkAction.KeepOwn,
                "do not trust a transient gap during an origin shift");
        });

        Test("Item embark ignores malformed NPC triggers even for held or world items", () =>
        {
            Assert(ItemEmbarkPolicy.Enter(false, false, true, false, false) == EmbarkAction.Ignore &&
                ItemEmbarkPolicy.Enter(false, true, false, true, false) == EmbarkAction.Ignore &&
                !ItemEmbarkPolicy.ShouldResolveExit(false, true, true),
                "missing BoatEmbarkCollider or walkCollider must not drive enter or exit");
        });

        Test("Item embark selects item volumes ahead of overlapping player or modded volumes", () =>
        {
            var item = ItemEmbarkPolicy.Rank(true, true, false);
            var modded = ItemEmbarkPolicy.Rank(true, false, false);
            var player = ItemEmbarkPolicy.Rank(true, false, true);
            Assert(ItemEmbarkPolicy.Prefer(item, false, true, player, true, true) &&
                !ItemEmbarkPolicy.Prefer(player, true, true, item, false, true),
                "player-only overlap is outside the item deck regardless of traversal order");
            Assert(ItemEmbarkPolicy.Prefer(item, true, false, item, false, true) &&
                ItemEmbarkPolicy.Prefer(modded, false, true, player, true, true) &&
                ItemEmbarkPolicy.Rank(false, true, false) == Volume.Invalid &&
                ItemEmbarkPolicy.Rank(false, false, false) == Volume.Invalid,
                "match another item volume, then prefer non-player fallbacks with a walk collider");
        });

        Test("Compiled item embark guard hooks both triggers and rechecks handover after the pose", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var patches = plugin.MainModule.Types.Single(t => t.Name == "ItemSimulationPatches");
                var hooks = patches.Methods.Single(m => m.Name == "Apply").Body.Instructions
                    .Select(i => i.Operand).OfType<string>().ToArray();
                foreach (string hook in new[] { "OnTriggerEnter", "OnTriggerExit", "ExtraFixedUpdate" })
                    Assert(hooks.Contains(hook), "missing ShipItem hook " + hook);
                foreach (string prefix in new[] { "PreEmbarkEnter", "PreEmbarkExit", "PreBoatMembership" })
                    Assert(patches.Methods.Single(m => m.Name == prefix).Body.HasExceptionHandlers,
                        "missing guard in " + prefix);
                var methods = plugin.MainModule.Types.Single(t => t.Name == "ItemSync").Methods;
                var exit = methods.Single(m => m.Name == "AllowEmbarkExit").Body.Instructions;
                Assert(exit.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "Recheck") &&
                    methods.Single(m => m.Name == "AllowBoatMembership").Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "Recheck"),
                    "a protected item must recheck the lost trigger after sleep or fixture release");
                var calls = methods
                    .Single(m => m.Name == "ApplyHandoverDeckItems").Body.Instructions
                    .Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToList();
                int parent = calls.IndexOf("EnsureBoatParentState"), pose = calls.IndexOf("SetPositionAndRotation");
                int sync = calls.IndexOf("SyncBoatEmbarkTrigger");
                Assert(parent >= 0 && parent < pose && pose < sync && sync < calls.IndexOf("ComputeProxyPoseForItem"),
                    "handover must restore support, set visual pose, sync trigger, then place proxy");
            }
        });

        Test("Direct restore preserves the authoritative sold flag through record projection", () => WithRuntimeAssembly(asm =>
        {
            var spawnType = asm.GetType("SailwindCoop.Net.SpawnObjectMsg", true);
            var restore = asm.GetType("SailwindCoop.Sync.DirectItemRestoreRecord", true)
                .GetMethod("FromSnapshot", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            var placement = asm.GetType("SailwindCoop.WorldServer.ItemPlacementKind", true);
            foreach (bool sold in new[] { false, true })
            {
                var snapshot = Activator.CreateInstance(spawnType);
                spawnType.GetField("Sold").SetValue(snapshot, sold);
                object row = restore.Invoke(null, new[] { snapshot, Enum.Parse(placement, "VesselDeck") });
                Assert((bool)row.GetType().GetField("IsSold").GetValue(row) == sold,
                    "restored record must retain the saved sold flag " + sold);
            }
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var sync = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                var reconcile = sync.Methods.Single(m => m.Name == "ReconcileDedicatedBootstrapItemsInPlace");
                Assert(reconcile.Body.Instructions.Count(i => i.Operand is FieldReference f && f.Name == "IsSold") >= 4,
                    "in-place/new/deferred projection must use the authoritative IsSold field");
            }
        }));

        Test("EmbarkMembershipTracker reverts to boat A after brushing and exiting passing boat B", () =>
        {
            var tracker = new EmbarkMembershipTracker<object, object>();
            object boatA = new object(), boatB = new object();
            object smallA = new object(), bigA = new object(), bigB = new object();

            tracker.Enter(bigA, boatA, isSmall: false);
            tracker.Enter(smallA, boatA, isSmall: true);
            // Brush boat B's EmbarkColPlayer while embarked on boat A.
            tracker.Enter(bigB, boatB, isSmall: false);

            // While still inside B's trigger, keep B so ship-to-ship stepping works.
            Assert(tracker.TryResolveBoat(boatB, tracker.ContainsBoat(boatB), boatA, out object targetWhileOverlapping) &&
                   ReferenceEquals(targetWhileOverlapping, boatB),
                "must preserve neighbor B as currentBoat while actively inside B's trigger");

            // Sail away from B: B exits.
            Assert(tracker.Exit(bigB, out object exited, out bool wasSmall) && ReferenceEquals(exited, boatB) && !wasSmall,
                "exit should report boat B big trigger");
            Assert(tracker.TryResolveBoat(boatB, tracker.ContainsBoat(boatB), boatA, out object resolved) &&
                   ReferenceEquals(resolved, boatA),
                "must revert currentBoat back to boat A once boat B exits");
            Assert(tracker.TryResolveSmall(boatA, out object resolvedSmall, out object smallBoat) &&
                   ReferenceEquals(resolvedSmall, smallA) && ReferenceEquals(smallBoat, boatA),
                "boat A's inner EmbarkCol must remain intact");
        });

        Test("EmbarkMembershipTracker preserves ship-to-ship transfer from boat A onto boat B", () =>
        {
            var tracker = new EmbarkMembershipTracker<object, object>();
            object boatA = new object(), boatB = new object();
            object smallA = new object(), bigB = new object(), smallB = new object();

            tracker.Enter(smallA, boatA, isSmall: true);
            tracker.Enter(bigB, boatB, isSmall: false);
            tracker.Enter(smallB, boatB, isSmall: true);

            // Player steps onto boat B (embarked changes to B) and then leaves A's trigger.
            tracker.Exit(smallA, out _, out _);

            Assert(tracker.TryResolveBoat(boatB, tracker.ContainsBoat(boatB), boatB, out object resolved) &&
                   ReferenceEquals(resolved, boatB),
                "currentBoat must stay on boat B after transferring from A to B");
            Assert(tracker.TryResolveSmall(boatB, out object small, out object smallBoat) &&
                   ReferenceEquals(small, smallB) && ReferenceEquals(smallBoat, boatB),
                "currentSmallCol must remain on boat B");
        });

        Test("EmbarkMembershipTracker keeps currentSmallCol across overlapping EmbarkCols", () =>
        {
            var tracker = new EmbarkMembershipTracker<object, object>();
            object boatA = new object(), boatB = new object();
            object deckA = new object(), cabinA = new object(), smallB = new object();

            // Multi-EmbarkCol ship (deck + cabin) plus neighbor boat B's small col.
            tracker.Enter(deckA, boatA, isSmall: true);
            tracker.Enter(cabinA, boatA, isSmall: true);
            tracker.Enter(smallB, boatB, isSmall: true);

            // Exit B's small col -> prefers embarked boat A's MRU small col (cabinA).
            tracker.Exit(smallB, out _, out bool wasSmall);
            Assert(wasSmall, "smallB must be flagged as small");
            Assert(tracker.TryResolveSmall(boatA, out object fallback1, out _) && ReferenceEquals(fallback1, cabinA),
                "should fall back to embarked boat A's cabin EmbarkCol");

            // Exit cabinA while still inside deckA -> falls back to deckA (never null).
            tracker.Exit(cabinA, out _, out _);
            Assert(tracker.TryResolveSmall(boatA, out object fallback2, out _) && ReferenceEquals(fallback2, deckA),
                "should fall back to deckA while still inside deckA");

            // Exit deckA -> truly left all EmbarkCols -> returns false (null).
            tracker.Exit(deckA, out _, out _);
            Assert(!tracker.TryResolveSmall(boatA, out _, out _),
                "should return false once all EmbarkCols are exited");
        });

        Test("EmbarkMembershipTracker handles Unity fake-null liveness, stateful Prune, and ReplaceWithSingle", () =>
        {
            var dead = new HashSet<object>();
            var tracker = new EmbarkMembershipTracker<object, object>(
                isTriggerAlive: t => !dead.Contains(t),
                isBoatAlive: b => !dead.Contains(b));
            object boatA = new object(), boatB = new object();
            object bigB = new object(), smallB = new object();

            // Player spawned/teleported onto boat A (Enter(A) never fired), then brushed B.
            tracker.Enter(bigB, boatB, isSmall: false);
            tracker.Enter(smallB, boatB, isSmall: true);

            // Simulate Unity destroyed fake-null on boat B without explicit Exit.
            dead.Add(boatB);
            Assert(!tracker.ContainsBoat(boatB), "destroyed fake-null boat must never report active");
            Assert(!tracker.TryResolveSmall(boatB, out _, out _), "destroyed fake-null small trigger must never be returned");
            Assert(tracker.TryResolveBoat(boatB, tracker.ContainsBoat(boatB), boatA, out object resolved) &&
                   ReferenceEquals(resolved, boatA),
                "must fall back to embarked boat A when boat B is destroyed fake-null");

            // Stateful Prune<TState> sweeps dead entries without closure allocation.
            Assert(tracker.Prune(boatA, (t, b, state) => ReferenceEquals(b, state)), "stateful Prune should sweep boat B");
            Assert(tracker.BigCount == 0 && tracker.SmallCount == 0, "pruned dead entries must be removed");

            // ReplaceWithSingle seeds cleanly and drops prior state.
            dead.Remove(boatB);
            object bigA = new object(), smallA = new object();
            tracker.Enter(bigB, boatB, isSmall: false);
            tracker.ReplaceWithSingle(bigA, smallA, boatA);
            Assert(!tracker.ContainsBoat(boatB) && tracker.ContainsBoat(boatA) && tracker.ContainsSmallTrigger(smallA),
                "ReplaceWithSingle must replace stale triggers with the scripted boat");
        });

        Test("EmbarkStabilityPolicy suppresses anchor, PickupableItem and ItemRigidbody disembarks but allows piers and terrain", () =>
        {
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 0, isAnchor: true, isPickupableItem: true, isItemRigidbody: false),
                "detached anchor on Default layer must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 0, isAnchor: false, isPickupableItem: true, isItemRigidbody: false),
                "world-parented PickupableItem on Default layer must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 2, isAnchor: false, isPickupableItem: false, isItemRigidbody: true),
                "world-parented ItemRigidbody proxy on layer 2 must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, EmbarkStabilityPolicy.SmallItemsLayer, false, false, false),
                "layer 18 SmallItems collider must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, EmbarkStabilityPolicy.ShipItemSubcolliderLayer, false, false, false),
                "layer 20 ShipItemSubcollider must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 0, false, false, false, isBoatOrWalkColTagged: true),
                "collider directly on Boat/WalkColBoat-tagged object must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 0, false, false, false, isUnderWalkColAncestor: true),
                "deep walkCol descendant collider must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, EmbarkStabilityPolicy.SailShadowColLayer, false, false, false),
                "layer 24 SailShadowCol must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, EmbarkStabilityPolicy.DisabledItemLayer, false, false, false),
                "layer 26 Disabled item collider must not disembark");
            Assert(EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, EmbarkStabilityPolicy.PlayerLayer, false, false, false),
                "layer 11 Player collider must not disembark");

            Assert(!EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 0, isAnchor: false, isPickupableItem: false, isItemRigidbody: false),
                "static pier/dock on Default layer must still disembark");
            Assert(!EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(false, 14, isAnchor: false, isPickupableItem: false, isItemRigidbody: false),
                "island terrain on layer 14 must still disembark");
            Assert(!EmbarkStabilityPolicy.ShouldSuppressSpuriousDisembark(true, 0, isAnchor: true, isPickupableItem: true, isItemRigidbody: true),
                "trigger colliders are never in the disembark branch");

            Assert(!EmbarkStabilityPolicy.ShouldEvacuateLocalPlayerFromVessel(
                    forceDisembarkAll: false, controllerOnVessel: false, observerOnVessel: false, gameStateBoatOnVessel: false),
                "stale debugOutCurrentBoat alone must never force-disembark a player standing on another boat");
            Assert(EmbarkStabilityPolicy.ShouldEvacuateLocalPlayerFromVessel(
                    forceDisembarkAll: false, controllerOnVessel: false, observerOnVessel: false, gameStateBoatOnVessel: true),
                "player actually embarked on the torn-down vessel must be evacuated");
        });

        Test("Compiled SailwindCoop.dll wires PlayerEmbarkGuard into lifecycle, clone evacuation, teleport and sit", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                bool Calls(MethodDefinition m, string name) =>
                    m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
                TypeDefinition FindType(string name) => plugin.MainModule.Types.Single(t => t.Name == name);
                MethodDefinition FindMethod(string type, string method) =>
                    FindType(type).Methods.Single(m => m.Name == method);

                var coopAwake = FindType("CoopBehaviour").Methods.Where(m => m.Name == "Awake" || m.Name.Contains("Awake"));
                Assert(coopAwake.Any(m => m.Body.Instructions.Any(i =>
                        i.Operand is MethodReference mr && mr.DeclaringType.Name == "PlayerEmbarkGuard" && mr.Name == "Apply")),
                    "CoopBehaviour.Awake must install PlayerEmbarkGuard.Apply");

                var sessionReset = FindType("CoopBehaviour").Methods.Any(m =>
                    m.Body.Instructions.Any(i => i.Operand is MethodReference mr &&
                        mr.DeclaringType.Name == "PlayerEmbarkGuard" && mr.Name == "Reset"));
                Assert(sessionReset, "CoopBehaviour session teardown must call PlayerEmbarkGuard.Reset");

                var preEnter = FindMethod("PlayerEmbarkGuard", "PreObserverTriggerEnter");
                Assert(preEnter.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gim &&
                        gim.GenericArguments.Any(ga => ga.Name == "ItemRigidbody")),
                    "PreObserverTriggerEnter must check ItemRigidbody proxies");

                var preExit = FindMethod("PlayerEmbarkGuard", "PreObserverTriggerExit");
                Assert(preExit.ReturnType.FullName == "System.Boolean" &&
                       Calls(preExit, "ColliderStrictlyContainsInterior"),
                    "PreObserverTriggerExit must be a bool prefix suppressing phantom origin-shift exits");

                var probeDeck = FindMethod("PlayerEmbarkGuard", "ProbeDeckVsLand");
                var probePlayer = FindType("PlayerSync").Methods.Single(m =>
                    m.Name == "ProbeStandingSurface" && m.Parameters.Count == 4);
                var resolveHull = FindMethod("PlayerEmbarkGuard", "ResolvePlayerColliderHull");
                Assert(probeDeck.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gim &&
                        gim.GenericArguments.Any(ga => ga.Name == "DockPushCol")) &&
                       probeDeck.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gim &&
                        gim.GenericArguments.Any(ga => ga.Name == "ItemRigidbody")) &&
                       Calls(probeDeck, "ResolvePlayerColliderHull") && Calls(probePlayer, "ResolvePlayerColliderHull") &&
                       resolveHull.Body.Instructions.Any(i => i.Operand is GenericInstanceMethod gim &&
                        gim.GenericArguments.Any(ga => ga.Name == "CleanableObjectCollider")) &&
                       resolveHull.Body.Instructions.Any(i => i.Operand is FieldReference field && field.Name == "parentCleanable") &&
                       Calls(resolveHull, "ResolveBoatHullFromTransform"),
                    "both deck probes must follow a detached hull collider to the actual boat, including a neighboring hull");

                var postLate = FindMethod("PlayerEmbarkGuard", "PostLateUpdate");
                Assert(Calls(postLate, "ProbeDeckVsLand") &&
                       Calls(postLate, "IsEmbarkerOverlappingWalkColAtPose") &&
                       Calls(postLate, "ResetResidualMovementInertia"),
                    "PostLateUpdate must validate exact boat underfoot, test walkCol overlap without premature mutation, and clear movement inertia");

                var evacuate = FindMethod("DynamicBoatCloneManager", "EvacuateVesselCore");
                Assert(Calls(evacuate, "ShouldEvacuateLocalPlayerFromVessel") &&
                       Calls(evacuate, "OnVesselRemoved") &&
                       Calls(evacuate, "SyncAfterScriptedDisembark"),
                    "EvacuateVesselCore must split real occupancy from stale embarker references");

                var teleport = FindType("BoatTeleport");
                Assert(Calls(FindMethod("BoatTeleport", "PickSpot"), "HasDeckSupport") &&
                       Calls(FindMethod("BoatTeleport", "HasDeckSupport"), "RaycastAll") &&
                       Calls(FindMethod("BoatTeleport", "HasDeckSupport"), "IsChildOf"),
                    "F8 must recheck the walk copy under a remembered deck position after a fall");
                Assert(teleport.Methods.Any(m => Calls(m, "SyncAfterScriptedEmbark")) &&
                       teleport.Methods.Any(m => Calls(m, "SyncAfterScriptedDisembark")),
                    "BoatTeleport must sync PlayerEmbarkGuard after scripted embark/disembark");

                var sitSwitch = FindMethod("PlayerSit", "TrySwitchFrame");
                Assert(Calls(sitSwitch, "SyncAfterScriptedEmbark") && Calls(sitSwitch, "SyncAfterScriptedDisembark"),
                    "PlayerSit.TrySwitchFrame must sync PlayerEmbarkGuard after cross-frame transitions");

                var sitStandUp = FindMethod("PlayerSit", "StandUp");
                Assert(Calls(sitStandUp, "SyncAfterScriptedEmbark") && Calls(sitStandUp, "SyncAfterScriptedDisembark"),
                    "PlayerSit.StandUp must re-sync PlayerEmbarkGuard after standing up");
            }
        });
    }
}
