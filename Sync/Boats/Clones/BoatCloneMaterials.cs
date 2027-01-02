using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Unified lifecycle coordinator for mutable materials and runtime textures on cloned hulls
    /// and pristine hull prototypes (hull paint, dirt overlays, and runtime sail materials).
    /// </summary>
    internal static class BoatCloneMaterials
    {
        internal static void PreparePrototype(GameObject protoBody, GameObject templateBody)
        {
            if (protoBody == null) return;
            BoatClonePaint.StripInherited(protoBody);
            BoatCloneDirt.StripInherited(protoBody);
            SailColorLifecyclePatches.StripInheritedUnder(protoBody);
            if (templateBody != null)
                BoatClonePaint.RestoreDefaults(protoBody, templateBody);
            BoatCloneDirt.DetachSavedTextures(protoBody);
        }

        internal static void PrepareClone(GameObject clonedBody, GameObject templateBody, bool fromPrototype)
        {
            if (clonedBody == null) return;
            BoatClonePaint.StripInherited(clonedBody);
            BoatCloneDirt.StripInherited(clonedBody);
            SailColorLifecyclePatches.StripInheritedUnder(clonedBody);
            if (!fromPrototype && templateBody != null)
                BoatClonePaint.RestoreDefaults(clonedBody, templateBody);
            BoatClonePaint.Isolate(clonedBody);
            BoatCloneDirt.Attach(clonedBody);
        }

        // Unity skips OnDestroy if creation failed or the object never became active.
        internal static void ReleaseBeforeDestroy(GameObject body)
        {
            if (body == null) return;
            BoatClonePaint.ReleaseBeforeDestroy(body);
            BoatCloneDirt.ReleaseBeforeDestroy(body);
            SailColorLifecyclePatches.ReleaseMaterialsUnder(body);
            RopeMaterialIsolationPatches.ClearOverridesUnder(body);
        }
    }
}
