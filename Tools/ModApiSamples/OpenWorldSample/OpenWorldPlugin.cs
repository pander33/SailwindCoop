using System;
using System.Collections.Generic;
using BepInEx;
using BepInEx.Configuration;
using System.Globalization;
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
        private const double DemoDuration = 6;
        private BoundItemTimers _timers;
        private ConfigEntry<KeyboardShortcut> _startShortcut, _readShortcut;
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
            _timers = new BoundItemTimers(ReadWorldHours, item => CanMark(Key.Item(item), Timer));
            if (!Bridge.HasSharedGameHours || !_timers.Bind(Id, Timer))
            {
                _timers = null;
                Logger.LogWarning("Item timer binding unavailable. No timer actions will run.");
            }
            else
            {
                _startShortcut = Config.Bind("Controls", "StartHeldItemTimer",
                    new KeyboardShortcut(KeyCode.F7, KeyCode.LeftControl, KeyCode.LeftShift), "Start or reset a six-game-hour timer on your held item.");
                _readShortcut = Config.Bind("Controls", "ReadHeldItemTimer",
                    new KeyboardShortcut(KeyCode.F7, KeyCode.LeftControl), "Read the held item's timer without changing it.");
            }
            Bridge.BindState(Id, Bridge.ScopeVessel, Visits, k => { int n; return _visits.TryGetValue(k.BoatIndex, out n) ? BitConverter.GetBytes(n) : null; },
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
            if (_timers != null) _timers.Clear();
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
            double hours; int nativeDay; float localHour; bool paused;
            if (!Bridge.TryGetSharedGameHours(out hours) ||
                !Bridge.GetGameCalendar(out nativeDay, out localHour, out paused) || paused) return;
            int day = (int)Math.Floor(hours / 24.0);
            if (day != _day && CanMark(Key.Global(), WorldDay)) _day = day;
        }

        // The source bridge returns the same accepted world-clock cut as state binding headers.
        // Old runtimes, local solar time, FreeCam and unconfirmed sessions do not supply one.
        private static double ReadWorldHours()
        {
            double hours;
            return Bridge.TryGetSharedGameHours(out hours) ? hours : double.NaN;
        }

        // Game-thread author hooks; these never move the held item, spend money or change its native state.
        public bool StartItemTimer(uint itemId, double gameHours)
        {
            return _timers != null && _timers.TryStart(itemId, gameHours);
        }

        public bool TryReadTimer(uint itemId, out double remaining)
        {
            remaining = 0;
            return _timers != null && _timers.TryRead(itemId, out remaining);
        }

        private void Update()
        {
            if (_timers == null || !GameState.playing || GameState.currentlyLoading || !Bridge.IsInSession) return;
            bool start = _startShortcut.Value.IsDown();
            if ((!start && !_readShortcut.Value.IsDown()) || _bridge.GetExternalUiBlocks() != 0) return;
            var hand = FindObjectOfType<GoPointer>();
            var held = hand ? hand.GetHeldItem() : null; uint id;
            if (!held || !_bridge.TryGetItemId(held, out id) || id == 0)
            {
                _bridge.ShowToast("Hold a networked item to use its timer."); return;
            }
            if (start)
            {
                _bridge.ShowToast(StartItemTimer(id, DemoDuration) ? "Six-game-hour item timer started here; save queued." :
                    "Cannot start this timer: the item's state or authority is not ready.");
                return;
            }
            double left;
            _bridge.ShowToast(TryReadTimer(id, out left) ? (left <= 0 ? "Item timer finished." :
                "Item timer: " + left.ToString("0.00", CultureInfo.InvariantCulture) + " game hours remaining.") : "Item timer unavailable or still syncing.");
        }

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
