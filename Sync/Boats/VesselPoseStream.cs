using UnityEngine;

namespace SailwindCoop.Sync
{
    // Hull poses/velocities for rendering are in metres per wall-clock second.
    // A promoted Rigidbody needs metres per simulated second instead. Keep a second
    // timeline only for vessels: no new packet fields or per-item/character buffers.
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

        private static bool SameRate(float a, float b)
            => Mathf.Abs(a - b) <= 0.02f * Mathf.Max(1f, Mathf.Max(a, b));

        internal void Push(long tick, Vector3 position, Quaternion rotation, Vector3 wireVelocity, float observedRate = 1f)
        {
            if (_motion.Count != 0 && tick < _motion[0].Tick) return;
            _pose.Push(tick, position, rotation, wireVelocity);

            float rate = observedRate > 0f && !float.IsInfinity(observedRate) ? observedRate : 1f;
            for (int i = _motion.Count - 1; i >= 0; i--)
            {
                var a = _motion[i];
                if (a.Tick == tick)
                {
                    if (a.Inferred) return; // still no reliable rate for the duplicate
                    rate = a.Rate;
                    break;
                }
                if (a.Tick < tick)
                {
                    if (i + 1 == _motion.Count) break; // forward delivery: use its observed basis
                    var b = _motion[i + 1];
                    if (a.Inferred || b.Inferred || !SameRate(a.Rate, b.Rate))
                    {
                        // This protocol does not stamp a rate on a late packet. Between different
                        // known rates we cannot safely divide it by either. Its wire pose is still
                        // rendered; retain the physical interpolation already supported by both ends.
                        _motion.Push(Interpolate(a, b, tick, tick));
                        return;
                    }
                    rate = a.Rate;
                    break;
                }
            }
            _motion.Push(new Motion { Tick = tick, Physical = wireVelocity / rate, Rate = rate });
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
