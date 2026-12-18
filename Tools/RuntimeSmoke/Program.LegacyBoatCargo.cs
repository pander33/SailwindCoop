using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunLegacyBoatCargoTests()
    {
        Test("Legacy mission cargo follows the native cache row into precisely one new replica", VerifyLegacyBoatCargoRoundTrip);
        Test("Cached goods cannot revive a retired mission, crew, epoch or network identity", VerifyLegacyBoatCargoRevocations);
        Test("Native out-of-range and return-to-range wire the mission fence before RegisterGood", VerifyLegacyBoatCargoWiring);
        Test("Both legacy cache transpilers bind real native IL and reject unknown shapes", VerifyLegacyBoatCargoTranspilers);
        Test("Exact journal membership bypasses legacy streaming even without canonical acceptance", VerifyExactCargoBypassesLegacyStreaming);
    }

    private static void VerifyLegacyBoatCargoRoundTrip()
    {
        var scope = new LegacyCargoScope(15, 21, Guid.NewGuid(), 3, 7);
        var cache = new LegacyBoatCargoCache<object>();
        var row = new object(); var item = new object(); var proof = new object();
        bool Bound(int id, int prefab, object ad) => id == 10 && prefab == 450 && ReferenceEquals(proof, ad);

        cache.Pack(row, 10, 450, scope, proof);
        cache.Refresh(scope, Bound); // a normal publication at the same world location is not a despawn
        Assert(!cache.Unpack(new object(), 10, 450, scope, item, Bound, out var copy) && copy == null,
            "a newly deserialized lookalike row (even with correct ID, prefab and slot) has no evidence");
        Assert(cache.Unpack(row, 10, 450, scope, item, Bound, out var native) && ReferenceEquals(proof, native),
            "the exact native row restores its original, independently verified slot before SaveablePrefab.Load");
        Assert(cache.Unpack(row, 10, 450, scope, new object(), Bound, out var duplicate) && duplicate == null,
            "a second physical instance does not inherit the same native registration");
        Assert(ReferenceEquals(cache.Materialize(item, 10, 450, scope, Bound, out bool restored), proof) && restored &&
            cache.Materialize(item, 10, 450, scope, Bound, out restored) == null && !restored && cache.Count == 0,
            "the registry can consume the restored identity only once");
        cache.Pack(row, 10, 450, scope, proof);
        cache.Unpack(row, 10, 450, scope, item, Bound, out _);
        Assert(cache.Materialize(new object(), 10, 450, scope, Bound, out restored) == null && !restored &&
            cache.Materialize(item, 10, 450, scope, Bound, out restored) == null && restored, "coincident live replica retires the handoff");
    }

    private static void VerifyLegacyBoatCargoRevocations()
    {
        var crew = Guid.NewGuid();
        var scope = new LegacyCargoScope(15, 21, crew, 3, 7);
        var proof = new object();
        bool Bound(int id, int prefab, object hint) => ReferenceEquals(proof, hint);
        void Revoked(Action<LegacyBoatCargoCache<object>> revoke, LegacyCargoScope target, int id = 10, int prefab = 450)
        {
            var cache = new LegacyBoatCargoCache<object>(); var row = new object(); var item = new object();
            cache.Pack(row, 10, 450, scope, proof);
            revoke(cache);
            Assert(cache.Unpack(row, id, prefab, target, item, Bound, out var hint) && hint == null &&
                cache.Materialize(item, id, prefab, target, Bound, out bool restored) == null &&
                !restored, "expired native row must load as ordinary");
        }
        Revoked(c => c.Clear(), scope);                                 // disconnect / in-place reconnect
        Revoked(c => c.Forget(10), scope);                              // tombstone, known ordinary/ownership, new spawn
        Revoked(c => c.Refresh(scope, (i, p, a) => false), scope);       // mission completed; same slot/contract later reused
        Revoked(c => c.Pack(new object(), 10, 450, scope, new object()), scope);
        Revoked(c => {}, new LegacyCargoScope(16, 21, crew, 3, 7));     // reconnected to same world
        Revoked(c => {}, new LegacyCargoScope(15, 22, crew, 3, 7));
        Revoked(c => {}, new LegacyCargoScope(15, 21, Guid.NewGuid(), 3, 7));
        Revoked(c => {}, new LegacyCargoScope(15, 21, crew, 4, 7));
        Revoked(c => {}, new LegacyCargoScope(15, 21, crew, 3, 8));
        Revoked(c => {}, scope, id: 11);
        Revoked(c => {}, scope, prefab: 451);

        var bridge = new LegacyBoatCargoCache<object>(); var r = new object(); var instance = new object();
        bridge.Pack(r, 10, 450, scope, proof);
        bridge.Unpack(r, 10, 450, scope, instance, Bound, out _);
        bridge.Refresh(default, Bound); // exact projection arrived between native Load and registry scan
        Assert(bridge.Count == 0 && bridge.Materialize(instance, 10, 450, default, Bound, out bool restored) == null && restored,
            "the specific loaded object still needs to clear its now-unproven native label");
        bridge.Pack(r, 10, 450, scope, proof);
        bridge.Unpack(r, 10, 450, scope, instance, Bound, out _);
        Assert(bridge.Materialize(instance, 10, 450, scope, (i, p, a) => false, out restored) == null && restored,
            "proof is checked a second time when the new item enters the gameplay registry");
    }

    private static void VerifyLegacyBoatCargoTranspilers() => WithRuntimeAssembly(plugin =>
    {
        var native = Assembly.LoadFrom(GameAssemblyPath());
        var boat = native.GetType("BoatLocalItems", true);
        var saveable = native.GetType("SaveablePrefab", true);
        var hooks = plugin.GetType("SailwindCoop.Sync.LegacyBoatCargoHooks", true);
        void Check(string entry, string callee, string transpiler, string wrapper)
        {
            var method = boat.GetMethod(entry, BindingFlags.Instance | BindingFlags.NonPublic);
            var code = PatchProcessor.GetOriginalInstructions(method);
            var handler = hooks.GetMethod(transpiler, BindingFlags.Static | BindingFlags.NonPublic);
            int i = Enumerable.Range(0, code.Count).Single(n => code[n].operand is MethodInfo m &&
                m.DeclaringType == saveable && m.Name == callee);
            var original = (MethodInfo)code[i].operand;
            bool Rejected(List<CodeInstruction> shape)
            {
                try { handler.Invoke(null, new object[] { shape }); return false; }
                catch (TargetInvocationException err) { return err.InnerException is InvalidOperationException; }
            }
            Assert(Rejected(code.Where((ins, n) => n != i).ToList()) &&
                Rejected(code.Concat(new[] { code[i] }).ToList()), "ambiguous or missing native call must not patch");
            var result = ((IEnumerable<CodeInstruction>)handler.Invoke(null, new object[] { code })).ToList();
            var substitute = (MethodInfo)result[i].operand;
            Assert(result.Count == code.Count && substitute.IsStatic && substitute.Name == wrapper &&
                substitute.DeclaringType == hooks && substitute.ReturnType == original.ReturnType &&
                substitute.GetParameters().Select(p => p.ParameterType).SequenceEqual(
                    new[] { saveable }.Concat(original.GetParameters().Select(p => p.ParameterType))),
                "actual call replacement must preserve native evaluation stack");
        }
        Check("CacheCurrentItems", "PrepareSaveData", "BindPack", "Prepare");
        Check("SpawnCachedItems", "Load", "BindUnpack", "Load");
    });

    private static void VerifyExactCargoBypassesLegacyStreaming() => WithRuntimeAssembly(plugin =>
    {
        const BindingFlags instance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        var mission = plugin.GetType("SailwindCoop.Sync.MissionSync", true);
        var session = plugin.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
        var roster = plugin.GetType("SailwindCoop.Net.CrewRosterStateMsg", true);
        var sync = Activator.CreateInstance(mission, new object[] { null });
        var ded = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(session);
        var crew = Guid.NewGuid();
        var crewRoster = Activator.CreateInstance(roster);
        var crewField = roster.GetField("CrewId");
        crewField.SetValue(crewRoster, crew);
        void Set(string name, object value) => session.GetProperty(name, instance).GetSetMethod(true).Invoke(ded, new[] { value });
        Set("LatestCrewRoster", crewRoster);
        Set("SessionId", 50ul);
        Set("WorldEpoch", 37ul);
        bool Legacy() => (bool)mission.GetMethod("HasLegacyCargoJournal", instance).Invoke(sync, new[] { ded });
        Assert(!Legacy(), "absence of an ACK flag or the first journal cannot prove a legacy server");
        mission.GetField("_journalCrew", instance).SetValue(sync, crew);
        mission.GetField("_journalSession", instance).SetValue(sync, 50ul);
        mission.GetField("_journalWorldEpoch", instance).SetValue(sync, 37ul);
        Assert(Legacy(), "an authenticated legacy journal in the current crew and world permits the fallback");

        var projection = mission.GetField("_cargoProjection", instance).GetValue(sync);
        var update = projection.GetType().GetMethod("Update", instance);
        var generations = new Guid[5];
        var exactItems = Enumerable.Range(0, 5).Select(_ => Array.Empty<uint>()).ToArray();
        update.Invoke(projection, new object[] { generations, generations, exactItems });
        Assert(!(bool)session.GetProperty("SupportsCanonicalMissionAcceptV1", instance).GetValue(ded) && !Legacy(),
            "a received exact table (even all empty) is still exact when canonical acceptance is disabled");
        update.Invoke(projection, new object[] { generations, generations, null });
        Assert(!Legacy(), "a legacy-style notice cannot downgrade the negotiated projection");
        projection.GetType().GetMethod("Clear", instance).Invoke(projection, null);
        Set("SupportsCanonicalMissionAcceptV1", true);
        Assert(!Legacy(), "canonical capability still blocks fallback before its exact trailer is delivered");
        Set("SupportsCanonicalMissionAcceptV1", false);
        Set("WorldEpoch", 38ul);
        Assert(!Legacy(), "a replaced world needs a new legacy journal");
        Set("WorldEpoch", 37ul);
        Set("SessionId", 51ul);
        Assert(!Legacy(), "a reconnect cannot inherit a legacy journal");
        Set("SessionId", 50ul);
        crewField.SetValue(crewRoster, Guid.NewGuid());
        Assert(!Legacy(), "a crew switch cannot inherit a legacy journal");
    });

    private static void VerifyLegacyBoatCargoWiring()
    {
        using var native = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(AssemblyDefinition a, string type, string name, int? argc = null) =>
            a.MainModule.Types.Single(t => t.Name == type).Methods.Single(m => m.Name == name && (!argc.HasValue || m.Parameters.Count == argc));
        int Count(MethodDefinition method, string target) =>
            method.Body.Instructions.Count(i => i.Operand is MethodReference call && call.Name == target);
        int At(MethodDefinition method, string target) =>
            method.Body.Instructions.ToList().FindIndex(i => i.Operand is MethodReference call && call.Name == target);
        var cache = Find(native, "BoatLocalItems", "CacheCurrentItems", 1);
        var spawn = Find(native, "BoatLocalItems", "SpawnCachedItems", 0);
        var load = Find(native, "SaveablePrefab", "Load", 1);
        Assert(Count(Find(native, "BoatLocalItems", "CacheItemsOnOutOfRange"), "CacheCurrentItems") == 1 &&
            Count(cache, "PrepareSaveData") == 1 && At(cache, "Add") > At(cache, "PrepareSaveData") &&
            Count(spawn, "Load") == 1 && At(spawn, "Load") > At(spawn, "Instantiate") &&
            load.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "itemMissionIndex") &&
            Count(load, "RegisterGood") != 0, "native streamed cache passes saved rows directly to the mission registrar");
        var pack = Find(plugin, "LegacyBoatCargoHooks", "Prepare");
        var unpack = Find(plugin, "LegacyBoatCargoHooks", "Load");
        var registration = Find(plugin, "ItemPatches", "Apply");
        var strings = registration.Body.Instructions.Select(i => i.Operand as string).Where(s => s != null).ToList();
        Assert(strings.Contains("CacheCurrentItems") && strings.Contains("BindLegacyBoatPack") &&
            strings.Contains("SpawnCachedItems") && strings.Contains("BindLegacyBoatUnpack") &&
            At(pack, "RememberPackedMission") > At(pack, "PrepareSaveData") &&
            At(unpack, "TryRestorePackedMission") < At(unpack, "Load") && Count(unpack, "TryRestorePackedMission") == 1 &&
            unpack.Body.ExceptionHandlers.Any(h => h.HandlerType == Mono.Cecil.Cil.ExceptionHandlerType.Finally),
            "both exact native sites are bound; the verified slot is supplied before native registration, without rewriting the row");
        var item = plugin.MainModule.Types.Single(t => t.Name == "ItemSync");
        var scan = item.Methods.Single(m => m.Name == "RefreshItems" && m.Parameters[0].ParameterType.Name == "RefreshBuffers");
        Assert(Count(scan, "BindMaterializedLegacy") == 1 && Count(Find(plugin, "ItemSync", "BindClientSpawn"), "BindMaterializedLegacy") == 1 &&
            Count(Find(plugin, "ItemSync", "Clear"), "ClearLegacyMissionContinuations") != 0 &&
            Count(Find(plugin, "ItemSync", "PrepareInPlaceRejoin"), "ClearLegacyMissionContinuations") != 0 &&
            Count(Find(plugin, "ItemSync", "RefreshLegacyMissionBindings"), "Refresh") != 0 &&
            Count(Find(plugin, "ItemSync", "LegacyScope"), "get_HasExactCargoProjection") == 1 &&
            At(Find(plugin, "ItemSync", "TryRestorePackedMission"), "HasLegacyCargoJournal") >= 0 &&
            At(Find(plugin, "ItemSync", "TryRestorePackedMission"), "HasLegacyCargoJournal") <
                At(Find(plugin, "ItemSync", "TryRestorePackedMission"), "ResolveDedicatedMissionSlot"),
            "both network registries use the exact restored item; resets/journals and unmarked remote rows cannot elevate a serialized slot");
    }
}
