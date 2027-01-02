using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Preserves sail color across furled -> unfurled transitions and releases runtime
    /// sail materials owned by destroyed sails/clones.
    ///
    /// Vanilla Sail.ChangeSailColor mutates cloth.GetComponent&lt;SkinnedMeshRenderer&gt;().material.color
    /// while furled, which instantiates and leaks Refs.emptyMaterial instead of updating
    /// ReefEffectAnimUniversal.unfurledMaterial. On Unfurl(), the stale unfurledMaterial overwrites
    /// the sail back to its previous color.
    /// </summary>
    internal static class SailColorLifecyclePatches
    {
        private static readonly AccessTools.FieldRef<ReefEffectAnimUniversal, Sail> ReefSailRef =
            InitFieldRef<ReefEffectAnimUniversal, Sail>("sail");
        private static readonly AccessTools.FieldRef<ReefEffectAnimUniversal, Material> UnfurledMaterialRef =
            InitFieldRef<ReefEffectAnimUniversal, Material>("unfurledMaterial");
        private static readonly AccessTools.FieldRef<ReefEffectAnimUniversal, bool> IsFurledRef =
            InitFieldRef<ReefEffectAnimUniversal, bool>("isFurled");

        private static readonly FieldInfo ReefSailField =
            typeof(ReefEffectAnimUniversal).GetField("sail", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo UnfurledMaterialField =
            typeof(ReefEffectAnimUniversal).GetField("unfurledMaterial", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo IsFurledField =
            typeof(ReefEffectAnimUniversal).GetField("isFurled", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SailClothField =
            typeof(Sail).GetField("cloth", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);

        private struct ColorMaterials { internal Material Cloth, Furled; }

        private static Renderer GetClothRenderer(Sail sail)
        {
            var cloth = sail != null ? SailClothField?.GetValue(sail) as Component : null;
            return cloth != null ? cloth.GetComponent<Renderer>() : null;
        }

        private static AccessTools.FieldRef<T, TField> InitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static Sail ReadSail(ReefEffectAnimUniversal reef)
        {
            if (reef == null) return null;
            if (ReefSailRef != null) return ReefSailRef(reef);
            return ReefSailField?.GetValue(reef) as Sail;
        }

        private static Material ReadUnfurledMaterial(ReefEffectAnimUniversal reef)
        {
            if (reef == null) return null;
            if (UnfurledMaterialRef != null) return UnfurledMaterialRef(reef);
            return UnfurledMaterialField?.GetValue(reef) as Material;
        }

        private static void WriteUnfurledMaterial(ReefEffectAnimUniversal reef, Material value)
        {
            if (reef == null) return;
            if (UnfurledMaterialRef != null) UnfurledMaterialRef(reef) = value;
            else UnfurledMaterialField?.SetValue(reef, value);
        }

        private static bool ReadIsFurled(ReefEffectAnimUniversal reef)
        {
            if (reef == null) return false;
            if (IsFurledRef != null) return IsFurledRef(reef);
            return IsFurledField?.GetValue(reef) is bool b && b;
        }

        internal static void Apply(Harmony harmony)
        {
            var hooks = new PatchHookCatalog();
            hooks.Install(typeof(Sail), "ChangeSailColor", new[] { typeof(int) }, m => harmony.Patch(m,
                prefix: Callback(nameof(PreChangeSailColor)), postfix: Callback(nameof(PostChangeSailColor))));
            hooks.Install(typeof(ReefEffectAnimUniversal), "Furl", Type.EmptyTypes, m => harmony.Patch(m,
                prefix: Callback(nameof(PreFurl)), postfix: Callback(nameof(PostFurl))));
            hooks.Install(typeof(ReefEffectAnimUniversal), "Unfurl", Type.EmptyTypes, m => harmony.Patch(m,
                postfix: Callback(nameof(PostUnfurl))));
            PatchHealth.Report("Sail color lifecycle", hooks);
        }

        private static HarmonyMethod Callback(string name)
            => new HarmonyMethod(typeof(SailColorLifecyclePatches).GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic));

        private static void Report(Exception error)
        {
            try { Plugin.Logger?.LogWarning("[SailColorLifecycle] " + error.Message); } catch { }
        }

        private static SailMaterialOwner EnsureOwner(Sail sail)
        {
            if (sail == null) return null;
            var owner = sail.GetComponent<SailMaterialOwner>();
            if (owner == null) owner = sail.gameObject.AddComponent<SailMaterialOwner>();
            return owner;
        }

        internal static bool IsVerifiedFurledSourcePair(Sail sail, ReefEffectAnimUniversal reef, Material source, Material worn)
        {
            if (sail == null || reef == null || source == null || worn == null) return false;
            var owner = sail.GetComponent<SailMaterialOwner>();
            if (owner == null) return false;
            if (!ReadIsFurled(reef) || ReadUnfurledMaterial(reef) != worn)
            {
                owner.ClearFurledPair(reef);
                return false;
            }
            return owner.MatchesFurledPair(reef, source, worn);
        }

        internal static void InvalidateFurledSourcePair(Sail sail, ReefEffectAnimUniversal reef = null)
        {
            if (sail == null) return;
            var owner = sail.GetComponent<SailMaterialOwner>();
            owner?.ClearFurledPair(reef);
        }

        internal static Material ResolvePrivateEmblemSource(
            Sail sail, Material source, Material worn, bool verifiedFurledPair, out Material nextWorn)
        {
            var owner = EnsureOwner(sail);
            return SailColorSourceOwnership.ResolveEmblemWritable(
                source, worn, owner.Owns(source), verifiedFurledPair, owner.Owns(worn), owner.Copy, out nextWorn);
        }
        // Observe native allocations against the exact renderer before the call. A name
        // ending in "(Instance)" alone does not prove that the material belongs to this sail.
        private static bool TrackNativeInstance(Sail sail, Material before, Material after)
        {
            if (sail == null || before == null || after == null || before == after || after == Refs.emptyMaterial) return false;
            if (after.name != before.name + " (Instance)") return false;
            var owner = EnsureOwner(sail);
            if (owner == null) return false;
            owner.Track(after);
            return owner.Owns(after);
        }
        private static bool PreChangeSailColor(Sail __instance, int newColor, out ColorMaterials __state)
        {
            __state = default;
            try
            {
                if (__instance == null) return true;
                var reef = __instance.GetComponent<ReefEffectAnimUniversal>();
                var clothR = GetClothRenderer(__instance);
                __state.Cloth = clothR != null ? clothR.sharedMaterial : null;
                __state.Furled = reef != null && reef.furledSail != null ? reef.furledSail.sharedMaterial : null;
                if (reef == null || !ReadIsFurled(reef))
                {
                    InvalidateFurledSourcePair(__instance, reef);
                    return true;
                }

                var colors = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.sailColors : null;
                if (colors == null || newColor < 0 || newColor >= colors.Length) return true;

                __instance.activeColor = newColor;
                Color targetColor = colors[newColor];
                var owner = EnsureOwner(__instance);


                if (reef.furledSail != null)
                {
                    var furledMat = reef.furledSail.material;
                    if (furledMat != null)
                    {
                        furledMat.color = targetColor;
                        TrackNativeInstance(__instance, __state.Furled, furledMat);
                    }
                }

                var unfurledMat = ReadUnfurledMaterial(reef);
                // PaintedCanvas already bakes the base color. Let its exact owner repaint,
                // never tint or clone the composited material stored by the reef.
                if (SailCustomizationCompat.TryRecolorFurledEmblem(__instance, reef, unfurledMat, targetColor, out var nextWorn))
                {
                    if (nextWorn != unfurledMat)
                    {
                        WriteUnfurledMaterial(reef, nextWorn);
                        owner?.ClearFurledPair(reef);
                        if (clothR != null && clothR.sharedMaterial == unfurledMat) clothR.sharedMaterial = nextWorn;
                    }
                    return false;
                }
                bool clothLive = clothR != null && clothR.sharedMaterial != null && clothR.sharedMaterial != Refs.emptyMaterial;
                if (unfurledMat != null && unfurledMat != Refs.emptyMaterial)
                {
                    bool clothSharedUnfurled = clothLive && clothR.sharedMaterial == unfurledMat;
                    if (owner == null || !owner.Owns(unfurledMat))
                    {
                        // Clone once so we never mutate a shared prefab or third-party asset.
                        unfurledMat = new Material(unfurledMat);
                        WriteUnfurledMaterial(reef, unfurledMat);
                        owner?.ClearFurledPair(reef);
                        owner?.Track(unfurledMat);
                    }

                    unfurledMat.color = targetColor;
                    if (clothSharedUnfurled)
                        clothR.material = unfurledMat;
                }
                if (clothLive && clothR.sharedMaterial != unfurledMat)
                {
                    var currentCloth = clothR.sharedMaterial;
                    if (owner != null && owner.Owns(currentCloth))
                    {
                        currentCloth.color = targetColor;
                    }
                    else
                    {
                        var clothMat = clothR.material;
                        if (clothMat != null && clothMat != Refs.emptyMaterial)
                        {
                            clothMat.color = targetColor;
                            TrackNativeInstance(__instance, currentCloth, clothMat);
                        }
                    }
                }

                // Skip vanilla body so cloth.material is not instantiated over Refs.emptyMaterial.
                return false;
            }
            catch (Exception e)
            {
                Report(e);
                return true;
            }
        }

        private static void PostChangeSailColor(Sail __instance, bool __runOriginal, ColorMaterials __state)
        {
            if (!__runOriginal || __instance == null) return;
            try
            {
                var clothR = GetClothRenderer(__instance);
                var reef = __instance.GetComponent<ReefEffectAnimUniversal>();
                if (clothR != null)
                {
                    var afterCloth = clothR.sharedMaterial;
                    if (afterCloth != __state.Cloth) InvalidateFurledSourcePair(__instance, reef);
                    TrackNativeInstance(__instance, __state.Cloth, afterCloth);
                }
                if (reef != null && reef.furledSail != null)
                    TrackNativeInstance(__instance, __state.Furled, reef.furledSail.sharedMaterial);
            }
            catch (Exception e) { Report(e); }
        }

        private static void PreFurl(ReefEffectAnimUniversal __instance, out Material __state)
        {
            __state = null;
            try
            {
                if (__instance == null) return;
                var sail = ReadSail(__instance) ?? __instance.GetComponent<Sail>();
                InvalidateFurledSourcePair(sail, __instance);
                var cloth = GetClothRenderer(sail);
                if (cloth != null) __state = cloth.sharedMaterial;
            }
            catch (Exception e) { Report(e); }
        }

        private static void PostFurl(ReefEffectAnimUniversal __instance, Material __state)
        {
            if (__instance == null) return;
            try
            {
                var sail = ReadSail(__instance);
                if (sail == null) sail = __instance.GetComponent<Sail>();
                InvalidateFurledSourcePair(sail, __instance);
                var after = ReadUnfurledMaterial(__instance);
                if (TrackNativeInstance(sail, __state, after) && ReadIsFurled(__instance))
                    EnsureOwner(sail)?.RecordFurledPair(__instance, __state, after);
            }
            catch (Exception e) { Report(e); }
        }

        private static void PostUnfurl(ReefEffectAnimUniversal __instance)
        {
            if (__instance == null) return;
            try
            {
                var sail = ReadSail(__instance) ?? __instance.GetComponent<Sail>();
                InvalidateFurledSourcePair(sail, __instance);
            }
            catch (Exception e) { Report(e); }
        }

        // Native Unfurl restores the material stored at Furl (or updated at ChangeSailColor).
        // No post-unfurl palette correction: the renderer may now belong to Sail Emblems,
        // a damage effect or another mod, and its colors need not equal the native palette.
        internal static void ReleaseMaterialsUnder(GameObject root)
        {
            if (root == null) return;
            foreach (var owner in root.GetComponentsInChildren<SailMaterialOwner>(true))
                if (owner != null) owner.Release();
        }

        internal static void StripInheritedUnder(GameObject root)
        {
            if (root == null) return;
            foreach (var owner in root.GetComponentsInChildren<SailMaterialOwner>(true))
                if (owner != null)
                {
                    owner.Release();
                    UnityEngine.Object.DestroyImmediate(owner);
                }
        }

        internal sealed class SailMaterialOwner : MonoBehaviour
        {
            private readonly HashSet<Material> _owned = new HashSet<Material>();
            private readonly FurledMaterialPair<ReefEffectAnimUniversal, Material> _furledPair =
                new FurledMaterialPair<ReefEffectAnimUniversal, Material>();
            private bool _released;

            internal bool Owns(Material material) => !_released && material != null && _owned.Contains(material);

            internal void Track(Material material)
            {
                if (_released || material == null || material == Refs.emptyMaterial) return;
                _owned.Add(material);
            }

            internal void RecordFurledPair(ReefEffectAnimUniversal reef, Material before, Material after)
            {
                if (_released || reef == null || before == null || after == null)
                {
                    _furledPair.Clear();
                    return;
                }
                _furledPair.Record(reef, before, after, Owns(after), Refs.emptyMaterial);
            }

            internal bool MatchesFurledPair(ReefEffectAnimUniversal reef, Material source, Material worn)
            {
                if (_released || reef == null || source == null || worn == null) return false;
                return _furledPair.Matches(reef, source, worn, Owns(worn), Refs.emptyMaterial, m => m != null);
            }

            internal void ClearFurledPair(ReefEffectAnimUniversal reef = null)
            {
                if (reef == null) _furledPair.Clear();
                else _furledPair.ClearForReef(reef);
            }

            internal Material Copy(Material source)
            {
                var copy = new Material(source);
                Track(copy);
                return copy;
            }
            private void OnDestroy() => Release();

            internal void Release()
            {
                if (_released) return;
                _released = true;
                try
                {
                    foreach (var mat in _owned)
                        if (mat != null && mat != Refs.emptyMaterial)
                            Destroy(mat);
                }
                catch (Exception e) { Report(e); }
                finally
                {
                    _furledPair.Clear();
                    _owned.Clear();
                }
            }
        }
    }
}
