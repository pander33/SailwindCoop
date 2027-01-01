using System;
using System.Collections;
using System.IO;
using System.Reflection;
using B = SailwindCoop.ModBridge.CoopModBridge;

internal static partial class ScopeBridgeSmoke
{
    private static void Check(bool ok, string description)
    {
        if (!ok) throw new InvalidOperationException(description);
        Console.WriteLine("PASS: " + description);
    }

    private static int Main(string[] args)
    {
        if (args.Length != 3) throw new ArgumentException("expected: missing|previous|scope-only|before-game-hours|before-ordered-clock|before-item-view|before-confirmed-view|before-discovery|current pluginPath-or-- gameDir");
        string[] dirs = { args[1] == "-" ? "" : Path.GetDirectoryName(Path.GetFullPath(args[1])),
            Path.Combine(args[2], "Sailwind_Data", "Managed"), Path.Combine(args[2], "BepInEx", "core") };
        AppDomain.CurrentDomain.AssemblyResolve += (s, request) => {
            foreach (string dir in dirs)
            {
                if (dir.Length == 0) continue;
                string path = Path.Combine(dir, new AssemblyName(request.Name).Name + ".dll");
                if (File.Exists(path)) return Assembly.LoadFrom(path);
            }
            return null;
        };
        Assembly plugin = args[1] == "-" ? null : Assembly.LoadFrom(Path.GetFullPath(args[1]));
        return Run(args[0], plugin);
    }

    private const string Id = "examples.tests.scopepreview";

    private static int Run(string mode, Assembly plugin)
    {
#if LEGACY_CONSUMER
        var old = new B(Id, "Old compiled caller", "1.0.0");
        Check(old.ModId != 0 && B.HasBridgeV4 && B.RequiredBridgeApiVersion == 1, "unmodified historical ABI4 source binds and registers");
        Check(old.GetSessionCapabilities().SchemaVersion == 1, "old compiled caller obtains registered schema");
#else
        if (mode == "saved-action-target")
        {
            Guid vessel = Guid.NewGuid(), replacement = Guid.NewGuid();
            string oldTerms = "swap|1|2|3|10000|1|2|3";
            string terms = oldTerms + "|" + vessel.ToString("N");
            Check(OpenWorldSample.SavedWorldActions.CanOfferSavedTerms(terms, slot => slot == 10000 ? vessel : Guid.Empty),
                "saved exchange permits original vessel at original slot");
            Check(!OpenWorldSample.SavedWorldActions.CanOfferSavedTerms(terms, slot => replacement),
                "saved exchange cannot target replacement vessel in same slot");
            Check(!OpenWorldSample.SavedWorldActions.CanOfferSavedTerms(terms, slot => Guid.Empty),
                "saved exchange cannot target missing vessel");
            Check(!OpenWorldSample.SavedWorldActions.CanOfferSavedTerms(oldTerms, slot => vessel),
                "legacy boat-slot note is query-only, with no identity proof");
            Check(OpenWorldSample.SavedWorldActions.CanOfferSavedTerms("swap|1|2|3|shore|1|2|3", slot => Guid.Empty),
                "legacy shore exchange still retries without a vessel");
            Check(OpenWorldSample.SavedWorldActions.CanOfferSavedTerms("buy|2|3|owner|scene", slot => Guid.Empty),
                "house purchase retry is independent of vessel identity");
            return 0;
        }
        if (mode == "before-discovery")
        {
            var client = new B(Id, "Discovery fallback", "1.0.0");
            Check(!B.HasVesselBodyEvents && client.WatchVesselBodies((s, v, p, c, t) => {}) == null,
                "older runtime provides no body callbacks and still registers normally");
            Guid player;
            int prefab;
            bool clone;
            ushort slot;
            Check(!B.HasVesselDiscovery && client.GetVesselBoatIndices(300).Length == 0 &&
                !client.TryGetVesselInfo(10000, out player, out prefab, out clone) && player == Guid.Empty && prefab == 0 && !clone &&
                !client.TryGetVesselBoatIndex(Guid.NewGuid(), out slot) && slot == ushort.MaxValue,
                "older runtime provides no invented vessel identity or slot");
            Check(client.ModId != 0 && B.HasConfirmedBindingView && !B.HasEntityDiscovery &&
                client.GetBubblePeerNetIds().Length == 0 && client.GetTrackedItemIds(300).Length == 0 &&
                !client.TryGetPlayerId(3, out player) && player == Guid.Empty,
                "existing ABI 1 registration survives a runtime without entity discovery");
            return 0;
        }
        if (mode == "before-confirmed-view")
        {
            Check(B.HasClockOrderedItemView && !B.HasConfirmedBindingView && B.OpenConfirmedBindingView(Id, B.ScopeGlobal, 3) == null,
                "previous runtime retains item support; no fabricated confirmed counters");
            return 0;
        }
        if (mode == "before-item-view")
        {
            Check(B.HasSharedGameHours && B.TryCreateSelfSynced(Id, "Old ordered binding", "1.0", 1, B.PolicyClientOptional, 0, 0) &&
                B.BindStateAfterWriteClock(Id, B.ScopeItem, 13, k => null, (k, bytes, hours) => {}, null, null) &&
                !B.HasClockOrderedItemView && B.OpenClockOrderedItemView(Id, 13) == null &&
                B.UnbindState(Id, B.ScopeItem, 13), "old ordered binding still works without pretending to have the newer item view");
            return 0;
        }
        if (mode == "before-ordered-clock")
        {
            Check(B.HasSharedGameHours && B.TryCreateSelfSynced(Id, "Old calendar", "1.0", 1, B.PolicyClientOptional, 0, 0) &&
                !B.BindStateAfterWriteClock(Id, B.ScopeItem, 13, k => null, (k, bytes, hours) => {}, null, null) &&
                B.BindState(Id, B.ScopeItem, 13, k => null, (k, bytes, hours) => {}, null, null) && B.UnbindState(Id, B.ScopeItem, 13),
                "old calendar-capable ABI4 preserves ordinary bindings and does not silently opt a timer into an unordered callback");
            return 0;
        }
        if (mode == "before-game-hours")
        {
            double previousHours;
            Check(B.HasBridgeV4 && B.HasOpenWorldScopes && B.HasWorldOperations && !B.HasSharedGameHours &&
                !B.TryGetSharedGameHours(out previousHours) && previousHours == 0,
                "the new source builds and preserves prior ABI4 capabilities without inventing a shared calendar");
            return 0;
        }
        if (mode == "scope-only")
        {
            Check(B.HasBridgeV4 && B.HasOpenWorldScopes && !B.HasWorldOperations, "an ABI4 runtime can expose scope without world operations");
            OperationsUnavailable();
            return 0;
        }
        if (mode == "missing" || mode == "previous")
        {
            Check(B.HasBridgeV4 == (mode == "previous") && !B.HasOpenWorldScopes, "old/missing runtime has no scope capability");
            Check(!B.TryCreateSelfSynced(Id, "Demo", "1", 1, 0, 0, 1) &&
                B.GetWorldStatus(Id) == B.WorldInactive && !B.IsAuthorityFor(Id, B.StateKey.Global()),
                "no invented registration, authority or optional status");
            Check(!B.BindState(Id, B.ScopeVessel, 1, k => null, (k, bytes, hours) => {}, null, null) &&
                !B.MarkChanged(Id, B.StateKey.Item(1), 1) && B.AcquireScene(Id, "town", default(UnityEngine.Vector3)) == null &&
                !B.IsCrewmate(Id, Guid.NewGuid()) && !B.SetWorldExecutorReady(Id, true) &&
                !B.OnAuthorityChanged(Id, (k, granted) => {}), "no missing method throws or creates state");
            Check(!B.BindStateAfterWriteClock(Id, B.ScopeItem, 3, k => null, (k, bytes, hours) => {}, null, null),
                "old or missing runtime cannot register a clock-ordered projection");
            Check(!B.HasWorldOperations, "operation bridge cannot bind to an old or absent runtime");
            OperationsUnavailable();
            return 0;
        }
        Check(mode == "current" && B.HasBridgeV4 && B.HasOpenWorldScopes && B.RequiredBridgeApiVersion == 1,
            "all open-world entry signatures bind on the shipped DLL, preserving old ABI");
        Check(!B.TryCreateSelfSynced("invalid guid", "Bad", "1", 1, 1, 0, 0) &&
            !B.TryCreateSelfSynced(Id, "Bad", "1", 1, 215, 0, 0), "invalid registration does not opt a mod out of its adapter");
        B mod;
        Check(B.TryCreateSelfSynced(Id, "Demo", "1.2", 7, B.PolicyClientOptional, 111u, 222u, out mod) &&
            mod != null && mod.ModId != 0, "registered once, returned existing lifecycle handle");
        Check(B.HasEntityDiscovery && mod.GetBubblePeerNetIds().Length == 0 && mod.GetTrackedItemIds().Length == 0,
            "entity discovery binds before joining without claiming a live world");
        UnityEngine.Vector3 pos;
        UnityEngine.Quaternion rot;
        Check(!mod.TryToBoatLocal(ushort.MaxValue, UnityEngine.Vector3.one, UnityEngine.Quaternion.identity,
            out pos, out rot) && pos.x == 0, "missing frame cannot publish world coordinates as a boat pose");
        uint unbound = B.CreateInterpolator(1, 0.1f);
        B.PushInterpolatorSnapshot(unbound, 1000, UnityEngine.Vector3.one, UnityEngine.Quaternion.identity);
        Check(unbound != 0 && !B.SampleInterpolator(unbound, out pos, out rot),
            "boat-local samples wait for an explicit body binding");
        var interpolators = (IDictionary)plugin.GetType("SailwindCoop.ModApi.CoopModApiBridgeEntry", true)
            .GetField("BridgeInterps", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
        object adapter = interpolators[unbound];
        object buffer = adapter.GetType().GetField("_inner", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(adapter);
        Func<bool> buffered = () => (bool)buffer.GetType().GetProperty("HasData").GetValue(buffer, null);
        B.BindInterpolatorBoat(unbound, 10000);
        B.BindInterpolatorBoat(unbound, 10000);
        Check(buffered(), "binding the first slot and repeating it preserves boat-local snapshots");
        B.BindInterpolatorBoat(unbound, 10010);
        Check(!buffered(), "changing vessels drops the previous slot's samples");
        B.BindInterpolatorBoat(unbound, 0);
        B.PushInterpolatorSnapshot(unbound, 1100, UnityEngine.Vector3.one, UnityEngine.Quaternion.identity);
        B.BindInterpolatorBoat(unbound, 10010);
        Check(!buffered(), "switching from world to deck cannot reuse world-space samples");
        B.DisposeInterpolator(unbound);
        object[] lookup = { Id, null };
        var api = plugin.GetType("SailwindCoop.ModApi.CoopModApi", true);
        Check((bool)api.GetMethod("TryGetModHandle").Invoke(null, lookup), "typed runtime knows the caller");
        object handle = lookup[1], spec = handle.GetType().GetField("Spec").GetValue(handle);
        Check((bool)spec.GetType().GetProperty("SynchronizesItself").GetValue(spec) &&
            (uint)spec.GetType().GetProperty("PrefabFingerprint").GetValue(spec) == 222u &&
            (uint)spec.GetType().GetProperty("ConfigFingerprint").GetValue(spec) == 111u,
            "self-sync and both fingerprints survive lifecycle attachment");
        Check(B.GetWorldStatus(Id) == B.WorldOptional && B.GetWorldStatus("missing") == B.WorldInactive &&
            !B.IsAuthorityFor(Id, new B.StateKey { Scope = 251 }) &&
            !B.IsAuthorityFor(Id, new B.StateKey { Scope=B.ScopeVessel, BoatIndex=2, ItemId=1 }),
            "unknown and ambiguous keys do not map to global");
        var key = B.StateKey.Item(24);
        byte[] expected = { 7, 9 }; bool applied = false, reset = false; int captured = 0;
        Check(B.BindState(Id, B.ScopeItem, 3,
            k => { if (k.Scope != B.ScopeItem || k.ItemId != 24) throw new Exception("wrong key"); captured++; return expected; },
            (k, bytes, hours) => { applied = k.ItemId == 24 && bytes.Length == 2 && bytes[0] == 7 && hours == 12.75; },
            k => k.ItemId == 24, () => reset = true), "state binding reaches the real runtime");
        // Exercise the exact binding the real state client stored; no fake network or Unity execution.
        var core = handle.GetType().GetField("StateBindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(handle);
        var bindings = (IDictionary)core.GetType().GetField("_bindings", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(core);
        uint bindingId = ((uint)B.ScopeItem << 16) | 3;
        object binding = bindings[bindingId];
        object realKey = plugin.GetType("SailwindCoop.ModApi.ModStateKeyRef", true).GetMethod("Item").Invoke(null, new object[] { 24u });
        Func<string, Delegate> callback = n => (Delegate)binding.GetType().GetProperty(n).GetValue(binding);
        Check((bool)callback("CanApply").DynamicInvoke(realKey) &&
            object.ReferenceEquals(callback("Capture").DynamicInvoke(realKey),expected) && captured == 1, "capture and readiness preserve item identity");
        callback("Apply").DynamicInvoke(realKey, expected, 12.75);
        callback("Reset").DynamicInvoke();
        Check(applied && reset && !B.MarkChanged(Id, key, 3), "projection forwards elapsed hours; no network writes before admission");
        Check(B.UnbindState(Id, B.ScopeItem, 3) && !bindings.Contains(bindingId), "unbind releases the registered callbacks");
        Action<B.StateKey, bool> authCb = (k, g) => {};
        Check(B.OnAuthorityChanged(Id, authCb) && B.OnAuthorityChanged(Id, authCb) &&
            B.OffAuthorityChanged(Id, authCb) && !B.OffAuthorityChanged(Id, authCb),
            "authority changed subscription deduplicates and unsubscribes cleanly");
        Check(B.AcquireScene(Id, "bad_pos", new UnityEngine.Vector3(float.NaN, 0f, 0f)) == null &&
            B.AcquireScene(Id, "huge_pos", new UnityEngine.Vector3(1e38f, 0f, 0f)) == null,
            "AcquireScene rejects non-finite or out-of-range coordinates");
        VerifyAuthorItemTimers(plugin, handle);
        VerifyAuthorCounters(plugin);
        VerifyWorldOperationBridge(plugin, handle);
        VerifyShipDiscovery(plugin, mod);
#endif
        return 0;
    }

#if !LEGACY_CONSUMER
    private static void VerifyShipDiscovery(Assembly plugin, B mod)
    {
        Type runtime = plugin.GetType("SailwindCoop.ModApi.ModApiRuntime", true);
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        Action<string, object[]> call = (name, args) => runtime.GetMethod(name, flags).Invoke(null, args);
        Action<ushort, Guid, int> spawn = (slot, vessel, template) =>
            call("OnDedicatedVesselRegistered", new object[] { slot, vessel, template });
        Guid a = Guid.NewGuid(), b = Guid.NewGuid(), native = Guid.NewGuid();
        Guid id;
        int prefab;
        bool clone;
        ushort index;
        call("OnSessionTeardown", new object[] { "ship test" });
        int attached = 0, detached = 0;
        // Identity token only. No Unity constructors, scene access or native Transform methods.
        var root = (UnityEngine.Transform)System.Runtime.Serialization.FormatterServices
            .GetUninitializedObject(typeof(UnityEngine.Transform));
        var watch = mod.WatchVesselBodies((s, v, p, c, t) => {
            if (s == 10000 && v == b && p == 300 && c && object.ReferenceEquals(root, t)) attached++;
        }, (s, v) => { if (s == 10000 && v == b) detached++; }, 300);
        Check(B.HasVesselBodyEvents && watch != null, "optional body watch binds to the real runtime");
        spawn(10010, a, 300);
        spawn(1309, native, 1309);
        Check(B.HasVesselDiscovery && mod.GetVesselBoatIndices().Length == 0 &&
            !mod.TryGetVesselInfo(10010, out id, out prefab, out clone) && !mod.TryGetVesselBoatIndex(a, out index),
            "pending ship manifests stay hidden");
        call("OnDedicatedCatchUpComplete", new object[] { "ships", 2u, Guid.NewGuid(), null });
        runtime.GetMethod("Tick", BindingFlags.Static | BindingFlags.Public).Invoke(null, new object[] { 0.016f });
        spawn(10000, b, 300);
        ushort[] slots = mod.GetVesselBoatIndices(300);
        Check(slots.Length == 2 && slots[0] == 10000 && slots[1] == 10010 &&
            mod.TryGetVesselInfo(10010, out id, out prefab, out clone) && id == a && prefab == 300 && clone &&
            mod.TryGetVesselInfo(1309, out id, out prefab, out clone) && id == native && prefab == 1309 && !clone,
            "two purchased copies share a template while a high native slot remains native");
        slots[0] = 3;
        Check(mod.GetVesselBoatIndices(300)[0] == 10000 && mod.GetVesselBoatIndices(-1).Length == 0,
            "vessel snapshots are independent and reject invalid filters");
        spawn(10200, a, 300);
        call("OnDedicatedVesselRemoved", new object[] { (ushort)10010, a });
        Check(mod.TryGetVesselBoatIndex(a, out index) && index == 10200 &&
            !mod.TryGetVesselInfo(10010, out id, out prefab, out clone) && id == Guid.Empty && !clone && prefab == 0,
            "move followed by a late removal keeps the current vessel");
        spawn(10200, Guid.NewGuid(), 1309);
        Check(!mod.TryGetVesselBoatIndex(a, out index) && index == ushort.MaxValue &&
            mod.GetVesselBoatIndices(300).Length == 1 && mod.GetVesselBoatIndices(1309).Length == 2,
            "slot reuse does not transfer a hull template or UUID");
        Check(attached == 0, "a manifest alone must never act as a Unity body");
        object watches = runtime.GetField("VesselBodyWatches", flags).GetValue(null);
        var visible = (IDictionary)runtime.GetField("VisibleVessels", flags).GetValue(null);
        Type bodyType = visible.GetType().GetGenericArguments()[1];
        visible.Add((ushort)10000, Activator.CreateInstance(bodyType, BindingFlags.NonPublic | BindingFlags.Instance,
            null, new object[] { b, 300, true, root }, null));
        watches.GetType().GetMethod("Reconcile", BindingFlags.NonPublic | BindingFlags.Instance)
            .Invoke(watches, new object[] { visible });
        visible.Clear();
        Check(attached == 1 && detached == 0, "the bridge forwards body, UUID, clone flag and template");
        call("OnSessionTeardown", new object[] { "end ship test" });
        watch.Dispose();
        watch.Dispose();
        Check(detached == 1, "session teardown and repeated disposal release a body exactly once");
        Check(mod.GetVesselBoatIndices().Length == 0 && !mod.TryGetVesselBoatIndex(b, out index),
            "vessel discovery clears on session end");
    }
#endif
}
