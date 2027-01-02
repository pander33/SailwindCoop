using System;
using System.Collections.Generic;
using System.Reflection;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MooringSync
    {
        private sealed class Carry
        {
            internal PickupableItem Item;
            internal ushort Index;
            internal byte Part;
            internal uint Holder, Revision, Request, AckActor, AckRequest, AcceptedPickup, AcceptedPickupLayout;
            internal NativePickupContext NativePickup;
            internal NativeMooringCancelLedger NativeCancelLedger;
            internal bool FromDock, Slaved, PreviousKinematic, Sent, HasVelHistory, SentReqNonZeroVel, SentStateNonZeroVel;
            internal Vector3 SentPos, VelLastPos; internal Quaternion SentRot; internal CoordFrame SentFrame, VelLastFrame; internal uint SentHolder;
            internal long VelLastTick;
            internal float HideVisualAt = float.NegativeInfinity;
            internal readonly ChangeStream Stream = new ChangeStream();
            internal int PreviousLayer;
            internal CoordFrame Frame;
            internal MooringCarryRequestMsg RemoteHeldPose;
            internal readonly SupportPoseBuffer Pose = new SupportPoseBuffer();
            internal readonly ItemStateGate Gate = new ItemStateGate();
            internal readonly ItemRequestOrder Order = new ItemRequestOrder();
        }
        private sealed class NativePickupContext
        {
            internal uint Actor, Leader, Request, Generation, LayoutHash, Bubble;
            internal ulong Session, World;
            internal Func<bool> ScopeCurrent;
        }

        private readonly Dictionary<int, Carry> _carries = new Dictionary<int, Carry>();
        private float _carryTimer;
        private Carry CarryFor(ushort index, byte part)
        {
            if (part > 1 || _bm?.ropes == null || index >= _bm.ropes.Length || _bm.ropes[index] == null) return null;
            int key = index * 2 + part;
            if (_carries.TryGetValue(key, out var carry)) return carry;
            var rope = _bm.ropes[index];
            PickupableItem item = part == 0 ? (PickupableItem)rope : ItemComponents.Read<MooringRopeLengthAdjuster>(rope, "lengthAdjuster");
            if (item == null) return null;
            carry = new Carry { Item = item, Index = index, Part = part }; carry.Pose.InterpDelayMs = SessionGateway.SimulatesBoat(_boatId) ? 0 : 100;
            _carries[key] = carry; return carry;
        }
        private bool LocateCarry(PickupableItem item, out Carry carry)
        {
            carry = null;
            var rope = item as PickupableBoatMooringRope ?? (item as MooringRopeLengthAdjuster)?.mooringRope;
            int index = IndexOf(rope);
            if (index < 0) return false;
            carry = CarryFor((ushort)index, (byte)(item is MooringRopeLengthAdjuster ? 1 : 0)); return carry != null;
        }
        private bool CarryPending(ushort index)
        {
            return (_carries.TryGetValue(index * 2, out var rope) && rope.Gate.Pending) ||
                (_carries.TryGetValue(index * 2 + 1, out var adjuster) && adjuster.Gate.Pending);
        }
        internal void NotifyCarry(PickupableItem item, bool held)
        {
            if (InteractionContext.Suppressed) return;
            NotifyCarryCore(item, held);
        }

        internal static void ForceNotifyDrop(PickupableItem item)
        {
            if (item == null || item.held != null) return;
            Instance?.NotifyCarryCore(item, held: false);
        }

        private void NotifyCarryCore(PickupableItem item, bool held)
        {
            if (item == null || !SessionGateway.IsGameplayConnected() || !CoordSpace.Ready) return;
            if (_fleet != null)
            { foreach (var c in _fleet.Values) if (c.LocateCarry(item, out var unused)) { c.NotifyCarryCore(item, held); return; } return; }
            if (!LocateCarry(item, out var carry)) return;
            if (!held && item.held != null) return;
            if (held && carry.Part == 0)
            {
                if (_pendingThrows.TryGetValue(carry.Index, out var previousThrow) && previousThrow.NativeFence != null)
                    MooringCarryPatches.RetireNativeThrow(previousThrow.Rope, previousThrow.NativeFence);
                _pendingThrows.Remove(carry.Index);
                _nativeThrowCancels.Remove(carry.Index);
                _dockRequests.Remove(carry.Index);
                CancelHandoverRetry(carry.Index);
            }
            if (!held && carry.Part == 0 && _pendingThrows.TryGetValue(carry.Index, out var pendingThrow))
            {
                // KeepHolder alive until ThrowRopeSequence completes and sends Moor -> Drop reliably.
                pendingThrow.DeferredDrop = true;
                return;
            }
            RestoreCarry(carry); carry.Holder = held ? SessionGateway.LocalNetId() : 0; carry.Pose.Clear();
            carry.AcceptedPickup = 0;
            carry.AcceptedPickupLayout = 0;
            carry.NativePickup = null;
            carry.RemoteHeldPose = null;
            carry.HasVelHistory = false;
            carry.SentReqNonZeroVel = false;
            if (!held) carry.SentStateNonZeroVel = false;
            if (item is MooringRopeLengthAdjuster adjuster) carry.FromDock = ItemComponents.Read<bool>(adjuster, "pickedUpFromMooring");
            if (SessionGateway.DrivesRemoteBoat(_boatId)) SendCarryRequest(carry, held ? MooringCarryAction.Pickup : MooringCarryAction.Drop);
            else if (SessionGateway.SimulatesBoat(_boatId)) SendCarryState(carry, true);
            Remember("out " + (held ? "pickup" : "drop") + " #" + carry.Index + (carry.Part == 0 ? " rope" : " adjuster"));
            Plugin.Logger.LogInfo("[MooringSync] Local carry " + (held ? "pickup" : "drop") + " boat=" + _boatId + " rope #" + carry.Index +
                (carry.Part == 0 ? " end" : " coil"));
        }
        private void CaptureCarry(Carry carry, MooringCarryBody msg)
        {
            bool local = carry.Item.held != null;
            bool throwingLocal = !local && carry.Part == 0 && HasPendingThrow(carry.Index);
            if (local && carry.Item is MooringRopeLengthAdjuster adjuster)
                carry.FromDock = ItemComponents.Read<bool>(adjuster, "pickedUpFromMooring");
            bool onDeck = local ? GameState.currentBoat == _boundBoat : (throwingLocal ? false : carry.Frame == CoordFrame.Boat);
            // A free endpoint remains in the boat frame until MoorTo reparents it to a dock.
            if (carry.Holder == 0 && !throwingLocal) onDeck = carry.Part == 1 || !_bm.ropes[carry.Index].IsMoored();
            msg.BoatIndex = _boatId; msg.LayoutHash = _layoutHash; msg.Index = carry.Index; msg.Part = carry.Part;
            msg.Frame = onDeck ? CoordFrame.Boat : CoordFrame.World; msg.Tick = _clock.ServerTick;
            msg.Pos = onDeck ? _boundBoat.InverseTransformPoint(carry.Item.transform.position) : CoordSpace.LocalToReal(carry.Item.transform.position);
            msg.Rot = onDeck ? Quaternion.Inverse(_boundBoat.rotation) * carry.Item.transform.rotation : carry.Item.transform.rotation;
            msg.HolderNetId = (local || throwingLocal) ? SessionGateway.LocalNetId() : carry.Holder; msg.Held = msg.HolderNetId != 0;
            msg.FromDock = carry.FromDock; msg.LinkPending = _dockRequests.ContainsKey(carry.Index);
            if (!local && !throwingLocal && msg.Held && carry.RemoteHeldPose is MooringCarryRequestMsg pose)
            {
                msg.Tick = pose.Tick; msg.Frame = pose.Frame;
                msg.Pos = pose.Pos; msg.Rot = pose.Rot; msg.Vel = pose.Vel;
                return;
            }
            Vector3 vel = Vector3.zero;
            if (carry.HasVelHistory && carry.VelLastFrame == msg.Frame && msg.Tick - carry.VelLastTick >= 15)
                vel = (msg.Pos - carry.VelLastPos) / ((msg.Tick - carry.VelLastTick) / 1000f);
            else if (msg.HolderNetId == 0 && carry.Item != null)
            {
                var rb = carry.Item.GetComponent<Rigidbody>();
                if (rb != null && !rb.isKinematic)
                    vel = onDeck && _boundBoat != null ? _boundBoat.InverseTransformDirection(rb.velocity) : rb.velocity;
            }
            msg.Vel = vel;
        }
        private static void RecordVelSample(Carry carry, MooringCarryBody msg)
        {
            if (!carry.HasVelHistory || carry.VelLastFrame != msg.Frame || msg.Tick - carry.VelLastTick >= 15)
            {
                carry.VelLastPos = msg.Pos;
                carry.VelLastFrame = msg.Frame;
                carry.VelLastTick = msg.Tick;
                carry.HasVelHistory = true;
            }
        }
        private void SendCarryRequest(Carry carry, MooringCarryAction action)
        {
            NativePickupContext nativePickup = null;
            bool nativeEndpoint = MooringCarryPatches.UsesVerifiedNativeThrow && SessionGateway.IsDedicatedPlaying && carry.Part == 0;
            if (nativeEndpoint)
            {
                if (action == MooringCarryAction.Pickup &&
                    (carry.Item.held == null || (nativePickup = CaptureNativePickup(carry)) == null)) return;
                if (action == MooringCarryAction.Pose && carry.NativePickup?.ScopeCurrent() != true) return;
            }
            if (action != MooringCarryAction.Pose)
            { if (++_nextRequestId == 0) ++_nextRequestId; carry.Request = _nextRequestId; carry.Gate.Begin(carry.Request); }
            var msg = new MooringCarryRequestMsg { Action = action, RequestId = carry.Request };
            if (nativePickup != null)
            {
                nativePickup.Request = carry.Request;
                carry.NativePickup = nativePickup;
            }
            else if (nativeEndpoint && action == MooringCarryAction.Drop)
                carry.NativePickup = null;
            CaptureCarry(carry, msg);
            if (action == MooringCarryAction.Drop) carry.HasVelHistory = false;
            else RecordVelSample(carry, msg);
            // The held-pose pass repeats nothing: a rope carried without moving sends no packet.
            bool poseUnchanged = action == MooringCarryAction.Pose && carry.Sent && msg.Frame == carry.SentFrame &&
                (msg.Pos - carry.SentPos).sqrMagnitude <= 1e-6f && Quaternion.Angle(msg.Rot, carry.SentRot) <= 0.1f;
            if (poseUnchanged && !carry.SentReqNonZeroVel) return;
            if (poseUnchanged) msg.Vel = Vector3.zero;
            bool nonZeroVel = msg.Vel.sqrMagnitude > 1e-6f;
            bool reliable = action != MooringCarryAction.Pose || poseUnchanged || !SessionGateway.CanSendUnreliable();
            carry.Sent = true; carry.SentPos = msg.Pos; carry.SentRot = msg.Rot; carry.SentFrame = msg.Frame;
            carry.SentReqNonZeroVel = action != MooringCarryAction.Drop && nonZeroVel;
            SessionGateway.Send(msg, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
        }
        private NativePickupContext CaptureNativePickup(Carry carry)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var authority = coop?.Authority;
            if (session == null || authority == null ||
                !(carry.Item is PickupableBoatMooringRope rope)) return null;
            var scope = CaptureNativeThrowScope(rope, out bool remote, out _);
            return scope == null || !remote ? null : new NativePickupContext
            {
                Session = session.SessionId, Actor = session.AssignedNetId, Leader = authority.LeaderNetId,
                Bubble = authority.ActiveBubbleId,
                Generation = BoatGenerationBook.Session.Get(_boatId),
                LayoutHash = _layoutHash, World = session.WorldEpoch, ScopeCurrent = scope
            };
        }

        private readonly MooringCarryStateMsg _outboundState = new MooringCarryStateMsg();

        private void SendCarryState(Carry carry, bool reliable, bool periodic = false, uint replyActor = 0, uint replyRequest = 0)
        {
            var msg = _outboundState;
            msg.Generation = 0;
            msg.Action = MooringCarryAction.Pickup;
            msg.Revision = carry.Revision = SessionCounters.NextRevision();
            // A rejected prediction gets an explicit reply without replacing the accepted holder's pickup proof.
            msg.Requester = replyActor != 0 ? replyActor : carry.AckActor;
            msg.RequestId = replyActor != 0 ? replyRequest : carry.AckRequest;
            msg.Vel = Vector3.zero;
            CaptureCarry(carry, msg);
            RecordVelSample(carry, msg);
            carry.SentStateNonZeroVel = msg.Vel.sqrMagnitude > 1e-6f;
            SessionGateway.Send(msg, reliable ? DeliveryMethod.ReliableOrdered : DeliveryMethod.Unreliable);
            if (!periodic) carry.Stream.Sent(reliable);
            carry.Sent = true; carry.SentPos = msg.Pos; carry.SentRot = msg.Rot; carry.SentFrame = msg.Frame; carry.SentHolder = msg.HolderNetId;
        }
        private readonly MooringCarryStateMsg _probe = new MooringCarryStateMsg();

        /// <summary>Host: a part sends only while its pose or holder changes, then one reliable
        /// resting pose. A part lying still, held or not, sends nothing.</summary>
        private void StreamCarry(Carry carry)
        {
            var probe = _probe;
            probe.Vel = Vector3.zero;
            CaptureCarry(carry, probe);
            bool unheld = probe.HolderNetId == 0 && carry.SentHolder == 0;
            bool mooredEndpoint = carry.Sent && unheld && !probe.LinkPending && carry.Part == 0 && _bm.ropes[carry.Index].IsMoored();
            float posEpsSq = unheld ? 4e-4f : 1e-4f;
            float rotEpsDeg = unheld ? 0.5f : 0.1f;
            bool changed = !mooredEndpoint && (!carry.Sent || probe.Frame != carry.SentFrame || probe.HolderNetId != carry.SentHolder ||
                (probe.Pos - carry.SentPos).sqrMagnitude > posEpsSq || Quaternion.Angle(probe.Rot, carry.SentRot) > rotEpsDeg);
            bool zeroVelFlush = carry.SentStateNonZeroVel && probe.Vel.sqrMagnitude <= 1e-6f;
            var mode = carry.Stream.Next(changed);
            if (mode == StreamSend.None && zeroVelFlush) mode = StreamSend.Reliable;
            if (mode != StreamSend.None) SendCarryState(carry, mode == StreamSend.Reliable, periodic: true);
            else RecordVelSample(carry, probe);
        }
        private bool _resyncAsked;
        /// <summary>Host: a client just bound this hull and has no state for it yet.</summary>
        public void Resync(ushort boat)
        {
            var context = _fleet?.Get(boat); if (context == null) return;
            foreach (var carry in context._carries.Values) carry.Stream.Reset();
            context._ropeSent.Clear();
        }
        /// <summary>Client: allow resync request to fire again after bubble/leader transitions.</summary>
        public void ResetClientResync()
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Existing) c.ResetClientResync();
                return;
            }
            InvalidateNativeThrowScope();
            _resyncAsked = false;
            _clientStates.Clear();
            _missingApplyDock.Clear();
            _remoteTargetLengthSq.Clear();
            _pendingLength.Clear();
            foreach (var carry in _carries.Values)
            {
                carry.Gate.Clear();
                carry.SentReqNonZeroVel = false;
                carry.SentStateNonZeroVel = false;
            }
        }
        private void AskResync()
        {
            if (_resyncAsked || !SessionGateway.IsGameplayConnected() || !GameState.playing || GameState.currentlyLoading) return;
            _resyncAsked = true;
            SessionGateway.Send(new ResyncRequestMsg { BoatIndex = _boatId, Domain = ResyncDomain.Mooring }, DeliveryMethod.ReliableOrdered);
        }
        private void TickCarry(float dt)
        {
            if (!SessionGateway.IsConnected() || !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready || _bm?.ropes == null) return;
            const float carryInterval = 1f / 18f;
            _carryTimer += dt; bool send = _carryTimer >= carryInterval; if (send) _carryTimer %= carryInterval;
            double localNow = _clock.LocalTimeMs;
            double serverNow = localNow + _clock.OffsetMs;
            bool simulates = SessionGateway.SimulatesBoat(_boatId);
            bool remote = SessionGateway.DrivesRemoteBoat(_boatId);
            for (ushort i = 0; i < _bm.ropes.Length; i++) for (byte part = 0; part < 2; part++)
            {
                var carry = CarryFor(i, part); if (carry == null || carry.Item == null) continue;
                carry.Pose.InterpDelayMs = simulates ? 0 : 100;
                bool throwingLocal = part == 0 && HasPendingThrow(i);
                bool mooredEnd = part == 0 && _bm.ropes[i].IsMoored();
                if (carry.Item.held != null || throwingLocal || mooredEnd || (simulates && carry.Holder == 0))
                {
                    if (mooredEnd && carry.Holder != 0 && !throwingLocal && carry.Item.held == null)
                        carry.Holder = 0; // keep the pickup proof for the matching Drop after a successful Moor
                    RestoreCarry(carry);
                }
                else if (!carry.Gate.Pending && carry.Pose.HasData && (remote || carry.Holder != 0))
                {
                    SlaveCarry(carry);
                    PlayerSync.ApplyCarriedPose(carry.Pose, carry.Item.transform, carry.Holder, localNow, serverNow);
                }
                if (carry.HideVisualAt > 0f && carry.Holder == 0 && carry.Item is MooringRopeLengthAdjuster adjuster)
                {
                    var mount = adjuster.boatAttachment;
                    bool close = mount != null && (adjuster.transform.position - mount.position).sqrMagnitude <= 0.0225f;
                    if (Time.unscaledTime >= carry.HideVisualAt || close)
                    {
                        carry.HideVisualAt = float.NegativeInfinity;
                        ResetAdjusterVisual(adjuster);
                    }
                }
                if (!send) continue;
                if (simulates) StreamCarry(carry);
                else if (remote && (carry.Item.held != null || throwingLocal))
                {
                    if (part == 0 && carry.Item.held != null && SessionGateway.IsDedicatedPlaying &&
                        MooringCarryPatches.UsesVerifiedNativeThrow && carry.NativePickup?.ScopeCurrent() != true)
                        SendCarryRequest(carry, MooringCarryAction.Pickup); // real hand, never leftover throw animation
                    else
                        SendCarryRequest(carry, MooringCarryAction.Pose);
                }
            }
        }
        public void OnCarryRequest(MooringCarryRequestMsg msg, NetPeer peer)
        {
            if (_fleet != null)
            {
                if (!SessionGateway.SimulatesBoat(msg.BoatIndex) || SessionGateway.SenderNetId() == 0 || !GameState.playing || GameState.currentlyLoading) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "MooringSync")) c.OnCarryRequest(msg, peer);
                return;
            }
            var carry = CarryFor(msg.Index, msg.Part); uint actor = SessionGateway.SenderNetId();
            if (carry?.Item == null || actor == 0) return;
            bool nativeEndpoint = msg.Part == 0 && MooringCarryPatches.UsesVerifiedNativeThrow && SessionGateway.IsDedicatedPlaying;
            if (nativeEndpoint)
            {
                if (msg.RequestId == 0 || carry.NativeCancelLedger?.IsRetired(actor, msg.RequestId, msg.LayoutHash) == true)
                    return;
                switch (msg.Action)
                {
                    case MooringCarryAction.Pickup:
                        if (!msg.Held) return;
                        if (!NativeMooringCarryAuthority.CanAcceptPickup(carry.Holder, actor, carry.Item.held != null))
                        {
                            if (carry.Order.Accept(actor, msg.RequestId, pose: false))
                                SendCarryState(carry, true, replyActor: actor, replyRequest: msg.RequestId);
                            return;
                        }
                        break;
                    case MooringCarryAction.Pose:
                        if (carry.Item.held != null || !msg.Held || !NativeMooringCarryAuthority.MatchesHold(carry.Holder, carry.AcceptedPickup,
                            actor, msg.RequestId) || carry.AcceptedPickupLayout != msg.LayoutHash) return;
                        break;
                    case MooringCarryAction.Drop:
                        if (carry.Item.held != null || msg.Held || carry.AcceptedPickup == 0 || carry.AckActor != actor ||
                            carry.AcceptedPickupLayout != msg.LayoutHash ||
                            (carry.Holder != actor && (carry.Holder != 0 || !(carry.Item is PickupableBoatMooringRope end) ||
                                !end.IsMoored()))) return;
                        break;
                    default: return;
                }
            }
            if (msg.Action == MooringCarryAction.Pose ? !carry.Order.AcceptPose(actor, msg.RequestId, msg.Tick) :
                !carry.Order.Accept(actor, msg.RequestId, false)) return;
            if (msg.Part == 0) CancelHandoverRetry(msg.Index);
            uint previous = carry.Holder;
            bool previousFromDock = carry.FromDock;
            if (msg.Action == MooringCarryAction.Pickup && msg.Part == 0 && _dockRequests.TryGetValue(msg.Index, out var waiting))
            { _dockRequests.Remove(msg.Index); SendMissingObject(waiting.Request, waiting.Actor); }
            if (nativeEndpoint && msg.Action != MooringCarryAction.Pose)
            {
                carry.AcceptedPickup = msg.Action == MooringCarryAction.Pickup ? msg.RequestId : 0u;
                carry.AcceptedPickupLayout = carry.AcceptedPickup != 0 ? msg.LayoutHash : 0u;
            }
            carry.Holder = msg.Held ? actor : 0; carry.FromDock = msg.FromDock;
            carry.RemoteHeldPose = msg.Held ? msg : null;
            if (msg.Action != MooringCarryAction.Pose) { carry.Pose.Clear(); carry.AckActor = actor; carry.AckRequest = msg.RequestId; }
            BufferCarry(carry, msg.Tick, msg.Frame, msg.Pos, msg.Rot, msg.Vel);
            if (carry.Item.held == null)
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (msg.Held && msg.Part == 0 && _bm.ropes[msg.Index].IsMoored()) _bm.ropes[msg.Index].Unmoor();
                    SlaveCarry(carry);
                    // MoorTo owns the dock endpoint (as in TickCarry). A client's throw sends Moor before
                    // the drop, so the drop finds the end already on the post; its pose is the hand's,
                    // and putting it there left the knot hanging above the post on the host only.
                    if (msg.Action != MooringCarryAction.Pose && (msg.Part == 1 || !_bm.ropes[msg.Index].IsMoored()))
                        carry.Pose.ApplyAt(carry.Item.transform, msg.Tick);
                    // A drop runs the game's own return sequence, which reads the rope attachment and
                    // resets the visual itself when it ends. Resetting the visual first clears that
                    // attachment: the sequence then throws on its first step and the part stays where
                    // it was dropped, with its collider off, for the rest of the session.
                    if (!msg.Held)
                    { RestoreCarry(carry); carry.Item.OnDrop(); }
                    else if (msg.Action != MooringCarryAction.Pose || previousFromDock != carry.FromDock) UpdateCarryVisual(carry, previous);
                }
            }
            if (msg.Action != MooringCarryAction.Pose)
            {
                Plugin.Logger.LogInfo("[MooringSync] Host carry " + msg.Action + " boat=" + _boatId + " rope #" + msg.Index +
                    (msg.Part == 0 ? " end" : " coil") + " player=" + actor + " request=" + msg.RequestId);
                SendCarryState(carry, true);
            }
            else
            {
                bool flushZero = carry.SentStateNonZeroVel && msg.Vel.sqrMagnitude <= 1e-6f;
                bool unreliable = !flushZero && SessionGateway.CanSendUnreliable();
                SendCarryState(carry, !unreliable, periodic: true);
                if (unreliable) carry.Stream.MarkSentActive();
                else carry.Stream.Sent(true);
            }
        }
        public void OnCarryCancel(MooringCarryCancelMsg msg, NetPeer peer)
        {
            if (!MooringCarryPatches.UsesVerifiedNativeThrow || !SessionGateway.IsDedicatedPlaying ||
                !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready ||
                !SessionGateway.IsFromServer(peer) ||
                msg.PreviousLeader != SessionGateway.LocalNetId() || msg.PickupRequestId == 0 ||
                msg.Generation == 0 || msg.Generation != BoatGenerationBook.Session.Get(msg.BoatIndex) ||
                !SessionGateway.SimulatesBoat(msg.BoatIndex)) return;
            var coop = Runtime.CoopBehaviour.Instance;
            var authority = coop?.Authority;
            if (authority?.HasBubbleAssignment != true || authority.ActiveBubbleId != msg.Bubble ||
                authority.ActiveBubbleEpoch != msg.Epoch || ShipyardSync.Suspended(msg.BoatIndex)) return;
            uint actor = SessionGateway.SenderNetId();
            if (actor == 0 || actor == msg.PreviousLeader || coop.Dedicated.Bubbles.HasMember(actor) != true) return;
            var c = _fleet != null ? _fleet.Get(msg.BoatIndex) : this;
            if (c == null || c._boatId != msg.BoatIndex || msg.LayoutHash == 0) return;
            var carry = c.CarryFor(msg.Index, 0);
            if (!(carry?.Item is PickupableBoatMooringRope rope) || rope == null ||
                !ReferenceEquals(c.ResolveRope(msg.Index), rope)) return;
            if (carry.NativeCancelLedger == null) carry.NativeCancelLedger = new NativeMooringCancelLedger();
            // A legitimate peer's layout hash can differ from our local scene names. Match its own pickup's hash.
            if (!carry.NativeCancelLedger.Record(carry.Holder, carry.AcceptedPickup, carry.AcceptedPickupLayout,
                actor, msg.PickupRequestId, msg.LayoutHash, rope.held != null || rope.IsMoored()))
            {
                // A follower may have observed but not projected this newer holder while its throw was pending.
                // A fresh exact reply repairs that local view without touching the actual hold.
                c.SendCarryState(carry, true, replyActor: actor, replyRequest: msg.PickupRequestId);
                return;
            }

            // Clear exactly this old holder, not the current hand, joint, or another participant's carry.
            carry.Holder = 0; carry.AcceptedPickup = 0; carry.AcceptedPickupLayout = 0;
            carry.RemoteHeldPose = null; carry.Pose.Clear(); carry.HasVelHistory = false;
            carry.AckActor = actor; carry.AckRequest = msg.PickupRequestId;
            try
            {
                RestoreCarry(carry);
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    StopRopeMotion(rope);
                    MooringCarryPatches.ResetUnheldNativeRopeVisual(rope);
                }
            }
            catch (Exception error) { Plugin.Logger?.LogWarning("[MooringSync] Failed native carry visual reset: " + error.Message); }
            c.SendCarryState(carry, true);
        }

        public void OnCarryState(MooringCarryStateMsg msg, NetPeer peer)
        {
            if (_fleet != null)
            {
                if (!SessionGateway.IsFromServer(peer) || !GameState.playing || GameState.currentlyLoading) return;
                var c = _fleet.Get(msg.BoatIndex);
                if (c != null && BoatLayout.Matches(msg.BoatIndex, msg.LayoutHash, c._layoutHash, "MooringSync")) c.OnCarryState(msg, peer);
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_boatId)) return;
            var carry = CarryFor(msg.Index, msg.Part);
            if (carry?.Item == null || !carry.Gate.Receive(msg.Revision, msg.Tick, msg.Requester, msg.RequestId, SessionGateway.LocalNetId(), out var revision, out var pose)) return;
            if (msg.Part == 0 && _nativeThrowCancels.TryGetValue(msg.Index, out var cancel) &&
                msg.Requester == cancel.Pickup.Actor && msg.RequestId == cancel.Pickup.Request &&
                (!msg.Held || msg.HolderNetId != cancel.Pickup.Actor))
                _nativeThrowCancels.Remove(msg.Index); // old positive Pickup ACK is not a cancel receipt
            if (msg.Part == 0 && msg.Held && carry.NativePickup is NativePickupContext pickup &&
                pickup.ScopeCurrent() && NativeMooringCarryAuthority.RejectsPredictedPickup(pickup.Actor, pickup.Request,
                    msg.Requester, msg.RequestId, msg.HolderNetId))
            {
                var pointer = carry.Item.held;
                // Clear only the real pointer's exact rejected rope. No OnDrop() and no outbound Drop.
                if (pointer != null && ReferenceEquals(pointer.GetHeldItem(), carry.Item))
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        pointer.DropItem();
                    carry.NativePickup = null;
                }
                else if (pointer == null && DiscardRejectedNativeThrow(carry, pickup))
                    carry.NativePickup = null;
            }
            if (carry.Item.held != null || (msg.Part == 0 && HasPendingThrow(msg.Index)) || (msg.LinkPending && msg.Part == 0 && !msg.Held)) return;
            uint previous = carry.Holder; bool previousFromDock = carry.FromDock;
            carry.Holder = msg.HolderNetId; carry.FromDock = msg.FromDock;
            if (previous != carry.Holder) carry.Pose.Clear();
            // The visual is a function of holder/dock origin; a pose sample alone does not redo it.
            bool visual = !carry.Slaved || previous != carry.Holder || previousFromDock != carry.FromDock;
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                if (carry.Holder != 0 && msg.Part == 0 && _bm.ropes[msg.Index].IsMoored()) _bm.ropes[msg.Index].Unmoor();
                SlaveCarry(carry); if (visual) UpdateCarryVisual(carry, previous);
            }
            BufferCarry(carry, msg.Tick, msg.Frame, msg.Pos, msg.Rot, msg.Vel);
        }
        private void BufferCarry(Carry carry, long tick, CoordFrame frame, Vector3 pos, Quaternion rot, Vector3 vel)
        {
            carry.Frame = frame;
            carry.Pose.Push(tick, frame, _boatId, pos, rot, vel);
        }
        private static void SlaveCarry(Carry carry)
        {
            if (carry.Slaved) return;
            carry.Slaved = true;
            int currentLayer = carry.Item.gameObject.layer;
            carry.PreviousLayer = currentLayer == 2 ? 0 : currentLayer;
            var body = carry.Item.GetComponent<Rigidbody>(); if (body != null) { carry.PreviousKinematic = body.isKinematic; body.isKinematic = true; }
            if (carry.Item is PickupableBoatMooringRope rope) StopRopeMotion(rope);
            else
            {
                carry.Item.StopAllCoroutines();
                if (carry.Item is MooringRopeLengthAdjuster) ItemComponents.Set(carry.Item, "returnSequencePlaying", false);
            }
        }
        private static void StopRopeMotion(PickupableBoatMooringRope rope)
        {
            // The stopped coroutine is the game's own throw/return sequence. It switches the part's
            // collider off at its start and back on only at its end, so a sequence cut short (the
            // host's reply to a drop arrives well inside it) left the part impossible to point at.
            rope.StopAllCoroutines();
            ItemComponents.Set(rope, "throwing", false);
            var collider = rope.GetComponent<Collider>(); if (collider != null) collider.enabled = true;
        }
        private static void RestoreCarry(Carry carry)
        {
            if (!carry.Slaved || carry.Item == null) return;
            carry.Slaved = false;
            // GoPointer.PickUpItem has already moved a locally held part to the ignore-raycast layer.
            // Putting the old layer back makes the pointer hit the part in the hand, and a click then
            // lands on the part itself instead of dropping it.
            if (carry.Item.held == null) carry.Item.gameObject.layer = carry.PreviousLayer == 2 ? 0 : carry.PreviousLayer;
            var body = carry.Item.GetComponent<Rigidbody>(); if (body != null) body.isKinematic = carry.PreviousKinematic;
            carry.Pose.Clear();
            carry.HasVelHistory = false;
        }
        private static void UpdateCarryVisual(Carry carry, uint previous)
        {
            carry.Item.gameObject.layer = carry.Holder != 0 ? 2 : carry.PreviousLayer;
            if (!(carry.Item is MooringRopeLengthAdjuster adjuster)) return;
            if (carry.Holder != 0)
            {
                carry.HideVisualAt = float.NegativeInfinity;
                if (previous == 0) adjuster.OnPickup();
                if (carry.FromDock) adjuster.PickupFromMooring();
                return;
            }
            if (previous != 0 && adjuster.gameObject.activeInHierarchy)
            {
                carry.HideVisualAt = Time.unscaledTime + 0.38f;
                return;
            }
            carry.HideVisualAt = float.NegativeInfinity;
            ResetAdjusterVisual(adjuster);
        }
        private static void ResetAdjusterVisual(MooringRopeLengthAdjuster adjuster)
        {
            if (adjuster == null) return;
            var rope = adjuster.GetComponent<RopeEffect>();
            if (rope != null) { rope.attachment = null; rope.Hide(); }
            var rend = ItemComponents.Read<Renderer>(adjuster, "renderer");
            if (rend != null) rend.enabled = true;
            var coil = ItemComponents.Read<Transform>(adjuster, "coiledRopeVisual");
            if (coil != null) coil.gameObject.SetActive(false);
            ItemComponents.Set(adjuster, "returnSequencePlaying", false);
            var material = typeof(MooringRopeLengthAdjuster).GetField("defaultMaterial", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null) as Material;
            var lr = adjuster.GetComponent<LineRenderer>();
            if (lr != null)
            {
                if (material != null) lr.sharedMaterial = material;
                RopeMaterialIsolationPatches.ClearRendererOverride(lr);
            }
        }
        internal bool HasAnotherRopeHolder(PickupableBoatMooringRope rope)
        {
            if (_fleet != null)
            {
                foreach (var c in _fleet.Existing)
                    if (c.IndexOf(rope) >= 0) return c.HasAnotherRopeHolder(rope);
                return false;
            }
            int index = IndexOf(rope);
            return index >= 0 && _carries.TryGetValue(index * 2, out var carry) && ReferenceEquals(carry.Item, rope) &&
                (carry.Slaved || carry.Holder != 0 && carry.Holder != SessionGateway.LocalNetId());
        }

        internal bool SuppressCarryTrigger(PickupableBoatMooringRope rope)
        {
            if (_fleet != null) { foreach (var c in _fleet.Values) if (c.IndexOf(rope) >= 0) return c.SuppressCarryTrigger(rope); return false; }
            return SessionGateway.DrivesRemoteBoat(_boatId) && SessionGateway.IsGameplayConnected() && IndexOf(rope) >= 0;
        }
        /// <summary>Suppress vanilla <c>PickupableBoatMooringRope.OnTriggerEnter</c>: always on a client
        /// (host owns mooring) and on the host while a remote player carries or slaves the rope end (moving
        /// the proxy into a bollard near the remote hand must not silently re-moor it behind their back).</summary>
        internal bool SuppressDockTrigger(PickupableBoatMooringRope rope)
        {
            if (!SessionGateway.IsGameplayConnected() || rope == null) return false;
            if (_fleet != null) { foreach (var c in _fleet.Values) if (c.IndexOf(rope) >= 0) return c.SuppressDockTrigger(rope); return false; }
            int idx = IndexOf(rope);
            if (idx < 0) return false;
            if (SessionGateway.DrivesRemoteBoat(_boatId)) return true;
            if (SessionGateway.SimulatesBoat(_boatId) && _carries.TryGetValue(idx * 2, out var carry))
                return (carry.Holder != 0 && carry.Holder != SessionGateway.LocalNetId()) || carry.Slaved;
            return false;
        }
        public void ClearRemoteActor(uint actor)
        {
            if (_fleet != null) { foreach (var c in _fleet.Existing) c.ClearRemoteActor(actor); return; }
            if (!SessionGateway.SimulatesBoat(_boatId) || actor == 0) return;
            foreach (var pair in new List<KeyValuePair<ushort, DeferredDock>>(_dockRequests))
                if (pair.Value.Actor == actor) { _dockRequests.Remove(pair.Key); SendMissingObject(pair.Value.Request, actor); }
            foreach (var carry in _carries.Values)
            {
                carry.Order.RemoveActor(actor);
                if (carry.Holder != actor) continue;
                carry.AcceptedPickup = 0;
                uint previous = carry.Holder;
                carry.RemoteHeldPose = null;
                if (carry.Item == null)
                {
                    carry.Holder = 0;
                    carry.Slaved = false;
                    carry.Pose.Clear();
            carry.HasVelHistory = false;
                    continue;
                }
                if (carry.Item.held != null)
                {
                    carry.Holder = SessionGateway.LocalNetId();
                    RestoreCarry(carry);
                    if (CoordSpace.Ready) SendCarryState(carry, true);
                    continue;
                }
                carry.Holder = 0;
                RestoreCarry(carry);
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    try
                    {
                        if (carry.Item.gameObject.activeInHierarchy) carry.Item.OnDrop();
                        else UpdateCarryVisual(carry, previous);
                    }
                    catch
                    {
                        try { UpdateCarryVisual(carry, previous); } catch { }
                    }
                }
                if (CoordSpace.Ready) SendCarryState(carry, true);
            }
        }
        private void ClearCarry()
        {
            foreach (var carry in _carries.Values)
            {
                if (carry.Holder != 0 && carry.Item != null && carry.Item.held == null)
                {
                    uint previous = carry.Holder;
                    carry.Holder = 0;
                    carry.RemoteHeldPose = null;
                    carry.HideVisualAt = float.NegativeInfinity;
                    carry.HasVelHistory = false;
                    carry.SentReqNonZeroVel = false;
                    carry.SentStateNonZeroVel = false;
                    RestoreCarry(carry);
                    if (carry.Item is MooringRopeLengthAdjuster a && carry.Holder == 0) ResetAdjusterVisual(a);
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        try
                        {
                            if (carry.Item.gameObject.activeInHierarchy) carry.Item.OnDrop();
                            else UpdateCarryVisual(carry, previous);
                        }
                        catch
                        {
                            try { UpdateCarryVisual(carry, previous); } catch { }
                        }
                    }
                }
                else
                {
                    carry.Holder = 0;
                    carry.RemoteHeldPose = null;
                    carry.HideVisualAt = float.NegativeInfinity;
                    carry.HasVelHistory = false;
                    carry.SentReqNonZeroVel = false;
                    carry.SentStateNonZeroVel = false;
                    RestoreCarry(carry);
                    if (carry.Item is MooringRopeLengthAdjuster a && carry.Holder == 0) ResetAdjusterVisual(a);
                }
            }
            _carries.Clear();
            _carryTimer = 0;
        }
    }
}
