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

        private readonly CoopNet _net;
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
        private Quaternion[] _waterWorldRots = System.Array.Empty<Quaternion>();
        private bool[] _hasWaterWorldRot = System.Array.Empty<bool>();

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

        public BoatDamageSync(CoopNet net)
        {
            _net = net;
            Instance = this;
            _pumpSync = new BilgePumpSync(net);
            _fleet = new BoatContexts<BoatDamageSync>((boat, id) => new BoatDamageSync(net, boat, id), c => c.Clear(),
                boat =>
                {
                    BoatDamage damage = FindDamage(boat);
                    Transform waterRoot = WaterScanRoot(boat, damage);
                    long s = BoatLayout.BeginStamp();
                    BoatLayout.AddStamp(ref s, damage);
                    if (boat != null) BoatLayout.AddGroup<BilgePump>(ref s, boat);
                    if (waterRoot != null) BoatLayout.AddGroup<BoatDamageWater>(ref s, waterRoot);
                    return s;
                });
        }

        private BoatDamageSync(CoopNet net, Transform boat, ushort id)
        {
            _net = net; _boundBoat = boat; _boatId = id;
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
                    long age = _net.Clock.ServerTick - _lastRepairTick;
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
            if (!SessionGateway.IsConnected(_net)) return;
            if (_fleet != null)
            {
                _pumpSync.Tick(dt);
                var values = _fleet.Values;
                for (int i = 0; i < values.Count; i++) values[i].Tick(dt);
                return;
            }
            RefreshBoat();

            if (SessionGateway.SimulatesBoat(_net, _boatId)) { _resyncAsked = false; _hasWaterSmoothing = false; SendSnapshot(dt); }
            else if (SessionGateway.DrivesRemoteBoat(_net, _boatId))
            {
                AskResync();
                AdvanceClientWater(dt);
                SyncClientWaterVisuals(dt);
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
            float clamped = Mathf.Clamp01(FiniteOrZero(waterLevel));
            _targetWaterLevel = _clientWaterLevel = _lastAppliedWaterLevel = clamped;
            _hasWaterSmoothing = true;
            _localPumpHoldUntil = Time.unscaledTime + 0.6f;
        }

        public void OnDamageState(BoatDamageStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading || !SessionGateway.IsFromServerOrHost(_net, fromPeer)) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "BoatDamageSync")) c.OnDamageState(msg, fromPeer);
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_net, _boatId)) return;
            bool changed, pose;
            if (!_stateGate.Receive(msg.Revision, msg.Tick, 0, 0, 0, out changed, out pose)) return;
            RefreshBoat();
            if (_damage == null) return;

            float incomingWater = Mathf.Clamp01(FiniteOrZero(msg.WaterLevel));
            if (!_hasWaterSmoothing || Mathf.Abs(incomingWater - _clientWaterLevel) > 0.25f)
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
            _damage.sunk = msg.Sunk;
            SyncClientWaterVisuals();
        }

        private void MarkLocalPumpActivity()
        {
            if (!SessionGateway.DrivesRemoteBoat(_net, _boatId)) return;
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
            float live = Mathf.Clamp01(FiniteOrZero(_damage.waterLevel));
            if (live < _lastAppliedWaterLevel - 1e-5f)
            {
                _clientWaterLevel = live;
                _localPumpHoldUntil = Time.unscaledTime + 0.6f;
                if (_targetWaterLevel > _clientWaterLevel && _targetWaterLevel - _clientWaterLevel < 0.08f)
                    _targetWaterLevel = _clientWaterLevel;
            }
            if (dt > 0f)
            {
                bool holdUp = Time.unscaledTime < _localPumpHoldUntil && _targetWaterLevel > _clientWaterLevel && _targetWaterLevel - _clientWaterLevel < 0.08f;
                if (!holdUp)
                {
                    if (Mathf.Abs(_targetWaterLevel - _clientWaterLevel) > 0.25f)
                        _clientWaterLevel = _targetWaterLevel;
                    else
                        _clientWaterLevel = Mathf.Lerp(_clientWaterLevel, _targetWaterLevel, 1f - Mathf.Exp(-10f * dt));
                }
            }
            _damage.waterLevel = _clientWaterLevel;
            _lastAppliedWaterLevel = _clientWaterLevel;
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
            if (!SessionGateway.DrivesRemoteBoat(_net, _boatId) || !SessionGateway.IsConnected(_net)) return;
            if (amount <= 0.00001f) return;

            if (action == DamageAction.BailWater) MarkLocalPumpActivity();
            SessionGateway.Send(_net, request,
                           LiteNetLib.DeliveryMethod.ReliableOrdered);
            RememberRepair("out " + action + " +" + amount.ToString("0.000"));
        }

        public void OnDamageRequest(DamageRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading) return;
                if (!SessionGateway.SimulatesBoat(_net, msg.BoatIndex) || SessionGateway.SenderNetId(_net, fromPeer) == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "BoatDamageSync")) c.OnDamageRequest(msg, fromPeer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_net, _boatId)) return;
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
        private float _sentWater = float.NaN, _sentHull = float.NaN, _sentOakum = float.NaN, _sentIntake = float.NaN;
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
            if (_hasWaterWorldRot.Length > 0) System.Array.Clear(_hasWaterWorldRot, 0, _hasWaterWorldRot.Length);
        }
        private void AskResync()
        {
            if (_resyncAsked || !GameState.playing || GameState.currentlyLoading) return;
            _resyncAsked = true;
            SessionGateway.Send(_net, new ResyncRequestMsg { BoatIndex = _boatId, Domain = ResyncDomain.Damage }, LiteNetLib.DeliveryMethod.ReliableOrdered);
        }
        /// <summary>The state is sent on change; this often it also goes out unchanged, so a copy
        /// that came apart from the host's for any reason does not stay so.</summary>
        private const float RefreshSeconds = 30f;
        private float _refreshTimer;
        private void SendSnapshot(float dt)
        {
            if (_damage == null) return;

            float timerDt = Runtime.CoopBehaviour.Instance?.Pause?.Settling == true ? Time.unscaledDeltaTime : dt;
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
            bool changed = !_damage.waterLevel.Equals(_sentWater) || !_damage.hullDamage.Equals(_sentHull) ||
                !_damage.oakum.Equals(_sentOakum) || !_damage.waterIntakeChunk.Equals(_sentIntake) || _damage.sunk != _sentSunk;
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
                BoatIndex = _boatId, LayoutHash = _layoutHash, Generation = BoatGenerationBook.Session.Get(_boatId), Revision = _revision, Tick = _net.Clock.ServerTick,
                WaterLevel = _damage.waterLevel, HullDamage = _damage.hullDamage, Oakum = _damage.oakum,
                WaterIntakeChunk = _damage.waterIntakeChunk, Sunk = _damage.sunk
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
            _sentIntake = state.WaterIntakeChunk; _sentSunk = state.Sunk;
            _refreshTimer = 0f;
            SessionGateway.Send(_net, state, reliable ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
        }

        private static BoatDamage FindDamage(Transform boat)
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
                _waterWorldRots = System.Array.Empty<Quaternion>();
                _hasWaterWorldRot = System.Array.Empty<bool>();
                return;
            }

            _damage = FindDamage(boat);
            _pumps = boat.GetComponentsInChildren<BilgePump>(true);
            Transform waterRoot = WaterScanRoot(boat, _damage);
            _waters = waterRoot != null
                ? waterRoot.GetComponentsInChildren<BoatDamageWater>(true)
                : System.Array.Empty<BoatDamageWater>();
            _waterWorldRots = _waters.Length == 0 ? System.Array.Empty<Quaternion>() : new Quaternion[_waters.Length];
            _hasWaterWorldRot = _waters.Length == 0 ? System.Array.Empty<bool>() : new bool[_waters.Length];
            _layoutHash = BoatLayout.Hash(boat, boat.GetComponentsInChildren<BoatDamage>(true), _pumps);

            Plugin.Logger.LogInfo("[BoatDamageSync] Boat changed: damage=" + (_damage != null) +
                                  ", pumps=" + _pumps.Length + ", waters=" + _waters.Length + " ('" + boat.name + "')");
        }

        private void SyncClientWaterVisuals(float dt = 0f)
        {
            if (!SessionGateway.DrivesRemoteBoat(_net, _boatId) || _damage == null || _waters.Length == 0 || !WaterRefsReady) return;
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

                    Vector3 flatForward = Vector3.ProjectOnPlane(waterTransform.forward, Vector3.up);
                    if (flatForward.sqrMagnitude < 1e-6f)
                        flatForward = Vector3.ProjectOnPlane(Vector3.Cross(waterTransform.right, Vector3.up), Vector3.up);
                    if (IsFinite(flatForward) && flatForward.sqrMagnitude >= 1e-6f)
                    {
                        Quaternion targetWorldRot = Quaternion.LookRotation(flatForward.normalized, Vector3.up);
                        if (IsFinite(targetWorldRot))
                        {
                            Quaternion appliedRot = targetWorldRot;
                            if (i < _waterWorldRots.Length)
                            {
                                if (!_hasWaterWorldRot[i])
                                {
                                    _waterWorldRots[i] = targetWorldRot;
                                    _hasWaterWorldRot[i] = true;
                                }
                                else if (dt > 0f)
                                {
                                    float alpha = 1f - Mathf.Exp(-15f * dt);
                                    appliedRot = Quaternion.Slerp(_waterWorldRots[i], targetWorldRot, alpha);
                                    if (!IsFinite(appliedRot)) appliedRot = targetWorldRot;
                                    _waterWorldRots[i] = appliedRot;
                                }
                                else
                                {
                                    appliedRot = _waterWorldRots[i];
                                }
                            }
                            waterTransform.rotation = appliedRot;
                        }
                    }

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

        private static bool IsFinite(Quaternion q)
            => !(float.IsNaN(q.x) || float.IsInfinity(q.x) ||
                 float.IsNaN(q.y) || float.IsInfinity(q.y) ||
                 float.IsNaN(q.z) || float.IsInfinity(q.z) ||
                 float.IsNaN(q.w) || float.IsInfinity(q.w));

        private void RememberRepair(string text)
        {
            _lastRepair = text;
            _lastRepairTick = _net.Clock.ServerTick;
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
            _waterWorldRots = System.Array.Empty<Quaternion>();
            _hasWaterWorldRot = System.Array.Empty<bool>();
            _sendTimer = 0f;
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

        // The game's own leak, rain and drain (BoatDamage.UpdateWaterAndDrag) run on the client's
        // copy too, and the leak only for the boat this machine's player sails: a guest alone on a
        // boat would fill and sink a copy the host keeps dry. The rest of Update (drag, buoyancy,
        // the sinking itself) still runs, from the host's water. No closure: this is every frame.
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
                var prefix = prefixName == null ? null
                    : new HarmonyMethod(typeof(BoatDamagePatches).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic));
                var postfix = postfixName == null ? null
                    : new HarmonyMethod(typeof(BoatDamagePatches).GetMethod(postfixName, BindingFlags.Static | BindingFlags.NonPublic));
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
