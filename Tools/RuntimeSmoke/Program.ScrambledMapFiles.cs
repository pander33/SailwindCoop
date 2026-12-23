using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using BepInEx.Configuration;
using HarmonyLib;
using System.Reflection;
using System.Runtime.Serialization;

internal static partial class Program
{
    private static void RunScrambledMapFiles()
    {
        Test("Scrambled Seas uses borrowed scene ownership for its native map file hooks", VerifyBorrowedScrambledMapFiles);
        Test("Scrambled Seas map saves retain modData, nesting, failures and true Solo settings", VerifyScrambledMapTransactions);
        Test("Scrambled Seas redirects only the exact released typed call", VerifyScrambledMapCallSites);
    }

    private static void VerifyBorrowedScrambledMapFiles() => WithRuntimeAssembly(assembly =>
        WithPluginLog(assembly, new List<string>(), () =>
        {
            const BindingFlags hidden = BindingFlags.Static | BindingFlags.NonPublic;
            var compat = assembly.GetType("SailwindCoop.Sync.ScrambledSeasCompat", true);
            var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var instance = coopType.GetProperty("Instance");
            object previous = instance.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            void Flag(string name, object value) => coopType.GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(coop, value);
            bool Export() => (bool)compat.GetMethod("AllowExport", hidden).Invoke(null, null);
            try
            {
                instance.SetValue(null, coop);
                Flag("_loadedDedicatedWorldCopy", true);
                Assert(!Export(), "the native JSON exporter must not write from a retained WorldServer guest scene");
                Flag("_loadedDedicatedWorldCopy", false);
                Flag("_sessionIsDedicated", true);
                Assert(Export(), "a pending handshake does not appropriate the real Solo scene");
                Flag("_sessionIsDedicated", false);
                Flag("_loadingDedicatedStagedWorld", true);
                Assert(!Export(), "before publishing, a staged network load must protect local files");
                Flag("_loadingDedicatedStagedWorld", false);
                Flag("_dedicatedSlotSaved", true);
                var slot = assembly.GetType("SailwindCoop.Runtime.CoopSettingsLogic", false) ??
                    assembly.GetTypes().Single(t => t.Name == "CoopSettingsLogic");
                Flag("_dedicatedSavedTargetSlot", (int)slot.GetField("DedicatedCoopSaveSlot",
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic).GetRawConstantValue());
                Assert(!Export(), "exact reserved coop slot protects the interval before Ready");
                Flag("_bubbleStayInOwnWorld", true);
                Assert(Export(), "an explicitly preserved Embedded native slot is not a borrowed map");
                Flag("_bubbleStayInOwnWorld", false);
                Flag("_dedicatedSlotSaved", false);
                Flag("_discardDedicatedWorldOnLoadEnd", true);
                Assert(!Export(), "a failed or cancelled native load remains borrowed until discard");
                Flag("_discardDedicatedWorldOnLoadEnd", false);
                Flag("_expectedBorrowedTitle", new object());
                Assert(!Export(), "teardown remains borrowed until a fresh title confirms release");
                Flag("_expectedBorrowedTitle", null);
                Assert(Export(), "real Solo must retain its map exporter");
            }
            finally { instance.SetValue(null, previous); }
        }));

    private const BindingFlags MapStatic = BindingFlags.Static | BindingFlags.NonPublic;

    private static void VerifyScrambledMapTransactions() => WithRuntimeAssembly(assembly =>
        WithPluginLog(assembly, new List<string>(), () =>
        {
            var compat = assembly.GetType("SailwindCoop.Sync.ScrambledSeasCompat", true);
            var coopType = assembly.GetType("SailwindCoop.Runtime.CoopBehaviour", true);
            var instance = coopType.GetProperty("Instance");
            var previous = instance.GetValue(null);
            var coop = FormatterServices.GetUninitializedObject(coopType);
            var scene = coopType.GetField("_loadedDedicatedWorldCopy", BindingFlags.Instance | BindingFlags.NonPublic);
            var members = new[] { "_config", "_external", "_exportJson", "_writeMap", "_mapSaveSitesReady", "_mapFileDepth" }
                .Select(s => compat.GetField(s, MapStatic)).ToArray();
            var old = members.Select(f => f.GetValue(null)).ToArray();
            var path = Path.Combine(Path.GetTempPath(), "sailwind-scrambled-" + Guid.NewGuid().ToString("N") + ".cfg");
            var config = new ConfigFile(path, false) { SaveOnConfigSet = false };
            var xml = config.Bind("Settings", "ExternalSave", true, "test");
            var json = config.Bind("Settings", "saveCoordsToJSON", true, "test");
            var owned = new ScrambledSeas.ScrambledSeasSaveContainer();
            int innerWrites = 0, externalWrites = 0;
            bool throwInNative = false;
            var failure = new IOException("native serialization failed");
            Action<ScrambledSeas.ScrambledSeasSaveContainer, string> native = (value, name) =>
            {
                if (!ReferenceEquals(value, owned) || string.IsNullOrEmpty(name)) throw new Exception("changed arguments");
                if (throwInNative) throw failure;
                innerWrites++;
                if (xml.Value || json.Value) externalWrites++;
            };
            var enter = compat.GetMethod("BeforeLoad", MapStatic);
            var leave = compat.GetMethod("AfterLoad", MapStatic);
            var allow = compat.GetMethod("AllowExport", MapStatic);
            var write = compat.GetMethod("WriteMapData", MapStatic).MakeGenericMethod(owned.GetType());
            bool Export() => (bool)allow.Invoke(null, null);
            object Enter(out bool allowed)
            {
                object[] args = { null };
                allowed = (bool)enter.Invoke(null, args);
                return args[0];
            }
            void Leave(object s) => leave.Invoke(null, new[] {s});
            void Save(string key) => write.Invoke(null, new[] {(object)owned, key});
            try
            {
                instance.SetValue(null, coop);
                members[0].SetValue(null, config); members[1].SetValue(null, xml); members[2].SetValue(null, json);
                members[3].SetValue(null, native); members[4].SetValue(null, true); members[5].SetValue(null, 0);
                config.SaveOnConfigSet = true;
                var solo = Enter(out bool run);
                Assert(run && solo == null && xml.Value && json.Value && config.SaveOnConfigSet && Export(), "Solo load untouched");
                Save("ScrambledSeas");
                Assert(innerWrites == 1 && externalWrites == 1, "Solo serializes and may export");
                scene.SetValue(coop, true);
                Save("unrelated");
                Assert(innerWrites == 2 && externalWrites == 2, "another name passes through unchanged");
                Save("ScrambledSeas");
                Assert(innerWrites == 3 && externalWrites == 2 && xml.Value && json.Value && config.SaveOnConfigSet,
                    "standalone native Move/SaveModData still serializes its exact input but cannot write personal files");
                throwInNative = true;
                try { Save("ScrambledSeas"); throw new Exception("native failure swallowed"); }
                catch (TargetInvocationException e) { Assert(ReferenceEquals(e.InnerException, failure), "propagate unchanged vendor exception"); }
                throwInNative = false;
                Assert(xml.Value && json.Value && config.SaveOnConfigSet, "restore after native exception");

                var outer = Enter(out run);
                Assert(run && outer != null && !xml.Value && !json.Value && !config.SaveOnConfigSet && !Export(), "borrowed load settings");
                var inner = Enter(out run);
                Assert(run && inner != null, "nested load remains in scope");
                scene.SetValue(coop, false);
                Save("ScrambledSeas");
                Leave(inner); Leave(inner);
                Assert(!xml.Value && !json.Value && !config.SaveOnConfigSet && !Export(), "outer frame still owns the file guard");
                Leave(outer); Leave(outer);
                Assert(xml.Value && json.Value && config.SaveOnConfigSet && Export(), "true Solo recovers immediately after outer finalizer");

                scene.SetValue(coop, true);
                // One subscriber refuses the first temporary value; the actual BepInEx entries
                // have already been touched. Refuse only the vendor operation and restore all three.
                bool once = true;
                EventHandler reset = (sender, args) => { if (once && !xml.Value) { once = false; xml.Value = true; } };
                xml.SettingChanged += reset;
                try
                {
                    var partial = Enter(out run);
                    Assert(!run && partial == null && !once && xml.Value && json.Value && config.SaveOnConfigSet,
                        "failed partial acquisition must roll back and skip the vendor operation");
                }
                finally { xml.SettingChanged -= reset; }
                bool changedPolicy = false;
                EventHandler switchOn = (sender, args) =>
                {
                    if (changedPolicy || xml.Value) return;
                    changedPolicy = true;
                    config.SaveOnConfigSet = true;
                };
                xml.SettingChanged += switchOn;
                try
                {
                    var partial = Enter(out run);
                    Assert(!run && partial == null && changedPolicy && xml.Value && json.Value && config.SaveOnConfigSet &&
                        !File.Exists(path), "a re-entrant autosave change cannot persist temporary settings");
                }
                finally { xml.SettingChanged -= switchOn; }
                config.SaveOnConfigSet = false; json.Value = false;
                var mixed = Enter(out run);
                Leave(mixed); scene.SetValue(coop, false);
                Assert(run && xml.Value && !json.Value && !config.SaveOnConfigSet && Export(),
                    "mixed user settings restored exactly, not forced on");
                Assert(!File.Exists(path), "temporary protected settings never reached a config file");
            }
            finally
            {
                for (int i = 0; i < members.Length; i++) members[i].SetValue(null, old[i]);
                instance.SetValue(null, previous);
                if (File.Exists(path)) File.Delete(path);
            }
        }));

    private static void VerifyScrambledMapCallSites() => WithRuntimeAssembly(assembly =>
    {
        var compat = assembly.GetType("SailwindCoop.Sync.ScrambledSeasCompat", true);
        var release = new Guid("d1d836a8-4fd2-4a1c-a6e4-e28407bd149e");
        bool Known(Version v, Guid? id = null) =>
            (bool)compat.GetMethod("MapSaveRelease", MapStatic).Invoke(null, new object[] {v, id ?? release});
        Assert(Known(new Version(7,3,2)) && Known(new Version(7,3,2,0)) && !Known(new Version(7,3,1)) &&
            !Known(new Version(7,3,2,1)) && !Known(new Version(7,3,2), Guid.Empty) && !Known(null), "do not claim a save hook for another release");
        var helper = typeof(ScrambledSeas.SaveFileHelper);
        var data = typeof(ScrambledSeas.ScrambledSeasSaveContainer);
        var resolve = compat.GetMethod("ResolveMapSave", MapStatic);
        var native = (MethodInfo)resolve.Invoke(null, new object[] {helper, data});
        var oth = native.GetGenericMethodDefinition().MakeGenericMethod(typeof(string));
        var wrapper = compat.GetMethod("WriteMapData", MapStatic).MakeGenericMethod(data);
        var nativeField = compat.GetField("_mapSave", MapStatic);
        var wrapperField = compat.GetField("_mapSaveWrapper", MapStatic);
        var oldNative = nativeField.GetValue(null); var oldWrapper = wrapperField.GetValue(null);
        var rewrite = compat.GetMethod("ReplaceNativeMapSave", MapStatic);
        var nop = new CodeInstruction(OpCodes.Nop);
        try
        {
            nativeField.SetValue(null, native); wrapperField.SetValue(null, wrapper);
            var target = new CodeInstruction(OpCodes.Call, native);
            // Branch and exception metadata on the actual instruction must survive edge substitution.
            var dm = new DynamicMethod("test", typeof(void), Type.EmptyTypes);
            target.labels.Add(dm.GetILGenerator().DefineLabel());
            target.blocks.Add(new ExceptionBlock(ExceptionBlockType.BeginExceptionBlock));
            var other = new CodeInstruction(OpCodes.Call, oth);
            var key = new CodeInstruction(OpCodes.Ldstr, "ScrambledSeas");
            var program = new[] {other, nop, key, target};
            var replaced = ((IEnumerable<CodeInstruction>)rewrite.Invoke(null, new object[] {program})).ToArray();
            Assert(replaced.SequenceEqual(program) && Equals(replaced[0].operand, oth) && Equals(replaced[3].operand, wrapper) &&
                target.labels.Count == 1 && target.blocks.Count == 1, "preserve branch, EH and unrelated generic instantiation");
            void Refuse(IEnumerable<CodeInstruction> body)
            {
                try { rewrite.Invoke(null, new object[] {body}); throw new Exception("ambiguous body accepted"); }
                catch (TargetInvocationException e) { Assert(e.InnerException is InvalidOperationException, "reject unsupported IL shape"); }
            }
            Refuse(new[] {other, nop});
            Refuse(new[] {new CodeInstruction(OpCodes.Ldstr, "unrelated"), new CodeInstruction(OpCodes.Call, native)});
            var duplicate = new[] {key, new CodeInstruction(OpCodes.Call, native), key, new CodeInstruction(OpCodes.Call, native)};
            Refuse(duplicate);
            Assert(duplicate.Where(i => i.opcode == OpCodes.Call).All(i => Equals(i.operand, native)), "do not mutate before proving exactly one match");
        }
        finally { nativeField.SetValue(null, oldNative); wrapperField.SetValue(null, oldWrapper); }
    });
}


// Signature-only test doubles; no vendor source or map-generation code.
namespace ScrambledSeas
{
    internal sealed class ScrambledSeasSaveContainer { }
    internal static class SaveFileHelper
    {
        public static void Save<T>(T value, string name) { }
        public static void Save<T>(string name, T value, bool extra) { }
    }
}
