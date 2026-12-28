using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Synchronizes rope lengths and the local rotations of booms and rudders. Guests send control adjustments to the host.
    /// Rope length determines reefing, anchor payout and winch crank motion. Wind and physics also affect boom angle,
    /// so the host sends that rotation explicitly. Guests interpolate node rotations and keep the corresponding
    /// rigidbodies kinematic until disconnect. Both peers enumerate controls in the same order on each boat.
    /// </summary>
    public sealed partial class ControlsSync
    {
        public static ControlsSync Instance { get; private set; }
        private struct Node
        {
            public Transform T;     // the moving transform whose local rotation we sync
            public Rigidbody Rb;    // its rigidbody (null = visual-only, e.g. a winch crank)
        }
        private struct SavedBody
        {
            public Rigidbody Body;
            public bool Kinematic;
            public RigidbodyInterpolation Interpolation;
        }

        private readonly Transform _boundBoat;
        private readonly ushort _boatId = BoatLocator.NoBoat;
        private uint _layoutHash;
        private readonly BoatContexts<ControlsSync> _fleet;

        private readonly NetClock _clock;

        private Transform _cachedBoat;
        private RopeController[] _ropes = System.Array.Empty<RopeController>();
        private GPButtonRopeWinch[] _winches = System.Array.Empty<GPButtonRopeWinch>();
        private Node[] _nodes = System.Array.Empty<Node>();

        // Steering wheels on the boat. The rudder each one drives is a HingeJoint, so it's in
        // _nodes and follows the host through the normal rotation sync. A guest holding the
        // wheel gets immediate visual feedback from InputScopePatches.
        private GPButtonSteeringWheel[] _wheels = System.Array.Empty<GPButtonSteeringWheel>();

        // Steering forward (client -> host): the boat steers off the old Rudder, where the wheel's
        // public currentInput drives the rudder hinge spring. We forward that value when the local
        // player turns a wheel; the host applies it so its boat actually turns (BoatSync echoes back).
        private float[] _steerLastSent = System.Array.Empty<float>();
        private float[] _steerHeartbeatAt = System.Array.Empty<float>();
        private const float SteerHeartbeatIntervalSec = 0.10f;
        private float _steerTimer;
        private MethodInfo _miApplyRudder;

        // Diagnostics: steering-rope length + rudder angle, shown in the overlay so we can see
        // the steering channel move on both machines.
        private RopeControllerSteeringWheel _steerRope;
        private RudderNew _rudderNew;
        private Rudder _rudderOld;

        // Client: the host's node rotations and rope lengths by host tick + which rigidbodies we forced kinematic.
        // Follows the hull timeline, with bounded catch-up if hinge packets arrive separately.
        private struct RotSnapshot { public long Tick; public Quaternion[] Rots; public float[] Lengths; }
        private readonly List<RotSnapshot> _rotBuf = new List<RotSnapshot>();
        private readonly Stack<Quaternion[]> _rotPool = new Stack<Quaternion[]>();
        private readonly Stack<float[]> _lenPool = new Stack<float[]>();
        private readonly HingePlayback _hingePlayback = new HingePlayback();
        private const int MaxRotSnapshots = 32;
        /// <summary>How far behind the host clock the client plays node rotations (ms).</summary>
        public float InterpDelayMs = 100f;
        private Quaternion[] _targetRots = System.Array.Empty<Quaternion>();
        private bool _haveTargets;
        private readonly List<SavedBody> _kinematicSaved = new List<SavedBody>();
        private bool _kinematicEnsured;

        // Per-rope capture and acknowledged input; held/pending protection has no timeout.
        private float[] _hostLen = System.Array.Empty<float>();
        private float[] _lastSentLen = System.Array.Empty<float>();
        private bool[] _ropeHostPending = System.Array.Empty<bool>();
        private long[] _ropeAckTick = System.Array.Empty<long>();
        private float[] _remoteTargetLen = System.Array.Empty<float>();
        private bool[] _remoteLenSlew = System.Array.Empty<bool>();
        private uint[] _remoteAckActor = System.Array.Empty<uint>();
        private uint[] _remoteAckRequest = System.Array.Empty<uint>();
        private float[] _hostWheelInput = System.Array.Empty<float>();
        private bool[] _hostWheelLocked = System.Array.Empty<bool>();
        private bool[] _wheelHostPending = System.Array.Empty<bool>();
        private float[] _remoteWheelTarget = System.Array.Empty<float>();
        private float[] _remoteWheelApplied = System.Array.Empty<float>();
        private float[] _remoteWheelLeaseUntil = System.Array.Empty<float>();
        private float _reqTimer;

        private int _lastReqIndex = -1;
        private float _lastReqLength;
        private bool _lastReqHasWinchRotation;
        private bool _lastReqIncoming;
        private long _lastReqTick;

        private float _sendTimer;
        private readonly HashSet<string> _warnedMismatch = new HashSet<string>();
        private long _lastStateTick;

        // Reflection handle to the local interaction pointer (to detect a held control).
        private GoPointer _gp;
        private FieldInfo _fSticky;
        private FieldInfo _fClicked;

        /// <summary>Client request rate (Hz): rope and steering input forwarded to the host.</summary>
        public float ControlHz = 20f;
        /// <summary>Host state rate (Hz). Sent only while something moves; the client interpolates
        /// between snapshots, so the rate sets how closely it follows a quick boom swing.</summary>
        public float StateHz = 20f;

        public int RopeCount { get { if (_fleet == null) return _ropes.Length; int n = 0; foreach (var c in _fleet.Values) n += c.RopeCount; return n; } }
        public int NodeCount { get { if (_fleet == null) return _nodes.Length; int n = 0; foreach (var c in _fleet.Values) n += c.NodeCount; return n; } }
        public int WinchCount { get { if (_fleet == null) return _winches.Length; int n = 0; foreach (var c in _fleet.Values) n += c.WinchCount; return n; } }

        /// <summary>Steering readout: wheels found, steering-rope length, rudder angle. Compare host vs client.</summary>
        public string SteeringText
        {
            get
            {

                if (_fleet != null) return _fleet.Describe(c => "boat " + c._boatId + ": " + c.SteeringText);
                if (_wheels.Length == 0) return "no wheel";
                string len = _steerRope != null ? _steerRope.currentLength.ToString("0.000") : "—";
                string ang = RudderAngleText();
                return _wheels.Length + " pcs len=" + len + " angle=" + ang;
            }
        }

        public string LastControlRequestText
        {
            get
            {

                if (_fleet != null) return _fleet.Describe(c => "boat " + c._boatId + ": " + c.LastControlRequestText);
                if (_lastReqIndex < 0) return "—";
                long age = _clock.ServerTick - _lastReqTick;
                if (age < 0) age = 0;
                string dir = _lastReqIncoming ? "in" : "out";
                string rot = _lastReqHasWinchRotation ? "+handle" : "no handle";
                return dir + " #" + _lastReqIndex + " len=" + _lastReqLength.ToString("0.00") + " " + rot + " " + age + "ms";
            }
        }

        public ControlsSync(NetClock clock)
        {
            _clock = clock ?? throw new System.ArgumentNullException(nameof(clock));
            Instance = this;

            _fleet = new BoatContexts<ControlsSync>((boat, id) => new ControlsSync(_clock, boat, id) { InterpDelayMs = InterpDelayMs }, c => c.Clear(),
                boat =>
                {
                    long s = BoatLayout.BeginStamp();
                    AddControlsStamp<RopeController>(ref s, boat);
                    AddBoatHingesStamp(ref s, boat);
                    AddControlsStamp<GPButtonSteeringWheel>(ref s, boat);
                    AddControlsStamp<GPButtonRopeWinch>(ref s, boat);
                    return s;
                });
        }

        private ControlsSync(NetClock clock, Transform boat, ushort id)
        {
            _clock = clock ?? throw new System.ArgumentNullException(nameof(clock)); _boundBoat = boat; _boatId = id;
            RefreshNodes();
        }

        // currentAngle is non-public on both rudder types — read it reflectively for the readout.
        private FieldInfo _fRudderNewAngle, _fRudderOldAngle;
        private string RudderAngleText()
        {
            try
            {
                if (_rudderNew != null)
                {
                    if (_fRudderNewAngle == null)
                        _fRudderNewAngle = typeof(RudderNew).GetField("currentAngle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fRudderNewAngle != null) return ((float)_fRudderNewAngle.GetValue(_rudderNew)).ToString("0.0");
                }
                if (_rudderOld != null)
                {
                    if (_fRudderOldAngle == null)
                        _fRudderOldAngle = typeof(Rudder).GetField("currentAngle", BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (_fRudderOldAngle != null) return ((float)_fRudderOldAngle.GetValue(_rudderOld)).ToString("0.0");
                }
            }
            catch { }
            return "—";
        }

        // Host: capture and broadcast lengths + node rotations

        public void Tick(float dt)
        {
            if (!SessionGateway.IsConnected()) return;
            if (_fleet != null) { foreach (var c in _fleet.Values) c.Tick(dt); return; }
            if (!SessionGateway.SimulatesBoat(_boatId) || BoatSync.IsHandoverAwaitingSnapshot(_boatId)) return;
            _hasRemoteControlsBaseline = false;
            _resyncAttempts = 0;
            if (_kinematicSaved.Count > 0 || _kinematicEnsured) RestoreKinematic();

            RefreshNodes();
            var heldBtn = HeldButton();
            SlewRemoteRopeLengths(dt, heldBtn);
            SlewRemoteWheels(dt);
            // Before the send decisions: a crank follows the local length changes of the whole frame.
            DriveCranks(dt, heldBtn);
            if (_ropes.Length == 0 && _nodes.Length == 0 && _wheels.Length == 0) return;

            if (heldBtn != null && BoatLocator.IsAboard(heldBtn.transform, _boundBoat))
                _controlsActiveUntil = Time.unscaledTime + ControlStreamPolicy.ControlTailSec;

            if (_replyOwed)
            {
                _replyTimer += Time.unscaledDeltaTime;
                if (_replyTimer >= ReplyInterval)
                {
                    _replyOwed = false; _replyTimer = 0f;
                    SendState(null, false, true);
                    return;
                }
            }

            float interval = 1f / Mathf.Max(1f, StateHz);
            _sendTimer += dt;
            if (_sendTimer < interval) return;
            _sendTimer %= interval;

            SendState(null, false, periodic: true);
        }

        // Client: receive

        private ControlStateMsg _scratchState;

        private ControlStateMsg PrepareScratchState()
        {
            var s = _scratchState ?? (_scratchState = new ControlStateMsg());
            if (s.WheelInputs == null || s.WheelInputs.Length != _wheels.Length) s.WheelInputs = new float[_wheels.Length];
            if (s.Lengths == null || s.Lengths.Length != _ropes.Length) s.Lengths = new float[_ropes.Length];
            if (s.Rotations == null || s.Rotations.Length != _nodes.Length) s.Rotations = new Quaternion[_nodes.Length];
            if (s.WheelLocks == null || s.WheelLocks.Length != _wheels.Length) s.WheelLocks = new bool[_wheels.Length];
            if (s.RopeEpochs == null || s.RopeEpochs.Length != _ropes.Length) s.RopeEpochs = new ControlEpoch[_ropes.Length];
            if (s.WheelEpochs == null || s.WheelEpochs.Length != _wheels.Length) s.WheelEpochs = new ControlEpoch[_wheels.Length];
            return s;
        }

        private void SendState(LiteNetLib.NetPeer peer, bool reconcile, bool reliable = false, bool periodic = false)
        {
            var state = PrepareScratchState();
            var inputs = state.WheelInputs;
            for (int i = 0; i < inputs.Length; i++) inputs[i] = _wheels[i] != null ? _wheels[i].currentInput : 0f;
            var lens = state.Lengths;
            for (int i = 0; i < _ropes.Length; i++)
            {
                var rc = _ropes[i];
                lens[i] = rc == null ? 0f : rc.currentLength;
            }

            var rots = state.Rotations;
            for (int i = 0; i < _nodes.Length; i++)
                rots[i] = _nodes[i].T != null ? _nodes[i].T.localRotation : Quaternion.identity;

            var locks = state.WheelLocks;
            var ropeEpochs = state.RopeEpochs; var wheelEpochs = state.WheelEpochs;
            for (int i = 0; i < ropeEpochs.Length; i++) ropeEpochs[i] = _ropeTracks[i].Capture(lens[i]);
            for (int i = 0; i < wheelEpochs.Length; i++) { locks[i] = _wheels[i] != null && Locked(_wheels[i]); wheelEpochs[i] = _wheelTracks[i].Capture(inputs[i], locks[i]); }
            state.BoatIndex = _boatId; state.LayoutHash = _layoutHash; state.Generation = 0; state.Tick = _clock.ServerTick; state.Reconcile = reconcile;
            if (peer != null) { SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered); return; }

            float unscaledNow = Time.unscaledTime;
            float maxStepDeg = (_havePrevTickRots && _prevTickRots.Length == rots.Length)
                ? MaxRotationDeltaDeg(_prevTickRots, rots)
                : 0f;
            if (_prevTickRots.Length != rots.Length)
                _prevTickRots = rots.Length == 0 ? System.Array.Empty<Quaternion>() : new Quaternion[rots.Length];
            if (rots.Length > 0) System.Array.Copy(rots, _prevTickRots, rots.Length);
            _havePrevTickRots = true;
            if (periodic)
            {
                bool hasSent = _sentState != null;
                bool inputsOrEpochs = InputsOrEpochsDiffer(_sentState, state);
                if (inputsOrEpochs)
                    _controlsActiveUntil = unscaledNow + ControlStreamPolicy.ControlTailSec;
                bool inControlTail = unscaledNow <= _controlsActiveUntil;
                float maxDeltaFromSentDeg = (hasSent && _sentState.Rotations != null && _sentState.Rotations.Length == rots.Length)
                    ? MaxRotationDeltaDeg(_sentState.Rotations, rots)
                    : (rots.Length > 0 ? 180f : 0f);
                EvaluateControlActivity(out bool isCrewed, out bool anyPlayerNear);
                float sinceEval = _lastHingeEvalAt > 0f ? unscaledNow - _lastHingeEvalAt : ControlStreamPolicy.NearbyUncrewedIntervalSec;
                bool shouldSend = ControlStreamPolicy.EvaluatePeriodic(
                    hasSentState: hasSent,
                    inputsOrEpochsChanged: inputsOrEpochs,
                    inControlTail: inControlTail,
                    isCrewed: isCrewed,
                    anyPlayerNear: anyPlayerNear,
                    maxDeltaFromSentDeg: maxDeltaFromSentDeg,
                    maxStepDeg: maxStepDeg,
                    timeSinceLastHingeEvalSec: sinceEval,
                    hingesMoving: ref _hingesMoving,
                    out bool deferHingeOnlyEval);
                if (deferHingeOnlyEval) return;
                _lastHingeEvalAt = unscaledNow;

                var mode = _stream.Next(shouldSend);
                if (mode == StreamSend.None) return;
                reliable = mode == StreamSend.Reliable;
            }
            else
            {
                _controlsActiveUntil = unscaledNow + ControlStreamPolicy.ControlTailSec;
                _hingesMoving = true;
                _lastHingeEvalAt = unscaledNow;
                if (_controlsActiveUntil > unscaledNow)
                    _stream.MarkSentActive();
                else
                    _stream.Sent(reliable);
            }
            // Swap scratch and sent buffers so _sentState retains the transmitted values with zero allocations.
            _scratchState = _sentState;
            _sentState = state;
            SessionGateway.Send(state, reliable ? LiteNetLib.DeliveryMethod.ReliableOrdered : LiteNetLib.DeliveryMethod.Unreliable);
        }

        public void OnControlState(ControlStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!GameState.playing || GameState.currentlyLoading || !SessionGateway.IsFromServer(fromPeer)) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "ControlsSync")) c.OnControlState(msg, fromPeer);
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_boatId))
            {
                _hasRemoteControlsBaseline = false;
                _resyncAttempts = 0;
                return;
            }

            RefreshNodes();

            bool freshPose = msg.Tick >= _lastStateTick;
            if (freshPose) _lastStateTick = msg.Tick;
            var held = HeldButton();
            uint myNetId = SessionGateway.LocalNetId();
            // Each part applies on its own: a count mismatch in one must not stop the others.
            bool ropesMatch = msg.Lengths.Length == _ropes.Length && msg.RopeEpochs.Length == _ropes.Length;
            bool wheelsMatch = msg.WheelInputs.Length == _wheels.Length && msg.WheelLocks.Length == _wheels.Length && msg.WheelEpochs.Length == _wheels.Length;
            if (wheelsMatch)
            {
                for (int i = 0; i < _wheels.Length; i++)
                {
                    var wheel = _wheels[i];
                    if (wheel == null || _wheelDirty[i]) continue;
                    uint pendingBefore = _wheelTracks[i].Gate.PendingRequest;
                    if (!_wheelTracks[i].Receive(msg.WheelEpochs[i], msg.Tick, myNetId)) continue;
                    if (pendingBefore != 0 || !_wheelTracks[i].Gate.Pending)
                        _wheelSentUnreliable[i] = false;
                    _hostWheelInput[i] = msg.WheelInputs[i];
                    _hostWheelLocked[i] = msg.WheelLocks[i];
                    if (HasLocalWheelControl(wheel))
                    {
                        _wheelHostPending[i] = true;
                    }
                    else
                    {
                        _wheelHostPending[i] = false;
                        ApplyWheel(wheel, msg.WheelInputs[i], msg.WheelLocks[i]);
                    }
                }
            }
            else WarnMismatch("wheels", msg.WheelInputs.Length, _wheels.Length);

            // Held controls and unsent/pending input retain local state until the latest acknowledgement.
            if (_ropes.Length > 0 || msg.Lengths.Length > 0)
            {
                if (!ropesMatch)
                {
                    WarnMismatch("ropes", msg.Lengths.Length, _ropes.Length);
                }
                else
                {
                    for (int i = 0; i < _ropes.Length; i++)
                    {
                        var rc = _ropes[i];
                        if (rc == null) continue;
                        if (_ropeDirty[i]) continue;
                        uint pendingBefore = _ropeTracks[i].Gate.PendingRequest;
                        if (!_ropeTracks[i].Receive(msg.RopeEpochs[i], msg.Tick, myNetId)) continue;
                        if (pendingBefore != 0 || !_ropeTracks[i].Gate.Pending)
                            _ropeSentUnreliable[i] = false;
                        if (pendingBefore != 0 && !_ropeTracks[i].Gate.Pending)
                            _ropeAckTick[i] = freshPose ? msg.Tick : 0L;
                        _hostLen[i] = msg.Lengths[i];
                        if (IsLocalRopeHeld(rc, held))
                        {
                            // PreserveRope protects an anchor carry/drop owned by AnchorSync; do not
                            // queue a stale pre-drop host length to overwrite its reply on release.
                            if (rc is RopeControllerAnchor anchorRope && (AnchorSync.Instance?.PreserveRope(anchorRope) ?? false))
                                _ropeHostPending[i] = false;
                            else
                                _ropeHostPending[i] = true;
                        }
                        else
                        {
                            _ropeHostPending[i] = false;
                        }
                    }
                }
            }

            // Node rotations and rope lengths are buffered together and interpolated in ApplyClient for smoothness.
            bool nodesMatch = msg.Rotations.Length == _nodes.Length;
            if (freshPose && ropesMatch && wheelsMatch && nodesMatch && _layoutHash == msg.LayoutHash)
                _hasRemoteControlsBaseline = true;
            if (!nodesMatch && (_nodes.Length > 0 || msg.Rotations.Length > 0))
                WarnMismatch("nodes", msg.Rotations.Length, _nodes.Length);

            if (freshPose && (_nodes.Length > 0 || msg.Rotations.Length > 0 || _ropes.Length > 0 || msg.Lengths.Length > 0))
            {
                if (nodesMatch)
                {
                    if (_nodes.Length > 0) EnsureKinematic();
                    float[] lens = ropesMatch ? msg.Lengths : System.Array.Empty<float>();
                    PushRotations(msg.Tick, msg.Rotations, lens);
                    _targetRots = _rotBuf.Count > 0 ? _rotBuf[_rotBuf.Count - 1].Rots : System.Array.Empty<Quaternion>();
                    _haveTargets = _nodes.Length > 0 && _targetRots.Length > 0;
                }
            }
        }

        /// <summary>
        /// Client per-frame: (1) forward any rope the local player just adjusted to the
        /// host as a request, and (2) smoothly drive each node toward its latest
        /// target rotation.
        /// </summary>
        public void ApplyClient(float dt)
        {
            if (!SessionGateway.IsConnected()) return;
            if (_fleet != null) { foreach (var c in _fleet.Values) c.ApplyClient(dt); return; }
            if (!SessionGateway.DrivesRemoteBoat(_boatId))
            {
                _hasRemoteControlsBaseline = false;
                _resyncAttempts = 0;
                return;
            }

            AskResync();
            GoPointerButton heldBtn = HeldButton();
            ForwardLocalRopeChanges(dt, heldBtn);

            // Steering: forward the wheel's input to the host while the local player turns it.
            // We do NOT drive the rudder locally — the host steers authoritatively and its rudder
            // angle comes back through the node-rotation sync below.
            ForwardSteering(dt, heldBtn);

            bool anyGrabbed = false;
            for (int i = 0; i < _winches.Length; i++)
            {
                if (WinchHeld(_winches[i])) { anyGrabbed = true; break; }
            }

            if (_rotBuf.Count > 0)
            {
                // Every moving hinge (booms + rudder) and unheld rope follows the host's timeline —
                // including the rudder of a wheel the local player is holding, so they see the real steering result.
                double localNow = _clock.LocalTimeMs;
                double serverNow = localNow + _clock.OffsetMs;
                double renderTick = serverNow - InterpDelayMs;
                var boats = Runtime.CoopBehaviour.Instance?.Boats;
                if (boats != null && boats.TryGetRenderTick(_boatId, out double hullTick))
                    renderTick = System.Math.Min(hullTick, serverNow - InterpDelayMs);
                renderTick = _hingePlayback.AdvanceExact(renderTick, _rotBuf[_rotBuf.Count - 1].Tick, localNow);
                if (PickRotations(renderTick, out Quaternion[] from, out Quaternion[] to,
                    out float[] fromLens, out float[] toLens, out float alpha))
                {
                    ApplyInterpolatedRopes(heldBtn, anyGrabbed, renderTick, fromLens, toLens, alpha);
                    if (_haveTargets && _nodes.Length > 0 && _targetRots.Length == _nodes.Length)
                    {
                        for (int i = 0; i < _nodes.Length; i++)
                        {
                            var tr = _nodes[i].T;
                            if (tr == null || i >= from.Length || i >= to.Length) continue;
                            tr.localRotation = Quaternion.Slerp(from[i], to[i], alpha);
                        }
                    }
                }
            }
            else if (_ropes.Length > 0 && _hostLen.Length == _ropes.Length)
            {
                ApplyFallbackHostRopes(heldBtn, anyGrabbed);
            }

            // Lengths received/interpolated this frame are applied; the cranks they imply move before rendering.
            DriveCranks(dt, heldBtn);
        }

        private void ApplyInterpolatedRopes(
            GoPointerButton heldBtn, bool anyGrabbed, double renderTick,
            float[] fromLens, float[] toLens, float alpha)
        {
            if (_ropes.Length == 0 || _hostLen.Length != _ropes.Length) return;
            for (int i = 0; i < _ropes.Length; i++)
            {
                var rc = _ropes[i];
                if (rc == null) continue;
                if (IsLocalRopeHeld(rc, heldBtn, anyGrabbed)) continue;
                if (_ropeDirty[i] || _ropeSentUnreliable[i] || _ropeTracks[i].Gate.Pending || _ropeHostPending[i]) continue;
                if (i < _ropeAckTick.Length && _ropeAckTick[i] != 0)
                {
                    if (renderTick < _ropeAckTick[i]) continue;
                    _ropeAckTick[i] = 0;
                }

                float targetLen = (fromLens != null && toLens != null &&
                    i < fromLens.Length && i < toLens.Length)
                    ? Mathf.Lerp(fromLens[i], toLens[i], alpha)
                    : _hostLen[i];

                _lastSentLen[i] = targetLen;
                ApplyReplicatedRopeLength(rc, targetLen);
            }
        }

        private void ApplyFallbackHostRopes(GoPointerButton heldBtn, bool anyGrabbed)
        {
            for (int i = 0; i < _ropes.Length; i++)
            {
                var rc = _ropes[i];
                if (rc == null) continue;
                if (IsLocalRopeHeld(rc, heldBtn, anyGrabbed)) continue;
                if (_ropeDirty[i] || _ropeSentUnreliable[i] || _ropeTracks[i].Gate.Pending || _ropeHostPending[i]) continue;
                _lastSentLen[i] = _hostLen[i];
                ApplyReplicatedRopeLength(rc, _hostLen[i]);
            }
        }

        internal static void ApplyReplicatedRopeLength(RopeController rope, float length)
        {
            if (!rope.currentLength.Equals(length))
            {
                rope.currentLength = length;
                rope.changed = true;
            }
            if (rope is RopeControllerSailReef reef && reef.sail != null &&
                (!GameState.currentShipyard || reef.sail.IsInstalled()))
            {
                // Vanilla applies this only when its private lastLength changes. A replicated
                // length can match lastLength even though a newly loaded sail is fully deployed.
                float unroll = reef.reverseReefing ? 1f - length : length;
                reef.sail.currentUnroll = unroll <= 0.001f ? 0f : Mathf.Clamp01(unroll);
            }
        }

        private Quaternion[] RentRots(int length)
        {
            while (_rotPool.Count > 0)
            {
                var pooled = _rotPool.Pop();
                if (pooled.Length == length) return pooled;
            }
            return length == 0 ? System.Array.Empty<Quaternion>() : new Quaternion[length];
        }

        private void ReleaseRots(Quaternion[] rots)
        {
            if (rots != null && rots.Length > 0 && _rotPool.Count < 64) _rotPool.Push(rots);
        }

        private float[] RentLens(int length)
        {
            while (_lenPool.Count > 0)
            {
                var pooled = _lenPool.Pop();
                if (pooled.Length == length) return pooled;
            }
            return length == 0 ? System.Array.Empty<float>() : new float[length];
        }

        private void ReleaseLens(float[] lens)
        {
            if (lens != null && lens.Length > 0 && _lenPool.Count < 64) _lenPool.Push(lens);
        }

        private void ClearRotBuf()
        {
            for (int i = 0; i < _rotBuf.Count; i++)
            {
                ReleaseRots(_rotBuf[i].Rots);
                ReleaseLens(_rotBuf[i].Lengths);
            }
            _rotBuf.Clear();
        }

        private void PushRotations(long tick, Quaternion[] rots, float[] lens)
        {
            if (rots == null) return;
            float[] srcLens = lens ?? System.Array.Empty<float>();
            if (_rotBuf.Count > 0)
            {
                var last = _rotBuf[_rotBuf.Count - 1];
                if (tick < last.Tick) return;
                if (tick == last.Tick)
                {
                    Quaternion[] nextRots = last.Rots;
                    if (nextRots != null && nextRots.Length == rots.Length)
                    {
                        if (rots.Length > 0) System.Array.Copy(rots, nextRots, rots.Length);
                    }
                    else
                    {
                        ReleaseRots(nextRots);
                        nextRots = RentRots(rots.Length);
                        if (rots.Length > 0) System.Array.Copy(rots, nextRots, rots.Length);
                    }

                    float[] nextLens = last.Lengths;
                    if (nextLens != null && nextLens.Length == srcLens.Length)
                    {
                        if (srcLens.Length > 0) System.Array.Copy(srcLens, nextLens, srcLens.Length);
                    }
                    else
                    {
                        ReleaseLens(nextLens);
                        nextLens = RentLens(srcLens.Length);
                        if (srcLens.Length > 0) System.Array.Copy(srcLens, nextLens, srcLens.Length);
                    }

                    _rotBuf[_rotBuf.Count - 1] = new RotSnapshot { Tick = tick, Rots = nextRots, Lengths = nextLens };
                    return;
                }
                // After an idle interval, start from the resting snapshot one step back unless this
                // is a short slow trim (<= 1000 ms, small rot & rope delta) — interpolate across [last.Tick, tick].
                long step = (long)(1000f / Mathf.Max(1f, StateHz));
                long gap = tick - last.Tick;
                bool resting = gap > 3 * step && WasResting();
                bool insertRest = gap > 1000 || (resting && !IsSmallSlowTrim(last.Rots, rots, last.Lengths, srcLens));
                if (insertRest)
                {
                    long restEnd = tick - (resting ? step : System.Math.Max(step, 150));
                    int rLen = last.Rots != null ? last.Rots.Length : 0;
                    var restCopy = RentRots(rLen);
                    if (rLen > 0) System.Array.Copy(last.Rots, restCopy, rLen);
                    int lLen = last.Lengths != null ? last.Lengths.Length : 0;
                    var restLens = RentLens(lLen);
                    if (lLen > 0) System.Array.Copy(last.Lengths, restLens, lLen);
                    _rotBuf.Add(new RotSnapshot { Tick = restEnd, Rots = restCopy, Lengths = restLens });
                    _hingePlayback.MarkRest(last.Tick, restEnd);
                }
            }
            var next = RentRots(rots.Length);
            if (rots.Length > 0) System.Array.Copy(rots, next, rots.Length);
            var nextL = RentLens(srcLens.Length);
            if (srcLens.Length > 0) System.Array.Copy(srcLens, nextL, srcLens.Length);
            _rotBuf.Add(new RotSnapshot { Tick = tick, Rots = next, Lengths = nextL });
            while (_rotBuf.Count > MaxRotSnapshots)
            {
                ReleaseRots(_rotBuf[0].Rots);
                ReleaseLens(_rotBuf[0].Lengths);
                _rotBuf.RemoveAt(0);
            }
        }

        private static bool IsSmallSlowTrim(Quaternion[] prevRots, Quaternion[] nextRots, float[] prevLens, float[] nextLens)
        {
            if (prevRots != null && nextRots != null && prevRots.Length == nextRots.Length)
            {
                for (int i = 0; i < nextRots.Length; i++)
                    if (Quaternion.Angle(prevRots[i], nextRots[i]) > 2.5f) return false;
            }
            else if (prevRots != null && nextRots != null && prevRots.Length != nextRots.Length)
            {
                return false;
            }

            if (prevLens != null && nextLens != null && prevLens.Length == nextLens.Length)
            {
                for (int i = 0; i < nextLens.Length; i++)
                    if (Mathf.Abs(prevLens[i] - nextLens[i]) > 0.04f) return false;
            }
            else if (prevLens != null && nextLens != null && prevLens.Length != nextLens.Length)
            {
                return false;
            }

            return true;
        }

        private bool WasResting()
        {
            if (_rotBuf.Count < 2) return false;
            var previous = _rotBuf[_rotBuf.Count - 2].Rots;
            var latest = _rotBuf[_rotBuf.Count - 1].Rots;
            if (previous == null || latest == null || previous.Length != latest.Length) return false;
            for (int i = 0; i < latest.Length; i++)
                if (Quaternion.Angle(previous[i], latest[i]) > 0.3f) return false;
            var prevLens = _rotBuf[_rotBuf.Count - 2].Lengths;
            var latestLens = _rotBuf[_rotBuf.Count - 1].Lengths;
            if (prevLens != null && latestLens != null && prevLens.Length == latestLens.Length)
            {
                for (int i = 0; i < latestLens.Length; i++)
                    if (Mathf.Abs(prevLens[i] - latestLens[i]) > 1e-3f) return false;
            }
            return true;
        }

        /// <summary>The two snapshots around <paramref name="renderTick"/>; before the first or after
        /// the last it holds that one (no extrapolation: a hinge does not overshoot the host).</summary>
        private bool PickRotations(
            double renderTick,
            out Quaternion[] from, out Quaternion[] to,
            out float[] fromLens, out float[] toLens,
            out float alpha)
        {
            from = to = null; fromLens = toLens = null; alpha = 0f;
            int n = _rotBuf.Count;
            if (n == 0) return false;
            if (renderTick <= _rotBuf[0].Tick)
            {
                from = to = _rotBuf[0].Rots;
                fromLens = toLens = _rotBuf[0].Lengths;
                return true;
            }
            if (renderTick >= _rotBuf[n - 1].Tick)
            {
                from = to = _rotBuf[n - 1].Rots;
                fromLens = toLens = _rotBuf[n - 1].Lengths;
                return true;
            }
            for (int i = 0; i < n - 1; i++)
            {
                var a = _rotBuf[i]; var b = _rotBuf[i + 1];
                if (renderTick > b.Tick) continue;
                // Older snapshots are no longer needed; keep the pair being played.
                if (i > 0)
                {
                    for (int k = 0; k < i; k++)
                    {
                        ReleaseRots(_rotBuf[k].Rots);
                        ReleaseLens(_rotBuf[k].Lengths);
                    }
                    _rotBuf.RemoveRange(0, i);
                }
                long span = b.Tick - a.Tick;
                alpha = span > 0 ? Mathf.Clamp01((float)((renderTick - a.Tick) / span)) : 1f;
                from = a.Rots; to = b.Rots;
                fromLens = a.Lengths; toLens = b.Lengths;
                return true;
            }
            from = to = _rotBuf[n - 1].Rots;
            fromLens = toLens = _rotBuf[n - 1].Lengths;
            return true;
        }

        /// <summary>
        /// Client: while the local player turns a wheel, forward its <c>currentInput</c> to the
        /// host (throttled, on change). The host drives the rudder from this so its boat turns.
        /// </summary>
        private void ForwardSteering(float dt, GoPointerButton heldBtn)
        {
            // Apply host wheel updates that arrived while the local player held the wheel without turning it.
            for (int idx = 0; idx < _wheels.Length; idx++)
            {
                var wheel = _wheels[idx];
                if (wheel == null || !_wheelHostPending[idx]) continue;
                if (_wheelDirty[idx] || _wheelSentUnreliable[idx] || _wheelTracks[idx].Gate.Pending) { _wheelHostPending[idx] = false; continue; }
                if (HasLocalWheelControl(wheel)) continue;
                _wheelHostPending[idx] = false;
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    ApplyWheel(wheel, _hostWheelInput[idx], _hostWheelLocked[idx]);
            }

            _steerTimer += dt;
            float interval = 1f / Mathf.Max(1f, ControlHz);
            bool sendWindow = _steerTimer >= interval;
            if (sendWindow) _steerTimer %= interval;

            float unscaledNow = Time.unscaledTime;
            for (int idx = 0; idx < _wheels.Length; idx++)
            {
                var wheel = _wheels[idx];
                if (wheel == null) continue;
                bool heldNow = WheelHeld(wheel);
                if (!heldNow && idx < _steerHeartbeatAt.Length) _steerHeartbeatAt[idx] = 0f;
                bool needReleaseFlush = !heldNow && (_wheelDirty[idx] || _wheelSentUnreliable[idx]);
                bool needDirtySend = sendWindow && _wheelDirty[idx];
                bool needHeartbeat = heldNow && !_wheelDirty[idx] && idx < _steerHeartbeatAt.Length && unscaledNow >= _steerHeartbeatAt[idx];
                if (!needReleaseFlush && !needDirtySend && !needHeartbeat) continue;
                if (!DedicatedBoatAccess.CanUseBoat(wheel, notify: false))
                {
                    _wheelDirty[idx] = false;
                    _wheelSentUnreliable[idx] = false;
                    continue;
                }

                bool useUnreliable = heldNow && SessionGateway.CanSendUnreliable();
                float input = (needDirtySend || needReleaseFlush) ? _wheelInput[idx] : wheel.currentInput;
                _wheelInput[idx] = input;
                _wheelHostPending[idx] = false;
                uint requestId = (needDirtySend || needReleaseFlush)
                    ? Request(_wheelTracks[idx])
                    : SessionCounters.NextRequest();
                SessionGateway.Send(new SteerRequestMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = (ushort)idx,
                    Input = input, RequestId = requestId },
                    useUnreliable ? LiteNetLib.DeliveryMethod.Unreliable : LiteNetLib.DeliveryMethod.ReliableOrdered);
                _wheelSentUnreliable[idx] = useUnreliable;
                _steerLastSent[idx] = input; _wheelDirty[idx] = false;
                if (heldNow && idx < _steerHeartbeatAt.Length)
                    _steerHeartbeatAt[idx] = unscaledNow + SteerHeartbeatIntervalSec;
            }
        }

        /// <summary>Host: apply a client's wheel input — slew it smoothly and re-run the rudder rotation.</summary>
        public void OnSteerRequest(SteerRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!SessionGateway.IsConnected() || !GameState.playing || GameState.currentlyLoading) return;
                if (SessionGateway.SenderNetId() == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "ControlsSync")) c.OnSteerRequest(msg, fromPeer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_boatId) || BoatSync.IsHandoverAwaitingSnapshot(_boatId)) return;
            RefreshNodes();
            int i = msg.Index;
            if (i < 0 || i >= _wheels.Length) return;
            var wheel = _wheels[i];
            if (wheel == null) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0 || !_wheelTracks[i].Requests.Accept(actor, msg.RequestId, false)) return;
            try
            {
                if (Locked(wheel))
                {
                    if (i < _remoteWheelLeaseUntil.Length) _remoteWheelLeaseUntil[i] = 0f;
                    _wheelTracks[i].Acknowledge(actor, msg.RequestId);
                    _replyOwed = true;
                    return;
                }
                if (!HasLocalWheelControl(wheel))
                {
                    float now = Time.unscaledTime;
                    if (now > _remoteWheelLeaseUntil[i])
                        _remoteWheelApplied[i] = wheel.currentInput;
                    _remoteWheelTarget[i] = msg.Input;
                    _remoteWheelLeaseUntil[i] = now + 0.25f;
                }
                _wheelTracks[i].Acknowledge(actor, msg.RequestId);
                _replyOwed = true;
                _controlsActiveUntil = Time.unscaledTime + ControlStreamPolicy.ControlTailSec;
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[ControlsSync] ApplyRudderRotation failed: " + e.Message);
            }
        }

        private void SlewRemoteWheels(float dt)
        {
            if (_remoteWheelLeaseUntil.Length != _wheels.Length) return;
            float now = Time.unscaledTime;
            float alpha = dt > 0f ? (1f - Mathf.Exp(-24f * dt)) : 0f;
            for (int i = 0; i < _wheels.Length; i++)
            {
                var wheel = _wheels[i];
                if (wheel == null) continue;
                if (Locked(wheel) || now > _remoteWheelLeaseUntil[i] || HasLocalWheelControl(wheel))
                {
                    _remoteWheelLeaseUntil[i] = 0f;
                    continue;
                }
                if (alpha <= 0f) continue;
                float target = _remoteWheelTarget[i];
                float diff = target - wheel.currentInput;
                float next = Mathf.Abs(diff) <= 0.05f ? target : wheel.currentInput + diff * alpha;
                _remoteWheelApplied[i] = next;
                ApplyWheel(wheel, next, false);
                float activeUntil = now + ControlStreamPolicy.ControlTailSec;
                if (activeUntil > _controlsActiveUntil)
                    _controlsActiveUntil = activeUntil;
            }
        }

        internal static bool HasLocalWheelControl(GPButtonSteeringWheel wheel)
            => WheelHeld(wheel) && DedicatedBoatAccess.CanUseBoat(wheel, notify: false);

        internal bool TryGetActiveRemoteWheelInput(GPButtonSteeringWheel wheel, out float targetInput)
        {
            targetInput = 0f;
            if (wheel == null || !SessionGateway.IsGameplayConnected()) return false;
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values)
                    if (c.TryGetActiveRemoteWheelInput(wheel, out targetInput))
                        return true;
                return false;
            }
            if (!SessionGateway.SimulatesBoat(_boatId)) return false;
            int i = System.Array.IndexOf(_wheels, wheel);
            if (i < 0 || i >= _remoteWheelLeaseUntil.Length) return false;
            if (Locked(wheel) || Time.unscaledTime > _remoteWheelLeaseUntil[i]) return false;
            targetInput = _remoteWheelApplied[i];
            return true;
        }

        private static readonly HarmonyLib.AccessTools.FieldRef<GoPointer, GoPointerButton> StickyButtonRef =
            InitControlsFieldRef<GoPointer, GoPointerButton>("stickyClickedButton");
        private static readonly HarmonyLib.AccessTools.FieldRef<GoPointer, GoPointerButton> ClickedButtonRef =
            InitControlsFieldRef<GoPointer, GoPointerButton>("clickedButton");

        /// <summary>The local player's sticky or actively clicked control, or null.</summary>
        private GoPointerButton HeldButton()
        {
            try
            {
                if (_gp == null) _gp = Object.FindObjectOfType<GoPointer>();
                if (_gp == null) return null;
                GoPointerButton sticky;
                if (StickyButtonRef != null) sticky = StickyButtonRef(_gp);
                else
                {
                    if (_fSticky == null)
                        _fSticky = typeof(GoPointer).GetField("stickyClickedButton", BindingFlags.NonPublic | BindingFlags.Instance);
                    sticky = _fSticky?.GetValue(_gp) as GoPointerButton;
                }
                if (sticky != null) return sticky;
                GoPointerButton clicked;
                if (ClickedButtonRef != null) clicked = ClickedButtonRef(_gp);
                else
                {
                    if (_fClicked == null)
                        _fClicked = typeof(GoPointer).GetField("clickedButton", BindingFlags.NonPublic | BindingFlags.Instance);
                    clicked = _fClicked?.GetValue(_gp) as GoPointerButton;
                }
                // GoPointer assigns clickedButton before Click; a denied Click is not a grab.
                return clicked != null && clicked.IsCliked() ? clicked : null;
            }
            catch { return null; }
        }

        /// <summary>
        /// Actual grabbed input or a DeltaToLength hook marks a rope dirty. A dirty final
        /// value remains queued after quick-release; unrelated world divergence is not input.
        /// </summary>
        private void ForwardLocalRopeChanges(float dt, GoPointerButton held)
        {
            if (_ropes.Length == 0 || _hostLen.Length != _ropes.Length) return;

            bool anyGrabbed = false;
            for (int i = 0; i < _winches.Length; i++)
            {
                var w = _winches[i];
                if (WinchHeld(w)) { anyGrabbed = true; break; }
            }

            // Throttle intermediate held requests; release flushes reliably immediately.
            _reqTimer += dt;
            float interval = 1f / Mathf.Max(1f, ControlHz);
            bool sendWindow = _reqTimer >= interval;
            if (sendWindow) _reqTimer %= interval;

            // A grab protects the local node; an unheld divergence is never evidence of input.
            // A remote anchor carry changes RopeControllerAnchor.currentLength locally, so only
            // forward changes when LOCAL input holds the winch or anchor.
            for (int i = 0; i < _ropes.Length; i++)
            {
                var rc = _ropes[i];
                if (rc == null) continue;
                bool heldNow = IsLocalInputHoldingRope(rc, held, anyGrabbed);
                if (heldNow)
                {
                    if (rc is RopeControllerAnchor anchorRope && (AnchorSync.Instance?.PreserveRope(anchorRope) ?? false))
                        _ropeHostPending[i] = false;
                    if (!rc.currentLength.Equals(_lastSentLen[i]))
                    {
                        _ropeDirty[i] = true;
                        _ropeHostPending[i] = false;
                    }
                }
                else if (rc is RopeControllerAnchor anchorRope && (AnchorSync.Instance?.PreserveRope(anchorRope) ?? false))
                {
                    _ropeHostPending[i] = false;
                    _lastSentLen[i] = rc.currentLength;
                }
                else if (_ropeHostPending[i])
                {
                    if (_ropeDirty[i] || _ropeSentUnreliable[i] || _ropeTracks[i].Gate.Pending)
                    {
                        _ropeHostPending[i] = false;
                    }
                    else
                    {
                        _ropeHostPending[i] = false;
                        if (_rotBuf.Count == 0)
                        {
                            _lastSentLen[i] = _hostLen[i];
                            ApplyReplicatedRopeLength(rc, _hostLen[i]);
                        }
                    }
                }

                bool needReleaseFlush = !heldNow && (_ropeDirty[i] || _ropeSentUnreliable[i]);
                if (needReleaseFlush || (sendWindow && _ropeDirty[i]))
                {
                    bool useUnreliable = heldNow && SessionGateway.CanSendUnreliable();
                    var req = new ControlRequestMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = (ushort)i,
                        Length = rc.currentLength, RequestId = Request(_ropeTracks[i]) };
                    // Still filled for a host that plays the crank pose it receives; this build's host
                    // derives the pose from Length instead (ControlsWinches.cs) and ignores it.
                    var winch = FindWinchForRope(rc);
                    if (winch != null)
                    {
                        req.HasWinchRotation = true;
                        req.WinchRotation = winch.transform.localRotation;
                    }

                    SessionGateway.Send(req, useUnreliable ? LiteNetLib.DeliveryMethod.Unreliable : LiteNetLib.DeliveryMethod.ReliableOrdered);
                    _ropeSentUnreliable[i] = useUnreliable;
                    if (!rc.currentLength.Equals(_lastSentLen[i]))
                        RememberControlRequest(i, rc.currentLength, req.HasWinchRotation, incoming: false);
                    _lastSentLen[i] = rc.currentLength;
                    _ropeDirty[i] = false;
                }
            }
        }

        private void SlewRemoteRopeLengths(float dt, GoPointerButton heldBtn)
        {
            if (_remoteLenSlew.Length != _ropes.Length || dt <= 0f) return;
            bool anyGrabbed = false;
            for (int i = 0; i < _winches.Length; i++)
            {
                if (WinchHeld(_winches[i])) { anyGrabbed = true; break; }
            }
            float alpha = 1f - Mathf.Exp(-22f * dt);
            float activeUntil = Time.unscaledTime + ControlStreamPolicy.ControlTailSec;
            for (int i = 0; i < _ropes.Length; i++)
            {
                if (!_remoteLenSlew[i]) continue;
                var rc = _ropes[i];
                if (rc == null || IsLocalRopeHeld(rc, heldBtn, anyGrabbed))
                {
                    _remoteLenSlew[i] = false;
                    AcknowledgeDeferredRope(i);
                    continue;
                }
                float target = _remoteTargetLen[i];
                float diff = target - rc.currentLength;
                if (Mathf.Abs(diff) <= 1e-4f)
                {
                    rc.currentLength = target;
                    _remoteLenSlew[i] = false;
                    AcknowledgeDeferredRope(i);
                }
                else
                {
                    rc.currentLength += diff * alpha;
                }
                rc.changed = true;
                if (activeUntil > _controlsActiveUntil)
                    _controlsActiveUntil = activeUntil;
            }
        }

        private void AcknowledgeDeferredRope(int i)
        {
            if (i < 0 || i >= _ropeTracks.Length || i >= _remoteAckActor.Length || _remoteAckActor[i] == 0) return;
            _ropeTracks[i].Acknowledge(_remoteAckActor[i], _remoteAckRequest[i]);
            _remoteAckActor[i] = 0;
            _remoteAckRequest[i] = 0;
            _replyOwed = true;
        }

        // Host: apply a client's control request (Stage 2)

        public void OnControlRequest(ControlRequestMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            if (_fleet != null)
            {
                if (!SessionGateway.IsConnected() || !GameState.playing || GameState.currentlyLoading) return;
                if (SessionGateway.SenderNetId() == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "ControlsSync")) c.OnControlRequest(msg, fromPeer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_boatId) || BoatSync.IsHandoverAwaitingSnapshot(_boatId)) return;
            RefreshNodes();
            int i = msg.Index;
            if (i < 0 || i >= _ropes.Length) return;
            var rc = _ropes[i];
            if (rc == null) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0 || !_ropeTracks[i].Requests.Accept(actor, msg.RequestId, false)) return;

            if (IsLocalRopeHeld(rc, HeldButton()))
            {
                if (_remoteAckActor[i] != 0)
                {
                    uint prevActor = _remoteAckActor[i];
                    AcknowledgeDeferredRope(i);
                    if (prevActor != actor) SendState(null, false, true);
                }
                _remoteLenSlew[i] = false;
                _ropeTracks[i].Acknowledge(actor, msg.RequestId);
                _replyOwed = true;
                return;
            }

            // F3: the host applies client input and broadcasts the resulting state. The crank pose
            // that comes with the request (msg.WinchRotation) is not applied: the crank is driven from
            // this length change on both machines (ControlsWinches.cs). A raw copy stepped at the
            // request rate and left the game's own delta reference behind, which turned into a rope
            // length jump the next time this machine grabbed the winch.
            if (!rc.currentLength.Equals(msg.Length) || _remoteLenSlew[i])
            {
                if (_remoteAckActor[i] != 0)
                {
                    uint prevActor = _remoteAckActor[i];
                    AcknowledgeDeferredRope(i);
                    if (prevActor != actor) SendState(null, false, true);
                }

                float currentTarget = _remoteLenSlew[i] ? _remoteTargetLen[i] : rc.currentLength;
                if (!currentTarget.Equals(msg.Length))
                    RememberControlRequest(i, msg.Length, msg.HasWinchRotation, incoming: true);

                var winch = FindWinchForRope(rc);
                float gearRatio = winch != null ? winch.gearRatio : 5f;
                float jumpThresh = WinchCrank.JumpLengthForGear(gearRatio);
                if (Mathf.Abs(msg.Length - rc.currentLength) > jumpThresh)
                {
                    rc.currentLength = msg.Length;
                    rc.changed = true;
                    _remoteLenSlew[i] = false;
                }
                else if (rc.currentLength.Equals(msg.Length))
                {
                    _remoteLenSlew[i] = false;
                }
                else
                {
                    _remoteTargetLen[i] = msg.Length;
                    _remoteLenSlew[i] = true;
                }
            }
            else if (_remoteAckActor[i] != 0)
            {
                uint prevActor = _remoteAckActor[i];
                AcknowledgeDeferredRope(i);
                if (prevActor != actor) SendState(null, false, true);
            }

            if (_remoteLenSlew[i])
            {
                _remoteAckActor[i] = actor;
                _remoteAckRequest[i] = msg.RequestId;
            }
            else
            {
                _remoteAckActor[i] = 0;
                _remoteAckRequest[i] = 0;
                _ropeTracks[i].Acknowledge(actor, msg.RequestId);
            }
            _replyOwed = true;
            _controlsActiveUntil = Time.unscaledTime + ControlStreamPolicy.ControlTailSec;
        }

        // Helpers

        internal void NotifyLocalWinchChanged(GPButtonRopeWinch winch)
        {
            if (InteractionContext.Suppressed || !SessionGateway.IsGameplayConnected()) return;
            if (_fleet != null)
            {
                foreach (var context in _fleet.Values)
                    if (System.Array.IndexOf(context._winches, winch) >= 0) { context.NotifyLocalWinchChanged(winch); return; }
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_boatId))
            {
                _hasRemoteControlsBaseline = false;
                _resyncAttempts = 0;
                return;
            }
            RefreshNodes();
            int index = winch == null ? -1 : System.Array.IndexOf(_ropes, winch.rope);
            if (index >= 0) { _ropeDirty[index] = true; _ropeHostPending[index] = false; }
        }

        private void RefreshNodes()
        {
            Transform boat = _boundBoat;
            // Same as MooringSync.Tick: null before boats are known is "not yet known", not "no boat".
            if (boat == null && !BoatLocator.IndicesAuthoritative) return;
            if (boat == _cachedBoat) return;

            RestoreKinematic();   // release the previous boat's bodies before rebinding
            _cachedBoat = boat;
            _haveTargets = false;
            ClearRotBuf();
            _hingePlayback.Clear();
            _warnedMismatch.Clear();
            _gp = null;
            _fSticky = null;
            _fClicked = null;
            _lastStateTick = 0;
            _prevTickRots = System.Array.Empty<Quaternion>();
            _havePrevTickRots = false;
            _hingesMoving = false;
            _controlsActiveUntil = 0f;
            _lastHingeEvalAt = 0f;
            _replyOwed = false;
            _replyTimer = 0f;

            _steerRope = null;
            _rudderNew = null;
            _rudderOld = null;

            if (boat == null)
            {
                _ropes = System.Array.Empty<RopeController>();
                _winches = System.Array.Empty<GPButtonRopeWinch>();
                _wheels = System.Array.Empty<GPButtonSteeringWheel>();
                _nodes = System.Array.Empty<Node>();
                _hostLen = System.Array.Empty<float>();
                _lastSentLen = System.Array.Empty<float>();
                _ropeHostPending = System.Array.Empty<bool>();
                _ropeAckTick = System.Array.Empty<long>();
                _remoteTargetLen = System.Array.Empty<float>();
                _remoteLenSlew = System.Array.Empty<bool>();
                _remoteAckActor = System.Array.Empty<uint>();
                _remoteAckRequest = System.Array.Empty<uint>();
                _steerLastSent = System.Array.Empty<float>();
                _steerHeartbeatAt = System.Array.Empty<float>();
                _hostWheelInput = System.Array.Empty<float>();
                _hostWheelLocked = System.Array.Empty<bool>();
                _wheelHostPending = System.Array.Empty<bool>();
                _remoteWheelTarget = System.Array.Empty<float>();
                _remoteWheelApplied = System.Array.Empty<float>();
                _remoteWheelLeaseUntil = System.Array.Empty<float>();
                ResetControlTracks();
                ResetCranks();
                return;
            }

            _ropes = BoatLocator.RigComponents<RopeController>(boat);
            _winches = BoatLocator.RigComponents<GPButtonRopeWinch>(boat);
            _wheels = BoatLocator.RigComponents<GPButtonSteeringWheel>(boat);
            _steerLastSent = new float[_wheels.Length];
            _steerHeartbeatAt = new float[_wheels.Length];
            _hostWheelInput = new float[_wheels.Length];
            _hostWheelLocked = new bool[_wheels.Length];
            _wheelHostPending = new bool[_wheels.Length];
            _remoteWheelTarget = new float[_wheels.Length];
            _remoteWheelApplied = new float[_wheels.Length];
            _remoteWheelLeaseUntil = new float[_wheels.Length];
            for (int i = 0; i < _wheels.Length; i++)
            {
                if (_wheels[i] != null) InputScopePatches.EnsureWheelRestRotation(_wheels[i]);
                float input = _wheels[i] != null ? _wheels[i].currentInput : 0f;
                _steerLastSent[i] = input;
                _hostWheelInput[i] = input;
                _hostWheelLocked[i] = _wheels[i] != null && Locked(_wheels[i]);
            }

            // Diagnostics references (first of each kind is enough for the readout).
            _steerRope = boat.GetComponentInChildren<RopeControllerSteeringWheel>(true);
            _rudderNew = boat.GetComponentInChildren<RudderNew>(true);
            _rudderOld = boat.GetComponentInChildren<Rudder>(true);

            // Stage 2 bookkeeping, seeded from current values so we don't false-trigger.
            _hostLen = new float[_ropes.Length];
            _lastSentLen = new float[_ropes.Length];
            _ropeHostPending = new bool[_ropes.Length];
            _ropeAckTick = new long[_ropes.Length];
            _remoteTargetLen = new float[_ropes.Length];
            _remoteLenSlew = new bool[_ropes.Length];
            _remoteAckActor = new uint[_ropes.Length];
            _remoteAckRequest = new uint[_ropes.Length];
            for (int i = 0; i < _ropes.Length; i++)
            {
                float v = _ropes[i] != null ? _ropes[i].currentLength : 0f;
                _hostLen[i] = v;
                _lastSentLen[i] = v;
            }

            // Moving parts whose rotation we replicate, in a stable enumeration order:
            // every hinge (sail booms + rudder + bilge water). Winch cranks are not here and are not sent: a
            // host-side neutral pose would snap the client's local handle back, so their angle is
            // derived on each machine from the rope length (ControlsWinches.cs).
            HingeJoint[] hullHinges = BoatLocator.HasMultipleHulls(boat)
                ? BoatLocator.RigComponents<HingeJoint>(boat)
                : boat.GetComponentsInChildren<HingeJoint>(true);
            HingeJoint[] hinges = CollectBoatHinges(boat, hullHinges);
            var nodes = new List<Node>(hinges.Length);
            for (int i = 0; i < hinges.Length; i++)
            {
                var h = hinges[i];
                if (h == null) continue;
                nodes.Add(new Node { T = h.transform, Rb = h.GetComponent<Rigidbody>() });
            }
            _nodes = nodes.ToArray();
            _layoutHash = BoatLayout.Hash(boat, _ropes, hinges, _wheels);
            ResetControlTracks();
            ResetCranks();

            Plugin.Logger.LogInfo("[ControlsSync] Boat changed: ropes=" + _ropes.Length +
                                  ", nodes=" + _nodes.Length + ", wheels=" + _wheels.Length +
                                  ", winches=" + _winches.Length +
                                  (boat != null ? " ('" + boat.name + "')" : ""));
        }

        private static void AddControlsStamp<T>(ref long stamp, Transform boat) where T : Component
        {
            if (!BoatLocator.HasMultipleHulls(boat))
            {
                BoatLayout.AddGroup<T>(ref stamp, boat);
                return;
            }
            foreach (var part in BoatLocator.RigComponents<T>(boat)) BoatLayout.AddStamp(ref stamp, part);
        }

        private static void AddBoatHingesStamp(ref long stamp, Transform boat)
        {
            if (boat == null) return;
            HingeJoint[] hinges = CollectBoatHinges(boat);
            for (int i = 0; i < hinges.Length; i++)
                BoatLayout.AddStamp(ref stamp, hinges[i]);
        }

        // Preserve the exact hull child hinge order for normal boats while also capturing sibling
        // hinges mounted directly under the saveable body without duplicates or foreign hulls/items.
        internal static HingeJoint[] CollectBoatHinges(Transform boat, HingeJoint[] hullHinges = null)
        {
            if (boat == null) return System.Array.Empty<HingeJoint>();
            HingeJoint[] baseHinges = hullHinges ?? BoatLocator.RigComponents<HingeJoint>(boat);
            Transform body = BoatSync.ResolveSaveableBody(boat);
            if (body == null || body == boat) return baseHinges;

            ushort boatId = BoatLocator.LocalHullId(boat);
            if (boatId != BoatLocator.NoBoat && BoatLocator.TryGetSameSaveableRoot(boatId, out _, out _))
                return baseHinges;

            HingeJoint[] bodyHinges = body.GetComponentsInChildren<HingeJoint>(true);
            if (bodyHinges == null || bodyHinges.Length <= baseHinges.Length) return baseHinges;

            List<HingeJoint> combined = null;
            HashSet<HingeJoint> seen = null;
            for (int i = 0; i < bodyHinges.Length; i++)
            {
                HingeJoint h = bodyHinges[i];
                if (h == null || h.transform.IsChildOf(boat)) continue;
                if (!BelongsToBodyWithoutForeignHull(h.transform, boat, body)) continue;
                if (combined == null)
                {
                    combined = new List<HingeJoint>(baseHinges.Length + 2);
                    seen = new HashSet<HingeJoint>();
                    for (int k = 0; k < baseHinges.Length; k++)
                        if (baseHinges[k] != null && seen.Add(baseHinges[k]))
                            combined.Add(baseHinges[k]);
                }
                if (seen.Add(h)) combined.Add(h);
            }
            return combined != null ? combined.ToArray() : baseHinges;
        }

        private static bool BelongsToBodyWithoutForeignHull(Transform t, Transform boat, Transform body)
        {
            for (Transform cur = t; cur != null && cur != body; cur = cur.parent)
            {
                if (cur == boat) return false;
                if (BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) return false;
                if (cur.GetComponent<SaveablePrefab>() != null) return false;
                if (cur.GetComponent<SaveableObject>() != null) return false;
                if (cur.GetComponent<BoatDamage>() != null) return false;
            }
            return true;
        }

        /// <summary>Client: make the physics nodes and sails kinematic so they hold the synced rotation.</summary>
        private void EnsureKinematic()
        {
            if (_kinematicEnsured || _kinematicSaved.Count > 0) return;   // already done for this boat
            _kinematicEnsured = true;
            foreach (var n in _nodes)
            {
                if (n.Rb == null) continue;
                if (!_heldBodies.Add(n.Rb)) continue;
                _kinematicSaved.Add(new SavedBody { Body = n.Rb, Kinematic = n.Rb.isKinematic, Interpolation = n.Rb.interpolation });
                n.Rb.isKinematic = true;
                n.Rb.interpolation = RigidbodyInterpolation.None;
            }
            Sail[] sails = _boundBoat != null ? BoatLocator.RigComponents<Sail>(_boundBoat) : System.Array.Empty<Sail>();
            for (int i = 0; i < sails.Length; i++)
            {
                var sail = sails[i];
                if (sail == null) continue;
                var rb = sail.GetComponent<Rigidbody>();
                if (rb == null || !_heldBodies.Add(rb)) continue;
                _kinematicSaved.Add(new SavedBody { Body = rb, Kinematic = rb.isKinematic, Interpolation = rb.interpolation });
                rb.isKinematic = true;
                rb.interpolation = RigidbodyInterpolation.None;
            }
        }

        // Every body some client context holds kinematic. Sail.FixedUpdate clears isKinematic on its
        // own body each physics step and pushes it with the local wind; ShipyardRefitPatches.PostSail
        // asks here to put a held sail back before the step runs.
        private static readonly HashSet<Rigidbody> _heldBodies = new HashSet<Rigidbody>();
        internal static bool HoldsBody(Rigidbody body) => body != null && _heldBodies.Contains(body);

        private void RestoreKinematic()
        {
            _kinematicEnsured = false;
            foreach (var saved in _kinematicSaved)
            {
                _heldBodies.Remove(saved.Body);
                if (saved.Body == null) continue;
                saved.Body.isKinematic = saved.Kinematic;
                saved.Body.interpolation = saved.Interpolation;
            }
            _kinematicSaved.Clear();
        }

        private void WarnMismatch(string what, int host, int client)
        {
            if (!_warnedMismatch.Add(what)) return;
            Plugin.Logger.LogWarning("[ControlsSync] Count mismatch boat=" + _boatId + " for " + what + ": host=" + host +
                                     ", client=" + client + " - this part is not applied");
        }

        private bool IsLocalRopeHeld(RopeController rope, GoPointerButton held, bool anyWinchGrabbed = true)
        {
            if (rope == null) return false;
            if (rope is RopeControllerAnchor anchorRope && (AnchorSync.Instance?.PreserveRope(anchorRope) ?? false)) return true;
            if (held is GPButtonRopeWinch heldWinch && heldWinch.rope == rope) return true;
            if (anyWinchGrabbed)
            {
                for (int i = 0; i < _winches.Length; i++)
                {
                    var w = _winches[i];
                    if (w != null && w.rope == rope && WinchHeld(w)) return true;
                }
            }
            if (held == null) return false;
            return rope is RopeControllerSteeringWheel && held is GPButtonSteeringWheel && BoatLocator.IsAboard(held.transform, _boundBoat);
        }

        private bool IsLocalInputHoldingRope(RopeController rope, GoPointerButton held, bool anyWinchGrabbed = true)
        {
            if (rope == null) return false;
            if (rope is RopeControllerAnchor anchorRope && (AnchorSync.Instance?.IsRopeLocallyHeld(anchorRope) ?? false)) return true;
            if (held is GPButtonRopeWinch heldWinch && heldWinch.rope == rope) return true;
            if (anyWinchGrabbed)
            {
                for (int i = 0; i < _winches.Length; i++)
                {
                    var w = _winches[i];
                    if (w != null && w.rope == rope && WinchHeld(w)) return true;
                }
            }
            if (held == null) return false;
            return rope is RopeControllerSteeringWheel && held is GPButtonSteeringWheel && BoatLocator.IsAboard(held.transform, _boundBoat);
        }

        private GPButtonRopeWinch FindWinchForRope(RopeController rope)
        {
            if (rope == null) return null;
            for (int i = 0; i < _winches.Length; i++)
            {
                var w = _winches[i];
                if (w != null && w.rope == rope) return w;
            }
            return null;
        }

        private void RememberControlRequest(int index, float length, bool hasWinchRotation, bool incoming)
        {
            _lastReqIndex = index;
            _lastReqLength = length;
            _lastReqHasWinchRotation = hasWinchRotation;
            _lastReqIncoming = incoming;
            _lastReqTick = _clock.ServerTick;
        }

        public void InvalidateHull(ushort id) => _fleet?.Invalidate(id);

        public void Clear()
        {
            if (_fleet != null) { _fleet.Clear(); return; }
            RestoreKinematic();
            _cachedBoat = null;
            _ropes = System.Array.Empty<RopeController>();
            _winches = System.Array.Empty<GPButtonRopeWinch>();
            _wheels = System.Array.Empty<GPButtonSteeringWheel>();
            _steerLastSent = System.Array.Empty<float>();
            _steerHeartbeatAt = System.Array.Empty<float>();
            _steerTimer = 0f;
            _steerRope = null;
            _rudderNew = null;
            _rudderOld = null;
            _nodes = System.Array.Empty<Node>();
            _targetRots = System.Array.Empty<Quaternion>();
            _hostLen = System.Array.Empty<float>();
            _lastSentLen = System.Array.Empty<float>();
            _ropeHostPending = System.Array.Empty<bool>();
            _ropeAckTick = System.Array.Empty<long>();
            _remoteTargetLen = System.Array.Empty<float>();
            _remoteLenSlew = System.Array.Empty<bool>();
            _remoteAckActor = System.Array.Empty<uint>();
            _remoteAckRequest = System.Array.Empty<uint>();
            _hostWheelInput = System.Array.Empty<float>();
            _hostWheelLocked = System.Array.Empty<bool>();
            _wheelHostPending = System.Array.Empty<bool>();
            _remoteWheelTarget = System.Array.Empty<float>();
            _remoteWheelApplied = System.Array.Empty<float>();
            _remoteWheelLeaseUntil = System.Array.Empty<float>();
            ResetControlTracks();
            _haveTargets = false;
            ClearRotBuf();
            _rotPool.Clear();
            _lenPool.Clear();
            _hingePlayback.Clear();
            _sendTimer = 0f;
            _reqTimer = 0f;
            _replyOwed = false;
            _replyTimer = 0f;
            _lastReqIndex = -1;
            _lastReqLength = 0f;
            _lastReqHasWinchRotation = false;
            _lastReqIncoming = false;
            _lastReqTick = 0L;
            _warnedMismatch.Clear();
            _gp = null;
            _fSticky = null;
            _fClicked = null;
            _sentState = null;
            _scratchState = null;
            _prevTickRots = System.Array.Empty<Quaternion>();
            _havePrevTickRots = false;
            _hingesMoving = false;
            _controlsActiveUntil = 0f;
            _lastHingeEvalAt = 0f;
            StopWinchAudio();
            ResetCranks();
        }
    }
}
