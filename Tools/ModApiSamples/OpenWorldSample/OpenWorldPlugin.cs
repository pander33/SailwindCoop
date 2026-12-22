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
        private const ushort Timer = 1, HouseOwner = 4;
        private const double DemoDuration = 6;
        private const int HousePrice = 500;
        private BoundItemTimers _timers;
        private ConfigEntry<KeyboardShortcut> _startShortcut, _readShortcut;
        private readonly Dictionary<string, Guid> _houseOwners = new Dictionary<string, Guid>(StringComparer.Ordinal);
        private readonly Dictionary<Guid, string> _pendingOps = new Dictionary<Guid, string>();
        private ConfigEntry<KeyboardShortcut> _visitShortcut, _counterShortcut;
        private BoundWorldCounters _counters;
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
            Bridge.BindState(Id, Bridge.ScopeScene, HouseOwner,
                k => { Guid owner; return _houseOwners.TryGetValue(k.SceneKey, out owner) && owner != Guid.Empty ? owner.ToByteArray() : null; },
                (k, bytes, elapsed) => {
                    if (bytes == null) _houseOwners.Remove(k.SceneKey);
                    else if (bytes.Length == 16) _houseOwners[k.SceneKey] = new Guid(bytes);
                    else throw new FormatException("Invalid house owner GUID");
                }, null, _houseOwners.Clear);
            if (Bridge.HasConfirmedBindingView)
            {
                _visitShortcut = Config.Bind("Controls", "VisitCurrentVessel", new KeyboardShortcut(KeyCode.F6, KeyCode.LeftControl, KeyCode.LeftShift), "Record one visit on the boat you simulate.");
                _counterShortcut = Config.Bind("Controls", "ReadWorldCounters", new KeyboardShortcut(KeyCode.F6, KeyCode.LeftControl), "Read the observed vessel visits and completed world days.");
                Bridge.OnAuthorityChanged(Id, ChangedAuthority);
                _bridge.VesselSimulationReleased += ReleasedBoat;
                _bridge.BubbleAuthorityChanged += ChangedBubble;
            }
            _bridge.SessionStarted += Started;
            _bridge.SessionEnded += Ended;
            _bridge.NetworkTick += TickWorld;
        }

        private void ChangedAuthority(Key key, bool granted)
        {
            if (!granted && _counters != null) _counters.Released(key);
        }

        private void ReleasedBoat(ushort index, Guid vessel, string reason)
        {
            if (_counters != null) _counters.Released(Key.Vessel(index));
        }

        private void ChangedBubble(uint id, uint epoch, uint leader, bool leads, bool wasLeader, string reason)
        {
            if (_counters != null) _counters.VesselTopologyChanged();
        }

        private Guid CurrentVessel(ushort index)
        {
            Guid vessel;
            return _bridge.TryGetVesselId(index, out vessel) ? vessel : Guid.Empty;
        }

        private void Started(byte topology, uint netId, Guid playerId, bool leader, bool worldAuthority)
        {
            if (_counters != null) { _counters.Stop(); _counters = null; }
            if (BoundWorldCounters.RunsIn(topology) && Bridge.HasConfirmedBindingView)
            {
                var counters = new BoundWorldCounters(Id, CurrentVessel,
                    k => Bridge.IsInSession && Bridge.GetWorldStatus(Id) != Bridge.WorldInactive && Bridge.IsAuthorityFor(Id, k),
                    (k, id) => Bridge.MarkChanged(Id, k, id));
                if (counters.Start()) _counters = counters;
            }
            Bridge.SetWorldExecutorReady(Id, _counters != null); // An offer, not an assignment.
        }

        private void Ended(string reason)
        {
            ClosePlace();
            if (_counters != null) { _counters.Stop(); _counters = null; }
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
            if (_counters != null) _counters.ObserveCalendar(ReadWorldHours());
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
            if (!GameState.playing || GameState.currentlyLoading || !Bridge.IsInSession) return;
            if (_counters != null && (_visitShortcut.Value.IsDown() || _counterShortcut.Value.IsDown()) && _bridge.GetExternalUiBlocks() == 0)
            {
                if (_visitShortcut.Value.IsDown())
                    _bridge.ShowToast(VisitCurrentBoat() ? "Vessel visit queued for the server." : "Cannot record a visit: vessel, authority or state is not ready.");
                else
                {
                    ushort boat; int visits, days;
                    string count = TryGetLocalBoatIndex(out boat) && TryReadBoatVisits(boat, out visits) ? visits.ToString(CultureInfo.InvariantCulture) : "not observed";
                    string calendar = _counters.TryReadDays(out days) ? days.ToString(CultureInfo.InvariantCulture) : "not observed";
                    _bridge.ShowToast("Vessel visits: " + count + ". Completed world days: " + calendar + ".");
                }
                return;
            }
            if (_timers == null) return;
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

        private bool TryGetLocalBoatIndex(out ushort index)
        {
            index = 0;
            Transform boat = _bridge == null ? null : _bridge.GetLocalBoat();
            return boat != null && _bridge.TryGetBoatIndex(boat, out index);
        }

        public bool VisitCurrentBoat()
        {
            ushort index;
            return _counters != null && TryGetLocalBoatIndex(out index) && _counters.TryVisit(index);
        }

        public bool TryReadBoatVisits(ushort index, out int visits)
        {
            visits = 0; return _counters != null && _counters.TryReadBoat(index, out visits);
        }

        public bool ObservePlace(string stableSceneKey, Vector3 localPosition)
        {
            if (!Bridge.IsInSession) return false;
            IDisposable next = Bridge.AcquireScene(Id, stableSceneKey, localPosition);
            if (next == null) return false;
            ClosePlace(); _place = next; return true;
        }

        public void ClosePlace() { if (_place != null) { _place.Dispose(); _place = null; } }

        public bool TryReadHouseOwner(string houseKey, out Guid owner)
        {
            owner = Guid.Empty;
            return !string.IsNullOrEmpty(houseKey) && _houseOwners.TryGetValue(houseKey, out owner) && owner != Guid.Empty;
        }

        public bool CanUseHouse(string houseKey)
        {
            Guid owner;
            return TryReadHouseOwner(houseKey, out owner) && Bridge.IsCrewmate(Id, owner);
        }

        public bool TryBuyHouse(string houseKey, int currencyRegion, Guid buyerPlayerId, Action<byte, string> onDone, out Guid requestId)
        {
            requestId = Guid.Empty;
            double hours;
            if (string.IsNullOrWhiteSpace(houseKey) || currencyRegion < 0 || currencyRegion >= 4 ||
                buyerPlayerId == Guid.Empty || Bridge.GetWorldStatus(Id) == Bridge.WorldInactive ||
                !Bridge.IsWorldOperationAvailable(Id) || !Bridge.TryGetSharedGameHours(out hours))
                return false;
            Guid id = Guid.NewGuid();
            Bridge.WorldOperation op = new Bridge.WorldOperation()
                .Charge(currencyRegion, HousePrice)
                .PutBoundState(Key.Scene(houseKey.Trim()), HouseOwner, buyerPlayerId.ToByteArray(), 0u);
            if (!Bridge.SubmitWorldOperation(Id, id, op, delegate(byte status, uint[] created, string error)
            {
                if (IsTerminalStatus(status)) _pendingOps.Remove(id);
                if (onDone != null) onDone(status, error);
            }))
                return false;
            _pendingOps[id] = "house:" + houseKey.Trim();
            requestId = id;
            return true;
        }

        public bool TryExchangeItemForTwo(
            uint sourceItemId,
            int outputPrefabA,
            int outputPrefabB,
            ushort? boatIndex,
            Vector3 spawnPos,
            Action<byte, uint[], string> onDone,
            out Guid requestId)
        {
            requestId = Guid.Empty;
            double hours;
            if (_timers == null || sourceItemId == 0u || outputPrefabA < 0 || outputPrefabB < 0 ||
                !IsFiniteVector(spawnPos) || Bridge.GetWorldStatus(Id) == Bridge.WorldInactive ||
                !Bridge.IsWorldOperationAvailable(Id) || !Bridge.TryGetSharedGameHours(out hours))
                return false;
            Guid id = Guid.NewGuid();
            Bridge.WorldOperation op = new Bridge.WorldOperation().Consume(sourceItemId);
            int idxA = boatIndex.HasValue
                ? op.CreateOnBoat(outputPrefabA, boatIndex.Value, spawnPos, Quaternion.identity, 1f)
                : op.CreateOnShore(outputPrefabA, spawnPos, Quaternion.identity, 1f);
            int idxB = boatIndex.HasValue
                ? op.CreateOnBoat(outputPrefabB, boatIndex.Value, spawnPos + new Vector3(0.25f, 0f, 0f), Quaternion.identity, 1f)
                : op.CreateOnShore(outputPrefabB, spawnPos + new Vector3(0.25f, 0f, 0f), Quaternion.identity, 1f);
            byte[] initialTimer = BitConverter.GetBytes(DemoDuration);
            op.CreatedItemBoundState(idxA, Timer, initialTimer);
            op.CreatedItemBoundState(idxB, Timer, initialTimer);
            if (!Bridge.SubmitWorldOperation(Id, id, op, delegate(byte status, uint[] created, string error)
            {
                if (IsTerminalStatus(status)) _pendingOps.Remove(id);
                if (onDone != null) onDone(status, created, error);
            }))
                return false;
            _pendingOps[id] = "exchange:" + sourceItemId;
            requestId = id;
            return true;
        }

        private static bool IsFiniteVector(Vector3 v)
        {
            return !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
                !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
                !float.IsNaN(v.z) && !float.IsInfinity(v.z);
        }

        public bool TryRecoverPendingOperation(Guid requestId, Action<byte, uint[], string> onStatus)
        {
            if (requestId == Guid.Empty || !Bridge.HasWorldOperations) return false;
            return Bridge.QueryWorldOperation(Id, requestId, delegate(byte status, uint[] created, string error)
            {
                if (IsTerminalStatus(status)) _pendingOps.Remove(requestId);
                if (onStatus != null) onStatus(status, created, error);
            });
        }

        private static bool IsTerminalStatus(byte status)
        {
            return status == Bridge.ReceiptApplied ||
                status == Bridge.ReceiptDuplicateCached ||
                status == Bridge.ReceiptRejected ||
                status == Bridge.ReceiptConflict;
        }

        private void OnDestroy()
        {
            if (_bridge == null) return;
            _bridge.NetworkTick -= TickWorld;
            _bridge.SessionStarted -= Started;
            _bridge.SessionEnded -= Ended;
            Ended("unload");
            _pendingOps.Clear();
            Bridge.UnbindState(Id, Bridge.ScopeItem, Timer);
            Bridge.OffAuthorityChanged(Id, ChangedAuthority);
            _bridge.VesselSimulationReleased -= ReleasedBoat;
            _bridge.BubbleAuthorityChanged -= ChangedBubble;
            Bridge.UnbindState(Id, Bridge.ScopeScene, HouseOwner);
        }
    }
}
