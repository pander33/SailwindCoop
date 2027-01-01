using System;

namespace SailwindCoop.Runtime
{
    internal enum AdminObservationMode : byte { Inactive, Free, Follow, Orbit }
    internal enum AdminObservationTargetKind : byte { None, Player, Vessel }

    internal readonly struct AdminObservationTarget
    {
        internal readonly AdminObservationTargetKind Kind;
        internal readonly Guid Id;
        internal readonly uint NetId, Generation;
        internal readonly ushort BoatIndex;
        private AdminObservationTarget(AdminObservationTargetKind kind, Guid id, uint netId, ushort boat, uint generation)
        { Kind = kind; Id = id; NetId = netId; BoatIndex = boat; Generation = generation; }
        internal static AdminObservationTarget Player(Guid id, uint netId) => new AdminObservationTarget(AdminObservationTargetKind.Player, id, netId, 0, 0);
        internal static AdminObservationTarget Vessel(Guid id, ushort boat, uint generation) => new AdminObservationTarget(AdminObservationTargetKind.Vessel, id, 0, boat, generation);
        internal bool IsValid => Id != Guid.Empty && (Kind == AdminObservationTargetKind.Player ? NetId > 1 :
            Kind == AdminObservationTargetKind.Vessel && BoatIndex != 0 && BoatIndex != ushort.MaxValue && Generation != 0);
        internal bool Matches(AdminObservationTarget other) => IsValid && other.IsValid && Kind == other.Kind && Id == other.Id &&
            NetId == other.NetId && BoatIndex == other.BoatIndex && Generation == other.Generation;
    }

    internal readonly struct AdminObservationScope
    {
        internal readonly Guid Run;
        internal readonly ulong Session, World;
        internal readonly long JoinTicket;
        internal readonly uint PoseEpoch, Bubble, BubbleEpoch;
        internal AdminObservationScope(Guid run, ulong session, ulong world, uint poseEpoch, uint bubble, uint bubbleEpoch, long joinTicket)
        { Run = run; Session = session; World = world; JoinTicket = joinTicket; PoseEpoch = poseEpoch; Bubble = bubble; BubbleEpoch = bubbleEpoch; }
        // Initial native SpawnGrant has pose epoch zero; it is a valid serial until relocation.
        // Scope.Matches still compares the exact epoch (including 0 -> 1) to revoke the camera.
        internal bool IsValid => Run != Guid.Empty && Session != 0 && World != 0 && JoinTicket > 0 && Bubble != 0 && BubbleEpoch != 0;
        internal bool Matches(AdminObservationScope other) => IsValid && other.IsValid && Run == other.Run && Session == other.Session &&
            World == other.World && JoinTicket == other.JoinTicket && PoseEpoch == other.PoseEpoch && Bubble == other.Bubble && BubbleEpoch == other.BubbleEpoch;
    }

    /// <summary>Local observer lease. Cannot outlive the exact playing connection, body pose epoch or assigned simulation bubble.</summary>
    internal sealed class AdminObservationState
    {
        internal AdminObservationMode Mode { get; private set; }
        internal AdminObservationTarget Target { get; private set; }
        internal AdminObservationScope Scope { get; private set; }
        internal bool IsActive => Mode != AdminObservationMode.Inactive;
        internal bool TryStart(AdminObservationMode mode, AdminObservationTarget target, AdminObservationScope scope, bool granted)
        {
            if (IsActive || !granted || !scope.IsValid || (mode != AdminObservationMode.Free && mode != AdminObservationMode.Follow && mode != AdminObservationMode.Orbit) ||
                (mode == AdminObservationMode.Free ? target.Kind != AdminObservationTargetKind.None : !target.IsValid)) return false;
            Mode = mode; Target = target; Scope = scope; return true;
        }
        internal bool RemainsValid(AdminObservationScope scope, bool granted, bool available) => IsActive && granted && available && Scope.Matches(scope);
        internal void Stop() { Mode = AdminObservationMode.Inactive; Target = default; Scope = default; }
    }

    /// <summary>Do not replay camera keys as game actions on the return edge.</summary>
    internal sealed class AdminObservationReleaseFence
    {
        internal bool Blocking { get; private set; }
        internal void Begin(bool sameGameplayContext, bool held) => Blocking = sameGameplayContext && held;
        internal void Tick(bool sameGameplayContext, bool held)
        { if (Blocking && (!sameGameplayContext || !held)) Blocking = false; }
        internal void Clear() => Blocking = false;
    }
    /// <summary>A read-only page can retry after the exact request's result is lost.</summary>
    internal sealed class AdminObservationReadFence
    {
        internal Guid Id { get; private set; }
        private double _deadline;
        internal void Begin(Guid id, double now) { Id=id;_deadline=now+12; }
        internal void Clear() { Id=Guid.Empty;_deadline=0; }
        internal bool Expire(double now)
        {
            if(Id==Guid.Empty||now<_deadline)return false;
            Clear();return true;
        }
    }
    internal static class AdminObservationBounds
    {
        internal const float Radius = 500f; // Camera-only. Never extends simulation or triggers remote streaming.
        internal const float FirstPersonRadius = 8f; // Do not inherit a detached native view from another camera mod.
        internal const float MinSpeedMultiplier = 1f;
        internal const float MaxSpeedMultiplier = 100f;
        internal const float SpeedMultiplierNotchesPerDecade = 10f; // 20 scroll notches cover 1x..100x smoothly
        internal static bool Finite(float v) => !float.IsNaN(v) && !float.IsInfinity(v);
        internal static float ClampSpeedMultiplier(float multiplier)
        {
            if (!Finite(multiplier) || multiplier <= MinSpeedMultiplier) return MinSpeedMultiplier;
            if (multiplier >= MaxSpeedMultiplier) return MaxSpeedMultiplier;
            return multiplier;
        }
        internal static float StepSpeedMultiplier(float current, float scrollDelta)
        {
            float baseMult = ClampSpeedMultiplier(current);
            if (!Finite(scrollDelta) || scrollDelta == 0f) return baseMult;
            double clampedScroll = Math.Max(-20.0, Math.Min(20.0, (double)scrollDelta));
            double next = baseMult * Math.Pow(10.0, clampedScroll / SpeedMultiplierNotchesPerDecade);
            if (scrollDelta < 0f && next <= MinSpeedMultiplier + 5e-4) return MinSpeedMultiplier;
            if (scrollDelta > 0f && next >= MaxSpeedMultiplier - 5e-3) return MaxSpeedMultiplier;
            return ClampSpeedMultiplier((float)next);
        }
        internal static float ComputeFreeMoveSpeed(float baseSpeed, float speedMultiplier, bool boost)
        {
            if (!Finite(baseSpeed) || baseSpeed <= 0f) return 0f;
            float speed = baseSpeed * ClampSpeedMultiplier(speedMultiplier) * (boost ? 2f : 1f);
            return Finite(speed) ? speed : 0f;
        }
        internal static string FormatSpeedMultiplier(float multiplier)
        {
            float m = ClampSpeedMultiplier(multiplier);
            return m < 10f
                ? m.ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + "x"
                : m.ToString("0", System.Globalization.CultureInfo.InvariantCulture) + "x";
        }
        internal static bool IsWithin(float ax, float ay, float az, float x, float y, float z, float radius)
        {
            if (!Finite(ax) || !Finite(ay) || !Finite(az) || !Finite(x) || !Finite(y) || !Finite(z) || !Finite(radius) || radius <= 0f) return false;
            double dx = (double)x - ax, dy = (double)y - ay, dz = (double)z - az;
            return dx * dx + dy * dy + dz * dz <= (double)radius * radius;
        }
        internal static bool TryClamp(float ax, float ay, float az, float x, float y, float z, float radius,
            out float ox, out float oy, out float oz)
        {
            ox = oy = oz = 0;
            if (!Finite(ax) || !Finite(ay) || !Finite(az) || !Finite(x) || !Finite(y) || !Finite(z) || !Finite(radius) || radius <= 0f) return false;
            double dx = (double)x-ax, dy = (double)y-ay, dz = (double)z-az;
            double dist = Math.Sqrt(dx*dx+dy*dy+dz*dz);
            double factor = dist > radius ? radius / dist : 1;
            ox = (float)(ax + dx*factor); oy = (float)(ay + dy*factor); oz = (float)(az + dz*factor);
            return Finite(ox) && Finite(oy) && Finite(oz);
        }
    }
}
