using System;
using System.Reflection;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Host physics when free; the actual holder supplies the hand pose.
    /// Resolve through the rope's serialized joint: Anchor.Awake reparents the anchor above the hull.</summary>
    public sealed class AnchorSync : IVesselLifecycleObserver
    {
        public static AnchorSync Instance { get; private set; }
        private readonly NetClock _clock;
        private readonly BoatContexts<AnchorSync> _fleet;
        private readonly Transform _boat;
        private readonly ushort _boatId = BoatLocator.NoBoat;
        private readonly uint _layoutHash;
        private readonly RopeControllerAnchor _rope;
        private readonly Anchor _anchor;
        private readonly Rigidbody _body;
        private readonly CapsuleCollider _collider;
        private readonly SupportPoseBuffer _slave = new SupportPoseBuffer();
        private AnchorStateGate _gate = new AnchorStateGate();
        private static readonly FieldInfo SetField = typeof(Anchor).GetField("set", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo GroundedField = typeof(Anchor).GetField("groundedCols", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo InitialParentField = typeof(Anchor).GetField("initialParent", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo InitialBoatLocalPosField = typeof(Anchor).GetField("initialBoatLocalPos", BindingFlags.Instance | BindingFlags.NonPublic);
        private uint _holder, _revision;
        private static uint _nextRequest; // Do not reuse a pending id after a hull rebind.
        private float _sendTimer;
        private float _carryStart;
        private AnchorLoadWindow _load;
        private bool _projectedLoad;
        private bool _slaved, _previousKinematic, _previousTrigger;
        private RigidbodyInterpolation _previousInterpolation;
        private CoordFrame _frame, _lastFrame, _reqLastFrame;
        private bool _haveFrame, _haveLast, _haveReqLast, _hasRemoteRopeLength, _sentReqNonZeroVel, _sentStateNonZeroVel;
        private Vector3 _lastPos, _reqLastPos;
        private long _lastTick, _reqLastTick, _remotePoseTick = long.MinValue;
        private float _remoteTargetRopeLength;
        public float SnapshotHz = 18f;
        private const float DeployedLength = 0.5f;

        public AnchorSync(NetClock clock)
        {
            _clock = clock ?? throw new ArgumentNullException(nameof(clock));
            Instance = this;
            _fleet = new BoatContexts<AnchorSync>((boat, id) => new AnchorSync(clock, boat, id), c => c.Clear(),
                BindingStamp);
        }

        private static readonly System.Collections.Generic.List<RopeControllerAnchor> _stampRopes =
            new System.Collections.Generic.List<RopeControllerAnchor>(4);

        private static long BindingStamp(Transform boat)
        {
            _stampRopes.Clear();
            boat.GetComponentsInChildren(true, _stampRopes);
            long s = BoatLayout.BeginStamp();
            for (int i = 0; i < _stampRopes.Count; i++)
                BoatLayout.AddStamp(ref s, _stampRopes[i]);
            for (int i = 0; i < _stampRopes.Count; i++)
            {
                var r = _stampRopes[i];
                BoatLayout.AddStamp(ref s, r != null && r.joint != null ? r.joint.GetComponent<Anchor>() : null);
            }
            _stampRopes.Clear();
            return s;
        }

        private AnchorSync(NetClock clock, Transform boat, ushort id)
        {
            _clock = clock; _boat = boat; _boatId = id;
            _slave.InterpDelayMs = SessionGateway.SimulatesBoat(id) ? 0f : 100f;
            _rope = boat.GetComponentInChildren<RopeControllerAnchor>(true);
            _anchor = _rope != null && _rope.joint != null ? _rope.joint.GetComponent<Anchor>() : null;
            _body = _anchor != null ? _anchor.GetComponent<Rigidbody>() : null;
            _collider = _anchor != null ? _anchor.GetComponent<CapsuleCollider>() : null;
            if (PinHawseConnectedAnchor(_anchor, _rope != null ? _rope.joint : null) &&
                _anchor != null && _rope != null && !Staging && !LocalHeld && !_anchor.IsSet() &&
                !HooksHangMoreCompat.IsAttached(_anchor) && SessionGateway.SimulatesBoat(id))
            {
                float maxLen = _rope.maxLength > 0.1f ? _rope.maxLength : 50f;
                PlaceUnsetAnchorWithinReach(_boat, _anchor, _rope, _rope.joint, Mathf.Clamp01(_rope.currentLength), maxLen);
            }
            _layoutHash = BoatLayout.Hash(boat, boat.GetComponentsInChildren<RopeControllerAnchor>(true));
            Plugin.Logger.LogInfo("[AnchorSync] boat=" + id + " anchor=" + (_anchor != null) + " (rope joint)");
        }

        private bool LocalHeld => _anchor != null && _anchor.held != null;
        private bool Staging => Runtime.CoopBehaviour.Instance?.Authority?.IsScopedLeasePending(_boatId) == true;
        public bool HasAnchor
        {
            get { if (_fleet == null) return _anchor != null; foreach (var c in _fleet.Values) if (c.HasAnchor) return true; return false; }
        }
        public bool ClientSet { get; private set; }
        public bool Slaving
        {
            get { if (_fleet == null) return _slaved; foreach (var c in _fleet.Values) if (c.Slaving) return true; return false; }
        }
        public string AnchorText => _fleet != null ? _fleet.Describe(c => "boat " + c._boatId + ": " + c.AnchorText)
            : _anchor == null ? "no anchor" : (LocalHeld ? "local hand" : _holder != 0 ? "hand " + _holder
            : _anchor.IsSet() ? "set" : "free") + (_slaved ? " slaved" : "") + (_gate.HasPending ? " pending" : "");

        private bool Connected => SessionGateway.IsGameplayConnected() && GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready;

        public void Tick(float dt)
        {
            if (!Connected) return;
            if (_fleet != null) { foreach (var c in _fleet.Values) c.Tick(dt); return; }
            if (_anchor == null || Staging) return;
            bool simulates = SessionGateway.SimulatesBoat(_boatId);
            if (SessionGateway.DrivesRemoteBoat(_boatId))
            {
                if (_gate.ConsumePendingExpiry() || (!_resyncRetry.IsArmed && !_slave.HasData)) _resyncRetry.Arm();
                AskResync(dt);
            }
            else _resyncRetry.Reset();
            if (LocalHeld || (simulates && _slaved && _holder == 0)) RestoreSlaved();
            if (LocalHeld || _holder == 0) _hasRemoteRopeLength = false;
            else if (_hasRemoteRopeLength && _holder != SessionGateway.LocalNetId() && dt > 0f)
            {
                float next = Mathf.Lerp(_rope.currentLength, _remoteTargetRopeLength, 1f - Mathf.Exp(-20f * dt));
                if (!next.Equals(_rope.currentLength))
                {
                    _rope.currentLength = next;
                    _rope.changed = true;
                }
            }
            _sendTimer += dt;
            float interval = 1f / Mathf.Max(1f, SnapshotHz);
            if (_sendTimer < interval) return;
            _sendTimer %= interval;
            if (simulates)
            {
                // A stowed or dug-in anchor at rest sends nothing and allocates no message/revision.
                var state = _scratchState ?? (_scratchState = new AnchorStateMsg());
                CaptureStateInto(state, assignRevision: false);
                bool nonZeroVel = state.Vel.sqrMagnitude > 1e-6f;
                bool stoppedVel = !nonZeroVel && _sentStateNonZeroVel;
                var mode = _stream.Next(Changed(_sentState, state) || stoppedVel);
                if (mode == StreamSend.None) return;
                if (stoppedVel && mode != StreamSend.Reliable)
                {
                    mode = StreamSend.Reliable;
                    _stream.Sent(true);
                }
                _sentStateNonZeroVel = nonZeroVel;
                state.Revision = _revision = SessionCounters.NextRevision();
                _scratchState = _sentState;
                _sentState = state;
                SessionGateway.Send(state, mode == StreamSend.Reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            }
            else
            {
                bool held = LocalHeld;
                bool remote = SessionGateway.DrivesRemoteBoat(_boatId);
                if (!remote || !SessionGateway.HasRemoteAnchorWriter(_boatId)) return;
                bool reattach = _gate.NeedsPickup(held, SessionGateway.IsDedicatedPlaying);
                if (held) SendRequest(true, reattach);
                else if (_gate.NeedsDrop(held, true, SessionGateway.LocalNetId(), _holder))
                {
                    _holder = 0; // No blind replay; another retry needs fresh authoritative evidence.
                    SendRequest(false, true);
                    EnsureSlaved(false);
                }
            }
        }

        internal bool CanPickUp(Anchor anchor)
        {
            if (!Connected) return true;
            if (_fleet != null) return ForAnchor(anchor)?.CanPickUp(anchor) ?? true;
            return anchor != _anchor || AnchorStateGate.MayChangeHolder(SessionGateway.LocalNetId(), _holder);
        }

        // Called only from actual GoPointer pickup/drop hooks, never from polling or snapshots.
        public void NotifyPickup(Anchor anchor)
        {
            if (InteractionContext.Suppressed) return;
            if (_fleet != null) { ForAnchor(anchor)?.NotifyPickup(anchor); return; }
            if (!Connected || anchor != _anchor || !LocalHeld) return;
            RestoreSlaved();
            _holder = SessionGateway.LocalNetId();
            _remoteHeldPose = null;
            _hasRemoteRopeLength = false;
            _sentReqNonZeroVel = false;
            _remotePoseTick = long.MinValue;
            ClearPlayback(); _haveFrame = false; _haveLast = false; _haveReqLast = false;
            // The game's ReleaseAnchor gives the dug-in drag only to an anchor torn out of the
            // ground; carried, it melts in ExtraFixedUpdate, which runs for a local hand.
            bool wasSet = _anchor.IsSet();
            MirrorSet(false);
            ForgetGround();
            if (_body != null)
            {
                _body.isKinematic = true;
                if (wasSet) _body.drag = _anchor.anchorDrag;
            }
            if (!SessionGateway.SimulatesBoat(_boatId)) SendRequest(true, true);
            else SendState(reliable: true);
            Plugin.Logger.LogInfo("[AnchorSync] pickup boat=" + _boatId);
        }

        /// <param name="throwVelocity">World-space velocity a mod's throw is about to give the anchor
        /// (<see cref="AnchorThrow"/>); zero for a plain drop. On the host the throw lands on the real
        /// body by itself.</param>
        public void NotifyDrop(Anchor anchor, Vector3 throwVelocity = default(Vector3))
        {
            if (InteractionContext.Suppressed) return;
            NotifyDropCore(anchor, throwVelocity);
        }

        internal static void ForceNotifyDrop(Anchor anchor)
        {
            if (anchor == null || anchor.held != null) return;
            Instance?.NotifyDropCore(anchor, default(Vector3));
        }

        private void NotifyDropCore(Anchor anchor, Vector3 throwVelocity)
        {
            if (_fleet != null) { ForAnchor(anchor)?.NotifyDropCore(anchor, throwVelocity); return; }
            if (!Connected || anchor != _anchor || LocalHeld) return;
            ClearReleasedOutline();
            _holder = 0;
            _remoteHeldPose = null;
            _hasRemoteRopeLength = false;
            _sentRequest = null;
            _sentReqNonZeroVel = false;
            _remotePoseTick = long.MinValue;
            ClearPlayback(); _haveFrame = false; _haveLast = false;
            ForgetGround();
            if (_collider != null) _collider.isTrigger = false;
            if (SessionGateway.SimulatesBoat(_boatId))
            {
                _haveReqLast = false;
                RestoreSlaved();
                if (_body != null) _body.isKinematic = _anchor.IsSet() || HooksHangMoreCompat.IsAttached(_anchor);
                SendState(reliable: true);
            }
            else if (SessionGateway.DrivesRemoteBoat(_boatId))
            {
                if (SessionGateway.HasRemoteAnchorWriter(_boatId))
                    SendRequest(false, true, throwVelocity);
                else
                    _haveReqLast = false;
                EnsureSlaved(false);
            }
            else
            {
                _haveReqLast = false;
                RestoreSlaved();
            }
            Plugin.Logger.LogInfo("[AnchorSync] drop boat=" + _boatId);
        }

        private AnchorSync ForAnchor(Anchor anchor)
        {
            if (anchor == null) return null;
            foreach (var c in _fleet.Values) if (c._anchor == anchor) return c;
            return null;
        }

        internal bool TryGetAttachmentBoat(Anchor anchor, out ushort boatIndex)
        {
            var context = ForAnchor(anchor);
            boatIndex = context != null ? context._boatId : BoatLocator.NoBoat;
            return context != null;
        }

        internal Anchor GetAttachmentAnchor(ushort boatIndex) => _fleet.Get(boatIndex)?._anchor;

        internal bool IsCarried(Anchor anchor)
        {
            var context = ForAnchor(anchor);
            return context != null && (context.LocalHeld || context._holder != 0 || context._gate.HasPending);
        }

        public bool PreserveRope(RopeControllerAnchor rope)
        {
            if (_fleet != null) { foreach (var c in _fleet.Values) if (c.PreserveRope(rope)) return true; return false; }
            return rope == _rope && (LocalHeld || _holder != 0 || _gate.HasPending);
        }

        /// <summary>Somebody, here or on another machine, carries this rope's anchor: its length then
        /// follows the walk, not a crank, and the winch must not turn from it (ControlsWinches.cs).</summary>
        public bool AnchorCarried(RopeControllerAnchor rope)
        {
            if (_fleet != null) { foreach (var c in _fleet.Values) if (c.AnchorCarried(rope)) return true; return false; }
            return rope == _rope && (LocalHeld || _holder != 0);
        }

        /// <summary>True only when the local player is actively holding this rope's anchor in hand.</summary>
        public bool IsRopeLocallyHeld(RopeControllerAnchor rope)
        {
            if (_fleet != null) { foreach (var c in _fleet.Values) if (c.IsRopeLocallyHeld(rope)) return true; return false; }
            return rope == _rope && LocalHeld;
        }

        private static readonly FieldInfo AnchorCtrlRopeField = typeof(RopeControllerAnchor).GetField("rope", BindingFlags.Instance | BindingFlags.NonPublic);

        internal static bool IsAnchorStartComplete(RopeControllerAnchor rope)
            => rope != null && AnchorCtrlRopeField != null && (AnchorCtrlRopeField.GetValue(rope) as UnityEngine.Object) != null;

        /// <summary>
        /// Single authoritative anchor applier for spawn, cold wake-up, handover, and recovery.
        /// Immediately syncs ConfigurableJoint.linearLimit (preventing vanilla Anchor.ExtraFixedUpdate
        /// from calling ReleaseAnchor() when limit &lt;= 8 m on frame 1) and seats stowed anchors onto
        /// the seabed/water column at valid rode scope (&gt;= 62 deg from vertical).
        /// </summary>
        internal static void ApplyAuthoritativeAnchorState(
            Transform boat,
            Anchor anchor,
            RopeControllerAnchor rope,
            bool set,
            float length,
            bool seatIfStowed = true,
            AnchorSnapshotDto snapshot = null,
            bool staged = false)
        {
            if (snapshot != null)
            {
                set = snapshot.Set;
                length = snapshot.CurrentLength;
            }
            float clampedLen = Mathf.Clamp01(length);
            ConfigurableJoint joint = rope != null && rope.joint != null
                ? rope.joint
                : (anchor != null ? anchor.GetComponent<ConfigurableJoint>() : null);
            PinHawseConnectedAnchor(anchor, joint);
            float maxLen = rope != null && rope.maxLength > 0.1f ? rope.maxLength : 50f;
            if (set && maxLen > 9f)
            {
                float minSetLen = Mathf.Min(1f, 10.5f / maxLen);
                if (clampedLen < minSetLen) clampedLen = minSetLen;
            }

            if (rope != null)
            {
                rope.currentLength = clampedLen;
                rope.changed = true;
                if (!set && clampedLen <= 0.001f && IsAnchorStartComplete(rope))
                {
                    try { rope.ResetAnchor(); } catch { }
                }
            }
            if (joint != null)
            {
                SoftJointLimit lim = joint.linearLimit;
                lim.limit = Mathf.Lerp(0f, maxLen, clampedLen);
                joint.linearLimit = lim;
            }

            if (anchor != null && anchor.held == null && !HooksHangMoreCompat.IsAttached(anchor))
            {
                if (snapshot != null && snapshot.HasPose && TryApplyHandoverPose(boat, anchor, rope, joint, snapshot, maxLen, clampedLen))
                {
                    // Exact live handover pose applied within physical reach.
                }
                else if (set && seatIfStowed)
                {
                    EnsureAnchorSeatedForSetState(boat, anchor, rope, joint);
                }
                else if (!set)
                {
                    PlaceUnsetAnchorWithinReach(boat, anchor, rope, joint, clampedLen, maxLen);
                }
            }

            if (anchor != null)
                ApplyHandoverAnchorState(anchor, set, forceKinematic: staged);
        }

        /// <summary>
        /// Stock Sailwind anchor joints ship with <c>autoConfigureConnectedAnchor = true</c>.
        /// Whenever the anchor GameObject is disabled and re-enabled while away from the hawse
        /// (for example via <c>RopeControllerAnchor.OnDisable/OnEnable</c>, clone activation,
        /// hull hide/unhide, or relocation), Unity recalculates <c>connectedAnchor</c> from the
        /// anchor's current offset, permanently shifting the hawsehole off the bow so the anchor
        /// can never be raised back to the boat. Pin <c>connectedAnchor</c> to the boat's initial
        /// hawse position and disable auto-reconfiguration.
        /// </summary>
        internal static bool PinHawseConnectedAnchor(Anchor anchor, ConfigurableJoint joint)
        {
            if (anchor == null) return false;
            if (joint == null) joint = anchor.GetComponent<ConfigurableJoint>();
            if (joint == null || joint.connectedBody == null) return false;

            try
            {
                Transform initialParent = InitialParentField?.GetValue(anchor) as Transform;
                if (initialParent != null && InitialBoatLocalPosField != null && joint.anchor.sqrMagnitude <= 1e-6f)
                {
                    Vector3 initialBoatLocalPos = (Vector3)InitialBoatLocalPosField.GetValue(anchor);
                    Vector3 expectedWorld = initialParent.TransformPoint(initialBoatLocalPos);
                    Vector3 expectedConnectedAnchor = joint.connectedBody.transform.InverseTransformPoint(expectedWorld);
                    if (IsFinite(expectedConnectedAnchor))
                    {
                        bool invalid = !IsFinite(joint.connectedAnchor);
                        float drift = invalid ? float.PositiveInfinity : Vector3.Distance(joint.connectedAnchor, expectedConnectedAnchor);
                        if (joint.autoConfigureConnectedAnchor || invalid || drift > 1e-2f)
                        {
                            joint.autoConfigureConnectedAnchor = false;
                            joint.connectedAnchor = expectedConnectedAnchor;
                            if (invalid || drift > 0.05f)
                            {
                                Plugin.Logger?.LogWarning(
                                    $"[AnchorSync] Restored drifted connectedAnchor on '{joint.connectedBody.name}' (drift={(invalid ? "NaN" : drift.ToString("F2") + "m")} -> {expectedConnectedAnchor})");
                                return true;
                            }
                        }
                        return false;
                    }
                }

                if (joint.autoConfigureConnectedAnchor)
                {
                    Vector3 current = joint.connectedAnchor;
                    if (IsFinite(current) && current.sqrMagnitude > 1e-6f)
                    {
                        joint.autoConfigureConnectedAnchor = false;
                        joint.connectedAnchor = current;
                    }
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AnchorSync] PinHawseConnectedAnchor failed: " + e.Message);
            }
            return false;
        }

        internal static bool TryComputeHawseWorldPos(Transform boat, RopeControllerAnchor rope, ConfigurableJoint joint, Quaternion anchorRot, out Vector3 hawseWorld)
        {
            if (joint != null && joint.connectedBody != null)
            {
                hawseWorld = joint.connectedBody.transform.TransformPoint(joint.connectedAnchor);
                if (joint.anchor.sqrMagnitude > 1e-6f)
                    hawseWorld -= anchorRot * joint.anchor;
                return true;
            }
            if (rope != null) { hawseWorld = rope.transform.position; return true; }
            if (boat != null) { hawseWorld = boat.position; return true; }
            hawseWorld = Vector3.zero;
            return false;
        }

        private static bool TryApplyHandoverPose(
            Transform boat,
            Anchor anchor,
            RopeControllerAnchor rope,
            ConfigurableJoint joint,
            AnchorSnapshotDto snapshot,
            float maxLen,
            float clampedLen)
        {
            if (!IsFinite(snapshot.Pos) || !IsFinite(snapshot.Rot)) return false;
            Quaternion targetRot = snapshot.Rot;
            if (snapshot.Frame == CoordFrame.Boat)
            {
                if (boat == null) return false;
                targetRot = boat.rotation * snapshot.Rot;
            }
            Vector3 targetPos;
            if (snapshot.Frame == CoordFrame.Boat)
                targetPos = boat.TransformPoint(snapshot.Pos);
            else if (CoordSpace.Ready)
                targetPos = CoordSpace.RealToLocal(snapshot.Pos);
            else
                return false;

            if (TryComputeHawseWorldPos(boat, rope, joint, targetRot, out Vector3 hawseWorld))
            {
                float allowed = clampedLen <= 0.001f ? 0.25f : clampedLen * maxLen + 1.5f;
                Vector3 delta = targetPos - hawseWorld;
                float distSq = delta.sqrMagnitude;
                if (clampedLen <= 0.001f && !snapshot.Set)
                    targetPos = hawseWorld;
                else if (distSq > allowed * allowed && distSq > 1e-6f)
                    targetPos = hawseWorld + delta * (allowed / Mathf.Sqrt(distSq));
            }

            PlaceAnchorBody(anchor, targetPos, targetRot);
            return true;
        }

        private static void PlaceUnsetAnchorWithinReach(
            Transform boat,
            Anchor anchor,
            RopeControllerAnchor rope,
            ConfigurableJoint joint,
            float clampedLen,
            float maxLen)
        {
            if (!TryComputeHawseWorldPos(boat, rope, joint, anchor.transform.rotation, out Vector3 hawseWorld))
                return;
            if (clampedLen <= 0.001f)
            {
                PlaceAnchorBody(anchor, hawseWorld, anchor.transform.rotation);
                return;
            }
            float maxAllowed = clampedLen * maxLen + 1.5f;
            Vector3 delta = anchor.transform.position - hawseWorld;
            if (delta.sqrMagnitude > maxAllowed * maxAllowed)
            {
                float drop = Mathf.Min(clampedLen * maxLen, 4f);
                PlaceAnchorBody(anchor, new Vector3(hawseWorld.x, hawseWorld.y - drop, hawseWorld.z), anchor.transform.rotation);
            }
        }

        internal static void PlaceAnchorBody(Anchor anchor, Vector3 targetPos, Quaternion targetRot)
        {
            Rigidbody body = anchor.GetComponent<Rigidbody>();
            if (body != null)
            {
                if (!body.isKinematic)
                {
                    body.velocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                }
                body.position = targetPos;
                body.rotation = targetRot;
            }
            anchor.transform.SetPositionAndRotation(targetPos, targetRot);
        }

        private static bool IsFinite(Vector3 v) =>
            !float.IsNaN(v.x) && !float.IsInfinity(v.x) &&
            !float.IsNaN(v.y) && !float.IsInfinity(v.y) &&
            !float.IsNaN(v.z) && !float.IsInfinity(v.z);

        private static bool IsFinite(Quaternion q) =>
            !float.IsNaN(q.x) && !float.IsInfinity(q.x) &&
            !float.IsNaN(q.y) && !float.IsInfinity(q.y) &&
            !float.IsNaN(q.z) && !float.IsInfinity(q.z) &&
            !float.IsNaN(q.w) && !float.IsInfinity(q.w) &&
            (q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w) > 0.01f;

        private static void EnsureAnchorSeatedForSetState(
            Transform boat,
            Anchor anchor,
            RopeControllerAnchor rope,
            ConfigurableJoint joint)
        {
            if (anchor == null) return;
            Vector3 hawsePos = rope != null
                ? rope.transform.position
                : (boat != null ? boat.position : anchor.transform.position);
            float limit = joint != null && joint.linearLimit.limit > 8.5f
                ? joint.linearLimit.limit
                : 17.5f;

            Vector3 curPos = anchor.transform.position;
            float curDist = Vector3.Distance(hawsePos, curPos);
            float curDrop = hawsePos.y - curPos.y;
            bool validCurrent = curDist >= 3.5f && curDist <= limit * 0.98f && curDrop >= 1.2f;
            if (validCurrent)
            {
                float cosAngle = Mathf.Clamp(curDrop / Mathf.Max(0.001f, curDist), -1f, 1f);
                float angleDeg = Mathf.Acos(cosAngle) * Mathf.Rad2Deg;
                if (angleDeg >= 60.5f)
                    return;
            }

            Vector3 fwd = Vector3.forward;
            if (boat != null)
            {
                // Callers supply either the embark hull or the saveable body. Only the
                // latter defines the bow. Snapshot positions remain in their original frame.
                Vector3 candidate = BoatSync.ResolveSaveableBody(boat).forward;
                candidate.y = 0f;
                if (candidate.sqrMagnitude > 1e-4f) fwd = candidate.normalized;
            }

            float maxUsableDist = Mathf.Max(6.5f, limit * 0.90f);
            float horiz = Mathf.Clamp(limit * 0.65f, 6.5f, maxUsableDist * 0.94f);
            float probeX = hawsePos.x + fwd.x * horiz;
            float probeZ = hawsePos.z + fwd.z * horiz;
            float targetY = hawsePos.y - Mathf.Min(limit * 0.30f, 4.0f);

            try
            {
                Vector3 rayOrigin = new Vector3(probeX, hawsePos.y + 2f, probeZ);
                RaycastHit[] hits = Physics.RaycastAll(rayOrigin, Vector3.down, limit + 12f);
                float bestDist = float.MaxValue;
                for (int i = 0; i < hits.Length; i++)
                {
                    Collider col = hits[i].collider;
                    if (col == null || col.isTrigger) continue;
                    bool isGround = col.CompareTag("Terrain") || col.CompareTag("OceanBottom") || col.gameObject.layer == 14;
                    if (!isGround) continue;
                    if (hits[i].distance < bestDist)
                    {
                        bestDist = hits[i].distance;
                        targetY = hits[i].point.y + 0.15f;
                    }
                }
            }
            catch { }

            // Ensure angle from vertical >= 62 deg and 3D distance <= maxUsableDist so vanilla
            // Anchor.ExtraFixedUpdate() keeps the anchor firmly set until the player hauls it in.
            float drop = Mathf.Max(1.5f, hawsePos.y - targetY);
            float maxDropForAngle = maxUsableDist * Mathf.Cos(62.5f * Mathf.Deg2Rad);
            if (drop > maxDropForAngle) drop = Mathf.Max(1.5f, maxDropForAngle);
            float minHorizForAngle = drop * Mathf.Tan(62.5f * Mathf.Deg2Rad);
            float maxHorizForLimit = Mathf.Sqrt(Mathf.Max(1f, maxUsableDist * maxUsableDist - drop * drop));
            horiz = Mathf.Clamp(Mathf.Max(horiz, minHorizForAngle), 3.5f, Mathf.Max(3.5f, maxHorizForLimit));

            Vector3 targetPos = new Vector3(
                hawsePos.x + fwd.x * horiz,
                hawsePos.y - drop,
                hawsePos.z + fwd.z * horiz);
            Quaternion targetRot = Quaternion.LookRotation(fwd, Vector3.up);

            Rigidbody body = anchor.GetComponent<Rigidbody>();
            if (body != null)
            {
                if (!body.isKinematic)
                {
                    body.velocity = Vector3.zero;
                    body.angularVelocity = Vector3.zero;
                }
                body.position = targetPos;
                body.rotation = targetRot;
            }
            anchor.transform.SetPositionAndRotation(targetPos, targetRot);
        }

        internal static void ApplyHandoverAnchorState(Anchor anchor, bool set, bool forceKinematic = false)
        {
            if (anchor == null) return;
            try
            {
                SetField?.SetValue(anchor, set);
                if (!set)
                    (GroundedField?.GetValue(anchor) as System.Collections.IList)?.Clear();
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[AnchorSync] Failed to apply handover anchor state: " + e.Message);
            }
            var body = anchor.GetComponent<Rigidbody>();
            if (body != null)
            {
                if (anchor.held == null)
                    body.isKinematic = forceKinematic || set || HooksHangMoreCompat.IsAttached(anchor);
                if (set) body.drag = anchor.anchorDrag;
            }
            if (Instance?._fleet != null)
            {
                var ctx = Instance.ForAnchor(anchor);
                if (ctx != null) ctx.ClientSet = set;
            }
            else if (Instance != null && Instance._anchor == anchor)
            {
                Instance.ClientSet = set;
            }
        }

        // Vanilla rewrites kinematic/trigger/interpolation each fixed step and can set the anchor.
        // Let it run for a local hand and for free host physics; remote copies are driven here.
        public bool SuppressPhysics(Anchor anchor) => SuppressPhysics(anchor, observeNativeStep: false);

        // A compatibility query is read-only. Only the actual native fixed-step prefix
        // samples the preceding completed step, without looking up the hull a second time.
        internal bool SuppressPhysics(Anchor anchor, bool observeNativeStep)
        {
            if (!Connected) return false;
            if (_fleet != null) return ForAnchor(anchor)?.SuppressPhysics(anchor, observeNativeStep) ?? false;
            if (anchor != _anchor) return false;
            bool held = LocalHeld;
            bool simulates = SessionGateway.SimulatesBoat(_boatId);
            bool suppressed = !held && (!simulates || _holder != 0 || HooksHangMoreCompat.IsAttached(anchor));
            if (observeNativeStep)
            {
                if (suppressed) ClearReleasedOutline();
                else _projectedLoad = false; // Native owns this step (including a predicted local hand).
                if (simulates && !suppressed && !held && _rope != null && anchor.IsSet())
                    _load.Observe(_rope.currentResistance, _rope.canPull);
                else
                    _load = default;
            }
            return suppressed;
        }

        // Vanilla clears just its red tension warning at the start of ExtraFixedUpdate.
        // On replicas that step is skipped; never change hover, the outline component or a local hand.
        private void ClearReleasedOutline()
        {
            if (_anchor != null && !LocalHeld) _anchor.enableRedOutline = false;
        }

        private void ResetLoad(bool becomingPassive = false)
        {
            _load = default;
            if ((_projectedLoad || becomingPassive) && _rope != null && !LocalHeld)
                _rope.currentResistance = 0f;
            _projectedLoad = false;
            ClearReleasedOutline();
        }

        private bool TryPrepareOutgoingRequest(bool held, bool transition, out uint request)
        {
            request = 0;
            if (Staging || !SessionGateway.HasRemoteAnchorWriter(_boatId))
            {
                if (!held) _haveReqLast = false;
                return false;
            }
            if (transition)
            {
                request = unchecked(++_nextRequest);
                if (request == 0) request = unchecked(++_nextRequest);
                _gate.ObserveHolder(0, 0);
                _gate.Begin(request);
            }
            return true;
        }

        private void SendRequest(bool held, bool transition, Vector3 throwVelocity = default(Vector3))
        {
            if (!TryPrepareOutgoingRequest(held, transition, out uint request)) return;
            long tick = _clock.ServerTick;
            bool onDeck = held && GameState.currentBoat == _boat;
            CoordFrame frame = onDeck ? CoordFrame.Boat : CoordFrame.World;
            Vector3 pos = onDeck ? _boat.InverseTransformPoint(_anchor.transform.position) : CoordSpace.LocalToReal(_anchor.transform.position);
            Vector3 vel;
            if (!held)
            {
                vel = (_body != null && !_body.isKinematic ? _body.velocity : Vector3.zero) + throwVelocity;
                if (vel == Vector3.zero && _haveReqLast && tick - _reqLastTick >= 15)
                {
                    Vector3 prevWorld = _reqLastFrame == CoordFrame.Boat && _boat != null
                        ? CoordSpace.LocalToReal(_boat.TransformPoint(_reqLastPos))
                        : _reqLastPos;
                    vel = (pos - prevWorld) / ((tick - _reqLastTick) / 1000f);
                }
                _haveReqLast = false;
            }
            else
            {
                vel = Vector3.zero;
                if (_haveReqLast && _reqLastFrame == frame && tick - _reqLastTick >= 15)
                    vel = (pos - _reqLastPos) / ((tick - _reqLastTick) / 1000f);
                else if (_body != null && !_body.isKinematic)
                    vel = onDeck ? _boat.InverseTransformDirection(_body.velocity) : _body.velocity;
                if (!_haveReqLast || _reqLastFrame != frame || tick - _reqLastTick >= 15)
                {
                    _reqLastFrame = frame;
                    _reqLastPos = pos;
                    _reqLastTick = tick;
                    _haveReqLast = true;
                }
            }
            var message = new AnchorRequestMsg
            {
                BoatIndex = _boatId, LayoutHash = _layoutHash, RequestId = request, Held = held,
                Tick = tick,
                Frame = frame,
                Pos = pos,
                Rot = onDeck ? Quaternion.Inverse(_boat.rotation) * _anchor.transform.rotation : _anchor.transform.rotation,
                Vel = vel,
                RopeLength = _rope.currentLength,
            };
            bool nonZeroVel = vel.sqrMagnitude > 1e-6f;
            bool stoppedVel = !nonZeroVel && _sentReqNonZeroVel;
            // The held-pose pass repeats nothing: an anchor carried without moving sends no packet.
            if (!transition && !stoppedVel && _sentRequest != null && _sentRequest.Frame == message.Frame && _sentRequest.RopeLength.Equals(message.RopeLength) &&
                (_sentRequest.Pos - message.Pos).sqrMagnitude <= 1e-6f && Quaternion.Angle(_sentRequest.Rot, message.Rot) <= 0.1f) return;
            _sentRequest = message;
            _sentReqNonZeroVel = nonZeroVel;
            bool sendReliable = transition || stoppedVel || !SessionGateway.CanSendUnreliable();
            SessionGateway.Send(message, sendReliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }
        private AnchorRequestMsg _sentRequest;
        private AnchorRequestMsg _remoteHeldPose;

        public void OnAnchorRequest(AnchorRequestMsg msg, NetPeer peer)
        {
            if (_fleet != null)
            {
                if (!Connected || SessionGateway.SenderNetId() == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "AnchorSync")) c.OnAnchorRequest(msg, peer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_boatId)) return;
            if (_anchor == null || _rope == null) return;
            uint actor = SessionGateway.SenderNetId();
            uint myNetId = SessionGateway.LocalNetId();
            if (actor == 0) return;
            uint currentHolder = LocalHeld ? myNetId : _holder;
            if (!AnchorStateGate.MayApplyRequest(actor, currentHolder, msg.Held))
            {
                // A late drop from another hand or a retry after the first drop
                // completed can receive current state, but cannot move the anchor.
                if (msg.RequestId != 0)
                {
                    var reply = CaptureState();
                    reply.RequesterNetId = actor; reply.RequestId = msg.RequestId;
                    SessionGateway.Send(reply, DeliveryMethod.ReliableOrdered);
                }
                return;
            }
            if (msg.RequestId == 0 && (!msg.Held || _holder != actor || msg.Tick < _remotePoseTick)) return;
            bool handChanged = _holder != (msg.Held ? actor : 0);
            _holder = msg.Held ? actor : 0;
            _remoteHeldPose = msg.Held ? msg : null;
            if (msg.Held)
            {
                _remoteTargetRopeLength = msg.RopeLength;
                _hasRemoteRopeLength = true;
                _remotePoseTick = msg.Tick;
            }
            else
            {
                _hasRemoteRopeLength = false;
                _rope.currentLength = msg.RopeLength;
                _rope.changed = true;
                _remotePoseTick = long.MinValue;
            }
            bool wasSet = _anchor.IsSet();
            MirrorSet(false);
            if (handChanged || !msg.Held) ForgetGround();
            // Drag as the game has it: the dug-in value only when a set anchor is picked up, then
            // melting while carried (ExtraFixedUpdate, suppressed here during a guest's carry). Set
            // on every pose it reached the drop at full strength and held the anchor in the air ~4 s.
            if (msg.Held && handChanged)
            {
                _carryStart = Time.time;
                if (wasSet && _body != null) _body.drag = _anchor.anchorDrag;
            }
            else if (!msg.Held)
            {
                MeltCarriedDrag();
            }
            if (handChanged || !msg.Held) { ClearPlayback(); _haveFrame = false; _haveLast = false; }
            Buffer(msg.Tick, msg.Frame, msg.Pos, msg.Rot, msg.Vel);
            EnsureSlaved(msg.Held);
            if (!msg.Held)
            {
                _slave.ApplyAt(_anchor.transform, msg.Tick);
                RestoreSlaved();
                if (_body != null) { _body.isKinematic = false; _body.velocity = msg.Frame == CoordFrame.Boat ? _boat.TransformDirection(msg.Vel) : msg.Vel; }
            }
            if (msg.RequestId != 0)
            {
                // Echo the final requested pose in the reply, not the previous interpolated host pose.
                var reply = CaptureState();
                reply.Frame = msg.Frame; reply.Pos = msg.Pos; reply.Rot = msg.Rot; reply.Vel = msg.Vel;
                QualifyFreeState(reply); // The unheld ACK must not undo capture's cable guard.
                reply.RequesterNetId = actor; reply.RequestId = msg.RequestId;
                SessionGateway.Send(reply, DeliveryMethod.ReliableOrdered);
                Plugin.Logger.LogInfo("[AnchorSync] request boat=" + _boatId + " actor=" + actor + " held=" + msg.Held + " request=" + msg.RequestId);
            }
            else if (msg.Held)
            {
                var poseState = CaptureState();
                _sentState = poseState;
                bool nonZeroVel = poseState.Vel.sqrMagnitude > 1e-6f;
                bool stoppedVel = !nonZeroVel && _sentStateNonZeroVel;
                bool sendReliable = stoppedVel || !SessionGateway.CanSendUnreliable();
                if (sendReliable) _stream.Sent(true);
                else _stream.MarkSentActive();
                _sentStateNonZeroVel = nonZeroVel;
                SessionGateway.Send(poseState, sendReliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            }
        }

        private AnchorStateMsg CaptureState()
        {
            var msg = new AnchorStateMsg();
            CaptureStateInto(msg, assignRevision: true);
            return msg;
        }

        private void CaptureStateInto(AnchorStateMsg state, bool assignRevision)
        {
            long tick = _clock.ServerTick;
            uint myNetId = SessionGateway.LocalNetId();
            uint holder = LocalHeld ? myNetId : _holder;
            state.BoatIndex = _boatId;
            state.LayoutHash = _layoutHash;
            state.Generation = 0;
            state.Revision = 0;
            state.RequesterNetId = 0;
            state.RequestId = 0;
            state.Set = _anchor.IsSet();
            state.Resistance = _load.Snapshot(state.Set ? _rope.currentResistance : 0f, _rope.canPull,
                _sentState?.Resistance ?? float.NaN, !assignRevision && state.Set && holder == 0, out state.CanPull);
            state.HolderNetId = holder;
            state.RopeLength = holder != 0 && holder != myNetId && _hasRemoteRopeLength ? _remoteTargetRopeLength : _rope.currentLength;
            if (holder != 0 && holder != myNetId && _remoteHeldPose != null)
            {
                var pose = _remoteHeldPose;
                state.Tick = pose.Tick;
                state.Frame = pose.Frame;
                state.Pos = pose.Pos;
                state.Rot = pose.Rot;
                state.Vel = pose.Vel;
                if (assignRevision) state.Revision = _revision = SessionCounters.NextRevision();
                return;
            }
            bool world = holder != 0
                ? (LocalHeld ? GameState.currentBoat != _boat : _frame != CoordFrame.Boat)
                : _anchor.IsSet() || _rope.currentLength * _rope.maxLength > DeployedLength;
            CoordFrame frame = world ? CoordFrame.World : CoordFrame.Boat;
            Vector3 pos = world ? CoordSpace.LocalToReal(_anchor.transform.position) : _boat.InverseTransformPoint(_anchor.transform.position);
            Vector3 vel = Vector3.zero;
            if (_haveLast && _lastFrame == frame && tick - _lastTick >= 15)
                vel = (pos - _lastPos) / ((tick - _lastTick) / 1000f);
            else if (!world && holder == 0 && _body != null && !_body.isKinematic && _boat != null)
            {
                Vector3 relWorldVel = _body.velocity;
                ConfigurableJoint j = _rope != null ? _rope.joint : null;
                if (j != null && j.connectedBody != null)
                    relWorldVel -= j.connectedBody.GetPointVelocity(_anchor.transform.position);
                vel = _boat.InverseTransformDirection(relWorldVel);
            }
            if (!_haveLast || _lastFrame != frame || tick - _lastTick >= 15)
            {
                _lastPos = pos; _lastTick = tick; _lastFrame = frame; _haveLast = true;
            }
            state.Tick = tick;
            state.Frame = frame;
            state.Pos = pos;
            state.Rot = world ? _anchor.transform.rotation : Quaternion.Inverse(_boat.rotation) * _anchor.transform.rotation;
            state.Vel = vel;
            // Validate at the simulator: cable length, fairlead and anchor are from the
            // same physics sample. A legitimate delayed world-space tow must not be
            // measured against the follower's currently *rendered* hull.
            QualifyFreeState(state);
            if (assignRevision) state.Revision = _revision = SessionCounters.NextRevision();
        }

        private void QualifyFreeState(AnchorStateMsg state)
        {
            if (state.HolderNetId != 0 || state.Set || HooksHangMoreCompat.IsAttached(_anchor) ||
                _boat == null || _rope.joint == null || _rope.joint.connectedBody == null) return;
            Vector3 sample = state.Frame == CoordFrame.Boat ? _boat.TransformPoint(state.Pos) : CoordSpace.RealToLocal(state.Pos);
            Quaternion worldRot = state.Frame == CoordFrame.Boat ? _boat.rotation * state.Rot : state.Rot;
            if (TryComputeHawseWorldPos(_boat, _rope, _rope.joint, worldRot, out Vector3 hawse) &&
                FreeAnchorPlayback.OutsideCable((sample - hawse).sqrMagnitude, state.RopeLength, _rope.maxLength))
            {
                state.Frame = CoordFrame.Boat;
                state.Pos = _boat.InverseTransformPoint(hawse);
                state.Rot = Quaternion.Inverse(_boat.rotation) * worldRot;
                state.Vel = Vector3.zero;
            }
        }

        private void SendState(bool reliable = false)
        {
            var state = CaptureState(); _sentState = state;
            _sentStateNonZeroVel = state.Vel.sqrMagnitude > 1e-6f;
            _stream.Sent(reliable);
            SessionGateway.Send(state, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }
        private readonly ChangeStream _stream = new ChangeStream();
        private AnchorStateMsg _sentState;
        private AnchorStateMsg _scratchState;
        private DomainResyncRetry _resyncRetry;
        /// <summary>Host: a client just bound this hull and has no state for it yet.</summary>
        public void Resync(ushort boat) { var context = _fleet?.Get(boat); if (context != null) context._stream.Reset(); }

        public void OnVesselTransition(in VesselTransition tr)
        {
            if (_fleet == null) return;
            if (tr.To == VesselAuthorityMode.ActiveSimulated)
            {
                InvalidateHull(tr.BoatIndex);
                var ctx = _fleet.Get(tr.BoatIndex);
                if (ctx != null) ctx.ActivateSimulatedAnchor();
                return;
            }
            if (tr.To == VesselAuthorityMode.Slaved || tr.To == VesselAuthorityMode.Staging)
            {
                foreach (var c in _fleet.Existing)
                {
                    if (c._boatId != tr.BoatIndex) continue;
                    c.ResetForSlaveTransition();
                    if (tr.To == VesselAuthorityMode.Staging)
                    {
                        c._resyncRetry.Reset();
                        if (!c.LocalHeld && !HooksHangMoreCompat.IsAttached(c._anchor))
                            c.EnsureSlaved(held: false);
                    }
                    break;
                }
                return;
            }
            if (tr.To == VesselAuthorityMode.HorizonIdle ||
                tr.To == VesselAuthorityMode.HorizonRemote ||
                tr.To == VesselAuthorityMode.Unmanaged)
            {
                foreach (var c in _fleet.Existing)
                {
                    if (c._boatId == tr.BoatIndex)
                    {
                        c.ResetLoad(becomingPassive: true);
                        c.ClearPlayback();
                        c._haveFrame = false;
                        c._resyncRetry.Reset();
                        break;
                    }
                }
            }
        }

        private void ActivateSimulatedAnchor()
        {
            if (_anchor == null) return;
            RestoreSlaved();
            _resyncRetry.Reset();
            bool attached = HooksHangMoreCompat.IsAttached(_anchor);
            if (!LocalHeld && !attached && !_anchor.IsSet() && _rope != null)
            {
                float maxLen = _rope.maxLength > 0.1f ? _rope.maxLength : 50f;
                PlaceUnsetAnchorWithinReach(_boat, _anchor, _rope, _rope.joint, Mathf.Clamp01(_rope.currentLength), maxLen);
            }
            if (_body != null && !LocalHeld)
            {
                bool shouldBeKin = _anchor.IsSet() || attached;
                _body.isKinematic = shouldBeKin;
                if (!shouldBeKin)
                {
                    ConfigurableJoint j = _rope != null ? _rope.joint : null;
                    if (j != null && j.connectedBody != null)
                        _body.velocity = j.connectedBody.GetPointVelocity(_anchor.transform.position);
                }
            }
            _sentState = null;
            _stream.Reset();
            if (Connected && SessionGateway.SimulatesBoat(_boatId))
                SendState(reliable: true);
        }

        private void ResetForSlaveTransition()
        {
            ResetLoad(becomingPassive: !SessionGateway.SimulatesBoat(_boatId));
            _gate = new AnchorStateGate();
            _resyncRetry.Arm();
            _holder = LocalHeld ? SessionGateway.LocalNetId() : 0u;
            _remoteHeldPose = null;
            _sentRequest = null;
            _sentState = null;
            _scratchState = null;
            _stream.Reset();
            _sentReqNonZeroVel = false;
            _sentStateNonZeroVel = false;
            _hasRemoteRopeLength = false;
            _haveFrame = false;
            _haveLast = false;
            _haveReqLast = false;
            _remotePoseTick = long.MinValue;
            ClearPlayback();
        }

        /// <summary>Invalidate a single hull's volatile anchor stream on change of writer.</summary>
        internal void ForgetRemoteWriter(ushort boat, bool resetBoatPoseReadiness = true)
        {
            if (_fleet == null) return;
            foreach (var c in _fleet.Existing)
                if (c._boatId == boat)
                {
                    if (SessionGateway.SimulatesBoat(boat))
                    {
                        // Only the stream mark changed. Never clear a simulator's real remote hand.
                        c._stream.Reset();
                        c._sentState = null;
                    }
                    else
                    {
                        c.ResetForSlaveTransition();
                        if (resetBoatPoseReadiness)
                            Runtime.CoopBehaviour.Instance?.Boats?.ResetRemotePoseReadiness(boat);
                    }
                    return;
                }
        }

        // A newly usable route or genuinely reopened fence may arrive after the
        // first-send/resync budget was spent. This is not a handover: preserve
        // the current exact pending pickup/drop and its authoritative holder.
        internal void RefreshAnchorBaseline(ushort boat, bool writer)
        {
            if (_fleet == null) return;
            foreach (var c in _fleet.Existing)
                if (c._boatId == boat)
                {
                    if (writer) c._stream.Reset();
                    else c._resyncRetry.Arm();
                    return;
                }
        }

        /// <summary>Allow resync requests again after bubble/leader transitions.</summary>
        public void ResetClientResync()
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Existing) c.ResetClientResync();
                return;
            }
            ResetForSlaveTransition();
        }
        private void AskResync(float dt)
        {
            if (!GameState.playing || GameState.currentlyLoading) return;
            if (!_resyncRetry.ShouldSendNow(dt)) return;
            SessionGateway.Send(new ResyncRequestMsg { BoatIndex = _boatId, Domain = ResyncDomain.Anchor }, DeliveryMethod.ReliableOrdered);
        }
        private static bool Changed(AnchorStateMsg a, AnchorStateMsg b)
        {
            if (a == null || a.Frame != b.Frame || a.Set != b.Set || a.CanPull != b.CanPull ||
                AnchorLoadWindow.LoadChanged(a.Resistance, b.Resistance) ||
                a.HolderNetId != b.HolderNetId || Mathf.Abs(a.RopeLength - b.RopeLength) > 1e-4f)
                return true;
            bool unheld = a.HolderNetId == 0 && b.HolderNetId == 0;
            float posEpsSq = unheld ? 4e-4f : 1e-4f;
            float rotEpsDeg = unheld ? 0.5f : 0.1f;
            return (a.Pos - b.Pos).sqrMagnitude > posEpsSq || Quaternion.Angle(a.Rot, b.Rot) > rotEpsDeg;
        }

        public void OnAnchorState(AnchorStateMsg msg, NetPeer peer)
        {
            if (_fleet != null)
            {
                if (!Connected || !SessionGateway.IsFromServer(peer)) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "AnchorSync")) c.OnAnchorState(msg, peer);
                return;
            }
            if (Staging || !SessionGateway.DrivesRemoteBoat(_boatId)) return;
            uint myNetId = SessionGateway.LocalNetId();
            if (_anchor == null || _rope == null) return;
            bool rejectedPickup = LocalHeld &&
                _gate.IsPickupDenied(msg.RequesterNetId, msg.RequestId, myNetId, msg.HolderNetId);
            if (!_gate.Receive(msg.Revision, msg.RequesterNetId, msg.RequestId, myNetId)) return;
            _gate.ObserveHolder(myNetId, msg.HolderNetId);
            if (LocalHeld)
            {
                // A mere snapshot cannot take a locally held anchor. Only the matching
                // reply to the pending pickup may retract that predicted hand.
                if (!rejectedPickup || !CancelDeniedPickup()) return;
            }
            // The simulator supplies the native pair. The winch still owns input, rotation and payout.
            _rope.canPull = msg.CanPull;
            _rope.currentResistance = msg.Resistance;
            _projectedLoad = true;
            bool changed = _holder != msg.HolderNetId;
            _holder = msg.HolderNetId;
            if (changed) { ClearPlayback(); _haveFrame = false; }
            EnsureSlaved(_holder != 0);
            // Free-anchor payout belongs to ControlsSync (which protects a locally held winch).
            if (_holder != 0)
            {
                _remoteTargetRopeLength = msg.RopeLength;
                _hasRemoteRopeLength = true;
            }
            else
            {
                _hasRemoteRopeLength = false;
                if (msg.RequesterNetId == myNetId && msg.RequestId != 0)
                {
                    _rope.currentLength = msg.RopeLength;
                    _rope.changed = true;
                }
            }
            MirrorSet(msg.Set);
            _resyncRetry.ObserveSample(usable: true);
            Buffer(msg.Tick, msg.Frame, msg.Pos, msg.Rot, msg.Vel);
            if (rejectedPickup) _slave.ApplyAt(_anchor.transform, msg.Tick);
        }

        private bool CancelDeniedPickup()
        {
            var pointer = _anchor.held;
            if (pointer == null || pointer.GetHeldItem() != _anchor) return false;
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
                pointer.DropItem();
            if (LocalHeld) return false;
            ClearReleasedOutline();
            _sentRequest = null;
            _sentReqNonZeroVel = _haveReqLast = false;
            ForgetGround();
            return true;
        }

        /// <summary>Apply the drag decay suppressed in ExtraFixedUpdate during a guest's carry.</summary>
        private void MeltCarriedDrag()
        {
            if (_body == null) return;
            float melted = _body.drag - Mathf.Max(0f, Time.time - _carryStart) * _anchor.anchorDrag * 0.25f;
            _body.drag = Mathf.Max(_anchor.anchorDragUp, melted);
        }

        /// <summary>
        /// Forget the ground the anchor touched. The game adds to that list on OnCollisionEnter and
        /// removes on OnCollisionExit; while a hand carries the anchor its collider is a trigger and
        /// no exit comes. On the host the list then still held the seabed or the dock after a guest
        /// let go, and ExtraFixedUpdate dug the anchor in where it was let go — in the air — until
        /// the rope tore it loose seconds later. Emptied on pickup and drop, it fills again when the
        /// anchor really lands.
        /// </summary>
        private void ForgetGround()
        {
            try { (GroundedField?.GetValue(_anchor) as System.Collections.IList)?.Clear(); }
            catch (Exception e) { Plugin.Logger.LogWarning("[AnchorSync] groundedCols boat " + _boatId + ": " + e.Message); }
        }

        private void MirrorSet(bool value)
        {
            ClientSet = value;
            try { SetField?.SetValue(_anchor, value); }
            catch (Exception e) { Plugin.Logger.LogWarning("[AnchorSync] Не удалось установить set лодки " + _boatId + ": " + e.Message); }
        }

        private FreeAnchorPlayback _freePlayback;
        private void ClearPlayback()
        {
            _slave?.Clear();
            _freePlayback = default;
        }

        private void Buffer(long tick, CoordFrame frame, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            if (!_haveFrame || _frame != frame)
            {
                _frame = frame; _haveFrame = true;
            }
            _slave.Push(tick, frame, _boatId, pos, rot, vel);
        }

        public void ApplyRemote()
        {
            if (!Connected || Time.timeScale <= 0.0001f) return;
            if (_fleet != null) { foreach (var c in _fleet.Values) c.ApplyRemote(); return; }
            if (Staging || LocalHeld || _gate.HasPending || _anchor == null || !_slave.HasData ||
                (_holder == 0 && HooksHangMoreCompat.IsAttached(_anchor))) return;
            bool simulates = SessionGateway.SimulatesBoat(_boatId);
            if (!simulates && !SessionGateway.DrivesRemoteBoat(_boatId)) return;
            if (simulates && _holder == 0) return;
            _slave.InterpDelayMs = simulates ? 0f : 100f;
            EnsureSlaved(_holder != 0);
            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            if (!simulates && _holder == 0)
            {
                var boats = Runtime.CoopBehaviour.Instance?.Boats;
                double hullTick = 0;
                bool fresh = boats != null && boats.HasAppliedRemotePose(_boatId) && boats.TryGetRenderTick(_boatId, out hullTick);
                double tick = _freePlayback.Select(fresh, hullTick, serverNow - _slave.InterpDelayMs, out bool prune);
                if (prune) _slave.ApplyAt(_anchor.transform, tick);
                else _slave.PreviewAt(_anchor.transform, tick);
                return;
            }
            PlayerSync.ApplyCarriedPose(_slave, _anchor.transform, _holder, localNow, serverNow);
        }

        private void EnsureSlaved(bool held)
        {
            if (!_slaved)
            {
                if (_body != null) { _previousKinematic = _body.isKinematic; _previousInterpolation = _body.interpolation; }
                if (_collider != null) _previousTrigger = _collider.isTrigger;
                _slaved = true;
            }
            if (_body != null) { _body.isKinematic = true; _body.interpolation = RigidbodyInterpolation.None; }
            if (_collider != null) _collider.isTrigger = held;
        }

        private void RestoreSlaved()
        {
            if (!_slaved) return;
            if (_body != null) { _body.isKinematic = _previousKinematic; _body.interpolation = _previousInterpolation; }
            if (_collider != null) _collider.isTrigger = _previousTrigger;
            _slaved = false;
            ClearPlayback(); _haveFrame = false;
        }

        public void ClearRemoteActor(uint actor)
        {
            if (_fleet != null) { foreach (var c in _fleet.Existing) c.ClearRemoteActor(actor); return; }
            if (!SessionGateway.SimulatesBoat(_boatId) || actor == 0 || _holder != actor) return;
            _holder = LocalHeld ? SessionGateway.LocalNetId() : 0; _remoteHeldPose = null; _hasRemoteRopeLength = false; _remotePoseTick = long.MinValue; RestoreSlaved(); _haveLast = false;
            if (!LocalHeld && _anchor != null)
            {
                ForgetGround();
                MeltCarriedDrag();
                if (_body != null) _body.isKinematic = _anchor.IsSet();
            }
            if (Connected && _anchor != null) SendState(reliable: true);
        }

        public void InvalidateHull(ushort boat)
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Existing)
                {
                    if (c._boatId == boat)
                    {
                        c.InvalidateHull(boat);
                        break;
                    }
                }
                _fleet.Invalidate(boat);
                return;
            }
            if (_boatId != boat) return;
            ResetLoad();
            if (_slaved)
            {
                // Preserve authoritative kinematic state set by handover before RestoreSlaved resets it.
                if (_body != null && !LocalHeld)
                    _previousKinematic = _body.isKinematic;
                RestoreSlaved();
            }
            _gate = new AnchorStateGate();
            _holder = LocalHeld ? SessionGateway.LocalNetId() : 0;
            _remoteHeldPose = null;
            _sentRequest = null;
            _sentState = null;
            _scratchState = null;
            _stream.Reset();
            _resyncRetry.Reset();
            _hasRemoteRopeLength = false;
            _haveFrame = false;
            _haveLast = false;
            _haveReqLast = false;
            _sentReqNonZeroVel = false;
            _sentStateNonZeroVel = false;
            _remotePoseTick = long.MinValue;
            _remoteTargetRopeLength = 0f;
            ClearPlayback();
        }

        public void Clear()
        {
            if (_fleet != null) { _fleet.Clear(); return; }
            ResetLoad();
            _gate = new AnchorStateGate();
            _holder = 0;
            _remoteHeldPose = null;
            _sentRequest = null;
            _sentState = null;
            _scratchState = null;
            _stream.Reset();
            _resyncRetry.Reset();
            _hasRemoteRopeLength = false;
            _haveFrame = false;
            _haveLast = false;
            _haveReqLast = false;
            _sentReqNonZeroVel = false;
            _sentStateNonZeroVel = false;
            _remotePoseTick = long.MinValue;
            _remoteTargetRopeLength = 0f;
            ClientSet = false;
            RestoreSlaved();
            // A remote pickup may have released an anchor that was originally set.
            // Restore interpolation/collision bookkeeping, but keep the current physical set-state.
            if (_body != null && _anchor != null && !LocalHeld) _body.isKinematic = _anchor.IsSet();
        }
    }
}
