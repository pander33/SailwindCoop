using UnityEngine;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    // The packet carries native velocity and its own presentation rate. Render using
    // wall-clock velocity; physical handoff samples native vectors directly.
    internal sealed class VesselPoseStream
    {
        private struct Motion
        {
            internal long Tick;
            internal Vector3 Physical;
            internal float Rate;
            internal bool Inferred;
        }

        private readonly NetTransform _pose = new NetTransform { SmoothUnderruns = true };
        private readonly SnapshotBuffer<Motion> _motion = new SnapshotBuffer<Motion>(s => s.Tick, NetTransform.HistoryCapacity);
        internal bool HasData => _pose.HasData;
        internal int SampleCount => _pose.SampleCount;
        private Vector3 _latestRealPos;
        private Quaternion _latestRotation;

        private static bool SameRate(float a, float b)
            => Mathf.Abs(a - b) <= 0.02f * Mathf.Max(1f, Mathf.Max(a, b));

        internal void Push(long tick, Vector3 position, Quaternion rotation, Vector3 nativeVelocity, float motionRate = 1f)
        {
            if (_motion.Count != 0 && tick < _motion[0].Tick) return;
            float rate = WorldClockRates.ValidMotionRate(motionRate) ? motionRate : 1f;
            if (_motion.Count == 0 || tick >= _motion[_motion.Count - 1].Tick)
            {
                _latestRealPos = position;
                _latestRotation = rotation;
            }
            // Each reordered/duplicate sample has its own basis; never guess one from EnvState.
            _pose.Push(tick, position, rotation, nativeVelocity * rate);
            _motion.Push(new Motion { Tick = tick, Physical = nativeVelocity, Rate = rate });
        }

        // Presentation may be frozen before the newest reliable stop reaches the render cursor.
        // Borrow its native velocity only if it still describes the current logical hull pose.
        // A late stop, a resumed sample or a different pose must keep the rendered physical basis.
        internal bool TryGetPausedPhysicsAtPose(double renderedTick, Vector3 realPos, Quaternion rotation, out Vector3 velocity)
        {
            velocity = Vector3.zero;
            if (_motion.Count == 0) return false;
            var latest = _motion[_motion.Count - 1];
            // Match BoatSync's ordinary idle-pose tolerance, in origin-stable coordinates.
            if (latest.Rate != 0f || !(latest.Tick >= renderedTick) || !BoatAuthority.Finite(latest.Physical) ||
                !((_latestRealPos - realPos).sqrMagnitude <= 0.03f * 0.03f) ||
                !(Quaternion.Angle(_latestRotation, rotation) <= 0.15f)) return false;
            velocity = latest.Physical;
            return true;
        }

        private static Motion Interpolate(Motion a, Motion b, double time, long tick)
        {
            float t = (float)((time - a.Tick) / ((double)b.Tick - a.Tick));
            return new Motion { Tick = tick, Physical = Vector3.Lerp(a.Physical, b.Physical, t),
                Rate = Mathf.Lerp(a.Rate, b.Rate, t), Inferred = true };
        }

        internal bool SampleAt(double tick, out Vector3 position, out Quaternion rotation,
            out Vector3 wireVelocity, out Vector3 physicalVelocity, out float rate)
        {
            // Prediction still uses the original wire speed, never the handoff speed.
            var found = _pose.SampleAt(tick, out position, out rotation, out wireVelocity);
            SamplePhysics(tick, out physicalVelocity, out rate);
            return found;
        }

        internal void SamplePhysics(double tick, out Vector3 velocity, out float rate)
        {
            if (_motion.Count == 0) { velocity = Vector3.zero; rate = 1f; return; }
            var next = _motion[_motion.Count - 1];
            if (tick < next.Tick)
                for (int i = _motion.Count - 2; i >= 0; i--)
                {
                    var previous = _motion[i];
                    if (tick >= previous.Tick) { next = Interpolate(previous, next, tick, 0); break; }
                    next = previous;
                }
            velocity = next.Physical; rate = next.Rate;
        }

        // A rendered angular velocity is a difference across TWO frames. When the source
        // changes rate between them, the wire has no transition instant. Do not inject a
        // guessed turn at handoff. This does not change the visual rotation or its velocity.
        internal float AngularHandoffScale(double from, double to, float renderedRate, float localRate)
        {
            if (_motion.Count < 2 || !(to > from) || from < _motion[0].Tick || !(renderedRate > 0f)) return 0f;
            bool matched = false;
            for (int i = _motion.Count - 1; i > 0; i--)
            {
                var a = _motion[i - 1]; var b = _motion[i];
                // Extrapolation also derives its rotation from the newest pair.
                bool tail = i == _motion.Count - 1 && to > b.Tick;
                if (!tail && b.Tick <= from) break;
                if (a.Tick >= to) continue;
                if (a.Inferred || b.Inferred || !SameRate(a.Rate, renderedRate) || !SameRate(b.Rate, renderedRate)) return 0f;
                matched = true;
            }
            return matched ? localRate / renderedRate : 0f;
        }

        internal void Clear() { _pose.Clear(); _motion.Clear(); }
    }
}
