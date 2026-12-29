using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;
using Mono.Cecil.Cil;

// Run the shipped readiness and ejection decisions. Only the native scene observation
// (a log frozen in its old socket) and the successful native detach are supplied.
internal static class HandoffFuelOverlayTests
{
    internal static void Run(Action<bool, string> assert) => Program.WithRuntimeAssembly(_ =>
    {
        using var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(AppDomain.CurrentDomain.BaseDirectory);
        resolver.AddSearchDirectory(Path.GetDirectoryName(Assembly.Load("Assembly-CSharp").Location));
        using var dll = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath(), new ReaderParameters { AssemblyResolver = resolver });
        var mod = dll.MainModule;
        var items = mod.GetType("SailwindCoop.Sync.ItemSync");
        var parts = mod.GetType("SailwindCoop.Sync.ItemComponents");
        var scene = new TypeDefinition("", "ColdFuelScene", Mono.Cecil.TypeAttributes.Public, mod.TypeSystem.Object);
        mod.Types.Add(scene);
        FieldDefinition Field(string name, TypeReference type)
        {
            var f = new FieldDefinition(name, Mono.Cecil.FieldAttributes.Public | Mono.Cecil.FieldAttributes.Static, type);
            scene.Fields.Add(f);
            return f;
        }
        var released = Field("Released", mod.TypeSystem.Boolean);
        var proxyReady = Field("ProxyReady", mod.TypeSystem.Boolean);
        var detachments = Field("Detachments", mod.TypeSystem.Int32);
        var bound = parts.Methods.Single(m => m.Name == "TryGetBoundFuelStove");
        var stove = Field("Stove", ((ByReferenceType)bound.Parameters[1].ParameterType).ElementType);
        void Stub(TypeDefinition t, string name, Action<ILProcessor> emit)
        {
            var m = t.Methods.Single(x => x.Name == name && (name != "RefreshItems" || x.Parameters[0].ParameterType.MetadataType == MetadataType.Boolean));
            m.Body = new Mono.Cecil.Cil.MethodBody(m);
            var il = m.Body.GetILProcessor();
            emit(il);
            il.Emit(OpCodes.Ret);
        }
        Stub(mod.GetType("SailwindCoop.Sync.BoatSync"), "ResolveSaveableBody", il => il.Emit(OpCodes.Ldarg_0));
        Stub(mod.GetType("SailwindCoop.Sync.HooksHangMoreCompat"), "PurgeStaleHolders", il => { });
        Stub(items, "RefreshItems", il => { });
        Stub(items, "ConfirmedHandoverRevision", il => il.Emit(OpCodes.Ldc_I4_4));
        Stub(items, "MatchesCapturedFuel", il => il.Emit(OpCodes.Ldc_I4_1));
        Stub(items, "MatchesDeckReplica", il => il.Emit(OpCodes.Ldc_I4_1));
        Stub(items, "MatchesDeckSupport", il => il.Emit(OpCodes.Ldc_I4_1));
        Stub(items, "CanApplyDeckPose", il => {
            il.Emit(OpCodes.Ldsfld, released); il.Emit(OpCodes.Ldsfld, proxyReady); il.Emit(OpCodes.And);
        });
        // A detached log is not a hanging lamp or pot in a cook slot.
        Stub(items, "ReleaseMisplacedAttachment", il => il.Emit(OpCodes.Ldc_I4_0));
        Stub(items, "LocalHand", il => il.Emit(OpCodes.Ldc_I4_0));
        Stub(items, "InstanceIdOf", il => il.Emit(OpCodes.Ldc_I4_S, (sbyte)22));
        Stub(parts, "InStove", il => { il.Emit(OpCodes.Ldsfld, released); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); });
        Stub(parts, "TryGetBoundFuelStove", il => { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldsfld, stove); il.Emit(OpCodes.Stind_Ref); il.Emit(OpCodes.Ldc_I4_1); });
        // Both manifest rows and the stove trigger are at local zero; the incoming moving log is 1 m away.
        Stub(items, "SavedFuelSocket", il => { il.Emit(OpCodes.Ldarg_0); il.Emit(OpCodes.Ldfld, mod.GetType("SailwindCoop.Net.ItemManifestDto").Fields.Single(f => f.Name == "LocalPos")); });
        var matches = parts.Methods.Single(m => m.Name == "MatchesFuelSocket");
        var sqr = (MethodReference)matches.Body.Instructions.Single(i => i.Operand is MethodReference c && c.Name == "get_sqrMagnitude").Operand;
        Stub(parts, "MatchesFuelSocket", il => { il.Emit(OpCodes.Ldarga, matches.Parameters[1]); il.Emit(OpCodes.Call, sqr); il.Emit(OpCodes.Ldc_R4, .035f * .035f); il.Emit(OpCodes.Clt); });
        var eject = items.Methods.Single(m => m.Name == "EjectMisplacedFuel");
        // Unity native coordinate calls exist even in the untaken no-stove-row arm:
        // the desktop CLR can JIT their icalls before the fixture reaches that branch.
        foreach (var ins in eject.Body.Instructions.ToArray())
        {
            if (!(ins.Operand is MethodReference c) ||
                c.Name != "get_transform" && c.Name != "TransformPoint" && c.Name != "InverseTransformPoint") continue;
            var stub = new MethodDefinition("Native" + scene.Methods.Count,
                Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, c.ReturnType);
            scene.Methods.Add(stub);
            if (c.HasThis) stub.Parameters.Add(new ParameterDefinition(c.DeclaringType));
            foreach (var p in c.Parameters) stub.Parameters.Add(new ParameterDefinition(p.ParameterType));
            var il = stub.Body.GetILProcessor();
            il.Emit(c.Name == "get_transform" ? OpCodes.Ldnull : OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ret); ins.OpCode = OpCodes.Call; ins.Operand = stub;
        }
        // Stop at the native detach itself, after recording its actual destination and rotation.
        var release = items.Methods.FirstOrDefault(m => m.Name == "ReleaseFuelAt");
        var pos = Field("Destination", mod.GetType("SailwindCoop.Net.ItemManifestDto").Fields.Single(f => f.Name == "LocalPos").FieldType);
        var rot = Field("Orientation", mod.GetType("SailwindCoop.Net.ItemManifestDto").Fields.Single(f => f.Name == "LocalRot").FieldType);
        if (release != null)
            Stub(items, release.Name, il => {
                il.Emit(OpCodes.Ldarg_2); il.Emit(OpCodes.Stsfld, pos); il.Emit(OpCodes.Ldarg_3); il.Emit(OpCodes.Stsfld, rot);
                il.Emit(OpCodes.Ldsfld, detachments); il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stsfld, detachments);
                il.Emit(OpCodes.Ldc_I4_1); il.Emit(OpCodes.Stsfld, released); il.Emit(OpCodes.Ldc_I4_1);
            });

        using var copy = new MemoryStream();
        dll.Write(copy);
        var asm = Assembly.Load(copy.ToArray());
        const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        var sceneType = asm.GetType(scene.FullName, true);
        object New(Type type) => Activator.CreateInstance(type, true);
        object Bare(Type type) => FormatterServices.GetUninitializedObject(type);
        object Live(Type type)
        {
            var o = Bare(type);
            while (type != null && type.GetField("m_CachedPtr", Any) == null) type = type.BaseType;
            type.GetField("m_CachedPtr", Any).SetValue(o, new IntPtr(1));
            return o;
        }
        void Put(object o, string name, object value) => o.GetType().GetField(name, Any).SetValue(o, value);
        var sync = asm.GetType(items.FullName, true);
        var proofType = sync.GetNestedType("DeckFuelProof", Any);
        var evidenceType = sync.GetNestedType("HandoverDeckEvidence", Any);
        var entryType = sync.GetNestedType("ItemEntry", Any);
        var poseType = asm.GetType("SailwindCoop.Net.DeckItemPoseDto", true);
        var rowType = asm.GetType("SailwindCoop.Net.ItemManifestDto", true);
        var vec = rowType.GetField("LocalPos").FieldType;
        object Vec(float x) => Activator.CreateInstance(vec, x, 0f, 0f);
        object Row(Type t, uint id, int prefab)
        {
            var r = New(t); Put(r, "ItemId", id); Put(r, "PrefabIndex", prefab); Put(r, "ItemRevision", 4u); return r;
        }
        var log = Live(Assembly.Load("Assembly-CSharp").GetType("ShipItemStoveFuel", true));
        var oven = Live(sceneType.GetField("Stove").FieldType);
        sceneType.GetField("Stove").SetValue(null, oven);
        var ready = sync.GetMethod("HandoverDeckReady", Any);
        var hull = Live(ready.GetParameters()[0].ParameterType);
        var host = Bare(sync);
        var entries = (IDictionary)New(sync.GetField("_byInstanceId", Any).FieldType);
        Put(host, "_byInstanceId", entries);
        Put(host, "_tombstones", New(sync.GetField("_tombstones", Any).FieldType));
        var entry = Bare(entryType);
        Put(entry, "Item", log); Put(entry, "InstanceId", 11); Put(entry, "PrefabIndex", 43); Put(entry, "Revision", 4u);
        entries[11] = entry;
        var row = Row(rowType, 11, 43); var ovenRow = Row(rowType, 22, 100);
        var rows = (IDictionary)New(evidenceType.GetField("Rows", Any).FieldType);
        rows.Add(11u, row); rows.Add(22u, ovenRow);
        var proofs = (IDictionary)New(evidenceType.GetField("Fuel", Any).FieldType);
        var proof = Activator.CreateInstance(proofType, Any, null, new[] { log, oven, row, ovenRow }, null);
        var evidence = Activator.CreateInstance(evidenceType, Any, null, new object[] { (ushort)60, rows, proofs }, null);
        void Case(bool initiallySeated, bool moving, bool semantic, bool succeeds, bool expectRelease, string label,
            float speed = .4f, float distance = 1f, uint revision = 4, int prefab = 43, bool authored = false,
            bool delayedProxy = false)
        {
            proofs.Clear(); if (initiallySeated) proofs.Add(11u, proof);
            sceneType.GetField("Released").SetValue(null, false);
            sceneType.GetField("ProxyReady").SetValue(null, !delayedProxy);
            sceneType.GetField("Detachments").SetValue(null, 0);
            var state = New(entryType.GetField("AppliedRemoteState", Any).FieldType);
            Put(state, "Revision", 4u);
            var detail = state.GetType().GetField("Details").GetValue(state);
            Put(detail, "HasFuel", true); Put(detail, "FuelInserted", true); Put(detail, "FuelStoveId", 22);
            Put(entry, "AppliedRemoteState", semantic && !authored ? state : null);
            Put(entry, "LastSemantic", semantic && authored ? state : null);
            var poses = Array.CreateInstance(poseType, 1);
            var pose = Row(poseType, 11, prefab);
            Put(pose, "ItemRevision", revision);
            if (moving) {
                Put(pose, "LocalPos", Vec(distance)); Put(pose, "LinearVel", Vec(speed));
                Put(pose, "LocalRot", Activator.CreateInstance(poseType.GetField("LocalRot").FieldType, 0f, 1f, 0f, 0f));
            }
            poses.SetValue(pose, 0);
            object[] args = { hull, poses, evidence, null };
            bool actual = (bool)ready.Invoke(host, args);
            assert(actual == succeeds && (bool)sceneType.GetField("Released").GetValue(null) == expectRelease,
                label + ": ready=" + actual + ", reason=" + args[3]);
            if (expectRelease)
            {
                assert(Equals(sceneType.GetField("Destination").GetValue(null), poseType.GetField("LocalPos").GetValue(pose)) &&
                    Equals(sceneType.GetField("Orientation").GetValue(null), poseType.GetField("LocalRot").GetValue(pose)),
                    label + ": the log was put back in the old socket instead of the loose pose");
                assert(!proofs.Contains(11u), label + ": stale binding proof retained");
                assert((int)sceneType.GetField("Detachments").GetValue(null) == 1, label + ": initial detach count");
                if (delayedProxy)
                {
                    assert((string)args[3] == "item #11 loose fuel proxy not ready", label + ": detach did not reach proxy wait");
                    // A second not-ready frame must not recreate its proof or detach it again.
                    assert(!(bool)ready.Invoke(host, args) && !proofs.Contains(11u) &&
                        (int)sceneType.GetField("Detachments").GetValue(null) == 1, label + ": second not-ready attempt disturbed the detached log");
                    sceneType.GetField("ProxyReady").SetValue(null, true);
                }
                assert((bool)ready.Invoke(host, args) && !proofs.Contains(11u) &&
                    (int)sceneType.GetField("Detachments").GetValue(null) == 1, label + ": successful retry must not repeat detach");
            }
        }
        Case(true, false, false, true, false, "DB duplicate must preserve seated fuel");
        Case(true, true, true, false, false, "contradictory explicit FuelInserted must not be dismantled");
        Case(true, true, true, false, false, "an authored insertion must not be dismantled either", authored: true);
        Case(true, true, false, false, false, "an offset at rest is not a previous simulator's moving Final", speed: 0f);
        Case(true, true, false, false, false, "socket jitter is not a displaced loose item", distance: .01f);
        Case(true, true, false, false, false, "another prefab must not evict the native child", prefab: 999);
        Case(true, true, false, true, false, "superseded overlay is skipped without touching the native child", revision: 3);
        Case(true, true, false, false, false, "unknown newer overlay does not prove this revision's binding", revision: 5);
        Case(true, true, false, true, true, "former leader's moving loose log was captured in the old socket on initial load");
        Case(false, true, false, true, true, "former leader's moving loose log was captured in the old socket during retry");
        Case(true, true, false, false, true, "initially seated log released before its delayed proxy becomes ready", delayedProxy: true);
        Case(false, true, false, false, true, "late-seated log released before its delayed proxy becomes ready", delayedProxy: true);
    });
}