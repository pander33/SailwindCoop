using System;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Sync;
using Mono.Cecil;

internal static class BoatMaterialLifecycleTests
{
    internal static void Run(Action<string, Action> test)
    {
        test("Boat material lifecycle: sail color respects foreign canvas ownership", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var type = plugin.MainModule.Types.Single(t => t.Name == "SailColorLifecyclePatches");
                // The old Unfurl hook unconditionally retints even a vendor's baked canvas.
                Require(!type.Methods.Any(m => m.Name == "PostUnfurl" && Calls(m, "set_color")),
                    "Unfurl must not retint the material installed by another mod");
                var color = type.Methods.Single(m => m.Name == "PreChangeSailColor");
                Require(Calls(color, "TryRecolorFurledEmblem"),
                    "furled color changes must ask the exact vendor canvas owner to repaint");
                var compat = plugin.MainModule.Types.Single(t => t.Name == "SailCustomizationCompat");
                var repaint = compat.Methods.Single(m => m.Name == "TryRecolorFurledEmblem");
                Require(Calls(repaint, "SetValue") && !Calls(repaint, "set_sharedMaterial"),
                    "vendor repaint must not replace the visible or saved canvas");
                Require(Calls(repaint, "ResolvePrivateEmblemSource") && Calls(color, "WriteUnfurledMaterial"),
                    "vendor source may be shared by two sails: isolate it before repaint and rebind a pending base representation");
            }
        });
        test("Boat material lifecycle: two sails sharing a source isolate only the recolored sail", () =>
        {
            var shared = new TestMaterial { Color = 3 };
            var bakedA = new TestMaterial { Color = 1 };
            var a = new TestSail { Source = shared, Worn = bakedA };
            var b = new TestSail { Source = shared, Worn = shared };
            a.Recolor(7);
            Require(a.Source != shared && a.Source.Color == 7 && a.Worn == bakedA && bakedA.Color == 1,
                "A must keep its baked canvas while privately recoloring its base");
            Require(b.Source == shared && b.Worn == shared && shared.Color == 3 && a.Copies == 1,
                "B's original renderer/source must be unchanged and A allocates once");
            var aPrivate = a.Source;
            a.Recolor(8);
            Require(a.Source == aPrivate && a.Copies == 1 && aPrivate.Color == 8 && shared.Color == 3,
                "repeated color changes reuse A's owned base");
            // Vendor TakeOff restores its source; later pending paint uses this same base.
            a.Worn = a.Source;
            a.Recolor(9);
            Require(a.Worn == aPrivate && a.Copies == 1 && b.Worn.Color == 3, "TakeOff keeps the private source");
            // A foreign assignment creates a genuinely new ownership tenure. When the
            // pending Worn is the shared source, rebind both fields to the new copy.
            a.Source = a.Worn = shared;
            a.Recolor(10);
            Require(a.Source == a.Worn && a.Source != shared && a.Source.Color == 10 && a.Copies == 2 && b.Source.Color == 3,
                "pending base is rebound with the source after a foreign assignment");
        });
        test("Boat material lifecycle: rope animation does not overwrite foreign property blocks", () =>
        {
            using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var type = plugin.MainModule.Types.Single(t => t.Name == "RopeMaterialIsolationPatches");
                Require(!type.Methods.Any(m => Calls(m, "SetPropertyBlock")),
                    "rope release and animation must leave unknown block properties intact");
                var clear = type.Methods.Single(m => m.Name == "ClearRendererOverride");
                Require(Calls(clear, "Release"), "all rope cleanup paths must release the owned UV material");
                var clone = plugin.MainModule.Types.Single(t => t.Name == "BoatCloneMaterials");
                Require(Calls(clone.Methods.Single(m => m.Name == "PrepareClone"), "RestoreInheritedUnder") &&
                    Calls(clone.Methods.Single(m => m.Name == "PreparePrototype"), "RestoreInheritedUnder"),
                    "copied renderers must never borrow a source vessel's temporary UV material");
            }
        });
    }

    private sealed class TestMaterial { internal int Color; }
    private sealed class TestSail
    {
        internal TestMaterial Source, Worn;
        internal int Copies;
        private readonly HashSet<TestMaterial> _owned = new HashSet<TestMaterial>();
        internal void Recolor(int color)
        {
            Source = SailColorSourceOwnership.ResolveWritable(Source, Worn, _owned.Contains(Source), m =>
            {
                var copy = new TestMaterial { Color = m.Color };
                _owned.Add(copy);
                Copies++;
                return copy;
            }, out var projected);
            Worn = projected;
            Source.Color = color;
        }
    }
    private static bool Calls(MethodDefinition m, string name) => m.HasBody &&
        m.Body.Instructions.Any(i => i.Operand is MethodReference call && call.Name == name);
    private static void Require(bool condition, string reason)
    {
        if (!condition) throw new InvalidOperationException(reason);
    }
}
