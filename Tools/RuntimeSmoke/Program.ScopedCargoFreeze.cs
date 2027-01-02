using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunScopedCargoFreezeTests()
    {
        RunIntegratedCargoNativeBindingTests();
        Test("Scoped cargo freeze: only a proven different deck can ignore a local freeze", () =>
            WithRuntimeAssembly(plugin => {
                var policy = plugin.GetType("SailwindCoop.Sync.ScopedCargoFreeze", true);
                var apply = AccessTools.DeclaredMethod(policy, "Applies");
                bool Apply(bool native, bool eligible, ushort deck, ushort target, bool shore = false, bool pier = false) =>
                    (bool)apply.Invoke(null, new object[] { native, eligible, deck, target, shore, pier });
                const ushort unknown = ushort.MaxValue;
                Assert(Apply(true, true, 10, 10) && !Apply(true, true, 20, 10), "edited/sleeping boat A versus B");
                Assert(!Apply(true, true, 20, unknown, true), "proven shore bed froze a simulated deck");
                Assert(Apply(true, true, 20, unknown) && Apply(true, true, unknown, 10) && Apply(true, true, 0, 10),
                    "unresolved bed, item or boat zero must not imply shore or grant physics");
                Assert(Apply(true, false, 20, 10) && Apply(true, false, 20, unknown, true),
                    "missing native binding, Solo/loading/warp, slaved deck or missing support must retain guard");
                Assert(!Apply(false, false, unknown, unknown), "inactive guard must not create a freeze");
                Assert(Apply(false,true,10,10,pier:true) && !Apply(false,true,20,10,pier:true),
                    "a real pier preview without a native editor field must freeze only its own hull");
                Assert(!Apply(false,false,10,10,pier:true) && !Apply(false,true,10,unknown,pier:true),
                    "unbound hook or unproven pier target must retain native false");
            }));

        Test("Scoped cargo freeze: agreed world warp preserves existing native restrictions at every physics rate", () =>
            WithRuntimeAssembly(plugin => {
                using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var scoped = asm.MainModule.Types.Single(t => t.Name == "ScopedCargoFreeze");
                MethodDefinition Find(string name) => scoped.Methods.Single(m => m.Name == name);
                bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == name);
                var scope = Find("TryScope");
                Assert(Calls(scope, "get_DedicatedWarpActive") && Calls(scope, "MayScopeForSleep"),
                    "the authoritative warp flag must gate *local relaxation*, including sea physics x2/x4 and calendar-only skip");
                Assert(!Calls(Find("CargoSleeping"), "get_DedicatedWarpActive"),
                    "a server warp must not introduce a freeze for an awake participant at the normal fixed step");
                var type = plugin.GetType("SailwindCoop.Sync.ScopedCargoFreeze", true);
                var allowed = AccessTools.DeclaredMethod(type, "MayScopeForSleep");
                var apply = AccessTools.DeclaredMethod(type, "Applies");
                bool Allowed(bool nativeSleep, bool coarseCargo, bool worldWarp) =>
                    (bool)allowed.Invoke(null, new object[] { nativeSleep, coarseCargo, worldWarp });
                bool Apply(bool restricted, ushort deck, bool sleeping, bool coarse, bool warp, bool pier = false) =>
                    (bool)apply.Invoke(null, new object[] { restricted, Allowed(sleeping, coarse, warp), deck, (ushort)10, false, pier });
                var scale = AccessTools.DeclaredMethod(plugin.GetType("SailwindCoop.Sync.SleepPhysicsPolicy", true), "FixedStepMultiplier");
                foreach (float rate in new[] { 1f, 2f, 4f, 8f })
                {
                    bool coarse = rate > 4.01f || (float)scale.Invoke(null, new object[] { rate }) > 1.05f;
                    // 1x physics represents calendar-only Timeskip, and 2x/4x have normal fixed step.
                    Assert(Apply(true, 10, false, coarse, true) && Apply(true, 20, false, coarse, true),
                        "existing native bed/editor restriction was relaxed during agreed world warp at physics " + rate);
                    Assert(!Apply(false, 20, false, coarse, true),
                        "inactive native bed/editor restriction must not freeze an awake participant");
                    Assert(!Apply(false, 10, false, coarse, true, pier: true),
                        "unscoped pier preview must retain the native guard during a global warp");
                }
                Assert(Apply(true, 10, false, false, false) && !Apply(true, 20, false, false, false),
                    "ordinary local bed/editor scope must resume when warp ends");
                Assert(Apply(true, 20, true, false, false) && Apply(true, 20, false, true, false),
                    "native sleep and existing coarse-physics cargo freezes stay global");
            }));
        Test("Scoped cargo freeze: fixed berth target cache expires by step, registry and all support identities", () =>
            WithRuntimeAssembly(plugin => {
                var policy = plugin.GetType("SailwindCoop.Sync.ScopedCargoFreeze", true);
                var cacheType = policy.GetNestedType("FixedBerthHullCache", BindingFlags.NonPublic);
                Assert(cacheType != null, "fixed berth currently repeats the owned-hull scan for every loose item");
                object cache = Activator.CreateInstance(cacheType, true);
                var lookup = AccessTools.DeclaredMethod(cacheType, "TryGet");
                var store = AccessTools.DeclaredMethod(cacheType, "Store");
                object[] Key(int frame = 17, float step = 5f, int epoch = 9, int bed = 11, int player = 12, int damage = 13, int hull = 14) =>
                    new object[] { frame, step, epoch, bed, player, damage, hull, (ushort)0 };
                bool Get(object[] key, out ushort target)
                {
                    bool hit = (bool)lookup.Invoke(cache, key);
                    target = (ushort)key[7];
                    return hit;
                }
                void Store(object[] key, ushort target) { key[7] = target; store.Invoke(cache, key); }
                Assert(!Get(Key(), out _), "empty cache must not prove a berth");
                Store(Key(), 10);
                Assert(Get(Key(), out var id) && id == 10 && Get(Key(), out id) && id == 10,
                    "same step and exact fixed berth witness must use the previous lookup");
                foreach (var key in new[] { Key(frame: 18), Key(step: 5.02f), Key(epoch: 10), Key(bed: 20), Key(player: 21), Key(damage: 22), Key(hull: 23) })
                    Assert(!Get(key, out _), "different frame/step/registry/bed/player/support must not borrow a previous witness");
                Store(Key(step: 5.02f), ushort.MaxValue);
                Assert(!Get(Key(), out _) && Get(Key(step: 5.02f), out id) && id == ushort.MaxValue,
                    "new unresolved result must replace stale positive support");
                using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
                var scoped = asm.MainModule.Types.Single(t => t.Name == "ScopedCargoFreeze");
                MethodDefinition Find(string name) => scoped.Methods.Single(m => m.Name == name);
                bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == name);
                Assert(Calls(Find("TryScope"), "TryGetSimulatedDeck") && Calls(Find("TryScope"), "IsLooseFreezeSubject") &&
                       Calls(Find("BedFreeze"), "TryScope"), "caching the berth must never cache per-item authority or physical membership");
                var actual = Find("ActualBedSupport");
                Assert(Calls(actual, "ParentHull") && Calls(actual, "BedOnLinkedWalkDeck") && Calls(actual, "ResolveHull") && Calls(actual, "FixedBerthHull"),
                    "portable and indexed ancestry proofs must stay fresh before the fixed-berth fallback");
                var resolve = Find("FixedBerthHull");
                Assert(Calls(resolve, "IndexOf") && Calls(resolve, "get_parent") && Calls(resolve, "FindByIndex") && Calls(resolve, "IsChildOf") &&
                       Calls(resolve, "get_SetEpoch") && Calls(resolve, "get_fixedTime") &&
                       Calls(resolve, "TryGet") && Calls(resolve, "ResolveHull"),
                    "fixed berth cache requires current hull ancestry, registry and physics-step validity");
            }));
        Test("Scoped cargo freeze: actual native FixedUpdate accepts the two reads independently of eviction", () =>
            WithRuntimeAssembly(plugin => {
                var game = Assembly.LoadFrom(Path.Combine(ResolveGameRootDir(FindRepoRoot()), "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
                var update = AccessTools.DeclaredMethod(game.GetType("ItemRigidbody", true), "FixedUpdate");
                var hooks = plugin.GetType("SailwindCoop.Sync.ItemPatches", true);
                var bind = AccessTools.DeclaredMethod(hooks, "BindNativeScopedCargoFreeze");
                var ready = AccessTools.DeclaredField(hooks, "_nativeScopedFreezeBound");
                List<CodeInstruction> Rewrite(List<CodeInstruction> orig) =>
                    ((IEnumerable<CodeInstruction>)bind.Invoke(null, new object[]{orig})).ToList();
                List<CodeInstruction> Code() => PatchProcessor.GetOriginalInstructions(update);
                var orig = Code();
                int bed = orig.FindIndex(i => i.opcode == OpCodes.Ldsfld && (i.operand as FieldInfo)?.Name == "inBed");
                int yard = orig.FindIndex(i => i.opcode == OpCodes.Ldsfld && (i.operand as FieldInfo)?.Name == "currentShipyard");
                Assert(bed > 2 && yard == bed + 3, "unexpected native profile");
                var rewritten = Rewrite(orig);
                Assert((bool)ready.GetValue(null) && rewritten[bed].opcode == OpCodes.Ldarg_0 &&
                    rewritten[bed+1].Calls(AccessTools.DeclaredMethod(hooks, "NativeBedFreeze")) &&
                    rewritten[yard].opcode == OpCodes.Ldarg_0 &&
                    rewritten[yard+1].Calls(AccessTools.DeclaredMethod(hooks, "NativeShipyardFreeze")),
                    "optional scoped freeze did not bind exactly the native condition");
                Assert(rewritten.Count == orig.Count && orig.Where((x,i) => i != bed && i != bed+1 && i != yard && i != yard+1)
                    .SequenceEqual(rewritten.Where((x,i) => i != bed && i != bed+1 && i != yard && i != yard+1)), "changed unrelated native guards");
                var evict = AccessTools.DeclaredMethod(hooks, "BindNativeItemRangeEviction");
                var evictionReady = AccessTools.DeclaredField(hooks, "_nativeItemRangeEvictionBound");
                List<CodeInstruction> Evict(List<CodeInstruction> c) =>
                    ((IEnumerable<CodeInstruction>)evict.Invoke(null, new object[] {c})).ToList();
                var evictionFirst=Evict(Code()); Rewrite(evictionFirst);
                Assert((bool)ready.GetValue(null) && (bool)evictionReady.GetValue(null), "independent eviction and freeze binders interfere");
                var broken=Code(); broken[bed+1] = new CodeInstruction(OpCodes.Nop);
                Assert(Rewrite(broken).SequenceEqual(broken) && !(bool)ready.GetValue(null) && (bool)evictionReady.GetValue(null),
                    "late Harmony rebuild must disable managed relaxation without losing eviction or partially rewriting");
                var wrongTarget = Code();
                wrongTarget[bed+2].operand = wrongTarget[yard+2].operand;
                Assert(Rewrite(wrongTarget).SequenceEqual(wrongTarget) && !(bool)ready.GetValue(null),
                    "matching fields but an inverted native jump cannot establish a freeze binding");
                var amb=Code(); amb.AddRange(Code());
                Assert(Rewrite(amb).SequenceEqual(amb) && !(bool)ready.GetValue(null), "ambiguous native condition must be preserved");
                Evict(new List<CodeInstruction>()); Rewrite(Code());
                Assert((bool)ready.GetValue(null) && !(bool)evictionReady.GetValue(null), "unbound eviction disabled a valid freeze binding");
            }));
        Test("Scoped cargo freeze: only the current physical proxy in the confirmed walk frame can relax the guard", () => {
            using var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var items = asm.MainModule.Types.Single(t => t.Name == "ItemSync");
            var hooks = asm.MainModule.Types.Single(t => t.Name == "ItemPatches");
            MethodDefinition Find(TypeDefinition t, string name) => t.Methods.Single(m => m.Name == name);
            bool Calls(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == name);
            bool Reads(MethodDefinition m, string name) => m.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == name);
            var subject = Find(items, "IsLooseFreezeSubject");
            // Unity cannot instantiate ItemRigidbody in .NET smoke. Inspect the actual runtime gate
            // responsible for this transition, not just a synthetic eligibility boolean.
            Assert(Calls(subject, "IsLoosePhysicsCandidate") && Calls(subject, "get_parent") &&
                Reads(subject, "currentWalkCol") && Calls(subject, "GetBody") && Calls(subject, "op_Equality"),
                "visual B / proxy A can still pass scoped freeze while reparenting or a native Start is incomplete");
            foreach (string hook in new[] { "NativeBedFreeze", "NativeShipyardFreeze" })
                Assert(Calls(Find(hooks,hook), "TryGetCurrentNativeFreezeItem") &&
                       Reads(Find(hooks,"TryGetCurrentNativeFreezeItem"), "itemRigidbodyC"),
                    hook + " may use a replacement item's current proxy to relax a stale native invocation");
        });
        Test("Scoped cargo freeze: promotion, support wake, native drop, bed and final settled pose share the effective guard", () => {
            using var asm=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var sync=asm.MainModule.Types.Single(t=>t.Name=="ItemSync");
            var hooks=asm.MainModule.Types.Single(t=>t.Name=="ItemPatches");
            bool Calls(MethodDefinition m,string name) => m.HasBody && m.Body.Instructions.Any(i=>i.Operand is MethodReference c && c.Name==name);
            foreach (var m in sync.Methods.Concat(hooks.Methods).Where(m=>m.HasBody)) {
                if (Calls(m,"CanMakeDynamic") || Calls(m,"CanUnlockKinematicBody") || Calls(m,"CanRunRestingDriftSweep") ||
                    (m.Name=="HoldsSleepingCargo") || m.Name=="PreItemRigidbodyFixedUpdate")
                    Assert(Calls(m,"BedFreeze") || Calls(m,"ShipyardFreeze") || Calls(m,"CargoSleeping") || Calls(m,"LocalFreeze"),
                        m.Name+" still uses the local player's global editor/bed as a cargo guard");
            }
            var scoped=asm.MainModule.Types.Single(t=>t.Name=="ScopedCargoFreeze");
            Assert(scoped.Methods.Any(m=>Calls(m,"TryGetSimulatedDeck")) && scoped.Methods.Any(m=>Calls(m,"IsGameplayConnected")) &&
                scoped.Methods.Any(m=>Calls(m,"get_FreezeCargoActive")), "subject must be a live simulated deck; global warp remains frozen");
            Assert(!scoped.Methods.Any(m=>m.HasBody && m.Body.Instructions.Any(i=>i.OpCode==Mono.Cecil.Cil.OpCodes.Stsfld &&
                i.Operand is FieldReference f && f.DeclaringType.Name=="GameState")), "a nested native hook could see a temporary global-state change");
        });
    }
}
