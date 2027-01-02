using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal sealed class SupportPoseBuffer
    {
        private struct Sample
        {
            internal long Tick;
            internal CoordFrame Frame;
            internal ushort Boat;
            internal Vector3 Pos, Vel;
            internal Quaternion Rot;
        }
        private sealed class Segment
        {
            internal Sample First, Last;
            internal readonly NetTransform Net = new NetTransform { SmoothUnderruns = true };
            internal Transform Boat;
            internal bool Resolve()
            {
                if (First.Frame != CoordFrame.Boat) return true;
                var boat = BoatLocator.FindByIndex(First.Boat);
                if (boat == null) return false;
                if (Boat != boat)
                { Boat = boat; Net.ToWorldPos = boat.TransformPoint; Net.ToWorldRot = r => boat.rotation * r; Net.ToWorldOffset = boat.TransformVector; }
                return true;
            }
        }
        private readonly SupportHistory<Sample> _history = new SupportHistory<Sample>(s => s.Tick,
            (a, b) => a.Frame == b.Frame && (a.Frame != CoordFrame.Boat || a.Boat == b.Boat));
        private readonly List<Segment> _segments = new List<Segment>();
        internal const long RestAnchorGapMs = 250;
        internal const long RestAnchorStepMs = 67;
        internal bool HasData => _segments.Count > 0;
        internal float InterpDelayMs = 100f;
        internal void Apply(Transform target, double serverNow) => ApplyAt(target, serverNow - InterpDelayMs);
        internal long PlayedTick => _history.PlayedTick;
        internal bool Push(long tick, CoordFrame frame, ushort boat, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            if (_history.Count > 0 && tick < _history[_history.Count - 1].Tick && tick <= _history.PlayedTick)
                return false;
            int bumps = 0;
            while (bumps < 16)
            {
                bool conflict = false;
                for (int i = _history.Count - 1; i >= 0; i--)
                {
                    Sample candidate = _history[i];
                    if (candidate.Tick < tick) break;
                    if (candidate.Tick == tick && (candidate.Frame != frame || (frame == CoordFrame.Boat && candidate.Boat != boat)))
                    {
                        tick++;
                        bumps++;
                        conflict = true;
                        break;
                    }
                }
                if (!conflict) break;
            }
            var sample = new Sample { Tick = tick, Frame = frame, Boat = boat, Pos = pos, Rot = rot, Vel = vel };
            bool forward = _history.Count == 0 || tick >= _history[_history.Count - 1].Tick;
            if (forward && _segments.Count > 0)
            {
                Segment prevSeg = _segments[_segments.Count - 1];
                if (prevSeg.First.Frame == frame && (frame != CoordFrame.Boat || prevSeg.First.Boat == boat))
                {
                    long gap = tick - prevSeg.Last.Tick;
                    if (gap > RestAnchorGapMs && prevSeg.Last.Vel.sqrMagnitude < 1e-4f)
                    {
                        long anchorTick = tick - RestAnchorStepMs;
                        if (anchorTick > prevSeg.Last.Tick)
                        {
                            var anchor = prevSeg.Last;
                            anchor.Tick = anchorTick;
                            anchor.Vel = Vector3.zero;
                            if (_history.Push(anchor))
                            {
                                if (_history.Restarted)
                                {
                                    _segments.Clear();
                                    prevSeg = new Segment { First = anchor };
                                    _segments.Add(prevSeg);
                                }
                                prevSeg.Last = anchor;
                                prevSeg.Net.Push(anchorTick, anchor.Pos, anchor.Rot, Vector3.zero);
                            }
                        }
                    }
                }
            }
            if (!_history.Push(sample)) return false;
            if (_history.Restarted) _segments.Clear();
            if (forward)
            {
                Segment last = _segments.Count > 0 ? _segments[_segments.Count - 1] : null;
                if (last == null || last.First.Frame != frame || (frame == CoordFrame.Boat && last.First.Boat != boat))
                { last = new Segment { First = sample }; _segments.Add(last); }
                last.Last = sample; last.Net.Push(tick, pos, rot, vel);
            }
            else
            {
                for (int i = _segments.Count - 1; i >= 0; i--)
                {
                    var existing = _segments[i];
                    if (tick < existing.First.Tick) continue;
                    if (existing.First.Frame == frame && (frame != CoordFrame.Boat || existing.First.Boat == boat) && tick >= existing.Net.OldestTick)
                    { existing.Net.Push(tick, pos, rot, vel); if (tick > existing.Last.Tick) existing.Last = sample; return true; }
                    break;
                }
                // Rebuild only on reordering: a late B can split one existing A run in two.
                var old = _segments.ToArray();
                _segments.Clear();
                for (int start = 0; start < _history.Count;)
                {
                    int end = _history.EndOfRun(start);
                    var first = _history[start]; var last = _history[end];
                    Segment segment = null;
                    foreach (var previous in old)
                        if (previous.First.Tick == first.Tick && previous.Last.Tick == last.Tick &&
                            previous.First.Frame == first.Frame && previous.First.Boat == first.Boat &&
                            (tick < first.Tick || tick > last.Tick)) { segment = previous; break; }
                    if (segment == null)
                    {
                        segment = new Segment { First = first, Last = last };
                        for (int i = start; i <= end; i++)
                        { var s = _history[i]; segment.Net.Push(s.Tick, s.Pos, s.Rot, s.Vel); }
                    }
                    _segments.Add(segment); start = end + 1;
                }
            }
            return true;
        }
        internal void ApplyAt(Transform target, double tick, NetTransform carrier = null) =>
            ApplyAtCore(target, tick, carrier, prune: true);

        // A temporary clock is allowed to display, but not retire, a newer support frame.
        internal void PreviewAt(Transform target, double tick) => ApplyAtCore(target, tick, null, prune: false);

        private void ApplyAtCore(Transform target, double tick, NetTransform carrier, bool prune)
        {
            if (_segments.Count == 0) return;
            int index = 0;
            while (index + 1 < _segments.Count && _segments[index + 1].First.Tick <= tick) index++;
            var current = _segments[index];
            if (!current.Resolve()) return;
            var next = index + 1 < _segments.Count ? _segments[index + 1] : null;
            if (next == null || !next.Resolve() ||
                !current.Net.TryApplyTransition(target, next.Net, current.Last.Tick, next.First.Tick, tick, carrier))
                current.Net.ApplyAt(target, tick, carrier);
            if (!prune)
            {
                // Keep fallback memory bounded by the same 128-sample reorder history.
                int stale = 0;
                while (stale + 1 < _segments.Count && _segments[stale + 1].First.Tick <= _history[0].Tick) stale++;
                if (stale > 0) _segments.RemoveRange(0, stale);
                return;
            }
            if (index > 0) _segments.RemoveRange(0, index);
            _history.Prune((long)System.Math.Floor(tick));
        }
        internal void Clear() { _segments.Clear(); _history.Clear(); }
    }
}
