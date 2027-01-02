using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // Instantiate copies the hull, but BoatCustomColors.ApplyPartColor writes directly
    // to the referenced material asset. Give each hull its own writable palette.
    internal sealed class BoatClonePaint : MonoBehaviour
    {
        private readonly List<Material> _owned = new List<Material>(6);

        // A live template can already be painted. Awake on the copy would then
        // remember that mutable paint as the default for LoadColors(-1).
        internal static void RestoreDefaults(GameObject body, GameObject template)
        {
            var colors = body.GetComponent<BoatCustomColors>();
            var source = template.GetComponent<BoatCustomColors>();
            if (colors == null || source == null) return;

            // Reading Renderer.materials can instantiate the paint. Its reference
            // then differs from painted*Mat even though the same color is selected.
            int[] selected = null;
            try { selected = source.GetCurrentColors(); }
            catch (System.NullReferenceException) when (!template.activeInHierarchy)
            {
                // Before Awake there is no currentColors array. Match direct bindings only.
            }
            catch (System.Exception e) { Plugin.Logger?.LogWarning("[BoatClone] Reading template colors: " + e.Message); }

            void Restore(int index, MeshRenderer[] parts, Material paint, string field)
            {
                if (paint == null || parts == null || parts.Length == 0) return;
                bool painted = selected != null && index < selected.Length && selected[index] >= 0;
                Material original = null;
                foreach (var part in parts)
                {
                    if (part == null || !part.transform.IsChildOf(body.transform)) continue;
                    var slots = part.sharedMaterials;
                    if (slots.Length == 0) continue;
                    int slot = slots.Length == 1 ? 0 : 1; // BoatCustomColors.ApplyMaterial
                    var current = slots[slot];
                    bool instanced = current != null && current.name.EndsWith(" (Instance)", System.StringComparison.Ordinal);
                    if (!painted && current != paint && !instanced) continue;
                    original ??= typeof(BoatCustomColors).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)
                        ?.GetValue(source) as Material;
                    if (original == null)
                    {
                        Plugin.Logger?.LogWarning("[BoatClone] Missing stock paint material: " + field);
                        return;
                    }
                    if (current == original) continue;
                    slots[slot] = original;
                    part.sharedMaterials = slots;
                }
            }

            try
            {
                Restore(0, colors.trims, colors.paintedTrimMat, "initialTrimMat");
                Restore(1, colors.mainHulls, colors.paintedMainHullMat, "initialMainHullMat");
                Restore(1, colors.mainHullsExtra, colors.paintedMainHullExtraMat, "initialMainHullExtraMat");
                Restore(2, colors.upperHulls, colors.paintedUpperHullMat, "initialUpperHullMat");
                Restore(3, colors.roofs, colors.paintedRoofMat, "initialRoofMat");
                Restore(4, colors.masts, colors.paintedMastMat, "initialMastMat");
            }
            catch (System.Exception e) { Plugin.Logger?.LogWarning("[BoatClone] Restoring stock paint: " + e.Message); }
        }

        internal static void StripInherited(GameObject body)
        {
            if (body == null) return;
            foreach (var existing in body.GetComponents<BoatClonePaint>())
                if (existing != null)
                {
                    existing.Release();
                    DestroyImmediate(existing);
                }
        }

        internal static bool Owns(GameObject body, Material material)
        {
            if (body == null || material == null) return false;
            foreach (var owner in body.GetComponents<BoatClonePaint>())
                if (owner != null && owner._owned.Contains(material)) return true;
            return false;
        }

        internal static void Isolate(GameObject body)
        {
            var colors = body.GetComponent<BoatCustomColors>();
            if (colors == null) return;

            StripInherited(body);
            var owner = body.AddComponent<BoatClonePaint>();
            colors.paintedTrimMat = owner.Copy(colors.paintedTrimMat);
            colors.paintedMainHullMat = owner.Copy(colors.paintedMainHullMat);
            colors.paintedMainHullExtraMat = owner.Copy(colors.paintedMainHullExtraMat);
            colors.paintedUpperHullMat = owner.Copy(colors.paintedUpperHullMat);
            colors.paintedRoofMat = owner.Copy(colors.paintedRoofMat);
            colors.paintedMastMat = owner.Copy(colors.paintedMastMat);
        }

        private Material Copy(Material source)
        {
            if (source == null) return null;
            var copy = new Material(source);
            _owned.Add(copy);
            return copy;
        }

        // Unity skips OnDestroy if creation failed or the parent never became active.
        internal static void ReleaseBeforeDestroy(GameObject body)
        {
            if (body == null) return;
            foreach (var owner in body.GetComponents<BoatClonePaint>())
                if (owner != null) owner.Release();
        }

        private void OnDestroy() => Release();

        private void Release()
        {
            foreach (var material in _owned)
                if (material != null) Destroy(material);
            _owned.Clear();
        }
    }
}
