using System;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private readonly struct WinchQuat
    {
        public readonly double X, Y, Z, W;

        public WinchQuat(double x, double y, double z, double w)
        {
            X = x; Y = y; Z = z; W = w;
        }

        public static WinchQuat Identity => new WinchQuat(0.0, 0.0, 0.0, 1.0);

        public static WinchQuat AxisAngle(double ax, double ay, double az, double deg)
        {
            double len = Math.Sqrt(ax * ax + ay * ay + az * az);
            double half = deg * Math.PI / 360.0;
            double s = Math.Sin(half) / len;
            return new WinchQuat(ax * s, ay * s, az * s, Math.Cos(half));
        }

        public static WinchQuat Mul(WinchQuat a, WinchQuat b) => new WinchQuat(
            a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
            a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
            a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
            a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

        public static WinchQuat Normalize(WinchQuat q)
        {
            double inv = 1.0 / Math.Sqrt(q.X * q.X + q.Y * q.Y + q.Z * q.Z + q.W * q.W);
            return new WinchQuat(q.X * inv, q.Y * inv, q.Z * inv, q.W * inv);
        }

        public static WinchQuat Scale(WinchQuat q, double s) =>
            new WinchQuat(q.X * s, q.Y * s, q.Z * s, q.W * s);

        public static double AngleDeg(WinchQuat a, WinchQuat b)
        {
            a = Normalize(a);
            b = Normalize(b);
            double dot = Math.Abs(a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W);
            if (dot > 1.0) dot = 1.0;
            return 2.0 * Math.Acos(dot) * (180.0 / Math.PI);
        }

        public static void ForwardAxis(WinchQuat q, out double fx, out double fy, out double fz)
        {
            q = Normalize(q);
            fx = 2.0 * (q.X * q.Z + q.W * q.Y);
            fy = 2.0 * (q.Y * q.Z - q.W * q.X);
            fz = 1.0 - 2.0 * (q.X * q.X + q.Y * q.Y);
        }
    }

    private static void VerifyWinchPhaseAndPause()
    {
        VerifyNearlyVerticalWinchPhase();
        VerifyWinchPauseAndHoldGuards();
        VerifyWinchPauseAndPhaseWiring();
    }

    private static void VerifyNearlyVerticalWinchPhase()
    {
        var bases = new[]
        {
            WinchQuat.AxisAngle(1.0, 0.0, 0.0, -89.95),
            WinchQuat.AxisAngle(1.0, 0.0, 0.0, -90.0),
            WinchQuat.AxisAngle(1.0, 0.0, 0.0, 89.95),
            WinchQuat.AxisAngle(1.0, 0.0, 0.0, 90.05),
            WinchQuat.Mul(WinchQuat.AxisAngle(0.0, 1.0, 0.0, 37.0), WinchQuat.AxisAngle(1.0, 0.0, 0.0, 89.95)),
            WinchQuat.Identity,
            WinchQuat.AxisAngle(0.0, 1.0, 0.0, 180.0),
            WinchQuat.AxisAngle(0.0, 1.0, 0.0, 90.0),
            WinchQuat.AxisAngle(0.0, 1.0, 0.0, -90.0),
            WinchQuat.Mul(WinchQuat.AxisAngle(1.0, 0.0, 0.0, 45.0), WinchQuat.AxisAngle(0.0, 1.0, 0.0, 30.0)),
            WinchQuat.AxisAngle(-0.67, 0.52, 0.0, 58.0),
            WinchQuat.AxisAngle(-0.67, 0.52, 0.0, -58.0),
        };

        const float length = 0.37f;
        const float gear = 5f;
        const float dt = 0.02f;

        for (int b = 0; b < bases.Length; b++)
        {
            WinchQuat q0 = bases[b];
            WinchQuat.ForwardAxis(q0, out double fx0, out double fy0, out double fz0);

            // Simulate two peers whose initial Awake/clone poses differ in twist, sign and norm.
            WinchQuat restA = WinchQuat.Mul(q0, WinchQuat.AxisAngle(0.0, 0.0, 1.0, 12.5));
            WinchQuat restB = WinchQuat.Scale(WinchQuat.Mul(q0, WinchQuat.AxisAngle(0.0, 0.0, 1.0, -143.7)), -2.0);

            Assert(WinchCrank.TryCanonicalPhase((float)restA.X, (float)restA.Y, (float)restA.Z, (float)restA.W, out float phaseA),
                "TryCanonicalPhase rejected valid peer A rotation #" + b);
            Assert(WinchCrank.TryCanonicalPhase((float)restB.X, (float)restB.Y, (float)restB.Z, (float)restB.W, out float phaseB),
                "TryCanonicalPhase rejected valid peer B rotation #" + b);

            var crankA = new CrankState();
            var crankB = new CrankState();
            crankA.Bind(length, phaseA);
            crankB.Bind(length, phaseB);
            float poseA = 0f, poseB = 0f;

            for (int i = 0; i < 160; i++)
            {
                float beforeA = crankA.Angle, beforeB = crankB.Angle;
                Assert(crankA.Advance(length, false, crankA.Seen, dt, gear, out _) == CrankStep.Idle,
                    "idle alignment produced rope movement on peer A #" + b);
                Assert(crankB.Advance(length, false, crankB.Seen, dt, gear, out _) == CrankStep.Idle,
                    "idle alignment produced rope movement on peer B #" + b);
                bool alignedA = crankA.AlignIdle(phaseA, gear, dt, out poseA);
                bool alignedB = crankB.AlignIdle(phaseB, gear, dt, out poseB);
                if (i < 17) Assert(!alignedA && !alignedB, "idle alignment started before settle delay #" + b);
                Assert(Math.Abs(poseA - beforeA) <= 3.601f && Math.Abs(poseB - beforeB) <= 3.601f,
                    "idle phase snapped #" + b);
                crankA.Seen = WinchCrank.Fold(phaseA + poseA);
                crankB.Seen = WinchCrank.Fold(phaseB + poseB);
            }

            WinchQuat finalA = WinchQuat.Mul(restA, WinchQuat.AxisAngle(0.0, 0.0, 1.0, poseA));
            WinchQuat finalB = WinchQuat.Mul(WinchQuat.Normalize(restB), WinchQuat.AxisAngle(0.0, 0.0, 1.0, poseB));
            double diff = WinchQuat.AngleDeg(finalA, finalB);
            Assert(diff <= 0.15, "peers with different initial angles diverged on basis #" + b + ": " + diff);

            WinchQuat.ForwardAxis(finalA, out double fxA, out double fyA, out double fzA);
            WinchQuat.ForwardAxis(finalB, out double fxB, out double fyB, out double fzB);
            double axisErrA = Math.Sqrt((fxA - fx0) * (fxA - fx0) + (fyA - fy0) * (fyA - fy0) + (fzA - fz0) * (fzA - fz0));
            double axisErrB = Math.Sqrt((fxB - fx0) * (fxB - fx0) + (fyB - fy0) * (fyB - fy0) + (fzB - fz0) * (fzB - fz0));
            Assert(axisErrA < 1e-4 && axisErrB < 1e-4, "spindle axis drifted on basis #" + b);

            // Once settled, no further writes or oscillation occur.
            Assert(crankA.Advance(length, false, crankA.Seen, dt, gear, out _) == CrankStep.Idle &&
                   !crankA.AlignIdle(phaseA, gear, dt, out _), "settled peer A kept writing #" + b);
            Assert(crankB.Advance(length, false, crankB.Seen, dt, gear, out _) == CrankStep.Idle &&
                   !crankB.AlignIdle(phaseB, gear, dt, out _), "settled peer B kept writing #" + b);
        }

        // Held hand tracking on a nearly vertical winch follows full turns across +-180 without Euler gimbal lock.
        WinchQuat vertical = WinchQuat.AxisAngle(1.0, 0.0, 0.0, 89.95);
        Assert(WinchCrank.TryCanonicalPhase((float)vertical.X, (float)vertical.Y, (float)vertical.Z, (float)vertical.W, out float vPhase0),
            "vertical phase failed");
        var hand = new CrankState();
        hand.Bind(0.5f, vPhase0);
        double turnedDeg = 0.0;
        foreach (double delta in new[] { 85.0, 85.0, 40.0 })
        {
            turnedDeg += delta;
            WinchQuat qTurned = WinchQuat.Mul(vertical, WinchQuat.AxisAngle(0.0, 0.0, 1.0, turnedDeg));
            Assert(WinchCrank.TryCanonicalPhase((float)qTurned.X, (float)qTurned.Y, (float)qTurned.Z, (float)qTurned.W, out float seen),
                "vertical held phase failed");
            Assert(hand.Advance(0.5f, true, seen, dt, gear, out _) == CrankStep.Followed,
                "held vertical crank was driven");
            hand.Seen = seen;
        }
        Assert(Math.Abs(hand.Angle - 210f) < 0.1f, "vertical held crank lost turn across fold: " + hand.Angle);
        Assert(hand.Advance(0.49f, false, hand.Seen, dt, gear, out float afterRelease) == CrankStep.Moved &&
               afterRelease > 210f && afterRelease < 228f,
            "releasing vertical crank did not continue smoothly from hand: " + afterRelease);

        // Negative: invalid quaternions must be rejected; distinct lengths on a vertical winch must not collapse.
        Assert(!WinchCrank.TryCanonicalPhase(0f, 0f, 0f, 0f, out _), "zero quaternion accepted");
        Assert(!WinchCrank.TryCanonicalPhase(float.NaN, 0f, 0f, 1f, out _), "NaN quaternion accepted");
        Assert(!WinchCrank.TryCanonicalPhase(0f, 0f, float.PositiveInfinity, 1f, out _), "Inf quaternion accepted");

        var lenA = new CrankState();
        var lenB = new CrankState();
        lenA.Bind(0.20f, vPhase0);
        lenB.Bind(0.26f, vPhase0);
        float pA = 0f, pB = 0f;
        for (int i = 0; i < 160; i++)
        {
            lenA.Advance(0.20f, false, lenA.Seen, dt, gear, out _);
            lenA.AlignIdle(vPhase0, gear, dt, out pA);
            lenA.Seen = WinchCrank.Fold(vPhase0 + pA);
            lenB.Advance(0.26f, false, lenB.Seen, dt, gear, out _);
            lenB.AlignIdle(vPhase0, gear, dt, out pB);
            lenB.Seen = WinchCrank.Fold(vPhase0 + pB);
        }
        double distinctAngle = WinchQuat.AngleDeg(
            WinchQuat.Mul(vertical, WinchQuat.AxisAngle(0.0, 0.0, 1.0, pA)),
            WinchQuat.Mul(vertical, WinchQuat.AxisAngle(0.0, 0.0, 1.0, pB)));
        Assert(distinctAngle > 100.0 && distinctAngle < 116.0,
            "distinct rope lengths collapsed on a vertical winch: " + distinctAngle);

        // Negative: non-finite phase/dt/gear must never move an idle crank.
        float beforeInvalid = lenA.Angle;
        Assert(!lenA.AlignIdle(float.NaN, gear, dt, out _) &&
               !lenA.AlignIdle(float.PositiveInfinity, gear, dt, out _) &&
               !lenA.AlignIdle(vPhase0, 0f, dt, out _) &&
               !lenA.AlignIdle(vPhase0, float.PositiveInfinity, dt, out _) &&
               !lenA.AlignIdle(vPhase0, gear, float.PositiveInfinity, out _) &&
               lenA.Angle == beforeInvalid,
            "invalid AlignIdle arguments moved the crank");
    }

    private static void VerifyWinchPauseAndHoldGuards()
    {
        const float dt = 0.02f;
        const float gear = 5f;
        const float length = 0.25f;
        // Turn(0.25, 5) = -450 deg = -90 deg mod 360; phase = 30 deg leaves a 120 deg gap.
        const float phase = 30f;

        // Negative: Pause.Settling supplies positive SendDt (unscaledDeltaTime), yet AlignIdle must
        // neither rotate the handle nor accumulate idle time across the pause.
        var settling = new CrankState();
        settling.Bind(length, phase);
        for (int i = 0; i < 100; i++)
        {
            Assert(settling.Advance(length, false, settling.Seen, dt, gear, out float aPose, paused: true) == CrankStep.Idle,
                "paused Advance moved the handle");
            Assert(!settling.AlignIdle(phase, gear, dt, out float iPose, paused: true),
                "AlignIdle rotated during Pause.Settling");
            Assert(aPose == 0f && iPose == 0f && settling.Angle == 0f,
                "pause mutated crank angle");
        }
        // Immediately after unpausing, the full 0.35 s settle delay must still be observed.
        for (int i = 0; i < 17; i++)
        {
            Assert(settling.Advance(length, false, settling.Seen, dt, gear, out _, paused: false) == CrankStep.Idle,
                "unpaused first frames moved rope");
            Assert(!settling.AlignIdle(phase, gear, dt, out _, paused: false) && settling.Angle == 0f,
                "idle time accumulated during pause and fired early on unpause frame " + i);
        }
        // Positive: after unpaused settle completes, alignment proceeds smoothly and converges.
        float settledPose = 0f;
        for (int i = 0; i < 120; i++)
        {
            settling.Advance(length, false, settling.Seen, dt, gear, out _, paused: false);
            settling.AlignIdle(phase, gear, dt, out settledPose, paused: false);
            settling.Seen = WinchCrank.Fold(phase + settledPose);
        }
        Assert(Math.Abs(WinchCrank.Delta(settling.Seen, WinchCrank.Turn(length, gear))) <= 0.051f,
            "crank failed to converge after pause ended");

        // Negative: entering pause mid-alignment freezes the handle and clears idle credit.
        var midPause = new CrankState();
        midPause.Bind(length, phase);
        for (int i = 0; i < 22; i++)
        {
            midPause.Advance(length, false, midPause.Seen, dt, gear, out _, paused: false);
            midPause.AlignIdle(phase, gear, dt, out float p, paused: false);
            midPause.Seen = WinchCrank.Fold(phase + p);
        }
        float frozenAngle = midPause.Angle;
        Assert(Math.Abs(frozenAngle) > 1f, "mid-alignment setup never started turning");
        for (int i = 0; i < 50; i++)
        {
            Assert(midPause.Advance(length, false, midPause.Seen, dt, gear, out _, paused: true) == CrankStep.Idle &&
                   !midPause.AlignIdle(phase, gear, dt, out _, paused: true) &&
                   midPause.Angle == frozenAngle,
                "mid-alignment crank moved during pause");
        }
        for (int i = 0; i < 17; i++)
        {
            midPause.Advance(length, false, midPause.Seen, dt, gear, out _, paused: false);
            Assert(!midPause.AlignIdle(phase, gear, dt, out _, paused: false) && midPause.Angle == frozenAngle,
                "pre-pause idle credit survived across pause on frame " + i);
        }

        // A hand can still turn the handle while the world is paused (the VR grip ignores
        // timeScale). The turn must stay in Angle even if the hand lets go before unpausing,
        // otherwise the next rope step snaps the handle back by the lost amount.
        var turned = new CrankState();
        turned.Bind(length, phase);
        turned.Advance(length, false, phase, dt, gear, out _);
        Assert(turned.Advance(length, true, phase + 40f, dt, gear, out _, paused: true) == CrankStep.Followed &&
               Math.Abs(turned.Angle - 40f) < 1e-3f, "a turn made during the pause was lost");
        turned.Seen = phase + 40f;
        Assert(turned.Advance(length, false, turned.Seen, dt, gear, out _, paused: true) == CrankStep.Idle &&
               !turned.AlignIdle(phase, gear, dt, out _, paused: true), "a released handle moved during the pause");
        Assert(turned.Advance(length - 0.001f, false, turned.Seen, dt, gear, out float resumed) == CrankStep.Moved &&
               Math.Abs(resumed - 40f) < 2f, "the handle snapped back after the pause: " + resumed);

        // Negative: held winch / carried anchor must neither rotate nor accumulate idle time.
        var carried = new CrankState();
        carried.Bind(0.20f, phase);
        float droppedLen = 0.20f;
        for (int i = 0; i < 100; i++)
        {
            droppedLen = 0.20f + 0.004f * i;
            Assert(carried.Advance(droppedLen, true, phase, dt, gear, out _) == CrankStep.Followed,
                "carried anchor rope did not follow as held");
            Assert(!carried.AlignIdle(phase, gear, dt, out _) && carried.Angle == 0f,
                "AlignIdle rotated a held or anchor-carried winch");
            carried.Seen = phase;
        }
        for (int i = 0; i < 17; i++)
        {
            Assert(carried.Advance(droppedLen, false, carried.Seen, dt, gear, out _) == CrankStep.Idle,
                "post-carry idle frame moved rope");
            Assert(!carried.AlignIdle(phase, gear, dt, out _) && carried.Angle == 0f,
                "idle time accumulated while held/carrying anchor on frame " + i);
        }
        // Positive: after release and settle delay, the anchor winch reconciles smoothly.
        for (int i = 0; i < 120; i++)
        {
            carried.Advance(droppedLen, false, carried.Seen, dt, gear, out _);
            carried.AlignIdle(phase, gear, dt, out float p);
            carried.Seen = WinchCrank.Fold(phase + p);
        }
        Assert(Math.Abs(WinchCrank.Delta(carried.Seen, WinchCrank.Turn(droppedLen, gear))) <= 0.051f,
            "anchor winch failed to converge after release");
    }

    private static void VerifyWinchPauseAndPhaseWiring()
    {
        using (var plugin = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
        {
            var controls = plugin.MainModule.Types.Single(t => t.Name == "ControlsSync");
            var drive = controls.Methods.Single(m => m.Name == "DriveCranks");
            var reset = controls.Methods.Single(m => m.Name == "ResetCranks");
            bool Calls(MethodDefinition m, string name) =>
                m.Body.Instructions.Any(i => i.Operand is MethodReference r && r.Name == name);

            Assert(Calls(drive, "TryCanonicalPhase") && Calls(reset, "TryCanonicalPhase"),
                "winch phase must be derived from canonical local-axis quaternion phase");
            Assert(Calls(drive, "get_timeScale") && Calls(drive, "get_WorldGameplayPaused") && Calls(drive, "get_Active"),
                "DriveCranks must guard idle alignment and cranking against pause and Pause.Settling");
            Assert(Calls(drive, "SetWinchAngle") && Calls(drive, "AlignIdle") && Calls(drive, "AnchorCarried"),
                "DriveCranks lost lastAngle, AlignIdle or anchor-carry guard");
            Assert(!controls.Fields.Any(f => f.Name == "InitialAngles") &&
                   !drive.Body.Instructions.Any(i => i.Operand is FieldReference f && f.Name == "initialAngles"),
                "DriveCranks must not depend on Awake initialAngles");
            Assert(!drive.Body.Instructions.Any(i => i.OpCode.Code == Code.Stfld &&
                   i.Operand is FieldReference f && (f.Name == "currentLength" || f.Name == "changed")),
                "DriveCranks must never write rope length or changed");
        }
    }
}
