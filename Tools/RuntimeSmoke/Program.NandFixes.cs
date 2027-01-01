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
            foreach (string name in new[] { "_loadingDedicatedStagedWorld", "_loadedDedicatedWorldCopy", "_fastReconnectInFlight" })
            {
                var field = coop.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
                field.SetValue(scene, true);
                int count = NandFixture.Originals;
                NandFixture.Native();
                Assert(NandFixture.Postfixes == 1 && NandFixture.Originals == count + 1, "co-op ownership lost during " + name);
                field.SetValue(scene, false);
            }
            NandFixture.Native();
            Assert(NandFixture.Postfixes == 2 && NandFixture.Originals == 3, "vendor did not resume in solo");
        }
        finally
        {
            instance.SetValue(null, old);
            harmony.UnpatchSelf();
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
