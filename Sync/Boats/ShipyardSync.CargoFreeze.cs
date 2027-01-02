using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ShipyardSync
    {
        // Many loose items may tick during one edit. Cache only the *editor target*, never cargo
        // membership or simulation rights; invalidate on begin, cancel, close and registry changes.
        private int _cargoEditorFrame = -1, _cargoBoatEpoch, _cargoEditorId, _cargoTargetId;
        private ushort _cargoTargetHull;
        internal static ushort ResolveCargoEditorHull(Shipyard editor, GameObject target)
        {
            var sync = Instance;
            if (sync == null || !editor || !target || !target.activeInHierarchy ||
                !target.scene.isLoaded || !editor.gameObject.activeInHierarchy) return BoatLocator.NoBoat;
            int frame = Time.frameCount, editorId = editor.GetInstanceID(), targetId = target.GetInstanceID();
            if (sync._cargoEditorFrame == frame && sync._cargoBoatEpoch == BoatLocator.SetEpoch &&
                sync._cargoEditorId == editorId && sync._cargoTargetId == targetId) return sync._cargoTargetHull;
            ushort id = sync.ActualCargoEditorHull(editor, target);
            sync._cargoEditorFrame = frame;
            sync._cargoBoatEpoch = BoatLocator.SetEpoch;
            sync._cargoEditorId = editorId;
            sync._cargoTargetId = targetId;
            sync._cargoTargetHull = id;
            return id;
        }

        private ushort ActualCargoEditorHull(Shipyard editor, GameObject target)
        {
            // A recorded preview and the editor's ACTUAL target must agree. ResolveHull also
            // understands the wrapper of a native shipyard model. Never pick the first preview
            // from an unrelated editor or an ambiguous parent containing more than one hull.
            ushort actual = ResolveHull(target.transform);
            if (actual == 0 || actual == BoatLocator.NoBoat) return actual;
            bool matched = false;
            foreach (var hull in _hulls.Values)
            {
                if (!hull.Editing || hull.Editor != editor) continue;
                if (matched || hull.Id != actual || hull.Boat == null || hull.Boat != BoatLocator.FindByIndex(actual))
                    return BoatLocator.NoBoat;
                matched = true;
            }
            return PierEditor == editor && !matched ? BoatLocator.NoBoat : actual;
        }
    }
}
