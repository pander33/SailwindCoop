using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using C = HarmonyLib.CodeInstruction;
using R = System.Reflection.Emit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunAnchorCompatibilityTests(string[] args)
    {
        Test("Shipyard permits only the edited, locally simulated co-op anchor; pier preview preserves all anchors",
            VerifyAnchorShipyardPolicy);
        Test("The shipyard branch suppresses only the rejected anchor's native diagnostic and reset",
            VerifyAnchorShipyardBranch);
        Test("Both dynamic clone paths retain a body-owned anchor attachment through wake-up",
            VerifyClonedAnchorSupport);
        Test("Native Anchor reset shape and exclusive caller match the shipped game snapshot",
            () => VerifyNativeAnchorSnapshot(args));
        string crew = Environment.GetEnvironmentVariable("SAILWIND_VCREW043_PLUGIN");
        if (!string.IsNullOrEmpty(crew))
            Test("Virtual Crew 0.4.3: shipped transpiler and native anchor shipyard gate compose in either order",
                () => VerifyVirtualCrewAnchorChain(crew));
    }

    private static void VerifyVirtualCrewAnchorChain(string crew)
    {
        WithRuntimeAssembly(plugin =>
        {
            var game = Assembly.LoadFrom(GameAssemblyPath());
            var vendor = Assembly.LoadFrom(crew).GetType("SailwindVirtualCrew.LetShipsUnderOrdersLieAtAnchor", true);
            const BindingFlags members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            var anchor = game.GetType("Anchor", true);
            var native = anchor.GetMethod("ExtraFixedUpdate", members);
            var yard = game.GetType("GameState", true).GetField("currentShipyard", members);
            var reset = anchor.GetMethod("ResetAnchor", members);
            var patches = plugin.GetType("SailwindCoop.Sync.AnchorPatches", true);
            var allow = patches.GetMethod("PreShipyardReset", members);
            var gate = patches.GetMethod("GuardShipyardResetBranch", members);
            var heldBy = vendor.GetMethod("HeldBy", members);
            var transpiler = vendor.GetMethod("Transpiler", members);
            List<C> Original() => HarmonyLib.PatchProcessor.GetOriginalInstructions(native).ToList();
            List<C> Crew(IEnumerable<C> code) => ((IEnumerable<C>)transpiler.Invoke(null, new object[]{code})).ToList();
            List<C> Coop(IEnumerable<C> code) => ((IEnumerable<C>)gate.Invoke(null, new object[]{code})).ToList();
            var raw = Original();
            int start = raw.FindIndex(i=>Equals(i.operand, AnchorShipyardBranch.ResetLog));
            var log = (MethodInfo)raw[start+1].operand;
            Assert(start>=11 && Equals(raw[start-11].operand, yard), "installed native anchor branch");
            var withCrew = Crew(raw);
            int index = withCrew.FindIndex(i=>Equals(i.operand, AnchorShipyardBranch.ResetLog));
            Assert(withCrew.Count == raw.Count+2 && index == start+2 &&
                Equals(withCrew[index-13].operand,yard) && withCrew[index-12].opcode==R.OpCodes.Ldarg_0 &&
                withCrew[index-11].opcode==R.OpCodes.Call && Equals(withCrew[index-11].operand,heldBy),
                "real vendor inserts exactly its current-shipyard filter pair");
            void Verify(List<C> chain, List<C> input)
            {
                int guard=chain.FindIndex(i=>Equals(i.operand,allow));
                int nativeLog=chain.FindIndex(i=>Equals(i.operand,AnchorShipyardBranch.ResetLog));
                Assert(chain.Count==input.Count+3 && guard==nativeLog-2 && Equals(chain[guard+1].operand,chain[guard-2].operand) &&
                    chain.Where((i,n)=>n<guard-1 || n>guard+1).SequenceEqual(input) &&
                    chain.Count(i=>Equals(i.operand,heldBy))==1 && chain.Count(i=>Equals(i.operand,reset))==1,
                    "only the new conditional guard changes the vendor-and-native chain");
            }
            var crewFirst = AnchorShipyardBranch.AddGate(withCrew,yard,log,reset,allow);
            Verify(crewFirst,withCrew);
            Verify(Coop(withCrew), withCrew); // shipped plugin's actual Harmony wrapper
            // Prove the same result with Coop's transform scheduled before Virtual Crew.
            var coopFirst = Crew(Coop(raw));
            int coopGuard=coopFirst.FindIndex(i=>Equals(i.operand,allow));
            int crewGuard=crewFirst.FindIndex(i=>Equals(i.operand,allow));
            Assert(coopGuard==crewGuard && coopFirst.Select(i=>i.opcode).SequenceEqual(crewFirst.Select(i=>i.opcode)) &&
                coopFirst.Where(i=>i.operand is MemberInfo).Select(i=>i.operand)
                    .SequenceEqual(crewFirst.Where(i=>i.operand is MemberInfo).Select(i=>i.operand)),
                "supplier and Coop transforms commute without dropping either qualified guard");
            var unknown=withCrew.ToArray();
            unknown[index-11]=new C(R.OpCodes.Call,allow);
            try{ AnchorShipyardBranch.AddGate(unknown,yard,log,reset,allow); }
            catch(InvalidOperationException){ return; }
            throw new InvalidOperationException("unrecognized foreign yard filter accepted");
        });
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

    private sealed class AnchorBranchFixture
    {
        internal static bool Yard;
        internal static int ResetLogs, OtherLogs;
        internal bool Allowed;
        internal float Limit = 1;
        internal int Gates, Resets, Physics;
        internal static bool IsPresent(bool value) => value;
        internal static void Log(object value)
        {
            if (Equals(value, AnchorShipyardBranch.ResetLog)) ResetLogs++;
            else OtherLogs++;
        }
        internal static bool Allow(AnchorBranchFixture anchor)
        {
            anchor.Gates++;
            return anchor.Allowed;
        }
        internal float ReadLimit() => Limit;
        internal static float ReadLimitAgain(ref float value) => value;
        internal void Reset() => Resets++;
        internal void ContinuePhysics() => Physics++;
    }

    private static void VerifyAnchorShipyardBranch()
    {
        const BindingFlags members = BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic;
        var fixture = typeof(AnchorBranchFixture);
        MethodInfo Method(string name) => fixture.GetMethod(name, members);
        var yard = fixture.GetField(nameof(AnchorBranchFixture.Yard), members);
        var log = Method(nameof(AnchorBranchFixture.Log));
        var reset = Method(nameof(AnchorBranchFixture.Reset));
        var allow = Method(nameof(AnchorBranchFixture.Allow));
        var run = new R.DynamicMethod("AnchorBranchRun", typeof(void), new[] { fixture }, typeof(Program), true);
        var emitter = run.GetILGenerator();
        var continuation = emitter.DefineLabel();
        var noYardContinuation = emitter.DefineLabel();
        var local = emitter.DeclareLocal(typeof(float));
        var branch = new[]
        {
            new C(R.OpCodes.Ldsfld, yard),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.IsPresent))),
            new C(R.OpCodes.Brfalse_S, noYardContinuation),
            new C(R.OpCodes.Ldarg_0),
            new C(R.OpCodes.Ldfld, fixture.GetField(nameof(AnchorBranchFixture.Limit), members)),
            new C(R.OpCodes.Callvirt, Method(nameof(AnchorBranchFixture.ReadLimit))),
            new C(R.OpCodes.Stloc_0),
            new C(R.OpCodes.Ldloca_S, local),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.ReadLimitAgain))),
            new C(R.OpCodes.Ldc_R4, 0.01f),
            new C(R.OpCodes.Ble_Un_S, continuation),
            new C(R.OpCodes.Ldstr, AnchorShipyardBranch.ResetLog),
            new C(R.OpCodes.Call, log),
            new C(R.OpCodes.Ldarg_0),
            new C(R.OpCodes.Call, reset),
            new C(R.OpCodes.Ldarg_0),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.ContinuePhysics))),
            new C(R.OpCodes.Ldstr, "unrelated physics diagnostic"),
            new C(R.OpCodes.Call, log),
            new C(R.OpCodes.Ret)
        };
        // HarmonyX's Prepare allocates labels per branch even for the same Cecil target.
        branch[15].labels.Add(continuation);
        branch[15].labels.Add(noYardContinuation);
        var changed = AnchorShipyardBranch.AddGate(branch, yard, log, reset, allow);
        Assert(changed.Count == branch.Length + 3 &&
               changed.Where((instruction, index) => index < 11 || index > 13).SequenceEqual(branch),
            "exactly one branch is inserted; every native instruction and label is preserved");
        foreach (var instruction in changed)
        {
            foreach (var label in instruction.labels) emitter.MarkLabel(label);
            var code = instruction.opcode;
            switch (instruction.operand)
            {
                case FieldInfo field: emitter.Emit(code, field); break;
                case MethodInfo method: emitter.Emit(code, method); break;
                case string label: emitter.Emit(code, label); break;
                case float length: emitter.Emit(code, length); break;
                case R.Label label: emitter.Emit(code, label); break;
                case R.LocalBuilder slot: emitter.Emit(code, slot); break;
                case null: emitter.Emit(code); break;
                default: throw new InvalidOperationException("Unexpected fixture operand.");
            }
        }

        var fixedUpdate = (Action<AnchorBranchFixture>)run.CreateDelegate(typeof(Action<AnchorBranchFixture>));
        AnchorBranchFixture.ResetLogs = AnchorBranchFixture.OtherLogs = 0;
        var anchor = new AnchorBranchFixture();
        AnchorBranchFixture.Yard = true;
        for (int i = 0; i < 10; i++) fixedUpdate(anchor);
        Assert(anchor.Resets == 0 && AnchorBranchFixture.ResetLogs == 0 && anchor.Gates == 10 &&
               anchor.Physics == 10 && AnchorBranchFixture.OtherLogs == 10, "a foreign deployed anchor remains silent without skipping physics");
        anchor.Allowed = true;
        fixedUpdate(anchor);
        Assert(anchor.Resets == 1 && AnchorBranchFixture.ResetLogs == 1 && anchor.Gates == 11 &&
               anchor.Physics == 11 && AnchorBranchFixture.OtherLogs == 11, "permitted reset keeps the native log and physics");
        anchor.Limit = 0;
        fixedUpdate(anchor);
        AnchorBranchFixture.Yard = false;
        anchor.Limit = 1;
        fixedUpdate(anchor);
        Assert(anchor.Resets == 1 && AnchorBranchFixture.ResetLogs == 1 && anchor.Gates == 11 &&
               anchor.Physics == 13 && AnchorBranchFixture.OtherLogs == 13, "no yard or no rope skips the gate and keeps the rest of the step");

        void ExpectRejected(C[] unknown)
        {
            try { AnchorShipyardBranch.AddGate(unknown, yard, log, reset, allow); }
            catch (InvalidOperationException) { return; }
            throw new InvalidOperationException("Changed native instructions must not be partially patched.");
        }
        ExpectRejected(branch.Take(13).Concat(new[] { new C(R.OpCodes.Nop) }).Concat(branch.Skip(13)).ToArray());
        var wrongTarget = (C[])branch.Clone();
        wrongTarget[10] = new C(R.OpCodes.Ble_Un_S, emitter.DefineLabel());
        ExpectRejected(wrongTarget);
        var wrongYardTarget = (C[])branch.Clone();
        wrongYardTarget[2] = new C(R.OpCodes.Brfalse_S, emitter.DefineLabel());
        ExpectRejected(wrongYardTarget);
        var extraReset = branch.Concat(new[] { new C(R.OpCodes.Call, reset) }).ToArray();
        ExpectRejected(extraReset);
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
            Assert(Calls(prepare, "get_activeInHierarchy") && parent >= 0 && parent < connect &&
                   connect < bodyPoint && bodyPoint < point && Calls(prepare, "ResetSaveableFlags"),
                "anchor comes from an inactive clone; bind the new body before reading its possibly automatic anchor point");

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
            Assert(Calls(patches.Methods.Single(m => m.Name == "PrePhysics"), "SuppressPhysics") &&
                   Calls(patches.Methods.Single(m => m.Name == "GuardShipyardResetBranch"), "AddGate") &&
                   Calls(patches.Methods.Single(m => m.Name == "PostAwake"), "PinHawseConnectedAnchor") &&
                   Calls(patches.Methods.Single(m => m.Name == "PreRopeEnable"), "PinHawseConnectedAnchor"),
                "the exact branch matcher is used; PostAwake and PreRopeEnable pin the hawse connectedAnchor; existing remote/carried physics remains separate");
            var anchorSync = plugin.MainModule.Types.Single(t => t.Name == "AnchorSync");
            var pinHawse = anchorSync.Methods.Single(m => m.Name == "PinHawseConnectedAnchor");
            Assert(Calls(pinHawse, "set_autoConfigureConnectedAnchor") && Calls(pinHawse, "set_connectedAnchor"),
                "PinHawseConnectedAnchor disables autoConfigureConnectedAnchor and writes back connectedAnchor");
            var boatSync = plugin.MainModule.Types.Single(t => t.Name == "BoatSync");
            Assert(Calls(boatSync.Methods.Single(m => m.Name == "SnapDetachedAnchorIfStretched"), "PinHawseConnectedAnchor") &&
                   Calls(builder.Methods.Single(m => m.Name == "ApplyVesselPoseAndAnchor"), "PinHawseConnectedAnchor") &&
                   Calls(builder.Methods.Single(m => m.Name == "EnsurePrototypeCaptured"), "PinHawseConnectedAnchor") &&
                   Calls(builder.Methods.Single(m => m.Name == "CloneTemplateCore"), "PinHawseConnectedAnchor"),
                "prototype capture, template clone, pose reset, and stretch snap pin connectedAnchor before reading it");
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
            var native = fixedStep.Body.Instructions.ToList();
            int start = native.FindIndex(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, AnchorShipyardBranch.ResetLog));
            Assert(start >= 11 && start + 4 < native.Count &&
                   native[start - 11].OpCode == OpCodes.Ldsfld &&
                   native[start - 11].Operand is FieldReference yard && yard.FullName == "Shipyard GameState::currentShipyard" &&
                   (native[start - 9].OpCode == OpCodes.Brfalse || native[start - 9].OpCode == OpCodes.Brfalse_S) &&
                   Equals(native[start - 9].Operand, native[start + 4]) &&
                   native[start - 2].OpCode == OpCodes.Ldc_R4 && Equals(native[start - 2].Operand, 0.01f) &&
                   (native[start - 1].OpCode == OpCodes.Ble_Un || native[start - 1].OpCode == OpCodes.Ble_Un_S) &&
                   Equals(native[start - 1].Operand, native[start + 4]) &&
                   native[start + 1].OpCode == OpCodes.Call && native[start + 1].Operand is MethodReference log &&
                   log.FullName == "System.Void UnityEngine.Debug::Log(System.Object)" &&
                   native[start + 2].OpCode == OpCodes.Ldarg_0 && native[start + 3].OpCode == OpCodes.Call &&
                   native[start + 3].Operand is MethodReference resetCall && resetCall.FullName == reset.FullName,
                "the installed native yard/log/reset branch and its continuation match the exact runtime matcher");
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
