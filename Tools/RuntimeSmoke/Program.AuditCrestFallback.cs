using System;
using SailwindCoop.Sync;
using SailwindCoop.Net;

internal static partial class Program
{
    private static void AuditRefitAdoption()
    {
        var gate = new ItemStateGate();
        gate.Begin(7);
        bool TryInstall(bool nativeSucceeded)
        {
            var staged = gate.StageRevision(2, 8, 7, 8);
            if (!staged.HasValue || !staged.Value.Ready(gate)) return false;
            if (!nativeSucceeded) return false;
            gate.Commit(staged.Value.State);
            return true;
        }

        Assert(!TryInstall(false) && !gate.HasState && gate.PendingRequest == 7,
            "failed refit consumed generation or acknowledged the request");
        Assert(TryInstall(true) && gate.Version == 2 && !gate.Pending && !TryInstall(true),
            "same-generation resend must install exactly once");
        var deferred = gate.StageRevision(3, 0, 0, 8);
        Assert(deferred.HasValue && !gate.StageRevision(2, 0, 0, 8, deferred).HasValue,
            "deferred result must not regress during editing");

        const ushort boat = 17;
        var generations = new BoatGenerationBook();
        generations.Set(boat, 2);
        Assert(!deferred.Value.IsSuperseded(generations, boat), "future result could not be installed");
        generations.Set(boat, 3);
        Assert(!deferred.Value.IsSuperseded(generations, boat), "equal generation must remain eligible");
        generations.Set(boat, 4);
        Assert(deferred.Value.IsSuperseded(generations, boat) && generations.Get(boat) == 4 && gate.Version == 2,
            "a manifest that advances during editing must invalidate the old staged refit without changing either gate");

        gate.Begin(9);
        Assert(!deferred.Value.Ready(gate) && !gate.StageRevision(4, 1, 0, 8, deferred).HasValue,
            "old deferred result bypassed a newer local request");
    }

    private static void AuditCrestFallback()
    {
        const float step = 1000f, wind = 19f;
        const float initX = 1200f, initZ = -540f, localX = 2200f, localZ = -2540f;
        float[] initial = { 0.1f, 1.1f, 3.5f, 4.1f, 5.3f, 6f };
        float[] lengths = { 23.7f, 19.42f, 54.123f, 8.3f, 71.9f, 44.6f };
        float[] angles = { 45f, 14f, 44f, 67f, 28f, 152f };
        float[] remote = new float[initial.Length];
        for (int sx = -3; sx <= 3; sx++)
        for (int sz = -3; sz <= 3; sz++)
        {
            float hostX = localX + step * sx, hostZ = localZ + step * sz;
            for (int i = 0; i < initial.Length; i++)
            {
                CrestPhaseMath.ComputeWaveVectorXZ(lengths[i], wind, angles[i], out float kx, out float kz);
                remote[i] = CrestPhaseMath.RepeatPositive(initial[i] - kx * (hostX - initX) -
                    kz * (hostZ - initZ), CrestPhaseMath.TwoPi);
            }
            CrestPhaseMath.FindOriginStepDeltaFromWindPhases(initial, remote, lengths, angles,
                wind, localX - initX, localZ - initZ, step, out float dx, out float dz);
            Assert(dx == hostX - localX && dz == hostZ - localZ,
                "Crest fallback differs from direct origin steps: " + sx + ", " + sz);
            for (int i = 0; i < initial.Length; i++)
            {
                float actual = CrestPhaseMath.ComputeOriginAdjustedTargetPhase(remote[i], lengths[i],
                    wind, angles[i], dx, dz);
                float expected = CrestPhaseMath.ComputeOriginAdjustedTargetPhase(initial[i], lengths[i],
                    wind, angles[i], initX - localX, initZ - localZ);
                Assert(Math.Abs(CrestPhaseMath.ShortestPhaseError(expected, actual)) < 0.005f,
                    "Crest recovered phase changed at component " + i);
            }
        }
    }
}
