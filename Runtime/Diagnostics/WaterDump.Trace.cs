using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Crest;
using HarmonyLib;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public static partial class WaterDump
    {
        private static Trace _trace;

        // Explicit acceptance-only opt-in via DevConsole. The ordinary report never starts GPU work.
        public static void StartTrace(ushort first, ushort second, float realX, float realZ)
        {
            if (first == second || !(Math.Abs(realX) < 1e7f && Math.Abs(realZ) < 1e7f))
                throw new ArgumentException("Expected two different boat indices and finite real coordinates");
            _trace = new Trace(first, second, new Vector3(realX, 0, realZ));
        }

        public static void StopTrace() => _trace = null;

        internal static void TickTrace(CoopBehaviour coop)
        {
            if (_trace == null) return;
            try { _trace.Tick(coop); }
            catch (Exception ex)
            {
                StopTrace();
                Plugin.Logger.LogWarning("[WaterDump] Trace disabled: " + ex);
            }
        }

        private sealed class Trace
        {
            // QueryBase reuses a registration for up to ten frames, and can skip readbacks.
            // Match both the registration frame AND the dispatch timestamp (previous Unity time).
            private readonly AccessTools.FieldRef<QueryBase, Dictionary<int, Vector3Int>> _segments =
                AccessTools.FieldRefAccess<QueryBase, Dictionary<int, Vector3Int>>("_resultSegments");
            private readonly AccessTools.FieldRef<QueryBase, float> _timestamp =
                AccessTools.FieldRefAccess<QueryBase, float>("_queryResultsTime");

            private struct Frame
            {
                internal long Ticket, Bucket;
                internal uint Peer, Bubble, Epoch, Leader;
                internal int Ocean, Id, Answer, Up;
                internal double S, Local, Rtt;
                internal float Timestamp, T, Rate, Mult, Target, LodA, LodB;
                internal Vector3 Origin, Weight, Angle;
                internal BoatSync.WaterMarker A, B;
                internal float WaterA, WaterB, Left, Center, Right;
                internal string Status;
            }

            private readonly Frame[] _history = new Frame[1200], _pending = new Frame[32];
            private readonly Vector3[] _points = new Vector3[5];
            private readonly float[] _heights = new float[5];
            private readonly ushort _first, _second;
            private readonly Vector3 _center;
            private long _bucket = -1;
            private QueryDisplacements _provider;

            internal Trace(ushort first, ushort second, Vector3 center)
            {
                _first = first;
                _second = second;
                _center = center;
            }

            internal void Tick(CoopBehaviour coop)
            {
                var clock = coop.SessionClock;
                var session = coop.Dedicated;
                var route = session.AuthorityInternal;
                var ocean = OceanRenderer.Instance;
                double local = clock.LocalTimeMs;
                var f = new Frame
                {
                    Local = local, S = local + clock.OffsetMs, Bucket = (long)(local / 100),
                    Id = Time.frameCount, Ticket = session.JoinTicket, Peer = session.AssignedNetId,
                    Bubble = route.ActiveBubbleId, Epoch = route.ActiveBubbleEpoch, Leader = route.LeaderNetId,
                    Rtt = clock.RttMs, Timestamp = Time.time - Time.deltaTime, Rate = Time.timeScale,
                    WaterA = float.NaN, WaterB = float.NaN, Left = float.NaN, Center = float.NaN, Right = float.NaN,
                    Origin = CoordSpace.Ready ? FloatingOriginManager.instance.outCurrentOffset : Vector3.zero,
                    Ocean = ocean != null ? ocean.GetInstanceID() : 0, T = ocean != null ? CrestWaterSync.ResolveWaveEvaluationTime(ocean) : float.NaN
                };
                var provider = ocean != null ? ocean.CollisionProvider as QueryDisplacements : null;
                if (!ReferenceEquals(provider, _provider))
                {
                    _provider = provider;
                    Array.Clear(_pending, 0, _pending.Length);
                }
                if (!clock.HasSample || !route.HasBubbleAssignment) f.Status = "clock";
                else if (!GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready) f.Status = "scene";
                else if (GameState.waitingForShift || CoordSpace.ShiftingThisFrame) f.Status = "shift";
                else if (coop.HostPause.Frozen || f.Rate <= 0f || SleepPhysics.Active) f.Status = "paused";
                else if (provider == null || !ocean.isActiveAndEnabled) f.Status = "provider";
                else if (!coop.CrestWater.ReadCycle(out f.Up, out f.Mult, out f.Target)) f.Status = "cycle";
                else
                {
                    var sets = coop.CrestWater.TryGetWaveSets();
                    if (sets == null || sets.Length != 3 || sets[0] == null || sets[1] == null || sets[2] == null)
                        f.Status = "layout";
                    else
                    {
                        for (int i = 0; i < 3; i++)
                        {
                            f.Weight[i] = sets[i]._weight;
                            f.Angle[i] = sets[i]._windDirectionAngle;
                        }
                        Queue(coop, ocean, provider, ref f);
                    }
                }
                if (f.Status != "pending") Array.Clear(_pending, 0, _pending.Length);
                Store(f);
            }

            private void Queue(CoopBehaviour coop, OceanRenderer ocean, QueryDisplacements provider, ref Frame f)
            {
                Transform local = coop.Players.LocalBoat;
                _points[0] = CoordSpace.RealToLocal(_center);
                _points[1] = _points[0] - Vector3.right * 20f;
                _points[2] = _points[0] + Vector3.right * 20f;
                _points[3] = coop.Boats.TryWaterMarker(_first, local, f.S, out f.A)
                    ? CoordSpace.RealToLocal(f.A.Real) : _points[0];
                _points[4] = coop.Boats.TryWaterMarker(_second, local, f.S, out f.B)
                    ? CoordSpace.RealToLocal(f.B.Real) : _points[0];
                f.LodA = OceanSurfaceEvaluator.ComputeVisualLod5Alpha(ocean, _points[3]);
                f.LodB = OceanSurfaceEvaluator.ComputeVisualLod5Alpha(ocean, _points[4]);
                int key = GetHashCode();
                int status = provider.Query(key, .2f, _points, _heights, null, null);
                f.Status = (status & 2) != 0 ? "capacity" : "pending";
                _pending[f.Id % _pending.Length] = f;
                if (!provider.RetrieveSucceeded(status)) return;
                var segments = _segments(provider);
                if (segments == null || !segments.TryGetValue(key, out var segment) || segment.z < 0) return;
                ref Frame request = ref _pending[segment.z % _pending.Length];
                if (request.Id != segment.z || request.Status != "pending") return;
                request.Answer = f.Id;
                if (request.Ocean != f.Ocean || request.Ticket != f.Ticket) request.Status = "scene";
                else if (request.Bubble != f.Bubble || request.Epoch != f.Epoch || request.Leader != f.Leader)
                    request.Status = "route";
                else if (request.Origin != f.Origin) request.Status = "shift";
                else if (request.Timestamp != _timestamp(provider) || segment.y - segment.x != 4)
                    request.Status = "ambiguous";
                else
                {
                    request.Status = "ok";
                    for (int i = 0; i < _heights.Length; i++)
                        if (!(Mathf.Abs(_heights[i]) < float.MaxValue)) request.Status = "invalid";
                    if (request.Status == "ok")
                    {
                        request.Center = _heights[0];
                        request.Left = _heights[1];
                        request.Right = _heights[2];
                        if (request.A.Boat == _first) request.WaterA = _heights[3];
                        if (request.B.Boat == _second) request.WaterB = _heights[4];
                    }
                }
                Store(request);
            }

            private void Store(Frame f)
            {
                if (f.Bucket > _bucket)
                {
                    _bucket = f.Bucket;
                    _history[f.Bucket % _history.Length] = f;
                    return;
                }
                ref Frame slot = ref _history[f.Bucket % _history.Length];
                if (slot.Bucket == f.Bucket && slot.Status != "ok" && f.Status != "pending") slot = f;
            }

            internal void Export(string path)
            {
                using var output = new StreamWriter(new FileStream(path, FileMode.CreateNew, FileAccess.Write), Encoding.UTF8);
                output.WriteLine("ticket,peer,bubble,epoch,leader,ocean,frame,answer,unityGpuTime,localMs,S,rtt,T,scale,originX,originZ,up,mult,target,w0,w1,w2,d0,d1,d2,gridX,gridZ,left,center,right,status,boat,R,latest,isLocal,x,z,y,offset,simWave,roll,vy,holdWater,lodFade,water");
                for (long b = Math.Max(0, _bucket - _history.Length + 1); b <= _bucket; b++)
                {
                    ref Frame f = ref _history[b % _history.Length];
                    if (f.Status == null || f.Bucket != b) continue;
                    string prefix = string.Format(CultureInfo.InvariantCulture,
                        "{0},{1},{2},{3},{4},{5},{6},{7},{8:R},{9:R},{10:R},{11:R},{12:R},{13:R},{14:R},{15:R},{16},{17:R},{18:R},{19:R},{20:R},{21:R},{22:R},{23:R},{24:R},{25:R},{26:R},{27:R},{28:R},{29:R},{30}",
                        f.Ticket, f.Peer, f.Bubble, f.Epoch, f.Leader, f.Ocean, f.Id, f.Answer, f.Timestamp,
                        f.Local, f.S, f.Rtt, f.T, f.Rate, f.Origin.x, f.Origin.z, f.Up, f.Mult, f.Target,
                        f.Weight.x, f.Weight.y, f.Weight.z, f.Angle.x, f.Angle.y, f.Angle.z,
                        _center.x, _center.z, f.Left, f.Center, f.Right, f.Status == "pending" ? "missing" : f.Status);
                    WriteMarker(output, prefix, _first, f.A, f.LodA, f.WaterA);
                    WriteMarker(output, prefix, _second, f.B, f.LodB, f.WaterB);
                }
            }

            private static void WriteMarker(StreamWriter output, string prefix, ushort boat, BoatSync.WaterMarker m,
                float lod, float water)
            {
                if (m.Boat != boat)
                {
                    output.WriteLine(prefix + "," + boat + ",NaN,NaN,False,NaN,NaN,NaN,NaN,NaN,NaN,NaN,NaN,NaN,NaN");
                    return;
                }
                output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                    "{0},{1},{2:R},{3:R},{4},{5:R},{6:R},{7:R},{8:R},{9:R},{10:R},{11:R},{12:R},{13:R},{14:R}",
                    prefix, boat, m.RenderTick, m.LatestTick, m.Local, m.Real.x, m.Real.z, m.Real.y,
                    m.Offset, m.SimWave, m.Roll, m.VelocityY, m.WaterLevel, lod, water));
            }
        }
    }
}
