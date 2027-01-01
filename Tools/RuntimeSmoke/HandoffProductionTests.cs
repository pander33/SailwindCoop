using System;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static class HandoffProductionTests
{
    private static bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

    internal static System.Collections.IDictionary HangEntries { get; private set; }

    // HooksHangMore's holder, without the mod: a Unity behaviour with one public AttachedItem property.
    private static Type EmitHolder(Type behaviour, Type pickupable)
    {
        var type = AppDomain.CurrentDomain.DefineDynamicAssembly(new AssemblyName("FakeHooksHangMore"), AssemblyBuilderAccess.Run)
            .DefineDynamicModule("main").DefineType("Holder", System.Reflection.TypeAttributes.Public, behaviour);
        var occupant = type.DefineField("Occupant", pickupable, System.Reflection.FieldAttributes.Public);
        var getter = type.DefineMethod("get_AttachedItem", System.Reflection.MethodAttributes.Public, pickupable, Type.EmptyTypes);
        var il = getter.GetILGenerator();
        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_0);
        il.Emit(System.Reflection.Emit.OpCodes.Ldfld, occupant);
        il.Emit(System.Reflection.Emit.OpCodes.Ret);
        type.DefineProperty("AttachedItem", System.Reflection.PropertyAttributes.None, pickupable, null).SetGetMethod(getter);
        return type.CreateType();
    }

    internal static void Run(Action<string, Action> test, Action<bool, string> assert, string gamePath)
    {
        test("Dedicated deck freeze covers manifest and its mutating revision builder until ordered commit", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            var takeover = plugin.MainModule.Types.Single(t => t.Name == "VesselHandoverClient");
            var bubbles = plugin.MainModule.Types.Single(t => t.Name == "BubbleClientController");
            MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);
            int CallIndex(MethodDefinition m, string name) => m.Body.Instructions.ToList().FindIndex(i =>
                i.Operand is MethodReference call && call.Name == name);
            var spawn = Find(items, "BroadcastSpawn");
            var build = Find(items, "BuildStateInto");
            var prepare = Find(takeover, "ApplyTakeover");
            var tick = Find(takeover, "TickInWorld");
            assert(Calls(Find(items, "IsLeaderManifestReady"), "HandoverManifestHeld") &&
                Calls(Find(items, "SendManifest"), "HandoverManifestHeld") &&
                CallIndex(spawn, "DeckAuthorityHeld") >= 0 &&
                CallIndex(spawn, "DeckAuthorityHeld") < CallIndex(spawn, "BuildState"),
                "manifest could sample speculative deck pose on epoch 4 before the same-vessel snapshot");
            assert(CallIndex(build, "DeckAuthorityHeld") >= 0 &&
                CallIndex(build, "DeckAuthorityHeld") < CallIndex(build, "Settled"),
                "new leader with LastSemantic=null could increment the same revision before overlay");
            assert(Calls(Find(items, "HandoverDeckReady"), "ConfirmedHandoverRevision") &&
                Calls(Find(items, "ApplyHandoverDeckItems"), "ConfirmedHandoverRevision") &&
                !Calls(Find(items, "ApplyHandoverDeckItems"), "GetTrackedRevision"),
                "a speculative prior leader revision can still out-rank the server's handover");
            assert(CallIndex(tick, "get_UsesDeckFence") >= 0 && CallIndex(tick, "HandoverDeckReady") >= 0 &&
                CallIndex(tick, "HandoverDeckReady") < CallIndex(tick, "ApplyTakeover") &&
                Calls(prepare, "ApplyHandoverDeckItems") && !Calls(prepare, "NotifyHandoverPromoted") &&
                Calls(Find(takeover, "OnCommit"), "FinishDeckTakeover") &&
                Calls(Find(takeover, "FinishDeckTakeover"), "ReleaseHandoverDeckItems"),
                "negotiated authority released before late cargo is bound and a matching commit is received");
            assert(Find(bubbles, "OnBubbleAssign").Body.Instructions.Any(i => i.Operand is FieldReference field &&
                field.Name == "PendingHandoverBoatIndices") && Calls(Find(bubbles, "Tick"), "get_SupportsDeckHandoverFence"),
                "legacy timeout could release a negotiated pending vessel");
        });
        test("Dedicated failover accepts verified stationary attachments without loosening physics", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            var ready = Find("HandoverDeckReady");
            var bound = Find("MatchesBoundDeckAttachment");
            assert(Calls(ready, "CanApplyDeckPose") && Calls(ready, "RepeatsStationaryDeckRow") &&
                Calls(ready, "MatchesBoundDeckAttachment") && Calls(bound, "WallProxyAligned") &&
                Calls(bound, "GetBody") && Calls(bound, "get_parent") &&
                bound.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "attached"),
                "an attached native replica can deadlock handover, or an unverified one bypasses the fence");
            assert(Calls(Find("ApplyHandoverDeckItems"), "CanApplyDeckPose") &&
                !Calls(Find("ApplyHandoverDeckItems"), "MatchesBoundDeckAttachment") &&
                !Calls(bound, "SetPuppet") && !Calls(bound, "SetPositionAndRotation"),
                "stationary duplicate must never enter the moving-item overlay");
        });
        test("Brig restart accepts native joint rotation but keeps static wall tolerances and support checks", () =>
        {
            float error = (4.48f - 0.128f) - 4.35f;
            assert(DedicatedItemPolicy.DeckPositionMatches(error * error) &&
                !DedicatedItemPolicy.WallProxyAligned(error * error, 0.95f) &&
                DedicatedItemPolicy.WallProxyAligned(error * error, -1f) &&
                !DedicatedItemPolicy.DeckPositionMatches(0.04f * 0.04f) &&
                !DedicatedItemPolicy.DeckPositionMatches(float.NaN), "joint and fixed wall tolerances conflated");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            var bound = Find("MatchesBoundDeckAttachment");
            var cold = Find("ReconcileColdWakeupDeckItems");
            var dynamicGate = Find("CanEnterPendingDynamic");
            assert(Calls(cold, "get_parent") && Calls(cold, "HasVerifiedNativeLampHook") &&
                Calls(bound, "HasVerifiedNativeLampHook") && Calls(bound, "NativeHangPosition") &&
                Calls(bound, "MatchesDeckSupport") && Calls(bound, "DeckPositionMatches") &&
                Calls(bound, "VerifiedHook") && Calls(bound, "MatchesCookSlot") &&
                Calls(Find("MatchesCookSlot"), "GetCurrentCookTrigger") &&
                Calls(Find("MatchesDeckSupport"), "MatchesDeckReplica"),
                "inStove alone must never validate a lamp, stove slot or mod holder");
            assert(Calls(dynamicGate, "IsHanging") && Calls(dynamicGate, "VerifiedHook") && !Calls(dynamicGate, "IsAttached") &&
                Calls(dynamicGate, "IsHung") && Calls(dynamicGate, "InStove") &&
                Calls(Find("CanApplyDeckPose"), "CanEnterPendingDynamic") &&
                Calls(Find("ReleaseHandoverDeckItems"), "ShouldSkipPromotionPhysics"),
                "an attached item can enter loose capture, pose or velocity playback");
        });
        test("stove fuel changed in this session is proven by its authored state, not by the join-time ledger", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const ushort Boat = 10060;
                const uint Log = 7, Stove = 8;
                Type T(string name) => asm.GetType("SailwindCoop." + name, true);
                object New(Type type, params object[] fields)
                {
                    var o = Activator.CreateInstance(type, true);
                    for (int i = 0; i < fields.Length; i += 2)
                    {
                        var field = type.GetField((string)fields[i], Any);
                        field.SetValue(o, field.FieldType.IsEnum ? Enum.ToObject(field.FieldType, fields[i + 1]) : fields[i + 1]);
                    }
                    return o;
                }
                var details = T("Net.ItemDetails");
                object State(uint id, uint revision, object info, int frame = 1, ushort boat = Boat) => New(T("Net.ItemStateMsg"),
                    "InstanceId", (int)id, "PrefabIndex", 43, "Revision", revision, "Sold", true, "InventorySlot", -1,
                    "CargoPort", -1, "Frame", frame, "BoatIndex", boat, "Details", info);
                object Burning(int stove) => New(details, "HasFuel", true, "FuelInserted", true, "FuelStoveId", stove);
                object loose = New(details, "HasFuel", true), stoveInfo = New(details, "HasStove", true);
                object Row(uint id, uint revision) => New(T("Net.ItemManifestDto"), "ItemId", id, "PrefabIndex", 43, "ItemRevision", revision);
                var items = T("Sync.ItemSync");
                assert(Convert.ToInt32(Enum.Parse(T("Net.CoordFrame"), "Boat")) == 1, "fixture frame changed");
                string Read(object applied, object authored, object row, int stove) =>
                    items.GetMethod("ReadDeckEvidence", Any).Invoke(null, new[] { applied, authored, Boat, row, stove }).ToString();

                object log = Row(Log, 4), stoveRow = Row(Stove, 6);
                assert(Read(null, State(Log, 4, Burning((int)Stove)), log, (int)Stove) == "Confirmed",
                    "a log inserted by the leader itself has no applied state and blocked every later handover");
                assert(Read(State(Log, 2, loose), State(Log, 4, Burning((int)Stove)), log, (int)Stove) == "Confirmed",
                    "a state received before the leader's own insertion outranked the insertion");
                assert(Read(null, State(Stove, 6, stoveInfo, frame: 0, boat: 0), stoveRow, 0) == "Confirmed",
                    "a stove moved by the leader was not recognized from its semantic sample");
                assert(Read(State(Log, 4, Burning((int)Stove)), null, log, (int)Stove) == "Confirmed", "received binding lost");
                assert(Read(State(Log, 4, loose), State(Log, 4, Burning((int)Stove)), log, (int)Stove) == "Conflict" &&
                    Read(State(Log, 4, Burning(99)), null, log, (int)Stove) == "Conflict" &&
                    Read(State(Log, 4, Burning((int)Stove), boat: 10061), null, log, (int)Stove) == "Conflict",
                    "an authoritative state of the saved revision must still disprove another binding");
                assert(Read(null, null, log, (int)Stove) == "Unknown" &&
                    Read(null, State(Log, 3, Burning((int)Stove)), log, (int)Stove) == "Unknown" &&
                    Read(null, State(Log, 4, Burning(99)), log, (int)Stove) == "Unknown" &&
                    Read(null, State(Log, 4, loose), log, (int)Stove) == "Unknown",
                    "an old or different authored state must fall back to the socket check, not confirm the binding");

                var ledgerType = T("Sync.ClientItemLedger");
                object ledger = Activator.CreateInstance(ledgerType);
                void Accept(uint id, uint revision, ushort boat, uint parent) => assert((bool)ledgerType.GetMethod("TryAcceptSnapshot")
                    .Invoke(ledger, new object[] { id, revision, boat, parent, true, false }), "ledger fixture refused");
                bool Contradicts(object row) => (bool)items.GetMethod("LedgerContradictsDeck", Any).Invoke(null, new[] { ledger, Boat, row });
                assert(!Contradicts(log), "an item the ledger never saw blocked the handover");
                Accept(Log, 1, 0, 0);
                assert(!Contradicts(log), "the join-time ledger row blocked a newer saved placement");
                Accept(Log, 4, Boat, 0);
                assert(!Contradicts(log), "a matching ledger row was refused");
                Accept(Log, 4, 10061, 0);
                assert(Contradicts(log), "current ledger placement on another boat was ignored");
                Accept(Log, 4, Boat, 5);
                assert(Contradicts(log), "current ledger container was ignored");
                Accept(Stove, 2, Boat, 0);
                ledgerType.GetMethod("MarkTombstone").Invoke(ledger, new object[] { Stove, 2u });
                assert(Contradicts(stoveRow), "a removed stove was accepted");
            }));
        test("handover restores a passing log and an unjointed lamp before it checks the deck", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            int Index(MethodDefinition m, string name) => m.Body.Instructions.ToList().FindIndex(i =>
                i.Operand is MethodReference call && call.Name == name);
            var reconcile = Find("ReconcileHandoverDeck");
            var eject = Find("EjectMisplacedFuel");
            var release = Find("ReleaseFuelAt");
            var rehang = Find("RehangDeckLamps");
            int restore = Index(reconcile, "ReconcileColdWakeupDeckItems");
            int refresh = Index(reconcile, "RefreshItems");
            assert(refresh >= 0 && refresh < Index(reconcile, "PurgeStaleHolders"),
                "RefreshItems must run before pre-reconcile fuel/lamp checks so newly unpacked items are indexed");
            foreach (string early in new[] { "PurgeStaleHolders", "TryMatchDeckFuel", "EjectMisplacedFuel", "ClearUnbackedNativeLampClaim", "HasStaleLampHangFlags" })
                assert(Index(reconcile, early) >= 0 && Index(reconcile, early) < restore, early + " must run before the saved poses are restored");
            assert(Index(reconcile, "RehangDeckLamps") > restore && Calls(rehang, "TryReplayVanillaLampSocket") &&
                items.NestedTypes.SelectMany(n => n.Methods).Any(m => m.Name.Contains("<RehangDeckLamps>") && Calls(m, "RepeatsStationaryDeckRow")) &&
                Calls(Find("FindSavedLampHook"), "MatchesDeckSupport") && Calls(Find("FindSavedLampHook"), "GetComponent"),
                "a lamp may only return to a free verified hook at its saved position");
            assert(Index(eject, "MatchesFuelSocket") >= 0 && Index(eject, "MatchesFuelSocket") < Index(eject, "ReleaseFuelAt") &&
                Calls(release, "Begin") && Calls(release, "MoveProxyToItem") &&
                release.Body.Instructions.Any(i => Equals(i.Operand, "enteredTrigger")) &&
                Calls(Find("HandoverDeckReady"), "EjectMisplacedFuel") && Calls(Find("HandoverDeckReady"), "PurgeStaleHolders"),
                "a log could be ejected from its saved socket, mutate outside baseline context, or slip back into the stove");
        });
        test("a lamp or pot the game seated elsewhere by itself is released before the deck check", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
                int Index(MethodDefinition m, string name) => m.Body.Instructions.ToList().FindIndex(i =>
                    i.Operand is MethodReference call && call.Name == name);
                var release = Find("ReleaseMisplacedAttachment");
                var reconcile = Find("ReconcileHandoverDeck");
                var ready = Find("HandoverDeckReady");
                assert(Index(reconcile, "ReleaseMisplacedAttachment") > Index(reconcile, "ReconcileColdWakeupDeckItems") &&
                    Index(reconcile, "ReleaseMisplacedAttachment") < Index(reconcile, "RehangDeckLamps"),
                    "a lamp on a wrong hook must be taken off after its hook is in place and before the saved hook takes it");
                assert(Index(ready, "ReleaseMisplacedAttachment") >= 0 &&
                    Index(ready, "ReleaseMisplacedAttachment") < Index(ready, "MatchesBoundDeckAttachment"),
                    "a pot that touches a cook slot during the wait blocks the handover for good");
                assert(Index(release, "SavedPlacementHolds") >= 0 &&
                    Index(release, "SavedPlacementHolds") < Index(release, "DisconnectHangable") &&
                    Index(release, "GetCurrentCookTrigger") < Index(release, "ClearCookBinding") &&
                    Calls(release, "Begin") && Calls(release, "MoveProxyToItem") && Calls(release, "BlocksNativeLampLegacyItem"),
                    "a correctly seated item could be taken off, or a removed one stays at the wrong place");
            }
            Program.WithRuntimeAssembly(asm =>
            {
                const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var poseType = asm.GetType("SailwindCoop.Net.DeckItemPoseDto", true);
                var rowType = asm.GetType("SailwindCoop.Net.ItemManifestDto", true);
                var vector = rowType.GetField("LocalPos").FieldType;
                object At(float x) => Activator.CreateInstance(vector, x, 1f, 0f);
                object Dto(Type type, object pos, uint revision)
                {
                    var o = Activator.CreateInstance(type, true);
                    type.GetField("ItemId").SetValue(o, 7u);
                    type.GetField("PrefabIndex").SetValue(o, 43);
                    type.GetField("ItemRevision").SetValue(o, revision);
                    type.GetField("LocalPos").SetValue(o, pos);
                    return o;
                }
                var row = Dto(rowType, At(2f), 4);
                bool Holds(object pose, float heldAt) => (bool)asm.GetType("SailwindCoop.Sync.ItemSync", true)
                    .GetMethod("SavedPlacementHolds", Any).Invoke(null, new[] { pose, row, At(heldAt) });
                assert(Holds(Dto(poseType, At(2f), 4), 2.01f), "a lamp on its saved hook was taken off");
                assert(!Holds(Dto(poseType, At(2f), 4), 2.3f), "a lamp on the neighbouring hook was kept there");
                assert(!Holds(Dto(poseType, At(3f), 4), 2f), "the previous simulator has the item loose, but the stale seat was kept");
            });
        });
        test("a log inserted during the wait is ejected even when the previous simulator reported it moving", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var ready = plugin.MainModule.Types.Single(t => t.Name == "ItemSync").Methods.Single(m => m.Name == "HandoverDeckReady");
            var code = ready.Body.Instructions.ToList();
            int Conflict(int from) => code.FindIndex(from, i => Equals(i.Operand, "non-loose item conflicts with overlay"));
            int eject = code.FindIndex(i => i.Operand is MethodReference call && call.Name == "EjectMisplacedFuel");
            int repeats = code.FindLastIndex(i => i.Operand is MethodReference call && call.Name == "RepeatsStationaryDeckRow");
            assert(repeats >= 0 && Conflict(0) >= 0 && Conflict(0) < repeats && repeats < eject && Conflict(repeats) > eject,
                "a moving pose rejected the whole deck before the log could be taken out of the stove");
        });
        test("HooksHangMore entries of destroyed or reused hooks release their items before a handover", () =>
            Program.WithRuntimeAssembly(asm =>
            {
                const BindingFlags Any = BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var compat = asm.GetType("SailwindCoop.Sync.HooksHangMoreCompat", true);
                var purge = compat.GetMethod("PurgeStaleHolders", Any);
                var shipItem = asm.GetType("SailwindCoop.Sync.ItemSync", true).GetMethod("CanEnterPendingDynamic", Any).GetParameters()[0].ParameterType;
                var proxyField = shipItem.GetField("itemRigidbodyC", Any);
                var pickupable = compat.GetMethod("IsAttached", Any).GetParameters()[0].ParameterType;
                var behaviour = pickupable;
                while (behaviour.Name != "MonoBehaviour") behaviour = behaviour.BaseType;
                var unityObject = behaviour;
                while (unityObject.BaseType != typeof(object)) unityObject = unityObject.BaseType;
                var native = unityObject.GetField("m_CachedPtr", Any);
                // An uninitialized Unity object compares equal to null exactly like a destroyed one.
                object Fake(Type type, bool alive = true)
                {
                    var o = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
                    if (alive) native.SetValue(o, new IntPtr(1));
                    return o;
                }
                var holderType = EmitHolder(behaviour, pickupable);
                object Item(out object proxy)
                {
                    var item = Fake(shipItem);
                    proxyField.SetValue(item, proxy = Fake(proxyField.FieldType));
                    proxyField.FieldType.GetField("attached", Any).SetValue(proxy, true);
                    return item;
                }
                bool Attached(object proxy) => (bool)proxyField.FieldType.GetField("attached", Any).GetValue(proxy);
                object Holder(object occupant, bool alive = true)
                {
                    var holder = Fake(holderType, alive);
                    holderType.GetField("Occupant").SetValue(holder, occupant);
                    return holder;
                }
                var logger = asm.GetType("SailwindCoop.Plugin", true).GetProperty("Logger", Any | BindingFlags.DeclaredOnly);
                logger.SetValue(null, Activator.CreateInstance(logger.PropertyType, new BepInEx.Logging.ManualLogSource("handover test"), true));
                var entries = (System.Collections.IDictionary)Activator.CreateInstance(
                    typeof(System.Collections.Generic.Dictionary<,>).MakeGenericType(pickupable, holderType));
                HangEntries = entries;
                compat.GetField("_attachedItems", Any).SetValue(null, typeof(HandoffProductionTests).GetProperty(nameof(HangEntries), Any));
                compat.GetField("_attachedItem", Any).SetValue(null, holderType.GetProperty("AttachedItem"));
                compat.GetField("_syncEnabled", Any).SetValue(null, true);

                var hung = Item(out var hungProxy); entries.Add(hung, Holder(hung));
                var orphan = Item(out var orphanProxy); entries.Add(orphan, Holder(orphan, alive: false));
                var replaced = Item(out var replacedProxy); entries.Add(replaced, Holder(hung));
                var nailed = Item(out var nailedProxy); entries.Add(nailed, Holder(nailed, alive: false));
                shipItem.GetField("nailed", Any).SetValue(nailed, true);
                var destroyedItem = Fake(shipItem, alive: false); entries.Add(destroyedItem, Holder(destroyedItem, alive: true));
                purge.Invoke(null, null);
                assert(entries.Count == 1 && entries.Contains(hung) && Attached(hungProxy), "a real hook lost its item");
                assert(!entries.Contains(destroyedItem), "a destroyed item stayed in HooksHangMore's holder map");
                assert(!Attached(orphanProxy) && !Attached(replacedProxy),
                    "an item stays frozen in the air, and blocks the handover, after its hook is gone");
                assert(Attached(nailedProxy), "purging a hook entry loosened a nailed item");
            }));
        test("cold stove fuel distinguishes a moving loose Final from a log seated in its old saved socket", () => HandoffFuelOverlayTests.Run(assert));
        test("cold stove fuel requires matching bootstrap roots and a frozen native child before and after reconcile", () =>
        {
            var ledger = new ClientItemLedger();
            bool Matches(uint id) => DedicatedItemPolicy.ColdDeckBaseline(ledger, 10060, id, 4);
            ledger.TryAcceptSnapshot(1, 4, 10060, 0, true);
            ledger.TryAcceptSnapshot(2, 4, 10060, 0, true);
            assert(Matches(1) && Matches(2) && !Matches(3), "missing cold baseline accepted or valid pair lost");
            ledger.TryAcceptSnapshot(2, 4, 10061, 0, true);
            assert(!Matches(2), "stove on another boat accepted");
            ledger.TryAcceptSnapshot(2, 4, 10060, 1, true);
            assert(!Matches(2), "contained stove accepted");
            ledger.TryAcceptSnapshot(2, 4, 10060, 0, false);
            assert(!Matches(2), "peer snapshot treated as cold baseline");
            ledger.TryAcceptSnapshot(2, 5, 10060, 0, true);
            ledger.MarkTombstone(1, 4);
            assert(!Matches(2) && !Matches(1), "changed or tombstoned endpoint accepted");
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
            MethodDefinition Find(string name) => items.Methods.Single(m => m.Name == name);
            var fuel = Find("TryMatchDeckFuel");
            assert(Calls(fuel, "TryGetBoundFuelStove") && Calls(fuel, "get_activeSelf") &&
                Calls(fuel, "ReadDeckEvidence") && Calls(fuel, "MatchesFuelSocket") && Calls(fuel, "MatchesDeckReplica") &&
                Calls(fuel, "LedgerContradictsDeck") && Calls(fuel, "MatchesDeckSupport") &&
                Calls(Find("ReconcileHandoverDeck"), "TryMatchDeckFuel") &&
                Calls(Find("HandoverDeckReady"), "TryMatchDeckFuel") &&
                Calls(Find("HandoverDeckReady"), "MatchesCapturedFuel") &&
                Calls(Find("MatchesCapturedFuel"), "TryMatchDeckFuel"),
                "cold or late insertion bypasses binding proof, or a stale proof survives takeover");
        });
        test("handover warning names the blocked item once, then each new blocker up to a cap", () =>
            Program.WithRuntimeAssembly(assembly =>
            {
                const System.Reflection.BindingFlags Hidden = System.Reflection.BindingFlags.NonPublic;
                var type = assembly.GetType("SailwindCoop.Sync.VesselHandoverClient", true);
                var pending = type.GetNestedType("PendingTakeover", Hidden);
                var report = type.GetMethod("ReportWait", Hidden | System.Reflection.BindingFlags.Static);
                var blocked = assembly.GetType("SailwindCoop.Sync.ItemSync", true)
                    .GetMethod("DeckBlocked", Hidden | System.Reflection.BindingFlags.Static);
                object[] failure = { null, "lamp joint", 1243940405u };
                assert(!(bool)blocked.Invoke(null, failure) && (string)failure[0] == "item #1243940405 lamp joint",
                    "lost deck blocker id or reason");
                var item = Activator.CreateInstance(pending, true);
                var snapshot = pending.GetField("Snapshot");
                snapshot.SetValue(item, Activator.CreateInstance(snapshot.FieldType));
                int Reports(string reason)
                {
                    report.Invoke(null, new[] { item, reason });
                    return (int)pending.GetField("WaitReports").GetValue(item);
                }
                assert(Reports("hull missing") == 0, "reported during grace");
                pending.GetField("WaitElapsed").SetValue(item, 3f);
                assert(Reports("hull missing") == 1 && Reports("hull missing") == 1, "the same blocker must be reported once");
                assert(Reports("deck-ready " + failure[0]) == 2 &&
                    (string)pending.GetField("ReportedWait").GetValue(item) == "deck-ready item #1243940405 lamp joint",
                    "the deck item that blocks after the hull was ready stays unnamed");
                for (int i = 0; i < 20; i++) Reports("reason " + i % 2);
                assert(Reports("another reason") == 4, "alternating blockers flood the log");
            }));
        test("Bubble producer negotiation gates live adapter suppression and guest loot", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            MethodDefinition Find(string type, string name) =>
                plugin.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name);
            var resolver = Find("DedicatedClientSession", "ResolveLiveRuntimeFeatureFlags");
            foreach (string adapter in new[] { "SeaLifeCompat", "BetterNpcBoatsCompat", "RandomEncountersCompat" })
                assert(resolver.Body.Instructions.Any(i => i.Operand is MethodReference call && call.DeclaringType.Name == adapter &&
                    (call.Name == "get_Enabled" || call.Name == "get_SyncEnabled")), adapter + " advertised by GUID alone");
            var remote = Find("SessionGateway", "HasRemoteModFeature");
            assert(Calls(remote, "FilterRemoteFeatures") && Calls(remote, "get_ProducerFeatures") &&
                Calls(remote, "get_EffectiveModFeatures") && Calls(Find("SeaLifeCompat", "get_IsGuest"), "HasRemoteModFeature") &&
                Calls(Find("BetterNpcBoatsCompat", "get_ClientActive"), "HasRemoteModFeature") &&
                Calls(Find("RandomEncountersCompat", "get_ClientActive"), "HasRemoteModFeature"),
                "native suppression is disconnected from the host or assignment's adapter mask");
            assert(Calls(Find("RandomEncountersCompat", "PreClientSkip"), "get_ClientInSession") &&
                Calls(Find("RandomEncountersCompat", "PreClientLoadEncounter"), "get_ClientInSession") &&
                Calls(Find("RandomEncountersCompat", "PreFlotsamSpawnItem"), "get_ClientInSession"),
                "followers can start mutable native encounters, import guest data or mint loot");
        });
        test("Sea Life follows route changes and only the producer retires RE whales by distance", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var coop = plugin.MainModule.Types.Single(t => t.Name == "CoopBehaviour");
            var route = coop.Methods.Single(m => m.HasBody && Calls(m, "RequestEncounterCensus"));
            assert(Calls(route, "OnRouteChanged") && Calls(route, "get_IsBubbleLeader") &&
                Calls(route, "OnDedicatedAuthorityRouteChanged"), "a follower can switch wildlife streams without a role change");
            var re = plugin.MainModule.Types.Single(t => t.Name == "RandomEncountersCompat");
            var patch = re.Methods.Single(m => m.Name == "ApplyPatches");
            assert(patch.Body.Instructions.Any(i => i.Operand is string name && name == "PreCheckWhaleDistance") &&
                Calls(re.Methods.Single(m => m.Name == "PreCheckWhaleDistance"), "get_ClientActive"),
                "local observer distance can retire a replicated whale before its producer does");
            var census = re.Methods.Single(m => m.Name == "RequestEncounterCensus").Body.Instructions
                .Select(i => (i.Operand as FieldReference)?.Name).ToList();
            assert(census.Contains("_whaleCensusPending") && census.Contains("_sendFullEffects"),
                "a leader that keeps its role under another bubble ID leaves its crew without its fog and storm");
        });
        test("Dedicated vanilla NPC source change releases the old puppets before accepting the next producer", () =>
        {
            using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var npc = plugin.MainModule.Types.Single(t => t.Name == "NpcBoatSync");
            var assign = plugin.MainModule.Types.Single(t => t.Name == "BubblesDedicatedModule");
            var dispatch = assign.Methods.Single(m => m.HasBody && Calls(m, "OnDedicatedProducerChanged"));
            assert(Calls(dispatch, "ProducerChanged") &&
                Calls(npc.Methods.Single(m => m.Name == "OnDedicatedProducerChanged"), "ReleaseSlavedBoats"),
                "legacy nonproducer would leave the last modern writer's native NPCs frozen");
        });
        test("instrument handoff restores the full snapshot before discarding it and before native simulation", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            using (var game = AssemblyDefinition.ReadAssembly(gamePath))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                var restore = items.Methods.Single(m => m.Name == "RestoreInstrument");
                var calls = restore.Body.Instructions.Where(i => i.Operand is MethodReference).Select(i => ((MethodReference)i.Operand).Name).ToList();
                assert(calls.IndexOf("ApplyInstrumentFields") >= 0 && calls.IndexOf("ResumeFishSimulation") > calls.IndexOf("ApplyInstrumentFields") &&
                    calls.IndexOf("ClearInstrumentSamples") > calls.IndexOf("ResumeFishSimulation"), "handoff clears the only full fish snapshot before applying it");
                var resume = items.Methods.Single(m => m.Name == "ResumeFishSimulation");
                string[] fields = { "fishTimer", "pullForce", "snapTimer", "lastLineLength" };
                var fish = game.MainModule.Types.Single(t => t.Name == "FishingRodFish");
                foreach (string field in fields)
                    assert(fish.Fields.Any(f => f.Name == field) && resume.Body.Instructions.Any(i => Equals(i.Operand, field)), "missing native handoff field " + field);
                var patches = plugin.MainModule.Types.Single(t => t.Name == "InstrumentPosePatches");
                assert(Calls(patches.Methods.Single(m => m.Name == "PreFish"), "SuppressInstrumentSimulation") &&
                    Calls(patches.Methods.Single(m => m.Name == "PreSimulation"), "SuppressInstrumentSimulation"), "native simulation bypasses authority handoff");
                assert(Calls(items.Methods.Single(m => m.Name == "SuppressInstrumentSimulation"), "RestoreInstrument"), "authority check does not finish restoring the child");
            }
        });
        test("historical held poses have separate ingress and relay without weakening action gates", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                assert(Calls(items.Methods.Single(m => m.Name == "OnItemRequest"), "ApplyAcceptedItemRequest") &&
                    Calls(items.Methods.Single(m => m.Name == "ApplyAcceptedItemRequest"), "ReceiveHistoricalHeldPose"),
                    "host loses history before it can reach third player");
                var historical = items.Methods.Single(m => m.Name == "ReceiveHistoricalHeldPose");
                var localInsert = historical.Body.Instructions.Single(i => i.Operand is MethodReference call &&
                    call.DeclaringType.Name == "SupportPoseBuffer" && call.Name == "Push");
                assert(localInsert.Next.OpCode.Code == Mono.Cecil.Cil.Code.Pop,
                    "relay is still conditional on the host's local playback accepting the sample");
                assert(historical.Body.Instructions.Any(i => i.Operand is MethodReference send &&
                    send.DeclaringType.Name == "SessionGateway" && send.Name == "Send") && !historical.Body.Instructions.Any(i =>
                    i.Operand is FieldReference f && f.Name == "HeldSample" && i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld), "relay replaced the newest source pose");
                assert(Calls(items.Methods.Single(m => m.Name == "TryApplyItemState"), "SameHeldAttachment"), "client history bypasses lifecycle identity");
                var players = plugin.MainModule.Types.Single(t => t.Name == "PlayerSync");
                assert(Calls(players.Methods.Single(m => m.Name == "OnPlayerState"), "TryBufferRemotePose") &&
                    Calls(players.Methods.Single(m => m.Name == "TryBufferRemotePose"), "get_Restarted"),
                    "avatar did not discard stale segments when its source history restarted");
                var support = plugin.MainModule.Types.Single(t => t.Name == "SupportPoseBuffer");
                assert(Calls(support.Methods.Single(m => m.Name == "Push"), "get_Restarted"),
                    "held poses did not discard stale segments when their source history restarted");
                assert(Calls(players.Methods.Single(m => m.Name == "InsertReorderedPose"), "EndOfRun"),
                    "avatar does not rebuild support groups from ordered source samples");
                var anchor = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync");
                var mooring = plugin.MainModule.Types.Single(t => t.Name == "MooringSync").NestedTypes.Single(t => t.Name == "Carry");
                assert(anchor.Fields.Single(f => f.Name == "_slave").FieldType.Name == "SupportPoseBuffer" &&
                    mooring.Fields.Single(f => f.Name == "Pose").FieldType.Name == "SupportPoseBuffer", "specialized carry still clears a single-frame buffer");
            }
        });
        test("real item and anchor receiver paths respect native storage and reject competing hands", () =>
        {
            string pluginPath = ItemReliabilityTests.PluginPath();
            using (var plugin = AssemblyDefinition.ReadAssembly(pluginPath))
            {
                var items = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
                var apply = items.Methods.Single(m => m.Name == "TryApplyItemState");
                var calls = apply.Body.Instructions.Where(i => i.Operand is MethodReference)
                    .Select(i => ((MethodReference)i.Operand).Name).ToList();
                assert(calls.IndexOf("TryApplyCargoMembership") >= 0 &&
                    calls.IndexOf("TryApplyCargoMembership") < calls.IndexOf("Apply") &&
                    calls.IndexOf("TryApplyCrateMembership") >= 0 &&
                    calls.IndexOf("TryApplyCrateMembership") < calls.IndexOf("Apply"),
                    "container exits must happen before new native stove and container placement");
                assert(Calls(apply, "ApplyNativeContainerReplica") &&
                    Calls(items.Methods.Single(m => m.Name == "ApplyRemote"), "PreserveNativeContainerPose"),
                    "stored items can still be driven by the generic replica loop");
                var container = items.Methods.Single(m => m.Name == "ApplyNativeContainerReplica");
                assert(Calls(container, "RestoreHiddenVisualsOnly") && Calls(container, "SetRootCollider") &&
                    Calls(container, "ToggleCollider") && Calls(container, "ClearHeldPose"),
                    "container transition does not suspend loose visuals and pose");
                var anchor = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync");
                var receive = anchor.Methods.Single(m => m.Name == "OnAnchorState");
                var cancel = anchor.Methods.Single(m => m.Name == "CancelDeniedPickup");
                assert(Calls(anchor.Methods.Single(m => m.Name == "OnAnchorRequest"), "MayChangeHolder") &&
                    Calls(receive, "IsPickupDenied") && Calls(receive, "CancelDeniedPickup") &&
                    Calls(cancel, "GetHeldItem") && Calls(cancel, "Begin") && Calls(cancel, "DropItem"),
                    "authoritative denial can still leave a ghost hand or echo a drop");
            }
        });
        test("Installed GoPointer sends an empty-hand loose-crate deposit through the native cart call", () =>
        {
            using (var vanilla = AssemblyDefinition.ReadAssembly(gamePath))
            {
                var late = vanilla.MainModule.GetType("GoPointer").Methods.Single(m => m.Name == "LateUpdate").Body.Instructions;
                int insert = late.ToList().FindIndex(i => i.Operand is MethodReference mr &&
                    mr.DeclaringType.Name == "CargoCarrier" && mr.Name == "InsertItem");
                assert(insert >= 40, "native GoPointer cart insert disappeared");
                var cartPath = late.Skip(insert - 37).Take(38).ToList();
                assert(cartPath.Any(i => i.Operand is FieldReference field && field.Name == "pointedAtButton") &&
                    cartPath.Any(i => i.Operand is FieldReference field && field.Name == "loadingCargoMode") &&
                    late.Take(insert).Where(i => i.Operand is MethodReference mr && mr.Name == "AltButtonDown").Last().Next
                        .Next.Next.Operand is FieldReference f && f.Name == "heldItem",
                    "native deposit no longer targets a loose pointed-at crate while hands are empty");
            }
        });
        test("Dedicated anchor carrier reclaims once after authority handoff; denial and timeout remain fenced", () =>
        {
            var clock = AnchorStateGate.Clock;
            long now = 100;
            AnchorStateGate.Clock = () => now;
            try
            {
                const uint carrier = 3, promoted = 2;
                var gate = new AnchorStateGate();
                gate.ObserveHolder(carrier, carrier);
                assert(!gate.NeedsPickup(true, true), "old host confirmed this hand");
                gate = new AnchorStateGate(); // ResetClientResync on leader change
                assert(!gate.NeedsPickup(true, false), "cannot send before route assignment");
                assert(gate.NeedsPickup(true, true), "first follower tick must send a reliable pickup");
                gate.Begin(71);
                assert(!gate.NeedsPickup(true, true) && !gate.Receive(1, 0, 0, carrier), "cannot repeat or consume an unsolicited pose");
                now += AnchorStateGate.PendingTimeoutMs;
                assert(gate.NeedsPickup(true, true), "recover a request lost before commit");
                gate.Begin(72);
                assert(!gate.Receive(2, carrier, 71, carrier), "old acknowledgement unblocked the retry");
                assert(AnchorStateGate.MayChangeHolder(carrier, 0) && gate.Receive(3, carrier, 72, carrier), "new authority cannot confirm");
                gate.ObserveHolder(carrier, carrier);
                assert(!gate.NeedsPickup(true, true), "confirmed hand must use poses only");
                assert(gate.Receive(4, 0, 0, carrier), "lost authoritative holder snapshot");
                gate.ObserveHolder(carrier, 0);
                assert(gate.NeedsPickup(true, true), "late promotion reset requires re-assertion");
                gate.Begin(73);
                assert(!AnchorStateGate.MayChangeHolder(carrier, promoted) && gate.IsPickupDenied(carrier, 73, carrier, promoted) &&
                    gate.Receive(5, carrier, 73, carrier), "promoted leader's own hand was overridden");
                assert(!gate.NeedsPickup(false, true), "denied hand cannot reattach");
            }
            finally { AnchorStateGate.Clock = clock; }
        });

        test("AnchorStateGate pending request expires after timeout so host updates resume", () =>
        {
            var prevClock = AnchorStateGate.Clock;
            long now = 1000;
            AnchorStateGate.Clock = () => now;
            try
            {
                var gate = new AnchorStateGate();
                gate.Begin(7);
                assert(gate.HasPending, "pending request should be active immediately");
                assert(!gate.Receive(1, requester: 0, request: 0, localPlayer: 2), "unrelated snapshot blocked before timeout");
                now += AnchorStateGate.PendingTimeoutMs - 1;
                assert(gate.HasPending, "pending request should stay active right before timeout");
                assert(!gate.Receive(2, requester: 0, request: 0, localPlayer: 2), "unrelated snapshot still blocked before timeout");
                now += 1;
                assert(!gate.HasPending, "pending request should expire at timeout");
                assert(gate.Receive(2, requester: 0, request: 0, localPlayer: 2), "host snapshot accepted after timeout");
                assert(!gate.Receive(2, requester: 0, request: 0, localPlayer: 2), "duplicate revision still rejected");

                gate.Begin(8);
                assert(gate.Receive(3, requester: 2, request: 8, localPlayer: 2), "matching ack clears pending immediately");
                assert(!gate.HasPending, "pending cleared by ack");
            }
            finally { AnchorStateGate.Clock = prevClock; }
        });
        test("PendingMooringState pending request expires after timeout so host state applies", () =>
        {
            var prevClock = PendingMooringState<string>.Clock;
            long now = 2000;
            PendingMooringState<string>.Clock = () => now;
            try
            {
                var pending = new PendingMooringState<string>();
                pending.BeginRequest(11);
                assert(pending.HasPending, "pending mooring request should be active");
                assert(!pending.Receive(0, 0, localPlayer: 2, state: "stale"), "host state blocked before timeout");
                assert(!pending.Receive(2, 11, localPlayer: 2, state: "wait", waitingTarget: true), "waitingTarget does not clear pending");
                now += PendingMooringState<string>.PendingTimeoutMs - 1;
                assert(pending.HasPending, "still pending before timeout");
                now += 1;
                assert(!pending.HasPending, "expired at timeout");
                assert(pending.Receive(0, 0, localPlayer: 2, state: "host"), "host state accepted after timeout");
                string applied = null;
                pending.TryApply(false, s => { applied = s; return true; });
                assert(applied == "host", "host state applied after timeout");

                pending.BeginRequest(12);
                assert(pending.Receive(2, 12, localPlayer: 2, state: "acked"), "matching ack accepted before timeout");
                assert(!pending.HasPending, "matching ack cleared pending");
            }
            finally { PendingMooringState<string>.Clock = prevClock; }
        });
    }
}
