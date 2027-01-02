using System;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Sync;
using Mono.Cecil;
using Mono.Cecil.Cil;

internal static class BoatMaterialLifecycleTests
{
    internal static void Run(Action<string, Action> test)
    {
        test(nameof(TestWinchFallbackCycle), TestWinchFallbackCycle);
        test(nameof(TestWinchInterruptedFallback), TestWinchInterruptedFallback);
        test(nameof(TestFurledEmblemSourcePair), TestFurledEmblemSourcePair);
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

    private static void TestWinchFallbackCycle()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "RopeMaterialIsolationPatches");
        var prefix = type.Methods.Single(m => m.Name == "PreWinchUpdateMaterial");
        Require(Calls(prefix, "ContinueFallback") && Calls(prefix, "BeginFallback"),
            "winch needs per-renderer fallback through release even when pullMaterial supports UVs");
        var calls = prefix.Body.Instructions.Select(i => i.Operand).OfType<MethodReference>().Select(m => m.Name).ToList();
        Require(calls.IndexOf("ContinueFallback") < calls.IndexOf("get_sharedMaterial") &&
            calls.IndexOf("ClearRendererOverride") >= 0 && calls.IndexOf("ClearRendererOverride") < calls.IndexOf("BeginFallback") &&
            prefix.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "WinchPullMatField"),
            "check the cycle before material, release the lease before fallback, and reject static pull after rebind");
        Require(Calls(type.Methods.Single(m => m.Name == "PreWinchAttachToController"), "ClearRendererOverride") &&
            Calls(type.Methods.Single(m => m.Name == "ClearRendererOverride"), "Remove") &&
            Calls(type.NestedTypes.Single(t => t.Name == "RopeUvOwner").Methods.Single(m => m.Name == "ReleaseOwned"), "Remove"),
            "rebind and destruction must release renderer state");

        var cycles = new WinchFallbackCycles<object>();
        var a = new object();
        var b = new object();
        var pull = new TestMaterial { SupportsUv = true };
        foreach (var unsupported in new[] { null, new TestMaterial() })
        {
            bool Vanilla(int id, object renderer, bool active, TestMaterial mat)
            {
                if (cycles.ContinueFallback(id, renderer, active)) return true;
                if (!active || (mat != null && mat.SupportsUv && mat != pull)) return false;
                cycles.BeginFallback(id, renderer);
                return true;
            }
            Require(Vanilla(1, a, true, unsupported) && !Vanilla(2, b, true, new TestMaterial { SupportsUv = true }),
                "unsupported winch must not change its supported neighbor");
            Require(Vanilla(1, a, true, pull) && Vanilla(2, b, true, unsupported) && cycles.Count == 2,
                "vanilla owns the second active frame and independent overlapping cycles");
            Require(Vanilla(1, a, false, pull) && !Vanilla(1, a, false, unsupported) && cycles.Count == 1,
                "only the first release must restore defaultMaterial");
            cycles.Remove(2, b);
            Require(!cycles.ContinueFallback(2, b, true) && Vanilla(2, b, true, pull),
                "reattach clears the cycle but cannot lease a leftover shared pull");
            Require(!cycles.ContinueFallback(2, a, true) && cycles.Count == 0, "a recycled ID must not inherit fallback");
            cycles.BeginFallback(2, a);
            cycles.Remove(2, b);
            Require(cycles.ContinueFallback(2, a, true), "delayed destruction must spare the new renderer");
            cycles.Clear();
            Require(cycles.Count == 0, "scene cleanup removes all cycles");
        }
    }

    private static void TestWinchInterruptedFallback()
    {
        using var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
        var type = plugin.MainModule.Types.Single(t => t.Name == "RopeMaterialIsolationPatches");
        var prefix = type.Methods.Single(m => m.Name == "PreWinchUpdateMaterial");
        Require(Calls(prefix, "NeedsRestingRecovery"),
            "inactive winch must restore the exact leftover native pull even after a cycle was cleared");
        Require(Calls(type.Methods.Single(m => m.Name == "ClearRendererOverride"), "RestoreNativePull") &&
            Calls(type.Methods.Single(m => m.Name == "Clear"), "RestoreNativePull"),
            "rebind and scene cleanup must restore a tracked live renderer before forgetting its fallback");
        var cycles = new WinchFallbackCycles<TestRenderer>();
        var pull = new TestMaterial { SupportsUv = true, Color = 5 };
        var resting = new TestMaterial { SupportsUv = true, Color = 2 };
        var foreign = new TestMaterial { SupportsUv = true, Color = 9 };
        var a = new TestRenderer { Material = pull };
        var b = new TestRenderer { Material = pull };
        void Restore(TestRenderer renderer)
        {
            if (renderer.Material == pull) renderer.Material = resting;
        }
        cycles.BeginFallback(1, a);
        cycles.BeginFallback(2, b);
        Require(cycles.Remove(1, a), "same live renderer is retired on rebind");
        Restore(a);
        Require(a.Material == resting && b.Material == pull && pull.Color == 5 && cycles.Count == 1,
            "rebind restores only the renderer, never the material shared with another active winch");
        // A shared renderer can still have native pull after its old owner disappeared.
        a.Material = pull;
        Require(!cycles.ContinueFallback(1, a, false) &&
            WinchFallbackCycles<TestRenderer>.NeedsRestingRecovery(false, a.Material == pull),
            "the next inactive native call recovers pull without needing a surviving cycle");
        Restore(a);
        Require(!WinchFallbackCycles<TestRenderer>.NeedsRestingRecovery(false, a.Material == pull) &&
            !WinchFallbackCycles<TestRenderer>.NeedsRestingRecovery(true, true),
            "recovery is one inactive frame, not another active cycle");
        b.Material = foreign;
        cycles.BeginFallback(1, a);
        a.Material = pull;
        cycles.Clear(Restore);
        Require(a.Material == resting && b.Material == foreign && cycles.Count == 0 && pull.Color == 5,
            "clear restores tracked exact pull, preserves foreign reassignment and shared material values");
    }
    private static void TestFurledEmblemSourcePair()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var patches = plugin.MainModule.Types.Single(t => t.Name == "SailColorLifecyclePatches");
            var ownerType = patches.NestedTypes.Single(t => t.Name == "SailMaterialOwner");
            var preFurl = patches.Methods.Single(m => m.Name == "PreFurl");
            var postFurl = patches.Methods.Single(m => m.Name == "PostFurl");
            var postUnfurl = patches.Methods.Single(m => m.Name == "PostUnfurl");
            var preColor = patches.Methods.Single(m => m.Name == "PreChangeSailColor");
            var postColor = patches.Methods.Single(m => m.Name == "PostChangeSailColor");
            var strip = patches.Methods.Single(m => m.Name == "StripInheritedUnder");
            var release = ownerType.Methods.Single(m => m.Name == "Release");
            var isVerified = patches.Methods.Single(m => m.Name == "IsVerifiedFurledSourcePair");

            Require(Calls(preFurl, "InvalidateFurledSourcePair") &&
                Calls(postFurl, "InvalidateFurledSourcePair") && Calls(postFurl, "RecordFurledPair"),
                "Furl hooks must invalidate previous pair and record only the verified before/after pair");
            Require(Calls(postUnfurl, "InvalidateFurledSourcePair") && !Calls(postUnfurl, "set_color"),
                "PostUnfurl must clear the furled pair without retinting");
            Require(Calls(preColor, "InvalidateFurledSourcePair") && Calls(preColor, "ClearFurledPair") &&
                Calls(postColor, "InvalidateFurledSourcePair"),
                "material changes must invalidate any stored furled pair");
            Require(Calls(release, "Clear") && Calls(strip, "Release"),
                "release and clone strip must invalidate any stored furled pair");
            Require(Calls(isVerified, "ReadIsFurled") && Calls(isVerified, "ReadUnfurledMaterial") &&
                Calls(isVerified, "MatchesFurledPair"),
                "verified pair lookup must check live reef state and exact owner pair");

            var compat = plugin.MainModule.Types.Single(t => t.Name == "SailCustomizationCompat");
            var init = compat.Methods.Single(m => m.Name == "Init");
            var repaint = compat.Methods.Single(m => m.Name == "TryRecolorFurledEmblem");
            Require(init.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.DeclaringType.Name == "Version"),
                "SailCustomizationCompat.Init must preserve 1.2.2 version qualification for unknown-version fallback");
            Require(Calls(repaint, "IsVerifiedFurledSourcePair") &&
                Calls(repaint, "ClassifyFurledEmblemWorn") &&
                Calls(repaint, "ResolvePrivateEmblemSource") &&
                Calls(repaint, "InvalidateFurledSourcePair") &&
                Calls(repaint, "Warn") &&
                !Calls(repaint, "set_sharedMaterial") &&
                repaint.Body.ExceptionHandlers.Any(h => h.HandlerType == ExceptionHandlerType.Catch),
                "TryRecolorFurledEmblem must gate on verified furled pair, invalidate after rebind, isolate exceptions, and never replace sharedMaterial");
        }

        var placeholder = new TestMaterial { Name = "EmptyMaterial", Color = 0 };
        var shared = new TestMaterial { Name = "SailCloth", Color = 3 };
        var furledClone = new TestMaterial { Name = "SailCloth (Instance)", Color = 3 };
        var foreignSameName = new TestMaterial { Name = "SailCloth (Instance)", Color = 4 };
        var otherMat = new TestMaterial { Name = "OtherCloth", Color = 2 };
        var bakedMat = new TestMaterial { Name = "BakedEmblem", Color = 1, Texture = new object() };
        var bakedTwin = new TestMaterial { Name = "BakedTwin", Color = 1, Texture = new object() };
        var reefA = new object();
        var reefB = new object();

        var owned = new HashSet<TestMaterial> { furledClone };
        var pair = new FurledMaterialPair<object, TestMaterial>();

        // Placeholder is never recorded.
        pair.Record(reefA, placeholder, furledClone, ownsAfter: true, placeholder);
        Require(!pair.HasPair, "placeholder before material must not be recorded");
        pair.Record(reefA, shared, placeholder, ownsAfter: true, placeholder);
        Require(!pair.HasPair, "placeholder after material must not be recorded");
        pair.Record(reefA, shared, shared, ownsAfter: true, placeholder);
        Require(!pair.HasPair, "identical before/after material must not be recorded as a clone pair");
        pair.Record(reefA, shared, foreignSameName, ownsAfter: false, placeholder);
        Require(!pair.HasPair, "unowned material must not be recorded");

        // Record genuine Furl pair for (sail, reefA): shared -> furledClone.
        pair.Record(reefA, shared, furledClone, ownsAfter: owned.Contains(furledClone), placeholder);
        Require(pair.HasPair, "verified private furled pair must be recorded");
        Require(pair.Matches(reefA, shared, furledClone, owned.Contains(furledClone), placeholder, m => m.Alive),
            "exact (reef, source, worn) pair must match while alive and owned");
        Require(!pair.Matches(reefB, shared, furledClone, owned.Contains(furledClone), placeholder, m => m.Alive),
            "different reef must not match");
        Require(!pair.Matches(reefA, shared, foreignSameName, ownsWorn: false, placeholder, m => m.Alive),
            "foreign same-named (Instance) material must not match");
        owned.Add(foreignSameName);
        Require(!pair.Matches(reefA, shared, foreignSameName, ownsWorn: true, placeholder, m => m.Alive),
            "even an owned material with the same (Instance) name must not match if it was not the Furl pair");
        owned.Remove(foreignSameName);

        // Dead worn or dead source must be rejected.
        furledClone.Alive = false;
        Require(!pair.Matches(reefA, shared, furledClone, owned.Contains(furledClone), placeholder, m => m.Alive),
            "destroyed worn material must not match");
        furledClone.Alive = true;
        shared.Alive = false;
        Require(!pair.Matches(reefA, shared, furledClone, owned.Contains(furledClone), placeholder, m => m.Alive),
            "destroyed source material must not match");
        shared.Alive = true;

        // Classify & recolor with Mat == null && Twin == null -> VerifiedFurledPair binds source = worn, no copy, shared untouched.
        int copies = 0;
        TestMaterial Copy(TestMaterial m)
        {
            copies++;
            var c = new TestMaterial { Name = m.Name + " (Copy)", Color = m.Color };
            owned.Add(c);
            return c;
        }
        bool verified = pair.Matches(reefA, shared, furledClone, owned.Contains(furledClone), placeholder, m => m.Alive);
        var match = SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            shared, furledClone, mat: null, twin: null, placeholder,
            furledClone.Texture, null, null, verified);
        Require(match == FurledEmblemMatch.VerifiedFurledPair, "unbaked emblem with verified Furl pair must classify as VerifiedFurledPair");

        var writable = SailColorSourceOwnership.ResolveEmblemWritable(
            shared, furledClone, ownsSource: owned.Contains(shared), verifiedFurledPair: true,
            ownsWorn: owned.Contains(furledClone), Copy, out var nextWorn);
        Require(writable == furledClone && nextWorn == furledClone && copies == 0,
            "verified furled pair must rebind source directly to private worn without extra copy");
        writable.Color = 7;
        pair.ClearForReef(reefA);
        Require(shared.Color == 3 && furledClone.Color == 7 && !pair.HasPair,
            "shared source must remain untouched and consumed pair must be invalidated");

        // Subsequent recolor now has source == worn == furledClone -> DirectOrBaked, still 0 copies.
        var secondMatch = SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            furledClone, furledClone, mat: null, twin: null, placeholder,
            furledClone.Texture, null, null, verifiedFurledPair: false);
        Require(secondMatch == FurledEmblemMatch.DirectOrBaked, "rebound source matches directly on subsequent recolors");
        var secondWritable = SailColorSourceOwnership.ResolveEmblemWritable(
            furledClone, furledClone, ownsSource: owned.Contains(furledClone), verifiedFurledPair: false,
            ownsWorn: owned.Contains(furledClone), Copy, out var secondNextWorn);
        Require(secondWritable == furledClone && secondNextWorn == furledClone && copies == 0,
            "subsequent recolor reuses private worn with zero copies");

        // When Mat or Twin is non-null, VerifiedFurledPair is forbidden; baked canvas is never tinted or replaced.
        pair.Record(reefA, shared, furledClone, ownsAfter: true, placeholder);
        var withMat = SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            shared, furledClone, mat: bakedMat, twin: null, placeholder,
            furledClone.Texture, bakedMat.Texture, null, verifiedFurledPair: true);
        Require(withMat == FurledEmblemMatch.None, "non-null Mat must block furled pair fallback");
        var withTwin = SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            shared, furledClone, mat: null, twin: bakedTwin, placeholder,
            furledClone.Texture, null, bakedTwin.Texture, verifiedFurledPair: true);
        Require(withTwin == FurledEmblemMatch.None, "non-null Twin must block furled pair fallback");
        var bakedMatch = SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            shared, bakedMat, mat: bakedMat, twin: null, placeholder,
            bakedMat.Texture, bakedMat.Texture, null, verifiedFurledPair: true);
        Require(bakedMatch == FurledEmblemMatch.DirectOrBaked, "baked Mat still classifies as DirectOrBaked");
        var bakedWritable = SailColorSourceOwnership.ResolveEmblemWritable(
            shared, bakedMat, ownsSource: false, verifiedFurledPair: false, ownsWorn: false, Copy, out var bakedNextWorn);
        bakedWritable.Color = 9;
        Require(bakedNextWorn == bakedMat && bakedMat.Color == 1 && shared.Color == 3 && copies == 1,
            "baked canvas must remain installed and untinted while source is copied privately");

        // Placeholder worn or source is always rejected.
        Require(SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            shared, placeholder, null, null, placeholder, null, null, null, true) == FurledEmblemMatch.None,
            "placeholder worn must be rejected");
        Require(SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
            placeholder, furledClone, null, null, placeholder, null, null, null, true) == FurledEmblemMatch.None,
            "placeholder source must be rejected");

        // Invalidation on re-furl, unfurl/material change, clone strip, and release.
        pair.Record(reefA, shared, furledClone, ownsAfter: true, placeholder);
        pair.Record(reefA, otherMat, otherMat, ownsAfter: true, placeholder); // re-furl without new clone
        Require(!pair.HasPair, "re-furl without allocation must clear previous pair");
        pair.Record(reefA, shared, furledClone, ownsAfter: true, placeholder);
        pair.ClearForReef(reefB);
        Require(pair.HasPair, "clearing another reef must not disturb reefA");
        pair.ClearForReef(reefA);
        Require(!pair.HasPair, "unfurl/material change on reefA must clear pair");
        pair.Record(reefA, shared, furledClone, ownsAfter: true, placeholder);
        pair.Clear(); // clone strip / release
        Require(!pair.HasPair, "release/clone strip must clear pair");

        // Exception isolation: fault after recognition returns true (suppresses fallback tinting); fault before returns false.
        bool RunIsolated(bool throwBeforeRecognize, bool throwAfterRecognize)
        {
            bool ownsWorn = false;
            try
            {
                if (throwBeforeRecognize) throw new InvalidOperationException("before");
                var m = SailColorSourceOwnership.ClassifyFurledEmblemWorn<TestMaterial, object>(
                    shared, furledClone, null, null, placeholder, null, null, null, verifiedFurledPair: true);
                ownsWorn = m != FurledEmblemMatch.None;
                if (!ownsWorn) return false;
                if (throwAfterRecognize) throw new InvalidOperationException("after");
                return true;
            }
            catch { return ownsWorn; }
        }
        Require(!RunIsolated(throwBeforeRecognize: true, throwAfterRecognize: false),
            "exception before recognition must allow fallback");
        Require(RunIsolated(throwBeforeRecognize: false, throwAfterRecognize: true),
            "exception after recognition must return true to protect recognized emblem state");
    }

    private sealed class TestRenderer { internal TestMaterial Material; }

    private sealed class TestMaterial
    {
        internal string Name;
        internal int Color;
        internal bool SupportsUv;
        internal bool Alive = true;
        internal object Texture;
    }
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
