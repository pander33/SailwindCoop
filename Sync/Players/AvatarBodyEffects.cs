using System;
using System.Collections.Generic;
using System.Reflection;
using Crest;
using HarmonyLib;
using SailwindCoop.Voice;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Visual 3D body effects on a remote player avatar: pipe exhale smoke, pipe bowl ember glow
    /// while inhaling, water exit drips for a few seconds after leaving water, cold breath vapor,
    /// remote oar splash wakes, eye-level spyglass positioning and quadrant grips.
    /// </summary>
    internal sealed class AvatarBodyEffects
    {
        private static readonly FieldInfo PipeSmokeField = AccessTools.Field(typeof(ShipItemPipe), "smokeParticles");
        private static readonly FieldInfo SpyZoomField = AccessTools.Field(typeof(ShipItemSpyglass), "currentZoom");
        private static readonly AccessTools.FieldRef<ShipItemSpyglass, float> SpyZoomRef = InitFieldRef<ShipItemSpyglass, float>("currentZoom");

        private static AccessTools.FieldRef<T, TField> InitFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }


        private static Material _sharedSmokeMat;
        private static Texture2D _sharedSoftTex;
        private static Material _sharedDropMat;
        private static Texture2D _sharedWaveTex;
        private static Material _sharedWaveMat;
        private static Texture2D _sharedBubbleTex;
        private static Material _sharedBubbleMat;
        private static readonly List<AvatarBodyEffects> ActiveEyeOverrides = new List<AvatarBodyEffects>();
        internal readonly AvatarHeldPresentation HeldPresentation = new AvatarHeldPresentation();

        internal void PresentHeld(Transform root, AvatarArmIk ik, AvatarPoseMath.BoneEuler swing)
        {
            RegisterPresentationOverride();
            HeldPresentation.Present(root, ik, swing);
        }

        private ParticleSystem _pipeExhale;
        private float _exhaleUntil;

        private bool _inhaling;
        private float _inhaleUntil;
        private float _pipeProbeAt;
        private ShipItemPipe _cachedPipe;
        private ParticleSystem _cachedPipeSmoke;
        private float _bowlSmokeAccum;
        private Light _emberLight;
        private float _emberIntensity;

        private ParticleSystem _wetDrips;
        private float _wetFactor;

        private ParticleSystem _coldBreath;
        private ParticleSystem _voiceWaves;
        private ParticleSystem _voiceBubbles;
        private float _heatProbeAt;
        private bool _nearHeatSource;
        public float LastChillFactor { get; private set; }
        public float LastStormBraceFactor { get; private set; }

        private float _oarStart;
        private float _oarUntil;
        private float _oarWakeAccum;
        private float _oarAudioLevel;
        private AudioSource _lastOarAudio;
        private AudioLowPassFilter _oarAudioFilter;
        private float _oarAudioOrigSpatialBlend;
        private float _oarAudioOrigMinDist;
        private float _oarAudioOrigMaxDist;

        private ShipItem _eyeItem;
        private Transform _eyeParent;
        private uint _eyeNetId;
        private Vector3 _eyeLocalPos;
        private Quaternion _eyeLocalRot;
        private bool _inEyeOverrides;
        private ShipItemSpyglass _spyglass;
        private SpyglassVisual _spyglassVisual;
        private Transform _presentedSpyglassModel;
        private Transform _spyglassParent;
        private Vector3 _baseSpyglassPos, _shownSpyglassPos;
        private Quaternion _baseSpyglassRot, _shownSpyglassRot;
        private Vector3 _presentedLocalPos;
        private Quaternion _presentedLocalRot;

        public static void RestoreAllEyePoses()
        {
            for (int i = ActiveEyeOverrides.Count - 1; i >= 0; i--)
                ActiveEyeOverrides[i]?.RestoreEyePoseInternal(removeFromList: false);
            ActiveEyeOverrides.Clear();
        }

        public void SetPipeInhale(bool active)
        {
            if (active)
            {
                _inhaling = true;
                _inhaleUntil = Time.unscaledTime + 6f;
            }
            else
            {
                _inhaling = false;
            }
        }

        public void ClearHeldPipe()
        {
            _inhaling = false;
            _cachedPipe = null;
            _cachedPipeSmoke = null;
            _pipeProbeAt = _bowlSmokeAccum = _emberIntensity = 0f;
            if (_emberLight != null) _emberLight.enabled = false;
        }

        public void TriggerPipeExhale(Transform avatarRoot, float durationSec)
        {
            if (avatarRoot == null) return;
            float clamped = Mathf.Clamp(durationSec, 0.25f, 5.5f);
            _exhaleUntil = Time.unscaledTime + Mathf.Min(clamped, 3.2f);
            EnsureExhaleSystem(avatarRoot, avatarRoot.gameObject.layer);
        }

        public void SetWetFactor(float factor)
        {
            _wetFactor = Mathf.Clamp01(factor);
        }

        public void TriggerOarStroke(float durationSec = 1.0f)
        {
            float now = Time.unscaledTime;
            _oarStart = now;
            _oarUntil = now + Mathf.Max(0.1f, durationSec);
        }

        public void Tick(
            uint netId,
            Transform avatarRoot,
            Transform body,
            Transform head,
            Quaternion headWorldRot,
            Transform rightHand,
            Transform boat,
            float moveSpeed = 0f,
            bool lying = false,
            float voiceEnvelope = 0f,
            bool voiceShout = false,
            bool voiceUnderwater = false,
            int voiceWaveMode = VoiceAvatarVisuals.WavesAlways)
        {
            if (avatarRoot == null) return;

            int layer = avatarRoot.gameObject.layer;
            Transform simSpace = boat != null ? boat : Refs.shiftingWorld;

            TickExhale(avatarRoot, body, head, headWorldRot, layer, simSpace);
            TickWetDrips(avatarRoot, body, head, layer, simSpace);

            float chill = ComputeCurrentChillFactor(avatarRoot);
            LastChillFactor = chill;
            float rain = 0f;
            try { rain = Mathf.Clamp01(GameState.rainIntensity); } catch { }
            LastStormBraceFactor = _nearHeatSource ? 0f : Mathf.Clamp01((rain - 0.35f) / 0.65f);
            bool smoking = _inhaling || Time.unscaledTime < _exhaleUntil;
            VoiceAvatarVisuals.ComputeMouthEffects(
                voiceEnvelope,
                voiceShout,
                voiceUnderwater,
                voiceWaveMode,
                chill,
                smoking,
                lying,
                out float waveRateHz,
                out float waveScale,
                out float bubbleRateHz,
                out float speechBreathRateHz);

            TickColdBreath(netId, avatarRoot, body, head, headWorldRot, layer, simSpace, moveSpeed, lying, chill, smoking, voiceUnderwater, speechBreathRateHz);
            TickVoiceWaves(avatarRoot, body, head, headWorldRot, layer, simSpace, voiceEnvelope, voiceShout, waveRateHz, waveScale);
            TickVoiceBubbles(avatarRoot, body, head, headWorldRot, layer, simSpace, voiceShout, bubbleRateHz);
        }

        internal static bool IsHoldingTwoHandedEyeItem(uint netId)
        {
            ShipItem held = netId == 0u ? ItemSync.Instance?.LocalHeldItem : ItemSync.Instance?.HeldItemOf(netId);
            if (held == null || (netId != 0u && held.held != null)) return false;
            if (held is ShipItemQuadrant) return true;
            if (held is ShipItemSpyglass spy) return spy.heldRotationOffset >= -10f;
            return false;
        }

        internal static bool CanShiftRemoteHeldItem(uint netId, byte overlayKind = 0)
        {
            if (netId == 0u) return false;
            ShipItem held = ItemSync.Instance?.HeldItemOf(netId);
            if (held == null || held.held != null || held.big) return false;
            // Vanilla already streams a held consumable's position AND orientation. Never move
            // its physics root to match a synthetic wrist trajectory (including local first person).
            if (AvatarActionOverlays.UsesNativeConsumableGrip(overlayKind) ||
                !AvatarActionOverlays.MatchesHeldAction(overlayKind, NativePropContact.RoleOf(held))) return false;
            if (held is ShipItemFishingRod)
                return overlayKind == AvatarActionOverlays.KindRodCast;
            if (held is ShipItemChipLog || held is ShipItemOar || held is ShipItemBroom)
                return false;
            return true;
        }

        private static void ComputeMouthPose(
            Transform avatarRoot,
            Transform body,
            Transform head,
            Quaternion headWorldRot,
            out Vector3 mouthPos,
            out Quaternion faceRot)
        {
            faceRot = (headWorldRot.x == 0f && headWorldRot.y == 0f && headWorldRot.z == 0f && headWorldRot.w == 0f)
                ? avatarRoot.rotation
                : headWorldRot;
            if (head != null)
            {
                Vector3 offset = head.parent != avatarRoot
                    ? new Vector3(0f, 0.015f, 0.13f)
                    : new Vector3(0f, -0.05f, 0.16f);
                mouthPos = head.position + faceRot * offset;
            }
            else if (body != null && body != avatarRoot)
            {
                mouthPos = body.position + avatarRoot.up * 1.48f + faceRot * new Vector3(0f, 0f, 0.14f);
            }
            else
            {
                mouthPos = avatarRoot.position + avatarRoot.up * 0.88f + faceRot * new Vector3(0f, 0f, 0.15f);
            }
        }

        public bool LateTickHeldItems(
            uint netId,
            Transform avatarRoot,
            Transform head,
            Quaternion headWorldRot,
            AvatarArmIk ik,
            bool lying,
            bool emoteActive,
            bool rodReeling)
        {
            RestoreEyePoseInternal(removeFromList: true);
            if (avatarRoot == null) return false;

            if (netId == 0)
            {
                if (lying || emoteActive || ik == null) return false;
                ShipItem localHeld = ItemSync.Instance?.LocalHeldItem;
                if (localHeld == null) return false;
                if (localHeld is ShipItemFishingRod localRod)
                    return ApplyRodGrips(localRod, avatarRoot, ik, rodReeling);
                if (localHeld is ShipItemSpyglass localSpy)
                {
                    float eyeBlend = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-22f, 0f, localSpy.heldRotationOffset));
                    if (eyeBlend <= 0.001f) return false;
                    float zoom = 0f;
                    try
                    {
                        if (SpyZoomRef != null) zoom = Mathf.Clamp01(SpyZoomRef(localSpy));
                        else if (SpyZoomField != null) zoom = Mathf.Clamp01((float)SpyZoomField.GetValue(localSpy));
                    }
                    catch { }
                    Quaternion sRot = localSpy.transform.rotation;
                    Vector3 sPos = localSpy.transform.position;
                    Vector3 rightWorld = sPos - sRot * new Vector3(0f, 0.015f, 0.04f);
                    Vector3 leftWorld = sPos + sRot * new Vector3(-0.02f, -0.02f, 0.14f + 0.06f * zoom);
                    ik.SetTarget(true, true, avatarRoot.InverseTransformPoint(rightWorld), relative: false, smooth: false, targetWeight: eyeBlend);
                    ik.SetTarget(false, true, avatarRoot.InverseTransformPoint(leftWorld), relative: false, smooth: false, targetWeight: eyeBlend);
                    return true;
                }
                if (localHeld is ShipItemQuadrant localQuad)
                {
                    ApplyQuadrantGrips(localQuad, avatarRoot, ik);
                    return true;
                }
                return false;
            }

            ShipItem held = ItemSync.Instance?.HeldItemOf(netId);
            if (held == null || held.held != null)
            {
                _oarWakeAccum = 0f;
                StopRemoteOarAudio();
                return false;
            }

            if (held is ShipItemOar oar)
            {
                TickRemoteOar(netId, oar, avatarRoot, ik, lying, emoteActive);
                return false;
            }

            _oarWakeAccum = 0f;
            StopRemoteOarAudio();
            if (lying || emoteActive) return false;
            if (held is ShipItemFishingRod rod && ik != null)
                return ApplyRodGrips(rod, avatarRoot, ik, rodReeling);

            Quaternion faceRot = (headWorldRot.x == 0f && headWorldRot.y == 0f && headWorldRot.z == 0f && headWorldRot.w == 0f)
                ? avatarRoot.rotation
                : headWorldRot;
            Vector3 eyePos = head != null
                ? head.position + (head.parent != avatarRoot ? faceRot * new Vector3(0f, 0.07f, 0f) : Vector3.zero)
                : (avatarRoot.position + avatarRoot.up * 0.94f);

            if (held is ShipItemSpyglass spy)
            {
                ItemComponents.TickRemoteSpyglassSlew(spy, Time.deltaTime);
                float eyeBlend = Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(-22f, 0f, spy.heldRotationOffset));
                if (eyeBlend <= 0.001f) return false;
                return ApplyRemoteSpyglass(spy, avatarRoot, eyePos, faceRot, eyeBlend, ik);
            }
            else if (held is ShipItemQuadrant quad)
            {
                // In vanilla, inspection turns the moving assembly, not the held root.
                // Keep the replicated root pose and solve both hands against the prop.
                try { quad.ExtraLateUpdate(); } catch { }
                if (ik != null) ApplyQuadrantGrips(quad, avatarRoot, ik);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Moves a remote 1-handed held prop (pipe, elixir, bottle, oakum) along with an active right-hand
        /// action overlay trajectory (e.g. raising pipe/elixir to lips) and restores it before physics/net ticks.
        /// </summary>
        public void ApplyOverlayHeldItemShift(
            uint netId,
            Vector3 worldShift,
            byte overlayKind = 0,
            Transform avatarRoot = null,
            AvatarPoseMath.BoneEuler rotDelta = default)
        {
            bool hasRot = avatarRoot != null &&
                          (Mathf.Abs(rotDelta.Pitch) > 0.05f || Mathf.Abs(rotDelta.Yaw) > 0.05f || Mathf.Abs(rotDelta.Roll) > 0.05f);
            if (_inEyeOverrides || (worldShift.sqrMagnitude <= 1e-6f && !hasRot) || !CanShiftRemoteHeldItem(netId, overlayKind))
                return;
            ShipItem held = netId == 0u ? ItemSync.Instance?.LocalHeldItem : ItemSync.Instance?.HeldItemOf(netId);
            if (held == null) return;
            SaveEyePose(held, netId);
            held.transform.position += worldShift;
            if (hasRot)
            {
                Quaternion deltaWorld = avatarRoot.rotation *
                                        Quaternion.Euler(rotDelta.Pitch, rotDelta.Yaw, rotDelta.Roll) *
                                        Quaternion.Inverse(avatarRoot.rotation);
                held.transform.rotation = deltaWorld * held.transform.rotation;
            }
            RememberPresentedPose(held.transform);
        }

        private bool ApplyRemoteSpyglass(ShipItemSpyglass spy, Transform avatarRoot, Vector3 eyePos,
            Quaternion faceRot, float blend, AvatarArmIk ik)
        {
            if (_spyglass != spy)
            {
                _spyglass = spy;
                _spyglassVisual = SpyglassVisual.Find(spy);
            }
            if (_spyglassVisual == null || !_spyglassVisual.TryGetGeometry(out Bounds envelope, out Vector3 rear))
                return false; // Unknown/mutated models use the normal replicated carry pose.

            Transform model = _spyglassVisual.Model;
            Vector3 scale = model.lossyScale;
            Vector3 forward = faceRot * Vector3.forward;
            Vector3 eyeTarget = eyePos + faceRot * new Vector3(0.055f, -0.025f, 0.15f);
            Vector3 baseRear = model.TransformPoint(rear);
            Quaternion displayRot = Quaternion.Slerp(model.rotation, faceRot, blend);
            Vector3 shownRear = Vector3.Lerp(baseRear, eyeTarget, blend);
            Vector3 centerFromRear = Vector3.Scale(envelope.center - rear, scale);
            Vector3 extent = Vector3.Scale(envelope.extents, scale);
            float baseMin = Vector3.Dot(baseRear - eyePos, forward) +
                            ProjectBoundsNear(centerFromRear, extent, model.rotation, forward);
            float shownMin = Vector3.Dot(shownRear - eyePos, forward) +
                             ProjectBoundsNear(centerFromRear, extent, displayRot, forward);
            shownRear += forward * AvatarPoseMath.SpyglassClearanceCorrection(baseMin, shownMin, 0.15f, blend);

            // The visual model contains the barrel and eyepiece only. The physics/network root
            // and the sibling native camera keep their replicated/vanilla transforms.
            _presentedSpyglassModel = model;
            _spyglassParent = model.parent;
            _baseSpyglassPos = model.localPosition;
            _baseSpyglassRot = model.localRotation;
            model.SetPositionAndRotation(shownRear - displayRot * Vector3.Scale(rear, scale), displayRot);
            _shownSpyglassPos = model.localPosition;
            _shownSpyglassRot = model.localRotation;
            RegisterPresentationOverride();

            if (ik != null)
            {
                float length = envelope.max.z - rear.z;
                float side = Mathf.Clamp(_spyglassVisual.RearRadius * 0.85f, 0.04f, 0.09f);
                Vector3 right = model.TransformPoint(rear + new Vector3(side, -0.032f, Mathf.Min(0.15f, length * 0.22f)));
                Vector3 left = model.TransformPoint(rear + new Vector3(-side, -0.045f, Mathf.Min(0.38f, length * 0.56f)));
                ik.SetTarget(true, true, avatarRoot.InverseTransformPoint(right), relative: false, smooth: false);
                ik.SetTarget(false, true, avatarRoot.InverseTransformPoint(left), relative: false, smooth: false, targetWeight: blend);
            }
            return true;
        }

        private static float ProjectBoundsNear(Vector3 center, Vector3 extent, Quaternion rot, Vector3 planeNormal)
        {
            Vector3 axis = Quaternion.Inverse(rot) * planeNormal;
            return AvatarPoseMath.SpyglassNearestProjection(
                new AvatarPoseMath.Vec3(center.x, center.y, center.z),
                new AvatarPoseMath.Vec3(extent.x, extent.y, extent.z),
                new AvatarPoseMath.Vec3(axis.x, axis.y, axis.z));
        }

        // All three stock 1.0.3 prefabs have one active telescope model. The root
        // has an outline mesh, and the optics camera is a sibling, not a model child.
        private sealed class SpyglassVisual
        {
            private readonly MeshFilter[] _meshes;
            private readonly MeshFilter _eyepiece;
            public readonly Transform Model;
            public float RearRadius { get; private set; }

            private SpyglassVisual(Transform model, MeshFilter[] meshes, MeshFilter eyepiece)
            {
                Model = model;
                _meshes = meshes;
                _eyepiece = eyepiece;
            }

            public static SpyglassVisual Find(ShipItemSpyglass item)
            {
                Transform holder = item.transform.Find("telescope");
                if (holder == null) return null;
                for (int i = 0; i < holder.childCount; i++)
                {
                    Transform model = holder.GetChild(i);
                    if (!model.gameObject.activeSelf || model.GetComponent<MeshFilter>() == null) continue;
                    MeshFilter[] meshes = model.GetComponentsInChildren<MeshFilter>(false);
                    foreach (MeshFilter mesh in meshes)
                    {
                        if (mesh != null && mesh.name.StartsWith("telescope_render_tex_", System.StringComparison.Ordinal))
                            return new SpyglassVisual(model, meshes, mesh);
                    }
                }
                return null;
            }

            public bool TryGetGeometry(out Bounds bounds, out Vector3 rear)
            {
                bounds = default;
                rear = default;
                if (Model == null || !Model.gameObject.activeInHierarchy ||
                    _eyepiece == null || _eyepiece.sharedMesh == null) return false;
                Matrix4x4 toModel = Model.worldToLocalMatrix;
                rear = (toModel * _eyepiece.transform.localToWorldMatrix).MultiplyPoint3x4(_eyepiece.sharedMesh.bounds.center);
                RearRadius = _eyepiece.sharedMesh.bounds.extents.x;
                bool first = true;
                foreach (MeshFilter part in _meshes)
                {
                    if (part == null || !part.gameObject.activeInHierarchy || part.sharedMesh == null) continue;
                    var m = toModel * part.transform.localToWorldMatrix;
                    Bounds b = part.sharedMesh.bounds;
                    for (int i = 0; i < 8; i++)
                    {
                        Vector3 point = m.MultiplyPoint3x4(b.center + new Vector3(
                            (i & 1) != 0 ? b.extents.x : -b.extents.x,
                            (i & 2) != 0 ? b.extents.y : -b.extents.y,
                            (i & 4) != 0 ? b.extents.z : -b.extents.z));
                        if (first) { bounds = new Bounds(point, Vector3.zero); first = false; }
                        else bounds.Encapsulate(point);
                    }
                }
                if (first || rear.z > bounds.center.z || bounds.size.z < 0.01f) return false;
                // The visible rim can sit behind the eyepiece screen (0.03m on the large tube).
                rear.z = bounds.min.z;
                return true;
            }
        }

        private static bool ApplyRodGrips(ShipItemFishingRod rod, Transform root, AvatarArmIk ik, bool reeling)
        {
            if (!ItemToolGrips.TryRodHandle(rod, out Vector3 handle)) return false;
            bool hasRight = ik.TryGetTargetWorld(true, out Vector3 right);
            bool hasLeft = ik.TryGetTargetWorld(false, out Vector3 left);
            bool holdingRight = !hasLeft || (hasRight && (right - handle).sqrMagnitude <= (left - handle).sqrMagnitude);
            ik.SetTarget(holdingRight, true, root.InverseTransformPoint(handle), relative: false, smooth: false, lockstep: true);
            // The spare hand tracks the native moving crank only during a reel and only while free.
            if (reeling && !(holdingRight ? ik.LeftActive : ik.RightActive) &&
                ItemToolGrips.TryRodCrank(rod, out Vector3 crank))
                ik.SetTarget(!holdingRight, true, root.InverseTransformPoint(crank), relative: false, smooth: false, lockstep: true);
            // Root casting motion and native line geometry have already been replicated.
            // Prevent the generic action layer from shifting the rod after the line update.
            return true;
        }

        private static void ApplyQuadrantGrips(ShipItemQuadrant quad, Transform avatarRoot, AvatarArmIk ik)
        {
            Vector3 p = quad.transform.position;
            Quaternion r = quad.transform.rotation;
            Vector3 right = p + r * new Vector3(0.04f, -0.03f, -0.02f);
            Vector3 left = p + r * new Vector3(-0.05f, -0.02f, 0.02f);
            ik.SetTarget(true, true, avatarRoot.InverseTransformPoint(right), relative: false, smooth: false);
            ik.SetTarget(false, true, avatarRoot.InverseTransformPoint(left), relative: false, smooth: false);
        }

        private void SaveEyePose(ShipItem item, uint netId)
        {
            if (item == null) return;
            _eyeItem = item;
            _eyeParent = item.transform.parent;
            _eyeNetId = netId;
            _eyeLocalPos = item.transform.localPosition;
            _eyeLocalRot = item.transform.localRotation;
            RegisterPresentationOverride();
        }

        private void RegisterPresentationOverride()
        {
            if (_inEyeOverrides) return;
            _inEyeOverrides = true;
            ActiveEyeOverrides.Add(this);
        }

        private void RememberPresentedPose(Transform t)
        {
            _presentedLocalPos = t.localPosition;
            _presentedLocalRot = t.localRotation;
        }

        private void RestoreEyePoseInternal(bool removeFromList)
        {
            HeldPresentation.Restore();
            Transform spyglassModel = _presentedSpyglassModel;
            _presentedSpyglassModel = null;
            if (spyglassModel != null && spyglassModel.parent == _spyglassParent &&
                spyglassModel.localPosition == _shownSpyglassPos && spyglassModel.localRotation == _shownSpyglassRot)
            {
                // Undo only the child visual offset, even if the owner's root has been dropped.
                spyglassModel.localPosition = _baseSpyglassPos;
                spyglassModel.localRotation = _baseSpyglassRot;
            }
            _spyglassParent = null;
            ShipItem item = _eyeItem;
            Transform parent = _eyeParent;
            uint eyeNetId = _eyeNetId;
            _eyeItem = null;
            _eyeParent = null;
            _eyeNetId = 0u;
            if (removeFromList && _inEyeOverrides)
                ActiveEyeOverrides.Remove(this);
            _inEyeOverrides = false;
            // Remote replicas normally have a null native pointer both in hand and on deck.
            // Never undo a release, transfer, belt move or newer authoritative pose.
            if (item != null && item.transform.parent == parent &&
                item.transform.localPosition == _presentedLocalPos && item.transform.localRotation == _presentedLocalRot &&
                (eyeNetId == 0u ? item.held != null && item.held.GetHeldItem() == item
                                : item.held == null && ItemSync.Instance?.HeldItemOf(eyeNetId) == item))
            {
                item.transform.localPosition = _eyeLocalPos;
                item.transform.localRotation = _eyeLocalRot;
            }
        }

        public void Clear()
        {
            RestoreEyePoseInternal(removeFromList: true);
            HeldPresentation.Clear();
            _spyglass = null;
            _spyglassVisual = null;
            _inhaling = false;
            _inhaleUntil = 0f;
            _exhaleUntil = 0f;
            _cachedPipe = null;
            _cachedPipeSmoke = null;
            _bowlSmokeAccum = 0f;
            _emberIntensity = 0f;
            _wetFactor = 0f;
            _heatProbeAt = 0f;
            _nearHeatSource = false;
            LastChillFactor = 0f;
            LastStormBraceFactor = 0f;
            _oarStart = 0f;
            _oarUntil = 0f;
            _oarWakeAccum = 0f;
            StopRemoteOarAudio();

            DestroyObj(_pipeExhale);
            _pipeExhale = null;
            DestroyObj(_emberLight);
            _emberLight = null;
            DestroyObj(_wetDrips);
            _wetDrips = null;
            DestroyObj(_coldBreath);
            _coldBreath = null;
            DestroyObj(_voiceWaves);
            _voiceWaves = null;
            DestroyObj(_voiceBubbles);
            _voiceBubbles = null;
        }

        private void TickExhale(Transform avatarRoot, Transform body, Transform head, Quaternion headWorldRot, int layer, Transform simSpace)
        {
            if (_pipeExhale == null) return;
            if (_pipeExhale.gameObject.layer != layer)
                _pipeExhale.gameObject.layer = layer;

            bool emitting = Time.unscaledTime < _exhaleUntil;
            if (!emitting)
            {
                var off = _pipeExhale.emission;
                if (off.enabled) off.enabled = false;
                if (!_pipeExhale.isPlaying && _pipeExhale.particleCount == 0) return;
                if (_pipeExhale.particleCount == 0)
                {
                    _pipeExhale.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    return;
                }
                UpdateSimulationSpace(_pipeExhale, simSpace);
                return;
            }

            ComputeMouthPose(avatarRoot, body, head, headWorldRot, out Vector3 mouthPos, out Quaternion faceRot);
            _pipeExhale.transform.position = mouthPos;
            _pipeExhale.transform.rotation = faceRot;

            UpdateSimulationSpace(_pipeExhale, simSpace);

            var emission = _pipeExhale.emission;
            if (emission.enabled != emitting)
                emission.enabled = emitting;

            if (emitting && !_pipeExhale.isPlaying && _pipeExhale.gameObject.activeInHierarchy)
                _pipeExhale.Play();
        }

        public void TickPipeEmber(uint netId, Transform avatarRoot, Transform head, Transform rightHand)
        {
            if (avatarRoot == null) return;
            int layer = avatarRoot.gameObject.layer;
            float now = Time.unscaledTime;
            if (_inhaling && now >= _inhaleUntil)
                _inhaling = false;

            if ((_inhaling || _emberIntensity > 0.01f) && now >= _pipeProbeAt)
            {
                _pipeProbeAt = now + 0.25f;
                var current = (netId == 0u ? ItemSync.Instance?.LocalHeldItem : ItemSync.Instance?.HeldItemOf(netId)) as ShipItemPipe;
                if (!ReferenceEquals(current, _cachedPipe))
                {
                    _cachedPipe = current;
                    _cachedPipeSmoke = null;
                    if (current != null && PipeSmokeField != null)
                    {
                        try { _cachedPipeSmoke = PipeSmokeField.GetValue(current) as ParticleSystem; }
                        catch { _cachedPipeSmoke = null; }
                    }
                }
            }
            else if (!_inhaling && _emberIntensity <= 0.01f)
            {
                _cachedPipe = null;
                _cachedPipeSmoke = null;
            }

            if (_inhaling && _cachedPipeSmoke != null)
            {
                // ShipItemPipe.ExtraLateUpdate overwrites emission.enabled each frame from local heat,
                // so emit particles directly while the remote smoker draws on the pipe.
                _bowlSmokeAccum += Time.deltaTime * 10f;
                int count = Mathf.FloorToInt(_bowlSmokeAccum);
                if (count > 0)
                {
                    _bowlSmokeAccum -= count;
                    var smoke = _cachedPipeSmoke;
                    Vector3 origin = HeldPresentation.PipePoint(smoke.transform.position);
                    var main = smoke.main;
                    Transform space = main.simulationSpace == ParticleSystemSimulationSpace.World ? null :
                        main.simulationSpace == ParticleSystemSimulationSpace.Custom ? main.customSimulationSpace : smoke.transform;
                    var emit = new ParticleSystem.EmitParams
                    {
                        position = space != null ? space.InverseTransformPoint(origin) : origin
                    };
                    smoke.Emit(emit, Mathf.Min(count, 3));
                }
            }
            else
            {
                _bowlSmokeAccum = 0f;
            }

            float target = _inhaling ? 1f : 0f;
            float rate = _inhaling ? 6f : 1f;
            _emberIntensity = Mathf.MoveTowards(_emberIntensity, target, Time.deltaTime * rate);

            if (_emberIntensity <= 0.01f)
            {
                if (_emberLight != null && _emberLight.enabled)
                    _emberLight.enabled = false;
                return;
            }

            if (_emberLight == null)
            {
                var go = new GameObject("CoopPipeEmber");
                go.layer = layer;
                go.transform.SetParent(avatarRoot, false);
                _emberLight = go.AddComponent<Light>();
                _emberLight.type = LightType.Point;
                _emberLight.color = new Color(1f, 0.45f, 0.14f, 1f);
                _emberLight.range = 0.55f;
                _emberLight.shadows = LightShadows.None;
                _emberLight.renderMode = LightRenderMode.Auto;
            }

            if (_emberLight.gameObject.layer != layer)
                _emberLight.gameObject.layer = layer;

            Vector3 worldPos;
            if (_cachedPipeSmoke != null)
                worldPos = HeldPresentation.PipePoint(_cachedPipeSmoke.transform.position);
            else if (rightHand != null)
                worldPos = rightHand.position;
            else if (head != null)
                worldPos = head.position + avatarRoot.forward * 0.22f - avatarRoot.up * 0.06f;
            else
                worldPos = avatarRoot.position + avatarRoot.up * 1.45f + avatarRoot.forward * 0.22f;

            _emberLight.transform.position = worldPos;
            float pulse = 0.35f + 0.25f * (0.5f + 0.5f * Mathf.Sin(now * 11f));
            _emberLight.intensity = pulse * _emberIntensity;
            if (!_emberLight.enabled) _emberLight.enabled = true;
        }

        private void TickWetDrips(Transform avatarRoot, Transform body, Transform head, int layer, Transform simSpace)
        {
            bool active = _wetFactor > 0.01f;
            if (!active && (_wetDrips == null || (!_wetDrips.isPlaying && _wetDrips.particleCount == 0))) return;
            if (_wetDrips == null)
                EnsureWetDripsSystem(avatarRoot, layer);
            if (_wetDrips == null) return;

            if (_wetDrips.gameObject.layer != layer)
                _wetDrips.gameObject.layer = layer;

            if (!active)
            {
                var off = _wetDrips.emission;
                if (off.enabled) off.enabled = false;
                if (_wetDrips.particleCount == 0)
                {
                    _wetDrips.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    return;
                }
                UpdateSimulationSpace(_wetDrips, simSpace);
                return;
            }

            Vector3 low = body != null ? body.position : (avatarRoot.position - avatarRoot.up * 0.50f);
            Vector3 high = head != null ? head.position : (avatarRoot.position + avatarRoot.up * 0.45f);
            _wetDrips.transform.position = Vector3.Lerp(low, high, 0.55f);
            _wetDrips.transform.rotation = avatarRoot.rotation;

            UpdateSimulationSpace(_wetDrips, simSpace);

            var emission = _wetDrips.emission;
            if (emission.enabled != active)
                emission.enabled = active;
            if (active)
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(7f * _wetFactor);

            if (active && !_wetDrips.isPlaying && _wetDrips.gameObject.activeInHierarchy)
                _wetDrips.Play();
        }

        private float ComputeCurrentChillFactor(Transform avatarRoot)
        {
            float now = Time.unscaledTime;
            if (now >= _heatProbeAt)
            {
                _heatProbeAt = now + 0.5f;
                _nearHeatSource = IsNearLitStove(avatarRoot.position);
            }

            float night = 0f;
            float latZ = 30f;
            try { if (Sun.sun != null) night = Sun.sun.GetNightLerp(); } catch { }
            try { if (FloatingOriginManager.instance != null) latZ = FloatingOriginManager.instance.GetGlobeCoords(avatarRoot).z; } catch { }

            return SitGeometry.ComputeColdBreathFactor(night, GameState.rainIntensity, latZ, _wetFactor, _nearHeatSource);
        }

        private void TickColdBreath(
            uint netId,
            Transform avatarRoot,
            Transform body,
            Transform head,
            Quaternion headWorldRot,
            int layer,
            Transform simSpace,
            float moveSpeed,
            bool lying,
            float chill,
            bool smoking,
            bool voiceUnderwater,
            float speechBreathRateHz)
        {
            float period = moveSpeed > 1.5f ? 2.4f : 3.6f;
            float phase = (Time.time + (netId * 0.71f)) % period;
            bool idleBreath = Time.timeScale > 0f && phase < 0.95f;
            bool emitting = !voiceUnderwater && chill > 0.12f && !smoking && !lying && (idleBreath || speechBreathRateHz > 0.01f);

            if (!emitting && (_coldBreath == null || (!_coldBreath.isPlaying && _coldBreath.particleCount == 0))) return;
            if (_coldBreath == null)
                EnsureColdBreathSystem(avatarRoot, layer);
            if (_coldBreath == null) return;

            if (_coldBreath.gameObject.layer != layer)
                _coldBreath.gameObject.layer = layer;

            if (!emitting)
            {
                var off = _coldBreath.emission;
                if (off.enabled) off.enabled = false;
                if (_coldBreath.particleCount == 0)
                {
                    _coldBreath.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    return;
                }
                UpdateSimulationSpace(_coldBreath, simSpace);
                return;
            }

            ComputeMouthPose(avatarRoot, body, head, headWorldRot, out Vector3 mouthPos, out Quaternion faceRot);
            _coldBreath.transform.position = mouthPos;
            _coldBreath.transform.rotation = faceRot;

            UpdateSimulationSpace(_coldBreath, simSpace);
            var main = _coldBreath.main;
            main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.88f, 0.93f, 0.98f, 0.10f + 0.12f * chill));

            var emission = _coldBreath.emission;
            if (!emission.enabled) emission.enabled = true;
            float rate = Mathf.Max(idleBreath ? 8f * chill : 0f, speechBreathRateHz);
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(rate);

            if (!_coldBreath.isPlaying && _coldBreath.gameObject.activeInHierarchy)
                _coldBreath.Play();
        }

        private void TickVoiceWaves(
            Transform avatarRoot,
            Transform body,
            Transform head,
            Quaternion headWorldRot,
            int layer,
            Transform simSpace,
            float voiceEnvelope,
            bool voiceShout,
            float waveRateHz,
            float waveScale)
        {
            bool emitting = waveRateHz > 0.01f;
            if (!emitting && (_voiceWaves == null || (!_voiceWaves.isPlaying && _voiceWaves.particleCount == 0)))
                return;
            if (_voiceWaves == null)
                EnsureVoiceWavesSystem(avatarRoot, layer);
            if (_voiceWaves == null) return;

            if (_voiceWaves.gameObject.layer != layer)
                _voiceWaves.gameObject.layer = layer;

            if (!emitting)
            {
                var off = _voiceWaves.emission;
                if (off.enabled) off.enabled = false;
                if (_voiceWaves.particleCount == 0)
                {
                    _voiceWaves.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    return;
                }
                UpdateSimulationSpace(_voiceWaves, simSpace);
                return;
            }

            ComputeMouthPose(avatarRoot, body, head, headWorldRot, out Vector3 mouthPos, out Quaternion faceRot);
            _voiceWaves.transform.position = mouthPos + faceRot * new Vector3(0f, 0f, 0.04f);
            _voiceWaves.transform.rotation = faceRot;

            UpdateSimulationSpace(_voiceWaves, simSpace);
            var main = _voiceWaves.main;
            main.startLifetime = voiceShout ? new ParticleSystem.MinMaxCurve(0.38f, 0.46f) : new ParticleSystem.MinMaxCurve(0.30f, 0.36f);
            main.startSpeed = voiceShout ? new ParticleSystem.MinMaxCurve(0.65f, 0.82f) : new ParticleSystem.MinMaxCurve(0.36f, 0.46f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.042f * waveScale, 0.054f * waveScale);
            main.startColor = new ParticleSystem.MinMaxGradient(voiceShout
                ? new Color(1f, 0.96f, 0.88f, 0.22f + 0.18f * voiceEnvelope)
                : new Color(0.92f, 0.96f, 1f, 0.12f + 0.13f * voiceEnvelope));

            var emission = _voiceWaves.emission;
            if (!emission.enabled) emission.enabled = true;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(waveRateHz);

            if (!_voiceWaves.isPlaying && _voiceWaves.gameObject.activeInHierarchy)
                _voiceWaves.Play();
        }

        private void TickVoiceBubbles(
            Transform avatarRoot,
            Transform body,
            Transform head,
            Quaternion headWorldRot,
            int layer,
            Transform simSpace,
            bool voiceShout,
            float bubbleRateHz)
        {
            bool emitting = bubbleRateHz > 0.01f;
            if (!emitting && (_voiceBubbles == null || (!_voiceBubbles.isPlaying && _voiceBubbles.particleCount == 0)))
                return;
            if (_voiceBubbles == null)
                EnsureVoiceBubblesSystem(avatarRoot, layer);
            if (_voiceBubbles == null) return;

            if (_voiceBubbles.gameObject.layer != layer)
                _voiceBubbles.gameObject.layer = layer;

            if (!emitting)
            {
                var off = _voiceBubbles.emission;
                if (off.enabled) off.enabled = false;
                if (_voiceBubbles.particleCount == 0)
                {
                    _voiceBubbles.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    return;
                }
                UpdateSimulationSpace(_voiceBubbles, simSpace);
                return;
            }

            ComputeMouthPose(avatarRoot, body, head, headWorldRot, out Vector3 mouthPos, out Quaternion faceRot);
            _voiceBubbles.transform.position = mouthPos + faceRot * new Vector3(0f, 0.01f, 0.03f);
            _voiceBubbles.transform.rotation = faceRot;

            UpdateSimulationSpace(_voiceBubbles, simSpace);
            var main = _voiceBubbles.main;
            main.startSize = voiceShout ? new ParticleSystem.MinMaxCurve(0.022f, 0.045f) : new ParticleSystem.MinMaxCurve(0.015f, 0.032f);

            var emission = _voiceBubbles.emission;
            if (!emission.enabled) emission.enabled = true;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(bubbleRateHz);

            if (!_voiceBubbles.isPlaying && _voiceBubbles.gameObject.activeInHierarchy)
                _voiceBubbles.Play();
        }

        private static bool IsNearLitStove(Vector3 pos)
        {
            try { return ShipItemRegistry.AnyLitStoveNear(pos, 7.84f); }
            catch { return false; }
        }

        private void EnsureVoiceWavesSystem(Transform avatarRoot, int layer)
        {
            if (_voiceWaves != null || avatarRoot == null) return;
            try
            {
                var go = new GameObject("CoopVoiceWaves");
                go.layer = layer;
                go.transform.SetParent(avatarRoot, false);

                _voiceWaves = go.AddComponent<ParticleSystem>();
                var main = _voiceWaves.main;
                main.playOnAwake = false;
                main.loop = true;
                main.useUnscaledTime = true;
                main.duration = 1.0f;
                main.startLifetime = new ParticleSystem.MinMaxCurve(0.30f, 0.36f);
                main.startSpeed = new ParticleSystem.MinMaxCurve(0.36f, 0.46f);
                main.startSize = new ParticleSystem.MinMaxCurve(0.042f, 0.054f);
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.92f, 0.96f, 1f, 0.22f));
                main.gravityModifier = new ParticleSystem.MinMaxCurve(0f);
                main.maxParticles = 16;

                var emission = _voiceWaves.emission;
                emission.enabled = false;
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(0f);

                var shape = _voiceWaves.shape;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Cone;
                shape.angle = 7f;
                shape.radius = 0.01f;

                var sizeOverLife = _voiceWaves.sizeOverLifetime;
                sizeOverLife.enabled = true;
                sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                    new Keyframe(0f, 1f),
                    new Keyframe(1f, 3.3f)));

                var colOverLife = _voiceWaves.colorOverLifetime;
                colOverLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                    new[]
                    {
                        new GradientAlphaKey(0f, 0f),
                        new GradientAlphaKey(0.90f, 0.18f),
                        new GradientAlphaKey(0f, 1f),
                    });
                colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

                var renderer = go.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                {
                    renderer.renderMode = ParticleSystemRenderMode.Billboard;
                    Material mat = CreateUnlitParticleMaterial(ref _sharedWaveMat, GetWaveTexture());
                    if (mat != null) renderer.sharedMaterial = mat;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarBodyEffects] EnsureVoiceWavesSystem failed: " + e.Message);
                DestroyObj(_voiceWaves);
                _voiceWaves = null;
            }
        }

        private void EnsureVoiceBubblesSystem(Transform avatarRoot, int layer)
        {
            if (_voiceBubbles != null || avatarRoot == null) return;
            try
            {
                var go = new GameObject("CoopVoiceBubbles");
                go.layer = layer;
                go.transform.SetParent(avatarRoot, false);

                _voiceBubbles = go.AddComponent<ParticleSystem>();
                var main = _voiceBubbles.main;
                main.playOnAwake = false;
                main.loop = true;
                main.useUnscaledTime = true;
                main.duration = 1.0f;
                main.startLifetime = new ParticleSystem.MinMaxCurve(0.45f, 0.72f);
                main.startSpeed = new ParticleSystem.MinMaxCurve(0.10f, 0.20f);
                main.startSize = new ParticleSystem.MinMaxCurve(0.015f, 0.032f);
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.86f, 0.96f, 1f, 0.52f));
                main.gravityModifier = new ParticleSystem.MinMaxCurve(-0.12f);
                main.maxParticles = 28;

                var emission = _voiceBubbles.emission;
                emission.enabled = false;
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(0f);

                var shape = _voiceBubbles.shape;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Sphere;
                shape.radius = 0.02f;

                var noise = _voiceBubbles.noise;
                noise.enabled = true;
                noise.strength = new ParticleSystem.MinMaxCurve(0.07f);
                noise.frequency = 2.4f;

                var colOverLife = _voiceBubbles.colorOverLifetime;
                colOverLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                    new[]
                    {
                        new GradientAlphaKey(0f, 0f),
                        new GradientAlphaKey(0.90f, 0.12f),
                        new GradientAlphaKey(0f, 1f),
                    });
                colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

                var renderer = go.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                {
                    Material mat = CreateUnlitParticleMaterial(ref _sharedBubbleMat, GetBubbleTexture());
                    if (mat != null) renderer.sharedMaterial = mat;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarBodyEffects] EnsureVoiceBubblesSystem failed: " + e.Message);
                DestroyObj(_voiceBubbles);
                _voiceBubbles = null;
            }
        }

        private void EnsureColdBreathSystem(Transform avatarRoot, int layer)
        {
            if (_coldBreath != null || avatarRoot == null) return;
            try
            {
                var go = new GameObject("CoopColdBreath");
                go.layer = layer;
                go.transform.SetParent(avatarRoot, false);

                _coldBreath = go.AddComponent<ParticleSystem>();
                var main = _coldBreath.main;
                main.playOnAwake = false;
                main.loop = true;
                main.useUnscaledTime = true;
                main.duration = 1.0f;
                main.startLifetime = new ParticleSystem.MinMaxCurve(0.65f, 1.05f);
                main.startSpeed = new ParticleSystem.MinMaxCurve(0.18f, 0.32f);
                main.startSize = new ParticleSystem.MinMaxCurve(0.04f, 0.075f);
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.88f, 0.93f, 0.98f, 0.16f));
                main.gravityModifier = new ParticleSystem.MinMaxCurve(-0.04f);
                main.maxParticles = 18;

                var emission = _coldBreath.emission;
                emission.enabled = false;
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(6f);

                var shape = _coldBreath.shape;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Cone;
                shape.angle = 12f;
                shape.radius = 0.015f;

                var sizeOverLife = _coldBreath.sizeOverLifetime;
                sizeOverLife.enabled = true;
                sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                    new Keyframe(0f, 1f),
                    new Keyframe(1f, 2.4f)));

                var colOverLife = _coldBreath.colorOverLifetime;
                colOverLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                    new[]
                    {
                        new GradientAlphaKey(0f, 0f),
                        new GradientAlphaKey(0.85f, 0.22f),
                        new GradientAlphaKey(0f, 1f),
                    });
                colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

                var renderer = go.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                {
                    Material mat = GetSmokeMaterial();
                    if (mat != null) renderer.sharedMaterial = mat;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarBodyEffects] EnsureColdBreathSystem failed: " + e.Message);
                DestroyObj(_coldBreath);
                _coldBreath = null;
            }
        }

        private void EnsureExhaleSystem(Transform avatarRoot, int layer)
        {
            if (_pipeExhale != null || avatarRoot == null) return;
            try
            {
                var go = new GameObject("CoopPipeExhale");
                go.layer = layer;
                go.transform.SetParent(avatarRoot, false);

                _pipeExhale = go.AddComponent<ParticleSystem>();
                var main = _pipeExhale.main;
                main.playOnAwake = false;
                main.loop = true;
                main.duration = 2.0f;
                main.startLifetime = new ParticleSystem.MinMaxCurve(1.4f, 2.2f);
                main.startSpeed = new ParticleSystem.MinMaxCurve(0.28f, 0.48f);
                main.startSize = new ParticleSystem.MinMaxCurve(0.06f, 0.11f);
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.86f, 0.87f, 0.90f, 0.28f));
                main.gravityModifier = new ParticleSystem.MinMaxCurve(-0.06f);
                main.maxParticles = 40;

                var emission = _pipeExhale.emission;
                emission.enabled = false;
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(9f);

                var shape = _pipeExhale.shape;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Cone;
                shape.angle = 16f;
                shape.radius = 0.02f;

                var sizeOverLife = _pipeExhale.sizeOverLifetime;
                sizeOverLife.enabled = true;
                sizeOverLife.size = new ParticleSystem.MinMaxCurve(1f, new AnimationCurve(
                    new Keyframe(0f, 1f),
                    new Keyframe(1f, 3.4f)));

                var colOverLife = _pipeExhale.colorOverLifetime;
                colOverLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                    new[]
                    {
                        new GradientAlphaKey(0f, 0f),
                        new GradientAlphaKey(0.85f, 0.18f),
                        new GradientAlphaKey(0f, 1f),
                    });
                colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

                var renderer = go.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                {
                    Material mat = GetSmokeMaterial();
                    if (mat != null) renderer.sharedMaterial = mat;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarBodyEffects] EnsureExhaleSystem failed: " + e.Message);
                DestroyObj(_pipeExhale);
                _pipeExhale = null;
            }
        }

        private void EnsureWetDripsSystem(Transform avatarRoot, int layer)
        {
            if (_wetDrips != null || avatarRoot == null) return;
            try
            {
                var go = new GameObject("CoopWaterDrips");
                go.layer = layer;
                go.transform.SetParent(avatarRoot, false);
                go.transform.localPosition = new Vector3(0f, 0.90f, 0f);

                _wetDrips = go.AddComponent<ParticleSystem>();
                var main = _wetDrips.main;
                main.playOnAwake = false;
                main.loop = true;
                main.duration = 1.0f;
                main.startLifetime = new ParticleSystem.MinMaxCurve(0.42f, 0.50f);
                main.startSpeed = new ParticleSystem.MinMaxCurve(0.05f, 0.15f);
                main.startSize = new ParticleSystem.MinMaxCurve(0.025f, 0.045f);
                main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.75f, 0.88f, 0.96f, 0.55f));
                main.gravityModifier = new ParticleSystem.MinMaxCurve(0.85f);
                main.maxParticles = 24;

                var emission = _wetDrips.emission;
                emission.enabled = false;
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(0f);

                var shape = _wetDrips.shape;
                shape.enabled = true;
                shape.shapeType = ParticleSystemShapeType.Box;
                shape.scale = new Vector3(0.32f, 0.62f, 0.24f);

                var colOverLife = _wetDrips.colorOverLifetime;
                colOverLife.enabled = true;
                var grad = new Gradient();
                grad.SetKeys(
                    new[] { new GradientColorKey(Color.white, 0f), new GradientColorKey(Color.white, 1f) },
                    new[] { new GradientAlphaKey(0.8f, 0f), new GradientAlphaKey(0f, 1f) });
                colOverLife.color = new ParticleSystem.MinMaxGradient(grad);

                var renderer = go.GetComponent<ParticleSystemRenderer>();
                if (renderer != null)
                {
                    Material mat = GetDropletMaterial();
                    if (mat != null) renderer.sharedMaterial = mat;
                    renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
                    renderer.receiveShadows = false;
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AvatarBodyEffects] EnsureWetDripsSystem failed: " + e.Message);
                DestroyObj(_wetDrips);
                _wetDrips = null;
            }
        }

        private static void UpdateSimulationSpace(ParticleSystem ps, Transform simSpace)
        {
            if (ps == null) return;
            var main = ps.main;
            if (simSpace != null)
            {
                if (main.simulationSpace != ParticleSystemSimulationSpace.Custom || main.customSimulationSpace != simSpace)
                {
                    if (ps.particleCount > 0)
                        ps.Clear(true);
                    main.simulationSpace = ParticleSystemSimulationSpace.Custom;
                    main.customSimulationSpace = simSpace;
                }
            }
            else if (main.simulationSpace != ParticleSystemSimulationSpace.World)
            {
                if (ps.particleCount > 0)
                    ps.Clear(true);
                main.simulationSpace = ParticleSystemSimulationSpace.World;
                main.customSimulationSpace = null;
            }
        }

        private static Material GetSmokeMaterial()
        {
            if (_sharedSmokeMat != null) return _sharedSmokeMat;
            try
            {
                if (PipeExhaleEffect.instance != null)
                {
                    var gameRenderer = PipeExhaleEffect.instance.GetComponent<ParticleSystemRenderer>();
                    if (gameRenderer != null && gameRenderer.sharedMaterial != null)
                    {
                        _sharedSmokeMat = gameRenderer.sharedMaterial;
                        return _sharedSmokeMat;
                    }
                }
            }
            catch { }
            return GetFallbackSoftMaterial(ref _sharedSmokeMat);
        }

        private static Material GetDropletMaterial()
        {
            return GetFallbackSoftMaterial(ref _sharedDropMat);
        }

        private static Material GetFallbackSoftMaterial(ref Material slot)
        {
            if (slot != null) return slot;
            Shader shader = Shader.Find("Particles/Standard Unlit") ?? Shader.Find("Sprites/Default");
            if (shader == null) return null;

            Texture2D tex = GetSoftTexture();
            var mat = new Material(shader);
            mat.mainTexture = tex;
            mat.color = Color.white;
            slot = mat;
            return slot;
        }

        private static Material CreateUnlitParticleMaterial(ref Material slot, Texture2D tex)
        {
            if (slot != null) return slot;
            Shader shader = Shader.Find("Sprites/Default") ?? Shader.Find("Particles/Standard Unlit");
            if (shader == null) return null;

            var mat = new Material(shader)
            {
                hideFlags = HideFlags.HideAndDontSave,
                mainTexture = tex,
                color = Color.white,
            };
            if (string.Equals(shader.name, "Particles/Standard Unlit", StringComparison.Ordinal))
            {
                mat.SetFloat("_Mode", 2f);
                mat.SetInt("_SrcBlend", (int)UnityEngine.Rendering.BlendMode.SrcAlpha);
                mat.SetInt("_DstBlend", (int)UnityEngine.Rendering.BlendMode.OneMinusSrcAlpha);
                mat.SetInt("_ZWrite", 0);
                mat.EnableKeyword("_ALPHABLEND_ON");
                mat.renderQueue = 3000;
            }
            slot = mat;
            return slot;
        }

        private static Texture2D GetWaveTexture()
        {
            if (_sharedWaveTex != null) return _sharedWaveTex;
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            float half = (size - 1) * 0.5f;
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = (y - half) / half;
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = 0f;
                    if (r < 0.96f)
                    {
                        float t = Mathf.Clamp01(1f - Mathf.Abs(r - 0.74f) / 0.13f);
                        a = t * t * (3f - 2f * t);
                    }
                    pixels[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            _sharedWaveTex = tex;
            return tex;
        }

        private static Texture2D GetBubbleTexture()
        {
            if (_sharedBubbleTex != null) return _sharedBubbleTex;
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                hideFlags = HideFlags.HideAndDontSave,
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            float half = (size - 1) * 0.5f;
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = (y - half) / half;
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = 0f;
                    if (r < 0.90f)
                    {
                        float body = 0.16f * Mathf.Clamp01((0.90f - r) / 0.04f);
                        float rimT = Mathf.Clamp01(1f - Mathf.Abs(r - 0.80f) / 0.07f);
                        float rim = 0.85f * rimT * rimT * (3f - 2f * rimT);
                        float sdx = dx + 0.28f;
                        float sdy = dy - 0.28f;
                        float sr = Mathf.Sqrt(sdx * sdx + sdy * sdy);
                        float specT = Mathf.Clamp01(1f - sr / 0.16f);
                        float spec = 0.95f * specT * specT * (3f - 2f * specT);
                        a = Mathf.Max(body, Mathf.Max(rim, spec));
                    }
                    pixels[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            _sharedBubbleTex = tex;
            return tex;
        }

        private static Texture2D GetSoftTexture()
        {
            if (_sharedSoftTex != null) return _sharedSoftTex;
            const int size = 32;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false)
            {
                wrapMode = TextureWrapMode.Clamp,
                filterMode = FilterMode.Bilinear,
            };
            float half = (size - 1) * 0.5f;
            var pixels = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                float dy = (y - half) / half;
                for (int x = 0; x < size; x++)
                {
                    float dx = (x - half) / half;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float a = Mathf.Clamp01(1f - r);
                    a = a * a * (3f - 2f * a);
                    pixels[y * size + x] = new Color(1f, 1f, 1f, a);
                }
            }
            tex.SetPixels(pixels);
            tex.Apply();
            _sharedSoftTex = tex;
            return tex;
        }

        private void TickRemoteOar(
            uint netId,
            ShipItemOar oar,
            Transform avatarRoot,
            AvatarArmIk ik,
            bool lying,
            bool emoteActive)
        {
            float now = Time.unscaledTime;
            bool activelyRowing = now < _oarUntil;
            float rowProgress = activelyRowing
                ? Mathf.Clamp01((now - _oarStart) / Mathf.Max(0.01f, _oarUntil - _oarStart))
                : 0f;

            Transform boat = null;
            bool syncedOverWater = false;
            if (ItemSync.Instance != null && ItemSync.Instance.TryGetRemoteOarInfo(oar, out boat, out syncedOverWater))
            {
                // resolved boat + synced isOverWater flag from ItemSync
            }
            else
            {
                syncedOverWater = oar.amount >= 0.5f;
            }

            bool isOverWater = boat != null && (activelyRowing || syncedOverWater);

            if (oar.waterPos != null)
            {
                oar.waterPos.localPosition = Vector3.zero;
                oar.waterPos.localRotation = Quaternion.identity;
                if (isOverWater)
                {
                    float reach = oar.waterPosDistance > 0.01f ? oar.waterPosDistance : 1.1f;
                    oar.waterPos.Translate(Vector3.forward * reach, Space.Self);
                    try
                    {
                        if (oar.height == null) oar.height = new SampleHeightHelper();
                        Vector3 wp = oar.waterPos.position;
                        oar.height.Init(wp);
                        if (oar.height.Sample(out float waterY))
                            oar.waterPos.position = new Vector3(wp.x, waterY + oar.waterPosHeight, wp.z);
                    }
                    catch { }
                    ApplyRemoteOarSideTilt(oar, avatarRoot, boat);
                }

                if (isOverWater && activelyRowing)
                {
                    oar.waterPos.Translate(Vector3.down * oar.rowDipHeight, Space.World);
                    Vector3 worldTarget = oar.waterPos.position + avatarRoot.forward;
                    oar.waterPos.LookAt(worldTarget, Vector3.up);
                    oar.waterPos.Rotate(Vector3.right * (-36f * (-1f + 2f * rowProgress)), Space.Self);
                    ApplyRemoteOarSideTilt(oar, avatarRoot, boat);
                }
            }

            if (oar.wakeParticles != null)
            {
                if (isOverWater && activelyRowing && oar.wakeParticles.gameObject.activeInHierarchy)
                {
                    _oarWakeAccum += Time.deltaTime * 16f;
                    int emit = Mathf.FloorToInt(_oarWakeAccum);
                    if (emit > 0)
                    {
                        _oarWakeAccum -= emit;
                        oar.wakeParticles.Emit(Mathf.Min(emit, 4));
                    }
                }
                else
                {
                    _oarWakeAccum = 0f;
                    if (oar.wakeParticles.isPlaying) oar.wakeParticles.Stop();
                }
            }

            UpdateRemoteOarAudio(netId, oar, isOverWater, activelyRowing);

            if (!lying && !emoteActive && ik != null && ItemToolGrips.TryOar(oar, out Vector3 rightWorld, out Vector3 leftWorld))
            {
                ik.SetTarget(true, true, avatarRoot.InverseTransformPoint(rightWorld), relative: false, smooth: false, lockstep: true);
                ik.SetTarget(false, true, avatarRoot.InverseTransformPoint(leftWorld), relative: false, smooth: false, lockstep: true);
            }
        }

        private static void ApplyRemoteOarSideTilt(ShipItemOar oar, Transform avatarRoot, Transform boat)
        {
            if (oar == null || oar.waterPos == null || avatarRoot == null || boat == null) return;
            // ShipItemOar.AddSideTilt uses the parent body's heading and the side in
            // walk-collider space (mirrored by the visual hull), not the body's local Z.
            Vector3 bow = BoatSync.ResolveSaveableBody(boat).forward;
            float tiltDeg = BoatPresentation.OarTilt(Vector3.Dot(avatarRoot.forward, bow),
                boat.InverseTransformPoint(oar.transform.position).z);
            oar.waterPos.Rotate(Vector3.forward * tiltDeg, Space.Self);
        }

        private void UpdateRemoteOarAudio(uint netId, ShipItemOar oar, bool isOverWater, bool activelyRowing)
        {
            AudioSource src = oar != null ? oar.audio : null;
            if (src == null || !src.gameObject.activeInHierarchy)
            {
                StopRemoteOarAudio();
                return;
            }

            if (!ReferenceEquals(_lastOarAudio, src))
            {
                StopRemoteOarAudio();
                _lastOarAudio = src;
                _oarAudioFilter = null;
                _oarAudioOrigSpatialBlend = src.spatialBlend;
                _oarAudioOrigMinDist = src.minDistance;
                _oarAudioOrigMaxDist = src.maxDistance;
            }

            float dt = Mathf.Max(Time.deltaTime, 0f);
            float target = activelyRowing ? 1f : (isOverWater ? 0.16f : 0f);
            float rate = activelyRowing ? 5f : 1.5f;
            _oarAudioLevel = Mathf.MoveTowards(_oarAudioLevel, target, dt * rate);

            float master = PlayerActionAudioCatalog.CrewVolume;
            if (_oarAudioLevel <= 0.002f || master <= 0.001f || SailwindCoop.Runtime.CoopBehaviour.Instance?.WorldGameplayPaused == true)
            {
                if (src.isPlaying) src.Stop();
                src.volume = 0f;
                if (_oarAudioFilter != null && _oarAudioFilter.enabled)
                    WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _oarAudioFilter, 0f);
                return;
            }

            src.spatialBlend = 1f;
            src.minDistance = 2f;
            src.maxDistance = Mathf.Max(28f, _oarAudioOrigMaxDist);
            var players = SailwindCoop.Runtime.CoopBehaviour.Instance?.Players;
            float occ = players != null ? players.GetRemoteAudioOcclusion(netId) : 0f;
            float occGain = WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _oarAudioFilter, occ);
            src.volume = _oarAudioLevel * master * occGain;
            if (!src.isPlaying && src.clip != null)
            {
                src.loop = true;
                src.Play();
            }
        }

        private void StopRemoteOarAudio()
        {
            _oarAudioLevel = 0f;
            AudioSource src = _lastOarAudio;
            _lastOarAudio = null;
            if (src != null)
            {
                try
                {
                    if (src.isPlaying) src.Stop();
                    src.volume = 0f;
                    src.spatialBlend = _oarAudioOrigSpatialBlend;
                    src.minDistance = _oarAudioOrigMinDist;
                    src.maxDistance = _oarAudioOrigMaxDist;
                    if (_oarAudioFilter != null && _oarAudioFilter.enabled)
                        WorldAudioOcclusion.ApplyFilterAndGetGain(src, ref _oarAudioFilter, 0f);
                }
                catch { }
            }
            _oarAudioFilter = null;
        }

        private static void DestroyObj(Component c)
        {
            if (c == null) return;
            try { UnityEngine.Object.Destroy(c.gameObject); }
            catch { }
        }
    }
}
