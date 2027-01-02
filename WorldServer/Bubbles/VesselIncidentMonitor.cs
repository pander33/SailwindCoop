using System;
using System.Collections.Generic;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    internal sealed class VesselIncidentMonitor
    {
        private sealed class Tracker
        {
            internal Guid VesselId;
            internal bool Flooding, Critical, Submerged, Capsized;
            internal long? TiltSince;
        }

        internal sealed class RecentVesselAlert
        {
            internal ushort Boat;
            internal Row Data;
        }

        private readonly Dictionary<ushort, Tracker> _trackers = new Dictionary<ushort, Tracker>();
        private readonly RecentVesselAlert[] _ring = new RecentVesselAlert[50];
        private int _next, _count;
        private readonly Action<string> _log;

        private readonly Action<Row> _onAlert;

        internal VesselIncidentMonitor(Action<string> log, Action<Row> onAlert = null)
        {
            _log = log;
            _onAlert = onAlert;
        }

        internal static double Tilt(Quaternion rot)
        {
            double up = (WorldPortCatalog.NormalizeOrIdentity(rot) * Vector3.up).y;
            return Math.Acos(Math.Min(1, Math.Max(-1, up))) * 180 / Math.PI;
        }

        private static bool IsSubmerged(VesselRecord vessel) =>
            vessel.RealPos.y < -12f || (vessel.RealPos.y < -4f && vessel.WaterLevel >= .5f);

        internal void Observe(VesselRecord vessel, long nowMs, bool parked = false, string leader = "",
            int members = 0, Vector3 wind = default)
        {
            ushort index = vessel.BoatIndex;
            if (!_trackers.TryGetValue(index, out var state) || state.VesselId != vessel.VesselId)
                _trackers[index] = state = new Tracker { VesselId = vessel.VesselId };
            double tilt = Tilt(vessel.Rot);
            if (vessel.WaterLevel < .2f) state.Flooding = state.Critical = false;
            if (vessel.RealPos.y > -1.5f) state.Submerged = false;
            if (tilt < 35) state.Capsized = false;
            if (tilt <= 65) state.TiltSince = null;
            else if (!state.TiltSince.HasValue) state.TiltSince = nowMs;

            if (!state.Flooding && vessel.WaterLevel >= .5f) { state.Flooding = true; Alert("Flooding50"); }
            if (!state.Critical && vessel.WaterLevel >= .95f) { state.Critical = true; Alert("FloodingCritical"); }
            if (!state.Submerged && IsSubmerged(vessel)) { state.Submerged = true; Alert("Submerged"); }
            if (!state.Capsized && state.TiltSince.HasValue && nowMs - state.TiltSince.Value >= 2000)
            {
                state.Capsized = true;
                Alert("Capsized");
            }
            if (parked)
            {
                state.TiltSince = null;
                if (vessel.WaterLevel >= .5f || IsSubmerged(vessel)) Alert("ParkedFlooded");
            }

            void Alert(string kind)
            {
                Vector3 p = vessel.RealPos;
                string hull = WorldPortCatalog.DescribeHull(vessel.PrefabIndex);
                string safeLeader = (leader ?? "").Replace('\r', ' ').Replace('\n', ' ');
                var data = new Row
                {
                    ["event"] = kind, ["utcMs"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                    ["boatIndex"] = index, ["vesselId"] = vessel.VesselId.ToString("N"), ["hull"] = hull,
                    ["x"] = p.x, ["y"] = p.y, ["z"] = p.z, ["damage"] = vessel.HullDamage,
                    ["waterLevel"] = vessel.WaterLevel, ["tiltDeg"] = tilt, ["velY"] = vessel.LinearVel.y,
                    ["leader"] = leader, ["bubbleId"] = vessel.AssignedBubbleId, ["members"] = members,
                    ["windX"] = wind.x, ["windZ"] = wind.z
                };
                _ring[_next] = new RecentVesselAlert { Boat = index, Data = data };
                _next = (_next + 1) % _ring.Length;
                if (_count < _ring.Length) _count++;
                _onAlert?.Invoke(data);
                _log?.Invoke(FormattableString.Invariant(
                    $"[VesselAlert] boat=#{index} ({hull}) event={kind} pos=({p.x:F1},{p.y:F1},{p.z:F1}) dmg={vessel.HullDamage:F3} water={vessel.WaterLevel:F2} tilt={tilt:F1}° vy={vessel.LinearVel.y:F2} leader=\"{safeLeader}\" bubble=#{vessel.AssignedBubbleId} members={members} wind=({wind.x:F1},{wind.z:F1})"));
            }
        }

        internal List<object> Recent(ushort? boat = null)
        {
            var result = new List<object>(_count);
            for (int i = 1; i <= _count; i++)
            {
                var alert = _ring[(_next + _ring.Length - i) % _ring.Length];
                if (!boat.HasValue || boat.Value == alert.Boat) result.Add(alert.Data);
            }
            return result;
        }
    }

    public sealed partial class WorldServerHost
    {
        private VesselIncidentMonitor _incidents;
        internal VesselIncidentMonitor Incidents => _incidents ??= new VesselIncidentMonitor(EmitLog, RecordIncident);

        private void ObserveIncident(VesselRecord vessel, bool parked = false)
        {
            long now = CurrentLogicMs();
            Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId, out ActiveBubble bubble);
            _sessionsByNetId.TryGetValue(bubble?.LeaderNetId ?? 0, out var leader);
            Vector3 wind = Vector3.zero;
            if (_bubbleWaveStateByBubbleId.TryGetValue(vessel.AssignedBubbleId, out var wave) && wave.HasWind &&
                wave.ProducerNetId == bubble?.LeaderNetId && now - wave.LastWindLogicMs <= LiveWindTtlMs)
                wind = wave.LiveWind;
            Incidents.Observe(vessel, now, parked, leader?.PlayerName ?? "", bubble?.MemberNetIds.Count ?? 0, wind);
        }
    }
}
