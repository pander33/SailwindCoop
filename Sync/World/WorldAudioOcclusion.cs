using System;
using System.Collections.Generic;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Evaluates structural audio muffling (buildings, walls, floors/decks, closed hatches and house doors)
    /// across Sailwind's split <c>worldBoat</c>/<c>walkCol</c> and shore coordinate frames.
    /// Zero steady-state GC allocations; degrades to unmuffled audio on any unexpected error.
    /// </summary>
    internal static class WorldAudioOcclusion
    {
        private enum StructuralKind : byte
        {
            Unknown = 0,
            Ignore = 1,
            BoatWalk = 2,
            World = 3,
            WorldDock = 4,
        }

        // Excludes Water(4), UI(5), Disabled/Crate items(26), and Preview Studio(30).
        // Includes IgnoreRaycast(2) because DockPushCol switches solid stone piers onto layer 2 ashore.
        private const int RaycastMask = ~((1 << 4) | (1 << 5) | (1 << 26) | (1 << 30));
        private const int MaxCachedColliders = 8192;
        private const float DetachedBoatKeepRadiusSq = 85f * 85f;
        private const float NearbyWorldBoatSegmentRadiusSq = 38f * 38f;

        private static readonly RaycastHit[] HitsBuffer = new RaycastHit[128];
        private static readonly int[] BarrierConvexIds = new int[64];
        private static readonly float[] BarrierDistances = new float[64];
        private static readonly float[] BarrierEndDistances = new float[64];
        private static readonly Dictionary<int, StructuralKind> Roles = new Dictionary<int, StructuralKind>(512);
        private static readonly Dictionary<Transform, Transform> WalkCopies = new Dictionary<Transform, Transform>(16);
        private static readonly HashSet<Transform> KnownBoatRoots = new HashSet<Transform>();
        private static readonly HashSet<Transform> KnownWalkRoots = new HashSet<Transform>();
        private static readonly HashSet<Transform> ScannedMastBoats = new HashSet<Transform>();
        private static readonly HashSet<Transform> MastWalkRoots = new HashSet<Transform>();
        private static readonly List<BoatEmbarkCollider> EmbarkScratch = new List<BoatEmbarkCollider>(4);
        private static readonly List<Mast> MastScratch = new List<Mast>(4);

        private static int _lastBoatEpoch = -1;
        private static int _epochCheckFrame = -1;
        private static bool _boatsSeeded;
        private static AudioListener _cachedAudioListener;
        private static float _audioListenerRetryAt;
        private static bool _warned;

        public static bool Enabled => Plugin.Cfg == null || Plugin.Cfg.SoundOcclusion.Value;

        internal struct Tracker
        {
            private float _target;
            private float _smoothed;
            private float _nextSampleAt;
            private float _lastUpdateAt;
            private bool _seeded;
            private bool _hasSample;

            public float Value => Enabled ? _smoothed : 0f;
            public float Gain => AudioOcclusionMath.ComputeVolumeGain(Value);

            public void Reset()
            {
                _target = 0f;
                _smoothed = 0f;
                _nextSampleAt = 0f;
                _lastUpdateAt = 0f;
                _hasSample = false;
            }

            public float Update(uint seed, Vector3 sourceWorldPos, Transform sourceBoat, float maxAudibleDistance, float dt)
            {
                if (!Enabled || maxAudibleDistance <= 0.01f)
                {
                    _target = 0f;
                    _smoothed = 0f;
                    _hasSample = false;
                    return 0f;
                }
                if (Time.timeScale <= 0f || CoopBehaviour.Instance?.WorldGameplayPaused == true)
                    return Value;

                float now = Time.unscaledTime;
                if (!_seeded)
                {
                    _seeded = true;
                    _nextSampleAt = now + AudioOcclusionMath.StaggeredDelay(seed);
                }

                if (!TryGetListenerContext(out Vector3 listenerPos, out Transform listenerBoat, out bool listenerDetached))
                {
                    _target = 0f;
                    _smoothed = AudioOcclusionMath.AdvanceSmoothed(_smoothed, 0f, dt);
                    return _smoothed;
                }

                float sqrDist = (sourceWorldPos - listenerPos).sqrMagnitude;
                if (sqrDist > maxAudibleDistance * maxAudibleDistance)
                {
                    _target = 0f;
                    _smoothed = 0f;
                    _hasSample = false;
                    return 0f;
                }

                bool stale = !_hasSample || now - _lastUpdateAt > 0.6f;
                _lastUpdateAt = now;

                if (stale || now >= _nextSampleAt)
                {
                    _nextSampleAt = now + AudioOcclusionMath.PollIntervalSec;
                    _target = SampleTarget(listenerPos, listenerBoat, listenerDetached, sourceWorldPos, sourceBoat, Mathf.Sqrt(sqrDist));
                    if (!_hasSample)
                    {
                        _smoothed = _target;
                        _hasSample = true;
                        return _smoothed;
                    }
                }

                _smoothed = AudioOcclusionMath.AdvanceSmoothed(_smoothed, _target, dt);
                return _smoothed;
            }

            /// <summary>
            /// Ensures a freshly woken or previously stale source starts its immediate one-shot at the live
            /// muffling level instead of waiting for the next 10 Hz poll.
            /// </summary>
            public float EnsureFreshForImmediatePlay(uint seed, Vector3 sourceWorldPos, Transform sourceBoat, float maxAudibleDistance)
            {
                if (!Enabled || maxAudibleDistance <= 0.01f) return 0f;
                float now = Time.unscaledTime;
                if (_hasSample && now - _lastUpdateAt <= 0.35f)
                    return _smoothed;

                if (!TryGetListenerContext(out Vector3 listenerPos, out Transform listenerBoat, out bool listenerDetached))
                    return 0f;
                float sqrDist = (sourceWorldPos - listenerPos).sqrMagnitude;
                if (sqrDist > maxAudibleDistance * maxAudibleDistance) return 0f;

                if (!_seeded) _seeded = true;
                _nextSampleAt = now + AudioOcclusionMath.PollIntervalSec;
                _lastUpdateAt = now;
                _target = SampleTarget(listenerPos, listenerBoat, listenerDetached, sourceWorldPos, sourceBoat, Mathf.Sqrt(sqrDist));
                _smoothed = _target;
                _hasSample = true;
                return _smoothed;
            }
        }

        public static void Clear()
        {
            Roles.Clear();
            WalkCopies.Clear();
            KnownBoatRoots.Clear();
            KnownWalkRoots.Clear();
            ScannedMastBoats.Clear();
            MastWalkRoots.Clear();
            EmbarkScratch.Clear();
            MastScratch.Clear();
            _epochCheckFrame = -1;
            _boatsSeeded = false;
            _cachedAudioListener = null;
            _audioListenerRetryAt = 0f;
        }

        /// <summary>
        /// Applies low-pass filtering onto <paramref name="source"/> when occluded and disables the filter
        /// component completely in clear air so unoccluded sources add zero Unity DSP cost.
        /// </summary>
        public static float ApplyFilterAndGetGain(AudioSource source, ref AudioLowPassFilter filter, float occlusion)
        {
            if (source == null) return 1f;
            float occ = Enabled ? AudioOcclusionMath.Clamp01(occlusion) : 0f;
            if (occ < AudioOcclusionMath.BypassThreshold)
            {
                if (filter != null && filter.enabled)
                {
                    filter.cutoffFrequency = AudioOcclusionMath.MaxCutoffHz;
                    filter.enabled = false;
                }
                return 1f;
            }

            try
            {
                if (filter == null)
                {
                    filter = source.GetComponent<AudioLowPassFilter>();
                    if (filter == null)
                    {
                        filter = source.gameObject.AddComponent<AudioLowPassFilter>();
                        filter.lowpassResonanceQ = 1f;
                    }
                }
                if (filter != null)
                {
                    filter.cutoffFrequency = AudioOcclusionMath.ComputeCutoffHz(occ);
                    if (!filter.enabled) filter.enabled = true;
                }
            }
            catch (Exception e)
            {
                WarnOnce("[WorldAudioOcclusion] AudioLowPassFilter setup failed: " + e.Message);
                return 1f;
            }

            return AudioOcclusionMath.ComputeVolumeGain(occ);
        }

        public static float EvaluateInstant(Vector3 sourceWorldPos, Transform sourceBoat, float maxDistance)
        {
            if (!Enabled || maxDistance <= 0.01f ||
                !TryGetListenerContext(out Vector3 listenerPos, out Transform listenerBoat, out bool listenerDetached))
                return 0f;
            float sqr = (sourceWorldPos - listenerPos).sqrMagnitude;
            if (sqr > maxDistance * maxDistance) return 0f;
            return SampleTarget(listenerPos, listenerBoat, listenerDetached, sourceWorldPos, sourceBoat, Mathf.Sqrt(sqr));
        }

        private static bool TryGetListenerContext(out Vector3 listenerPos, out Transform listenerBoat, out bool listenerDetached)
        {
            listenerPos = Vector3.zero;
            listenerBoat = null;
            listenerDetached = false;

            try
            {
                if (!GameState.playing || GameState.currentlyLoading) return false;

                int frame = Time.frameCount;
                if (_epochCheckFrame != frame)
                {
                    _epochCheckFrame = frame;
                    int epoch = BoatLocator.SetEpoch;
                    if (epoch != _lastBoatEpoch)
                    {
                        _lastBoatEpoch = epoch;
                        Roles.Clear();
                        WalkCopies.Clear();
                        KnownBoatRoots.Clear();
                        KnownWalkRoots.Clear();
                        ScannedMastBoats.Clear();
                        MastWalkRoots.Clear();
                        _boatsSeeded = false;
                    }
                    else if (Roles.Count > MaxCachedColliders)
                    {
                        Roles.Clear();
                    }
                }

                var coop = CoopBehaviour.Instance;
                var players = coop?.Players;
                Transform ears = ResolveAudioListenerTransform(players);
                if (ears == null) return false;

                listenerPos = ears.position;
                try { listenerDetached = BoatCamera.on || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen; }
                catch { listenerDetached = false; }

                Transform candidateBoat = players != null ? players.LocalBoat : GameState.currentBoat;
                if (!listenerDetached)
                {
                    listenerBoat = candidateBoat;
                }
                else if (candidateBoat != null && (candidateBoat.position - listenerPos).sqrMagnitude <= DetachedBoatKeepRadiusSq)
                {
                    listenerBoat = candidateBoat;
                }

                return true;
            }
            catch (Exception e)
            {
                WarnOnce("[WorldAudioOcclusion] Listener resolve failed: " + e.Message);
                return false;
            }
        }

        private static Transform ResolveAudioListenerTransform(PlayerSync players)
        {
            float now = Time.unscaledTime;
            if (_cachedAudioListener == null || !_cachedAudioListener.isActiveAndEnabled)
            {
                if (now >= _audioListenerRetryAt)
                {
                    _audioListenerRetryAt = now + 0.75f;
                    try { _cachedAudioListener = UnityEngine.Object.FindObjectOfType<AudioListener>(); }
                    catch { _cachedAudioListener = null; }
                }
            }
            if (_cachedAudioListener != null && _cachedAudioListener.isActiveAndEnabled)
                return _cachedAudioListener.transform;

            Camera cam = players != null ? players.PickRenderCamera() : Camera.main;
            return cam != null ? cam.transform : null;
        }

        private static float SampleTarget(
            Vector3 listenerPos,
            Transform boatL,
            bool listenerDetached,
            Vector3 sourcePos,
            Transform boatS,
            float distance)
        {
            if (distance <= AudioOcclusionMath.MinCheckDistance)
                return 0f;

            try
            {
                EnsureAllBoatsSeeded();

                Transform walkL = boatL != null ? ResolveWalkCopy(boatL) : null;
                if (walkL == null) boatL = null;

                Transform walkS = null;
                if (boatS != null)
                {
                    walkS = boatS == boatL ? walkL : ResolveWalkCopy(boatS);
                    if (walkS == null) boatS = null;
                }

                bool sameBoat = !listenerDetached && boatL != null && boatL == boatS;
                bool checkWorld = !sameBoat;
                Transform boat1 = boatL;
                Transform walk1 = walkL;
                Transform boat2 = (boatS != null && boatS != boatL) ? boatS : null;
                Transform walk2 = boat2 != null ? walkS : null;

                Vector3 dir = (sourcePos - listenerPos) / distance;
                if (checkWorld && (boat1 == null || boat2 == null))
                    FillNearbyWorldBoats(listenerPos, dir, distance, ref boat1, ref walk1, ref boat2, ref walk2);

                int centerBarriers = ProbeCenterBarriers(
                    listenerPos, sourcePos,
                    boat1, walk1,
                    boat2, walk2,
                    checkWorld);
                if (centerBarriers <= 0)
                    return 0f;

                Vector3 upRef = sameBoat ? boat1.up : Vector3.up;
                Vector3 right = Vector3.Cross(upRef, dir);
                if (right.sqrMagnitude < 1e-4f)
                {
                    Vector3 fallbackFwd = sameBoat ? boat1.forward : Vector3.forward;
                    right = Vector3.Cross(fallbackFwd, dir);
                    if (right.sqrMagnitude < 1e-4f) right = Vector3.right;
                }
                right.Normalize();

                Vector3 lateral = right * AudioOcclusionMath.LateralOffsetMeters;
                bool leftBlocked = IsOffsetBypassBlocked(
                    listenerPos, sourcePos, -lateral,
                    boat1, walk1, boat2, walk2, checkWorld);
                bool rightBlocked = IsOffsetBypassBlocked(
                    listenerPos, sourcePos, lateral,
                    boat1, walk1, boat2, walk2, checkWorld);

                if (!leftBlocked && !rightBlocked)
                    return 0f;

                Vector3 upperAxis = Mathf.Abs(Vector3.Dot(upRef, dir)) < 0.85f
                    ? upRef
                    : Vector3.Cross(dir, right).normalized;
                Vector3 upper = upperAxis * AudioOcclusionMath.UpperOffsetMeters;
                bool upBlocked = IsOffsetBypassBlocked(
                    listenerPos, sourcePos, upper,
                    boat1, walk1, boat2, walk2, checkWorld);

                return AudioOcclusionMath.EvaluateCascadeTarget(
                    centerBlocked: true,
                    leftBlocked: leftBlocked,
                    rightBlocked: rightBlocked,
                    upBlocked: upBlocked,
                    centerDistinctBarriers: centerBarriers);
            }
            catch (Exception e)
            {
                WarnOnce("[WorldAudioOcclusion] SampleTarget failed: " + e.Message);
                return 0f;
            }
        }

        private static void FillNearbyWorldBoats(
            Vector3 origin,
            Vector3 dir,
            float distance,
            ref Transform boat1,
            ref Transform walk1,
            ref Transform boat2,
            ref Transform walk2)
        {
            List<Transform> allBoats = BoatLocator.FindAllBoats();
            Transform cand1 = null, candWalk1 = null;
            float bestDistSq1 = NearbyWorldBoatSegmentRadiusSq;
            Transform cand2 = null, candWalk2 = null;
            float bestDistSq2 = NearbyWorldBoatSegmentRadiusSq;

            for (int i = 0; i < allBoats.Count; i++)
            {
                Transform hull = allBoats[i];
                if (hull == null || hull == boat1 || hull == boat2 || !hull.gameObject.activeInHierarchy)
                    continue;

                Vector3 rel = hull.position - origin;
                float proj = Mathf.Clamp(Vector3.Dot(rel, dir), 0f, distance);
                float distSq = (rel - dir * proj).sqrMagnitude;
                if (cand2 != null ? distSq >= bestDistSq2 : distSq > bestDistSq2)
                    continue;

                Transform walk = ResolveWalkCopy(hull);
                if (walk == null) continue;

                if (distSq < bestDistSq1 || cand1 == null)
                {
                    cand2 = cand1;
                    candWalk2 = candWalk1;
                    bestDistSq2 = cand1 != null ? bestDistSq1 : NearbyWorldBoatSegmentRadiusSq;
                    cand1 = hull;
                    candWalk1 = walk;
                    bestDistSq1 = distSq;
                }
                else if (distSq < bestDistSq2 || cand2 == null)
                {
                    cand2 = hull;
                    candWalk2 = walk;
                    bestDistSq2 = distSq;
                }
            }

            if (boat1 == null && cand1 != null)
            {
                boat1 = cand1;
                walk1 = candWalk1;
                if (boat2 == null && cand2 != null)
                {
                    boat2 = cand2;
                    walk2 = candWalk2;
                }
            }
            else if (boat2 == null && cand1 != null)
            {
                boat2 = cand1;
                walk2 = candWalk1;
            }
        }

        private static bool IsOffsetBypassBlocked(
            Vector3 listenerPos,
            Vector3 sourcePos,
            Vector3 offset,
            Transform boat1,
            Transform walk1,
            Transform boat2,
            Transform walk2,
            bool checkWorld)
        {
            Vector3 lOff = listenerPos + offset;
            if (IsRawSegmentBlocked(
                    listenerPos, lOff,
                    AudioOcclusionMath.OffsetStepStartInsetMeters, 0f,
                    boat1, walk1, boat2, walk2, checkWorld))
                return true;

            Vector3 sOff = sourcePos + offset;
            if (IsRawSegmentBlocked(
                    sourcePos, sOff,
                    AudioOcclusionMath.OffsetStepStartInsetMeters, 0f,
                    boat1, walk1, boat2, walk2, checkWorld))
                return true;

            return IsRawSegmentBlocked(
                lOff, sOff,
                AudioOcclusionMath.EndpointInsetMeters, AudioOcclusionMath.EndpointInsetMeters,
                boat1, walk1, boat2, walk2, checkWorld);
        }

        private static int ProbeCenterBarriers(
            Vector3 worldA,
            Vector3 worldB,
            Transform boat1,
            Transform walk1,
            Transform boat2,
            Transform walk2,
            bool checkWorld)
        {
            Vector3 delta = worldB - worldA;
            float fullLen = delta.magnitude;
            float inset = AudioOcclusionMath.EndpointInsetMeters;
            float probeLen = fullLen - inset * 2f;
            if (probeLen <= 0.05f) return 0;

            Vector3 dir = delta / fullLen;
            Vector3 pA = worldA + dir * inset;
            Vector3 pB = worldB - dir * inset;

            int count = 0;
            if (boat1 != null && walk1 != null)
                CollectBoatWalkHits(pA, pB, probeLen, boat1, walk1, ref count);
            if (boat2 != null && walk2 != null)
                CollectBoatWalkHits(pA, pB, probeLen, boat2, walk2, ref count);
            if (checkWorld)
                CollectWorldHits(pA, pB, probeLen, ref count);

            return count > 0
                ? AudioOcclusionMath.CountDistinctBarriers(BarrierConvexIds, BarrierDistances, BarrierEndDistances, count)
                : 0;
        }

        private static bool IsRawSegmentBlocked(
            Vector3 worldA,
            Vector3 worldB,
            float startInset,
            float endInset,
            Transform boat1,
            Transform walk1,
            Transform boat2,
            Transform walk2,
            bool checkWorld)
        {
            Vector3 delta = worldB - worldA;
            float fullLen = delta.magnitude;
            float probeLen = fullLen - startInset - endInset;
            if (probeLen <= 0.04f) return false;

            Vector3 dir = delta / fullLen;
            Vector3 pA = worldA + dir * startInset;
            Vector3 pB = worldB - dir * endInset;

            if (boat1 != null && walk1 != null && HasBoatWalkHit(pA, pB, boat1, walk1))
                return true;
            if (boat2 != null && walk2 != null && HasBoatWalkHit(pA, pB, boat2, walk2))
                return true;
            if (checkWorld && HasWorldHit(pA, pB, probeLen))
                return true;

            return false;
        }

        private static void CollectBoatWalkHits(
            Vector3 worldA,
            Vector3 worldB,
            float probeLen,
            Transform boat,
            Transform walkCol,
            ref int outCount)
        {
            Vector3 wA = walkCol.TransformPoint(boat.InverseTransformPoint(worldA));
            Vector3 wB = walkCol.TransformPoint(boat.InverseTransformPoint(worldB));
            Vector3 wDelta = wB - wA;
            float wLen = wDelta.magnitude;
            if (wLen <= 0.04f) return;
            Vector3 wDir = wDelta / wLen;
            float toWorld = probeLen / wLen;

            int nFwd = Physics.RaycastNonAlloc(wA, wDir, HitsBuffer, wLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nFwd && outCount < BarrierDistances.Length; i++)
            {
                Collider col = HitsBuffer[i].collider;
                if (IsValidBoatWalkStructure(col, walkCol))
                {
                    BarrierConvexIds[outCount] = GetConvexColliderId(col);
                    BarrierDistances[outCount] = HitsBuffer[i].distance * toWorld;
                    outCount++;
                }
            }

            int nRev = Physics.RaycastNonAlloc(wB, -wDir, HitsBuffer, wLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nRev && outCount < BarrierDistances.Length; i++)
            {
                Collider col = HitsBuffer[i].collider;
                if (IsValidBoatWalkStructure(col, walkCol))
                {
                    BarrierConvexIds[outCount] = GetConvexColliderId(col);
                    BarrierDistances[outCount] = Mathf.Max(0f, (wLen - HitsBuffer[i].distance) * toWorld);
                    outCount++;
                }
            }
        }

        private static bool HasBoatWalkHit(Vector3 worldA, Vector3 worldB, Transform boat, Transform walkCol)
        {
            Vector3 wA = walkCol.TransformPoint(boat.InverseTransformPoint(worldA));
            Vector3 wB = walkCol.TransformPoint(boat.InverseTransformPoint(worldB));
            Vector3 wDelta = wB - wA;
            float wLen = wDelta.magnitude;
            if (wLen <= 0.04f) return false;
            Vector3 wDir = wDelta / wLen;

            int nFwd = Physics.RaycastNonAlloc(wA, wDir, HitsBuffer, wLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nFwd; i++)
            {
                if (IsValidBoatWalkStructure(HitsBuffer[i].collider, walkCol))
                    return true;
            }

            int nRev = Physics.RaycastNonAlloc(wB, -wDir, HitsBuffer, wLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nRev; i++)
            {
                if (IsValidBoatWalkStructure(HitsBuffer[i].collider, walkCol))
                    return true;
            }
            return false;
        }

        private static void CollectWorldHits(Vector3 pA, Vector3 pB, float probeLen, ref int outCount)
        {
            Vector3 dir = (pB - pA) / probeLen;

            int nFwd = Physics.RaycastNonAlloc(pA, dir, HitsBuffer, probeLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nFwd && outCount < BarrierDistances.Length; i++)
            {
                Collider col = HitsBuffer[i].collider;
                if (IsWorldStructure(ClassifyCollider(col)))
                {
                    BarrierConvexIds[outCount] = GetConvexColliderId(col);
                    BarrierDistances[outCount] = HitsBuffer[i].distance;
                    outCount++;
                }
            }

            int nRev = Physics.RaycastNonAlloc(pB, -dir, HitsBuffer, probeLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nRev && outCount < BarrierDistances.Length; i++)
            {
                Collider col = HitsBuffer[i].collider;
                if (IsWorldStructure(ClassifyCollider(col)))
                {
                    BarrierConvexIds[outCount] = GetConvexColliderId(col);
                    BarrierDistances[outCount] = Mathf.Max(0f, probeLen - HitsBuffer[i].distance);
                    outCount++;
                }
            }
        }

        private static bool HasWorldHit(Vector3 pA, Vector3 pB, float probeLen)
        {
            Vector3 dir = (pB - pA) / probeLen;

            int nFwd = Physics.RaycastNonAlloc(pA, dir, HitsBuffer, probeLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nFwd; i++)
            {
                if (IsWorldStructure(ClassifyCollider(HitsBuffer[i].collider)))
                    return true;
            }

            int nRev = Physics.RaycastNonAlloc(pB, -dir, HitsBuffer, probeLen, RaycastMask, QueryTriggerInteraction.Ignore);
            for (int i = 0; i < nRev; i++)
            {
                if (IsWorldStructure(ClassifyCollider(HitsBuffer[i].collider)))
                    return true;
            }
            return false;
        }

        private static int GetConvexColliderId(Collider col)
            => (col is BoxCollider || (col is MeshCollider mc && mc.convex)) ? col.GetInstanceID() : 0;

        private static bool IsWorldStructure(StructuralKind kind)
            => kind == StructuralKind.World || kind == StructuralKind.WorldDock;

        private static bool IsValidBoatWalkStructure(Collider col, Transform walkCol)
        {
            if (col == null || walkCol == null) return false;
            if (!col.transform.IsChildOf(walkCol)) return false;
            return ClassifyCollider(col) == StructuralKind.BoatWalk;
        }

        private static void EnsureAllBoatsSeeded()
        {
            if (_boatsSeeded) return;
            List<Transform> allBoats = BoatLocator.FindAllBoats();
            if (allBoats == null || allBoats.Count == 0) return;
            _boatsSeeded = true;

            for (int i = 0; i < allBoats.Count; i++)
            {
                Transform hull = allBoats[i];
                if (hull == null) continue;
                RegisterBoatRoot(hull);

                EmbarkScratch.Clear();
                hull.GetComponentsInChildren(true, EmbarkScratch);
                Transform walk = null;
                for (int e = 0; e < EmbarkScratch.Count; e++)
                {
                    BoatEmbarkCollider col = EmbarkScratch[e];
                    if (col != null && col.transform.parent == hull && col.walkCollider != null)
                    {
                        walk = col.walkCollider;
                        KnownWalkRoots.Add(walk);
                        if (walk.gameObject.activeInHierarchy)
                            WalkCopies[hull] = walk;
                        break;
                    }
                }
                EmbarkScratch.Clear();

                RegisterBoatMastsOnce(hull, walk);
            }
        }

        private static void RegisterBoatRoot(Transform hull)
        {
            if (hull == null) return;
            KnownBoatRoots.Add(hull);
            Transform parent = hull.parent;
            if (parent != null && (parent.GetComponent<Rigidbody>() != null || parent.GetComponent<BoatDamage>() != null))
                KnownBoatRoots.Add(parent);
        }

        private static Transform ResolveWalkCopy(Transform hull)
        {
            if (hull == null) return null;
            if (WalkCopies.TryGetValue(hull, out Transform cached) && cached != null && cached.gameObject.activeInHierarchy)
                return cached;

            EmbarkScratch.Clear();
            hull.GetComponentsInChildren(true, EmbarkScratch);
            Transform resolved = null;
            for (int i = 0; i < EmbarkScratch.Count; i++)
            {
                BoatEmbarkCollider col = EmbarkScratch[i];
                if (col != null && col.transform.parent == hull &&
                    col.walkCollider != null && col.walkCollider.gameObject.activeInHierarchy)
                {
                    resolved = col.walkCollider;
                    break;
                }
            }
            EmbarkScratch.Clear();

            if (resolved != null)
            {
                RegisterBoatRoot(hull);
                WalkCopies[hull] = resolved;
                KnownWalkRoots.Add(resolved);
                RegisterBoatMastsOnce(hull, resolved);
            }
            return resolved;
        }

        private static void RegisterBoatMastsOnce(Transform hull, Transform walkCol)
        {
            if (hull == null || !ScannedMastBoats.Add(hull)) return;
            try
            {
                Transform scanRoot = hull.parent != null ? hull.parent : hull;
                MastScratch.Clear();
                scanRoot.GetComponentsInChildren(true, MastScratch);
                for (int i = 0; i < MastScratch.Count; i++)
                {
                    Mast mast = MastScratch[i];
                    if (mast != null && mast.walkColMast != null && mast.walkColMast != walkCol)
                        MastWalkRoots.Add(mast.walkColMast);
                }
                MastScratch.Clear();
            }
            catch { }
        }

        private static StructuralKind ClassifyCollider(Collider col)
        {
            if (col == null || col.isTrigger) return StructuralKind.Ignore;

            int layer = col.gameObject.layer;
            if (layer == 4 || layer == 5 || layer == 26 || layer == 30)
                return StructuralKind.Ignore;

            int id = col.GetInstanceID();
            if (!Roles.TryGetValue(id, out StructuralKind kind))
            {
                kind = ComputeStructuralKind(col);
                Roles[id] = kind;
            }

            if (kind == StructuralKind.Ignore)
                return StructuralKind.Ignore;
            if (layer == 2 && kind != StructuralKind.WorldDock)
                return StructuralKind.Ignore;

            return kind;
        }

        /// <summary>
        /// Computes layer-independent structural kind so runtime layer changes (<c>TerrainLayerFix</c> 2-&gt;0,
        /// <c>DockPushCol</c> 0&lt;-&gt;2, <c>CrateInventory</c> 0-&gt;26) never poison the <see cref="Roles"/> cache.
        /// </summary>
        private static StructuralKind ComputeStructuralKind(Collider col)
        {
            if (col is CharacterController || col is CapsuleCollider || col is SphereCollider)
                return StructuralKind.Ignore;

            bool inWalkColBoat = false;
            bool isBoatTagged = false;
            bool hasDockPush = false;
            bool isDoorOrHatch = false;

            Transform t = col.transform;
            if (AudioOcclusionMath.IsDoorOrHatchName(t.name))
                isDoorOrHatch = true;

            while (t != null)
            {
                if (MastWalkRoots.Contains(t))
                    return StructuralKind.Ignore;
                if (t.CompareTag("Player") || t.CompareTag("PlayerController"))
                    return StructuralKind.Ignore;
                if (t.CompareTag("WalkColBoat") || KnownWalkRoots.Contains(t))
                    inWalkColBoat = true;
                if (t.CompareTag("Boat") || KnownBoatRoots.Contains(t))
                    isBoatTagged = true;

                if (t.GetComponent<PickupableItem>() != null ||
                    t.GetComponent<ItemRigidbody>() != null ||
                    t.GetComponent<PlayerEmbarkerNew>() != null ||
                    t.GetComponent<PortDude>() != null ||
                    t.GetComponent<NPCAnimations>() != null ||
                    t.GetComponent<Sail>() != null ||
                    t.GetComponent<Mast>() != null)
                    return StructuralKind.Ignore;

                GoPointerButton btn = t.GetComponent<GoPointerButton>();
                if (btn != null)
                {
                    if (btn is GPButtonHouseDoor || btn is GPButtonTrapdoor)
                        isDoorOrHatch = true;
                    else if (btn is DockPushCol)
                        hasDockPush = true;
                    else
                        return StructuralKind.Ignore;
                }

                t = t.parent;
            }

            float minExtent = isDoorOrHatch ? AudioOcclusionMath.MinDoorExtent : AudioOcclusionMath.MinStructuralExtent;
            if (col is BoxCollider box)
            {
                Vector3 lossy = box.transform.lossyScale;
                if (!AudioOcclusionMath.IsLargeEnoughStructure(
                        box.size.x * lossy.x,
                        box.size.y * lossy.y,
                        box.size.z * lossy.z,
                        minExtent))
                    return StructuralKind.Ignore;
            }
            else if (col is MeshCollider mesh)
            {
                Mesh shared = mesh.sharedMesh;
                if (shared == null)
                    return StructuralKind.Ignore;
                Vector3 size = shared.bounds.size;
                Vector3 lossy = mesh.transform.lossyScale;
                if (!AudioOcclusionMath.IsLargeEnoughStructure(
                        size.x * lossy.x,
                        size.y * lossy.y,
                        size.z * lossy.z,
                        minExtent))
                    return StructuralKind.Ignore;
            }

            if (inWalkColBoat || col.gameObject.layer == 8)
                return StructuralKind.BoatWalk;

            if (isBoatTagged)
                return StructuralKind.Ignore;

            return hasDockPush ? StructuralKind.WorldDock : StructuralKind.World;
        }

        private static void WarnOnce(string message)
        {
            if (_warned) return;
            _warned = true;
            Plugin.Logger?.LogWarning(message);
        }
    }
}
