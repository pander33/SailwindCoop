using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using C = HarmonyLib.CodeInstruction;
using R = System.Reflection.Emit;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static readonly Guid Stable103Module = new Guid("4faf6eb3-f8f7-4713-af9c-79463d20a494");

    private static bool CallsStable103(MethodDefinition method, string target)
        => method.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == target);

    private static IEnumerable<TypeDefinition> Stable103Types(IEnumerable<TypeDefinition> types)
    {
        foreach (var type in types)
        {
            yield return type;
            foreach (var nested in Stable103Types(type.NestedTypes))
                yield return nested;
        }
    }

    private static void VerifyStableTitleMenuLayout()
    {
        Assert(NativeGameMenuLayout.IsSingleButtonTemplate(1, true) &&
            !NativeGameMenuLayout.IsSingleButtonTemplate(0, true) &&
            !NativeGameMenuLayout.IsSingleButtonTemplate(2, true) &&
            !NativeGameMenuLayout.IsSingleButtonTemplate(1, false),
            "copy exactly one native button with a label, never an entire panel");
        var native = new object();
        var legacy = new object();
        var nested = new object();
        var fromWrongPanel = new object();
        var paths = new Dictionary<string, object>
        {
            ["_panel mid/button quit"] = nested,
            ["_panel right/button quit"] = fromWrongPanel
        };
        var inspected = new List<string>();
        object Select(object field)
            => NativeGameMenuLayout.FindSettingsQuitButton(field, path =>
            {
                inspected.Add(path);
                return paths.TryGetValue(path, out var button) ? button : null;
            }, button => button != null && !ReferenceEquals(button, fromWrongPanel));

        Assert(ReferenceEquals(Select(native), native) && inspected.Count == 0,
            "a valid serialized native row wins without guessing scene hierarchy");
        Assert(ReferenceEquals(Select(fromWrongPanel), nested) &&
            inspected.SequenceEqual(new[] { "button quit", "_panel mid/button quit" }),
            "missing or foreign native fields fall back to the exact 1.0.3 middle panel");
        paths["button quit"] = legacy;
        inspected.Clear();
        Assert(ReferenceEquals(Select(null), legacy) && inspected.SequenceEqual(new[] { "button quit" }),
            "legacy direct rows still bind without selecting the newer panel");
        paths.Remove("button quit");
        paths.Remove("_panel mid/button quit");
        inspected.Clear();
        Assert(Select(null) == null && !inspected.Contains("_panel right/button quit"),
            "unknown menu trees keep the F8 fallback rather than borrowing a different control");

        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        var nativeShow = game.MainModule.GetType("StartMenu").Methods.Single(m =>
            m.Name == "EnableSettingsMenu" && m.Parameters.Count == 1);
        Assert(nativeShow.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldfld && i.Operand is FieldReference field &&
            field.Name == "quitButtonInSettings" && field.FieldType.FullName == "UnityEngine.GameObject"),
            "the installed StartMenu drives the exact serialized native quit row");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var menu = plugin.MainModule.Types.Single(t => t.Name == "GameMenuUI");
        MethodDefinition Find(string name) => menu.Methods.Single(m => m.Name == name);
        var build = Find("Build");
        Assert(build.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldstr && Equals(i.Operand, "quitButtonInSettings")) &&
            CallsStable103(build, "FindSettingsQuitButton") && CallsStable103(build, "PlaceTitleEntry") &&
            CallsStable103(Find("IsNativeButtonTemplate"), "IsSingleButtonTemplate") &&
            CallsStable103(build, "BuildPausePage") && CallsStable103(build, "BuildPage") &&
            build.Body.Instructions.Any(i => i.OpCode == OpCodes.Ldftn && i.Operand is MethodReference c && c.Name == "OpenTitle"),
            "entry binding uses the verified row and attaches the actual title button to OpenTitle");
        var copy = Find("Copy").Body.Instructions.ToList();
        int swap = copy.FindIndex(i => i.Operand is MethodReference c && c.Name == "Swap");
        int parent = copy.FindIndex(i => i.Operand is MethodReference c && c.Name == "SetParent");
        Assert(swap >= 0 && swap < parent && CallsStable103(Find("Swap"), "DestroyImmediate") &&
            CallsStable103(Find("Swap"), "AddComponent") && CallsStable103(Find("OpenTitle"), "ShowPage"),
            "the stock button script is replaced before the safe native title control becomes active");
    }

    private static void VerifyStableAnchorShipyard()
    {
        bool Allows(bool shared, bool yard, bool host, bool same, bool held = false)
            => AnchorShipyardPolicy.AllowsReset(shared, yard, host, same, held);
        Assert(Allows(false, true, false, false) && Allows(true, false, false, false),
            "solo/native gameplay outside a yard stays unchanged");
        Assert(Allows(true, true, true, true) && !Allows(true, true, true, false) &&
            !Allows(true, true, false, true) && !Allows(true, true, true, true, held: true),
            "the exact host-owned edited body alone can reset an unheld anchor");

        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        Assert(ClassicNativeContract.Shipyard(game.MainModule), "the installed shipyard branch must qualify");
        var anchor = game.MainModule.GetType("Anchor");
        var reset = anchor.Methods.Single(m => m.Name == "ResetAnchor");
        Assert(reset.IsPrivate && !reset.IsStatic && !reset.HasGenericParameters && reset.Parameters.Count == 0 &&
            reset.ReturnType.MetadataType == MetadataType.Void, "only the private native anchor reset is patched");
        var itsCallers = Stable103Types(game.MainModule.Types).SelectMany(t => t.Methods)
            .Where(m => m.HasBody && m.Body.Instructions.Any(i =>
                i.Operand is MethodReference call && call.FullName == reset.FullName)).ToArray();
        if (game.MainModule.Mvid == Stable103Module || game.MainModule.Mvid == Checked105)
            Assert(itsCallers.Length == 1, "the two builds using the private prefix have only one native reset caller");
        var native = itsCallers.Single(m => m.DeclaringType == anchor && m.Name == "ExtraFixedUpdate").Body.Instructions.ToList();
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
            "the native adjacent reset/log branch and its continuation match the runtime gate");
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var patches = plugin.MainModule.Types.Single(t => t.Name == "AnchorPatches");
        var guard = patches.Methods.Single(m => m.Name == "PreShipyardReset");
        Assert(CallsStable103(guard, "GetCurrentBoat") && CallsStable103(guard, "get_connectedBody") &&
            CallsStable103(guard, "AllowsReset") && CallsStable103(guard, "IsCarried") &&
            CallsStable103(patches.Methods.Single(m => m.Name == "PrePhysics"), "SuppressPhysics"),
            "runtime compares exact bodies without changing the existing anchor physics hook");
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
        var noYard = emitter.DefineLabel();
        var local = emitter.DeclareLocal(typeof(float));
        var branch = new[]
        {
            new C(R.OpCodes.Ldsfld, yard),
            new C(R.OpCodes.Call, Method(nameof(AnchorBranchFixture.IsPresent))),
            new C(R.OpCodes.Brfalse_S, noYard),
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
        branch[15].labels.Add(continuation);
        branch[15].labels.Add(noYard); // HarmonyX gives each incoming branch its own label.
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
        var otherDestination = emitter.DefineLabel();
        var splitTarget = (C[])branch.Clone();
        splitTarget[2] = new C(R.OpCodes.Brfalse_S, otherDestination);
        splitTarget[16] = new C(branch[16].opcode, branch[16].operand);
        splitTarget[16].labels.Add(otherDestination);
        ExpectRejected(splitTarget);
        var extraReset = branch.Concat(new[] { new C(R.OpCodes.Call, reset) }).ToArray();
        ExpectRejected(extraReset);
    }

    private static void VerifyInstalledHarmonyAnchorBranch()
    {
        var path = GameAssemblyPath();
        var selected = Path.GetDirectoryName(path);
        var metadata = Assembly.GetExecutingAssembly().GetCustomAttributes<AssemblyMetadataAttribute>()
            .Single(a => a.Key == "GameDir");
        var installed = Path.Combine(metadata.Value, "Sailwind_Data", "Managed");
        // Archived snapshots retain the changed game DLLs; unchanged Unity dependencies come
        // from the installed game. Nothing invokes the stock method or starts Unity.
        ResolveEventHandler dependencies = (_, e) =>
        {
            string name = new AssemblyName(e.Name).Name + ".dll";
            string sibling = Path.Combine(selected, name);
            string fallback = Path.Combine(installed, name);
            return File.Exists(sibling) ? Assembly.LoadFrom(sibling) :
                File.Exists(fallback) ? Assembly.LoadFrom(fallback) : null;
        };
        AppDomain.CurrentDomain.AssemblyResolve += dependencies;
        try
        {
            var game = Assembly.LoadFrom(path);
            Assert(string.Equals(game.Location, path, StringComparison.OrdinalIgnoreCase), "wrong stock fixture loaded");
            var anchor = game.GetType("Anchor", throwOnError: true);
            var fixedStep = HarmonyLib.AccessTools.DeclaredMethod(anchor, "ExtraFixedUpdate", Type.EmptyTypes);
            Assert(fixedStep != null, "stock Anchor.ExtraFixedUpdate not found");
            var raw = HarmonyLib.PatchProcessor.GetOriginalInstructions(fixedStep);
            int start = raw.FindIndex(i => i.opcode == R.OpCodes.Ldstr && Equals(i.operand, AnchorShipyardBranch.ResetLog));
            Assert(start >= 11 && start + 4 < raw.Count &&
                raw[start - 9].operand is R.Label noYard && raw[start + 4].labels.Contains(noYard) &&
                raw[start - 1].operand is R.Label noLimit && raw[start + 4].labels.Contains(noLimit),
                "the installed Harmony must resolve both original skips to the same instruction");

            // Check the installed plugin's real patch entry point, including its ready flag.
            var plugin = Assembly.LoadFrom(ItemReliabilityTests.PluginPath());
            var patches = plugin.GetType("SailwindCoop.Sync.AnchorPatches", throwOnError: true);
            const BindingFlags privateStatic = BindingFlags.Static | BindingFlags.NonPublic;
            var transpile = patches.GetMethod("GuardShipyardResetBranch", privateStatic);
            var ready = patches.GetField("_shipyardLogGuarded", privateStatic);
            Assert(transpile != null && ready != null, "production shipyard transpiler not found");
            var output = ((IEnumerable<C>)transpile.Invoke(null, new object[] { raw })).ToList();
            Assert((bool)ready.GetValue(null) && output.Count == raw.Count + 3 &&
                output[start].opcode == R.OpCodes.Ldarg_0 && output[start + 1].opcode == R.OpCodes.Call &&
                output[start + 1].operand is MethodInfo gate && gate.DeclaringType == patches && gate.Name == "PreShipyardReset" &&
                output[start + 2].opcode == R.OpCodes.Brfalse && Equals(output[start + 2].operand, raw[start - 1].operand) &&
                output.Where((_, i) => i < start || i >= start + 3).SequenceEqual(raw),
                "production startup guard must install on the real Harmony body without rewriting the native path");
        }
        finally { AppDomain.CurrentDomain.AssemblyResolve -= dependencies; }
    }

    private static void VerifyStableGuestMooring()
    {
        var rope = new object();
        var dock = new object();
        var otherDock = new object();
        var frame = new object();
        int visualTails = 0, springWrites = 0, duplicateRequests = 0, authoritativeProjection = 0;
        IEnumerator NativeTail()
        {
            yield return frame;
            visualTails++;
            Assert(NativeGuestMooringThrow.AtCommit(rope, otherDock) == null, "unrelated callback must not be gated");
            if (NativeGuestMooringThrow.AtCommit(rope, dock) == null)
            {
                springWrites++;
                duplicateRequests++; // the old native PostMoorTo reclassified it as a new local request
            }
        }

        // A delayed host response exposes the game's new direct tail, rather than a local dock trigger.
        var old = NativeTail();
        Assert(old.MoveNext() && !old.MoveNext() && springWrites == 1 && duplicateRequests == 1,
            "negative control: without the wrapper the delayed guest callback writes and asks again");
        var guarded = new NativeGuestMooringThrow(NativeTail(), rope, dock);
        Assert(guarded.MoveNext() && ReferenceEquals(guarded.Current, frame) && !guarded.MoveNext(),
            "the exact guest iterator still plays every native visual step");
        Assert(visualTails == 2 && springWrites == 1 && duplicateRequests == 1,
            "a guest's direct native commit sends no second request or spring while waiting for the host");
        if (NativeGuestMooringThrow.AtCommit(rope, dock) == null) authoritativeProjection++;
        Assert(authoritativeProjection == 1, "a subsequent host reply is not inside the guest visual scope");

        using var game = AssemblyDefinition.ReadAssembly(GameAssemblyPath());
        Assert(ClassicNativeContract.RopeThrow(game.MainModule), "the installed guest throw must qualify");
        var gameRope = game.MainModule.GetType("PickupableBoatMooringRope");
        var move = gameRope.NestedTypes.Single(t => t.Name.StartsWith("<ThrowRopeSequence>"))
            .Methods.Single(m => m.Name == "MoveNext").Body.Instructions.ToList();
        int collider = move.FindLastIndex(i => i.Operand is MethodReference c && c.Name == "set_enabled");
        int resetThrowing = move.FindLastIndex(i => i.OpCode == OpCodes.Stfld &&
            i.Operand is FieldReference f && f.Name == "throwing");
        int direct = move.FindIndex(i => i.Operand is MethodReference c && c.Name == "MoorTo");
        Assert(collider >= 0 && resetThrowing >= 0 && collider < direct && resetThrowing < direct,
            "the known native tail re-enables the collider and clears throwing before its direct spring write");

        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        MethodDefinition Find(string type, string method) => plugin.MainModule.Types.Single(t => t.Name == type)
            .Methods.Single(m => m.Name == method);
        Assert(CallsStable103(Find("MooringCarryPatches", "PostNativeThrowSequence"), "SuppressCarryTrigger") &&
            CallsStable103(Find("MooringPatches", "PreMoorTo"), "SuppressGuestDirectCommit") &&
            CallsStable103(Find("MooringCarryPatches", "SuppressGuestDirectCommit"), "ForgetPickup") &&
            CallsStable103(Find("MooringSync", "NotifyThrow"), "NotifyLocalMoor") &&
            CallsStable103(Find("MooringSync", "Apply"), "MoorTo"),
            "only the native guest throw is fenced; the ordinary request and host state remain in place");
    }
}
