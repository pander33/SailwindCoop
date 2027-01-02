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

        private static PrefabsDirectory _cachedDirectory;
        private static int _cachedSailCount;
        private static readonly HashSet<Material> PrefabSharedMaterials = new HashSet<Material>();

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

        private static void RefreshPrefabMaterialCache()
        {
            var directory = PrefabsDirectory.instance;
            var prefabs = directory != null ? directory.sails : null;
            int count = prefabs != null ? prefabs.Length : 0;
            if (ReferenceEquals(_cachedDirectory, directory) && _cachedSailCount == count && directory != null)
                return;

            PrefabSharedMaterials.Clear();
            _cachedDirectory = directory;
            _cachedSailCount = count;
            if (prefabs == null) return;

            for (int i = 0; i < prefabs.Length; i++)
            {
                var prefab = prefabs[i];
                if (prefab == null) continue;
                var prefabSail = prefab.GetComponent<Sail>();
                var clothR = GetClothRenderer(prefabSail);
                if (clothR != null && clothR.sharedMaterial != null)
                    PrefabSharedMaterials.Add(clothR.sharedMaterial);
                var prefabReef = prefab.GetComponent<ReefEffectAnimUniversal>();
                if (prefabReef != null && prefabReef.furledSail != null && prefabReef.furledSail.sharedMaterial != null)
                    PrefabSharedMaterials.Add(prefabReef.furledSail.sharedMaterial);
            }
        }

        // Never mutate or destroy a shared prefab asset, even when prefabIndex is unset or modded.
        private static bool IsSharedOrForeignAsset(SailMaterialOwner owner, Material material)
        {
            if (material == null || material == Refs.emptyMaterial) return true;
            if (owner != null && owner.Owns(material)) return false;
            RefreshPrefabMaterialCache();
            if (PrefabSharedMaterials.Contains(material)) return true;
            string name = material.name;
            return string.IsNullOrEmpty(name) || !name.EndsWith(" (Instance)", StringComparison.Ordinal);
        }

        private static SailMaterialOwner EnsureOwner(Sail sail)
        {
            if (sail == null) return null;
            var owner = sail.GetComponent<SailMaterialOwner>();
            if (owner == null) owner = sail.gameObject.AddComponent<SailMaterialOwner>();
            return owner;
        }

        private static void TrackIfOwned(Sail sail, Material material)
        {
            if (sail == null || material == null || material == Refs.emptyMaterial) return;
            var existing = sail.GetComponent<SailMaterialOwner>();
            if (IsSharedOrForeignAsset(existing, material)) return;
            var owner = existing != null ? existing : sail.gameObject.AddComponent<SailMaterialOwner>();
            owner.Track(material);
        }

        private static bool PreChangeSailColor(Sail __instance, int newColor)
        {
            try
            {
                if (__instance == null) return true;
                var reef = __instance.GetComponent<ReefEffectAnimUniversal>();
                if (reef == null || !ReadIsFurled(reef)) return true;

                var colors = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.sailColors : null;
                if (colors == null || newColor < 0 || newColor >= colors.Length) return true;

                __instance.activeColor = newColor;
                Color targetColor = colors[newColor];
                var owner = EnsureOwner(__instance);
                owner?.RecordColorApplied();

                if (reef.furledSail != null)
                {
                    var furledMat = reef.furledSail.material;
                    if (furledMat != null)
                    {
                        furledMat.color = targetColor;
                        TrackIfOwned(__instance, furledMat);
                    }
                }

                var unfurledMat = ReadUnfurledMaterial(reef);
                var clothR = GetClothRenderer(__instance);
                bool clothLive = clothR != null && clothR.sharedMaterial != null && clothR.sharedMaterial != Refs.emptyMaterial;
                if (unfurledMat != null && unfurledMat != Refs.emptyMaterial)
                {
                    bool clothSharedUnfurled = clothLive && clothR.sharedMaterial == unfurledMat;
                    if (IsSharedOrForeignAsset(owner, unfurledMat))
                    {
                        // Clone once so we never mutate a shared prefab or third-party asset.
                        unfurledMat = new Material(unfurledMat);
                        WriteUnfurledMaterial(reef, unfurledMat);
                        owner?.Track(unfurledMat);
                    }
                    else
                    {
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
                            TrackIfOwned(__instance, clothMat);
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

        private static void PostChangeSailColor(Sail __instance, bool __runOriginal)
        {
            if (!__runOriginal || __instance == null) return;
            try
            {
                var owner = EnsureOwner(__instance);
                owner?.RecordColorApplied();
                var clothR = GetClothRenderer(__instance);
                if (clothR != null)
                    TrackIfOwned(__instance, clothR.sharedMaterial);
                var reef = __instance.GetComponent<ReefEffectAnimUniversal>();
                if (reef != null && reef.furledSail != null)
                    TrackIfOwned(__instance, reef.furledSail.sharedMaterial);
            }
            catch (Exception e) { Report(e); }
        }

        private static void PostFurl(ReefEffectAnimUniversal __instance)
        {
            if (__instance == null) return;
            try
            {
                var sail = ReadSail(__instance);
                if (sail == null) sail = __instance.GetComponent<Sail>();
                if (sail == null) return;
                TrackIfOwned(sail, ReadUnfurledMaterial(__instance));
            }
            catch (Exception e) { Report(e); }
        }

        private static void PostUnfurl(ReefEffectAnimUniversal __instance)
        {
            if (__instance == null) return;
            try
            {
                var sail = ReadSail(__instance);
                if (sail == null) sail = __instance.GetComponent<Sail>();
                var clothR = GetClothRenderer(sail);
                if (sail == null || clothR == null) return;

                var current = clothR.sharedMaterial;
                if (current == null || current == Refs.emptyMaterial) return;
                TrackIfOwned(sail, current);

                // Only reconcile sails whose color was explicitly applied via ChangeSailColor,
                // so untouched stock sails or third-party tint mods are never overwritten.
                var owner = sail.GetComponent<SailMaterialOwner>();
                if (owner == null || !owner.HasAppliedColor) return;

                var colors = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.sailColors : null;
                if (colors == null || sail.activeColor < 0 || sail.activeColor >= colors.Length) return;

                Color targetColor = colors[sail.activeColor];
                if (current.color != targetColor)
                {
                    if (owner.Owns(current))
                    {
                        current.color = targetColor;
                        WriteUnfurledMaterial(__instance, current);
                    }
                    else
                    {
                        var mat = clothR.material;
                        if (mat != null && mat != Refs.emptyMaterial)
                        {
                            mat.color = targetColor;
                            WriteUnfurledMaterial(__instance, mat);
                            owner.Track(mat);
                        }
                    }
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
                if (owner != null)
                {
                    owner.Release();
                    UnityEngine.Object.DestroyImmediate(owner);
                }
        }

        internal sealed class SailMaterialOwner : MonoBehaviour
        {
            private readonly HashSet<Material> _owned = new HashSet<Material>();
            private bool _released;
            internal bool HasAppliedColor { get; private set; }

            internal void RecordColorApplied() => HasAppliedColor = true;

            internal bool Owns(Material material) => !_released && material != null && _owned.Contains(material);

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
