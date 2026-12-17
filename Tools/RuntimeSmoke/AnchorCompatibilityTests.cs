using System;
using System.Collections.Generic;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunAnchorCompatibilityTests(string[] args)
    {
        Test("Shipyard permits only the edited, locally simulated co-op anchor; pier preview preserves all anchors",
            VerifyAnchorShipyardPolicy);
        Test("Both dynamic clone paths retain a body-owned anchor attachment through wake-up",
            VerifyClonedAnchorSupport);
        Test("Native Anchor reset shape and exclusive caller match the shipped game snapshot",
            () => VerifyNativeAnchorSnapshot(args));
    }

    private static void VerifyAnchorShipyardPolicy()
    {
        var run = AnchorShipyardResetDecision.RunNative;
        var skip = AnchorShipyardResetDecision.Ignore;
        var unknown = AnchorShipyardResetDecision.UnresolvedHull;
        void Expect(string context, AnchorShipyardResetDecision expected, bool coop, bool yard, bool pier,
            bool? sameBody, bool simulates, bool held = false)
            => Assert(AnchorShipyardPolicy.Decide(coop, yard, pier, sameBody, simulates, held) == expected, context);

        Expect("solo stays vanilla", run, false, true, true, false, false, true);
        Expect("no active yard stays vanilla", run, true, false, false, null, false);
        Expect("ordinary yard, same hull, owner", run, true, true, false, true, true);
        Expect("ordinary yard, same hull, replica", skip, true, true, false, true, false);
        Expect("ordinary yard, other hull, owner", skip, true, true, false, false, true);
        Expect("ordinary yard, other hull, replica", skip, true, true, false, false, false);
        Expect("pier, same hull, owner", skip, true, true, true, true, true);
        Expect("pier, same hull, replica", skip, true, true, true, true, false);
        Expect("pier, other hull, owner", skip, true, true, true, false, true);
        Expect("pier, other hull, replica", skip, true, true, true, false, false);
        Expect("held or attached, ordinary yard, owner", skip, true, true, false, true, true, true);
        Expect("unresolved hull at pier", unknown, true, true, true, null, true);
        Expect("unresolved hull at ordinary yard", unknown, true, true, false, null, true);
    }

    private static void VerifyClonedAnchorSupport()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var builder = plugin.MainModule.Types.Single(t => t.Name == "DynamicBoatCloneManager");
            var support = builder.Methods.Single(m => m.Name == "CreateClonedAnchorSupport");
            var prepare = builder.Methods.Single(m => m.Name == "PrepareClonedAnchor");
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference called && called.Name == name);

            Assert(new[] { "get_activeInHierarchy", "get_childCount", "get_name", "GetComponents", "DestroyImmediate",
                           "SetParent", "set_localPosition", "set_localRotation", "set_localScale" }
                       .All(name => Calls(support, name)) &&
                   !Calls(support, "AddComponent") && !Calls(support, "ResetSaveableFlags"),
                "only an empty copied support is pruned; the new support is an identity Transform, not a saveable");
            var setup = prepare.Body.Instructions.ToList();
            int bodyPoint = NativeAnchorCallIndex(setup, "get_connectedAnchor");
            int parent = NativeAnchorCallIndex(setup, "SetParent");
            int point = NativeAnchorCallIndex(setup, "set_localPosition");
            int connect = NativeAnchorCallIndex(setup, "set_connectedBody");
            Assert(Calls(prepare, "get_activeInHierarchy") && bodyPoint >= 0 && bodyPoint < parent &&
                   parent < point && point < connect && Calls(prepare, "ResetSaveableFlags"),
                "anchor comes from an inactive clone, capturing its connection and setting its hull-local pose before wake-up");

            foreach (string name in new[] { "CloneFromPrototype", "CloneTemplateCore" })
            {
                var method = builder.Methods.Single(m => m.Name == name);
                var il = method.Body.Instructions.ToList();
                int make = NativeAnchorCallIndex(il, "CreateClonedAnchorSupport");
                int bind = NativeAnchorCallIndex(il, "PrepareClonedAnchor");
                int register = NativeAnchorCallIndex(il, "RegisterHorizonInSwitcher");
                int awake = il.FindLastIndex(register, i => i.Operand is MethodReference c && c.Name == "SetActive");
                int catchStart = method.Body.ExceptionHandlers.Where(h => h.HandlerType == ExceptionHandlerType.Catch)
                    .Max(h => il.IndexOf(h.HandlerStart));
                Assert(make >= 0 && make < bind && bind < awake && awake < register && register < catchStart,
                    name + " prepares and attaches before the hull becomes active");
                Assert(il.Take(catchStart).All(i => !(i.Operand is MethodReference c) || c.Name != "Destroy"),
                    name + " never schedules retained support removal on success; hull/anchor failure cleanup remains");
                Assert(il.Skip(catchStart).Count(i => i.Operand is MethodReference c && c.Name == "Destroy") >= 3,
                    name + " retains cleanup of the possibly detached anchor, any walk mesh, and hull/support");
            }
            var destroyClone = builder.Methods.Single(m => m.Name == "DestroyCloneEntry");
            Assert(destroyClone.Body.Instructions.Count(i => i.Operand is MethodReference c && c.Name == "Destroy") >= 3,
                "normal clone removal retains explicit anchor/walk/root destruction paths");

            var patches = plugin.MainModule.Types.Single(t => t.Name == "AnchorPatches");
            var guard = patches.Methods.Single(m => m.Name == "PreShipyardReset");
            Assert(new[] { "GetCurrentBoat", "get_connectedBody", "get_PierEditor", "SimulatesBoat", "IsCarried", "IsAttached", "Decide" }
                       .All(name => Calls(guard, name)) &&
                   guard.Body.Instructions.All(i => !(i.Operand is FieldReference f && f.Name == "currentShipyard") ||
                       (i.OpCode == OpCodes.Ldsfld || i.OpCode == OpCodes.Ldsflda)),
                "guard observes the native yard, attached body, and authority without modifying global simulation state");
            Assert(Calls(patches.Methods.Single(m => m.Name == "PrePhysics"), "SuppressPhysics"),
                "the existing remote/carried physics path remains separate");
        }
    }

    private static int NativeAnchorCallIndex(List<Instruction> il, string name)
        => il.FindIndex(i => i.Operand is MethodReference call && call.Name == name);

    private static void VerifyNativeAnchorSnapshot(string[] args)
    {
        string selected = Environment.GetEnvironmentVariable("SAILWINDCOOP_SMOKE_COMPAT_GAME");
        string path = string.IsNullOrEmpty(selected) || !args.Contains("--anchor-compat-only")
            ? GameAssemblyPath() : selected;
        using (var pack = AssemblyDefinition.ReadAssembly(path))
        {
            var anchor = pack.MainModule.GetType("Anchor");
            var wake = anchor.Methods.Single(m => m.Name == "Awake");
            var fixedStep = anchor.Methods.Single(m => m.Name == "ExtraFixedUpdate");
            Assert(wake.Body.Instructions.Count(i => i.Operand is MethodReference c && c.Name == "get_parent") >= 3,
                "native Anchor.Awake moves out of the three-level hull hierarchy");
            var declaredReset = anchor.Methods.Where(m => m.Name == "ResetAnchor").ToArray();
            if (args.Contains("--legacy-anchor")) Assert(declaredReset.Length == 0, "legacy snapshot unexpectedly declares the new private reset");
            if (args.Contains("--hotfix-anchor")) Assert(declaredReset.Length == 1, "hotfix snapshot is missing the new private reset");
            if (declaredReset.Length == 0)
            {
                Assert(!anchor.Fields.Any(f => f.Name == "initialParent" || f.Name == "initialBoatLocalPos"),
                    "only older anchors without the retained attachment omit the private reset");
                return;
            }

            var reset = declaredReset.Single();
            Assert(reset.IsPrivate && !reset.IsStatic && !reset.HasGenericParameters && reset.Parameters.Count == 0 &&
                   reset.ReturnType.FullName == "System.Void", "Anchor.ResetAnchor is an exact private parameterless void method");
            var callers = NativeAnchorTypes(pack.MainModule.Types).SelectMany(t => t.Methods)
                .Where(m => m.HasBody).SelectMany(m => m.Body.Instructions
                    .Where(i => i.Operand is MethodReference c && c.FullName == reset.FullName).Select(i => m)).ToArray();
            Assert(callers.Length == 1 && callers[0] == fixedStep &&
                   fixedStep.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "currentShipyard") &&
                   fixedStep.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == "set_connectedMassScale"),
                "the private reset is only invoked by the yard branch of ExtraFixedUpdate");
            var wakeIl = wake.Body.Instructions.ToList();
            int parentField = wakeIl.FindIndex(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "initialParent");
            int localField = wakeIl.FindIndex(i => i.OpCode == OpCodes.Stfld && i.Operand is FieldReference f && f.Name == "initialBoatLocalPos");
            int reparent = NativeAnchorCallIndex(wakeIl, "set_parent");
            Assert(parentField >= 0 && localField >= 0 && parentField < reparent && localField < reparent &&
                   reset.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "initialParent") &&
                   reset.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference f && f.Name == "initialBoatLocalPos"),
                "reset uses exactly the Transform and local position captured before Awake detaches the anchor");
        }
    }

    private static IEnumerable<TypeDefinition> NativeAnchorTypes(IEnumerable<TypeDefinition> types)
    {
        foreach (TypeDefinition type in types)
        {
            yield return type;
            foreach (TypeDefinition nested in NativeAnchorTypes(type.NestedTypes))
                yield return nested;
        }
    }
}
