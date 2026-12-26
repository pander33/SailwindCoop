using System;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Shared visual-only prefab mesh builder used by both <see cref="PlayerBelt"/> (belt copies)
    /// and <see cref="PlayerSync"/> (unbought shop items held in a remote player's hand).
    /// Keeps both subsystems decoupled while producing pure visual meshes with zero colliders,
    /// rigidbodies, or gameplay scripts.
    /// </summary>
    internal static class PrefabVisualCopy
    {
        private static AccessTools.FieldRef<ShipItemLight, Renderer> _lampPaper;
        private static AccessTools.FieldRef<ShipItemLight, Material> _lampPaperOff;
        private static bool _lampPaperFieldsTried;

        private static void ResolveLampPaperFields()
        {
            if (_lampPaperFieldsTried) return;
            _lampPaperFieldsTried = true;
            try { _lampPaper = AccessTools.FieldRefAccess<ShipItemLight, Renderer>("paperRenderer"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[PrefabVisualCopy] ShipItemLight.paperRenderer: " + e.Message); }
            try { _lampPaperOff = AccessTools.FieldRefAccess<ShipItemLight, Material>("paperOffMat"); }
            catch (Exception e) { Plugin.Logger.LogWarning("[PrefabVisualCopy] ShipItemLight.paperOffMat: " + e.Message); }
        }

        internal static void TryReadLampPaper(ShipItemLight lamp, out Renderer paper, out Material paperOff)
        {
            paper = null;
            paperOff = null;
            if (lamp == null) return;
            ResolveLampPaperFields();
            try
            {
                paper = _lampPaper != null ? _lampPaper(lamp) : null;
                paperOff = _lampPaperOff != null ? _lampPaperOff(lamp) : null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[PrefabVisualCopy] lamp paper fields: " + e.Message);
            }
        }

        /// <summary>Renderers a player sees on the item: enabled, in active objects, and of the
        /// first level of detail only, so a lower level is not drawn over it.</summary>
        internal static List<MeshRenderer> VisibleRenderers(GameObject prefab)
        {
            var result = new List<MeshRenderer>();
            HashSet<Renderer> lowerDetail = null;
            foreach (var group in prefab.GetComponentsInChildren<LODGroup>(false))
            {
                var levels = group.GetLODs();
                for (int i = 1; i < levels.Length; i++)
                    foreach (var r in levels[i].renderers)
                        if (r != null) (lowerDetail ?? (lowerDetail = new HashSet<Renderer>())).Add(r);
            }
            foreach (var r in prefab.GetComponentsInChildren<MeshRenderer>(false))
                if (r.enabled && (lowerDetail == null || !lowerDetail.Contains(r))) result.Add(r);
            return result;
        }

        /// <summary>Puts <paramref name="part"/> under <paramref name="parent"/> where
        /// <paramref name="source"/> sits relative to the prefab root <paramref name="origin"/>.</summary>
        internal static void PlaceLike(Transform part, Transform parent, Transform origin, Transform source)
        {
            part.SetParent(parent, false);
            part.localPosition = origin.InverseTransformPoint(source.position);
            part.localRotation = Quaternion.Inverse(origin.rotation) * source.rotation;
            Vector3 o = origin.lossyScale, s = source.lossyScale;
            part.localScale = new Vector3(
                s.x / (Mathf.Abs(o.x) > 1e-4f ? o.x : 1f),
                s.y / (Mathf.Abs(o.y) > 1e-4f ? o.y : 1f),
                s.z / (Mathf.Abs(o.z) > 1e-4f ? o.z : 1f));
        }

        /// <summary>
        /// Visual-only mesh copy of a prefab for showing an unbought shop item in a remote
        /// player's hand. Zero colliders, rigidbodies, or gameplay scripts.
        /// </summary>
        internal static GameObject BuildHeldPreview(int prefabIndex, int layer, out Vector3 baseScale, out bool isBig)
        {
            baseScale = Vector3.one;
            isBig = false;
            var dir = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (dir == null || prefabIndex <= 0 || prefabIndex >= dir.Length || dir[prefabIndex] == null) return null;
            GameObject prefab = dir[prefabIndex];
            Transform origin = prefab.transform;
            Vector3 s = origin.localScale;
            if (Mathf.Abs(s.x) > 1e-4f && Mathf.Abs(s.y) > 1e-4f && Mathf.Abs(s.z) > 1e-4f)
                baseScale = s;
            isBig = prefab.GetComponent<ShipItem>() is ShipItem shipItem && shipItem.big;

            var go = new GameObject(prefab.name + " (unsold preview)");
            go.layer = layer;

            Renderer paper = null;
            Material paperOff = null;
            var lamp = prefab.GetComponent<ShipItemLight>();
            if (lamp != null)
                TryReadLampPaper(lamp, out paper, out paperOff);

            bool isSpyglass = prefabIndex >= 160 && prefabIndex <= 162 && prefab.GetComponent<ShipItemSpyglass>() != null;
            foreach (var renderer in VisibleRenderers(prefab))
            {
                var filter = renderer.GetComponent<MeshFilter>();
                if (filter == null || filter.sharedMesh == null) continue;
                if (isSpyglass && renderer.transform == origin) continue;
                var part = new GameObject(renderer.name);
                part.layer = layer;
                PlaceLike(part.transform, go.transform, origin, renderer.transform);
                part.AddComponent<MeshFilter>().sharedMesh = filter.sharedMesh;
                var mesh = part.AddComponent<MeshRenderer>();
                mesh.sharedMaterials = renderer.sharedMaterials;
                if (renderer == paper && paperOff != null)
                    mesh.sharedMaterial = paperOff;
                mesh.shadowCastingMode = renderer.shadowCastingMode;
            }

            if (go.transform.childCount == 0)
            {
                foreach (var skinned in prefab.GetComponentsInChildren<SkinnedMeshRenderer>(false))
                {
                    if (!skinned.enabled || skinned.sharedMesh == null) continue;
                    var part = new GameObject(skinned.name);
                    part.layer = layer;
                    PlaceLike(part.transform, go.transform, origin, skinned.transform);
                    part.AddComponent<MeshFilter>().sharedMesh = skinned.sharedMesh;
                    var mesh = part.AddComponent<MeshRenderer>();
                    mesh.sharedMaterials = skinned.sharedMaterials;
                    mesh.shadowCastingMode = skinned.shadowCastingMode;
                }
            }

            if (go.transform.childCount == 0)
            {
                UnityEngine.Object.Destroy(go);
                return null;
            }
            return go;
        }
    }
}
