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
                postfix: Callback(nameof(PostFurl))));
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

        private static Material GetPrefabClothSharedMaterial(Sail sail)
        {
            var prefabs = PrefabsDirectory.instance?.sails;
            if (sail == null || prefabs == null || sail.prefabIndex < 0 || sail.prefabIndex >= prefabs.Length)
                return null;
            var prefab = prefabs[sail.prefabIndex];
            var prefabSail = prefab != null ? prefab.GetComponent<Sail>() : null;
            var renderer = GetClothRenderer(prefabSail);
            return renderer != null ? renderer.sharedMaterial : null;
        }

        private static Material GetPrefabFurledSharedMaterial(Sail sail)
        {
            var prefabs = PrefabsDirectory.instance?.sails;
            if (sail == null || prefabs == null || sail.prefabIndex < 0 || sail.prefabIndex >= prefabs.Length)
                return null;
            var prefab = prefabs[sail.prefabIndex];
            var prefabReef = prefab != null ? prefab.GetComponent<ReefEffectAnimUniversal>() : null;
            return prefabReef != null && prefabReef.furledSail != null ? prefabReef.furledSail.sharedMaterial : null;
        }

        private static void TrackIfOwned(Sail sail, Material material, Material prefabShared)
        {
            if (sail == null || material == null || material == Refs.emptyMaterial) return;
            if (prefabShared != null && material == prefabShared) return;
            var owner = sail.GetComponent<SailMaterialOwner>() ?? sail.gameObject.AddComponent<SailMaterialOwner>();
            owner.Track(material);
        }

        private static bool PreChangeSailColor(Sail __instance, int newColor)
        {
            try
            {
                if (__instance == null) return true;
                var reef = __instance.GetComponent<ReefEffectAnimUniversal>();
                if (reef == null || !ReadIsFurled(reef)) return true;

                var colors = PrefabsDirectory.instance?.sailColors;
                if (colors == null || newColor < 0 || newColor >= colors.Length) return true;

                __instance.activeColor = newColor;
                Color targetColor = colors[newColor];

                if (reef.furledSail != null)
                {
                    var furledMat = reef.furledSail.material;
                    if (furledMat != null)
                    {
                        furledMat.color = targetColor;
                        TrackIfOwned(__instance, furledMat, GetPrefabFurledSharedMaterial(__instance));
                    }
                }

                var unfurledMat = ReadUnfurledMaterial(reef);
                if (unfurledMat != null && unfurledMat != Refs.emptyMaterial)
                {
                    var prefabCloth = GetPrefabClothSharedMaterial(__instance);
                    if (prefabCloth != null && unfurledMat == prefabCloth)
                    {
                        // Clone once so we never mutate the shared prefab material asset.
                        unfurledMat = new Material(unfurledMat);
                        WriteUnfurledMaterial(reef, unfurledMat);
                    }
                    unfurledMat.color = targetColor;
                    TrackIfOwned(__instance, unfurledMat, prefabCloth);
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

        private static void PostChangeSailColor(Sail __instance, bool __runOriginal)
        {
            if (!__runOriginal || __instance == null) return;
            try
            {
                var clothR = GetClothRenderer(__instance);
                if (clothR != null)
                    TrackIfOwned(__instance, clothR.sharedMaterial, GetPrefabClothSharedMaterial(__instance));
                var reef = __instance.GetComponent<ReefEffectAnimUniversal>();
                if (reef != null && reef.furledSail != null)
                    TrackIfOwned(__instance, reef.furledSail.sharedMaterial, GetPrefabFurledSharedMaterial(__instance));
            }
            catch (Exception e) { Report(e); }
        }

        private static void PostFurl(ReefEffectAnimUniversal __instance)
        {
            if (__instance == null) return;
            try
            {
                var sail = ReadSail(__instance) ?? __instance.GetComponent<Sail>();
                if (sail == null) return;
                var unfurled = ReadUnfurledMaterial(__instance);
                TrackIfOwned(sail, unfurled, GetPrefabClothSharedMaterial(sail));
            }
            catch (Exception e) { Report(e); }
        }

        private static void PostUnfurl(ReefEffectAnimUniversal __instance)
        {
            if (__instance == null) return;
            try
            {
                var sail = ReadSail(__instance) ?? __instance.GetComponent<Sail>();
                var clothR = GetClothRenderer(sail);
                if (sail == null || clothR == null) return;
                var colors = PrefabsDirectory.instance?.sailColors;
                if (colors == null || sail.activeColor < 0 || sail.activeColor >= colors.Length) return;

                var current = clothR.sharedMaterial;
                if (current == null || current == Refs.emptyMaterial) return;

                var prefabCloth = GetPrefabClothSharedMaterial(sail);
                Color targetColor = colors[sail.activeColor];
                if (current.color != targetColor)
                {
                    var mat = clothR.material;
                    if (mat != null && mat != Refs.emptyMaterial)
                    {
                        mat.color = targetColor;
                        WriteUnfurledMaterial(__instance, mat);
                        TrackIfOwned(sail, mat, prefabCloth);
                    }
                }
                else
                {
                    TrackIfOwned(sail, current, prefabCloth);
                }
            }
            catch (Exception e) { Report(e); }
        }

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
                if (owner != null) UnityEngine.Object.DestroyImmediate(owner);
        }

        internal sealed class SailMaterialOwner : MonoBehaviour
        {
            private readonly HashSet<Material> _owned = new HashSet<Material>();
            private bool _released;

            internal void Track(Material material)
            {
                if (_released || material == null || material == Refs.emptyMaterial) return;
                _owned.Add(material);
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
                finally { _owned.Clear(); }
            }
        }
    }
}
