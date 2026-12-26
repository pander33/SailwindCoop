using System;
using System.Collections.Generic;
using SailwindCoop.Sync;

internal static class VesselLifecycleAndOceanTests
{
    private sealed class RecordingObserver : IVesselLifecycleObserver
    {
        public readonly List<VesselTransition> Transitions = new List<VesselTransition>();
        public void OnVesselTransition(in VesselTransition tr) => Transitions.Add(tr);
    }

    internal static void Run(Action<string, Action> test, Action<bool, string> assert)
    {
        test("VesselLifecycleCoordinator dispatches per-vessel transitions including merge on existing leader and HorizonIdle on split", () =>
        {
            var authority = new CoopSessionContext();
            var lc = new VesselLifecycleCoordinator();
            var obs = new RecordingObserver();
            lc.Register(obs);

            // 1. Leader 2 initially leads boat 10 in Bubble 1 Epoch 1 (scoped active)
            authority.ApplyBubbleAssign(1, 1, leaderNetId: 2, localNetId: 2,
                simulatedBoats: new ushort[] { 10 }, slavedBoats: Array.Empty<ushort>(), isDedicatedClient: true);
            authority.ConfigureScopedLeases(required: true, revoked: new ushort[] { 10 });
            authority.SetServerFencedBoats(new ushort[] { 10 });
            lc.ApplyAssignment(1, 1, 2, leaderChanged: true, authority, new ushort[] { 10 });

            assert(lc.GetMode(10) == VesselAuthorityMode.Staging, "pending scoped boat must enter Staging");
            assert(obs.Transitions.Count == 1 && obs.Transitions[0].From == VesselAuthorityMode.Unmanaged &&
                   obs.Transitions[0].To == VesselAuthorityMode.Staging && obs.Transitions[0].HandoverPendingOnServer,
                "first transition must be Unmanaged -> Staging with fence flag");

            // Grant lease for boat 10 -> ActiveSimulated
            authority.RecordActivatedScopedLease(new LocalScopedVesselLease(Guid.NewGuid(), 10, 1, 1, 1, 1));
            authority.SetServerBoatFenced(10, false);
            lc.NotifyLeaseActivated(10, 1, 1, 2);
            assert(lc.GetMode(10) == VesselAuthorityMode.ActiveSimulated, "activated boat must be ActiveSimulated");
            assert(obs.Transitions.Count == 2 && obs.Transitions[1].From == VesselAuthorityMode.Staging &&
                   obs.Transitions[1].To == VesselAuthorityMode.ActiveSimulated,
                "grant must emit Staging -> ActiveSimulated");

            // 2. Merge: Leader 2 STILL leads Bubble 1 (roleChanged == false!), gains boat 1000
            obs.Transitions.Clear();
            authority.ApplyBubbleAssign(1, 2, leaderNetId: 2, localNetId: 2,
                simulatedBoats: new ushort[] { 10, 1000 }, slavedBoats: Array.Empty<ushort>(), isDedicatedClient: true);
            authority.ConfigureScopedLeases(required: true, revoked: new ushort[] { 10, 1000 });
            authority.SetServerFencedBoats(new ushort[] { 10, 1000 });
            lc.ApplyAssignment(1, 2, 2, leaderChanged: false, authority, new ushort[] { 10, 1000 });

            assert(lc.GetMode(1000) == VesselAuthorityMode.Staging, "newly merged boat 1000 must enter Staging even when leader did not change");
            assert(obs.Transitions.Exists(t => t.BoatIndex == 1000 && t.To == VesselAuthorityMode.Staging),
                "observer must receive per-vessel Staging transition for boat 1000");

            // 3. Split: boat 1000 leaves Bubble 1 -> must enter HorizonIdle (never Unmanaged)
            obs.Transitions.Clear();
            authority.ApplyBubbleAssign(1, 3, leaderNetId: 2, localNetId: 2,
                simulatedBoats: new ushort[] { 10 }, slavedBoats: Array.Empty<ushort>(), isDedicatedClient: true);
            authority.ConfigureScopedLeases(required: true, revoked: new ushort[] { 10 });
            lc.ApplyAssignment(1, 3, 2, leaderChanged: false, authority, new ushort[] { 10 });

            assert(lc.GetMode(1000) == VesselAuthorityMode.HorizonIdle, "departed boat 1000 must transition to HorizonIdle");
            assert(obs.Transitions.Exists(t => t.BoatIndex == 1000 && t.From == VesselAuthorityMode.Staging && t.To == VesselAuthorityMode.HorizonIdle),
                "observer must receive Staging -> HorizonIdle");

            // 4. FarBoat stream activates and goes stale: HorizonIdle -> HorizonRemote -> HorizonIdle
            lc.NotifyFarStreamActive(1000);
            assert(lc.GetMode(1000) == VesselAuthorityMode.HorizonRemote, "far stream must promote HorizonIdle -> HorizonRemote");
            lc.NotifyFarStreamIdle(1000);
            assert(lc.GetMode(1000) == VesselAuthorityMode.HorizonIdle, "stale far stream must return HorizonRemote -> HorizonIdle");

            // 5. Demotion as Member: ServerFencedBoats visible to non-leader
            obs.Transitions.Clear();
            authority.ApplyBubbleAssign(1, 4, leaderNetId: 3, localNetId: 2,
                simulatedBoats: Array.Empty<ushort>(), slavedBoats: new ushort[] { 10, 1000 }, isDedicatedClient: true);
            authority.SetServerFencedBoats(new ushort[] { 1000 });
            lc.ApplyAssignment(1, 4, 3, leaderChanged: true, authority, new ushort[] { 10, 1000 });
            assert(authority.IsServerBoatFenced(1000) && !authority.IsServerBoatFenced(10),
                "member must observe server fence independently per boat");
            assert(lc.GetMode(10) == VesselAuthorityMode.Slaved && lc.GetMode(1000) == VesselAuthorityMode.Slaved,
                "member boats must enter Slaved");
            authority.SetServerBoatFenced(1000, false);
            assert(!authority.IsServerBoatFenced(1000), "explicit fence clear must unblock boat 1000 on member");
        });

        test("DomainResyncRetry fires immediately, bounds retries, and resets on receipt", () =>
        {
            var retry = new DomainResyncRetry();
            assert(!retry.ShouldSendNow(1f), "unarmed retry must not send");
            retry.Arm();
            assert(retry.ShouldSendNow(0f), "first send must fire immediately");
            retry.ObserveSample(usable: false);
            assert(!retry.ShouldSendNow(0.25f), "must respect interval");
            assert(retry.ShouldSendNow(0.55f), "second send must fire after interval");
            for (int i = 0; i < 10; i++) retry.ShouldSendNow(1f);
            assert(retry.Attempts == DomainResyncRetry.DefaultMaxAttempts, "must cap at MaxAttempts");
            assert(!retry.ShouldSendNow(10f), "must stop after MaxAttempts");
            retry.ObserveSample(usable: false);
            assert(!retry.ShouldSendNow(10f), "clamped replies must not restart exhausted retries");
            retry.ObserveSample(usable: true);
            assert(!retry.IsArmed && retry.Attempts == 0, "MarkReceived must disarm and reset");
        });

        test("OceanSurfaceMath matches Crest GPU QueryDisplacements and Ocean.shader LOD-5 fade formulas", () =>
        {
            // Physics LOD 5 alpha: Scale=16, lodCount=6, viewerAlt=0 -> 0 at <=284m, 1 at >=461m
            assert(OceanSurfaceMath.ComputePhysicsLod5Alpha(250f, 16f, 6, 0f, false) == 0f, "physics alpha <= 284m must be 0");
            assert(OceanSurfaceMath.ComputePhysicsLod5Alpha(284f, 16f, 6, 0f, false) == 0f, "physics alpha at 284m must be 0");
            float midPhys = OceanSurfaceMath.ComputePhysicsLod5Alpha(362f, 16f, 6, 0f, false);
            assert(midPhys > 0.45f && midPhys < 0.55f, "physics alpha near 362m must be ~0.5 (got " + midPhys + ")");
            assert(OceanSurfaceMath.ComputePhysicsLod5Alpha(462f, 16f, 6, 0f, false) == 1f, "physics alpha >= 461m must be 1");
            // ScaleCouldDecrease quadratic viewerAltitudeLevelAlpha (at scale=32, 1000m is past full LOD-5 ramp 922.4m)
            float altQuad = OceanSurfaceMath.ComputePhysicsLod5Alpha(1000f, 32f, 6, 0.5f, scaleCouldDecrease: true);
            assert(Math.Abs(altQuad - 0.75f) < 1e-4f, "ScaleCouldDecrease must apply 1 - val^2 = 0.75 (got " + altQuad + ")");

            // Visual mesh linear LOD 5 alpha: lod4Scale = 256 -> 0 at <=268.8m, 0.5 at 384m, 1 at >=499.2m
            assert(OceanSurfaceMath.ComputeVisualLod5Alpha(268f, 256f, 0f, false) == 0f, "visual alpha <= 268.8m must be 0");
            float midVis = OceanSurfaceMath.ComputeVisualLod5Alpha(384f, 256f, 0f, false);
            assert(Math.Abs(midVis - 0.5f) < 1e-3f, "visual alpha at 384m must be 0.5 (got " + midVis + ")");
            assert(OceanSurfaceMath.ComputeVisualLod5Alpha(500f, 256f, 0f, false) == 1f, "visual alpha >= 499.2m must be 1");

            // Sailwind boat spatial lengths 18..31m all map to minLod = 4 on lod0TexelWidth = 0.125
            assert(OceanSurfaceMath.ComputeMinLodForSpatialLength(18f, 0.125f, 4f, 6) == 4, "junk small (18m) minLod == 4");
            assert(OceanSurfaceMath.ComputeMinLodForSpatialLength(30f, 0.125f, 4f, 6) == 4, "dhow small (30m) minLod == 4");
            assert(OceanSurfaceMath.ComputeMinLodForSpatialLength(31f, 0.125f, 4f, 6) == 4, "dhow medium (31m) minLod == 4");

            // Shallow-water attenuation (0.66 in Sailwind)
            assert(OceanSurfaceMath.ComputeShallowAttenuation(100f, 32f, 0.66f) == 1f, "deep water has no attenuation");
            assert(Math.Abs(OceanSurfaceMath.ComputeShallowAttenuation(0f, 32f, 0.66f) - 0.34f) < 1e-4f, "zero depth attenuates by 0.66");

            // Gerstner evaluation respects minWavelength cutoff and shallow attenuation
            var waves = new[]
            {
                new PrecomputedGerstnerWave { Kx = (float)(2 * Math.PI / 4.0), Kz = 0f, PhaseAtT = 0f, Amp = 2f, ChopAmp = 0f, Omega = 3f, Wavelength = 4f },
                new PrecomputedGerstnerWave { Kx = (float)(2 * Math.PI / 32.0), Kz = 0f, PhaseAtT = 0f, Amp = 1.5f, ChopAmp = 0.5f, Omega = 1.4f, Wavelength = 32f },
            };
            OceanSurfaceMath.EvaluateGerstner(waves, waves.Length, 0f, 0f, minWavelength: 8f,
                hasWaterDepth: false, waterDepth: 100f, attenuationInShallows: 0.66f,
                out _, out float dyDeep, out _, out _, out _, out _);
            assert(Math.Abs(dyDeep - 1.5f) < 0.05f, "short 4m wave must be filtered out, leaving ~1.5m from 32m wave (got " + dyDeep + ")");

            OceanSurfaceMath.EvaluateGerstner(waves, waves.Length, 0f, 0f, minWavelength: 8f,
                hasWaterDepth: true, waterDepth: 0f, attenuationInShallows: 0.66f,
                out _, out float dyShallow, out _, out _, out _, out _);
            assert(Math.Abs(dyShallow - 1.5f * 0.34f) < 0.05f, "shallow harbor must attenuate 32m wave to ~0.51m (got " + dyShallow + ")");
        });

        test("Crest query inverts chop four times before sampling", () =>
        {
            var wave = new PrecomputedGerstnerWave
            {
                Wavelength = (float)(2 * Math.PI), Kx = 1f, Amp = 1f, ChopAmp = 0.7f, Omega = 2f,
            };
            const float x = 0.5f;
            double u = x;
            for (int step = 0; step < 4; step++) u = x + 0.7 * Math.Sin(u);
            OceanSurfaceMath.EvaluateGerstner(new[] { wave }, 1, x, 0f, 0f, false, 0f, 0f,
                out _, out float y, out _, out _, out float vy, out _);
            assert(Math.Abs(y - Math.Cos(u)) < 1e-5 && Math.Abs(vy + 2 * Math.Sin(u)) < 1e-5,
                "displacement and velocity must use the fourth corrected position");
        });

        test("Crest attenuation uses the middle packed vector and restores only missing bands", () =>
        {
            var waves = new PrecomputedGerstnerWave[8];
            for (int i = 0; i < waves.Length; i++)
                waves[i] = new PrecomputedGerstnerWave { Wavelength = 8f + i, Amp = 1f };
            OceanSurfaceMath.FinishBatch(waves, 0, waves.Length);
            OceanSurfaceMath.EvaluateGerstner(waves, waves.Length, 0f, 0f, 0f, true, 3f, 0.66f,
                out _, out float y, out _, out _, out _, out _);
            assert(Math.Abs(y - 8f * 0.67f) < 1e-5, "all eight waves must use the fifth wavelength (12m)");

            var bands = new[]
            {
                new PrecomputedGerstnerWave { Wavelength = 12f, Amp = 2f },
                new PrecomputedGerstnerWave { Wavelength = 20f, Amp = 4f },
            };
            float blend = 0.5f;
            float longWeight = blend * OceanSurfaceMath.MissingLongWaveFraction(0.5f, true);
            OceanSurfaceMath.EvaluateGerstner(bands, 2, 0f, 0f, 8f, false, 0f, 0f,
                out _, out float missing, out _, out _, out _, out _, 16f, blend, longWeight);
            assert(Math.Abs(3.5f + missing - 6f) < 1e-5, "GPU remainder plus missing bands must recover full amplitude");
        });
    }
}
