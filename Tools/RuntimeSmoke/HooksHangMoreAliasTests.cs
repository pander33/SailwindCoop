using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static class HooksHangMoreAliasTests
{
    internal static void Run(Action<string, Action> test)
    {
        test(nameof(TestHookBaselineKeepsCloneAliases), TestHookBaselineKeepsCloneAliases);
    }

    private static void TestHookBaselineKeepsCloneAliases()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var hhm = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Sync.HooksHangMoreCompat");
            var onRemote = hhm.Methods.Single(m => m.Name == "OnRemoteAttachment");
            var resetBonds = hhm.Methods.Single(m => m.Name == "ResetBonds");
            var reset = hhm.Methods.Single(m => m.Name == "Reset");
            var detachAll = hhm.Methods.Single(m => m.Name == "DetachEverything");
            var preAwake = hhm.Methods.Single(m => m.Name == "PreAnchorAwakeEnsureCloneOffset");

            Require(Calls(onRemote, "ResetBonds") && Calls(onRemote, "DetachEverything") &&
                !Calls(onRemote, "Reset") && !Calls(onRemote, "RemoveAll"),
                "OnRemoteAttachment(ClearAll) must reset bonds and detach without removing clone offset aliases");
            Require(Calls(resetBonds, "Clear") && !Calls(resetBonds, "RemoveAll") &&
                !ReadsField(resetBonds, "_attachedOffsetsField"),
                "ResetBonds must clear only bond state, timer, and guard without touching offset aliases");
            Require(WritesField(detachAll, "_applying") &&
                detachAll.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Finally),
                "DetachEverything must suppress reverse-send with _applying restored in finally");
            Require(Calls(reset, "ResetBonds") && Calls(reset, "RemoveAll"),
                "full session Reset must reset bonds and remove owned clone offset aliases");
            Require(Calls(preAwake, "EnsureAlias") &&
                preAwake.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Catch),
                "PreAnchorAwakeEnsureCloneOffset must isolate exceptions and delegate to CloneAnchorOffsetAliases.EnsureAlias");

            var coop = plugin.MainModule.Types.Single(t => t.FullName == "SailwindCoop.Runtime.CoopBehaviour");
            var teardown = coop.Methods.Single(m => m.Name == "TeardownSession");
            Require(Calls(teardown, "SailwindCoop.Sync.HooksHangMoreCompat", "Reset"),
                "CoopBehaviour.TeardownSession must keep calling full HooksHangMoreCompat.Reset");
        }

        const string suffix = "_CoopClone_";
        var aliases = new CloneAnchorOffsetAliases();
        var baseOffsetM = new TestOffset("anchor_M");
        var baseOffsetA = new TestOffset("anchor_A");
        var foreignOffset = new TestOffset("foreign_mod");
        var overrideOffset = new TestOffset("anchor_M"); // distinct object with identical data

        var dict = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["anchor_M"] = baseOffsetM,
            ["anchor_A"] = baseOffsetA,
            ["anchor_M_CoopClone_99"] = foreignOffset, // pre-existing foreign key
        };

        // Add own clone aliases (plain base + "(Clone)" base) and attempt pre-existing foreign key.
        Require(aliases.EnsureAlias(dict, "anchor_M_CoopClone_1", suffix), "own clone alias must be inserted");
        Require(aliases.EnsureAlias(dict, "anchor_A(Clone)_CoopClone_2", suffix), "clone-suffixed base alias must be inserted");
        Require(aliases.EnsureAlias(dict, "anchor_M_CoopClone_3", suffix), "second own clone alias must be inserted");
        Require(!aliases.EnsureAlias(dict, "anchor_M_CoopClone_99", suffix), "pre-existing foreign key must not be overwritten or adopted");
        Require(!aliases.EnsureAlias(dict, "anchor_M", suffix), "non-clone anchor name must be ignored");
        Require(!aliases.EnsureAlias(dict, "unknown_CoopClone_4", suffix), "missing base key must not insert alias");
        Require(aliases.Count == 3 && ReferenceEquals(dict["anchor_M_CoopClone_1"], baseOffsetM) &&
            ReferenceEquals(dict["anchor_A(Clone)_CoopClone_2"], baseOffsetA) &&
            ReferenceEquals(dict["anchor_M_CoopClone_3"], baseOffsetM) &&
            ReferenceEquals(dict["anchor_M_CoopClone_99"], foreignOffset),
            "dictionary must contain our aliases and preserve the foreign key");

        // Two ClearAll baseline replays do not touch CloneAnchorOffsetAliases; aliases survive.
        for (int clearAll = 0; clearAll < 2; clearAll++)
        {
            Require(aliases.Count == 3 &&
                dict.ContainsKey("anchor_M_CoopClone_1") &&
                dict.ContainsKey("anchor_A(Clone)_CoopClone_2") &&
                dict.ContainsKey("anchor_M_CoopClone_3"),
                "ClearAll baseline must keep clone aliases alive");
        }

        // Repeated Awake on already-aliased clone and foreign key is a safe no-op.
        Require(!aliases.EnsureAlias(dict, "anchor_M_CoopClone_1", suffix), "repeated Awake must not re-add existing alias");
        Require(!aliases.EnsureAlias(dict, "anchor_M_CoopClone_99", suffix), "repeated Awake must not adopt foreign key");
        Require(aliases.Count == 3, "repeated Awake must keep exact tracking count");

        // Third-party mod overrides one of our alias entries with a new value instance.
        dict["anchor_M_CoopClone_3"] = overrideOffset;

        // First full teardown removes ONLY entries we inserted that still hold our exact value in the same dictionary.
        int getterCalls = 0;
        aliases.RemoveAll(() => { getterCalls++; return dict; });
        Require(getterCalls == 1 && aliases.Count == 0, "teardown must query dictionary once and clear tracking");
        Require(!dict.ContainsKey("anchor_M_CoopClone_1") && !dict.ContainsKey("anchor_A(Clone)_CoopClone_2"),
            "owned unchanged aliases must be removed on session teardown");
        Require(ReferenceEquals(dict["anchor_M"], baseOffsetM) && ReferenceEquals(dict["anchor_A"], baseOffsetA),
            "vanilla base entries must remain intact");
        Require(ReferenceEquals(dict["anchor_M_CoopClone_99"], foreignOffset),
            "pre-existing foreign key must remain intact");
        Require(ReferenceEquals(dict["anchor_M_CoopClone_3"], overrideOffset),
            "later mod override must not be removed on teardown");

        // Second teardown is idempotent and does not touch the dictionary or reflection getter.
        aliases.RemoveAll(() => { getterCalls++; return dict; });
        Require(getterCalls == 1 && aliases.Count == 0 &&
            ReferenceEquals(dict["anchor_M_CoopClone_3"], overrideOffset) &&
            ReferenceEquals(dict["anchor_M_CoopClone_99"], foreignOffset),
            "double teardown must be a no-op");

        // Swapped dictionary instance: must not remove from a different dictionary, but still clears tracking.
        Require(aliases.EnsureAlias(dict, "anchor_M_CoopClone_5", suffix) && aliases.Count == 1,
            "fresh alias before dictionary swap");
        var replacedDict = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["anchor_M_CoopClone_5"] = baseOffsetM
        };
        aliases.RemoveAll(() => replacedDict);
        Require(aliases.Count == 0 && ReferenceEquals(replacedDict["anchor_M_CoopClone_5"], baseOffsetM),
            "teardown must never delete keys from a different dictionary instance");
        dict.Remove("anchor_M_CoopClone_5");

        // Reflection exception during teardown must be swallowed, reported, and still clear tracking in finally.
        Require(aliases.EnsureAlias(dict, "anchor_M_CoopClone_6", suffix) && aliases.Count == 1,
            "fresh alias before reflection failure");
        Exception reported = null;
        aliases.RemoveAll(() => throw new InvalidOperationException("reflection fault"), err => reported = err);
        Require(reported is InvalidOperationException && aliases.Count == 0,
            "reflection fault during teardown must be reported and still clear own tracking in finally");
    }

    private sealed class TestOffset
    {
        internal readonly string Label;
        internal TestOffset(string label) => Label = label;
    }

    private static bool Calls(MethodDefinition m, string name) => m.HasBody &&
        m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);

    private static bool Calls(MethodDefinition m, string declaringType, string name) => m.HasBody &&
        m.Body.Instructions.Any(i => i.Operand is MethodReference call &&
            call.DeclaringType.FullName == declaringType && call.Name == name);

    private static bool ReadsField(MethodDefinition m, string name) => m.HasBody &&
        m.Body.Instructions.Any(i => (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldfld) &&
            i.Operand is FieldReference f && f.Name == name);

    private static bool WritesField(MethodDefinition m, string name) => m.HasBody &&
        m.Body.Instructions.Any(i => (i.OpCode == OpCodes.Stsfld || i.OpCode == OpCodes.Stfld) &&
            i.Operand is FieldReference f && f.Name == name);

    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
