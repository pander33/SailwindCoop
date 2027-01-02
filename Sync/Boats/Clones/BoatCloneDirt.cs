using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    // CleanableObject.Start() calls GetComponent<Renderer>().materials[0] and then
    // ApplyNewDirtTexture() -> Object.Destroy(dirtMaterial.mainTexture). On a clone that
    // inherited the template's dirt material/texture, that destroys the original boat's
    // live dirt texture and leaks the clone's runtime dirtMaterial + Texture2D on teardown.
    // Also, 13/14 stock cleanable renderers have 2 material slots where slot 1 is hull paint;
    // restoring extra slots after Start() prevents leaking slot-1 clones and keeps
    // BoatCustomColors bound to its painted*Mat instance.
    internal sealed class BoatCloneDirt : MonoBehaviour
    {
        private static readonly AccessTools.FieldRef<CleanableObject, Material> DirtMaterialRef =
            InitFieldRef<CleanableObject, Material>("dirtMaterial");
        private static readonly AccessTools.FieldRef<CleanableObject, Texture2D> DirtCoatRef =
            InitFieldRef<CleanableObject, Texture2D>("dirtCoat");
        private static readonly AccessTools.FieldRef<CleanableObject, SaveableObject> SaveableRef =
            InitFieldRef<CleanableObject, SaveableObject>("saveable");
        private static readonly FieldInfo DirtMaterialField =
            typeof(CleanableObject).GetField("dirtMaterial", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo DirtCoatField =
            typeof(CleanableObject).GetField("dirtCoat", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo SaveableField =
            typeof(CleanableObject).GetField("saveable", BindingFlags.Instance | BindingFlags.NonPublic);

        private readonly List<Material> _ownedMaterials = new List<Material>(4);
        private readonly List<CleanableObject> _ownedCleanables = new List<CleanableObject>(4);
        private bool _released;

        private static AccessTools.FieldRef<T, TField> InitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static Material ReadDirtMaterial(CleanableObject target)
        {
            if (target == null) return null;
            if (DirtMaterialRef != null) return DirtMaterialRef(target);
            return DirtMaterialField?.GetValue(target) as Material;
        }

        private static void WriteDirtMaterial(CleanableObject target, Material value)
        {
            if (target == null) return;
            if (DirtMaterialRef != null) DirtMaterialRef(target) = value;
            else DirtMaterialField?.SetValue(target, value);
        }

        private static Texture2D ReadDirtCoat(CleanableObject target)
        {
            if (target == null) return null;
            if (DirtCoatRef != null) return DirtCoatRef(target);
            return DirtCoatField?.GetValue(target) as Texture2D;
        }

        private static SaveableObject ReadSaveable(CleanableObject target)
        {
            if (target == null) return null;
            if (SaveableRef != null) return SaveableRef(target);
            return SaveableField?.GetValue(target) as SaveableObject;
        }

        private static void WriteSaveable(CleanableObject target, SaveableObject value)
        {
            if (target == null) return;
            if (SaveableRef != null) SaveableRef(target) = value;
            else SaveableField?.SetValue(target, value);
        }

        internal static void StripInherited(GameObject body)
        {
            if (body == null) return;
            foreach (var existing in body.GetComponents<BoatCloneDirt>())
                if (existing != null)
                {
                    existing.Release();
                    DestroyImmediate(existing);
                }
        }

        // Detach copied references to the template's live dirt textures while preserving
        // extraTextures[] array length so ApplyNewDirtTexture indexing never faults.
        internal static void DetachSavedTextures(GameObject body)
        {
            if (body == null) return;
            try
            {
                var saveables = body.GetComponentsInChildren<SaveableObject>(true);
                for (int i = 0; i < saveables.Length; i++)
                {
                    var so = saveables[i];
                    if (so == null) continue;
                    so.extraTexture = null;
                    if (so.extraTextures != null && so.extraTextures.Length > 0)
                        so.extraTextures = new Texture2D[so.extraTextures.Length];
                }

                var cleanables = body.GetComponentsInChildren<CleanableObject>(true);
                for (int i = 0; i < cleanables.Length; i++)
                {
                    var c = cleanables[i];
                    if (c == null) continue;
                    WriteDirtMaterial(c, null);
                    var owner = ReadSaveable(c);
                    if (owner != null && !owner.transform.IsChildOf(body.transform))
                        WriteSaveable(c, null);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[BoatCloneDirt] DetachSavedTextures: " + e.Message);
            }
        }

        internal static void Attach(GameObject clonedBody)
        {
            if (clonedBody == null) return;
            StripInherited(clonedBody);
            DetachSavedTextures(clonedBody);
            clonedBody.AddComponent<BoatCloneDirt>();
        }

        internal void PrepareBeforeCleanableStart(CleanableObject cleanable, out Material[] preservedExtraSlots, out Material previousDirtMaterial)
        {
            preservedExtraSlots = null;
            previousDirtMaterial = null;
            if (_released || cleanable == null) return;

            var renderer = cleanable.GetComponent<Renderer>();
            if (renderer == null) return;

            var shared = renderer.sharedMaterials;
            if (shared == null || shared.Length == 0 || shared[0] == null) return;

            if (shared.Length > 1)
            {
                preservedExtraSlots = new Material[shared.Length - 1];
                Array.Copy(shared, 1, preservedExtraSlots, 0, shared.Length - 1);
            }

            // If this cleanable was already isolated on an earlier Start(), keep its owned
            // dirt texture intact while still preserving extra slots against Renderer.materials.
            if (_ownedCleanables.Contains(cleanable))
            {
                previousDirtMaterial = ReadDirtMaterial(cleanable);
                return;
            }

            // Instantiate once here so vanilla CleanableObject.Start() reuses this exact
            // material instance, with mainTexture detached without destroying the template's.
            var instanced = renderer.materials;
            if (instanced == null || instanced.Length == 0 || instanced[0] == null) return;

            var dirtMat = instanced[0];
            dirtMat.mainTexture = null;
            TrackOwned(cleanable, dirtMat);
        }

        internal void FinishAfterCleanableStart(CleanableObject cleanable, Material[] preservedExtraSlots, Material previousDirtMaterial)
        {
            if (_released || cleanable == null) return;

            var actualDm = ReadDirtMaterial(cleanable);
            if (actualDm != null)
                TrackOwned(cleanable, actualDm);

            if (previousDirtMaterial != null && actualDm != null && previousDirtMaterial != actualDm &&
                _ownedMaterials.Remove(previousDirtMaterial) && !BoatClonePaint.Owns(gameObject, previousDirtMaterial))
            {
                previousDirtMaterial.mainTexture = null;
                Destroy(previousDirtMaterial);
            }

            if (preservedExtraSlots == null || preservedExtraSlots.Length == 0) return;

            var renderer = cleanable.GetComponent<Renderer>();
            if (renderer == null) return;

            var current = renderer.sharedMaterials;
            if (current == null || current.Length <= 1) return;

            List<Material> unwanted = null;
            bool changed = false;
            int extraCount = Math.Min(preservedExtraSlots.Length, current.Length - 1);
            for (int i = 0; i < extraCount; i++)
            {
                int slot = i + 1;
                var original = preservedExtraSlots[i];
                var inst = current[slot];
                if (inst == original) continue;

                current[slot] = original;
                changed = true;

                if (inst != null && inst != actualDm && inst != Refs.emptyMaterial &&
                    !_ownedMaterials.Contains(inst) && !BoatClonePaint.Owns(gameObject, inst))
                {
                    (unwanted ?? (unwanted = new List<Material>(2))).Add(inst);
                }
            }

            if (changed)
                renderer.sharedMaterials = current;

            if (unwanted != null)
            {
                for (int i = 0; i < unwanted.Count; i++)
                    if (unwanted[i] != null) Destroy(unwanted[i]);
            }
        }

        private void TrackOwned(CleanableObject cleanable, Material material)
        {
            if (cleanable != null && !_ownedCleanables.Contains(cleanable))
                _ownedCleanables.Add(cleanable);
            if (material != null && material != Refs.emptyMaterial &&
                !BoatClonePaint.Owns(gameObject, material) && !_ownedMaterials.Contains(material))
            {
                _ownedMaterials.Add(material);
            }
        }

        internal static void ReleaseBeforeDestroy(GameObject body)
        {
            if (body == null) return;
            foreach (var owner in body.GetComponents<BoatCloneDirt>())
                if (owner != null) owner.Release();
        }

        private void OnDestroy() => Release();

        private void Release()
        {
            if (_released) return;
            _released = true;

            try
            {
                var protectedTextures = new HashSet<Texture>();
                var allCleanables = GetComponentsInChildren<CleanableObject>(true);
                for (int i = 0; i < allCleanables.Length; i++)
                {
                    var coat = ReadDirtCoat(allCleanables[i]);
                    if (coat != null) protectedTextures.Add(coat);
                }

                var texturesToDestroy = new HashSet<Texture>();
                for (int i = 0; i < _ownedMaterials.Count; i++)
                {
                    var mat = _ownedMaterials[i];
                    if (mat == null) continue;
                    var tex = mat.mainTexture;
                    if (tex != null && !protectedTextures.Contains(tex))
                        texturesToDestroy.Add(tex);
                    mat.mainTexture = null;
                }

                var ownedSaveables = new HashSet<SaveableObject>();
                var rootSaveable = GetComponent<SaveableObject>();
                if (rootSaveable != null) ownedSaveables.Add(rootSaveable);

                for (int i = 0; i < _ownedCleanables.Count; i++)
                {
                    var c = _ownedCleanables[i];
                    if (c == null) continue;
                    var dm = ReadDirtMaterial(c);
                    if (dm != null && _ownedMaterials.Contains(dm))
                        WriteDirtMaterial(c, null);
                    var ownerSo = ReadSaveable(c);
                    if (ownerSo != null) ownedSaveables.Add(ownerSo);
                }

                bool hasOwned = _ownedCleanables.Count > 0 || _ownedMaterials.Count > 0;
                foreach (var so in ownedSaveables)
                {
                    if (so == null) continue;
                    if (hasOwned && so.extraTexture != null && !protectedTextures.Contains(so.extraTexture))
                        texturesToDestroy.Add(so.extraTexture);
                    so.extraTexture = null;

                    if (so.extraTextures != null)
                    {
                        for (int j = 0; j < so.extraTextures.Length; j++)
                        {
                            var extra = so.extraTextures[j];
                            if (hasOwned && extra != null && !protectedTextures.Contains(extra))
                                texturesToDestroy.Add(extra);
                            so.extraTextures[j] = null;
                        }
                    }
                }

                foreach (var tex in texturesToDestroy)
                    if (tex != null) Destroy(tex);

                for (int i = 0; i < _ownedMaterials.Count; i++)
                {
                    var mat = _ownedMaterials[i];
                    if (mat != null && mat != Refs.emptyMaterial && !BoatClonePaint.Owns(gameObject, mat))
                        Destroy(mat);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[BoatCloneDirt] Release: " + e.Message);
            }
            finally
            {
                _ownedMaterials.Clear();
                _ownedCleanables.Clear();
            }
        }
    }
}
