using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

internal static partial class Program
{
    private static void RunIntegratedCargoNativeBindingTests()
    {
        Test("Integrated cargo native bindings: actual FixedUpdate pipeline and all independent fallback combinations", () =>
            WithRuntimeAssembly(plugin => {
                var game = Assembly.LoadFrom(Path.Combine(ResolveGameRootDir(FindRepoRoot()), "Sailwind_Data", "Managed", "Assembly-CSharp.dll"));
                var itemRigidbody = game.GetType("ItemRigidbody", true);
                var native = AccessTools.DeclaredMethod(itemRigidbody, "FixedUpdate");
                var hooks = plugin.GetType("SailwindCoop.Sync.ItemPatches", true);
                // The runtime installs eviction first (TryPatch), then deck range, then scoped freeze.
                // Invoke each against the output of the previous binder on the *same* native stream.
                var binders = new[] { "BindNativeItemRangeEviction", "BindNativeDeckRange", "BindNativeScopedCargoFreeze" }
                    .Select(n => AccessTools.DeclaredMethod(hooks, n)).ToArray();
                var flags = new[] { "_nativeItemRangeEvictionBound", "_nativeDeckRangeBound", "_nativeScopedFreezeBound" }
                    .Select(n => AccessTools.DeclaredField(hooks, n)).ToArray();
                var evict = AccessTools.DeclaredMethod(hooks, "EvictNativeItem");
                var range = AccessTools.DeclaredMethod(hooks, "UseNativeFarRange");
                var bed = AccessTools.DeclaredMethod(hooks, "NativeBedFreeze");
                var yard = AccessTools.DeclaredMethod(hooks, "NativeShipyardFreeze");
                var destroy = AccessTools.DeclaredMethod(game.GetType("ShipItem", true), "DestroyItem", Type.EmptyTypes);
                var outOfRange = AccessTools.Field(itemRigidbody, "outOfRange");
                var gameState = game.GetType("GameState", true);
                var nativeBed = AccessTools.Field(gameState, "inBed");
                var nativeYard = AccessTools.Field(gameState, "currentShipyard");
                var sleep = AccessTools.Field(gameState, "sleeping");
                var playing = AccessTools.Field(gameState, "playing");
                var recovering = AccessTools.Field(gameState, "recovering");
                const int evictionBit = 1, rangeBit = 2, freezeBit = 4;
                string marker = (string)AccessTools.DeclaredField(hooks, "NativeRangeEvictionMessage").GetRawConstantValue();

                // Begin green, force every binder to fall back together, then cover each mixed case
                // and restore all three. This also proves stale readiness cannot survive a rebuild.
                foreach (int mask in new[] { 7, 0, 1, 2, 4, 3, 5, 6, 7 })
                {
                    var code = PatchProcessor.GetOriginalInstructions(native);
                    int removalMarker = code.FindIndex(i => Equals(i.operand, marker));
                    int farDistance = code.FindIndex(i => i.opcode == OpCodes.Ldc_R4 && Equals(i.operand, 800f));
                    int inBed = code.FindIndex(i => i.LoadsField(nativeBed));
                    Assert(removalMarker >= 0 && farDistance >= 0 && inBed >= 0 && code[inBed + 1].opcode == OpCodes.Call,
                        "fixture is not the native FixedUpdate layout");

                    // Alter one local signature per disabled binder, retaining a valid instruction
                    // stream (a changed diagnostic literal, threshold or harmless nop).
                    if ((mask & evictionBit) == 0) code[removalMarker].operand = marker + " (other build)";
                    if ((mask & rangeBit) == 0) code[farDistance].operand = 810f;
                    if ((mask & freezeBit) == 0) code.Insert(inBed + 1, new CodeInstruction(OpCodes.Nop));
                    var originalLabels = code.SelectMany(i => i.labels).ToArray();
                    var originalBranches = code.Where(i => i.operand is Label).Select(i => i.operand).ToArray();
                    int initialCount = code.Count;
                    int rangeStores = code.Count(i => i.StoresField(outOfRange));
                    int awakeReads = code.Count(i => i.LoadsField(playing));
                    int recoveringReads = code.Count(i => i.LoadsField(recovering));
                    int sleepReads = code.Count(i => i.LoadsField(sleep));
                    int bedReads = code.Count(i => i.LoadsField(nativeBed));
                    int yardReads = code.Count(i => i.LoadsField(nativeYard));
                    string Context(string detail) => "binding mask " + mask + ": " + detail;
                    bool Enabled(int index) => (mask & (1 << index)) != 0;

                    for (int n = 0; n < binders.Length; n++)
                    {
                        // Eviction mutates instruction objects in place. Snapshot fields, not just
                        // the list of references, so a failed binding cannot conceal partial edits.
                        var before = code.Select(i => new { i.opcode, i.operand, Labels = i.labels.ToArray(), Blocks = i.blocks.ToArray() }).ToArray();
                        code = ((IEnumerable<CodeInstruction>)binders[n].Invoke(null, new object[] { code })).ToList();
                        for (int j = 0; j <= n; j++)
                            Assert((bool)flags[j].GetValue(null) == Enabled(j), Context(binders[n].Name + " changed readiness of " + binders[j].Name));
                        if (!Enabled(n))
                            Assert(code.Count == before.Length && code.Select((i, k) => i.opcode == before[k].opcode &&
                                Equals(i.operand, before[k].operand) && i.labels.SequenceEqual(before[k].Labels) &&
                                i.blocks.SequenceEqual(before[k].Blocks)).All(x => x), Context(binders[n].Name + " partly edited an unmatched site"));
                    }
                    int CountCall(MethodInfo method) => code.Count(i => i.Calls(method));
                    Assert(CountCall(evict) == (Enabled(0) ? 1 : 0) && CountCall(destroy) == (Enabled(0) ? 0 : 1),
                        Context("eviction did not preserve the independent native fallback"));
                    Assert(CountCall(range) == (Enabled(1) ? 1 : 0) && code.Count(i => i.StoresField(outOfRange)) == rangeStores &&
                        code.Count == initialCount + (Enabled(1) ? 1 : 0), Context("range altered another site or its native stores"));
                    Assert(CountCall(bed) == (Enabled(2) ? 1 : 0) && CountCall(yard) == (Enabled(2) ? 1 : 0) &&
                        code.Count(i => i.LoadsField(nativeBed)) == bedReads - (Enabled(2) ? 1 : 0) &&
                        code.Count(i => i.LoadsField(nativeYard)) == yardReads - (Enabled(2) ? 1 : 0),
                        Context("scoped freeze did not preserve the independent native fallback"));
                    Assert(code.Count(i => i.LoadsField(playing)) == awakeReads && code.Count(i => i.LoadsField(recovering)) == recoveringReads &&
                        code.Count(i => i.LoadsField(sleep)) == sleepReads && originalLabels.SequenceEqual(code.SelectMany(i => i.labels)) &&
                        originalBranches.SequenceEqual(code.Where(i => i.operand is Label).Select(i => i.operand)),
                        Context("pipeline changed global guards or control-flow labels"));
                }
            }));
    }
}
