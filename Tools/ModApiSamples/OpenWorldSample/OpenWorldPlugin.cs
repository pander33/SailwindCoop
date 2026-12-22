using System;
using System.Collections.Generic;
using BepInEx;
using SailwindCoop.ModBridge;
using UnityEngine;
using Bridge = SailwindCoop.ModBridge.CoopModBridge;
using Key = SailwindCoop.ModBridge.CoopModBridge.StateKey;

namespace OpenWorldSample
{
    [BepInPlugin(Id, "Open World Sample", "1.0.0")]
    [BepInDependency("com.sailwind.coop", BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class OpenWorldPlugin : BaseUnityPlugin
    {
        public const string Id = "examples.sailwind.openworld";
        private const ushort Timer = 1, Visits = 2, WorldDay = 3;
        private readonly Dictionary<uint, double> _remaining = new Dictionary<uint, double>();
        private readonly Dictionary<ushort, int> _visits = new Dictionary<ushort, int>();
        private int _day = -1;
        private Bridge _bridge;
        private IDisposable _place;

        private void Awake()
        {
            if (!Bridge.TryCreateSelfSynced(Id, "Open World Sample", "1.0.0", 1, Bridge.PolicyClientOptional, 0, 0, out _bridge))
            {
                Logger.LogInfo("Open-world scopes unavailable. No shared actions will run.");
                enabled = false; return;
            }
            Bridge.BindState(Id, Bridge.ScopeItem, Timer, k => BitConverter.GetBytes(_remaining[k.ItemId]),
                (k, bytes, elapsed) => {
                    if (bytes == null) { _remaining.Remove(k.ItemId); return; }
                    if (bytes.Length != 8) throw new FormatException("Invalid timer");
                    double atWrite = BitConverter.ToDouble(bytes, 0);
                    if (double.IsNaN(atWrite) || double.IsInfinity(atWrite) || atWrite < 0) throw new FormatException("Invalid duration");
                    _remaining[k.ItemId] = Math.Max(0, atWrite - elapsed);
                }, null, _remaining.Clear);
            Bridge.BindState(Id, Bridge.ScopeVessel, Visits, k => BitConverter.GetBytes(_visits[k.BoatIndex]),
                (k, bytes, elapsed) => {
                    if (bytes == null) _visits.Remove(k.BoatIndex);
                    else _visits[k.BoatIndex] = NonNegativeInt(bytes);
                }, null, _visits.Clear);
            Bridge.BindState(Id, Bridge.ScopeGlobal, WorldDay, k => BitConverter.GetBytes(_day),
                (k, bytes, elapsed) => _day = bytes == null ? -1 : NonNegativeInt(bytes), null, () => _day = -1);
            _bridge.SessionStarted += Started;
            _bridge.SessionEnded += Ended;
            _bridge.NetworkTick += TickWorld;
        }

        private static int NonNegativeInt(byte[] bytes)
        {
            if (bytes.Length != 4 || BitConverter.ToInt32(bytes, 0) < 0) throw new FormatException("Invalid counter");
            return BitConverter.ToInt32(bytes, 0);
        }

        private void Started(byte topology, uint netId, Guid playerId, bool leader, bool worldAuthority)
        {
            Bridge.SetWorldExecutorReady(Id, true); // An offer, not an assignment.
        }

        private void Ended(string reason)
        {
            ClosePlace();
            Bridge.SetWorldExecutorReady(Id, false);
        }

        private static bool CanMark(Key key, ushort id)
        {
            // Queue capture only if this exact key is admitted, fully applied and writable.
            // Capture runs later on the game thread, not inside MarkChanged.
            return Bridge.IsInSession && Bridge.GetWorldStatus(Id) != Bridge.WorldInactive &&
                Bridge.IsAuthorityFor(Id, key) && Bridge.MarkChanged(Id, key, id);
        }

        private void TickWorld(float dt)
        {
            int day; float localHour; bool paused;
            if (Bridge.GetGameCalendar(out day, out localHour, out paused) && !paused && day >= 0 &&
                day != _day && CanMark(Key.Global(), WorldDay)) _day = day;
        }

        // Call these from your own tool/interaction on the game thread. No held/visible item is taken or replaced.
        public bool StartItemTimer(uint itemId, double gameHours)
        {
            if (_bridge == null || double.IsNaN(gameHours) || double.IsInfinity(gameHours) || gameHours <= 0 ||
                !CanMark(Key.Item(itemId), Timer)) return false;
            _remaining[itemId] = gameHours; return true;
        }

        // This is the last observed remaining duration, not a local-time clock.
        public bool TryReadTimer(uint itemId, out double remaining) { return _remaining.TryGetValue(itemId, out remaining); }

        public bool VisitCurrentBoat()
        {
            if (_bridge == null) return false;
            Transform boat = _bridge.GetLocalBoat(); ushort index;
            if (boat == null || !_bridge.TryGetBoatIndex(boat, out index)) return false;
            int visits; _visits.TryGetValue(index, out visits);
            if (visits == int.MaxValue || !CanMark(Key.Vessel(index), Visits)) return false;
            _visits[index] = visits + 1; return true;
        }

        public bool TryReadBoatVisits(ushort index, out int visits) { return _visits.TryGetValue(index, out visits); }

        public bool ObservePlace(string stableSceneKey, Vector3 localPosition)
        {
            if (!Bridge.IsInSession) return false;
            IDisposable next = Bridge.AcquireScene(Id, stableSceneKey, localPosition);
            if (next == null) return false;
            ClosePlace(); _place = next; return true;
        }

        public void ClosePlace() { if (_place != null) { _place.Dispose(); _place = null; } }

        private void OnDestroy()
        {
            if (_bridge == null) return;
            _bridge.NetworkTick -= TickWorld;
            _bridge.SessionStarted -= Started;
            _bridge.SessionEnded -= Ended;
            Ended("unload");
            Bridge.UnbindState(Id, Bridge.ScopeItem, Timer);
            Bridge.UnbindState(Id, Bridge.ScopeVessel, Visits);
            Bridge.UnbindState(Id, Bridge.ScopeGlobal, WorldDay);
        }
    }
}
