using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.Sync;

internal static class ModCompatTests
{
    private static TarpRecordView Tarp(int ship, float wear, float x, float[] turn = null) => new TarpRecordView
    {
        Ship = ship,
        Wear = wear,
        Corners = new[] { x, 0f, 0f, x + 2f, 0f, 0f, x + 2f, 0f, 2f },
        Turns = turn ?? new[] { 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f, 0f, 0f, 0f, 1f },
    };

    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        ShipyardRefitProofTests.Run(test, assert);
        CustomPaintingsCacheTests.Run(test, assert);
        Program.RunKeepsakesHeldScalarTests(test, assert);
        ItemSync.TestGalleyHandScope(test, assert);
        test("Galley hand scope: shipped soup flush publishes custody, confirms the exact recipe, then submits consumption", () =>
        {
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var session = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.DedicatedClientSession");
            var flush = session.Methods.Single(m => m.Name == "FlushSoupFrames");
            var calls = flush.Body.Instructions.Select(i => (i.Operand as Mono.Cecil.MethodReference)?.Name).ToList();
            int publish = calls.IndexOf("TryNativeConsumptionIdentity"), read = calls.IndexOf("TryRead"), submit = calls.IndexOf("TryBeginNativeConsumption");
            assert(publish >= 0 && publish < read && read < submit, "drink must not precede the hand publication and exact recipe gate");
            var galley = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.GalleyPotCompat");
            assert(galley.Methods.Single(m => m.Name == "TryRead").Body.Instructions.Any(i =>
                i.Operand is Mono.Cecil.MethodReference called && called.Name == "ConfirmedRecipe"), "modded drink skipped its exact recipe");
        });
        test("Climate join requires every shared setting to match", () =>
        {
            var host = new List<ModSetting>();
            var guest = new List<ModSetting>();
            foreach (var rule in ModCatalog.SimulationSettings)
            {
                if (rule.Guid != ModCatalog.ClimateGuid) continue;
                host.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "40" });
                guest.Add(new ModSetting { Guid = rule.Guid, Section = rule.Section, Key = rule.Key, Value = "40" });
            }
            assert(host.Count > 0 && ModCatalog.ClimateSettingsProblem(host, guest) == null, "matching settings refused");
            guest[0].Value = "50";
            string problem = ModCatalog.ClimateSettingsProblem(host, guest);
            assert(problem.Contains(guest[0].Key) && problem.Contains("40"), "setting mismatch was not explained");
            guest.RemoveAt(0);
            assert(ModCatalog.ClimateSettingsProblem(host, guest).Contains("Could not read"), "a missing setting was accepted");
        });

        test("tarp snapshots match order-free within tolerance and treat q and -q alike", () =>
        {
            var a = new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5f) };
            var b = new List<TarpRecordView> { Tarp(40, 21.5f, 5.03f), Tarp(-1, 10f, 0.01f) };
            assert(TarpSnapshotMath.SameSet(a, b), "reordered tarps with float noise did not match");

            var flipped = Tarp(-1, 10f, 0f, new[] { 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f });
            assert(TarpSnapshotMath.SameRecord(Tarp(-1, 10f, 0f), flipped), "negated quaternion treated as a different turn");

            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f) }), "missing tarp matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(50, 20f, 5f) }), "other ship matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5.2f) }), "moved corner matched");
            assert(!TarpSnapshotMath.SameSet(a, new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 25f, 5f) }), "repaired tarp matched");
            assert(!TarpSnapshotMath.SameSet(new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(-1, 10f, 0f) },
                new List<TarpRecordView> { Tarp(-1, 10f, 0f), Tarp(40, 20f, 5f) }), "one record matched twice");
            var changed=Tarp(-1,10f,0f); changed.Colour="#FF2244";
            assert(!TarpSnapshotMath.SameRecord(Tarp(-1,10f,0f),changed),"changed tarp colour must trigger native apply");
            changed=Tarp(-1,10f,0f); changed.Nailed=true;
            assert(!TarpSnapshotMath.SameRecord(Tarp(-1,10f,0f),changed),"changed knot lock must trigger native apply");
            var nan = Tarp(-1, 10f, 0f); nan.Corners[0] = float.NaN;
            assert(!TarpSnapshotMath.SameRecord(nan, nan), "NaN corner matched");
            assert(TarpSnapshotMath.SameSet(new List<TarpRecordView>(), null), "two empty tarp sets differ");
        });

        test("tarp payload cap counts UTF-8 bytes, not characters", () =>
        {
            assert(TarpSnapshotMath.FitsPayload(null, 10) && TarpSnapshotMath.FitsPayload("0123456789", 10), "payload at the cap rejected");
            assert(!TarpSnapshotMath.FitsPayload("01234567890", 10), "payload over the cap accepted");
            assert(!TarpSnapshotMath.FitsPayload(new string('\u044f', 6), 10), "multi-byte payload measured in characters");
        });

        test("photo mode clock keeps running and rolls the day over at midnight", () =>
        {
            PhotoModeClock.Extrapolate(3, 10f, 11f, 0.01f, 100f, out int day, out float global, out float local);
            assert(day == 3 && Math.Abs(global - 11f) < 1e-4f && Math.Abs(local - 12f) < 1e-4f, "clock did not advance at the sampled rate");
            PhotoModeClock.Extrapolate(3, 23.5f, 23.9f, 0.01f, 100f, out day, out global, out local);
            assert(day == 4 && Math.Abs(global - 0.5f) < 1e-3f && Math.Abs(local - 0.9f) < 1e-3f, "midnight did not roll the day");
            PhotoModeClock.Extrapolate(3, 10f, 10f, -1f, 100f, out day, out global, out _);
            assert(day == 3 && global == 10f, "negative rate moved the clock back");
            PhotoModeClock.Extrapolate(3, 10f, 10f, float.NaN, 100f, out day, out global, out _);
            assert(day == 3 && global == 10f, "NaN rate corrupted the clock");

            assert(PhotoModeClock.SampleRate(23.9f, 0.1f, 20f, out float rate) && Math.Abs(rate - 0.01f) < 1e-4f, "midnight wrap broke the rate sample");
            assert(!PhotoModeClock.SampleRate(10f, 10.5f, 0.01f, out _), "too short a sample accepted");
            assert(!PhotoModeClock.SampleRate(10f, 5f, 10f, out _), "backwards scrub accepted as a rate");
        });

        test("host content epoch blocks stale drop scalars after host pour without blocking up-to-date drops", () =>
        {
            var epoch = default(ItemContentEpoch);
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 5), "idle item rejected holder scalars");

            // Host pours soup into guest 2's held mug at revision 6; guest 2 drops before receiving revision 6.
            epoch.Record(revision: 6, author: 1);
            assert(epoch.SupersedesClientScalars(actor: 2, knownRevision: 5), "pre-pour drop overwrote host pour scalars");
            assert(epoch.SupersedesClientScalars(actor: 2, knownRevision: 0), "uninitialized revision overwrote host pour scalars");
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 6), "drop after receiving pour result was rejected");
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 7), "later ageing revision after pour was rejected");

            // Guest 2's own locally predicted operation does not reject guest 2's immediate drop, only other guests'.
            epoch.Record(revision: 8, author: 2);
            assert(!epoch.SupersedesClientScalars(actor: 2, knownRevision: 6), "author's own predicted operation blocked its drop");
            assert(epoch.SupersedesClientScalars(actor: 3, knownRevision: 6), "third player's stale drop overwrote guest 2's operation");
        });

        test("pending mug state queue clears stale entry on direct apply and expires unapplied entries", () =>
        {
            var queue = new PendingItemStateQueue<int>(capacity: 4, timeout: 15f);
            int appliedValue = 0;
            bool mugReady = false;

            queue.Receive(42, 100, now: 1f, state => { if (!mugReady) return false; appliedValue = state; return true; });
            assert(queue.Count == 1 && appliedValue == 0, "unresolved mug was not queued");

            // Mug spawns and a newer state applies directly before Tick drains the queue.
            mugReady = true;
            queue.Receive(42, 200, now: 1.1f, state => { if (!mugReady) return false; appliedValue = state; return true; });
            assert(appliedValue == 200 && queue.Count == 0, "direct apply left stale queued state behind");

            queue.Drain(now: 1.25f, state => { appliedValue = state; return true; });
            assert(appliedValue == 200, "Tick overwrote newer state with stale queued state");

            // Timeout eviction when mug never resolves.
            mugReady = false;
            queue.Receive(77, 300, now: 10f, _ => false);
            queue.Drain(now: 24.9f, _ => false);
            assert(queue.Count == 1, "pending mug expired before timeout");
            queue.Drain(now: 25.1f, _ => false);
            assert(queue.Count == 0, "timed-out mug stayed queued");
        });

        test("mod compat handlers wire host item resolution, waiting queues, and clothesline line guard", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var vittles = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.VittlesCompat");
                var stoves = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.BetterStovesCompat");
                var clothesline = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.ClotheslineCompat");
                var items = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.ItemSync");
                assert(vittles != null && stoves != null && clothesline != null && items != null, "missing mod compat types");

                bool Calls(Mono.Cecil.MethodDefinition m, string name) =>
                    m.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == name);

                var tryVittles = vittles.Methods.FirstOrDefault(m => m.Name == "TryExecuteAction");
                assert(tryVittles != null && Calls(tryVittles, "ResolveHostItem") && Calls(tryVittles, "IsTombstoned"),
                    "VittlesCompat does not refresh/check host items before executing");

                var tryPour = stoves.Methods.FirstOrDefault(m => m.Name == "TryExecutePour");
                assert(tryPour != null && Calls(tryPour, "ResolveHostItem") && Calls(tryPour, "IsTombstoned"),
                    "BetterStovesCompat does not refresh/check host items before pouring");

                var onClothesline = clothesline.Methods.FirstOrDefault(m => m.Name == "OnRequest");
                assert(onClothesline != null && Calls(onClothesline, "RejectHostClotheslineHang"),
                    "ClotheslineCompat does not guard Hang against an untied line");

                var clearActor = items.Methods.FirstOrDefault(m => m.Name == "ClearRemoteActor");
                assert(clearActor != null && Calls(clearActor, "ForgetActor"),
                    "ClearRemoteActor does not drop waiting Vittles/BetterStoves actions on disconnect");

                var applyOp = items.Methods.FirstOrDefault(m => m.Name == "ApplyOperationChange");
                assert(applyOp != null && Calls(applyOp, "SyncHostOperationChange"),
                    "ApplyOperationChange does not update Vittles bowl/jar/mug-drink state on host");

                var behaviour = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
                var dock = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.BetterPortsDockSync");
                assert(behaviour != null && dock != null, "missing CoopBehaviour or BetterPortsDockSync");
                var reset = dock.Methods.Single(m => m.Name == "Reset");
                var tick = dock.Methods.Single(m => m.Name == "Tick");
                var remote = dock.Methods.Single(m => m.Name == "OnRemote");
                var teardown = behaviour.Methods.Single(m => m.Name == "TeardownSession");
                assert(teardown.Body.Instructions.Any(i =>
                        i.Operand is Mono.Cecil.MethodReference r && r.DeclaringType.FullName == dock.FullName && r.Name == reset.Name) &&
                    Calls(tick, "get_IsDedicatedPlaying") && Calls(remote, "HasRemoteModFeature") &&
                    !dock.Fields.Any(f => f.Name == "_remoteInDock"),
                    "BetterPorts must reset the dock projection at teardown and leave occupancy to WorldServer");
            }
        });

        test("Dedicated native load waits for staged prefab registration before invoking the menu", () =>
        {
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var coop = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var move = coop.NestedTypes.Single(t => t.Name.StartsWith("<LoadDedicatedBootstrapWorld>"))
                .Methods.Single(m => m.Name == "MoveNext");
            var calls = move.Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>()
                .Select(m => m.Name).ToList();
            int guard = calls.IndexOf("MissingStagedPrefab");
            assert(guard >= 0 && calls.IndexOf("MissingScenePrefab") > guard &&
                calls.IndexOf("TryStartDedicatedScene") > guard, "an empty slot can reach SaveLoadManager.LoadGame");
            var synth = plugin.MainModule.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer");
            var end = synth.Methods.Single(m => m.Name == "OnJoinBootstrapEnd" && m.Parameters.Count == 4);
            assert(end.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r &&
                r.Name == "get_StagedPrefabIndices"), "the guard has no staged items to check");
        });

        test("Planks, bundles and canvas packs are used up by any crewmate, whoever owns them", () => Program.WithRuntimeAssembly(dll =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            var tent = dll.GetType("SailwindCoop.Sync.TentandPlankCompat", true);
            var installed = tent.GetField("_syncEnabled", flags);
            bool Used(int prefab) => (bool)tent.GetMethod("UsesUp", flags).Invoke(null, new object[] { prefab });
            assert(!Used(641), "without the mod slot 641 may hold anything");
            installed.SetValue(null, true);
            try
            {
                assert(new[] { 217, 640, 641, 642, 644, 645 }.All(Used), "lumber, bundles, planks, canvas packs and pallets are used where they lie");
                assert(!Used(643) && !Used(646) && !Used(216) && !Used(1), "poles and other items are not used up");
            }
            finally { installed.SetValue(null, false); }

            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.GetType("SailwindCoop.Sync.ItemSync");
            Mono.Cecil.MethodDefinition Method(string name) => items.Methods.Single(m => m.Name == name);
            List<string> Calls(Mono.Cecil.MethodDefinition m) => m.Body.Instructions.Select(i => i.Operand)
                .OfType<Mono.Cecil.MethodReference>().Select(m => m.Name).ToList();
            var hand = Method("IsHandConsumable").Body.Instructions.Select(i => i.Operand)
                .OfType<Mono.Cecil.TypeReference>().Select(t => t.Name).ToList();
            assert(hand.Contains("ShipItemFood") && hand.Contains("ShipItemFishingHook"), "food and hooks are used from the hand");
            var notify = Calls(Method("NotifyConsume"));
            int plain = notify.IndexOf("Send"), interaction = notify.IndexOf("SendRequest");
            assert(notify.IndexOf("UsesUp") >= 0 && notify.IndexOf("UsesUp") < plain && interaction > plain &&
                notify.IndexOf("RememberUse") > interaction, "a plank must go as a use, which the server does not check against its owner");
            var leader = Calls(Method("MayUseUp"));
            assert(leader.Contains("IsHandConsumable") && leader.Contains("UsesUp") &&
                items.Methods.Any(m => m.HasBody && Calls(m).Contains("MayUseUp")), "the leader must accept what the sender sends");
            assert(Method("OnServerItemRequestRejected").Body.Instructions.Any(i => i.Operand is Mono.Cecil.FieldReference f && f.Name == "_itemUses") &&
                Calls(Method("RetryRejectedUses")).Contains("Send"), "a use refused during a handover is sent again");

            var retry = Method("RetryRejectedUses").Body.Instructions;
            assert(Method("OnDespawnObject").Body.Instructions.Any(i => i.Operand is Mono.Cecil.FieldReference f && f.Name == "_itemUses"),
                "a same-frame admin despawn and restore cancels the previous use");
            assert(retry.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && ((Mono.Cecil.FieldReference)i.Operand).Name == "_consumingItem") &&
                retry.Any(i => i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld && ((Mono.Cecil.FieldReference)i.Operand).Name == "_consumeRefresh"),
                "the new leader must mark the item as consumed, or no despawn is sent");

            var next = dll.GetType("SailwindCoop.Sync.ItemSync", true).GetMethod("NextUseStep", flags);
            var own = dll.GetType("SailwindCoop.Sync.ItemSync", true).GetMethod("RetryOwnHand", flags);
            bool Hand(bool leaderNow, bool gone, bool back, bool sent) =>
                (bool)own.Invoke(null, new object[] { leaderNow, gone, back, sent });
            assert(Hand(true, true, false, false) && !Hand(false, true, false, false) &&
                !Hand(true, false, false, false) && !Hand(true, true, true, false) && !Hand(true, true, false, true),
                "only an elected holder without a copy asks the server once to settle its hand");
            assert(Calls(Method("OnLocalRodHook")).Contains("RememberUse") && Calls(Method("RetryRejectedUses")).Contains("DeckAuthorityHeld"),
                "hook uses share retry tracking and a retry observes the deck fence");
            string Step(bool settled, bool rejected, bool back, bool taken, bool leader, bool ready) =>
                next.Invoke(null, new object[] { settled, rejected, back, taken, leader, ready }).ToString();
            assert(Step(false, true, true, false, false, true) == "Resend", "a copy sent again by the new leader must not cancel the use");
            assert(Step(false, true, true, false, false, false) == "Wait", "the use waits for its next try");
            assert(Step(false, true, true, true, false, true) == "Done", "a copy somebody has taken is left alone");
            assert(Step(false, false, true, false, false, true) == "Wait", "an unanswered use is not sent twice");
            assert(Step(false, true, true, false, true, true) == "Destroy", "a player who became the leader finishes the use");
            assert(Step(false, false, true, false, true, true) == "Destroy", "a use sent just before the promotion gets no answer and must not be lost");
            assert(Step(false, false, true, true, true, true) == "Done", "the new leader also leaves a taken copy alone");
            assert(Step(false, true, true, false, true, false) == "Wait", "the new leader waits for the end of the handover");
            assert(Step(false, true, false, false, true, false) == "Wait", "the new leader waits for the item to come back");
            assert(Step(true, true, true, false, true, true) == "Done", "a removed item or a passed deadline ends the use");
        }));

        test("Shipyard Expansion loads before the co-op plugin, which keeps its part template", () =>
        {
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            assert(plugin.MainModule.GetType("SailwindCoop.Plugin").CustomAttributes.Any(a => a.AttributeType.Name == "BepInDependency" &&
                System.Text.Encoding.ASCII.GetString(a.GetBlob()).Contains("com.nandbrew.shipyardexpansion")), "the order must not rest on the alphabet");
        });

        test("Boat Colors sends the last colour of a hull put away before the delay ends", () => Program.WithRuntimeAssembly(dll =>
        {
            var type = dll.GetType("SailwindCoop.Sync.BoatColorsCompat", true);
            var packet = dll.GetType("SailwindCoop.Net.BoatColorStateMsg", true);
            object msg = Activator.CreateInstance(packet);
            packet.GetField("R").SetValue(msg, 1f);
            packet.GetField("A").SetValue(msg, 1f);
            var chosen = type.GetMethod("StillChosen", BindingFlags.Static | BindingFlags.NonPublic);
            var color = Nullable.GetUnderlyingType(chosen.GetParameters()[1].ParameterType);
            object Color(float r, float g) => Activator.CreateInstance(color, r, g, 0f, 1f);
            bool Sent(bool hull, object worn) => (bool)chosen.Invoke(null, new[] { hull, worn, msg });
            assert(Sent(false, null), "the colour stayed only with the player who chose it");
            assert(Sent(true, Color(1f, 0f)), "a worn colour is sent");
            assert(!Sent(true, Color(0f, 1f)) && !Sent(true, null), "a replaced colour is not sent");
        }));

        test("The missing item message comes before the general scene start timeout", () => Program.WithRuntimeAssembly(dll =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
            float wait = (float)dll.GetType("SailwindCoop.Runtime.CoopBehaviour", true).GetField("PrefabWaitSeconds", flags).GetRawConstantValue();
            double start = (double)dll.GetType("SailwindCoop.Net.ScopedJoinTiming", true).GetField("SceneStartSeconds", flags).GetRawConstantValue();
            assert(wait > 0f && wait <= start - 2, "the join ends with a general timeout and never names the item");
        }));

        test("Cloned ships keep their paint for a new hull and leave no slot names in the save", () => Program.WithRuntimeAssembly(dll =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var type = dll.GetType("SailwindCoop.Sync.BoatColorsCompat", true);
            var packet = dll.GetType("SailwindCoop.Net.BoatColorStateMsg", true);
            object Call(string method, params object[] args) => type.GetMethod(method, flags).Invoke(null, args);
            var kept = (System.Collections.IDictionary)type.GetField("_vesselPaint", flags).GetValue(null);
            object Queue(string key)
            {
                object msg = Activator.CreateInstance(packet);
                packet.GetField("Key").SetValue(msg, key);
                Call("QueueColor", msg, 1f);
                return msg;
            }
            string ship = "vessel:" + Guid.NewGuid().ToString("N") + " hull";
            Queue("BOAT dhow small (10) hull");
            Queue(ship);
            object last = Queue(ship);
            assert(kept.Count == 1 && kept[ship] == last, "a ship returned from storage needs its last colour");
            Call("Reset");
            assert(kept.Count == 0, "paint of the previous world must not survive the session");
            assert((string)Call("WithoutClones", "BOAT dhow small (10) hull=#1,BOAT dhow small (10)_CoopClone_10000 hull=#2,BOAT dhow small (10) trim=#3,") ==
                "BOAT dhow small (10) hull=#1,BOAT dhow small (10) trim=#3,", "stock paint stays, clone names go");

            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var boatColors = plugin.MainModule.GetType("SailwindCoop.Sync.BoatColorsCompat");
            var calls = boatColors.Methods.Single(m => m.Name == "CacheClone")
                .Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>().Select(m => m.Name).ToList();
            assert(calls.IndexOf("UseTemplateDefaults") > calls.IndexOf("Invoke") && calls.IndexOf("Invoke") >= 0,
                "a new ship must not wear the paint of the ship it was copied from");
            assert(calls.Contains("RequeueClonePaint"), "recreated clones must re-queue their own saved paint immediately");
            var resetCalls = boatColors.Methods.Single(m => m.Name == "Reset")
                .Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>().Select(m => m.Name).ToList();
            assert(resetCalls.Contains("ResetClones"), "Reset must prune cached clone bodies");
        }));

        test("BoatColors reconnect reuses only the same vessel identity and restores native defaults", () => Program.WithRuntimeAssembly(dll =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            var manager = dll.GetType("SailwindCoop.Sync.DynamicBoatCloneManager", true);
            var entry = manager.GetNestedType("CloneEntry", BindingFlags.NonPublic);
            var id = Guid.NewGuid();
            var previous = Activator.CreateInstance(entry, true);
            entry.GetField("PrefabIndex").SetValue(previous, 10);
            var vessel = entry.GetField("VesselId");
            var reusable = entry.GetMethod("Matches", flags);
            assert(vessel != null && reusable != null, "same model and slot are not a persistent vessel identity");
            vessel.SetValue(previous, id);
            assert((bool)reusable.Invoke(previous, new object[] { 10, id }), "a retained hull for the same vessel must stay");
            assert(!(bool)reusable.Invoke(previous, new object[] { 10, Guid.NewGuid() }), "a replacement hull with the same model cannot reuse the old ship");
            assert(!(bool)reusable.Invoke(previous, new object[] { 40, id }), "different hull model cannot be reused");

            var compat = dll.GetType("SailwindCoop.Sync.BoatColorsCompat", true);
            var reset = compat.GetMethod("RestoreCloneDefaults", flags);
            assert(reset != null, "retained clone with no server paint must restore native defaults");
            string oldName = "BOAT dhow small (10)_CoopClone_10000", other = "BOAT dhow small (10)_CoopClone_10010";
            var nativeDefaults = new System.Collections.Hashtable {
                [oldName + " hull"] = "stock brown", [oldName + " trim"] = "stock blue",
                [other + " hull"] = "stock yellow"
            };
            var visible = new System.Collections.Hashtable {
                [oldName + " hull"] = "unsent red", [oldName + " trim"] = "old green",
                [other + " hull"] = "shared orange"
            };
            reset.Invoke(null, new object[] { oldName, nativeDefaults, (Action<string, object>)((key, color) => visible[key] = color) });
            assert((string)visible[oldName + " hull"] == "stock brown" && (string)visible[oldName + " trim"] == "stock blue" &&
                (string)visible[other + " hull"] == "shared orange" && !visible.ContainsKey(oldName + " cabin"),
                "an absent canonical color must restore only this clone's available native defaults");

            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var cloneType = plugin.MainModule.GetType("SailwindCoop.Sync.DynamicBoatCloneManager");
            var colorType = plugin.MainModule.GetType("SailwindCoop.Sync.BoatColorsCompat");
            List<string> Calls(Mono.Cecil.TypeDefinition t, string method) => t.Methods.Single(m => m.Name == method)
                .Body.Instructions.Select(i => i.Operand).OfType<Mono.Cecil.MethodReference>().Select(m => m.Name).ToList();
            assert(Calls(cloneType, "EnsureClone").Contains("Matches") && Calls(cloneType, "EnsureClone").Contains("RemoveClone"),
                "manifest reuse must actually check the persistent vessel identity");
            assert(Calls(colorType, "ResetClones").Contains("RestoreCloneDefaults"), "the live reconnect path must reset unconfirmed paint without dropping materials");
            assert(Calls(colorType, "CacheClone").Contains("ForgetMaterials") && Calls(colorType, "CacheClone").Contains("RequeueClonePaint"),
                "a replacement or recreated stored hull must acquire new materials and reapply its own canonical palette");
            // Exercise the real deferred palette, not a local fallback copy. Reset
            // discards unsent/old-session paint; the new baseline may be sparse.
            var packet = dll.GetType("SailwindCoop.Net.BoatColorStateMsg", true);
            object Paint(string key)
            {
                object p = Activator.CreateInstance(packet);
                packet.GetField("Key").SetValue(p, key);
                return p;
            }
            string canonicalKey = "vessel:" + id.ToString("N") + " hull";
            string unsentKey = "vessel:" + id.ToString("N") + " trim";
            var unsent = Paint(unsentKey);
            compat.GetMethod("QueueColor", flags).Invoke(null, new object[] { unsent, 1f });
            compat.GetMethod("Reset", flags).Invoke(null, null);
            object fresh = Paint(canonicalKey);
            compat.GetMethod("RememberVesselPaint", flags).Invoke(null, new object[] { fresh });
            compat.GetMethod("RequeueClonePaint", flags).Invoke(null, null);
            var pending = (System.Collections.IDictionary)compat.GetField("_pendingColors", flags).GetValue(null);
            assert(ReferenceEquals(pending[canonicalKey], fresh) && !pending.Contains(unsentKey),
                "fresh paint must be requeued without resurrecting an unconfirmed color missing from the server baseline");
            compat.GetMethod("Reset", flags).Invoke(null, null);
        }));

        test("BoatColors permanent sale removes only that vessel's queued and remembered paint, not storage", () => Program.WithRuntimeAssembly(dll =>
        {
            const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public;
            var type = dll.GetType("SailwindCoop.Sync.BoatColorsCompat", true);
            var packet = dll.GetType("SailwindCoop.Net.BoatColorStateMsg", true);
            var sale = type.GetMethod("OnVesselRemoved", flags);
            assert(sale != null, "a permanently sold vessel's remembered paint otherwise remains queued");
            var queue = type.GetMethod("QueueColor", flags);
            var kept = (System.Collections.IDictionary)type.GetField("_vesselPaint", flags).GetValue(null);
            var outgoing = (System.Collections.IDictionary)type.GetField("_pendingOutgoing", flags).GetValue(null);
            var pending = (System.Collections.IDictionary)type.GetField("_pendingColors", flags).GetValue(null);
            var sold = Guid.NewGuid();var stored = Guid.NewGuid();
            string Key(Guid id) => "vessel:" + id.ToString("N") + " hull";
            foreach (var id in new [] { sold, stored })
            {
                object msg = Activator.CreateInstance(packet);
                packet.GetField("Key").SetValue(msg, Key(id));
                queue.Invoke(null, new object[] { msg, 1f });
                pending[Key(id)] = msg;
            }
            sale.Invoke(null, new object[] { stored, "stored" });
            sale.Invoke(null, new object[] { sold, "" });
            foreach (var map in new[] { kept, outgoing, pending })
                assert(!map.Contains(Key(sold)) && map.Contains(Key(stored)), "only permanent sale may forget the persistent paint");
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var dispatch = plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour").Methods.Single(m => m.Name == "HandleVesselLifecycleState");
            assert(dispatch.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == "OnVesselRemoved"),
                "ordinary lifecycle notification must drive the client cache cleanup");
            type.GetMethod("Reset", flags).Invoke(null, null);
        }));

        test("a joining client's save names the Shipyard Expansion version its boats were made with", () =>
        {
            KeyValuePair<string, bool> Ship(string rig, bool sails = true) => new KeyValuePair<string, bool>(rig, sails);
            string Version(params KeyValuePair<string, bool>[] ships) => ShipyardExpansionSave.Version(ships, "0.13.1");

            assert(Version() == "0.13.1",
                "stock boats must not be converted");
            void Unsafe(params KeyValuePair<string, bool>[] rows)
            {
                try { Version(rows); }
                catch (InvalidDataException e) when (e.Message.Contains("Shipyard Expansion")) { return; }
                throw new Exception("Mixed native rig generations silently stamped a single version.");
            }
            assert(Version(Ship("0(3,1,1,0,False,x])|0.13.1")) == "0.13.1", "a modern boat must not be converted again");
            Unsafe(Ship("|0.12.2"), Ship("|0.9.4")); Unsafe(Ship("|0.9.4"), Ship("|0.12.2"));
            Unsafe(Ship(""), Ship("|0.13.1"));
            assert(Version(Ship("0.12.2")) == "0.12.2", "a bare legacy version token was mistaken for a vanilla layout");
            assert(Version(Ship("")) == null && Version(Ship("0(3,1,1,0])")) == null, "a save made without the mod loses its conversion");
            assert(Version(Ship("", sails: false)) == "0.13.1", "a bare boat says nothing about the save");

            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var synth = Program.ColdJoinSynthesisBody(plugin);
                assert(synth.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r &&
                        r.DeclaringType.FullName == "SailwindCoop.Sync.ShipyardExpansionRig" && r.Name == "StampSave"),
                    "the assembled save does not carry the mod's version");
            }
        });

        test("Shipyard Expansion cold join materializes and validates authoritative clone rig before native load", () =>
        {
            // Vendor 0.13.1 converts legacy sails before native LoadData applies parts.
            // Sanitized witness from a failing cold join: these valid optional mast slots
            // have not yet registered on the unconfigured clone.
            int[] savedMasts = { 0, 3, 3, 5, 5, 8, 11, 14, 15 };
            int[] inactive = { 8, 14, 15 };
            var before = new HashSet<int>(savedMasts.Except(inactive));
            assert(savedMasts.Any(m => !before.Contains(m)), "fixture must include unregistered optional masts");
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var synth = plugin.MainModule.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer");
            var build = synth.Methods.Single(m => m.Name == "ApplyVesselCustomizationToSaveObject");
            assert(build.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference r && r.Name == "PrepareColdJoinCloneRig"),
                "cold-join serialization reaches native SE LoadNeeds without preparing the recorded clone parts and validating its mast registry");
        });
        test("Shipyard Expansion cold join preserves exact authoritative part choices and sail mast rows", () =>
        {
            int[][] choices = {
                new[] {0,0,0,0,0,1,0,1,1,0,0,0,1,0,0,0,0,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0},
                new[] {1,1,1,1,3,2,0,4,4,0,1,0,0,1,1,0,1,1,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0,0}
            };
            int[][] saved = { new[] {0,3,3,5,5,8,11,14,15}, new[] {2,2,2,4,4,4,7,7,12,13,19,20,22} };
            int[][] missing = { new[] {8,14,15}, new[] {2,4,7,12,13,19,20,22} };
            for (int k = 0; k < choices.Length; k++)
            {
                int[] options = choices[k].Select(v => v + 1).ToArray();
                assert(ShipyardExpansionSave.ClonePartProjectionProblem(choices[k], choices[k], options) == null, "valid choices refused");
                var before = new HashSet<int>(saved[k].Except(missing[k]));
                assert(ShipyardExpansionSave.CloneSailProjectionProblem(saved[k], m => before.Contains(m), m => false, false) != null, "unregistered mast was accepted");
                var after = new HashSet<int>(saved[k]);
                assert(ShipyardExpansionSave.CloneSailProjectionProblem(saved[k], after.Contains, m => false, false) == null, "materialized compatible rig was refused");
                assert(ShipyardExpansionSave.CloneSailProjectionProblem(saved[k], after.Contains, m => m == saved[k][0], false) != null, "migration-changing mast accepted");
                assert(ShipyardExpansionSave.CloneSailProjectionProblem(saved[k], after.Contains, m => false, true) != null, "migration hull accepted");
                var corrupt = (int[])choices[k].Clone(); corrupt[5]++;
                assert(ShipyardExpansionSave.ClonePartProjectionProblem(choices[k], corrupt, options) != null, "different authored option accepted");
                assert(ShipyardExpansionSave.ClonePartProjectionProblem(choices[k], choices[k].Take(33).ToArray(), options.Take(33).ToArray()) != null, "truncated layout accepted");
                assert(ShipyardExpansionSave.ClonePartProjectionProblem(null, corrupt, options) != null, "invalid local option accepted");
            }
            assert(ShipyardExpansionSave.IsZeroMastConversion(7.5f, 7.5f), "exact unchanged height rejected");
            assert(!ShipyardExpansionSave.IsZeroMastConversion(7.5f, 7.51f), "nonzero height change accepted");
            assert(!ShipyardExpansionSave.IsZeroMastConversion(float.PositiveInfinity, float.PositiveInfinity), "nonfinite height accepted");
            assert(!ShipyardExpansionSave.IsZeroMastConversion(float.NaN, float.NaN), "NaN height accepted");
        });

        test("custom mod GoPointerButton subclasses stay local in InteractionPolicy", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var policy = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.InteractionPolicy");
                var cctor = policy?.Methods.FirstOrDefault(m => m.Name == ".cctor");
                assert(policy != null && cctor != null, "missing InteractionPolicy type initializer");
                var strings = new HashSet<string>(cctor.Body.Instructions
                    .Where(i => i.Operand is string)
                    .Select(i => (string)i.Operand), StringComparer.Ordinal);
                foreach (string name in new[]
                {
                    "HearthDoorLeaf", "HearthOvenDoor", "HearthOvenMouth", "GRPart",
                    "VittlesButton", "CoopHatch", "MillButton",
                    "ClotheslineLine", "PortLadder", "NANDLadder", "TarpKnot"
                })
                    assert(strings.Contains(name), "custom button " + name + " missing from InteractionPolicy.Local");
            }
        });

        test("fixed-folder package checks cover multi-bundle ports and sail packs", () =>
        {
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.ShatteredSeasGuid, out string f1, out string[] b1) &&
                f1 == "ShatteredSeasExpansion" && b1.SequenceEqual(new[] { "Veil Piercer" }), "ShatteredSeas mapping");
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.ShatteredSeasSmallGuid, out string f2, out string[] b2) &&
                f2 == "Shattered Seas Small" && b2.SequenceEqual(new[] { "shroud small" }), "ShatteredSeasSmall mapping");
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.BetterPortsGuid, out string f3, out string[] b3) &&
                f3 == "Better Ports" && b3.SequenceEqual(new[] { "betterports", "betterportsscenery" }), "BetterPorts multi-bundle mapping");
            assert(ModCatalog.TryFixedFolderPackage(ModCatalog.GaffPackGuid, out string f4, out string[] b4) &&
                f4 == "Crystal Isles Sail Pack" && b4.SequenceEqual(new[] { "s_topsail_gaff_135" }), "GaffPack mapping");

            string root = Path.Combine(Path.GetTempPath(), "SailwindCoopFixedFolder-" + Guid.NewGuid().ToString("N"));
            try
            {
                string portsDir = Directory.CreateDirectory(Path.Combine(root, "Better Ports")).FullName;
                File.WriteAllText(Path.Combine(portsDir, "BetterPorts.dll"), "dll");
                File.WriteAllText(Path.Combine(portsDir, "betterports"), "bundle1");
                File.WriteAllText(Path.Combine(portsDir, "betterportsscenery"), "bundle2");
                var portPlugin = new LoadedPlugin { Guid = ModCatalog.BetterPortsGuid, Version = "1.0.1",
                    Location = Path.Combine(portsDir, "BetterPorts.dll") };
                var entry = ModCatalog.Build(root, new[] { portPlugin }, Array.Empty<string>(), null).Single();
                assert(ModCatalog.FixedFolderProblem(entry, null) == null, "valid Better Ports package failed check");

                string guestDir = Directory.CreateDirectory(Path.Combine(root, "guest")).FullName;
                string guestRenamed = Directory.CreateDirectory(Path.Combine(guestDir, "Better Ports")).FullName;
                File.WriteAllText(Path.Combine(guestRenamed, "BetterPorts.dll"), "dll");
                File.WriteAllText(Path.Combine(guestRenamed, "betterports"), "bundle1");
                var guestPlugin = new LoadedPlugin { Guid = ModCatalog.BetterPortsGuid, Version = "1.0.1",
                    Location = Path.Combine(guestRenamed, "BetterPorts.dll") };
                var missingSecond = ModCatalog.Compare(new[] { entry }, guestDir, new[] { guestPlugin }).Single();
                assert(missingSecond.Kind == ModDiffKind.Different && missingSecond.Detail.Contains("betterportsscenery"),
                    "missing second Better Ports bundle was not reported");
                assert(ModCatalog.FixedFolderProblem(entry, guestDir).Contains("occupied"),
                    "occupied Better Ports fixed folder was not blocked");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        test("SimulationSettings covers Vittles and Dizzy.Clothesline shared config rules", () =>
        {
            int vittlesCount = ModCatalog.SimulationSettings.Count(r => r.Guid == ModCatalog.VittlesGuid);
            int clotheslineCount = ModCatalog.SimulationSettings.Count(r => r.Guid == ModCatalog.ClotheslineGuid);
            assert(vittlesCount == 10, "expected 10 Vittles SimulationSettings rules, got " + vittlesCount);
            assert(clotheslineCount == 4, "expected 4 Clothesline SimulationSettings rules, got " + clotheslineCount);
            assert(ModCatalog.SimulationSettings.Length + 16 <= ModLimits.MaxSettings,
                "ModLimits.MaxSettings cannot hold all SimulationSettings and build signatures");
        });

        test("AreModListsIdentical distinguishes matching non-excluded mods from mismatches and exclusions", () =>
        {
            assert(!ModCatalog.AreModListsIdentical(false, null, new List<ModDiff>(), new List<string>()),
                "unchecked manifest must not report identical mods");
            assert(!ModCatalog.AreModListsIdentical(true, "missing sim", new List<ModDiff>(), new List<string>()),
                "simulation problem must block VerifiedIdenticalMods");
            assert(ModCatalog.AreModListsIdentical(true, null, new List<ModDiff>(), new List<string>()),
                "zero mods must count as identical");

            string root = Path.Combine(Path.GetTempPath(), "SailwindCoopModParity-" + Guid.NewGuid().ToString("N"));
            try
            {
                string hostRoot = Directory.CreateDirectory(Path.Combine(root, "host")).FullName;
                string guestRoot = Directory.CreateDirectory(Path.Combine(root, "guest")).FullName;
                File.WriteAllText(Path.Combine(hostRoot, "ModA.dll"), "mod-a-v1");
                File.WriteAllText(Path.Combine(hostRoot, "ModB.dll"), "mod-b-v1");
                File.WriteAllText(Path.Combine(hostRoot, "PersonalUI.dll"), "ui-host");

                File.WriteAllText(Path.Combine(guestRoot, "ModA.dll"), "mod-a-v1");
                File.WriteAllText(Path.Combine(guestRoot, "ModB.dll"), "mod-b-v1");
                File.WriteAllText(Path.Combine(guestRoot, "PersonalUI.dll"), "ui-guest");

                string[] excluded = { "com.personal.ui" };
                var hostPlugins = new[]
                {
                    new LoadedPlugin { Guid = "com.example.a", Name = "ModA", Version = "1.0.0", Location = Path.Combine(hostRoot, "ModA.dll") },
                    new LoadedPlugin { Guid = "com.example.b", Name = "ModB", Version = "1.2.0", Location = Path.Combine(hostRoot, "ModB.dll") },
                    new LoadedPlugin { Guid = "com.personal.ui", Name = "PersonalUI", Version = "1.0.0", Location = Path.Combine(hostRoot, "PersonalUI.dll") },
                };
                var guestPlugins = new[]
                {
                    new LoadedPlugin { Guid = "com.example.a", Name = "ModA", Version = "1.0.0", Location = Path.Combine(guestRoot, "ModA.dll") },
                    new LoadedPlugin { Guid = "com.example.b", Name = "ModB", Version = "1.2.0", Location = Path.Combine(guestRoot, "ModB.dll") },
                    new LoadedPlugin { Guid = "com.personal.ui", Name = "PersonalUI", Version = "2.0.0", Location = Path.Combine(guestRoot, "PersonalUI.dll") },
                };

                List<ModEntry> hostMods = ModCatalog.Build(hostRoot, hostPlugins, excluded, null);
                List<ModDiff> sameDiffs = ModCatalog.Compare(hostMods, guestRoot, guestPlugins);
                List<string> localOnly = ModCatalog.LocalOnly(hostMods, guestPlugins, excluded);
                assert(sameDiffs.Count == 2 && sameDiffs.All(d => d.Kind == ModDiffKind.Same) && localOnly.Count == 0,
                    "expected 2 Same entries and 0 local-only mods");
                assert(ModCatalog.AreModListsIdentical(true, null, sameDiffs, localOnly),
                    "matching non-excluded mods (plus excluded personal mod) must count as identical");

                List<ModDiff> missingDiffs = ModCatalog.Compare(hostMods, guestRoot, new[] { guestPlugins[0] });
                assert(!ModCatalog.AreModListsIdentical(true, null, missingDiffs, localOnly),
                    "missing host mod must fail identical check");

                File.WriteAllText(Path.Combine(guestRoot, "ModB.dll"), "mod-b-modified");
                List<ModDiff> changedDiffs = ModCatalog.Compare(hostMods, guestRoot, guestPlugins);
                assert(ModCatalog.AreModListsIdentical(true, null, changedDiffs, localOnly),
                    "rebuilt DLLs must not trigger an update");

                File.WriteAllText(Path.Combine(guestRoot, "ModB.dll"), "mod-b-v1");
                File.WriteAllText(Path.Combine(guestRoot, "GuestOnly.dll"), "guest-only");
                var withExtra = guestPlugins.Concat(new[]
                {
                    new LoadedPlugin { Guid = "com.guest.only", Name = "GuestOnly", Version = "1.0.0", Location = Path.Combine(guestRoot, "GuestOnly.dll") },
                }).ToArray();
                List<string> extraLocal = ModCatalog.LocalOnly(hostMods, withExtra, excluded);
                assert(extraLocal.Count == 1 && !ModCatalog.AreModListsIdentical(true, null, sameDiffs, extraLocal),
                    "non-excluded guest-only mod must fail identical check");
            }
            finally
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
        });

        test("Windicators InvSwitcher visual policy matches sold, held, inventory, hanging and wall-attach rules", () =>
        {
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(false, false, false, true, true, true, true) == false,
                "unsold shop item should keep InvSwitcher visual hidden");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(false, true, false, false, false, false, false) == true,
                "a shop item in a hand should show InvSwitcher visual");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, true, false, false, false, false, false) == true,
                "remote-held item should show InvSwitcher visual");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, false, true, true, true, true, true) == null,
                "the mod leaves the visual of a stored item as it was");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, false, false, true, false, false, true) == true,
                "locally hanging HangableItem should show InvSwitcher visual");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, false, false, false, true, false, true) == true,
                "client puppet of a remote-hung HangableItem (attached=true) should show InvSwitcher visual");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, false, false, false, true, true, false) == true,
                "wall-attached item should show InvSwitcher visual");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, false, false, false, true, false, false) == false,
                "non-wall, non-hangable attached item should not force InvSwitcher visual");
            assert(WindicatorsVisualPolicy.ShouldShowInvSwitcher(true, false, false, false, false, true, true) == false,
                "loose dropped item should fold InvSwitcher visual");

            assert(WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: true),
                "loose sold Windicators instrument should re-level when boat/ground support changes");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: true,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: true),
                "nailed Windicators instrument must keep its nailed orientation");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: false, attached: true, hadTrackedSupport: true, supportChanged: true),
                "attached/wall/hook/crate Windicators instrument must not unlock AutoLevel");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: true, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: true),
                "locally held instrument is already unlocked by AutoLevel itself");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: false, supportChanged: true),
                "first observation must record baseline support without unlocking");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: false),
                "unchanged support must not re-unlock AutoLevel");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: false, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: true),
                "unsold shop display instrument must not unlock AutoLevel");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: true, nailed: false,
                    inInventory: false, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: true),
                "remote-held instrument uses dedicated remote unlock branch");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: true, hanging: false, attached: false, hadTrackedSupport: true, supportChanged: true),
                "inventory instrument must not unlock AutoLevel");
            assert(!WindicatorsAutoLevelPolicy.ShouldRelevelOnSupportChange(
                    sold: true, localHeld: false, remoteHeld: false, nailed: false,
                    inInventory: false, hanging: true, attached: false, hadTrackedSupport: true, supportChanged: true),
                "hanging instrument must not unlock AutoLevel");
        });

        test("ISA_RainCollector: one machine collects in co-op, and a well refill is noticed", () =>
        {
            assert(RainCollectorPolicy.ShouldRunRainCollection(inCoop: false, ownsBottle: false, worldPaused: false),
                "single-player rain collection should run");
            assert(RainCollectorPolicy.ShouldRunRainCollection(inCoop: true, ownsBottle: true, worldPaused: false),
                "the bubble leader should collect");
            assert(!RainCollectorPolicy.ShouldRunRainCollection(inCoop: true, ownsBottle: true, worldPaused: true),
                "a paused world should not collect");
            assert(!RainCollectorPolicy.ShouldRunRainCollection(inCoop: true, ownsBottle: false, worldPaused: false),
                "another player should not collect");
            assert(!RainCollectorPolicy.DidBottleScalarChange(1f, 10f, 1f, 10f), "unchanged bottle flagged as changed");
            assert(RainCollectorPolicy.DidBottleScalarChange(1f, 10f, 1f, 20f), "well health refill not detected");
            assert(RainCollectorPolicy.DidBottleScalarChange(0f, 0f, 1f, 10f), "liquid type change not detected");
        });

        test("ISA_RainCollector: rain enters a shared bottle in steps, and none is lost", () =>
        {
            var water = new RainWater();
            float level = 1f, now = 100f;
            int steps = 0;
            void Rain(int frames, float perFrame = 0.0625f)
            {
                for (int i = 0; i < frames; i++, now += 0.125f)
                {
                    float before = level;
                    level = water.Step(1f, before, 1f, before + perFrame, 10f, now, out bool publish);
                    assert(publish == level > before, "a level changed without a report, or was reported unchanged");
                    if (publish) steps++;
                }
            }
            Rain(33);   // 4 seconds: steps at 0, 2 and 4
            assert(steps == 3 && level == 1f + 33 * 0.0625f, "steps=" + steps + " level=" + level);
            water.Hold(now + 6f);
            assert(water.Held(now + 5.9f) && !water.Held(now + 6f), "a pour must hold the rain until its answer or the timeout");
            now += 6f;
            float drizzle = level;
            Rain(51, 1f / 1024f);
            assert(level == drizzle, "less than one step of light rain was reported");
            Rain(1, 1f / 1024f);
            assert(level == drizzle + 52f / 1024f, "a full step of light rain did not go in: " + level);
            Rain(200);
            assert(level == 10f, "the bottle must fill to its capacity and no further: " + level);
            int full = steps;
            Rain(40);
            assert(steps == full, "a full bottle keeps reporting");

            level = water.Step(0f, 0f, 1f, 0.5f, 10f, now, out bool first);
            assert(level == 0.5f && !first, "the first drop into an empty bottle must stay as the mod made it");
            level = water.Step(1f, 5f, 1f, 5.25f, 10f, now, out _);
            level = water.Step(3f, 5f, 3f, 5f, 10f, now + 60f, out _);
            assert(level == 5f, "rain caught for the old contents went into a new drink");
        });

        test("Windicators initial loose restore reconciles both leader and observer visuals", () =>
        {
            using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.ItemSync");
            int VisualCalls(string method) => items.Methods.Single(m => m.Name == method).Body.Instructions.Count(i =>
                i.Operand is Mono.Cecil.MethodReference r && r.DeclaringType.FullName == "SailwindCoop.Sync.WindicatorsCompat" &&
                r.Name == "SyncVisual");
            assert(VisualCalls("FinishBootstrapMembershipVisual") == 2,
                "fresh loose restore must normalize visibility even without a hidden-visual restore");
            assert(VisualCalls("TryApplyNearbyShoreSnapshot") == 1,
                "leader-side cold shore hydration must normalize a new loose Windicators item too");
        });

        test("Windicators and ISA_RainCollector adapters are wired into Plugin, CoopBehaviour, and ItemSync", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            var resolver = new Mono.Cecil.DefaultAssemblyResolver();
            resolver.AddSearchDirectory(Path.Combine(ItemReliabilityTests.GameDirPath(), "BepInEx", "core"));
            resolver.AddSearchDirectory(Path.Combine(ItemReliabilityTests.GameDirPath(), "Sailwind_Data", "Managed"));
            using (var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(pluginPath,
                new Mono.Cecil.ReaderParameters { AssemblyResolver = resolver }))
            {
                bool Calls(Mono.Cecil.MethodDefinition m, string typeName, string methodName) =>
                    m != null && m.HasBody && m.Body.Instructions.Any(i =>
                        i.Operand is Mono.Cecil.MethodReference r &&
                        r.Name == methodName &&
                        (typeName == null || r.DeclaringType.FullName == typeName));

                var pluginType = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Plugin");
                var deps = new HashSet<string>(pluginType.CustomAttributes
                    .Where(a => a.AttributeType.Name == "BepInDependency" && a.ConstructorArguments.Count > 0)
                    .Select(a => a.ConstructorArguments[0].Value as string), StringComparer.Ordinal);
                assert(deps.Contains("com.nandbrew.Windicators"), "Plugin missing SoftDependency for Windicators");
                assert(deps.Contains("ISA_RainCollector"), "Plugin missing SoftDependency for ISA_RainCollector");

                var behaviour = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
                var allBehaviourMethods = behaviour.Methods.Concat(behaviour.NestedTypes.SelectMany(nt => nt.Methods)).ToList();
                assert(allBehaviourMethods.Any(m => Calls(m, "SailwindCoop.Sync.WindicatorsCompat", "ApplyPatches")),
                    "CoopBehaviour does not install WindicatorsCompat");
                assert(allBehaviourMethods.Any(m => Calls(m, "SailwindCoop.Sync.WindicatorsCompat", "Reset")),
                    "CoopBehaviour does not reset WindicatorsCompat");
                assert(allBehaviourMethods.Any(m => Calls(m, "SailwindCoop.Sync.RainCollectorCompat", "Init")),
                    "CoopBehaviour does not install RainCollectorCompat");
                assert(allBehaviourMethods.Any(m => Calls(m, "SailwindCoop.Sync.RainCollectorCompat", "Reset")),
                    "CoopBehaviour does not reset RainCollectorCompat");

                var items = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.ItemSync");
                var applyScalar = items.Methods.FirstOrDefault(m => m.Name == "ApplyScalarState");
                assert(Calls(applyScalar, null, "UpdateLookText") && Calls(applyScalar, null, "UpdateMass"),
                    "ItemSync.ApplyScalarState does not refresh ShipItemBottle look text and mass");
                foreach (string hookMethod in new[]
                {
                    "TryApplyItemState",
                    "EnterCrateContents",
                    "EnterRemoteHeldVisual",
                    "EnterFreeDynamic",
                    "EnterAttachedStatic",
                    "ReleaseRemoteActorItem"
                })
                {
                    var m = items.Methods.FirstOrDefault(x => x.Name == hookMethod);
                    assert(Calls(m, "SailwindCoop.Sync.WindicatorsCompat", "SyncVisual"),
                        "ItemSync." + hookMethod + " does not reconcile Windicators InvSwitcher visuals");
                }

                var windi = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.WindicatorsCompat");
                var windiPre = windi.Methods.FirstOrDefault(m => m.Name == "PreAutoLevelLateUpdate");
                var windiReset = windi.Methods.FirstOrDefault(m => m.Name == "Reset");
                assert(Calls(windiPre, "SailwindCoop.Sync.WindicatorsAutoLevelPolicy", "ShouldRelevelOnSupportChange") &&
                    Calls(windiPre, "SailwindCoop.Sync.WindicatorsCompat", "PruneDestroyedTrackers"),
                    "WindicatorsCompat.PreAutoLevelLateUpdate must re-level on support changes and prune destroyed trackers");
                assert(Calls(windiReset, null, "SetValue"),
                    "WindicatorsCompat.Reset must clear AutoLevel locking on live remote-held items");
                assert(Calls(items.Methods.FirstOrDefault(m => m.Name == "ProjectNativeWallTransition"),
                    "SailwindCoop.Sync.WindicatorsCompat", "SyncVisual"),
                    "ItemSync.ProjectNativeWallTransition must reconcile Windicators InvSwitcher visuals");

                var hhm = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.HooksHangMoreCompat");
                assert(Calls(hhm.Methods.FirstOrDefault(m => m.Name == "DetachLocally"), "SailwindCoop.Sync.HooksHangMoreCompat", "ClearStaleProxyAttached") &&
                    Calls(hhm.Methods.FirstOrDefault(m => m.Name == "PurgeStaleHolders"), "SailwindCoop.Sync.WindicatorsCompat", "SyncVisual"),
                    "HooksHangMoreCompat must clear stale proxy.attached before WindicatorsCompat.SyncVisual and sync purged holders");

                var cp = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.CustomPaintingsCompat");
                var cpInstall = cp.Methods.FirstOrDefault(m => m.Name == "Install");
                var cpReset = cp.Methods.FirstOrDefault(m => m.Name == "Reset");
                var cpClose = cp.Methods.FirstOrDefault(m => m.Name == "CloseModUiAndResetRandom");
                assert(cpInstall != null && cpInstall.Body.Instructions.Any(i => i.Operand as string == "ChooseRandom") &&
                    cpInstall.Body.Instructions.Any(i => i.Operand as string == "PrePickerBuild"),
                    "CustomPaintingsCompat.Install must guard PaintingPicture.ChooseRandom and clear stale PicturePicker state in Build");
                assert(Calls(cpReset, "SailwindCoop.Sync.CustomPaintingsCompat", "CloseModUiAndResetRandom") &&
                    Calls(cpClose, null, "StopAllCoroutines"),
                    "CustomPaintingsCompat.Reset must close PicturePicker without ReturnControl cursor lock and reset RandomPictures");

                var rain = plugin.MainModule.Types.FirstOrDefault(t => t.FullName == "SailwindCoop.Sync.RainCollectorCompat");
                var rainStep = rain.Methods.FirstOrDefault(m => m.Name == "PostBarrelRainCollection");
                assert(Calls(rainStep, "SailwindCoop.Sync.RainWater", "Step") &&
                    Calls(rainStep, "SailwindCoop.Sync.ItemSync", "NotifyItemStateChanged"),
                    "RainCollectorCompat does not report the caught rain in steps");
                var preRain = rain.Methods.FirstOrDefault(m => m.Name == "PreBarrelRainCollection");
                assert(Calls(preRain, "SailwindCoop.Sync.RainWater", "Held") && Calls(preRain, null, "BlocksPendingItem") &&
                    Calls(preRain, "SailwindCoop.Sync.ItemSync", "OwnsRainwater"),
                    "RainCollectorCompat lets rain into a bottle that is poured, drunk from or owned by another machine");
                assert(Calls(items.Methods.FirstOrDefault(m => m.Name == "TryPrepareNativeWater"),
                    "SailwindCoop.Sync.RainCollectorCompat", "HoldForPour"),
                    "a pour does not hold the rain in its source bottle");
                var postWell = rain.Methods.FirstOrDefault(m => m.Name == "PostWellClick");
                assert(postWell != null && postWell.Parameters.Any(p => p.Name == "__runOriginal") &&
                    Calls(postWell, "SailwindCoop.Sync.ItemSync", "NotifyItemStateChanged") &&
                    Calls(postWell, null, "get_WorldGameplayPaused"),
                    "RainCollectorCompat.PostWellClick must guard __runOriginal/pause and relay well refills to ItemSync");
                var initRain = rain.Methods.FirstOrDefault(m => m.Name == "Init");
                assert(Calls(initRain, null, "add_sceneLoaded"),
                    "RainCollectorCompat.Init does not subscribe to SceneManager.sceneLoaded for reconnect rebinding");
            }
        });
    }
}
