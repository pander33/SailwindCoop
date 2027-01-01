using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static partial class Program
{
    private static void VerifyM2WorldInteractions()
    {
        using var module = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var types = module.MainModule.Types;
        var awake = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "Awake");
        foreach (var name in new[] { "DirtSync", "HouseDoorSync", "BoatTeleport" })
        {
            var ctor = (MethodReference)awake.Body.Instructions.Single(i => i.OpCode.Code == Code.Newobj &&
                i.Operand is MethodReference m && m.DeclaringType.Name == name).Operand;
            Assert(ctor.Parameters.Select(p => p.ParameterType.Name)
                .SequenceEqual(name == "BoatTeleport" ? new[] { "PlayerSync" } : Array.Empty<string>()),
                name + " production construction must not depend on Classic transport");
        }

        var doors = types.Single(t => t.Name == "HouseDoorSync");
        var clones = types.Single(t => t.Name == "DynamicBoatCloneManager");
        var remap = clones.Methods.Single(m => m.Name == "RemapWalkLinks");
        var normalize = clones.Methods.Single(m => m.Name == "NormalizeCabinDoors");
        static string[] Calls(MethodDefinition method) => method.Body.Instructions
            .Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToArray();
        static bool IncludesInactiveDoors(MethodDefinition method) => method.Body.Instructions.Any(i =>
            i.Operand is GenericInstanceMethod g && g.Name == "GetComponentsInChildren" &&
            g.GenericArguments[0].Name == "GPButtonHouseDoor" && i.Previous.OpCode.Code == Code.Ldc_I4_1);
        foreach (var name in new[] { "EnsurePrototypeCaptured", "CloneTemplateCore" })
        {
            var body = clones.Methods.Single(m => m.Name == name).Body.Instructions;
            var calls = body.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToList();
            Assert(calls.IndexOf("StripCopiedTrapdoorColliders") >= 0 &&
                calls.IndexOf(remap.Name) > calls.IndexOf("StripCopiedTrapdoorColliders") &&
                calls.IndexOf(normalize.Name) > calls.IndexOf(remap.Name) &&
                calls.IndexOf(normalize.Name) < calls.IndexOf("PrepareCopiedMasts"),
                name + " must reconnect the walk deck while the hull is still staged");
            int Offset(string call) => body.Single(i => i.Operand is MethodReference m && m.Name == call).Offset;
            int deck = Offset(remap.Name), cabin = Offset(normalize.Name);
            Assert(body.Any(i => i.Offset < deck && i.OpCode.FlowControl == FlowControl.Cond_Branch &&
                i.Operand is Instruction target && target.Offset > deck && target.Offset < cabin),
                name + " must normalize doors even when the walk deck branch is skipped");
        }
        bool Writes(string type, string field) => remap.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld &&
            i.Operand is FieldReference f && f.DeclaringType.Name == type && f.Name == field);
        Assert(Writes("GPButtonHouseDoor", "walkCol") && Writes("GPButtonRatlines", "hardTeleportPos") &&
            Writes("BoatPartOption", "walkColObject") && Writes("BoatEmbarkCollider", "walkCollider") &&
            Writes("Mast", "walkColMast") && remap.Body.Instructions.Any(i => i.Operand is FieldReference f &&
                f.Name == "childOptions") && remap.Body.Instructions.Any(i => i.OpCode.Code == Code.Stelem_Ref) &&
            IncludesInactiveDoors(normalize) && Calls(normalize).Contains("ClosedRotation") &&
            Calls(normalize).Count(n => n == "IsChildOf") == 2 && Calls(normalize).Count(n => n == "set_localRotation") == 2,
            "Hull buttons, mixed child options, and both closed poses must be remapped before Awake");
        Assert(normalize.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld &&
                i.Operand is FieldReference f && f.DeclaringType.Name == "GPButtonHouseDoor" && f.Name == "walkCol" &&
                i.Previous.OpCode.Code == Code.Ldnull) &&
            Calls(normalize).Count(n => n == "GetComponentsInChildren") == 2,
            "The copied hierarchy must clear external walkCol links independently of source mapping");
        var bind = doors.NestedTypes.Single(t => t.Name == "Cabin").Methods.Single(m => m.Name == "Bind");
        Assert(IncludesInactiveDoors(bind) && Calls(bind).Contains("Exists") && Calls(bind).Contains("IndexOf") &&
            Calls(bind).Contains("NeedsRescan") && !Calls(bind).Contains("FindObjectsOfTypeAll") &&
            bind.Parameters.Last().Name == "activated" &&
            clones.Methods.Single(m => m.Name == "DestroyCloneEntry").Body.Instructions.Any(i =>
                i.Operand is MethodReference m && m.DeclaringType.Name == doors.Name && m.Name == "RemoveVessel"),
            "Cabin bindings include inactive doors, recheck destroyed or unfamiliar buttons and retire on removal");
        var coopMethods = types.Single(t => t.Name == "CoopBehaviour").Methods;
        Assert(coopMethods.Any(m => m.HasBody && Calls(m).Contains("ReleaseControls") &&
                Calls(m).Contains("InvalidateVessel") && Calls(m).Contains("InvalidateHull")),
            "Structural refits invalidate the cabin binding together with the other hull controls");
        var motion = types.Single(t => t.Name == "CabinDoorMotion");
        var reset = Calls(motion.Methods.Single(m => m.Name == "ResetClosed"));
        var resetStock = doors.Methods.Single(m => m.Name == "ResetVanillaCabin");
        var core = Calls(clones.Methods.Single(m => m.Name == "ResetVanillaVesselCore"));
        Assert(reset.Contains("StopAllCoroutines") && reset.Count(n => n == "SetValue") == 2 &&
            reset.Contains("ClosedRotation") && reset.Count(n => n == "set_localRotation") == 2 &&
            Calls(motion.Methods.Single(m => m.Name == "ClosedRotation")).Contains("Dot") &&
            IncludesInactiveDoors(resetStock) && Calls(resetStock).Contains("ResetClosed") &&
            Array.IndexOf(core, resetStock.Name) >= 0 && Array.IndexOf(core, resetStock.Name) < Array.IndexOf(core, "UnownSceneVessel") &&
            Calls(clones.Methods.Single(m => m.Name == "HideStoredVanillaVessel")).Contains("ResetVanillaVesselCore"),
            "Stock storage and sale stop motion, clear both flags and restore valid closed visual and collider poses before unown");
        foreach (string route in new[] { "ReconcileVanillaVesselsInPlace", "ApplyJoinRefreshRebuildSet", "ApplyManifestToVanillaVesselIfLoaded" })
            Assert(Calls(clones.Methods.Single(m => m.Name == route)).Contains(resetStock.Name), route + " resets reused stock doors");
        var bootstrap = Calls(types.Single(t => t.Name == "DedicatedClientSession").Methods.Single(m => m.Name == "HandleJoinBootstrapEnd"));
        var retained = Calls(doors.Methods.Single(m => m.Name == "ResetRetainedCabins"));
        int baseline = Array.IndexOf(bootstrap, "ResetRetainedCabins");
        Assert(baseline >= 0 && bootstrap.Take(baseline).Contains("get_SkipDiskStageForLocalHost") &&
            bootstrap.Take(baseline).Contains("get_InPlaceReconnectMode") && baseline < Array.IndexOf(bootstrap, "TryCompleteCatchUp") &&
            retained.Contains("FindObjectsOfTypeAll") && retained.Contains("IsCabin") && retained.Contains("ResetClosed") &&
            !retained.Contains("Clear"), "Retained Embedded and reconnect scenes close cabins before catch-up without dropping queued targets");
        var dispatch = types.Single(t => t.Name == "CoopBehaviour").Methods.Single(m => m.Name == "OnGameMessage");
        Assert(!doors.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
            !doors.Methods.Any(m => m.Name == "SendBaseline" || m.Name == "Resync" || m.Name == "get_ClassicHost" ||
                m.IsConstructor && m.Parameters.Count != 0) &&
            dispatch.Body.Instructions.Where(i => i.Operand is MethodReference m && m.DeclaringType.Name == "HouseDoorSync")
                .Select(i => ((MethodReference)i.Operand).Name).SequenceEqual(new[] { "OnHouseDoor" }),
            "The live WorldServer delivery remains, without Classic door baselines or transport dependencies");
        var teleport = types.Single(t => t.Name == "BoatTeleport");
        MethodDefinition TeleportMethod(string name) => teleport.Methods.Single(m => m.Name == name);
        string[] CallsTo(string name) => TeleportMethod(name).Body.Instructions.Select(i => i.Operand)
            .OfType<MethodReference>().Select(m => m.Name).ToArray();
        bool CallsInOrder(string method, params string[] expected)
        {
            var calls = CallsTo(method);
            int after = 0;
            foreach (string name in expected)
            {
                int next = Array.IndexOf(calls, name, after);
                if (next < 0) return false;
                after = next + 1;
            }
            return true;
        }
        Assert(!teleport.Fields.Any(f => f.FieldType.Name == "CoopNet") &&
            teleport.Methods.Where(m => m.IsConstructor).Single().Parameters.Single().ParameterType.Name == "PlayerSync" &&
            !CallsTo("PickBoat").Contains("get_RosterSnapshot") &&
            CallsInOrder("PickBoat", "IsWorldServerDeckUnavailable", "PickBubbleBoat", "Usable", "FindBoats", "IsChildOf"),
            "The recovery pick fence precedes the WorldServer path and Solo's last-deck / selected-owner fallback");
        Assert(CallsInOrder("PickBubbleBoat", "IsEligibleBubbleBoat", "get_LocalBoat", "get_PendingSpawnGrant",
                "ResolveBoatTransform", "IsEligibleBubbleBoat", "FindBoats", "IsChildOf", "get_LeaderNetId", "FindAllBoats") &&
            CallsInOrder("IsEligibleBubbleBoat", "IsFarGhostProxy", "IndexOf", "SimulatesBoat", "DrivesRemoteBoat", "WalkCopy"),
            "WorldServer keeps its personal / granted / owned preference and rejects non-local or proxy decks");
        var dirt = types.Single(t => t.Name == "DirtSync");
        var send = dirt.Methods.Single(m => m.Name == "Send");
        var request = dirt.Methods.Single(m => m.Name == "OnRequest");
        var flush = dirt.Methods.Single(m => m.Name == "Flush");
        var peerlessTypes = dirt.Methods.Where(m => m.IsConstructor || m == send || m == request)
            .SelectMany(m => m.Parameters).Select(p => p.ParameterType.Name);
        Assert(!peerlessTypes.Any(n => n == "CoopNet" || n == "NetPeer") &&
            request.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "SenderNetId") &&
            send.Body.Instructions.Any(i => i.Operand is MethodReference m && m.DeclaringType.Name == "SessionGateway" && m.Name == "Send") &&
            send.Body.Instructions.All(i => i.OpCode.Code != Code.Stfld || !(i.Operand is FieldReference f) ||
                f.DeclaringType.Name != "Surface") &&
            new[] { "Dirty", "LastSent" }.All(n => flush.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld &&
                i.Operand is FieldReference f && f.DeclaringType.Name == "Surface" && f.Name == n)),
            "only a scheduled flush consumes a dirty texture; a stamped request never selects a transport peer");
        var tick = dirt.Methods.Single(m => m.Name == "Tick");
        var tickCalls = tick.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>()
            .Select(m => m.Name).ToList();
        var resend = dirt.Methods.Single(m => m.Name == "RequestBaseline").Body.Instructions;
        Assert(tickCalls.IndexOf("ObserveTextureRoute") >= 0 && tickCalls.IndexOf("Apply") > tickCalls.IndexOf("ObserveTextureRoute") &&
            tickCalls.Contains("RequestBaseline") && !tickCalls.Contains("Submit") &&
            resend.Any(i => i.OpCode.Code == Code.Newobj && i.Operand is MethodReference m && m.DeclaringType.Name == "DirtRequestMsg") &&
            resend.Any(i => i.OpCode.Code == Code.Stfld && i.Operand is FieldReference f && f.Name == "Action" &&
                i.Previous.OpCode.Code == Code.Ldc_I4_0),
            "Tick fences deferred images before Apply and recovers a dropped image with a Baseline (never a second stroke)");
        var ready = dirt.Methods.Single(m => m.Name == "get_WorldReady");
        Assert(ready.Body.Instructions.Any(i => i.Operand is MethodReference m && m.Name == "get_Connected") &&
            new[] { "playing", "currentlyLoading" }.All(name => ready.Body.Instructions.Any(i =>
                i.Operand is FieldReference f && f.DeclaringType.Name == "GameState" && f.Name == name)) &&
            !dirt.Fields.Any(f => f.FieldType.Name == "CoopNet"),
            "dirt samples only connected, loaded gameplay without a legacy readiness carrier");

        WithRuntimeAssembly(asm =>
        {
            const BindingFlags hidden = BindingFlags.Instance | BindingFlags.NonPublic;
            var coopType = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var active = coopType.GetProperty("Instance");
            var previous = active.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var clientType = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var auth = Activator.CreateInstance(asm.GetType("SailwindCoop.Sync.CoopSessionContext", true));
            var client = Activator.CreateInstance(clientType, auth, null, null, null);
            coopType.GetProperty("Dedicated").SetValue(coop, client);
            var state = clientType.GetProperty("State");
            void Phase(string name) => state.SetValue(client, Enum.Parse(state.PropertyType, name));
            var peerField = clientType.GetField("_serverPeer", hidden);
            var current = FormatterServices.GetUninitializedObject(peerField.FieldType);
            var stale = FormatterServices.GetUninitializedObject(peerField.FieldType);
            peerField.SetValue(client, current);
            var doorType = asm.GetType("SailwindCoop.Sync.HouseDoorSync", true);
            var doorInstance = doorType.GetProperty("Instance");
            var previousDoor = doorInstance.GetValue(null);
            var pickFence = asm.GetType("SailwindCoop.Sync.BoatTeleport", true)
                .GetMethod("IsWorldServerDeckUnavailable", BindingFlags.Static | BindingFlags.NonPublic);
            bool Denied(bool assignment) => (bool)pickFence.Invoke(null, new object[] { coop, assignment });
            try
            {
                active.SetValue(null, coop);
                var door = Activator.CreateInstance(doorType);
                var targets = (IDictionary)doorType.GetField("_targets", hidden).GetValue(door);
                var msgType = asm.GetType("SailwindCoop.Net.HouseDoorMsg", true);
                var msg = Activator.CreateInstance(msgType);
                msgType.GetField("Door").SetValue(msg, (ushort)9);
                msgType.GetField("Open").SetValue(msg, true);
                void Apply(object peer) => doorType.GetMethod("OnHouseDoor").Invoke(door, new[] { msg, peer });

                Phase("LoadingBootstrap");
                Assert(Denied(false), "A staging client without an assigned bubble must not fall through to a Solo boat");
                Apply(current);
                Assert(targets.Count == 0 && Denied(false), "world loading cannot replay a door or choose a Solo deck");
                Phase("WaitingCatchUp");
                Apply(stale);
                Apply(null);
                Assert(targets.Count == 0, "the current dedicated catch-up route rejects replaced or absent peers");
                Apply(current);
                Assert(targets.Count == 1 && (bool)targets[(ushort)9] && !Denied(true),
                    "current catch-up baseline remains authoritative and assigned bubble deck is eligible");
                var cabins = (IDictionary)doorType.GetField("_cabins", hidden).GetValue(door);
                var slot = msgType.GetField("BoatIndex");
                var vessel = msgType.GetField("VesselId");
                var oldId = Guid.NewGuid();
                var newId = Guid.NewGuid();
                slot.SetValue(msg, (ushort)10040);
                vessel.SetValue(msg, oldId);
                Apply(stale);
                Assert(cabins.Count == 0, "A detached server cannot seed a cabin before its hull exists");
                Apply(current);
                Assert(cabins.Count == 1 && (bool)targets[(ushort)9], "The unloaded clone is separate from the island");
                var oldCabin = cabins[(ushort)10040];
                var cabinType = oldCabin.GetType();
                var rescan = cabinType.GetMethod("NeedsRescan", hidden);
                bool Retry(int count, float now) => (bool)rescan.Invoke(oldCabin, new object[] { count, now });
                cabinType.GetField("_nextScan", hidden).SetValue(oldCabin, 2f);
                Assert(!Retry(9, 1f) && Retry(9, 2f) && !Retry(10, 4f),
                    "Pending ordinal 9 retries at the hull deadline until the replacement appears without local input");
                cabinType.GetField("_expectedCount", hidden).SetValue(oldCabin, 11);
                Assert(!Retry(10, 1f) && Retry(10, 2f) && !Retry(11, 4f),
                    "A destroyed button can shift an otherwise in-range ordinal until the full binding recovers");
                // Same-hull refit invalidation must keep the prior layout expectation and schedule a stabilization check.
                cabinType.GetMethod("Invalidate", hidden).Invoke(oldCabin, new object[] { true });
                Assert((int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 11 &&
                    Retry(11, 0f), "Same-hull invalidation preserves expected count and forces immediate rebind");
                cabinType.GetField("_rescanPending", hidden).SetValue(oldCabin, false);
                cabinType.GetField("_nextScan", hidden).SetValue(oldCabin, 5f);
                Assert(!Retry(11, 4f) && Retry(11, 5f),
                    "Same-hull invalidation keeps one bounded stabilization rescan after rebinding");
                // Surviving buttons must stay at their original ordinals while a replacement is temporarily absent.
                var gpDoorType = cabinType.GetField("_buttons", hidden).FieldType.GetElementType();
                var prevButtons = Array.CreateInstance(gpDoorType, 5);
                for (int i = 0; i < 5; i++)
                    prevButtons.SetValue(FormatterServices.GetUninitializedObject(gpDoorType), i);
                var replacement = FormatterServices.GetUninitializedObject(gpDoorType);
                var surviving = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(gpDoorType));
                surviving.Add(replacement);
                surviving.Add(prevButtons.GetValue(2));
                surviving.Add(prevButtons.GetValue(3));
                surviving.Add(prevButtons.GetValue(4));
                var preserve = cabinType.GetMethod("PreserveSurvivingPositions", BindingFlags.Static | BindingFlags.NonPublic);
                var sparse = (Array)preserve.Invoke(null, new object[] { prevButtons, surviving });
                Assert(sparse != null && sparse.Length == 5 &&
                    ReferenceEquals(sparse.GetValue(0), null) && ReferenceEquals(sparse.GetValue(1), null) &&
                    ReferenceEquals(sparse.GetValue(2), prevButtons.GetValue(2)) &&
                    ReferenceEquals(sparse.GetValue(3), prevButtons.GetValue(3)) &&
                    ReferenceEquals(sparse.GetValue(4), prevButtons.GetValue(4)),
                    "Surviving cabin doors keep their stable ordinals while missing doors wait for replacement");
                // Transient 2 -> 3 -> 2 overlap (deferred Destroy of A while A' already exists) must not
                // permanently inflate _expectedCount or shift B's ordinal; confirmed 2 -> 3 -> 3 adopts 3.
                var reconcile = cabinType.GetMethod("ReconcileLayout", hidden);
                IList DoorList(params object[] items)
                {
                    var list = (IList)Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(gpDoorType));
                    for (int i = 0; i < items.Length; i++) list.Add(items[i]);
                    return list;
                }
                var doorA = FormatterServices.GetUninitializedObject(gpDoorType);
                var doorA2 = FormatterServices.GetUninitializedObject(gpDoorType);
                var doorB = FormatterServices.GetUninitializedObject(gpDoorType);
                var doorC = FormatterServices.GetUninitializedObject(gpDoorType);
                cabinType.GetMethod("Invalidate", hidden).Invoke(oldCabin, new object[] { false });
                var init2 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorA, doorB), false, false });
                Assert(init2.Length == 2 && ReferenceEquals(init2.GetValue(0), doorA) && ReferenceEquals(init2.GetValue(1), doorB) &&
                    (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2,
                    "Initial 2-door layout establishes expected count 2");
                var overlap3 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorA, doorA2, doorB), false, false });
                Assert(overlap3.Length == 2 && ReferenceEquals(overlap3.GetValue(0), doorA) && ReferenceEquals(overlap3.GetValue(1), doorB) &&
                    (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2 &&
                    (int)cabinType.GetField("_transientCount", hidden).GetValue(oldCabin) == 3,
                    "Transient 2 -> 3 overlap preserves [A, B] ordinals without inflating expected count");
                var settled2 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorA2, doorB), true, false });
                Assert(settled2.Length == 2 && ReferenceEquals(settled2.GetValue(0), doorA2) && ReferenceEquals(settled2.GetValue(1), doorB) &&
                    (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2 &&
                    (int)cabinType.GetField("_transientCount", hidden).GetValue(oldCabin) == -1 &&
                    !(bool)cabinType.GetField("_stabilizeAfterRefit", hidden).GetValue(oldCabin),
                    "2 -> 3 -> 2 settles cleanly on [A', B] with stable ordinals and stops rescanning");
                // Transient 2 -> 0 -> 1 -> 2 must never treat the first empty observation as confirmed 0.
                var emptyDrop = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(), true, false });
                Assert(emptyDrop.Length == 0 && (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2 &&
                    (int)cabinType.GetField("_transientCount", hidden).GetValue(oldCabin) == 0,
                    "First scheduled 2 -> 0 observation stays transient instead of resetting expected count to 0");
                var partial1 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorB), true, false });
                Assert(partial1.Length == 0 && (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2 &&
                    (int)cabinType.GetField("_transientCount", hidden).GetValue(oldCabin) == 1,
                    "Partial recovery [B] after empty drop must not shift B to ordinal 0");
                var restored2 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorA2, doorB), true, false });
                Assert(restored2.Length == 2 && ReferenceEquals(restored2.GetValue(0), doorA2) && ReferenceEquals(restored2.GetValue(1), doorB) &&
                    (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2 &&
                    (int)cabinType.GetField("_transientCount", hidden).GetValue(oldCabin) == -1,
                    "2 -> 0 -> 1 -> 2 restores [A', B] at their original ordinals");
                var expand1 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorA2, doorB, doorC), false, false });
                Assert(expand1.Length == 2 && (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 2,
                    "First observation of a third door waits for stabilization before expanding");
                var expand2 = (Array)reconcile.Invoke(oldCabin, new object[] { DoorList(doorA2, doorB, doorC), true, false });
                Assert(expand2.Length == 3 && ReferenceEquals(expand2.GetValue(2), doorC) &&
                    (int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 3 &&
                    (int)cabinType.GetField("_transientCount", hidden).GetValue(oldCabin) == -1,
                    "Confirmed 2 -> 3 -> 3 adopts the new 3-door layout cleanly");
                cabinType.GetMethod("Invalidate", hidden).Invoke(oldCabin, new object[] { false });
                Assert((int)cabinType.GetField("_expectedCount", hidden).GetValue(oldCabin) == 0,
                    "Full invalidation resets layout expectation when the hull root changes");
                vessel.SetValue(msg, newId);
                Apply(current);
                void Retire(Guid id) => doorType.GetMethod("RemoveVessel", hidden)
                    .Invoke(door, new object[] { (ushort)10040, id });
                Retire(oldId);
                Assert(cabins.Count == 1 && !ReferenceEquals(oldCabin, cabins[(ushort)10040]),
                    "Destroying a previous clone must keep a replacement's queued target");
                Retire(newId);
                Assert(cabins.Count == 0, "Retiring the current clone releases its cabin targets");
                slot.SetValue(msg, (ushort)30);
                Apply(current);
                Assert(cabins.Count == 1 && cabins.Contains((ushort)30), "Stock boats also use vessel addressing");
                slot.SetValue(msg, (ushort)0);
                vessel.SetValue(msg, Guid.Empty);
                msgType.GetField("Open").SetValue(msg, false);
                Apply(stale);
                Assert((bool)targets[(ushort)9], "Detached traffic cannot overwrite an accepted target");
                Phase("Playing");
                Apply(current);
                Assert((bool)targets[(ushort)9], "A provisional Playing state is not a published route");
                clientType.GetField("_joinCommitted", hidden).SetValue(client, true);
                Apply(current);
                Assert(targets.Count == 1 && !(bool)targets[(ushort)9],
                    "An absolute closed target replaces the prior open target after catch-up");
                doorType.GetMethod("Clear").Invoke(door, null);
                Assert(targets.Count == 0 && cabins.Count == 0, "Session teardown discards all door targets");

                Phase("Failed");
                var copy = coopType.GetField("_loadedDedicatedWorldCopy", hidden);
                copy.SetValue(coop, true);
                Apply(current);
                Assert(targets.Count == 0 && Denied(true) && Denied(false),
                    "a retained replica cannot accept stale door state or use a retained or Solo deck");
                copy.SetValue(coop, false);
                Assert(!Denied(false) && !Denied(true), "a genuine offline/Solo scene keeps its local deck selection");

                var dirtType = asm.GetType("SailwindCoop.Sync.DirtSync", true);
                var dirtInstance = dirtType.GetProperty("Instance");
                var oldDirt = dirtInstance.GetValue(null);
                try
                {
                    var projection = Activator.CreateInstance(dirtType);
                    var partials = (IDictionary)dirtType.GetField("_incoming", hidden).GetValue(projection);
                    var stateType = asm.GetType("SailwindCoop.Net.DirtStateMsg", true);
                    var chunk = Activator.CreateInstance(stateType);
                    stateType.GetField("Chunks").SetValue(chunk, (ushort)2); // never decode a real Unity texture
                    stateType.GetField("Png").SetValue(chunk, new byte[] { 1 });
                    void Receive(int scene, object peer)
                    {
                        stateType.GetField("SceneIndex").SetValue(chunk, scene);
                        dirtType.GetMethod("OnState").Invoke(projection, new[] { chunk, peer });
                    }
                    void Assign(uint leader, uint epoch) =>
                        auth.GetType().GetMethod("ApplyBubbleAssign").Invoke(auth,
                            new object[] { 9u, epoch, leader, 19u, Array.Empty<ushort>(), Array.Empty<ushort>(), true });

                    coopType.GetProperty("Authority").SetValue(coop, auth);
                    var committed = clientType.GetField("_joinCommitted", hidden);
                    Phase("Idle"); committed.SetValue(client, false);
                    Assign(17u, 1u);
                    Receive(1, current);
                    Assert(partials.Count == 0 &&
                        !(bool)dirtType.GetMethod("BeforeStroke", hidden).Invoke(projection, new object[] { null }) &&
                        !(bool)dirtType.GetMethod("CleanFully", hidden).Invoke(projection, new object[] { null }),
                        "offline Solo runs native painting and ignores network texture chunks");
                    Phase("Playing"); Receive(2, current);
                    Assert(partials.Count == 0, "a provisional Playing client does not queue a partial image");
                    committed.SetValue(client, true);
                    Receive(3, stale); Receive(4, null); Receive(5, current);
                    Assert(partials.Count == 1, "only the current server's member image gets buffered");
                    Assign(19u, 2u); Receive(6, current);
                    Assert(partials.Count == 0, "promotion discards the old partial and the simulator does not receive member texture state");
                    dirtType.GetMethod("Clear").Invoke(projection, null);
                    Phase("Failed"); Receive(7, current);
                    Assert(partials.Count == 0, "after exit no chunks survive or enter during disconnection");
                    Assign(23u, 3u);
                    peerField.SetValue(client, stale); Phase("Playing");
                    Receive(8, current); Receive(9, stale);
                    Assert(partials.Count == 1, "on rejoin only the replacement server peer is accepted");
                    // The actual receiver buffers bytes (no Unity texture decode in this harness).
                    long Address(int scene) => ((long)scene << 32) | uint.MaxValue;
                    void Part(int scene, ushort index, ushort count, byte[] payload, uint rev = 8, uint actor = 19)
                    {
                        var packet = Activator.CreateInstance(stateType);
                        stateType.GetField("SceneIndex").SetValue(packet, scene);
                        stateType.GetField("Chunk").SetValue(packet, index);
                        stateType.GetField("Chunks").SetValue(packet, count);
                        stateType.GetField("Revision").SetValue(packet, rev);
                        stateType.GetField("Requester").SetValue(packet, actor);
                        stateType.GetField("Png").SetValue(packet, payload);
                        dirtType.GetMethod("OnState").Invoke(projection, new[] { packet, stale });
                    }
                    byte[] Ready(int scene)
                    {
                        var pending = partials[Address(scene)];
                        return pending?.GetType().GetField("Ready", hidden)?.GetValue(pending) as byte[];
                    }
                    var surfaces = (IDictionary)dirtType.GetField("_surfaces", hidden).GetValue(projection);
                    var bound = Activator.CreateInstance(dirtType.GetNestedType("Surface", BindingFlags.NonPublic));
                    surfaces.Add(Address(270), bound);
                    bound.GetType().GetField("Id", hidden).SetValue(bound, 270);
                    bound.GetType().GetField("Index", hidden).SetValue(bound, -1);
                    bool NeedsBaseline() => (bool)bound.GetType().GetField("NeedsBaseline", hidden).GetValue(bound);
                    Assign(41u, 10u);
                    Part(270, 0, 2, new byte[] { 0x41 });
                    Assign(42u, 11u);
                    Part(270, 1, 2, new byte[] { 0x42 });
                    Assert(!partials.Contains(Address(270)) && NeedsBaseline(),
                        "never combine bytes from different observed assignments; a bound surface needs a fresh baseline");
                    Part(270, 0, 3, new byte[] { 3, 4 });
                    Part(270, 1, 3, new byte[] { 5, 6 });
                    Part(270, 2, 3, new byte[] { 7 });
                    Assert(Ready(270).SequenceEqual(new byte[] { 3, 4, 5, 6, 7 }) && !NeedsBaseline(),
                        "a fresh ordered image with a shorter last chunk completes and cancels recovery");
                    Part(271, 0, 2, new byte[] { 1 });
                    Part(271, 0, 2, new byte[] { 2 }); Part(271, 1, 2, new byte[] { 3 });
                    Assert(Ready(271).SequenceEqual(new byte[] { 2, 3 }), "a new chunk zero restarts even the same revision and receipt");
                    Part(272, 0, 3, new byte[] { 1 }); Part(272, 2, 3, new byte[] { 3 }); Part(272, 1, 3, new byte[] { 2 });
                    Part(273, 0, 2, new byte[] { 1 }); Part(273, 1, 3, new byte[] { 2 });
                    Part(274, 0, 2, new byte[] { 1 }); Part(274, 1, 2, new byte[] { 2, 3 });
                    Part(275, 0, 2, new byte[] { 1 }); Part(275, 1, 2, new byte[] { 2 }, actor: 20);
                    Part(276, 0, 2, new byte[] { 1 }); Part(276, 1, 2, new byte[] { 2 }, rev: 9);
                    Part(277, 0, 3, new byte[] { 1, 2 }); Part(277, 1, 3, new byte[] { 3 });
                    Assert(Enumerable.Range(272, 6).All(id => !partials.Contains(Address(id))),
                        "orphan, gapped or inconsistent count, length, receipt and revision never publish a partial image");
                    Assign(42u, 12u); Part(278, 1, 2, new byte[] { 9 });
                    Assert(Ready(270) == null && NeedsBaseline(), "a staged complete image cannot carry over an observed epoch");

                    // Every simulator numbers its own textures. A crew led by someone else, or merged into
                    // another bubble, must not wait until the new count passes the old one.
                    var gate = bound.GetType().GetField("Gate", hidden).GetValue(bound);
                    void Observed(uint revision, uint pendingStroke)
                    {
                        var receive = gate.GetType().GetMethods(hidden).Single(m => m.Name == "Receive");
                        receive.Invoke(gate, new object[] { revision, (long)revision, 0u, 0u, 19u, null, null });
                        gate.GetType().GetMethod("Begin", hidden).Invoke(gate, new object[] { pendingStroke });
                    }
                    void Whole(uint rev) => Part(270, 0, 1, new byte[] { (byte)rev }, rev, actor: 0);
                    Whole(3); Observed(50, 0);
                    bound.GetType().GetField("NeedsBaseline", hidden).SetValue(bound, false);
                    Assign(42u, 13u); Whole(4);
                    Assert(Ready(270) == null, "the same simulator never repeats an older texture after a roster change");
                    Assign(43u, 14u); Whole(4);
                    Assert(Ready(270).SequenceEqual(new byte[] { 4 }) && !NeedsBaseline(),
                        "a replacement simulator's lower texture number is current");
                    Observed(60, 77); partials.Clear();
                    Assign(44u, 15u); Part(279, 1, 2, new byte[] { 9 });
                    Assert(NeedsBaseline(), "a stroke the departed simulator never confirmed is replaced by the successor's texture");

                    // Strokes in flight during a leader change must not stay on one machine.
                    object Field(string name) => bound.GetType().GetField(name, hidden).GetValue(bound);
                    void Set(string name, object value) => bound.GetType().GetField(name, hidden).SetValue(bound, value);
                    Set("Png", null); Set("Dirty", false);
                    Assign(19u, 16u); Receive(280, stale);
                    Assert(!(bool)Field("Dirty"), "a promoted guest without a baseline does not overwrite the crew's texture");
                    Assign(44u, 17u); Part(282, 1, 2, new byte[] { 9 }); Observed(61, 78);
                    Assign(19u, 18u); Receive(280, stale);
                    Assert((bool)Field("Dirty"), "a promoted guest publishes the stroke its departed simulator never confirmed");
                    Set("Png", new byte[] { 1 }); Set("NeedsCapture", true); Set("NeedsBaseline", false);
                    var acks = (IDictionary)Field("Acks");
                    acks.Add(20u, Activator.CreateInstance(acks.GetType().GetGenericArguments()[1]));
                    Assign(45u, 19u); Part(281, 1, 2, new byte[] { 9 });
                    Assert(!(bool)Field("Dirty") && !(bool)Field("NeedsCapture") && Field("Png") == null && acks.Count == 0 && NeedsBaseline(),
                        "a demoted simulator drops its unsent texture work and asks its successor for the current texture");
                }
                finally { dirtInstance.SetValue(null, oldDirt); }
            }
            finally
            {
                doorInstance.SetValue(null, previousDoor);
                active.SetValue(null, previous);
            }
        });
    }
}
