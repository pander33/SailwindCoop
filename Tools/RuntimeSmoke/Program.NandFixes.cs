using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using BepInEx.Configuration;
using HarmonyLib;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static class NandFixture
    {
        internal static int Postfixes, Originals;
        internal static bool Skip;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Native() => Originals++;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool CorePrefix() => !Skip;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static bool VendorPrefix() => false;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void VendorPostfix() => Postfixes++;
        internal static IEnumerator DelayedThrow()
        {
            yield return null;
            throw new Exception("old solo impulse applied");
        }
        internal static int Splits;
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal static void Wrap(object panel, ref string line)
        {
            if (++Splits > 1) throw new Exception("nested order split");
            if (line == "fail (test)") throw new InvalidOperationException();
            int arrow = line.IndexOf("->", StringComparison.Ordinal);
            string first = line.Substring(0, arrow >= 0 ? arrow + 2 : line.LastIndexOf('('));
            Wrap(panel, ref first);
        }
    }

    private static readonly System.Collections.Generic.List<MethodInfo[]> NandGuards =
        new System.Collections.Generic.List<MethodInfo[]>();

    private static bool RecordNandGuard(MethodBase original, HarmonyMethod prefix, HarmonyMethod finalizer, ref MethodInfo __result)
    {
        if (prefix != null) NandGuards.Add(new[] { (MethodInfo)original, prefix.method });
        if (finalizer != null) NandGuards.Add(new[] { (MethodInfo)original, finalizer.method });
        __result = null;
        return false;
    }

    // Unity's native calls cannot be compiled on the desktop CLR, so record what the adapter
    // patches in a released plugin and apply HarmonyX's rules for injected parameters here.
    private static void CheckNandRelease(Type adapter, Type main)
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        string version = (string)main.GetField("PLUGIN_VERSION").GetRawConstantValue();
        var recorder = new Harmony("sailwind.smoke.nandfixes.release");
        object hooks;
        NandGuards.Clear();
        foreach (var patch in typeof(Harmony).GetMethods().Where(m => m.Name == "Patch" && !m.IsStatic))
            recorder.Patch(patch, prefix: new HarmonyMethod(typeof(Program).GetMethod(nameof(RecordNandGuard), flags)));
        try { hooks = adapter.GetMethod("InstallHooks", flags).Invoke(null, new object[] { new Harmony("unused"), main }); }
        finally { foreach (var patch in Harmony.GetAllPatchedMethods().Where(m => m.DeclaringType == typeof(Harmony)).ToArray())
            new PatchProcessor(recorder, patch).Unpatch(HarmonyPatchType.All, recorder.Id); }
        object Hook(string name) => hooks.GetType().GetProperty(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(hooks);
        Assert(Equals(Hook("Ready"), Hook("Total")) && (int)Hook("Installed") == NandGuards.Select(g => g[0]).Distinct().Count() &&
            NandGuards.Count > 20, "NANDFixes " + version + " guards: " + Hook("Detail"));
        foreach (string name in new[] { "_oldBoat", "_crate", "_shipItem", "_effect", "_recoveryReferences" })
            Assert(adapter.GetField(name, flags).GetValue(null) != null, "NANDFixes " + version + " lacks " + name);
        var recovery = (FieldInfo)adapter.GetField("_recoveryReferences", flags).GetValue(null);
        var docks = (IList)recovery.GetValue(null);
        docks.Add(null);
        adapter.GetMethod("PruneRecoveryDocks", flags).Invoke(null, null);
        Assert(docks.Count == 0, "NANDFixes " + version + " retained a dead dock across scene loads");
        foreach (var pair in NandGuards)
        foreach (var parameter in pair[1].GetParameters())
        {
            MethodInfo target = pair[0], guard = pair[1];
            string where = version + ": " + target.DeclaringType.Name + "." + target.Name + " -> " + guard.Name + "(" + parameter.Name + ")";
            var wanted = parameter.ParameterType.IsByRef ? parameter.ParameterType.GetElementType() : parameter.ParameterType;
            Type found;
            if (parameter.Name == "__state") continue;
            if (parameter.Name == "__instance") found = target.IsStatic ? null : target.DeclaringType;
            else if (parameter.Name == "__result") found = target.ReturnType;
            else if (parameter.Name.StartsWith("___", StringComparison.Ordinal))
                found = AccessTools.Field(target.DeclaringType, parameter.Name.Substring(3))?.FieldType;
            else if (parameter.Name.StartsWith("__", StringComparison.Ordinal) && int.TryParse(parameter.Name.Substring(2), out int index))
                found = index < target.GetParameters().Length ? target.GetParameters()[index].ParameterType : null;
            else found = target.GetParameters().SingleOrDefault(p => p.Name == parameter.Name)?.ParameterType;
            if (found != null && found.IsByRef) found = found.GetElementType();
            Assert(found != null && found != typeof(void) && (parameter.ParameterType.IsByRef ? wanted == found : wanted.IsAssignableFrom(found)),
                "NANDFixes " + where + " does not bind");
        }
        Console.WriteLine("    NANDFixes " + version + ": " + Hook("Detail"));
    }

    private static void VerifyNandFixes() => WithRuntimeAssembly(asm =>
    {
        const BindingFlags flags = BindingFlags.Static | BindingFlags.NonPublic;
        var adapter = asm.GetType("SailwindCoop.Sync.NandFixesCompat", true);
        MethodInfo Guard(string name) => adapter.GetMethod(name, flags);
        MethodInfo Stub(string name) => typeof(NandFixture).GetMethod(name, flags);
        var harmony = new Harmony("sailwind.smoke.nandfixes");
        var coop = asm.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
        var instance = coop.GetProperty("Instance");
        var old = instance.GetValue(null);
        try
        {
            harmony.Patch(Stub("Wrap"), prefix: new HarmonyMethod(Guard("BeforeOrderLine")),
                finalizer: new HarmonyMethod(Guard("AfterOrderLine")));
            void Wrap(string line, int expected)
            {
                NandFixture.Splits = 0;
                NandFixture.Wrap(null, ref line);
                Assert(NandFixture.Splits == expected, "incorrect order line split: " + line);
            }
            Wrap(null, 0);
            Wrap("-> leading", 0);
            Wrap("(leading)", 0);
            Wrap("trailing ->", 0);
            Wrap("first -> second -> third", 1);
            Wrap("first" + new string('(', 4096), 1);
            try { Wrap("fail (test)", 1); }
            catch (InvalidOperationException) { }
            Wrap("next (part)", 1);

            bool Safe(float value) => (bool)Guard("SafeFogDensity").Invoke(null, new object[] { value });
            Assert(Safe(0.001f) && !Safe(0) && !Safe(-0.1f) && !Safe(float.NaN) &&
                !Safe(float.PositiveInfinity) && !Safe(float.Epsilon), "AO fade must remain finite");
            Assert(!(bool)Guard("BeforeShelfClick").Invoke(null, new object[] { null, null }),
                "click after panel teardown must not run");
            var freeze = adapter.GetNestedType("SoloFreeze", BindingFlags.NonPublic);
            var restore = freeze.GetMethod("Restore", BindingFlags.Instance | BindingFlags.NonPublic);
            var constraints = restore.ReturnType;
            object Axes(string value) => Enum.Parse(constraints, value);
            object prior = Axes("FreezePositionX, FreezeRotationY");
            object saved = Activator.CreateInstance(freeze, BindingFlags.Instance | BindingFlags.NonPublic,
                null, new[] { prior }, null);
            object Restore(string axes) => restore.Invoke(saved, new[] { Axes(axes) });
            Assert(Restore("FreezePositionX, FreezeRotation").Equals(prior) &&
                Restore("FreezeAll").Equals(Axes("FreezeAll")) && Restore("None").Equals(Axes("None")),
                "shipyard exit must preserve prior axes and later owners");
            // Install vendor first, exactly as with the soft dependency. The co-op
            // guard must intercept calls from the already installed Harmony wrapper.
            harmony.Patch(Stub("Native"), prefix: new HarmonyMethod(Stub("VendorPrefix")),
                postfix: new HarmonyMethod(Stub("VendorPostfix")));
            harmony.Patch(Stub("Native"), prefix: new HarmonyMethod(Stub("CorePrefix")) { priority = Priority.First });
            harmony.Patch(Stub("VendorPrefix"), prefix: new HarmonyMethod(Guard("AllowSoloPrefix")));
            harmony.Patch(Stub("VendorPostfix"), prefix: new HarmonyMethod(Guard("AllowSolo")));
            var delayed = NandFixture.DelayedThrow();
            harmony.Patch(delayed.GetType().GetMethod("MoveNext", BindingFlags.Instance | BindingFlags.NonPublic),
                prefix: new HarmonyMethod(Guard("BeforeThrowStep")));
            Assert(delayed.MoveNext(), "solo throw skipped");
            NandFixture.Postfixes = NandFixture.Originals = 0;
            NandFixture.Skip = false;
            NandFixture.Native();
            Assert(NandFixture.Postfixes == 1 && NandFixture.Originals == 0, "solo callbacks changed");
            var context = asm.GetType("SailwindCoop.Sync.InteractionContext", true);
            var source = asm.GetType("SailwindCoop.Sync.InteractionSource", true);
            foreach (string name in new[] { "RemoteApply", "Baseline" })
            using ((IDisposable)context.GetMethod("Begin", flags).Invoke(null, new[] { Enum.Parse(source, name) }))
            {
                NandFixture.Skip = true;
                NandFixture.Native();
                Assert(NandFixture.Postfixes == 1 && NandFixture.Originals == 0, "vendor wrote through suppressed " + name);
                var step = new object[] { null, true };
                Assert(!(bool)Guard("BeforeCrateStep").Invoke(null, step) && !(bool)step[1], "crate iterator resumed");
                Assert(!delayed.MoveNext(), "1.4.4 throw resumed after hosting");
                IEnumerator original = new int[0].GetEnumerator();
                var args = new object[] { original, null };
                Assert(!(bool)Guard("BeforeThrow").Invoke(null, args) && ReferenceEquals(args[1], original),
                    "1.4.4 throw lost the native iterator");
            }
            NandFixture.Skip = false;
            var scene = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(coop);
            instance.SetValue(null, scene);
            const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
            var pending = coop.GetField("_pendingWorldJoin", privateInstance);
            pending.SetValue(scene, (Action)(() => { }));
            Assert((bool)coop.GetProperty("HasModMultiplayerWorldContext", privateInstance).GetValue(scene) &&
                NandFixture.DelayedThrow().MoveNext(), "a solo join prompt must keep vendor physics and mod permissions separate");
            foreach (string name in new[] { "_loadingDedicatedStagedWorld", "_loadedDedicatedWorldCopy", "_fastReconnectInFlight" })
            {
                var field = coop.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                field.SetValue(scene, true);
                int count = NandFixture.Originals;
                NandFixture.Native();
                Assert(NandFixture.Postfixes == 1 && NandFixture.Originals == count + 1, "co-op ownership lost during " + name);
                field.SetValue(scene, false);
            }
            pending.SetValue(scene, null);
            NandFixture.Native();
            Assert(NandFixture.Postfixes == 2 && NandFixture.Originals == 3, "vendor did not resume in solo");
        }
        finally
        {
            instance.SetValue(null, old);
            harmony.UnpatchSelf();
        }

        // Semicolon-separated paths of released NANDFixes DLLs. Nothing here runs without them.
        foreach (string file in (Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_NANDFIXES_DLLS") ?? "")
            .Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            var main = Assembly.Load(File.ReadAllBytes(file)).GetType("NANDFixes.Plugin", true);
            CheckNandRelease(adapter, main);
            var version = new Version((string)main.GetField("PLUGIN_VERSION").GetRawConstantValue());
            using var release = Mono.Cecil.AssemblyDefinition.ReadAssembly(file);
            var bindings = release.MainModule.GetType(main.FullName).Methods.Single(m => m.Name == "Awake").Body.Instructions;
            foreach (var rule in ModCatalog.SimulationSettings.Where(r => r.Guid == ModCatalog.NandFixesGuid))
            {
                var key = bindings.SingleOrDefault(i => i.Operand as string == rule.Key &&
                    i.Previous?.Operand as string == rule.Section);
                var bind = bindings.SkipWhile(i => i != key).Select(i => i.Operand)
                    .OfType<Mono.Cecil.GenericInstanceMethod>().FirstOrDefault(m => m.Name == "Bind");
                Assert(ModCatalog.RemovedSetting(rule, version) ? key == null :
                    key != null && key.Next.OpCode == Mono.Cecil.Cil.OpCodes.Ldc_I4_1 &&
                    bind?.GenericArguments.Single().FullName == "System.Boolean",
                    "NANDFixes " + version + " config key/default mismatch for " + rule.Key);
            }
        }

        var fish = ModCatalog.FindRule(ModCatalog.NandFixesGuid, "", "Rotten albacore fix");
        var rope = ModCatalog.FindRule(ModCatalog.NandFixesGuid, "", "Mooring Rope Fix");
        foreach (var version in new[] { new Version(1, 4, 4), new Version(1, 5, 0) })
            Assert(ModCatalog.RemovedSetting(fish, version) == (version.Minor == 5) &&
                ModCatalog.RemovedSetting(rope, version) == (version.Minor == 4), "wrong config keys for " + version);

        using var plugin = Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var behaviour = plugin.MainModule.GetType(coop.FullName);
        bool Calls(Mono.Cecil.MethodDefinition method, string type, string name) =>
            method.HasBody && method.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MethodReference call &&
                call.DeclaringType.Name == type && call.Name == name);
        Assert(behaviour.Methods.Any(m => m.Name.Contains("<Start>") && Calls(m, "NandFixesCompat", "Install")),
            "late vendor plugins must be installed after Chainloader Awake");
        var carry = plugin.MainModule.GetType("SailwindCoop.Sync.MooringCarryPatches");
        Assert(carry.Methods.All(m => !Calls(m, "Rigidbody", "set_isKinematic")) &&
            carry.Methods.Any(m => m.Name == "FindDropBollard" && Calls(m, "NandFixesCompat", "get_MaxTensionFix")) &&
            carry.Methods.Any(m => m.Name == "ReturnRope" && Calls(m, "PickupableBoatMooringRope", "ResetRopePos")),
            "overextended return must never leave the next holder a kinematic end");
        var anchor = plugin.MainModule.GetType(adapter.FullName).Methods.Single(m => m.Name == "BeforeAnchorLength");
        Assert(anchor.Body.Instructions.Any(i => i.Operand is Mono.Cecil.MemberReference f &&
            f.DeclaringType.Name == "GameState" && f.Name == "justStarted") &&
            Calls(anchor, "AnchorSync", "SuppressPhysics") && Calls(anchor, "SessionGateway", "SimulatesBoat"),
            "anchor must respect native startup and simulation ownership");

        string path = Path.Combine(Path.GetTempPath(), "sail-nand-" + Guid.NewGuid().ToString("N") + ".cfg");
        try
        {
            // Same duplicate, orphan and malformed values as the Dedicated manifest fixture.
            File.WriteAllText(path, "[]\nTrade Fix = true\nTrade Fix = false\ntrade fix = true\n" +
                "map fix = false\nCrane Fix = false\nCrane Fix = invalid\n");
            var raw = new ConfigFile(path, false) { SaveOnConfigSet = false };
            Assert(!raw.Bind("", "Trade Fix", true, "test").Value &&
                raw.Bind("", "Map Fix", true, "test").Value && raw.Bind("", "Crane Fix", true, "test").Value,
                "BepInEx must use the last exact key and fall back to the bound default on invalid input");
            File.Delete(path);
            var config = new ConfigFile(path, false);
            var rules = ModCatalog.SimulationSettings.Where(r => r.Guid == ModCatalog.NandFixesGuid).ToArray();
            Assert(rules.Length == 11 && rules.All(r => r.Section == ""), "unexpected NANDFixes schema");
            foreach (var rule in rules) config.Bind("", rule.Key, true, "test");
            config.Save();
            Assert(File.ReadAllLines(path).Contains("[]"), "BepInEx did not write the empty section");
            var loaded = new ConfigFile(path, false);
            foreach (var rule in rules)
            {
                var key = new ConfigDefinition(rule.Section, rule.Key);
                loaded.Bind(rule.Section, rule.Key, false, "test");
                Assert(loaded.ContainsKey(key) && bool.Parse(loaded[key].GetSerializedValue()),
                    "empty-section BepInEx lookup failed: " + rule.Key);
            }
        }
        finally { File.Delete(path); }
    });
}
