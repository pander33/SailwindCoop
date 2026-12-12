using System;
using System.Reflection;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.Sync
{
    public sealed partial class ControlsSync
    {
        private ControlTrack[] _ropeTracks = Array.Empty<ControlTrack>(), _wheelTracks = Array.Empty<ControlTrack>();
        private bool[] _ropeDirty = Array.Empty<bool>(), _wheelDirty = Array.Empty<bool>();
        private bool[] _ropeSentUnreliable = Array.Empty<bool>(), _wheelSentUnreliable = Array.Empty<bool>();
        private float[] _wheelInput = Array.Empty<float>();
        // A held winch or wheel sends a request stream. Every snapshot already carries the latest
        // acknowledgement per control, so the guaranteed copy is sent at most this often instead of
        // one full reliable ControlState per request.
        private const float ReplyInterval = 0.25f;
        private bool _replyOwed;
        private float _replyTimer;
        private UnityEngine.Quaternion[] _prevTickRots = Array.Empty<UnityEngine.Quaternion>();
        private bool _havePrevTickRots;
        private bool _hingesMoving;
        private float _controlsActiveUntil;
        private float _lastHingeEvalAt;
        private readonly ChangeStream _stream = new ChangeStream();
        private ControlStateMsg _sentState;
        private bool _hasRemoteControlsBaseline;
        private float _nextResyncAt;
        private int _resyncAttempts;
        /// <summary>Host: a client just bound this hull and has no state for it yet.</summary>
        public void Resync(ushort boat)
        {
            var context = _fleet?.Get(boat);
            if (context == null) return;
            context._stream.Reset();
            context._hingesMoving = false;
            context._lastHingeEvalAt = 0f;
        }
        /// <summary>Client: allow resync request to fire again after bubble/leader transitions.</summary>
        public void ResetClientResync()
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Existing) c.ResetClientResync();
                return;
            }
            _hasRemoteControlsBaseline = false;
            _nextResyncAt = 0f;
            _resyncAttempts = 0;
            ResetControlTracks();
            if (_remoteLenSlew.Length > 0) Array.Clear(_remoteLenSlew, 0, _remoteLenSlew.Length);
            if (_remoteAckActor.Length > 0) Array.Clear(_remoteAckActor, 0, _remoteAckActor.Length);
            if (_remoteAckRequest.Length > 0) Array.Clear(_remoteAckRequest, 0, _remoteAckRequest.Length);
            if (_remoteTargetLen.Length > 0) Array.Clear(_remoteTargetLen, 0, _remoteTargetLen.Length);
            if (_remoteWheelLeaseUntil.Length > 0) Array.Clear(_remoteWheelLeaseUntil, 0, _remoteWheelLeaseUntil.Length);
            if (_remoteWheelApplied.Length > 0) Array.Clear(_remoteWheelApplied, 0, _remoteWheelApplied.Length);
            if (_remoteWheelTarget.Length > 0) Array.Clear(_remoteWheelTarget, 0, _remoteWheelTarget.Length);
            if (_ropeHostPending.Length > 0) Array.Clear(_ropeHostPending, 0, _ropeHostPending.Length);
            if (_wheelHostPending.Length > 0) Array.Clear(_wheelHostPending, 0, _wheelHostPending.Length);
            if (_ropeAckTick.Length > 0) Array.Clear(_ropeAckTick, 0, _ropeAckTick.Length);
            _replyOwed = false;
            _replyTimer = 0f;
        }
        private void AskResync()
        {
            if (_hasRemoteControlsBaseline || _resyncAttempts >= 4 ||
                !SessionGateway.IsGameplayConnected(_net) || !GameState.playing || GameState.currentlyLoading) return;
            float now = UnityEngine.Time.unscaledTime;
            if (now < _nextResyncAt) return;
            _nextResyncAt = now + 2f;
            _resyncAttempts++;
            SessionGateway.Send(_net, new ResyncRequestMsg { BoatIndex = _boatId, Domain = ResyncDomain.Controls }, DeliveryMethod.ReliableOrdered);
        }
        private static bool InputsOrEpochsDiffer(ControlStateMsg a, ControlStateMsg b)
        {
            if (a == null || a.WheelInputs.Length != b.WheelInputs.Length || a.Lengths.Length != b.Lengths.Length ||
                a.Rotations.Length != b.Rotations.Length || a.WheelLocks.Length != b.WheelLocks.Length ||
                a.RopeEpochs.Length != b.RopeEpochs.Length || a.WheelEpochs.Length != b.WheelEpochs.Length) return true;
            for (int i = 0; i < a.WheelInputs.Length; i++) if (Math.Abs(a.WheelInputs[i] - b.WheelInputs[i]) > 1e-4f || a.WheelLocks[i] != b.WheelLocks[i]) return true;
            for (int i = 0; i < a.Lengths.Length; i++) if (Math.Abs(a.Lengths[i] - b.Lengths[i]) > 1e-4f) return true;
            return EpochsDiffer(a.RopeEpochs, b.RopeEpochs) || EpochsDiffer(a.WheelEpochs, b.WheelEpochs);
        }
        private static float MaxRotationDeltaDeg(UnityEngine.Quaternion[] a, UnityEngine.Quaternion[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return a != null && b != null && a.Length != b.Length ? 180f : 0f;
            float maxDeg = 0f;
            for (int i = 0; i < a.Length; i++)
            {
                float deg = UnityEngine.Quaternion.Angle(a[i], b[i]);
                if (deg > maxDeg) maxDeg = deg;
            }
            return maxDeg;
        }
        private void EvaluateControlActivity(out bool isCrewed, out bool anyPlayerNear)
        {
            isCrewed = false;
            anyPlayerNear = false;
            if (_boundBoat == null) return;
            var players = Runtime.CoopBehaviour.Instance?.Players;
            if (players != null)
            {
                var localBoat = players.LocalBoat;
                if (localBoat != null && (localBoat == _boundBoat || localBoat.IsChildOf(_boundBoat)))
                {
                    isCrewed = true;
                    anyPlayerNear = true;
                    return;
                }
                if (players.AnyRemoteOnBoat(_boatId))
                {
                    isCrewed = true;
                    anyPlayerNear = true;
                    return;
                }
                var localPlayer = players.LocalPlayer;
                if (localPlayer != null &&
                    (localPlayer.position - _boundBoat.position).sqrMagnitude <= ControlStreamPolicy.ActiveCrewRadius * ControlStreamPolicy.ActiveCrewRadius)
                {
                    anyPlayerNear = true;
                    return;
                }
            }
            if (BoatAuthority.Instance != null && BoatAuthority.Instance.AnyActorNear(_boundBoat, ControlStreamPolicy.ActiveCrewRadius))
                anyPlayerNear = true;
        }
        private static bool EpochsDiffer(ControlEpoch[] a, ControlEpoch[] b)
        {
            for (int i = 0; i < a.Length; i++)
                if (a[i].Revision != b[i].Revision || a[i].Requester != b[i].Requester || a[i].RequestId != b[i].RequestId) return true;
            return false;
        }
        private static readonly FieldInfo WheelLocked = typeof(GPButtonSteeringWheel).GetField("locked", BindingFlags.NonPublic | BindingFlags.Instance);
        private static readonly HarmonyLib.AccessTools.FieldRef<GPButtonSteeringWheel, bool> WheelLockedRef = InitControlsFieldRef<GPButtonSteeringWheel, bool>("locked");
        private static readonly HarmonyLib.AccessTools.FieldRef<GoPointerButton, GoPointer> StickyClickedByRef = InitControlsFieldRef<GoPointerButton, GoPointer>("stickyClickedBy");
        private static readonly HarmonyLib.AccessTools.FieldRef<GPButtonSteeringWheel, TouchRotateHandle> WheelRotHandleRef = InitControlsFieldRef<GPButtonSteeringWheel, TouchRotateHandle>("rotHandle");
        private static readonly HarmonyLib.AccessTools.FieldRef<TouchRotateHandle, bool> HandleDebugGrabbedRef = InitControlsFieldRef<TouchRotateHandle, bool>("debugGrabbed");
        private static readonly HarmonyLib.AccessTools.FieldRef<TouchRotateHandle, UnityEngine.Object> HandleGrabbableRef = InitControlsFieldRef<TouchRotateHandle, UnityEngine.Object>("grabbable");
        private static readonly Action<GPButtonSteeringWheel> ApplyRudderDelegate = InitApplyRudderDelegate();

        private static HarmonyLib.AccessTools.FieldRef<T, TField> InitControlsFieldRef<T, TField>(string name)
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<T, TField>(name); }
            catch { return null; }
        }

        private static Action<GPButtonSteeringWheel> InitApplyRudderDelegate()
        {
            try
            {
                var mi = typeof(GPButtonSteeringWheel).GetMethod("ApplyRudderRotation", BindingFlags.NonPublic | BindingFlags.Instance);
                return mi != null ? HarmonyLib.AccessTools.MethodDelegate<Action<GPButtonSteeringWheel>>(mi) : null;
            }
            catch { return null; }
        }

        internal static bool Locked(GPButtonSteeringWheel wheel)
        {
            if (WheelLockedRef != null) return WheelLockedRef(wheel);
            if (WheelLocked == null) throw new MissingFieldException("GPButtonSteeringWheel", "locked");
            return (bool)WheelLocked.GetValue(wheel);
        }
        internal static bool WheelHeld(GPButtonSteeringWheel wheel)
            => wheel != null && (wheel.IsCliked() ||
                (StickyClickedByRef != null ? StickyClickedByRef(wheel) : ItemComponents.Read<GoPointer>(wheel, "stickyClickedBy")) != null ||
                Grabbed(WheelRotHandleRef != null ? WheelRotHandleRef(wheel) : ItemComponents.Read<TouchRotateHandle>(wheel, "rotHandle")) ||
                HelmVRCompat.IsGrabbed(wheel));
        private static bool WinchHeld(GPButtonRopeWinch winch)
            => winch != null && (Grabbed(winch.rotHandle) || HelmVRCompat.IsGrabbed(winch));
        // TouchRotateHandle creates its OVRGrabbable in Start. A handle that never started (inactive
        // object, no VR rig) has none, and the game's own IsGrabbed() throws on it.
        internal static bool Grabbed(TouchRotateHandle handle)
        {
            if (handle == null) return false;
            if (HandleDebugGrabbedRef != null ? HandleDebugGrabbedRef(handle) : ItemComponents.Read<bool>(handle, "debugGrabbed")) return true;
            var grabbable = HandleGrabbableRef != null ? HandleGrabbableRef(handle) : ItemComponents.Read<UnityEngine.Object>(handle, "grabbable");
            return grabbable != null && handle.IsGrabbed();
        }
        private static ControlTrack[] Tracks(int count)
        { var tracks = new ControlTrack[count]; for (int i = 0; i < count; i++) tracks[i] = new ControlTrack(); return tracks; }
        private void ResetControlTracks()
        {
            _ropeTracks = Tracks(_ropes.Length); _wheelTracks = Tracks(_wheels.Length);
            _ropeDirty = new bool[_ropes.Length]; _wheelDirty = new bool[_wheels.Length];
            _ropeSentUnreliable = new bool[_ropes.Length]; _wheelSentUnreliable = new bool[_wheels.Length];
            _wheelInput = new float[_wheels.Length];
        }
        private uint Request(ControlTrack track)
        { uint request = SessionCounters.NextRequest(); track.Gate.Begin(request); return request; }
        private void ApplyWheel(GPButtonSteeringWheel wheel, float input, bool locked)
        {
            InputScopePatches.EnsureWheelRestRotation(wheel);
            wheel.currentInput = input;
            if (WheelLockedRef != null) WheelLockedRef(wheel) = locked;
            else
            {
                if (WheelLocked == null) throw new MissingFieldException("GPButtonSteeringWheel", "locked");
                WheelLocked.SetValue(wheel, locked);
            }
            if (ApplyRudderDelegate != null)
            {
                ApplyRudderDelegate(wheel);
                return;
            }
            if (_miApplyRudder == null) _miApplyRudder = typeof(GPButtonSteeringWheel).GetMethod("ApplyRudderRotation", BindingFlags.NonPublic | BindingFlags.Instance);
            if (_miApplyRudder == null) throw new MissingMethodException("GPButtonSteeringWheel", "ApplyRudderRotation");
            _miApplyRudder.Invoke(wheel, null);
        }
        internal static void ApplyWheelDirect(GPButtonSteeringWheel wheel, float input, bool locked)
        {
            if (wheel == null) return;
            InputScopePatches.EnsureWheelRestRotation(wheel);
            wheel.currentInput = input;
            if (WheelLockedRef != null) WheelLockedRef(wheel) = locked;
            else if (WheelLocked != null) WheelLocked.SetValue(wheel, locked);
            if (ApplyRudderDelegate != null)
            {
                ApplyRudderDelegate(wheel);
                return;
            }
            var mi = typeof(GPButtonSteeringWheel).GetMethod("ApplyRudderRotation", BindingFlags.NonPublic | BindingFlags.Instance);
            mi?.Invoke(wheel, null);
        }
        internal bool IsRemotelySimulatedWheel(GPButtonSteeringWheel wheel)
        {
            if (wheel == null || !SessionGateway.IsGameplayConnected(_net)) return false;
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values)
                    if (Array.IndexOf(c._wheels, wheel) >= 0)
                        return SessionGateway.DrivesRemoteBoat(_net, c._boatId);
                return false;
            }
            return Array.IndexOf(_wheels, wheel) >= 0 && SessionGateway.DrivesRemoteBoat(_net, _boatId);
        }
        internal void NotifyWheelInput(GPButtonSteeringWheel wheel)
        {
            if (InteractionContext.Suppressed || !SessionGateway.IsGameplayConnected(_net)) return;
            if (_fleet != null)
            { foreach (var c in _fleet.Values) if (Array.IndexOf(c._wheels, wheel) >= 0) { c.NotifyWheelInput(wheel); return; } return; }
            if (!SessionGateway.DrivesRemoteBoat(_net, _boatId)) return;
            int i = Array.IndexOf(_wheels, wheel); if (i < 0) return;
            _wheelDirty[i] = true; _wheelInput[i] = wheel.currentInput; _wheelHostPending[i] = false;
        }
        internal void NotifyWheelLock(GPButtonSteeringWheel wheel)
        {
            if (InteractionContext.Suppressed || !SessionGateway.IsGameplayConnected(_net)) return;
            if (_fleet != null)
            { foreach (var c in _fleet.Values) if (Array.IndexOf(c._wheels, wheel) >= 0) { c.NotifyWheelLock(wheel); return; } return; }
            int i = Array.IndexOf(_wheels, wheel); if (i < 0) return;
            if (SessionGateway.SimulatesBoat(_net, _boatId)) SendState(null, false, true);
            else if (SessionGateway.DrivesRemoteBoat(_net, _boatId))
            {
                _wheelDirty[i] = false; _wheelSentUnreliable[i] = false; _wheelInput[i] = wheel.currentInput; _wheelHostPending[i] = false;
                SessionGateway.Send(_net, new WheelLockRequestMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = (ushort)i,
                    Locked = Locked(wheel), Input = wheel.currentInput, RequestId = Request(_wheelTracks[i]) }, DeliveryMethod.ReliableOrdered);
            }
        }
        public void OnWheelLockRequest(WheelLockRequestMsg msg, NetPeer peer)
        {
            if (_fleet != null)
            {
                if (!SessionGateway.IsConnected(_net) || !GameState.playing || GameState.currentlyLoading || SessionGateway.SenderNetId(_net, peer) == 0) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "ControlsSync")) c.OnWheelLockRequest(msg, peer);
                return;
            }
            if (!SessionGateway.SimulatesBoat(_net, _boatId)) return;
            RefreshNodes(); int i = msg.Index;
            if (i >= _wheels.Length || _wheels[i] == null) return;
            uint actor = SessionGateway.SenderNetId(_net, peer);
            if (actor == 0 || !_wheelTracks[i].Requests.Accept(actor, msg.RequestId, false)) return;
            using (InteractionContext.Begin(InteractionSource.RemoteApply)) ApplyWheel(_wheels[i], msg.Input, msg.Locked);
            if (i < _remoteWheelLeaseUntil.Length) _remoteWheelLeaseUntil[i] = 0f;
            _wheelTracks[i].Acknowledge(actor, msg.RequestId);
            SendState(null, false, true);
        }
    }
}
