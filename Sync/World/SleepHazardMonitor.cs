using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Leader-side safety monitor during fast sea sleep: tracks land proximity, vessel separation,
    /// storm/flooding severity, mooring status across all simulated hulls, and runs bottom-scrape
    /// grounding alarms on secondary simulated hulls not covered by vanilla <c>BoatImpactSounds</c>.
    /// </summary>
    internal sealed class SleepHazardMonitor
    {
        private const float GroundingRayLength = 0.2f;
        private const float GroundingMinSpeed = 0.3f;

        private static readonly FieldInfo ScrapeAudiosField =
            AccessTools.Field(typeof(BoatImpactSounds), "scrapeAudios");

        private readonly List<Rigidbody> _bodies = new List<Rigidbody>(8);
        private readonly List<bool> _moored = new List<bool>(8);
        private readonly Dictionary<int, BoatImpactSounds> _impactSoundsCache = new Dictionary<int, BoatImpactSounds>(8);
        private readonly RaycastHit[] _rayHits = new RaycastHit[8];
        private readonly SleepStormHysteresis _stormHysteresis = new SleepStormHysteresis();
        private int _groundingMask;
        private WavesInertia _waves;
        private float _nextWavesLookup;
        private const float SampleInterval = 0.25f;
        private float _lastSampleUnscaledTime = float.NegativeInfinity;
        private float _lastAttemptUnscaledTime = float.NegativeInfinity;
        private bool _hasPreviousProximityCap;
        private byte _lastValidCap = (byte)WorldClockRates.SeaSleep;
        private bool _sampleFaulted;
        private CoopLog.Repeat _sampleErrors, _groundingErrors;

        public bool HasUnmooredSimulatedBoat { get; private set; }
        public float MinDistanceToLand { get; private set; } = float.PositiveInfinity;
        public float MinDistanceToOtherVessel { get; private set; } = float.PositiveInfinity;
        public bool HeavyStorm { get; private set; }
        // Keep real Crest/normal rendering when local obstacle/weather data is unknown.
        internal bool RequiresRenderedCruise => HeavyStorm || _sampleFaulted;
        public bool AnyHullUnsettled { get; private set; }
        public byte ProximityCapRate => _sampleFaulted ? (byte)1 : _lastValidCap;
        public byte HazardFlags { get; private set; }

        public bool NeedsFreshSample(float nowUnscaled)
        {
            // A failed attempt invalidates the safe sample, but is still an attempt.
            // Repeated native failures must not turn awake telemetry into a per-frame scan.
            float stamp = _sampleFaulted ? _lastAttemptUnscaledTime : _lastSampleUnscaledTime;
            return nowUnscaled < stamp || nowUnscaled - stamp >= SampleInterval;
        }

        // Valid active sleep samples remain per-frame for safety. Once a sample has failed,
        // physics is already at 1x and real rendering restored; retry on the normal cadence.
        internal bool ShouldSampleWhenActive(float nowUnscaled) => !_sampleFaulted || NeedsFreshSample(nowUnscaled);

        public void Reset()
        {
            _bodies.Clear();
            _moored.Clear();
            _impactSoundsCache.Clear();
            _stormHysteresis.Reset();
            _lastSampleUnscaledTime = float.NegativeInfinity;
            _lastAttemptUnscaledTime = float.NegativeInfinity;
            _hasPreviousProximityCap = false;
            HasUnmooredSimulatedBoat = false;
            MinDistanceToLand = float.PositiveInfinity;
            MinDistanceToOtherVessel = float.PositiveInfinity;
            HeavyStorm = false;
            AnyHullUnsettled = false;
            _lastValidCap = (byte)WorldClockRates.SeaSleep;
            _sampleFaulted = false;
            HazardFlags = 0;
        }

        public void Sample(bool isLeader, bool checkMultiHullGrounding)
        {
            try
            {
                float nowUnscaled = Time.unscaledTime;
                _lastAttemptUnscaledTime = nowUnscaled;
                var coop = CoopBehaviour.Instance;
                var boats = coop?.Boats;
                if (isLeader && boats != null)
                    boats.CopySimulatedBodies(_bodies);
                else
                    _bodies.Clear();

                bool anyUnmoored = false;
                float maxWaterLevel = 0f;
                float localDistToLand = GameState.distanceToLand;
                float minLand = float.PositiveInfinity;
                Vector3 localRefPos = GameState.currentBoat != null
                    ? GameState.currentBoat.position
                    : (Camera.main != null ? Camera.main.transform.position : Vector3.zero);

                _moored.Clear();
                for (int i = 0; i < _bodies.Count; i++)
                {
                    var rb = _bodies[i];
                    bool moored = rb == null || IsMoored(rb.transform);
                    _moored.Add(moored);
                    if (rb == null || moored) continue;

                    Transform body = rb.transform;
                    anyUnmoored = true;

                    var dmg = body.GetComponent<BoatDamage>();
                    if (dmg != null && dmg.waterLevel > maxWaterLevel)
                        maxWaterLevel = dmg.waterLevel;

                    // Only unmoored sailing hulls contribute to land proximity; a docked boat in the
                    // same bubble must not throttle an open-ocean boat down to 2x.
                    if (GameState.currentBoat != null && GameState.currentBoat.IsChildOf(body))
                    {
                        if (localDistToLand < minLand) minLand = localDistToLand;
                    }
                    else
                    {
                        float separation = Vector3.Distance(localRefPos, body.position);
                        float estLand = Mathf.Max(0f, localDistToLand - separation);
                        if (estLand < minLand) minLand = estLand;
                    }
                }

                if (_bodies.Count == 0 && isLeader && !BoatLocator.IndicesAuthoritative)
                {
                    // Fallback only before authoritative boat indices load (first frames of a session);
                    // never treat kinematic/held showroom hulls as unmoored simulated vessels.
                    Transform curBody = GameState.currentBoat != null ? GameState.currentBoat.parent : null;
                    Rigidbody curRb = curBody != null ? curBody.GetComponent<Rigidbody>() : null;
                    bool isHeld = curRb != null && VesselBodyHoldTable.Instance.IsHeld(curRb);
                    anyUnmoored = curBody != null && !isHeld && (curRb == null || !curRb.isKinematic) && !IsMoored(curBody);
                    if (anyUnmoored)
                    {
                        minLand = localDistToLand;
                        if (curRb != null) { _bodies.Add(curRb); _moored.Add(false); }
                        var dmg = curBody.GetComponent<BoatDamage>();
                        if (dmg != null && dmg.waterLevel > maxWaterLevel) maxWaterLevel = dmg.waterLevel;
                    }
                }
                else if (!anyUnmoored)
                {
                    minLand = localDistToLand;
                }

                float minVesselDist = float.PositiveInfinity;
                for (int i = 0; i < _bodies.Count; i++)
                {
                    if (_bodies[i] == null) continue;
                    Vector3 pi = _bodies[i].position;
                    for (int j = i + 1; j < _bodies.Count; j++)
                    {
                        if (_bodies[j] == null) continue;
                        // Two moored boats tied next to each other at a pier do not threaten an unmoored sailing boat.
                        if (_moored[i] && _moored[j]) continue;
                        Vector3 pj = _bodies[j].position;
                        float dx = pi.x - pj.x, dz = pi.z - pj.z;
                        float dist = Mathf.Sqrt(dx * dx + dz * dz);
                        if (dist < minVesselDist) minVesselDist = dist;
                    }
                }

                // Native NPCs are collision obstacles but are not player-owned/leased hulls.
                // Kinematic NPCs may still collide. Exclude inactive or collision-disabled bodies.
                if (isLeader && anyUnmoored)
                {
                    // A scene-serialized empty fleet is valid. An unavailable registry is not
                    // evidence that other vessels have disappeared; keep the conservative cap.
                    if (!NpcBoatLocator.TryNetworkBoats(out var npcBoats))
                        throw new InvalidOperationException("Native NPC boat registry is not available");
                    for (int n = 0; n < npcBoats.Length; n++)
                    {
                        var npc = NpcBoatLocator.At(npcBoats, n);
                        if (npc == null || !npc.gameObject.activeInHierarchy) continue;
                        var obstacle = npc.GetComponent<Rigidbody>();
                        if (obstacle == null || !obstacle.detectCollisions) continue;
                        Vector3 pj = obstacle.position;
                        for (int i = 0; i < _bodies.Count; i++)
                        {
                            var rb = _bodies[i];
                            if (rb == null || rb == obstacle || _moored[i]) continue;
                            Vector3 pi = rb.position;
                            float dx = pi.x - pj.x, dz = pi.z - pj.z;
                            float dist = Mathf.Sqrt(dx * dx + dz * dz);
                            if (dist < minVesselDist) minVesselDist = dist;
                        }
                    }
                }

                float wavesMag = ReadWavesMagnitude();
                float stormDist = WeatherStorms.currentStormDistance;
                float rain = GameState.rainIntensity;
                if (WeatherStorms.instance == null || float.IsNaN(minLand) || float.IsNaN(minVesselDist) ||
                    float.IsNaN(localDistToLand) || float.IsNaN(wavesMag) || float.IsInfinity(wavesMag) ||
                    float.IsNaN(rain) || float.IsInfinity(rain) ||
                    float.IsNaN(stormDist) || float.IsInfinity(stormDist))
                    throw new InvalidOperationException("Native hazard readings are not available");
                bool weatherStorm = WeatherStorms.instance != null &&
                    string.Equals(WeatherStorms.instance.outCurrentWeather, "storm", StringComparison.OrdinalIgnoreCase);
                bool anyUnsettled = isLeader && boats != null && boats.HasAnyUnsettledSimulatedBoat();
                bool heavyStorm = _stormHysteresis.Update(
                    nowUnscaled, wavesMag, rain, stormDist, maxWaterLevel, weatherStorm);


                byte prevCap = _hasPreviousProximityCap ? _lastValidCap : (byte)WorldClockRates.HardMaxSeaSleep;
                byte cap = SleepPhysicsPolicy.ComputeProximityCap(minLand, minVesselDist, heavyStorm, anyUnsettled, prevCap);
                byte flags = 0;
                if (!float.IsNaN(minLand) && minLand < 1000f) flags |= SleepPresenceMsg.HazardNearLand;
                if (!float.IsNaN(minVesselDist) && minVesselDist < 400f) flags |= SleepPresenceMsg.HazardNearVessel;
                if (heavyStorm) flags |= SleepPresenceMsg.HazardHeavyStorm;

                // Commit the completed sample together. No native calls may throw between these assignments.
                HasUnmooredSimulatedBoat = anyUnmoored;
                MinDistanceToLand = minLand;
                MinDistanceToOtherVessel = minVesselDist;
                HeavyStorm = heavyStorm;
                AnyHullUnsettled = anyUnsettled;
                HazardFlags = flags;
                _lastValidCap = cap;
                _hasPreviousProximityCap = true;
                _lastSampleUnscaledTime = nowUnscaled;
                _sampleFaulted = false;
            }
            catch (Exception e)
            {
                // Preserve last good geometry and its hysteresis, but stop accelerated physics until a fresh sample.
                _sampleFaulted = true;
                _stormHysteresis.InterruptCalm();
                Plugin.Logger?.ReportError("[SleepHazardMonitor] Sample failed", e.Message, ref _sampleErrors);
                return;
            }

            // An alarm failure is independent of hazard sampling; it must not overwrite its valid, tighter cap.
            if (checkMultiHullGrounding && isLeader && _bodies.Count > 0)
                try { CheckMultiHullGrounding(); }
                catch (Exception e)
                {
                    Plugin.Logger?.ReportError("[SleepHazardMonitor] Grounding check failed", e.Message, ref _groundingErrors);
                }
        }

        private int ResolveGroundingMask()
        {
            if (_groundingMask != 0) return _groundingMask;
            int mask = ~((1 << 12) | (1 << 2) | (1 << 13));
            int capsuleLayer = LayerMask.NameToLayer("BoatCapsule");
            if (capsuleLayer >= 0 && capsuleLayer < 32)
                mask &= ~(1 << capsuleLayer);
            _groundingMask = mask;
            return mask;
        }

        private BoatImpactSounds ResolveImpactSounds(Transform body)
        {
            int id = body.GetInstanceID();
            if (_impactSoundsCache.TryGetValue(id, out var cached) && cached != null)
                return cached;
            var found = body.GetComponentInChildren<BoatImpactSounds>();
            if (found != null)
                _impactSoundsCache[id] = found;
            return found;
        }

        private void CheckMultiHullGrounding()
        {
            if (ScrapeAudiosField == null) return;
            var sleep = SleepSync.Instance;
            if (sleep == null) return;
            int mask = ResolveGroundingMask();

            for (int i = 0; i < _bodies.Count; i++)
            {
                var rb = _bodies[i];
                if (rb == null || rb.isKinematic) continue;
                Transform body = rb.transform;
                // Vanilla BoatImpactSounds.IsScraping already handles GameState.lastBoat.
                if (body == GameState.lastBoat) continue;
                if (IsMoored(body)) continue;
                if (rb.velocity.sqrMagnitude < GroundingMinSpeed * GroundingMinSpeed) continue;

                var sounds = ResolveImpactSounds(body);
                if (sounds == null) continue;
                var audios = ScrapeAudiosField.GetValue(sounds) as AudioSource[];
                if (audios == null || audios.Length == 0) continue;

                bool grounded = false;
                for (int a = 0; a < audios.Length && !grounded; a++)
                {
                    var src = audios[a];
                    if (src == null) continue;
                    int hitCount = Physics.RaycastNonAlloc(
                        src.transform.position,
                        Vector3.down,
                        _rayHits,
                        GroundingRayLength,
                        mask,
                        QueryTriggerInteraction.Ignore);
                    for (int h = 0; h < hitCount; h++)
                    {
                        var col = _rayHits[h].collider;
                        if (col == null || col.transform.IsChildOf(body)) continue;
                        grounded = true;
                        break;
                    }
                }

                if (grounded)
                    sleep.GroundingAlarm(body);
            }
        }

        private float ReadWavesMagnitude()
        {
            if (_waves == null && Time.unscaledTime >= _nextWavesLookup)
            {
                _nextWavesLookup = Time.unscaledTime + 2f;
                _waves = UnityEngine.Object.FindObjectOfType<WavesInertia>();
            }
            return _waves != null ? _waves.currentMagnitude : float.NaN;
        }

        private static bool IsMoored(Transform body)
        {
            if (body == null) return false;
            var ropes = body.GetComponent<BoatMooringRopes>() ?? body.GetComponentInChildren<BoatMooringRopes>(true);
            if (ropes == null) return false;
            MooringSync.PopulateRopesFromMooringSet(ropes);
            return ropes.AnyRopeMoored();
        }
    }
}
