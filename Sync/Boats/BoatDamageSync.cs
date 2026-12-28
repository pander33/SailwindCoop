using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Host-authoritative damage/flooding sync for the current boat.
    ///
    /// The local game still owns its normal simulation on the host. Clients receive scalar
    /// snapshots and write them onto their local <c>BoatDamage</c>.
    /// </summary>
    public sealed partial class BoatDamageSync
    {
        public static BoatDamageSync Instance { get; private set; }

        private readonly Transform _boundBoat;
        private readonly ushort _boatId = BoatLocator.NoBoat;
        private uint _layoutHash;
        private readonly BoatContexts<BoatDamageSync> _fleet;

        private readonly NetClock _clock;
        private Transform _cachedBoat;
        private BoatDamage _damage;
        private BilgePump[] _pumps = System.Array.Empty<BilgePump>();
        private BoatDamageWater[] _waters = System.Array.Empty<BoatDamageWater>();

        private readonly BilgePumpSync _pumpSync;

        private float _sendTimer;
        private uint _revision;
        private readonly ItemStateGate _stateGate = new ItemStateGate();
        private string _lastRepair = "—";
        private long _lastRepairTick;
        private Runtime.CoopLog.Repeat _waterVisualFailures;
        private float _targetWaterLevel, _clientWaterLevel, _lastAppliedWaterLevel, _localPumpHoldUntil;
        private bool _hasWaterSmoothing;

        private static readonly AccessTools.FieldRef<BoatDamageWater, HingeJoint> WaterJointRef =
            InitWaterFieldRef<BoatDamageWater, HingeJoint>("joint");
        private static readonly AccessTools.FieldRef<BoatDamageWater, Rigidbody> WaterBodyRef =
            InitWaterFieldRef<BoatDamageWater, Rigidbody>("body");
        private static readonly AccessTools.FieldRef<BoatDamageWater, Renderer> WaterRendererRef =
            InitWaterFieldRef<BoatDamageWater, Renderer>("renderer");
        private static readonly AccessTools.FieldRef<BoatDamageWater, Vector3> WaterAnchorRef =
            InitWaterFieldRef<BoatDamageWater, Vector3>("anchor");
        private static readonly AccessTools.FieldRef<BoatDamageWater, float> WaterHeightRangeRef =
            InitWaterFieldRef<BoatDamageWater, float>("heightRange");
        private static readonly AccessTools.FieldRef<BoatDamageWater, float> WaterMinScaleRef =
            InitWaterFieldRef<BoatDamageWater, float>("minScale");
        private static readonly AccessTools.FieldRef<BoatDamageWater, float> WaterMinScaleYRef =
            InitWaterFieldRef<BoatDamageWater, float>("minScaleY");
        private static readonly AccessTools.FieldRef<BoatDamageWater, float> WaterSunkTimeRef =
            InitWaterFieldRef<BoatDamageWater, float>("sunkTime");
        private static readonly AccessTools.FieldRef<BoatDamage, Crest.BoatProbes> DamageProbesRef =
            InitWaterFieldRef<BoatDamage, Crest.BoatProbes>("boat");
        private static readonly AccessTools.FieldRef<BoatDamage, float> DamageBaseBuoyancyRef =
            InitWaterFieldRef<BoatDamage, float>("baseBuoyancy");
        private static readonly AccessTools.FieldRef<BoatDamage, CapsuleCollider> DamageBoatColRef =
            InitWaterFieldRef<BoatDamage, CapsuleCollider>("boatCol");

        private static readonly bool WaterRefsReady =
            WaterJointRef != null && WaterBodyRef != null && WaterRendererRef != null && WaterAnchorRef != null &&
            WaterHeightRangeRef != null && WaterMinScaleRef != null && WaterMinScaleYRef != null && WaterSunkTimeRef != null;

        private static AccessTools.FieldRef<T, TField> InitWaterFieldRef<T, TField>(string name)
        {
            try { return AccessTools.FieldRefAccess<T, TField>(name); }
            catch (System.Exception e)
            {
                Plugin.Logger?.LogWarning("[BoatDamageSync] Missing " + typeof(T).Name + "." + name + ": " + e.Message);
                return null;
            }
        }

        public float SnapshotHz = 4f;

        public BoatDamageSync(NetClock clock)
        {
            _clock = clock ?? throw new System.ArgumentNullException(nameof(clock));
            Instance = this;
            _pumpSync = new BilgePumpSync();
            _fleet = new BoatContexts<BoatDamageSync>((boat, id) => new BoatDamageSync(_clock, boat, id), c => c.Clear(),
                boat =>
                {
                    BoatDamage damage = FindDamage(boat);
                    Transform waterRoot = WaterScanRoot(boat, damage);
                    long s = BoatLayout.BeginStamp();
                    BoatLayout.AddStamp(ref s, damage);
                    if (boat != null)
                        foreach (var pump in BoatLocator.RigComponents<BilgePump>(boat)) BoatLayout.AddStamp(ref s, pump);
                    if (waterRoot != null) BoatLayout.AddGroup<BoatDamageWater>(ref s, waterRoot);
                    return s;
                });
        }

        private BoatDamageSync(NetClock clock, Transform boat, ushort id)
        {
            _clock = clock ?? throw new System.ArgumentNullException(nameof(clock)); _boundBoat = boat; _boatId = id;
            RefreshBoat();
        }

        public string DamageText
        {
            get
            {

                if (_fleet != null) return _fleet.Describe(c => "boat " + c._boatId + ": " + c.DamageText);
                if (_damage == null) return "no BoatDamage";
                string repair = "—";
                if (_lastRepairTick != 0)
                {
                    long age = _clock.ServerTick - _lastRepairTick;
                    if (age < 0) age = 0;
                    repair = _lastRepair + " " + age + "ms";
                }
                return "water=" + _damage.waterLevel.ToString("0.000") +
                       " hull=" + _damage.hullDamage.ToString("0.000") +
                       " oakum=" + _damage.oakum.ToString("0.0") +
                       " pumps=" + _pumps.Length + " · " + repair;
            }
        }

        public void Tick(float dt)
        {
            if (!SessionGateway.IsConnected()) return;
            if (_fleet != null)
            {
                _pumpSync.Tick(dt);
                var values = _fleet.Values;
                for (int i = 0; i < values.Count; i++) values[i].Tick(dt);
                return;
            }
            RefreshBoat();

            if (SessionGateway.SimulatesBoat(_boatId)) { _resyncAsked = false; _hasWaterSmoothing = false; SendSnapshot(dt); }
            else if (SessionGateway.DrivesRemoteBoat(_boatId))
            {
                AskResync();
                AdvanceClientWater(dt);
                SyncClientWaterVisuals();
            }
            else { _resyncAsked = false; _hasWaterSmoothing = false; }
        }

        internal void RecordPumpStroke(BilgePump pump, float input)
        {
            _pumpSync?.Record(pump, input);
            if (_fleet == null || input <= 0f || pump == null) return;
            if (pump.damage != null)
            {
                foreach (var c in _fleet.Values)
                {
                    if (c._damage == pump.damage) { c.MarkLocalPumpActivity(); return; }
                }
            }
            for (Transform t = pump.transform; t != null; t = t.parent)
            {
                ushort id = BoatLocator.IndexOf(t);
                if (id == BoatLocator.NoBoat) continue;
                _fleet.Get(id)?.MarkLocalPumpActivity();
                break;
            }
        }

        public void OnPumpStroke(PumpStrokeMsg msg, LiteNetLib.NetPeer peer)
            => _pumpSync?.Receive(msg, peer);

        internal void ResetRemoteWaterLevel(ushort boatIndex, float waterLevel = 0f)
        {
            if (_fleet != null)
            {
                _fleet.Get(boatIndex)?.ResetRemoteWaterLevel(boatIndex, waterLevel);
                return;
            }
            RemoteBoatWaterInterpolation.Seed(waterLevel, Time.unscaledTime, out _targetWaterLevel,
                out _clientWaterLevel, out _lastAppliedWaterLevel, out _localPumpHoldUntil);
            _hasWaterSmoothing = true;
        }

        public void OnDamageState(BoatDamageStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading || !SessionGateway.IsFromServer(fromPeer)) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "BoatDamageSync")) c.OnDamageState(msg, fromPeer);
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_boatId)) return;
            bool changed, pose;
            if (!_stateGate.Receive(msg.Revision, msg.Tick, 0, 0, 0, out changed, out pose)) return;
            RefreshBoat();
            if (_damage == null) return;

            float incomingWater = Mathf.Clamp01(FiniteOrZero(msg.WaterLevel));
            bool sameFlood = _hasWaterSmoothing && _damage.sunk == msg.Sunk;
            if (!sameFlood || Mathf.Abs(incomingWater - _clientWaterLevel) > 0.25f)
            {
                _hasWaterSmoothing = true;
                _targetWaterLevel = incomingWater;
                _clientWaterLevel = incomingWater;
                _lastAppliedWaterLevel = incomingWater;
            }
            else
            {
                float liveWater = Mathf.Clamp01(FiniteOrZero(_damage.waterLevel));
                if (liveWater < _lastAppliedWaterLevel - 1e-5f)
                {
                    _clientWaterLevel = liveWater;
                    _localPumpHoldUntil = Time.unscaledTime + 0.6f;
                }
                if (!(Time.unscaledTime < _localPumpHoldUntil && incomingWater > _clientWaterLevel && incomingWater - _clientWaterLevel < 0.08f))
                    _targetWaterLevel = incomingWater;
                else if (_targetWaterLevel > _clientWaterLevel && _targetWaterLevel - _clientWaterLevel < 0.08f)
                    _targetWaterLevel = _clientWaterLevel;
            }
            _damage.waterLevel = _clientWaterLevel;
            _lastAppliedWaterLevel = _clientWaterLevel;
            _damage.hullDamage = FiniteOrZero(msg.HullDamage);
            _damage.oakum = FiniteOrZero(msg.Oakum);
            _damage.waterIntakeChunk = FiniteOrZero(msg.WaterIntakeChunk);
            SetDecay(_waters, _damage, msg.Sunk, msg.SunkTime, preserve: sameFlood);
            if (msg.Sunk)
                ApplySinkRotation(_damage, msg.SinkRotation, _damage.transform.rotation);
            _damage.sunk = msg.Sunk;
            if (!sameFlood)
                SyncBuoyancy(_damage, msg.Sunk, BoatPresentation.Decay(msg.Sunk, msg.SunkTime, ReadDecay(_waters, _damage)));
            SyncClientWaterVisuals();
        }

        private void MarkLocalPumpActivity()
        {
            if (!SessionGateway.DrivesRemoteBoat(_boatId)) return;
            _localPumpHoldUntil = Time.unscaledTime + 0.6f;
            if (_damage != null && _hasWaterSmoothing)
            {
                float live = Mathf.Clamp01(FiniteOrZero(_damage.waterLevel));
                if (live < _clientWaterLevel)
                {
                    _clientWaterLevel = live;
                    _lastAppliedWaterLevel = live;
                    if (_targetWaterLevel > _clientWaterLevel && _targetWaterLevel - _clientWaterLevel < 0.08f)
                        _targetWaterLevel = _clientWaterLevel;
                }
            }
        }

        private void AdvanceClientWater(float dt)
        {
            if (_damage == null || !_hasWaterSmoothing) return;
            _damage.waterLevel = RemoteBoatWaterInterpolation.Advance(_damage.waterLevel, Time.unscaledTime, dt,
                ref _targetWaterLevel, ref _clientWaterLevel, ref _lastAppliedWaterLevel, ref _localPumpHoldUntil);
        }

        private static float FiniteOrZero(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 0f : v;

        public void NotifyLocalDamageAction(DamageAction action, float amount, BoatDamage damage)
        {
            if (InteractionContext.Suppressed) return;
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values) if (c._damage == damage && damage != null)
                    { c.NotifyLocalDamageAction(action, amount, damage); break; }
                return;
            }
            var request = new DamageRequestMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Action = action, Amount = amount };
            if (ItemOperationCapture.Damage(request)) return;
            if (!SessionGateway.DrivesRemoteBoat(_boatId) || !SessionGateway.IsConnected()) return;
            if (amount <= 0.00001f) return;

            if (action == DamageAction.BailWater) MarkLocalPumpActivity();
            SessionGateway.Send(request,
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
            RememberRepair("out " + action + " +" + amount.ToString("0.000"));
        }

        public void OnDamageRequest(DamageRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading) return;
                if (!SessionGateway.SimulatesBoat(msg.BoatIndex) || SessionGateway.SenderNetId() == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "BoatDamageSync")) c.OnDamageRequest(msg, fromPeer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_boatId)) return;
            RefreshBoat();
            if (_damage == null) return;

            if (msg.Action == DamageAction.AddOakum)
            {
                if (SessionGateway.IsDedicatedActive) return; // requires a paired oakum source
                _damage.oakum += msg.Amount;
                RememberRepair("in oakum +" + msg.Amount.ToString("0.000"));
            }
            else if (msg.Action == DamageAction.BailWater)
            {
                // Not a judgement of the request: a delta computed against the guest's older water level
                // would otherwise leave the host's hull below empty.
                if (!_damage.sunk)
                {
                    _damage.waterLevel = Mathf.Max(0f, _damage.waterLevel - msg.Amount);
                    RememberRepair("in water -" + msg.Amount.ToString("0.000"));
                }
            }
            else if (msg.Action == DamageAction.RepairHull || msg.Action == DamageAction.RemoveOakum)
            {
                ApplyModRepair(_damage, msg);
                RememberRepair("in " + msg.Action + " -" + msg.Amount.ToString("0.000"));
            }

            BroadcastSnapshot();
        }

        private readonly ChangeStream _stream = new ChangeStream();
        private float _sentWater = float.NaN, _sentHull = float.NaN, _sentOakum = float.NaN, _sentIntake = float.NaN, _sentSunkTime;
        private bool _sentSunk, _resyncAsked, _resyncOwed;
        /// <summary>Host: a client just bound this hull and has no state for it yet.</summary>
        public void Resync(ushort boat)
        {
            var context = _fleet?.Get(boat);
            if (context == null) return;
            context._stream.Reset();
            context._resyncOwed = true;
        }
        /// <summary>Client: allow resync request to fire again after bubble/leader transitions.</summary>
        public void ResetClientResync()
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Existing) c.ResetClientResync();
                return;
            }
            _resyncAsked = false;
            _stateGate.Clear();
            _localPumpHoldUntil = 0f;
            _hasWaterSmoothing = false;
            _targetWaterLevel = 0f;
            _clientWaterLevel = 0f;
            _lastAppliedWaterLevel = 0f;
        }
        private void AskResync()
        {
            if (_resyncAsked || !GameState.playing || GameState.currentlyLoading) return;
            _resyncAsked = true;
            SessionGateway.Send(new ResyncRequestMsg { BoatIndex = _boatId, Domain = ResyncDomain.Damage }, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }
        /// <summary>The state is sent on change; this often it also goes out unchanged, so a copy
        /// that came apart from the host's for any reason does not stay so.</summary>
        private const float RefreshSeconds = 30f;
        private float _refreshTimer;
        private void SendSnapshot(float dt)
        {
            if (_damage == null) return;

            float timerDt = Runtime.CoopBehaviour.Instance?.Pause?.Settling == true || (SleepPhysics.Active && dt > 0f) ? Time.unscaledDeltaTime : dt;
            _refreshTimer += timerDt;
            float interval = 1f / Mathf.Max(0.5f, SnapshotHz);
            _sendTimer += timerDt;
            if (_resyncOwed)
            {
                _sendTimer = 0f;
                BroadcastSnapshot(reliable: true, periodic: true);
                return;
            }
            if (_sendTimer < interval) return;
            _sendTimer = 0f;

            // A dry, undamaged hull at rest sends nothing.
            float decay = ReadDecay(_waters, _damage);
            bool changed = !_damage.waterLevel.Equals(_sentWater) || !_damage.hullDamage.Equals(_sentHull) ||
                !_damage.oakum.Equals(_sentOakum) || !_damage.waterIntakeChunk.Equals(_sentIntake) || _damage.sunk != _sentSunk ||
                BoatPresentation.DecayNeedsSend(_damage.sunk, _sentSunkTime, decay);
            var mode = _stream.Next(changed);
            if (mode != StreamSend.None) BroadcastSnapshot(mode == StreamSend.Reliable, periodic: true);
            else if (_refreshTimer >= RefreshSeconds) BroadcastSnapshot(reliable: true, periodic: true);
        }

        internal BoatDamageStateMsg OperationState(ushort boatId)
        {
            if (_fleet != null) return _fleet.Get(boatId)?.OperationState(boatId);
            RefreshBoat();
            if (_damage == null) return null;
            _revision = SessionCounters.NextRevision();
            return new BoatDamageStateMsg {
                BoatIndex = _boatId, LayoutHash = _layoutHash, Generation = BoatGenerationBook.Session.Get(_boatId), Revision = _revision, Tick = _clock.ServerTick,
                WaterLevel = _damage.waterLevel, HullDamage = _damage.hullDamage, Oakum = _damage.oakum,
                WaterIntakeChunk = _damage.waterIntakeChunk, Sunk = _damage.sunk,
                SunkTime = ReadDecay(_waters, _damage),
                SinkRotation = ReadSinkRotation(_damage)
            };
        }
        internal void ApplyOperationDamage(DamageRequestMsg msg)
        {
            if (_fleet != null && ShipyardSync.Instance?.DeferEmbedded(msg, () => ApplyOperationDamage(msg)) == true) return;
            if (_fleet != null) { _fleet.Get(msg.BoatIndex)?.ApplyOperationDamage(msg); return; }
            RefreshBoat(); if (_damage == null) return;
            if (msg.Action == DamageAction.AddOakum && !SessionGateway.IsDedicatedActive) _damage.oakum += msg.Amount;
            if (msg.Action == DamageAction.BailWater && !_damage.sunk) _damage.waterLevel = Mathf.Max(0f, _damage.waterLevel - msg.Amount);
            if (msg.Action == DamageAction.RepairHull || msg.Action == DamageAction.RemoveOakum) ApplyModRepair(_damage, msg);
        }

        /// <summary>A repair another mod made on a client (Economy Overhaul's planks, applied there by
        /// writing the hull directly). The host repeats its result: less damage, oakum used, and oakum
        /// never above what the remaining damage can hold, as that mod leaves it.</summary>
        private static void ApplyModRepair(BoatDamage damage, DamageRequestMsg msg)
        {
            if (msg.Action == DamageAction.RepairHull) damage.hullDamage = Mathf.Max(0f, damage.hullDamage - msg.Amount);
            else damage.oakum = Mathf.Max(0f, damage.oakum - msg.Amount);
            damage.oakum = Mathf.Min(damage.oakum, damage.hullDamage * Mathf.Max(0f, damage.waterUnitsCapacity));
        }
        internal void ApplyOperationState(BoatDamageStateMsg msg)
        {
            if (_fleet != null && ShipyardSync.Instance?.DeferEmbedded(msg, () => ApplyOperationState(msg)) == true) return;
            if (_fleet != null) { _fleet.Get(msg.BoatIndex)?.ApplyOperationState(msg); return; }
            if (BoatGenerationBook.Session.Compare(msg.BoatIndex, msg.Generation) == GenerationOrder.Current) OnDamageState(msg, null);
        }
        private void BroadcastSnapshot(bool reliable = false, bool periodic = false)
        {
            var state = OperationState(_boatId);
            if (state == null) return;
            if (!periodic) _stream.Sent(reliable);
            _resyncOwed = false;
            _sentWater = state.WaterLevel; _sentHull = state.HullDamage; _sentOakum = state.Oakum;
            _sentIntake = state.WaterIntakeChunk; _sentSunk = state.Sunk; _sentSunkTime = state.SunkTime;
            _refreshTimer = 0f;
            SessionGateway.Send(state, reliable ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
        }

        private static Quaternion ReadSinkRotation(BoatDamage damage)
        {
            if (damage == null || !damage.sunk) return Quaternion.identity;
            Quaternion q = damage.GetSinkRotation();
            if (BoatPresentation.IsValidQuaternion(q.x, q.y, q.z, q.w)) return q;
            Quaternion fallback = damage.transform.rotation;
            return BoatPresentation.IsValidQuaternion(fallback.x, fallback.y, fallback.z, fallback.w)
                ? fallback
                : Quaternion.identity;
        }

        private static void ApplySinkRotation(BoatDamage damage, Quaternion incoming, Quaternion fallback)
        {
            if (damage == null) return;
            Quaternion chosen = BoatPresentation.IsValidQuaternion(incoming.x, incoming.y, incoming.z, incoming.w)
                ? incoming
                : (BoatPresentation.IsValidQuaternion(fallback.x, fallback.y, fallback.z, fallback.w)
                    ? fallback
                    : Quaternion.identity);
            damage.LoadSinkRotation(chosen);
        }

        private static void SyncBuoyancy(BoatDamage damage, bool sunk, float sunkTime)
        {
            if (damage == null || DamageProbesRef == null || DamageBaseBuoyancyRef == null) return;
            Crest.BoatProbes probes = DamageProbesRef(damage);
            float baseBuoyancy = DamageBaseBuoyancyRef(damage);
            // Never write _forceMultiplier before BoatDamage.Start() has captured baseBuoyancy.
            if (probes != null && baseBuoyancy > 0f)
                probes._forceMultiplier = BoatPresentation.BuoyancyMultiplier(baseBuoyancy, damage.waterLevel, sunk, sunkTime);
            if (DamageBoatColRef != null)
            {
                CapsuleCollider col = DamageBoatColRef(damage);
                if (col != null) col.enabled = !sunk;
            }
        }

        internal static void SyncRestoredSunkBuoyancy(BoatDamage damage)
        {
            if (damage == null || !damage.sunk) return;
            float decay = ReadDecay(CollectWaters(damage.transform, damage), damage);
            SyncBuoyancy(damage, sunk: true, decay);
        }

        private static float ReadDecay(BoatDamageWater[] waters, BoatDamage damage)
        {
            if (!damage.sunk || WaterSunkTimeRef == null) return 0f;
            float elapsed = 0f;
            foreach (var water in waters)
                if (water != null && (water.damage == null || water.damage == damage))
                    elapsed = BoatPresentation.Decay(true, WaterSunkTimeRef(water), elapsed);
            return elapsed;
        }

        private static void SetDecay(BoatDamageWater[] waters, BoatDamage damage, bool sunk, float elapsed, bool preserve)
        {
            if (WaterSunkTimeRef == null) return;
            foreach (var water in waters)
            {
                if (water == null || (water.damage != null && water.damage != damage)) continue;
                ref float timer = ref WaterSunkTimeRef(water);
                timer = BoatPresentation.Decay(sunk, elapsed, preserve ? timer : 0f);
            }
        }

        internal static void CaptureFlooding(Transform boat, VesselHandoverSnapshotMsg snapshot)
        {
            var damage = FindDamage(boat);
            if (damage == null) return;
            snapshot.WaterIntakeChunk = damage.waterIntakeChunk;
            snapshot.Sunk = damage.sunk;
            if (damage.sunk)
            {
                snapshot.SunkTime = ReadDecay(CollectWaters(boat, damage), damage);
                snapshot.SinkRotation = ReadSinkRotation(damage);
            }
            else
            {
                snapshot.SunkTime = 0f;
                snapshot.SinkRotation = Quaternion.identity;
            }
        }

        internal static void RestoreFlooding(Transform boat, BoatDamage damage, VesselHandoverSnapshotMsg live,
            Quaternion coldRotation = default)
        {
            // Cold records have only the native fill level. Do not retrigger the
            // first sinking transition (and its cargo-loss roll) on a restored wreck.
            bool sunk = live?.Sunk ?? damage.waterLevel >= 1f;
            float decay = BoatPresentation.Decay(sunk, live?.SunkTime ?? 1f);
            damage.sunk = sunk;
            damage.waterIntakeChunk = live?.WaterIntakeChunk ?? 0f;
            SetDecay(CollectWaters(boat, damage), damage, sunk, decay, preserve: false);
            if (sunk)
                ApplySinkRotation(damage, live != null ? live.SinkRotation : coldRotation,
                    live != null && BoatPresentation.IsValidQuaternion(live.Rot.x, live.Rot.y, live.Rot.z, live.Rot.w)
                        ? live.Rot : damage.transform.rotation);
            SyncBuoyancy(damage, sunk, decay);
        }

        internal static void ResetFlooding(Transform boat, BoatDamage damage)
        {
            if (damage == null) return;
            damage.sunk = false;
            damage.waterIntakeChunk = 0f;
            SetDecay(CollectWaters(boat, damage), damage, sunk: false, elapsed: 0f, preserve: false);
            SyncBuoyancy(damage, sunk: false, sunkTime: 0f);
        }

        private static BoatDamageWater[] CollectWaters(Transform boat, BoatDamage damage)
        {
            Transform root = WaterScanRoot(boat, damage);
            if (root == null) return System.Array.Empty<BoatDamageWater>();
            var raw = root.GetComponentsInChildren<BoatDamageWater>(true);
            if (raw == null || raw.Length == 0 || damage == null) return raw ?? System.Array.Empty<BoatDamageWater>();
            int keep = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                var w = raw[i];
                if (w == null) continue;
                if (w.damage != null && w.damage != damage) continue;
                if (w.damage == null && FindDamage(w.transform) != damage) continue;
                keep++;
            }
            if (keep == raw.Length) return raw;
            if (keep == 0) return System.Array.Empty<BoatDamageWater>();
            var filtered = new BoatDamageWater[keep];
            int dst = 0;
            for (int i = 0; i < raw.Length; i++)
            {
                var w = raw[i];
                if (w == null) continue;
                if (w.damage != null && w.damage != damage) continue;
                if (w.damage == null && FindDamage(w.transform) != damage) continue;
                filtered[dst++] = w;
            }
            return filtered;
        }

        internal static BoatDamage FindDamage(Transform boat)
        {
            for (Transform t = boat; t != null; t = t.parent)
            {
                var d = t.GetComponent<BoatDamage>();
                if (d != null) return d;
            }
            return boat != null ? boat.GetComponentInChildren<BoatDamage>(true) : null;
        }

        private static Transform WaterScanRoot(Transform boat, BoatDamage damage)
            => damage != null && (boat == null || boat.IsChildOf(damage.transform)) ? damage.transform : boat;

        private void RefreshBoat()
        {
            Transform boat = _boundBoat;
            if (boat == _cachedBoat) return;

            _cachedBoat = boat;
            _sendTimer = 0f;
            _hasWaterSmoothing = false;
            _targetWaterLevel = 0f;
            _clientWaterLevel = 0f;
            _lastAppliedWaterLevel = 0f;
            _localPumpHoldUntil = 0f;

            if (boat == null)
            {
                _damage = null;
                _pumps = System.Array.Empty<BilgePump>();
                _waters = System.Array.Empty<BoatDamageWater>();
                return;
            }

            _damage = FindDamage(boat);
            _pumps = BoatLocator.RigComponents<BilgePump>(boat);
            _waters = CollectWaters(boat, _damage);
            _layoutHash = BoatLayout.Hash(boat, boat.GetComponentsInChildren<BoatDamage>(true), _pumps);

            Plugin.Logger.LogInfo("[BoatDamageSync] Boat changed: damage=" + (_damage != null) +
                                  ", pumps=" + _pumps.Length + ", waters=" + _waters.Length + " ('" + boat.name + "')");
        }

        private void SyncClientWaterVisuals()
        {
            if (!SessionGateway.DrivesRemoteBoat(_boatId) || _damage == null || _waters.Length == 0 || !WaterRefsReady) return;
            var boats = Runtime.CoopBehaviour.Instance?.Boats;
            if (boats == null || (!boats.Drives(_damage.transform) && (_boundBoat == null || !boats.Drives(_boundBoat)))) return;

            try
            {
                for (int i = 0; i < _waters.Length; i++)
                {
                    BoatDamageWater water = _waters[i];
                    if (water == null) continue;
                    if (water.damage != null && water.damage != _damage) continue;

                    // Wait until BoatDamageWater.Start() assigns joint and caches anchor before touching transform.
                    HingeJoint joint = WaterJointRef(water);
                    if (joint == null) continue;
                    Rigidbody body = WaterBodyRef(water);
                    if (body == null || !body.isKinematic) continue;

                    BoatDamage damage = water.damage != null ? water.damage : _damage;
                    bool sunk = damage.sunk;
                    float sunkTime = WaterSunkTimeRef(water);
                    if (!sunk && sunkTime != 0f)
                    {
                        sunkTime = 0f;
                        WaterSunkTimeRef(water) = 0f;
                    }

                    float num = BilgeWaterVisualMath.EffectiveLevel(damage.waterLevel, sunk, sunkTime);

                    BilgeWaterVisualMath.ComputeLocalScale(
                        num, WaterMinScaleRef(water), WaterMinScaleYRef(water),
                        out float scaleX, out float scaleY, out float scaleZ);
                    Transform waterTransform = water.transform;
                    Vector3 targetScale = new Vector3(scaleX, scaleY, scaleZ);
                    if (!IsFinite(waterTransform.localScale) || (waterTransform.localScale - targetScale).sqrMagnitude > 1e-10f)
                        waterTransform.localScale = targetScale;

                    Vector3 anchor = WaterAnchorRef(water);
                    float connectedY = BilgeWaterVisualMath.ConnectedAnchorY(anchor.y, WaterHeightRangeRef(water), num);
                    Vector3 connectedAnchor = new Vector3(anchor.x, connectedY, anchor.z);
                    if (!IsFinite(joint.connectedAnchor) || (joint.connectedAnchor - connectedAnchor).sqrMagnitude > 1e-10f)
                        joint.connectedAnchor = connectedAnchor;

                    Renderer renderer = WaterRendererRef(water);
                    if (renderer != null)
                    {
                        bool wantEnabled = BilgeWaterVisualMath.IsRendererEnabled(num);
                        if (renderer.enabled != wantEnabled) renderer.enabled = wantEnabled;
                    }

                    // ControlsSync owns the hinge rotation, including the mesh's authored XY/XZ basis.
                    // Align the pivot in that pose so the bailing collider follows the same surface.
                    Rigidbody connectedBody = joint.connectedBody;
                    Vector3 worldTarget = connectedBody != null
                        ? connectedBody.transform.TransformPoint(connectedAnchor)
                        : connectedAnchor;
                    Vector3 anchorOffset = IsFinite(joint.anchor) ? waterTransform.TransformVector(joint.anchor) : Vector3.zero;
                    BilgeWaterVisualMath.AlignedWorldPosition(
                        worldTarget.x, worldTarget.y, worldTarget.z,
                        0f, 0f, 0f,
                        anchorOffset.x, anchorOffset.y, anchorOffset.z,
                        out float desiredWorldX, out float desiredWorldY, out float desiredWorldZ);
                    Vector3 desiredWorldPos = new Vector3(desiredWorldX, desiredWorldY, desiredWorldZ);
                    Transform parent = waterTransform.parent;
                    Vector3 targetLocal = parent != null ? parent.InverseTransformPoint(desiredWorldPos) : desiredWorldPos;
                    if (IsFinite(targetLocal) &&
                        (!IsFinite(waterTransform.localPosition) || (targetLocal - waterTransform.localPosition).sqrMagnitude > 1e-8f))
                        waterTransform.localPosition = targetLocal;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger?.ReportError("[BoatDamageSync] Client water visual sync failed", e, ref _waterVisualFailures);
            }
        }

        private static bool IsFinite(Vector3 v)
            => !(float.IsNaN(v.x) || float.IsInfinity(v.x) ||
                 float.IsNaN(v.y) || float.IsInfinity(v.y) ||
                 float.IsNaN(v.z) || float.IsInfinity(v.z));

        private void RememberRepair(string text)
        {
            _lastRepair = text;
            _lastRepairTick = _clock.ServerTick;
        }

        public void InvalidateHull(ushort boat)
        {
            _pumpSync?.Invalidate(boat);
            if (_fleet != null)
            {
                _fleet.Invalidate(boat);
                return;
            }
            if (_boatId == boat) Clear();
        }

        public void Clear()
        {
            if (_fleet != null) { _pumpSync.Clear(); _fleet.Clear(); return; }
            _cachedBoat = null;
            _damage = null;
            _stateGate.Clear();
            _revision = 0;
            _pumps = System.Array.Empty<BilgePump>();
            _waters = System.Array.Empty<BoatDamageWater>();
            _sendTimer = 0f;
            _sentSunkTime = 0f;
            _resyncAsked = false;
            _resyncOwed = false;
            _hasWaterSmoothing = false;
            _targetWaterLevel = 0f;
            _clientWaterLevel = 0f;
            _lastAppliedWaterLevel = 0f;
            _localPumpHoldUntil = 0f;
            _lastRepair = "—";
            _lastRepairTick = 0L;
        }
    }

    /// <summary>
    /// Damage-domain item interactions. Prefix stores the authoritative scalar before vanilla
    /// item logic; postfix sends the positive delta to the host. Postfixes never throw into
    /// Sailwind's input flow.
    /// </summary>
    public static class BoatDamagePatches
    {
        internal static bool DedicatedCaulkReady { get; private set; }
        private static void WarnPatch(string text) { try { Plugin.Logger?.LogWarning(text); } catch { } }
        public static void Apply(Harmony harmony)
        {
            bool hull = TryPatch(harmony, typeof(HullDamageButton), "OnItemClick", new[] { typeof(PickupableItem) },
                nameof(PreHullOakum), nameof(PostHullOakum));
            bool water = TryPatch(harmony, typeof(BoatDamageWaterButton), "OnItemClick", new[] { typeof(PickupableItem) },
                nameof(PreWaterBail), nameof(PostWaterBail));
            bool oakumAlt = TryPatch(harmony, typeof(ShipItemOakum), "OnAltActivate", System.Type.EmptyTypes,
                nameof(PreOakumAlt), nameof(PostOakumAlt));

            DedicatedCaulkReady = hull && oakumAlt;
            bool impact = TryPatch(harmony, typeof(BoatDamage), "Impact", new[] { typeof(Collider), typeof(float) }, nameof(PreClientImpact), null);
            bool overflow = TryPatch(harmony, typeof(BoatDamage), "Overflow", new[] { typeof(float) }, nameof(PreClientOverflow), null);
            bool update = TryPatch(harmony, typeof(BoatDamage), "Update", System.Type.EmptyTypes, nameof(PreClientUpdate), nameof(PostClientUpdate));
            bool daily = TryPatch(harmony, typeof(BoatDamage), "DailyDamage", System.Type.EmptyTypes, nameof(PreClientDailyDamage), null);
            bool pump = TryPatch(harmony, typeof(BilgePump), "ApplyRotation", System.Type.EmptyTypes, null, nameof(PostPumpRotation));
            KemyPortableBilgePump.Install(harmony, pump);
            BoatWaterHooks.Install(harmony);

            Plugin.Logger.LogInfo("[BoatDamagePatches] Damage patches: HullOakum=" + hull +
                                  ", WaterBail=" + water + ", OakumAlt=" + oakumAlt +
                                  ", ClientImpact=" + impact + ", ClientOverflow=" + overflow +
                                  ", ClientUpdate=" + update + ", ClientDailyDamage=" + daily + ", PumpRotation=" + pump);
            SailwindCoop.Runtime.PatchHealth.Report("Damage", (hull ? 1 : 0) + (water ? 1 : 0) + (oakumAlt ? 1 : 0) +
                                                              (impact ? 1 : 0) + (overflow ? 1 : 0) +
                                                              (update ? 1 : 0) + (daily ? 1 : 0) + (pump ? 1 : 0), 8);
        }

        private static void PostPumpRotation(BilgePump __instance, float ___currentInput)
        {
            try { BoatDamageSync.Instance?.RecordPumpStroke(__instance, ___currentInput); }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] Pump rotation: " + e.Message); }
        }

        private struct ClientWater
        {
            public bool Captured, Sunk;
            public float Water, Intake;
        }

        // Native drag and buoyancy still run on replicas. Guard the underlying scalars
        // independently of the intake hook so native drain cannot fight interpolation.
        private static void PreClientUpdate(BoatDamage __instance, out ClientWater __state)
        {
            __state = default(ClientWater);
            try
            {
                if (!ClientCopy(__instance)) return;
                __state.Captured = true;
                __state.Water = __instance.waterLevel;
                __state.Intake = __instance.waterIntakeChunk;
                __state.Sunk = __instance.sunk;
                __instance.waterIntakeChunk = 0f;
                float finiteWater = FiniteOrZero(__state.Water);
                if (__state.Sunk && finiteWater < 1f) __instance.waterLevel = 1f;
                else if (!__state.Sunk && finiteWater >= 1f) __instance.waterLevel = 0.9999f;
                else __instance.waterLevel = finiteWater;
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PreClientUpdate: " + e.Message); }
        }

        private static void PostClientUpdate(BoatDamage __instance, ClientWater __state)
        {
            try
            {
                if (!__state.Captured || __instance == null) return;
                // The game's own limits stay: a guest's pump on a dry hull takes the level below zero.
                __instance.waterLevel = Mathf.Clamp01(FiniteOrZero(__state.Water));
                __instance.waterIntakeChunk = FiniteOrZero(__state.Intake);
                __instance.sunk = __state.Sunk;
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PostClientUpdate: " + e.Message); }
        }

        private static float FiniteOrZero(float v) => float.IsNaN(v) || float.IsInfinity(v) ? 0f : v;

        // The daily wear of oakum and hull belongs to the host's boat.
        private static bool PreClientDailyDamage(BoatDamage __instance)
        {
            try { return !ClientCopy(__instance); }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PreClientDailyDamage: " + e.Message); return true; }
        }

        // The host owns hull damage and water. A client's copy of the boat still has a body under
        // this machine's physics, so the game would count that copy's own hits and water over the
        // side; state comes only when the host's changes, and such damage would stay.
        // No closures here: these run on every machine, the second one possibly every physics step.
        private static bool PreClientImpact(BoatDamage __instance)
        {
            try
            {
                if (!ClientCopy(__instance)) return true;
                BoatSync.IgnoredImpacts++;
                return false;
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PreClientImpact: " + e.Message); return true; }
        }

        private static bool PreClientOverflow(BoatDamage __instance)
        {
            try
            {
                if (!ClientCopy(__instance)) return true;
                BoatSync.IgnoredOverflows++;
                return false;
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PreClientOverflow: " + e.Message); return true; }
        }

        private static bool ClientCopy(BoatDamage damage)
        {
            var boats = SailwindCoop.Runtime.CoopBehaviour.Instance?.Boats;
            return boats != null && damage != null && boats.Drives(damage.transform);
        }

        private static bool TryPatch(Harmony harmony, System.Type type, string method, System.Type[] args, string prefixName, string postfixName)
        {
            try
            {
                var mi = type.GetMethod(method, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance, null, args, null);
                if (mi == null)
                {
                    WarnPatch("[BoatDamagePatches] Not found " + type.Name + "." + method);
                    return false;
                }
                // Run prefixes before third-party mods loaded via SoftDependency (such as NANDTweaks
                // BoatDamageWaterButtonPatch, which returns false at Priority.Normal and would otherwise
                // skip PreWaterBail, leaving delta <= 0 so guest bailing never reaches the host/leader).
                var prefix = prefixName == null ? null
                    : new HarmonyMethod(typeof(BoatDamagePatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic))
                    { priority = Priority.First };
                var postfix = postfixName == null ? null
                    : new HarmonyMethod(typeof(BoatDamagePatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic))
                    { priority = Priority.Last };
                harmony.Patch(mi, prefix: prefix, postfix: postfix);
                return true;
            }
            catch (System.Exception e)
            {
                WarnPatch("[BoatDamagePatches] " + type.Name + "." + method + ": " + e.Message);
                return false;
            }
        }

        private static bool PreHullOakum(HullDamageButton __instance, PickupableItem __0, out float __state)
        {
            if (SessionGateway.IsDedicatedActive && __0 is ShipItemOakum oakum && !oakum.sold)
            { __state = float.NaN; return false; }
            return PreCaulk(GetHullDamage(__instance), __0 as ShipItemOakum, out __state);
        }

        private static bool PreCaulk(BoatDamage damage, ShipItemOakum oakum, out float before)
        {
            before = ReadOakum(damage);
            if (!SessionGateway.IsDedicatedActive || oakum == null) return true;
            if (!oakum.sold) { before = float.NaN; return false; }
            try
            {
                if (!InteractionContext.Suppressed && SessionGateway.IsDedicatedPlaying)
                    BoatDamageSync.Instance?.TakeDedicatedCaulkInput(damage, oakum);
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PreCaulk: " + e.Message); }
            before = float.NaN; // no native action, no amount or damage delta to publish
            return false;
        }

        private static void PostHullOakum(HullDamageButton __instance, float __state)
        {
            try
            {
                float delta = ReadOakum(GetHullDamage(__instance)) - __state;
                if (delta > 0.00001f)
                    BoatDamageSync.Instance?.NotifyLocalDamageAction(DamageAction.AddOakum, delta, GetHullDamage(__instance));
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PostHullOakum: " + e.Message); }
        }

        private struct WaterBailState
        {
            public float Water;
            public float Amount;
            public float Health;
        }

        private static void PreWaterBail(BoatDamageWaterButton __instance, PickupableItem __0, out WaterBailState __state)
        {
            __state = new WaterBailState { Water = ReadWater(GetWaterDamage(__instance)) };
            var bottle = __0 as ShipItemBottle;
            if (bottle != null)
            {
                __state.Amount = bottle.amount;
                __state.Health = bottle.health;
            }
        }

        private static void PostWaterBail(BoatDamageWaterButton __instance, PickupableItem __0, WaterBailState __state)
        {
            try
            {
                float waterNow = ReadWater(GetWaterDamage(__instance));
                float delta = __state.Water - waterNow;
                var bottle = __0 as ShipItemBottle;
                bool bottleChanged = bottle != null &&
                                     (Mathf.Abs(bottle.amount - __state.Amount) > 0.0001f ||
                                      Mathf.Abs(bottle.health - __state.Health) > 0.0001f);

                if (delta > 0.00001f)
                {
                    BoatDamageSync.Instance?.NotifyLocalDamageAction(DamageAction.BailWater, delta, GetWaterDamage(__instance));
                }
                if (bottleChanged)
                    ItemSync.Instance?.NotifyHeldItemStateChanged(bottle, "bail-water");

                if (delta > 0.00001f || bottleChanged)
                    Plugin.Logger.LogInfo("[BoatDamagePatches] WaterBail item=" +
                                          (__0 != null ? __0.GetType().Name : "null") +
                                          " delta=" + delta.ToString("0.####") +
                                          " amount " + __state.Amount.ToString("0.##") + "->" +
                                          (bottle != null ? bottle.amount.ToString("0.##") : "?") +
                                          " health " + __state.Health.ToString("0.##") + "->" +
                                          (bottle != null ? bottle.health.ToString("0.##") : "?"));
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PostWaterBail: " + e.Message); }
        }

        private static bool PreOakumAlt(ShipItemOakum __instance, out float __state)
        {
            // Unsold oakum's native Alt input is a shop purchase, not a hull action.
            // Keep it on the ordinary shop path; the hull button still refuses unsold material.
            if (SessionGateway.IsDedicatedActive && __instance != null && !__instance.sold)
            {
                __state = float.NaN;
                return SessionGateway.IsDedicatedPlaying && !InteractionContext.Suppressed;
            }
            return PreCaulk(CurrentBoatDamage(), __instance, out __state);
        }

        private static void PostOakumAlt(ShipItemOakum __instance, float __state)
        {
            try
            {
                float delta = ReadOakum(CurrentBoatDamage()) - __state;
                if (delta > 0.00001f)
                    BoatDamageSync.Instance?.NotifyLocalDamageAction(DamageAction.AddOakum, delta, CurrentBoatDamage());
            }
            catch (System.Exception e) { WarnPatch("[BoatDamagePatches] PostOakumAlt: " + e.Message); }
        }

        private static BoatDamage GetHullDamage(HullDamageButton button)
        {
            var tex = button != null ? button.GetComponent<HullDamageTexture>() : null;
            return tex != null ? tex.damage : null;
        }

        private static BoatDamage GetWaterDamage(BoatDamageWaterButton button)
        {
            var water = button != null ? button.GetComponent<BoatDamageWater>() : null;
            return water != null ? water.damage : null;
        }

        private static BoatDamage CurrentBoatDamage()
        {
            try
            {
                return GameState.currentBoat != null && GameState.currentBoat.parent != null
                    ? GameState.currentBoat.parent.GetComponent<BoatDamage>()
                    : null;
            }
            catch { return null; }
        }

        private static float ReadOakum(BoatDamage damage) => damage != null ? damage.oakum : 0f;
        private static float ReadWater(BoatDamage damage) => damage != null ? damage.waterLevel : 0f;
    }
}
