using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public static partial class BoatColorsCompat
    {
        private static MethodInfo _cache;
        private static FieldInfo _defaults;
        private static readonly string[] Parts = { " hull", " cabin", " trim" };
        private static readonly Dictionary<ushort, GameObject> CloneBodies = new Dictionary<ushort, GameObject>();
        private static readonly Dictionary<ushort, string> CloneNames = new Dictionary<ushort, string>();
        private const string VesselPrefix = "vessel:";
        private const string CloneMark = "_CoopClone_";
        // A ship put into storage loses its hull and gets a new one when it returns. The server
        // sends saved paint only at join, so keep the last colours of every cloned ship.
        private static readonly Dictionary<string, BoatColorStateMsg> _vesselPaint =
            new Dictionary<string, BoatColorStateMsg>(StringComparer.Ordinal);

        private static void InstallCacheHooks(Harmony harmony)
        {
            if (_cache == null || _defaults == null) return;
            try
            {
                harmony.Patch(_cache, prefix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(BeforeCache)));
                var add = AccessTools.DeclaredMethod(_cache.DeclaringType, "AddMaterialEntry",
                    new[] { typeof(string), typeof(Renderer), typeof(int) });
                if (add != null)
                    harmony.Patch(add, postfix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(BindHull)));
                var save = AccessTools.DeclaredMethod(_cache.DeclaringType, "SaveColors", Type.EmptyTypes);
                if (save != null)
                    harmony.Patch(save, postfix: new HarmonyMethod(typeof(BoatColorsCompat), nameof(DropSavedClones)));
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Cache hooks: " + e.Message); }
        }

        // The plugin keeps the previous scene's materials. Rebuild only the hull being cached.
        // Its second call from PurchasableBoat.Awake on a clone has a non-stock slot and does nothing.
        private static void BeforeCache(Transform __0)
        {
            try
            {
                var save = __0 != null ? __0.GetComponent<SaveableObject>() : null;
                if (save == null) return;
                switch (save.sceneIndex)
                {
                    case 10: case 20: case 40: case 50: case 80: case 90:
                        ForgetMaterials(__0.name);
                        break;
                }
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Cache: " + e.Message); }
        }

        // Boat Colors 0.2.2 writes into a copy of Renderer.materials for multi-material hulls.
        private static void BindHull(string __0, Renderer __1)
        {
            try
            {
                var paint = MaterialOf(__0);
                if (paint == null || __1 == null) return;
                var materials = __1.sharedMaterials;
                int last = materials.Length - 1;
                if (last < 0 || materials[last] == paint) return;
                materials[last] = paint;
                __1.sharedMaterials = materials;
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Hull: " + e.Message); }
        }

        internal static void CacheClone(SaveableObject body, int prefab, int slot)
        {
            // Pristine prototypes have slot zero. Cache3 selects renderer paths by
            // stock slot, so expose that slot only on the unregistered, inactive copy.
            if (_cache == null || !SyncEnabled || body == null || body.gameObject.activeInHierarchy ||
                slot <= 0 || slot >= ushort.MaxValue) return;
            int previous = body.sceneIndex;
            try
            {
                body.sceneIndex = prefab;
                ForgetMaterials(body.name);
                _cache.Invoke(null, new object[] { body.transform });
                UseTemplateDefaults(body.name);
                CloneBodies[(ushort)slot] = body.gameObject;
                CloneNames[(ushort)slot] = body.name;
                RequeueClonePaint();
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Clone: " + e.GetBaseException().Message); }
            finally { body.sceneIndex = previous; }
        }

        // The prototype shares the stock hull's painted material, so the mod caches the colour that
        // ship wears now as the default of this one.
        private static void UseTemplateDefaults(string clone)
        {
            var defaults = _defaults?.GetValue(null) as IDictionary;
            int mark = clone.LastIndexOf(CloneMark, StringComparison.Ordinal);
            if (defaults == null || mark < 0) return;
            foreach (string part in Parts)
            {
                var material = MaterialOf(clone + part);
                if (material == null || !(defaults[clone.Substring(0, mark) + part] is Color color)) continue;
                material.color = color;
                defaults[clone + part] = color;
            }
        }

        private static void RequeueClonePaint()
        {
            if (_vesselPaint.Count == 0) return;
            bool queued = false;
            foreach (var paint in _vesselPaint)
            {
                if (_pendingColors.Count >= MaxPendingColors && !_pendingColors.ContainsKey(paint.Key)) break;
                _pendingColors[paint.Key] = paint.Value;
                queued = true;
            }
            if (queued) _nextPendingPoll = 0f;
        }

        private static void RememberVesselPaint(BoatColorStateMsg msg)
        {
            if (!msg.Key.StartsWith(VesselPrefix, StringComparison.Ordinal)) return;
            if (_vesselPaint.Count < MaxPendingColors || _vesselPaint.ContainsKey(msg.Key))
                _vesselPaint[msg.Key] = msg;
        }

        // The same slot can hold another ship in the next session. The server keeps paint by vessel ID.
        private static void DropSavedClones()
        {
            try
            {
                if (GameState.modData != null && GameState.modData.TryGetValue(Guid, out string saved) && saved != null)
                    GameState.modData[Guid] = WithoutClones(saved);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Save: " + e.Message); }
        }

        private static string WithoutClones(string saved) => string.Join(",",
            Array.FindAll(saved.Split(','), entry => entry.IndexOf(CloneMark, StringComparison.Ordinal) < 0));

        private static void ForgetMaterials(string name)
        {
            var mats = _boatMats?.GetValue(null) as IDictionary;
            var defaults = _defaults?.GetValue(null) as IDictionary;
            foreach (string part in Parts)
            {
                mats?.Remove(name + part);
                defaults?.Remove(name + part);
            }
        }

        internal static void OnVesselRemoved(Guid vesselId, string reason)
        {
            // The ordinary successful sale has no error reason; storage and admin
            // hides are temporary and must keep the last palette.
            if (vesselId == System.Guid.Empty || !string.IsNullOrEmpty(reason)) return;
            string key = VesselPrefix + vesselId.ToString("N");
            foreach (string part in Parts)
            {
                _vesselPaint.Remove(key + part);
                _pendingColors.Remove(key + part);
                _pendingOutgoing.Remove(key + part);
            }
        }

        // Read the native per-body defaults, not the current material colour of
        // another hull. The binding itself remains for the next server baseline.
        private static void RestoreCloneDefaults(string clone, IDictionary defaults, Action<string, object> apply)
        {
            if (defaults == null) return;
            foreach (string part in Parts)
            {
                string key = clone + part;
                if (defaults.Contains(key)) apply(key, defaults[key]);
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static void ResetClones()
        {
            // Keep still-loaded clones across fast in-place reconnects; DynamicBoatCloneManager.ClearAllClones
            // calls ReleaseClone on full teardown, while destroyed Unity objects are pruned here.
            List<ushort> dead = null;
            try
            {
                foreach (var pair in CloneBodies)
                {
                    if (pair.Value == null) (dead ?? (dead = new List<ushort>())).Add(pair.Key);
                    else if (CloneNames.TryGetValue(pair.Key, out string name))
                        RestoreCloneDefaults(name, _defaults?.GetValue(null) as IDictionary, (key, value) =>
                        {
                            var material = MaterialOf(key);
                            if (material != null && value is Color color) material.color = color;
                        });
                }
                if (dead != null)
                    for (int i = 0; i < dead.Count; i++)
                    {
                        ushort slot = dead[i];
                        CloneBodies.Remove(slot);
                        if (CloneNames.TryGetValue(slot, out string deadName))
                        {
                            CloneNames.Remove(slot);
                            ForgetMaterials(deadName);
                        }
                    }
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Reset clones: " + e.Message); }
        }

        internal static void ReleaseClone(GameObject body)
        {
            if (CloneBodies.Count == 0 || body == null) return;
            try
            {
                var save = body.GetComponent<SaveableObject>();
                if (save == null || !CloneBodies.TryGetValue((ushort)save.sceneIndex, out var current) || current != body) return;
                CloneBodies.Remove((ushort)save.sceneIndex);
                CloneNames.Remove((ushort)save.sceneIndex);
                ForgetMaterials(body.name);
            }
            catch (Exception e) { Plugin.Logger?.LogWarning("[BoatColorsCompat] Release: " + e.Message); }
        }

        // A clone name includes a reusable scene slot. Only its persistent vessel ID travels.
        private static string WireKey(string local)
        {
            foreach (var pair in CloneBodies)
            {
                if (pair.Value == null) continue;
                foreach (string part in Parts)
                    if (local == pair.Value.name + part)
                        return ModApiRuntime.TryResolveVesselId(pair.Key, out var id) && id != System.Guid.Empty
                            ? VesselPrefix + id.ToString("N") + part : null;
            }
            return local;
        }

        private static string LocalKey(string wire)
        {
            if (!wire.StartsWith(VesselPrefix, StringComparison.Ordinal)) return wire;
            int end = VesselPrefix.Length + 32;
            if (wire.Length <= end || !System.Guid.TryParseExact(wire.Substring(VesselPrefix.Length, 32), "N", out var id) ||
                !ModApiRuntime.TryGetVesselBoatIndex(id, out ushort slot) ||
                !CloneBodies.TryGetValue(slot, out var body) || body == null) return null;
            string part = wire.Substring(end);
            return Array.IndexOf(Parts, part) >= 0 ? body.name + part : null;
        }
    }
}
