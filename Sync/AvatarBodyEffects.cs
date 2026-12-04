using System;
using System.Collections.Generic;
using System.Reflection;
using Crest;
using HarmonyLib;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Visual 3D body effects on a remote player avatar: pipe exhale smoke, pipe bowl ember glow
    /// while inhaling, water exit drips for a few seconds after leaving water, cold breath vapor,
    /// remote oar splash wakes, and eye-level spyglass/quadrant positioning.
    /// </summary>
    internal sealed class AvatarBodyEffects
    {
        private static readonly FieldInfo PipeSmokeField = AccessTools.Field(typeof(ShipItemPipe), "smokeParticles");
        private static readonly FieldInfo QuadInspectField = AccessTools.Field(typeof(ShipItemQuadrant), "inspecting");
        private static readonly FieldInfo SpyZoomField = AccessTools.Field(typeof(ShipItemSpyglass), "currentZoom");
        private static readonly List<ShipItem> _heatScanScratch = new List<ShipItem>();

        private static Material _sharedSmokeMat;
        private static Texture2D _sharedSoftTex;
        private static Material _sharedDropMat;
        private static readonly List<AvatarBodyEffects> ActiveEyeOverrides = new List<AvatarBodyEffects>();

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
        private float _heatProbeAt;
        private bool _nearHeatSource;

        private float _oarUntil;
        private float _oarWakeAccum;

        private ShipItem _eyeItem;
        private Transform _eyeParent;
        private Vector3 _eyeLocalPos;
        private Quaternion _eyeLocalRot;
        private bool _inEyeOverrides;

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

        public void TriggerOarStroke(float durationSec = 0.45f)
        {
            _oarUntil = Mathf.Max(_oarUntil, Time.unscaledTime + durationSec);
        }

        public void Tick(uint netId, Transform avatarRoot, Transform body, Transform head, Quaternion headWorldRot, Transform rightHand, Transform boat, float moveSpeed = 0f, bool lying = false)
        {
            if (avatarRoot == null) return;

            int layer = avatarRoot.gameObject.layer;
            Transform simSpace = boat != null ? boat : Refs.shiftingWorld;

            TickExhale(avatarRoot, head, headWorldRot, layer, simSpace);
            TickPipeEmber(netId, avatarRoot, head, rightHand, layer);
            TickWetDrips(avatarRoot, body, head, layer, simSpace);
            TickColdBreath(netId, avatarRoot, head, headWorldRot, layer, simSpace, moveSpeed, lying);
        }

        public void LateTickHeldItems(
            uint netId,
            Transform avatarRoot,
            Transform head,
            Quaternion headWorldRot,
            AvatarArmIk ik,
            bool lying,
            bool emoteActive)
        {
            RestoreEyePoseInternal(removeFromList: true);
            if (avatarRoot == null || netId == 0) return;

            ShipItem held = ItemSync.Instance?.HeldItemOf(netId);
            if (held == null || held.held != null)
            {
                _oarWakeAccum = 0f;
                return;
            }

            if (held is ShipItemOar oar)
            {
                if (Time.unscaledTime < _oarUntil && oar.waterPos != null && oar.wakeParticles != null &&
                    oar.wakeParticles.gameObject.activeInHierarchy)
                {
                    oar.waterPos.localPosition = Vector3.zero;
                    oar.waterPos.localRotation = Quaternion.identity;
                    float reach = Mathf.Max(1.1f, oar.waterPosDistance);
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
                    _oarWakeAccum += Time.deltaTime * 16f;
                    int emit = Mathf.FloorToInt(_oarWakeAccum);
                    if (emit > 0)
                    {
                        _oarWakeAccum -= emit;
                        oar.wakeParticles.Emit(Mathf.Min(emit, 4));
                    }
                }
                return;
            }

            _oarWakeAccum = 0f;
            if (lying || emoteActive) return;

            Quaternion faceRot = (headWorldRot.x == 0f && headWorldRot.y == 0f && headWorldRot.z == 0f && headWorldRot.w == 0f)
                ? avatarRoot.rotation
                : headWorldRot;
            Vector3 eyePos = head != null
                ? head.position + (head.parent != avatarRoot ? faceRot * new Vector3(0f, 0.07f, 0f) : Vector3.zero)
                : (avatarRoot.position + avatarRoot.up * 1.48f);

            if (held is ShipItemSpyglass spy)
            {
                if (spy.heldRotationOffset < -10f) return;
                float zoom = 0f;
                try
                {
                    if (SpyZoomField != null) zoom = Mathf.Clamp01((float)SpyZoomField.GetValue(spy));
                }
                catch { }
                SaveEyePose(spy);
                Vector3 spyPos = eyePos + faceRot * new Vector3(0.048f, -0.025f, 0.16f + 0.05f * zoom);
                spy.transform.position = spyPos;
                spy.transform.rotation = faceRot;
                if (ik != null)
                {
                    Vector3 rightWorld = spyPos - faceRot * new Vector3(0f, 0.015f, 0.04f);
                    Vector3 leftWorld = spyPos + faceRot * new Vector3(-0.02f, -0.02f, 0.14f + 0.06f * zoom);
                    ik.SetTarget(true, true, avatarRoot.InverseTransformPoint(rightWorld), relative: false);
                    ik.SetTarget(false, true, avatarRoot.InverseTransformPoint(leftWorld), relative: false);
                }
            }
            else if (held is ShipItemQuadrant quad)
            {
                bool inspecting = false;
                try
                {
                    if (QuadInspectField != null) inspecting = (bool)QuadInspectField.GetValue(quad);
                }
                catch { }
                SaveEyePose(quad);
                Vector3 quadOffset = inspecting ? new Vector3(0.015f, -0.11f, 0.28f) : new Vector3(0.042f, -0.032f, 0.22f);
                Vector3 quadPos = eyePos + faceRot * quadOffset;
                quad.transform.position = quadPos;
                quad.transform.rotation = faceRot;
                try { quad.ExtraLateUpdate(); } catch { }
                if (ik != null)
                {
                    Vector3 rightWorld = quadPos + faceRot * new Vector3(0.04f, -0.03f, -0.02f);
                    Vector3 leftWorld = quadPos + faceRot * new Vector3(-0.05f, -0.02f, 0.02f);
                    ik.SetTarget(true, true, avatarRoot.InverseTransformPoint(rightWorld), relative: false);
                    ik.SetTarget(false, true, avatarRoot.InverseTransformPoint(leftWorld), relative: false);
                }
            }
        }

        private void SaveEyePose(ShipItem item)
        {
            if (item == null) return;
            _eyeItem = item;
            _eyeParent = item.transform.parent;
            _eyeLocalPos = item.transform.localPosition;
            _eyeLocalRot = item.transform.localRotation;
            if (!_inEyeOverrides)
            {
                _inEyeOverrides = true;
                ActiveEyeOverrides.Add(this);
            }
        }

        private void RestoreEyePoseInternal(bool removeFromList)
        {
            ShipItem item = _eyeItem;
            Transform parent = _eyeParent;
            _eyeItem = null;
            _eyeParent = null;
            if (removeFromList && _inEyeOverrides)
                ActiveEyeOverrides.Remove(this);
            _inEyeOverrides = false;
            if (item != null && item.held == null && item.transform.parent == parent)
            {
                item.transform.localPosition = _eyeLocalPos;
                item.transform.localRotation = _eyeLocalRot;
            }
        }

        public void Clear()
        {
            RestoreEyePoseInternal(removeFromList: true);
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
            _oarUntil = 0f;
            _oarWakeAccum = 0f;

            DestroyObj(_pipeExhale);
            _pipeExhale = null;
            DestroyObj(_emberLight);
            _emberLight = null;
            DestroyObj(_wetDrips);
            _wetDrips = null;
            DestroyObj(_coldBreath);
            _coldBreath = null;
        }

        private void TickExhale(Transform avatarRoot, Transform head, Quaternion headWorldRot, int layer, Transform simSpace)
        {
            if (_pipeExhale == null) return;
            if (_pipeExhale.gameObject.layer != layer)
                _pipeExhale.gameObject.layer = layer;

            bool emitting = Time.unscaledTime < _exhaleUntil;
            if (!emitting)
            {
                var off = _pipeExhale.emission;
                if (off.enabled) off.enabled = false;
                if (!_pipeExhale.isPlaying) return;
                if (_pipeExhale.particleCount == 0)
                {
                    _pipeExhale.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                    return;
                }
            }

            Quaternion faceRot = (headWorldRot.x == 0f && headWorldRot.y == 0f && headWorldRot.z == 0f && headWorldRot.w == 0f)
                ? avatarRoot.rotation
                : headWorldRot;
            Vector3 mouthPos = head != null
                ? (head.position + faceRot * new Vector3(0f, -0.05f, 0.14f))
                : (avatarRoot.position + avatarRoot.up * 0.32f + faceRot * new Vector3(0f, 0f, 0.16f));
            _pipeExhale.transform.position = mouthPos;
            _pipeExhale.transform.rotation = faceRot;

            var main = _pipeExhale.main;
            SetSimulationSpace(ref main, simSpace);

            var emission = _pipeExhale.emission;
            if (emission.enabled != emitting)
                emission.enabled = emitting;

            if (emitting && !_pipeExhale.isPlaying && _pipeExhale.gameObject.activeInHierarchy)
                _pipeExhale.Play();
        }

        private void TickPipeEmber(uint netId, Transform avatarRoot, Transform head, Transform rightHand, int layer)
        {
            float now = Time.unscaledTime;
            if (_inhaling && now >= _inhaleUntil)
                _inhaling = false;

            if ((_inhaling || _emberIntensity > 0.01f) && now >= _pipeProbeAt)
            {
                _pipeProbeAt = now + 0.25f;
                var current = ItemSync.Instance?.HeldItemOf(netId) as ShipItemPipe;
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
                    _cachedPipeSmoke.Emit(Mathf.Min(count, 3));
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
                worldPos = _cachedPipeSmoke.transform.position;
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
            if (!active && (_wetDrips == null || !_wetDrips.isPlaying)) return;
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
            }

            Vector3 low = body != null ? body.position : (avatarRoot.position - avatarRoot.up * 0.50f);
            Vector3 high = head != null ? head.position : (avatarRoot.position + avatarRoot.up * 0.45f);
            _wetDrips.transform.position = Vector3.Lerp(low, high, 0.55f);
            _wetDrips.transform.rotation = avatarRoot.rotation;

            var main = _wetDrips.main;
            SetSimulationSpace(ref main, simSpace);

            var emission = _wetDrips.emission;
            if (emission.enabled != active)
                emission.enabled = active;
            if (active)
                emission.rateOverTime = new ParticleSystem.MinMaxCurve(7f * _wetFactor);

            if (active && !_wetDrips.isPlaying && _wetDrips.gameObject.activeInHierarchy)
                _wetDrips.Play();
        }

        private void TickColdBreath(uint netId, Transform avatarRoot, Transform head, Quaternion headWorldRot, int layer, Transform simSpace, float moveSpeed, bool lying)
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

            float chill = SitGeometry.ComputeColdBreathFactor(night, GameState.rainIntensity, latZ, _wetFactor, _nearHeatSource);
            bool smoking = _inhaling || now < _exhaleUntil;
            float period = moveSpeed > 1.5f ? 2.4f : 3.6f;
            float phase = (Time.time + (netId * 0.71f)) % period;
            bool emitting = chill > 0.12f && !smoking && !lying && phase < 0.95f;

            if (!emitting && (_coldBreath == null || !_coldBreath.isPlaying)) return;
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
                    _coldBreath.Stop(true, ParticleSystemStopBehavior.StopEmitting);
                return;
            }

            Quaternion faceRot = (headWorldRot.x == 0f && headWorldRot.y == 0f && headWorldRot.z == 0f && headWorldRot.w == 0f)
                ? avatarRoot.rotation
                : headWorldRot;
            Vector3 mouthPos = head != null
                ? (head.position + faceRot * new Vector3(0f, -0.05f, 0.14f))
                : (avatarRoot.position + avatarRoot.up * 0.32f + faceRot * new Vector3(0f, 0f, 0.16f));
            _coldBreath.transform.position = mouthPos;
            _coldBreath.transform.rotation = faceRot;

            var main = _coldBreath.main;
            SetSimulationSpace(ref main, simSpace);
            main.startColor = new ParticleSystem.MinMaxGradient(new Color(0.88f, 0.93f, 0.98f, 0.10f + 0.12f * chill));

            var emission = _coldBreath.emission;
            if (!emission.enabled) emission.enabled = true;
            emission.rateOverTime = new ParticleSystem.MinMaxCurve(8f * chill);

            if (!_coldBreath.isPlaying && _coldBreath.gameObject.activeInHierarchy)
                _coldBreath.Play();
        }

        private static bool IsNearLitStove(Vector3 pos)
        {
            try
            {
                ShipItemRegistry.Snapshot(_heatScanScratch);
                for (int i = 0; i < _heatScanScratch.Count; i++)
                {
                    if (_heatScanScratch[i] is ShipItemStove stove && stove != null && stove.GetHeat() > 0.01f &&
                        (stove.transform.position - pos).sqrMagnitude <= 7.84f)
                    {
                        _heatScanScratch.Clear();
                        return true;
                    }
                }
                _heatScanScratch.Clear();
            }
            catch { _heatScanScratch.Clear(); }
            return false;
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

        private static void SetSimulationSpace(ref ParticleSystem.MainModule main, Transform simSpace)
        {
            if (simSpace != null)
            {
                if (main.simulationSpace != ParticleSystemSimulationSpace.Custom)
                    main.simulationSpace = ParticleSystemSimulationSpace.Custom;
                if (main.customSimulationSpace != simSpace)
                    main.customSimulationSpace = simSpace;
            }
            else if (main.simulationSpace != ParticleSystemSimulationSpace.World)
            {
                main.simulationSpace = ParticleSystemSimulationSpace.World;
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

        private static void DestroyObj(Component c)
        {
            if (c == null) return;
            try { UnityEngine.Object.Destroy(c.gameObject); }
            catch { }
        }
    }
}
