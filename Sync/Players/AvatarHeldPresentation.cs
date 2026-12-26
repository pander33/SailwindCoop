using System.Collections.Generic;
using UnityEngine;
using Role = SailwindCoop.Sync.AvatarActionOverlays.HeldPropRole;

namespace SailwindCoop.Sync
{
    // One instance per avatar. The pickup transform belongs to GoPointer/ItemSync,
    // including while a detached camera is showing the local avatar.
    internal sealed class AvatarHeldPresentation
    {
        private ShipItem _item;
        private Role _role;
        private MeshFilter _filter;
        private Vector3 _stem;
        private bool _right;
        private float _blend;
        private readonly List<MeshRenderer> _hidden = new List<MeshRenderer>();
        private readonly List<Material> _materials = new List<Material>();
        private MaterialPropertyBlock _properties;
        private List<MeshRenderer> _renderers;
        private Matrix4x4 _display;

        internal bool Tool => IsTool(_role);

        private static bool IsTool(Role role) =>
            role == Role.Axe || role == Role.Knife || role == Role.Hammer ||
            role == Role.Oakum || role == Role.Broom;

        internal void Restore()
        {
            foreach (var renderer in _hidden)
                if (renderer != null) renderer.enabled = true;
            _hidden.Clear();
        }

        internal void Clear()
        {
            Restore();
            _item = null;
            _filter = null;
            _renderers = null;
            _materials.Clear();
            _role = Role.Other;
        }

        private void Bind(ShipItem item)
        {
            Clear();
            _item = item;
            if (item == null || item.big) return;
            _role = NativePropContact.RoleOf(item);
            if (!Tool && _role != Role.Food && _role != Role.Pipe && _role != Role.Bottle) return;
            _filter = item.GetComponent<MeshFilter>();
            if (_filter == null || _filter.sharedMesh == null) return;
            if (_role == Role.Pipe)
            {
                var trigger = item.GetComponentInChildren<PipeSmokingTrigger>();
                var box = trigger != null ? trigger.GetComponent<BoxCollider>() : null;
                if (box == null || !box.isTrigger || box.transform.parent != item.transform) return;
                _stem = item.transform.InverseTransformPoint(box.transform.TransformPoint(box.center));
            }
            _renderers = PrefabVisualCopy.VisibleRenderers(item.gameObject);
        }

        // Build the contact from the actual posed skull, not the camera collider.
        // The hand supports the food from below while its near surface meets the lips.
        private Vector3 MouthPose(AvatarArmIk ik, out Quaternion rotation, out Vector3 wrist)
        {
            Transform t = _item.transform;
            ik.TryMouth(out Vector3 mouth, out Quaternion face);
            Vector3 forward = face * Vector3.forward;
            Vector3 up = face * Vector3.up;
            Vector3 side = face * (_right ? Vector3.right : Vector3.left);
            if (_role == Role.Pipe)
            {
                rotation = face;
                Vector3 stem = rotation * Vector3.Scale(_stem, t.lossyScale);
                wrist = mouth - stem * 0.73f + side * 0.085f - up * 0.045f;
                return mouth - stem;
            }

            rotation = t.rotation;
            Bounds bounds = _filter.sharedMesh.bounds;
            Vector3 extents = Vector3.Scale(bounds.extents, t.lossyScale);
            float depth = Project(extents, Quaternion.Inverse(rotation) * forward);
            float height = Project(extents, Quaternion.Inverse(rotation) * up);
            Vector3 center = mouth + forward * Mathf.Clamp(depth - 0.01f, 0.025f, 0.28f);
            wrist = center + side * 0.125f - up * (Mathf.Min(height, 0.14f) + 0.055f)
                    + forward * Mathf.Max(0.025f, 0.15f - depth);
            return center - rotation * Vector3.Scale(bounds.center, t.lossyScale);
        }

        private static float Project(Vector3 e, Vector3 axis) =>
            Mathf.Abs(e.x * axis.x) + Mathf.Abs(e.y * axis.y) + Mathf.Abs(e.z * axis.z);

        internal bool Prepare(ShipItem item, Transform root, AvatarArmIk ik, float toast)
        {
            if (!ReferenceEquals(item, _item)) Bind(item);
            _blend = 0f;
            if (item == null || item.big || _renderers == null || _renderers.Count == 0 ||
                _filter == null || _filter.sharedMesh == null) return false;

            _right = ik.RightUsable && ik.TryGetTargetWorld(true, out _);
            if (!_right && (!ik.LeftUsable || !ik.TryGetTargetWorld(false, out _))) return false;
            if (Tool) return true;
            if (!ik.TryGetTargetWorld(_right, out Vector3 sampled) ||
                !ik.TryMouth(out Vector3 mouth, out Quaternion face)) return false;

            if (_role == Role.Bottle)
            {
                if (toast <= 0f || ik.LeftActive || !_right) return false;
                _blend = toast;
                Vector3 raised = mouth + root.rotation * new Vector3(0.20f, 0.06f, 0.28f);
                ik.SetTarget(true, true, root.InverseTransformPoint(Vector3.Lerp(sampled, raised, toast)), smooth: false);
                return true;
            }

            // Blend with the physical approach even when sound events arrive late.
            // The camera pivots on the observer axis. The skull leans forward
            // when looking down, so distance to the pipe stem reverses mid-draw.
            Vector3 head = mouth - face * Vector3.forward * 0.135f;
            Vector3 pivot = _role == Role.Pipe
                ? root.position + Vector3.Project(head - root.position, root.up)
                : head;
            float distance = Vector3.Distance(item.transform.position, pivot);
            _blend = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(0.46f, _role == Role.Pipe ? 0.33f : 0.23f, distance));
            if (_blend <= 0f) return false;
            MouthPose(ik, out _, out Vector3 wrist);
            Vector3 target = Vector3.Lerp(sampled, wrist, _blend);
            ik.SetTarget(_right, true, root.InverseTransformPoint(target), smooth: false);
            return true;
        }

        // Shop previews are already mesh-only copies. The network pose is
        // refreshed in Update, just as for a purchased tool.
        internal static void PlacePreview(GameObject preview, int prefab, AvatarArmIk ik)
        {
            if (preview == null || !preview.activeInHierarchy || prefab <= 0) return;
            var dir = PrefabsDirectory.instance != null ? PrefabsDirectory.instance.directory : null;
            if (dir == null || prefab >= dir.Length || dir[prefab] == null) return;
            var item = dir[prefab].GetComponent<ShipItem>();
            if (item == null || item.big) return;
            Role role = NativePropContact.RoleOf(item);
            if (!IsTool(role)) return;
            bool right = ik.RightUsable && ik.TryGetTargetWorld(true, out _);
            if (!right && (!ik.LeftUsable || !ik.TryGetTargetWorld(false, out _))) return;
            var filter = item.GetComponent<MeshFilter>();
            if (filter == null || filter.sharedMesh == null) return;
            Transform t = preview.transform;
            t.position = ToolPosition(role, ik, right, t.rotation, t.lossyScale, filter.sharedMesh.bounds);
        }

        private static Vector3 ToolPosition(Role role, AvatarArmIk ik, bool right, Quaternion rotation,
            Vector3 scale, Bounds bounds)
        {
            if (role == Role.Broom && ik.RightUsable && ik.LeftUsable && ik.RightActive && ik.LeftActive)
                return (ik.Palm(true) + ik.Palm(false)) * 0.5f - rotation * Vector3.up * 0.01f;
            // Hammer, hatchet and knife handles run along local Z, offset
            // sideways from their pickup pivot. Oakum is held at its base.
            Vector3 handle = role == Role.Oakum ? Vector3.up * 0.04f : new Vector3(bounds.center.x, 0f, 0f);
            return ik.Palm(right) - rotation * Vector3.Scale(handle, scale);
        }

        internal void Present(Transform root, AvatarArmIk ik, AvatarPoseMath.BoneEuler delta)
        {
            Transform t = _item.transform;
            Quaternion rotation = t.rotation;
            Vector3 position;
            if (Tool)
            {
                rotation = root.rotation * Quaternion.Euler(delta.Pitch, delta.Yaw, delta.Roll)
                           * Quaternion.Inverse(root.rotation) * rotation;
                position = ToolPosition(_role, ik, _right, rotation, t.lossyScale, _filter.sharedMesh.bounds);
            }
            else if (_role == Role.Bottle)
            {
                rotation = Quaternion.Slerp(rotation, root.rotation, _blend);
                position = Vector3.Lerp(t.position, ik.Palm(true) - rotation * Vector3.up * 0.04f, _blend);
            }
            else
            {
                Vector3 end = MouthPose(ik, out Quaternion endRot, out _);
                position = Vector3.Lerp(t.position, end, _blend);
                rotation = Quaternion.Slerp(rotation, endRot, _blend);
            }
            _display = Matrix4x4.TRS(position, rotation, Vector3.one) *
                       Matrix4x4.TRS(t.position, t.rotation, Vector3.one).inverse;
            Draw();
        }

        // Submit only the visual meshes for this frame. Keep the physics root,
        // children, triggers, save data and outgoing network pose untouched.
        private void Draw()
        {
            foreach (var renderer in _renderers)
            {
                if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                var filter = renderer.GetComponent<MeshFilter>();
                Mesh mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null || mesh.subMeshCount == 0) continue;
                renderer.GetSharedMaterials(_materials);
                renderer.GetPropertyBlock(_properties ??= new MaterialPropertyBlock());
                Matrix4x4 matrix = _display * renderer.localToWorldMatrix;
                bool drawn = false;
                for (int i = 0; i < _materials.Count; i++)
                {
                    if (_materials[i] == null) continue;
                    Graphics.DrawMesh(mesh, matrix, _materials[i], renderer.gameObject.layer, null,
                        Mathf.Min(i, mesh.subMeshCount - 1), _properties, renderer.shadowCastingMode,
                        renderer.receiveShadows);
                    drawn = true;
                }
                if (!drawn) continue;
                _hidden.Add(renderer);
                renderer.enabled = false;
            }
        }

        internal Vector3 PipePoint(Vector3 world) =>
            _role == Role.Pipe && _hidden.Count > 0 ? _display.MultiplyPoint3x4(world) : world;
    }
}
