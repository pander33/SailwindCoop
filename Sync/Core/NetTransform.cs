using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Buffers remote transform samples for interpolation and extrapolation.
    ///
    /// Snapshots arrive over Unreliable with a host tick; we don't apply them raw
    /// (that would jitter with every late/lost/jittered packet). Instead we buffer
    /// them and render the remote object at <c>(now - interpDelay)</c>, interpolating
    /// between the two snapshots that bracket that time. If we've run past the newest
    /// snapshot (packet loss), we extrapolate briefly from the last known velocity.
    ///
    /// Snapshots are stored in REAL (origin-stable) space; conversion to local space
    /// happens at apply time every frame, because the floating origin keeps drifting.
    /// </summary>
    public sealed class NetTransform
    {
        private struct Snap
        {
            public long Tick;        // host tick (ms)
            public Vector3 RealPos;  // origin-stable position
            public Quaternion Rot;
            public Vector3 RealVel;  // real-space velocity for extrapolation (may be zero)
        }

        internal const int HistoryCapacity = 32;
        private readonly SnapshotBuffer<Snap> _buf = new SnapshotBuffer<Snap>(s => s.Tick, HistoryCapacity);
        private const float MaxExtrapolateMs = 250f;
        private const float MaxAngularExtrapolateMs = 100f;
        private const float RecoveryMs = 80f;
        private const float MaxStalledPositionError = 2.5f; // metres relative to the same support
        private const float StalledRecoveryMsPerMetre = 120f;
        private double _lastRenderTick, _recoveryTick;
        private bool _wasExtrapolating, _recovering;
        private Snap _lastPredictionStart, _lastPredictionEnd;
        private Vector3 _recoveryPosition;
        private Quaternion _recoveryRotation;
        private float _positionRecoveryMs;
        private long _stalledSourceTick;
        private Vector3 _stalledAnchor;
        private Vector3 _displayedPosition;
        internal bool SmoothUnderruns;
        internal bool RecoverStalledPosition;

        /// <summary>Interpolation delay in ms (config). Larger = smoother but more lag.</summary>
        public float InterpDelayMs = 100f;

        public bool HasData => _buf.Count > 0;

        /// <summary>Buffered snapshot count. A consumer that must not act on a single (possibly
        /// stale/first) sample can wait for two before trusting the stream.</summary>
        public int SampleCount => _buf.Count;
        internal long OldestTick => _buf.Count == 0 ? long.MaxValue : _buf[0].Tick;

        /// <summary>
        /// Converts a buffered position/rotation into world space at apply time. Swappable
        /// so a remote can be expressed in real (origin-stable) space OR boat-local space —
        /// the latter places same-ship players correctly regardless of floating origin.
        /// Defaults to real-space (FloatingOriginManager) conversion.
        /// </summary>
        internal static readonly System.Func<Quaternion, Quaternion> IdentityRot = q => q;
        public System.Func<Vector3, Vector3> ToWorldPos = CoordSpace.RealToLocal;
        public System.Func<Quaternion, Quaternion> ToWorldRot = IdentityRot;
        internal System.Func<Vector3, Vector3> ToWorldOffset;

        /// <summary>Feed a snapshot (real space). Out-of-order packets are inserted in order.</summary>
        public void Push(long tick, Vector3 realPos, Quaternion rot, Vector3 realVel = default)
        {
            var s = new Snap { Tick = tick, RealPos = realPos, Rot = rot, RealVel = realVel };

            _buf.Push(s);
        }

        internal bool TryPrepend(long tick, Vector3 pos, Quaternion rot, Vector3 vel)
            => _buf.TryPrepend(new Snap { Tick = tick, RealPos = pos, Rot = rot, RealVel = vel });

        /// <summary>
        /// Sample the buffer at host time <paramref name="serverTickNow"/> and write the
        /// resulting LOCAL-space pose into <paramref name="t"/>. No-op until data exists.
        /// </summary>
        public void Apply(Transform t, double serverTickNow)
            => ApplyAt(t, serverTickNow - InterpDelayMs);

        internal void ApplyAt(Transform t, double renderTick, NetTransform carrier = null)
        {
            if (t == null) return;
            Vector3 offset = Vector3.zero;
            bool shared = _buf.Count > 0 && carrier != null &&
                carrier.TryGetCarriedOffset(renderTick, _buf[_buf.Count - 1].Tick, out offset);
            if (!SampleAt(renderTick, out Vector3 pos, out Quaternion rot, out _, usePositionRecovery: !shared)) return;
            t.position = _displayedPosition = pos + offset;
            t.rotation = rot;
        }

        /// <summary>Direct local-space apply for objects already parented to their frame transform
        /// (e.g. boat-local items parented to the hull). Avoids world round-trips and dirtying unchanged transforms.</summary>
        internal bool ApplyLocalAt(Transform t, double renderTick, out bool settled)
        {
            settled = false;
            if (t == null || !SampleAt(renderTick, out Vector3 localPos, out Quaternion localRot, out _, convertToWorld: false))
                return false;
            if ((t.localPosition - localPos).sqrMagnitude > 1e-8f || Quaternion.Angle(t.localRotation, localRot) > 0.01f)
            {
                t.localPosition = localPos;
                t.localRotation = localRot;
            }
            settled = IsSettledAt(renderTick);
            return true;
        }

        internal bool IsSettledAt(double renderTick)
        {
            if (_buf.Count == 0 || _recovering) return false;
            var last = _buf[_buf.Count - 1];
            if (renderTick < last.Tick) return false;
            double gap = renderTick - last.Tick;
            float velSqr = last.RealVel.sqrMagnitude;
            if (velSqr > 0.0025f) return gap >= 1000.0;
            if (gap >= MaxExtrapolateMs) return true;
            if (velSqr > 1e-8f) return false;
            if (SmoothUnderruns && _buf.Count >= 2)
            {
                var prev = _buf[_buf.Count - 2];
                long span = last.Tick - prev.Tick;
                if (span > 0 && span <= MaxExtrapolateMs && Quaternion.Angle(prev.Rot, last.Rot) > 0.01f)
                    return false;
            }
            return true;
        }

        /// <summary>Bridge nearby samples in different supports after converting each to local world space.</summary>
        internal bool TryApplyTransition(Transform target, NetTransform next, long fromTick, long toTick, double renderTick,
                                         NetTransform carrier = null)
        {
            if (renderTick <= fromTick || renderTick >= toTick || toTick - fromTick > 200 ||
                !SampleAt(fromTick, out var fromPos, out var fromRot, out _, trackRecovery: false) ||
                !next.SampleAt(toTick, out var toPos, out var toRot, out _, trackRecovery: false) ||
                (toPos - fromPos).sqrMagnitude > 4f) return false;
            float blend = (float)((renderTick - fromTick) / (toTick - fromTick));
            Vector3 pos = Vector3.Lerp(fromPos, toPos, blend);
            if (RecoverStalledPosition)
            {
                // Advance the current support at the actual render tick. Endpoint reads above
                // must not rewind either buffer's state of the recovery.
                SampleAt(renderTick, out _, out _, out _);
                pos += StalledWorldOffset(renderTick);
            }
            else if (carrier != null && carrier.TryGetCarriedOffset(renderTick, toTick, out var offset))
                pos += offset;
            _displayedPosition = pos;
            target.SetPositionAndRotation(pos, Quaternion.Slerp(fromRot, toRot, blend));
            return true;
        }

        internal void ContinueStalledRecovery(NetTransform previous, Transform support, double tick)
        {
            if (!previous.HasStalledRecovery(tick) ||
                !previous.SampleAt(tick, out var before, out _, out _, trackRecovery: false) ||
                !SampleAt(tick, out var after, out _, out _, trackRecovery: false) ||
                (after - before).sqrMagnitude > MaxStalledPositionError * MaxStalledPositionError) return;

            Vector3 worldOffset = previous.WorldOffset(previous._recoveryPosition);
            Vector3 worldAnchor = previous.ToWorldPos(previous._stalledAnchor);
            _recoveryPosition = support != null ? support.InverseTransformVector(worldOffset) : worldOffset;
            _stalledAnchor = support != null ? support.InverseTransformPoint(worldAnchor) : CoordSpace.LocalToReal(worldAnchor);
            _stalledSourceTick = previous._stalledSourceTick;
            _recoveryTick = previous._recoveryTick;
            _positionRecoveryMs = previous._positionRecoveryMs;
            _recoveryRotation = Quaternion.identity;
            _recovering = true;
        }

        /// <summary>
        /// The pose <see cref="Apply"/> would write, for a caller that places something else from it
        /// (a boat's body from its hull's pose). <paramref name="realVel"/> is the sampled velocity;
        /// the origin only translates, so it is the same in local space. False until data exists.
        /// </summary>
        public bool Sample(double serverTickNow, out Vector3 pos, out Quaternion rot, out Vector3 realVel)
            => SampleAt(serverTickNow - InterpDelayMs, out pos, out rot, out realVel);

        internal bool SampleAt(double renderTick, out Vector3 pos, out Quaternion rot, out Vector3 realVel,
                               bool trackRecovery = true, bool usePositionRecovery = true, bool convertToWorld = true)
        {
            pos = Vector3.zero; rot = Quaternion.identity; realVel = Vector3.zero;
            if (_buf.Count == 0) return false;

            // Before the oldest sample: snap to oldest.
            if (renderTick <= _buf[0].Tick)
            {
                ConvertSample(renderTick, _buf[0].RealPos, _buf[0].Rot, out pos, out rot, trackRecovery, usePositionRecovery, convertToWorld);
                realVel = _buf[0].RealVel;
                return true;
            }

            // After the newest sample: extrapolate from it (bounded).
            var last = _buf[_buf.Count - 1];
            if (renderTick >= last.Tick)
            {
                var previous = SmoothUnderruns && _buf.Count >= 2 ? _buf[_buf.Count - 2] : last;
                Predict(previous, last, renderTick, out var predictedPosition, out var predictedRotation);
                ConvertSample(renderTick, predictedPosition, predictedRotation, out pos, out rot, trackRecovery, usePositionRecovery, convertToWorld);
                realVel = last.RealVel;
                return true;
            }

            // Find bracketing pair and lerp.
            for (int i = 0; i < _buf.Count - 1; i++)
            {
                var a = _buf[i];
                var b = _buf[i + 1];
                if (renderTick >= a.Tick && renderTick <= b.Tick)
                {
                    double span = b.Tick - a.Tick;
                    float f = span > 0 ? (float)((renderTick - a.Tick) / span) : 0f;
                    ConvertSample(renderTick, Vector3.Lerp(a.RealPos, b.RealPos, f), Quaternion.Slerp(a.Rot, b.Rot, f),
                            out pos, out rot, trackRecovery, usePositionRecovery, convertToWorld);
                    realVel = Vector3.Lerp(a.RealVel, b.RealVel, f);
                    return true;
                }
            }
            return false;
        }

        private static void Predict(Snap previous, Snap last, double tick, out Vector3 position, out Quaternion rotation)
        {
            float gap = (float)(tick - last.Tick);
            position = last.RealPos + last.RealVel * (Mathf.Min(gap, MaxExtrapolateMs) / 1000f);
            rotation = last.Rot;
            long span = last.Tick - previous.Tick;
            if (gap <= 0f || gap >= MaxExtrapolateMs || span <= 0 || span > MaxExtrapolateMs) return;

            // A change-only stream may end here. Settle on the last authoritative rotation.
            float angularAhead = Mathf.Min(gap, MaxAngularExtrapolateMs) *
                (1f - Mathf.InverseLerp(MaxAngularExtrapolateMs, MaxExtrapolateMs, gap));
            float step = Quaternion.Angle(previous.Rot, last.Rot);
            float fraction = angularAhead / span;
            if (step > 0f) fraction = Mathf.Min(fraction, 25f / step);
            rotation = Quaternion.SlerpUnclamped(previous.Rot, last.Rot, 1f + fraction);
        }

        private bool HasStalledRecovery(double tick) =>
            _recovering && _positionRecoveryMs > RecoveryMs && tick >= _recoveryTick &&
            tick - _recoveryTick < _positionRecoveryMs;

        private Vector3 WorldOffset(Vector3 offset) => ToWorldOffset != null ? ToWorldOffset(offset) : offset;

        private Vector3 StalledWorldOffset(double tick) =>
            HasStalledRecovery(tick) ? WorldOffset(_recoveryPosition * RecoveryWeight(tick)) : Vector3.zero;

        private bool TryGetCarriedOffset(double tick, long newestTick, out Vector3 offset)
        {
            offset = Vector3.zero;
            if (!HasStalledRecovery(tick)) return false;
            // If the carried stream is still stalled, its own pose is already behind. Move
            // it with the carrier from the old anchor until the carried stream catches up.
            offset = newestTick <= _stalledSourceTick
                ? _displayedPosition - ToWorldPos(_stalledAnchor)
                : StalledWorldOffset(tick);
            return true;
        }

        private float RecoveryWeight(double tick)
        {
            float fraction = (float)((tick - _recoveryTick) / _positionRecoveryMs);
            if (_positionRecoveryMs > RecoveryMs) fraction = fraction * fraction * (3f - 2f * fraction);
            return 1f - fraction;
        }

        private void ApplyRecovery(double tick, ref Vector3 position, ref Quaternion rotation)
        {
            if (!_recovering) return;
            float elapsed = (float)(tick - _recoveryTick);
            if (elapsed < 0f || elapsed >= _positionRecoveryMs) return;

            position += _recoveryPosition * RecoveryWeight(tick);
            if (elapsed < RecoveryMs)
                rotation *= Quaternion.Slerp(Quaternion.identity, _recoveryRotation, 1f - elapsed / RecoveryMs);
        }

        private void ConvertSample(double tick, Vector3 storedPos, Quaternion storedRot, out Vector3 pos, out Quaternion rot,
                                   bool trackRecovery, bool usePositionRecovery, bool convertToWorld = true)
        {
            if (SmoothUnderruns && trackRecovery)
            {
                var newest = _buf[_buf.Count - 1];
                if (_recovering && (tick < _recoveryTick || tick - _recoveryTick >= _positionRecoveryMs))
                    _recovering = false;
                // Compare the two paths at the current render tick, including any previous correction.
                bool stalled = RecoverStalledPosition && tick - _lastPredictionEnd.Tick >= MaxExtrapolateMs;
                bool shortFrame = tick - _lastRenderTick <= RecoveryMs;
                if (_wasExtrapolating && newest.Tick > _lastPredictionEnd.Tick && tick >= _lastRenderTick &&
                    (shortFrame || stalled))
                {
                    Predict(_lastPredictionStart, _lastPredictionEnd, tick, out var oldPosition, out var oldRotation);
                    ApplyRecovery(tick, ref oldPosition, ref oldRotation);
                    _recoveryPosition = oldPosition - storedPos;
                    _recoveryRotation = Quaternion.Inverse(storedRot) * oldRotation;
                    float errorSquared = _recoveryPosition.sqrMagnitude;
                    bool canBlendRotation = shortFrame && Quaternion.Angle(Quaternion.identity, _recoveryRotation) <= 35f;
                    _positionRecoveryMs = RecoveryMs;
                    _recovering = errorSquared <= 1f && canBlendRotation;
                    // After walking prediction has stopped, ease back to the live pose. A large
                    // discontinuity still takes effect immediately (for example, a teleport).
                    if (stalled && errorSquared <= MaxStalledPositionError * MaxStalledPositionError)
                    {
                        _recovering = true;
                        _positionRecoveryMs += StalledRecoveryMsPerMetre * Mathf.Sqrt(errorSquared);
                        _stalledSourceTick = _lastPredictionEnd.Tick;
                        _stalledAnchor = oldPosition;
                        if (!canBlendRotation) _recoveryRotation = Quaternion.identity;
                    }
                    _recoveryTick = tick;
                }
                // The shared correction replaces the carried buffer's positional easing.
                // Drop that residual so it cannot reappear when the avatar finishes easing.
                if (!usePositionRecovery) _recoveryPosition = Vector3.zero;
                ApplyRecovery(tick, ref storedPos, ref storedRot);
                _wasExtrapolating = tick > newest.Tick;
                if (_wasExtrapolating)
                {
                    _lastPredictionEnd = newest;
                    _lastPredictionStart = _buf.Count >= 2 ? _buf[_buf.Count - 2] : newest;
                }
                _lastRenderTick = tick;
            }
            if (convertToWorld)
            {
                pos = ToWorldPos != null ? ToWorldPos(storedPos) : storedPos;
                rot = ToWorldRot != null ? ToWorldRot(storedRot) : storedRot;
            }
            else
            {
                pos = storedPos;
                rot = storedRot;
            }
        }

        public void Clear()
        {
            _buf.Clear();
            _wasExtrapolating = _recovering = false;
        }
    }
}
