using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Avatar
{
    /// <summary>
    /// Isolated offscreen 3D studio for the character editor and catalog preview.
    /// Places a single cloned NPC prefab far below the playable ocean on reserved Layer 30,
    /// drives procedural idle breathing on captured rest-pose bones, and renders on demand
    /// from LateUpdate into a RenderTexture sized to the UI viewport.
    /// </summary>
    public sealed class NpcPreviewStudio : IDisposable
    {
        public enum FramingMode
        {
            FullBody = 0,
            HeadAndHat = 1,
        }

        public const int PreviewLayer = 30; // Sailwind uses layers 0..27; 28..31 are unused.
        private static readonly Vector3 StudioOrigin = new Vector3(500f, -8000f, 0f);
        private static readonly Color BackgroundColor = new Color(0.08f, 0.11f, 0.16f, 1f);

        private const int DefaultWidth = 256;
        private const int DefaultHeight = 384;
        private const int MinWidth = 192;
        private const int MaxWidth = 1024;
        private const int MinHeight = 256;
        private const int MaxHeight = 1600;
        private const int HeightStep = 64;

        private sealed class BoneRestPose
        {
            public Transform Bone;
            public Quaternion LocalRot;
        }

        private readonly Func<bool> _isOwnerVisible;

        private GameObject _root;
        private Transform _turntable;
        private Camera _camera;
        private RenderTexture _rt;
        private GameObject _model;

        private readonly List<BoneRestPose> _restBones = new List<BoneRestPose>(12);
        private Transform _spine1;
        private Transform _spine2;
        private Transform _neck;
        private Transform _head;
        private Transform _shoulderL;
        private Transform _shoulderR;
        private Transform _footL;
        private Transform _footR;

        private int _targetWidth = DefaultWidth;
        private int _targetHeight = DefaultHeight;
        private string _activeSignature = "";
        private bool _activeIsLegacy;
        private float _yawDegrees = 14f;
        private FramingMode _framing = FramingMode.FullBody;
        private bool _disposed;

        private float _modelHeight = 1.75f;
        private float _modelWidth = 0.65f;
        private float _headTopY = 1.78f;
        private float _chestY = 1.25f;
        private float _groundOffsetY;
        private bool _hasRendererBounds;
        private bool _boundsDirty = true;

        public NpcPreviewStudio(Func<bool> isOwnerVisible = null)
        {
            _isOwnerVisible = isOwnerVisible;
        }

        public bool IsActive => !_disposed && _root != null;
        public RenderTexture Texture => _rt;
        public FramingMode Framing
        {
            get => _framing;
            set => _framing = value;
        }

        public float YawDegrees
        {
            get => _yawDegrees;
            set => _yawDegrees = NormalizeAngle(value);
        }

        public void ResetYaw(float yawDegrees = 14f)
        {
            _yawDegrees = NormalizeAngle(yawDegrees);
        }

        public void SetViewportSize(int widthPx, int heightPx)
        {
            if (_disposed) return;
            if (widthPx <= 0 || heightPx <= 0)
            {
                _targetWidth = DefaultWidth;
                _targetHeight = DefaultHeight;
                return;
            }

            if (widthPx == DefaultWidth && heightPx == DefaultHeight)
            {
                _targetWidth = DefaultWidth;
                _targetHeight = DefaultHeight;
                return;
            }

            float aspect = Mathf.Clamp((float)widthPx / Math.Max(1, heightPx), 0.35f, 1.8f);
            int snappedH = ((heightPx + HeightStep - 1) / HeightStep) * HeightStep;
            snappedH = Mathf.Clamp(snappedH, MinHeight, MaxHeight);
            int matchedW = Mathf.Clamp(Mathf.RoundToInt(snappedH * aspect), MinWidth, MaxWidth);

            _targetWidth = matchedW;
            _targetHeight = snappedH;
        }

        public bool ShowAppearance(NpcAppearance appearance, string signature = null)
        {
            if (_disposed || appearance == null) return false;
            if (!NpcSkinLibrary.CanBuild)
            {
                NpcSkinLibrary.Scan(force: false);
                if (!NpcSkinLibrary.CanBuild)
                {
                    ClearModel();
                    return false;
                }
            }

            string sig = !string.IsNullOrEmpty(signature) ? signature : ("custom:" + appearance.Serialize());
            if (_model != null && !_activeIsLegacy && string.Equals(_activeSignature, sig, StringComparison.Ordinal))
                return true;

            EnsureStudio();

            if (_model == null || _activeIsLegacy)
            {
                ClearModel();
                _model = NpcSkinLibrary.BuildModel(appearance);
                if (_model == null) { Close(); return false; }
                AttachFreshModel(_model);
            }
            else if (!NpcSkinLibrary.TryRestyleModel(_model, appearance))
            {
                ClearModel();
                _model = NpcSkinLibrary.BuildModel(appearance);
                if (_model == null) { Close(); return false; }
                AttachFreshModel(_model);
            }
            else
            {
                SetLayerRecursive(_model.transform, PreviewLayer);
                RestoreRestPose();
                _boundsDirty = true;
            }

            _activeIsLegacy = false;
            _activeSignature = sig;
            return true;
        }

        public bool ShowLegacyKey(string key, uint collisionTintId = 0, string signature = null)
        {
            if (_disposed || !NpcAppearance.IsNpcKey(key)) return false;
            if (!NpcSkinLibrary.CanBuild)
            {
                NpcSkinLibrary.Scan(force: false);
                if (!NpcSkinLibrary.CanBuild)
                {
                    ClearModel();
                    return false;
                }
            }

            string sig = !string.IsNullOrEmpty(signature) ? signature : ("legacy:" + key + "#" + collisionTintId);
            if (_model != null && _activeIsLegacy && string.Equals(_activeSignature, sig, StringComparison.Ordinal))
                return true;

            EnsureStudio();

            if (_model == null || !_activeIsLegacy)
            {
                ClearModel();
                _model = NpcSkinLibrary.BuildLegacyModel(key, collisionTintId);
                if (_model == null) { Close(); return false; }
                AttachFreshModel(_model);
            }
            else if (!NpcSkinLibrary.TryRestyleLegacyModel(_model, key, collisionTintId))
            {
                ClearModel();
                _model = NpcSkinLibrary.BuildLegacyModel(key, collisionTintId);
                if (_model == null) { Close(); return false; }
                AttachFreshModel(_model);
            }
            else
            {
                SetLayerRecursive(_model.transform, PreviewLayer);
                RestoreRestPose();
                _boundsDirty = true;
            }

            _activeIsLegacy = true;
            _activeSignature = sig;
            return true;
        }

        public void ClearModel()
        {
            _activeSignature = "";
            _activeIsLegacy = false;
            _groundOffsetY = 0f;
            _hasRendererBounds = false;
            _boundsDirty = true;
            ClearBoneCache();
            if (_model != null)
            {
                UnityEngine.Object.Destroy(_model);
                _model = null;
            }
        }

        public void RenderNow(float unscaledTime)
        {
            if (_disposed || _root == null) return;

            if (_isOwnerVisible != null && !_isOwnerVisible())
            {
                Close();
                return;
            }

            EnsureRenderTexture();
            if (_camera == null || _rt == null) return;

            if (_model != null)
            {
                if (!_hasRendererBounds && _boundsDirty) MeasureBoundsFromPose();
                if (_turntable != null)
                    _turntable.localRotation = Quaternion.Euler(0f, _yawDegrees, 0f);
                ApplyIdlePose(unscaledTime);
            }

            UpdateCameraFraming();

            bool prevFog = RenderSettings.fog;
            RenderSettings.fog = false;
            try
            {
                _camera.Render();
            }
            finally
            {
                RenderSettings.fog = prevFog;
            }

            // Capture exact skinned bounds in neutral facing pose so turntable angle never shifts camera zoom.
            if (_model != null && _boundsDirty)
            {
                if (_turntable != null) _turntable.localRotation = Quaternion.identity;
                RestoreRestPose();
                MeasureBoundsFromRenderers();
                if (_turntable != null) _turntable.localRotation = Quaternion.Euler(0f, _yawDegrees, 0f);
                ApplyIdlePose(unscaledTime);
            }
        }

        public void Close()
        {
            ClearModel();
            if (_camera != null) _camera.targetTexture = null;
            if (_rt != null)
            {
                if (_rt.IsCreated()) _rt.Release();
                UnityEngine.Object.Destroy(_rt);
                _rt = null;
            }
            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
                _root = null;
            }
            _turntable = null;
            _camera = null;
        }

        public void Dispose()
        {
            if (_disposed) return;
            Close();
            _disposed = true;
        }

        private void EnsureStudio()
        {
            if (_root != null)
            {
                EnsureRenderTexture();
                return;
            }

            _root = new GameObject("CoopNpcPreviewStudio");
            _root.transform.position = StudioOrigin;
            _root.transform.rotation = Quaternion.identity;
            _root.hideFlags = HideFlags.DontSave;
            UnityEngine.Object.DontDestroyOnLoad(_root);

            var ttGo = new GameObject("Turntable");
            ttGo.transform.SetParent(_root.transform, false);
            _turntable = ttGo.transform;

            var camGo = new GameObject("StudioCamera");
            camGo.transform.SetParent(_root.transform, false);
            _camera = camGo.AddComponent<Camera>();
            _camera.enabled = false;
            _camera.cullingMask = 1 << PreviewLayer;
            _camera.clearFlags = CameraClearFlags.SolidColor;
            _camera.backgroundColor = BackgroundColor;
            _camera.fieldOfView = 28f;
            _camera.nearClipPlane = 0.05f;
            _camera.farClipPlane = 20f;
            _camera.allowHDR = false;
            _camera.allowMSAA = false;
            _camera.useOcclusionCulling = false;

            CreateDirectionalLight("StudioKeyLight", Quaternion.Euler(28f, 155f, 0f),
                new Color(1.00f, 0.96f, 0.90f, 1f), 1.05f);
            CreateDirectionalLight("StudioFillLight", Quaternion.Euler(16f, 228f, 0f),
                new Color(0.68f, 0.80f, 0.96f, 1f), 0.50f);

            EnsureRenderTexture();
        }

        private void CreateDirectionalLight(string name, Quaternion rot, Color color, float intensity)
        {
            var go = new GameObject(name);
            go.transform.SetParent(_root.transform, false);
            go.transform.localRotation = rot;
            var light = go.AddComponent<Light>();
            light.type = LightType.Directional;
            light.color = color;
            light.intensity = intensity;
            light.cullingMask = 1 << PreviewLayer;
            light.shadows = LightShadows.None;
            light.renderMode = LightRenderMode.ForcePixel;
        }

        private void EnsureRenderTexture()
        {
            if (_camera == null) return;
            if (_rt != null && _rt.width == _targetWidth && _rt.height == _targetHeight && _rt.IsCreated())
            {
                if (_camera.targetTexture != _rt) _camera.targetTexture = _rt;
                return;
            }

            if (_camera != null) _camera.targetTexture = null;
            if (_rt != null)
            {
                if (_rt.IsCreated()) _rt.Release();
                UnityEngine.Object.Destroy(_rt);
                _rt = null;
            }

            _rt = new RenderTexture(_targetWidth, _targetHeight, 24, RenderTextureFormat.ARGB32);
            _rt.name = "CoopNpcPreviewRT";
            _rt.hideFlags = HideFlags.HideAndDontSave;
            _rt.antiAliasing = 2;
            _rt.wrapMode = TextureWrapMode.Clamp;
            _rt.filterMode = FilterMode.Bilinear;
            _rt.Create();
            _camera.targetTexture = _rt;
        }

        private void AttachFreshModel(GameObject model)
        {
            StripNonVisualComponents(model);
            model.transform.SetParent(_turntable, false);
            model.transform.localPosition = Vector3.zero;
            model.transform.localRotation = Quaternion.identity;
            SetLayerRecursive(model.transform, PreviewLayer);
            CacheIdleBones(model.transform);
            _groundOffsetY = 0f;
            _hasRendererBounds = false;
            _boundsDirty = true;
            MeasureBoundsFromPose();
        }

        private static void StripNonVisualComponents(GameObject root)
        {
            if (root == null) return;
            foreach (var col in root.GetComponentsInChildren<Collider>(true))
                if (col != null) UnityEngine.Object.Destroy(col);
            foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) UnityEngine.Object.Destroy(rb);
            foreach (var src in root.GetComponentsInChildren<AudioSource>(true))
                if (src != null) UnityEngine.Object.Destroy(src);
        }

        private void CacheIdleBones(Transform modelRoot)
        {
            ClearBoneCache();
            _spine1 = FindChildRecursive(modelRoot, "Spine_01");
            _spine2 = FindChildRecursive(modelRoot, "Spine_02");
            _neck = FindChildRecursive(modelRoot, "Neck");
            _head = FindChildRecursive(modelRoot, "Head");
            _shoulderL = FindChildRecursive(modelRoot, "Shoulder_L");
            _shoulderR = FindChildRecursive(modelRoot, "Shoulder_R");
            _footL = FindChildRecursive(modelRoot, "Foot_L");
            _footR = FindChildRecursive(modelRoot, "Foot_R");

            RegisterRestBone(_spine1);
            RegisterRestBone(_spine2);
            RegisterRestBone(_neck);
            RegisterRestBone(_head);
            RegisterRestBone(_shoulderL);
            RegisterRestBone(_shoulderR);
        }

        private void ClearBoneCache()
        {
            _restBones.Clear();
            _spine1 = _spine2 = _neck = _head = _shoulderL = _shoulderR = _footL = _footR = null;
        }

        private void RegisterRestBone(Transform bone)
        {
            if (bone == null) return;
            _restBones.Add(new BoneRestPose { Bone = bone, LocalRot = bone.localRotation });
        }

        private void RestoreRestPose()
        {
            for (int i = 0; i < _restBones.Count; i++)
            {
                BoneRestPose b = _restBones[i];
                if (b.Bone != null) b.Bone.localRotation = b.LocalRot;
            }
        }

        private void ApplyIdlePose(float unscaledTime)
        {
            RestoreRestPose();
            if (_model == null) return;

            Transform m = _model.transform;
            float breathe = Mathf.Sin(unscaledTime * (2f * Mathf.PI * 0.24f));
            float sway = Mathf.Sin(unscaledTime * 0.65f);
            float look = Mathf.Sin(unscaledTime * 0.43f);

            if (_spine1 != null)
            {
                _spine1.Rotate(m.right, 1.3f * breathe, Space.World);
                _spine1.Rotate(m.up, 1.8f * sway, Space.World);
            }
            if (_spine2 != null)
            {
                _spine2.Rotate(m.right, 1.0f * breathe, Space.World);
            }
            if (_neck != null)
            {
                _neck.Rotate(m.up, -1.0f * sway, Space.World);
            }
            if (_head != null)
            {
                _head.Rotate(m.up, 3.2f * look - 0.8f * sway, Space.World);
                _head.Rotate(m.right, 1.1f * Mathf.Sin(unscaledTime * 0.55f), Space.World);
            }
            if (_shoulderL != null)
                _shoulderL.Rotate(m.forward, 1.1f * breathe, Space.World);
            if (_shoulderR != null)
                _shoulderR.Rotate(m.forward, -1.1f * breathe, Space.World);
        }

        private void MeasureBoundsFromPose()
        {
            if (_model == null || _root == null) return;

            // Estimate immediately from skeleton transforms so frame 0 framing never jumps.
            if (_head != null && (_footL != null || _footR != null))
            {
                float footWorldY = _footL != null && _footR != null
                    ? Mathf.Min(_footL.position.y, _footR.position.y)
                    : (_footL != null ? _footL.position.y : _footR.position.y);
                float ankleToHead = Mathf.Max(0.4f, _head.position.y - footWorldY);
                float scale = ankleToHead / 1.42f;
                float soleY = footWorldY - 0.085f * scale;
                float shift = _root.transform.position.y - soleY;

                _groundOffsetY = _model.transform.localPosition.y + shift;
                _model.transform.localPosition = new Vector3(0f, _groundOffsetY, 0f);

                _modelHeight = Mathf.Clamp(ankleToHead + 0.36f * scale, 0.8f, 3.5f);
                _modelWidth = 0.65f * scale;
                _headTopY = _head.position.y - _root.transform.position.y + 0.28f * scale;
                _chestY = _head.position.y - _root.transform.position.y - 0.24f * scale;
            }
            else
            {
                _groundOffsetY = 0f;
                _modelHeight = 1.75f;
                _modelWidth = 0.65f;
                _headTopY = 1.78f;
                _chestY = 1.25f;
            }

            _boundsDirty = true;
        }

        private void MeasureBoundsFromRenderers()
        {
            if (_model == null || _root == null) return;

            var rends = _model.GetComponentsInChildren<Renderer>();
            Bounds wb = default(Bounds);
            bool has = false;
            for (int i = 0; i < rends.Length; i++)
            {
                Renderer r = rends[i];
                if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                Bounds b = r.bounds;
                if (b.size.sqrMagnitude < 0.0001f || b.size.y > 10f) continue;
                if (!has) { wb = b; has = true; }
                else wb.Encapsulate(b);
            }

            if (!has || wb.size.y < 0.45f) return;

            float rootY = _root.transform.position.y;
            float shift = rootY - wb.min.y;
            _groundOffsetY = _model.transform.localPosition.y + shift;
            _model.transform.localPosition = new Vector3(0f, _groundOffsetY, 0f);

            _modelHeight = Mathf.Clamp(wb.size.y, 0.6f, 3.8f);
            _modelWidth = Mathf.Clamp(Mathf.Max(wb.size.x, wb.size.z), 0.45f, 2.2f);
            _headTopY = _modelHeight;
            if (_head != null)
            {
                float headLocal = _head.position.y - rootY;
                _chestY = Mathf.Clamp(headLocal - _modelHeight * 0.14f, _modelHeight * 0.55f, _modelHeight * 0.90f);
                if (_headTopY < headLocal + _modelHeight * 0.12f)
                    _headTopY = headLocal + _modelHeight * 0.14f;
            }
            else
            {
                _chestY = _modelHeight * 0.72f;
            }

            _hasRendererBounds = true;
            _boundsDirty = false;
        }

        private void UpdateCameraFraming()
        {
            if (_camera == null || _root == null) return;

            float fovRad = _camera.fieldOfView * Mathf.Deg2Rad;
            float halfVertTan = Mathf.Max(0.05f, Mathf.Tan(fovRad * 0.5f));
            float aspect = _rt != null && _rt.height > 0 ? (float)_rt.width / _rt.height : ((float)_targetWidth / _targetHeight);
            float halfHorizTan = Mathf.Max(0.05f, halfVertTan * aspect);

            float targetY;
            float dist;

            if (_framing == FramingMode.HeadAndHat)
            {
                float span = Mathf.Max(0.42f, _headTopY - _chestY);
                float viewH = span * 1.26f;
                dist = (viewH * 0.5f) / halfVertTan;
                dist = Mathf.Max(dist, (_modelWidth * 0.55f) / halfHorizTan);
                targetY = (_headTopY + _chestY) * 0.5f + span * 0.04f;
            }
            else
            {
                float viewH = Mathf.Max(1.0f, _modelHeight * 1.18f);
                dist = (viewH * 0.5f) / halfVertTan;
                dist = Mathf.Max(dist, (_modelWidth * 0.75f) / halfHorizTan);
                targetY = _modelHeight * 0.50f;
            }

            Vector3 focus = _root.transform.position + new Vector3(0f, targetY, 0f);
            _camera.transform.position = focus + new Vector3(0f, 0.04f * dist * 0.25f, dist);
            _camera.transform.LookAt(focus, Vector3.up);
        }

        private static void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null) return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }

        private static Transform FindChildRecursive(Transform root, string name)
        {
            if (root == null) return null;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform c = root.GetChild(i);
                if (c.name == name) return c;
                Transform found = FindChildRecursive(c, name);
                if (found != null) return found;
            }
            return null;
        }

        private static float NormalizeAngle(float deg)
        {
            deg %= 360f;
            if (deg > 180f) deg -= 360f;
            if (deg < -180f) deg += 360f;
            return deg;
        }
    }
}
