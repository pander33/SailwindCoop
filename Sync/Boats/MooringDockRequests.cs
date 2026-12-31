using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MooringSync
    {
        private sealed class DeferredDock
        {
            internal MooringRequestMsg Request;
            internal uint Actor;
            internal Func<bool> ScopeCurrent;
        }
        private sealed class PendingThrow
        {
            internal PickupableBoatMooringRope Rope;
            internal GPButtonDockMooring Dock;
            internal Vector3 DockReal;
            internal string DockId;
            internal float LengthSq;
            internal float RemainingScaled;
            internal float RemainingWall;
            internal bool DeferredDrop;
            internal NativeMooringThrowFence NativeFence;
            internal NativePickupContext Pickup;
        }
        private sealed class CancelledNativeThrow
        {
            internal PickupableBoatMooringRope Rope;
            internal NativePickupContext Pickup;
            internal float Deadline, NextSend;
        }
        private const float DockRetrySeconds = 1f, ThrowVisualSeconds = 1.25f, ThrowWallCapSeconds = 6f;
        // Allow a current same-controller scoped Prepare (15 s) before abandoning this bounded retry.
        private const float NativeCancelRetrySeconds = 0.75f, NativeCancelDeadlineSeconds = 18f;
        private readonly Dictionary<ushort, DeferredDock> _dockRequests = new Dictionary<ushort, DeferredDock>();
        private readonly List<KeyValuePair<ushort, DeferredDock>> _dockRetryScratch = new List<KeyValuePair<ushort, DeferredDock>>();
        private readonly Dictionary<ushort, MooringRecovery> _recoveries = new Dictionary<ushort, MooringRecovery>();
        private readonly MooringRecovery _pendingHandoverMoorings;

        private MooringRecovery RecoveryFor(ushort boat)
        {
            if (!_recoveries.TryGetValue(boat, out var recovery))
                _recoveries.Add(boat, recovery = new MooringRecovery());
            return recovery;
        }
        private readonly List<ushort> _handoverRetryScratch = new List<ushort>();
        private readonly Dictionary<ushort, PendingThrow> _pendingThrows = new Dictionary<ushort, PendingThrow>();
        private readonly List<ushort> _pendingThrowDone = new List<ushort>();
        private ulong _nativeThrowLifecycle;
        private readonly Dictionary<ushort, CancelledNativeThrow> _nativeThrowCancels = new Dictionary<ushort, CancelledNativeThrow>();
        private readonly List<ushort> _nativeThrowCancelDone = new List<ushort>();
        private float _nextDockRetry;
        private float _nextHandoverRetry;
        private float _pendingInitialMooringDeadline;
        private WorldDatabase.StarterPierBerth _pendingStarterBerth;
        private Vector3 _pendingBerthPose;
        private float _nextInitialMooringRetry;
        private float _kinematicHoldDeadline;
        private Rigidbody _heldKinematicForMooring;

        internal static bool HoldsDockBody(Rigidbody body, bool wasKinematic = false)
        {
            var contexts = Instance?._fleet?.Existing;
            if (contexts == null || body == null) return false;
            foreach (var context in contexts)
            {
                if (context._heldKinematicForMooring == body) return true;
                if ((wasKinematic || body.isKinematic) && context._heldKinematicForMooring == null &&
                    context._kinematicHoldDeadline >= 0f &&
                    context.IsWaitingForDockMooring && context._boundBoat != null &&
                    SessionGateway.SimulatesBoat(context._boatId) &&
                    BoatSync.FindBody(context._boundBoat) == body)
                    return true;
            }
            return false;
        }

        // Only TickInitialStarterMooring can expire the retry. A slow frame can
        // cross the deadline before that tick extends it for scene streaming.
        private bool IsWaitingForDockMooring =>
            _pendingHandoverMoorings.Count > 0 || _pendingInitialMooringDeadline > 0f;
        private static string DockIdentity(GPButtonDockMooring dock) =>
            dock == null ? "" : DockPath(dock.transform);

        private static string DockPath(Transform node)
        {
            // Each step is the name plus its ordinal among same-named siblings, not the raw sibling
            // index (as BoatLayout.Hash): a mooring point on a boat (Towable Boats' cleats) sits among
            // children that other objects join and leave, and mods may add them in another order.
            string path = "";
            for (var t = node; t != null; t = t.parent)
            {
                int ordinal = 0;
                if (t.parent != null)
                {
                    int index = t.GetSiblingIndex();
                    for (int i = 0; i < index; i++) if (t.parent.GetChild(i).name == t.name) ordinal++;
                }
                else
                {
                    try
                    {
                        foreach (var root in t.gameObject.scene.GetRootGameObjects())
                        {
                            if (root.transform == t) break;
                            if (root.name == t.name) ordinal++;
                        }
                    }
                    catch { ordinal = t.GetSiblingIndex(); } // a scene that cannot list its roots
                }
                path = "/" + t.name + "[" + ordinal + "]" + path;
            }
            return node.gameObject.scene.name + path;
        }
        private static GPButtonDockMooring FindDock(string id, Vector3 real)
        {
            var docks = UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>();
            if (!string.IsNullOrEmpty(id))
            {
                // The full identity walks every ancestor's siblings and reads names (each read
                // allocates); compare the dock's own name, the last step of the identity, first.
                for (int i = 0; i < docks.Length; i++)
                {
                    var dock = docks[i];
                    if (dock != null && EndsWithStep(id, dock.name) && DockIdentity(dock) == id) return dock;
                }
                // A nearby post can already be loaded while the selected one is still absent.
                return null;
            }
            return FindDockNear(real, docks);
        }
        /// <summary>True when the identity's last step is "/name[n]" for this name (names may hold '/' or '[').</summary>
        private static bool EndsWithStep(string id, string name)
        {
            string step = "/" + name + "[";
            int at = id.LastIndexOf(step, StringComparison.Ordinal);
            return at >= 0 && id.IndexOf('/', at + step.Length) < 0;
        }
        private void SendWaitingDock(MooringRequestMsg msg, uint actor)
            => SessionGateway.Send(new MooringStateMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = msg.Index,
                Kind = msg.Kind, DockId = msg.DockId, DockReal = msg.DockReal, LengthSq = msg.LengthSq,
                RequesterNetId = actor, RequestId = msg.RequestId, StateAvailable = false, Outcome = MooringOutcome.WaitingForDock }, DeliveryMethod.ReliableOrdered);
        private void SendMissingObject(MooringRequestMsg msg, uint actor)
            => SessionGateway.Send(new MooringStateMsg { BoatIndex = _boatId, LayoutHash = _layoutHash, Index = msg.Index,
                RequesterNetId = actor, RequestId = msg.RequestId, StateAvailable = false, Outcome = MooringOutcome.MissingObject }, DeliveryMethod.ReliableOrdered);
        private void RetryDockRequests()
        {
            if (!SessionGateway.SimulatesBoat(_boatId) || !SessionGateway.IsConnected() || _dockRequests.Count == 0) return;
            if (Time.unscaledTime < _nextDockRetry) return;
            _nextDockRetry = Time.unscaledTime + DockRetrySeconds;
            _dockRetryScratch.Clear();
            foreach (var pair in _dockRequests) _dockRetryScratch.Add(pair);
            for (int i = 0; i < _dockRetryScratch.Count; i++)
            {
                var pair = _dockRetryScratch[i];
                var msg = pair.Value.Request;
                if (pair.Value.ScopeCurrent?.Invoke() == false)
                {
                    _dockRequests.Remove(pair.Key);
                    SendRopeState(msg.Index, pair.Value.Actor, msg.RequestId);
                    continue;
                }
                var liveRope = ResolveRope(msg.Index);
                if (liveRope != null && liveRope.held != null)
                {
                    _dockRequests.Remove(pair.Key);
                    continue;
                }
                if (FindDock(msg.DockId, msg.DockReal) == null) continue;
                if (!Apply(msg.Index, msg.Kind, msg.DockReal, msg.LengthSq, "in deferred request", applyMoorLength: false, dockId: msg.DockId)) continue;
                _dockRequests.Remove(pair.Key);
                CancelHandoverRetry(msg.Index);
                SendRopeState(msg.Index, pair.Value.Actor, msg.RequestId);
            }
            _dockRetryScratch.Clear();
        }
        internal bool HasPendingThrow(ushort index) => _pendingThrows.ContainsKey(index);

        internal Func<bool> CaptureNativeThrowScope(PickupableBoatMooringRope rope, out bool drivesRemote, out bool mapped)
        {
            drivesRemote = false;
            mapped = false;
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values)
                    if (c.IndexOf(rope) >= 0) return c.CaptureNativeThrowScope(rope, out drivesRemote, out mapped);
                return null;
            }
            int index = IndexOf(rope);
            mapped = index >= 0;
            if (!mapped) return null;
            var coop = Runtime.CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var authority = coop?.Authority;
            if (session == null || authority?.HasBubbleAssignment != true || !SessionGateway.IsDedicatedPlaying ||
                session.SessionId == 0 || session.WorldEpoch == 0 || session.AssignedNetId == 0 ||
                ShipyardSync.Suspended(_boatId)) return null;
            bool local = SessionGateway.SimulatesBoat(_boatId);
            bool remote = SessionGateway.DrivesRemoteBoat(_boatId);
            if (local == remote) return null;
            drivesRemote = remote;
            ulong connection = session.SessionId, world = session.WorldEpoch, lifecycle = _nativeThrowLifecycle;
            uint actor = session.AssignedNetId, bubble = authority.ActiveBubbleId, epoch = authority.ActiveBubbleEpoch;
            uint leader = authority.LeaderNetId, generation = BoatGenerationBook.Session.Get(_boatId);
            return () => SessionGateway.IsDedicatedPlaying && ReferenceEquals(coop, Runtime.CoopBehaviour.Instance) &&
                ReferenceEquals(coop.Dedicated, session) && ReferenceEquals(coop.Authority, authority) &&
                session.SessionId == connection && session.WorldEpoch == world && session.AssignedNetId == actor &&
                authority.HasBubbleAssignment && authority.ActiveBubbleId == bubble &&
                authority.ActiveBubbleEpoch == epoch && authority.LeaderNetId == leader &&
                _nativeThrowLifecycle == lifecycle && BoatGenerationBook.Session.Get(_boatId) == generation &&
                rope != null && IndexOf(rope) == index && !ShipyardSync.Suspended(_boatId) &&
                local == SessionGateway.SimulatesBoat(_boatId) &&
                remote == SessionGateway.DrivesRemoteBoat(_boatId);
        }

        private void InvalidateNativeThrowScope() => _nativeThrowLifecycle++;

        private void ClearPendingThrows()
        {
            foreach (var entry in _pendingThrows.Values)
                if (entry.NativeFence != null) MooringCarryPatches.RetireNativeThrow(entry.Rope, entry.NativeFence);
            _pendingThrows.Clear();
            _pendingThrowDone.Clear();
        }

        private void ConsumePendingThrow(ushort index)
        {
            if (!_pendingThrows.TryGetValue(index, out var pending)) return;
            _pendingThrows.Remove(index);
            FlushDeferredThrowDrop(index, pending);
        }

        private void FlushDeferredThrowDrop(ushort index, PendingThrow pending)
        {
            if (pending == null || !pending.DeferredDrop) return;
            var carry = CarryFor(index, 0);
            if (carry?.Item == null || carry.Item.held != null) return;
            RestoreCarry(carry);
            carry.Holder = 0;
            carry.Pose.Clear();
            carry.RemoteHeldPose = null;
            carry.HasVelHistory = false;
            SendCarryRequest(carry, MooringCarryAction.Drop);
        }

        private bool DiscardRejectedNativeThrow(Carry carry, NativePickupContext pickup)
        {
            if (!_pendingThrows.TryGetValue(carry.Index, out var pending) || pending.NativeFence == null ||
                !ReferenceEquals(pending.Pickup, pickup) || !ReferenceEquals(pending.Rope, carry.Item) ||
                pending.Rope == null || pending.Rope.held != null || pending.Rope.IsMoored()) return false;
            _pendingThrows.Remove(carry.Index);
            MooringCarryPatches.RetireNativeThrow(pending.Rope, pending.NativeFence, rollback: false);
            StopRopeMotion(pending.Rope);
            // The caller now applies the true holder's pose; never flush the rejected actor's deferred Drop.
            return true;
        }

        private void ClearStaleThrowCarry(ushort index, PendingThrow pending)
        {
            if (!pending.DeferredDrop || !_carries.TryGetValue(index * 2, out var carry) ||
                !ReferenceEquals(carry.Item, pending.Rope) || carry.Item == null || carry.Item.held != null ||
                carry.Holder != SessionGateway.LocalNetId()) return;
            if (pending.Pickup != null && ReferenceEquals(carry.NativePickup, pending.Pickup))
                _nativeThrowCancels[index] = new CancelledNativeThrow
                {
                    Rope = pending.Rope, Pickup = pending.Pickup, Deadline = Time.unscaledTime + NativeCancelDeadlineSeconds
                };
            // Only a scoped compare/release may reconcile the old authoritative hold. No legacy Drop.
            RestoreCarry(carry);
            carry.Holder = 0;
            carry.NativePickup = null;
            carry.Pose.Clear();
            carry.RemoteHeldPose = null;
            carry.HasVelHistory = false;
        }

        private void TickNativeThrowCancels()
        {
            if (_nativeThrowCancels.Count == 0) return;
            var coop = Runtime.CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var authority = coop?.Authority;
            float now = Time.unscaledTime;
            _nativeThrowCancelDone.Clear();
            foreach (var pair in _nativeThrowCancels)
            {
                var cancel = pair.Value;
                var pickup = cancel.Pickup;
                if (now >= cancel.Deadline || session == null || !SessionGateway.IsDedicatedPlaying ||
                    session.SessionId != pickup.Session || session.WorldEpoch != pickup.World ||
                    session.AssignedNetId != pickup.Actor || pickup.Generation == 0 || pickup.LayoutHash == 0 ||
                    pickup.Generation != BoatGenerationBook.Session.Get(_boatId) || pickup.LayoutHash != _layoutHash ||
                    cancel.Rope == null || !ReferenceEquals(ResolveRope(pair.Key), cancel.Rope) ||
                    cancel.Rope.held != null || cancel.Rope.IsMoored() ||
                    (authority?.HasBubbleAssignment == true &&
                        (authority.ActiveBubbleId != pickup.Bubble || authority.LeaderNetId != pickup.Leader)))
                {
                    _nativeThrowCancelDone.Add(pair.Key);
                    continue;
                }
                if (now < cancel.NextSend || authority?.HasBubbleAssignment != true ||
                    !SessionGateway.DrivesRemoteBoat(_boatId) || ShipyardSync.Suspended(_boatId)) continue;
                cancel.NextSend = now + NativeCancelRetrySeconds;
                SessionGateway.Send(new MooringCarryCancelMsg
                {
                    BoatIndex = _boatId, LayoutHash = pickup.LayoutHash, Generation = pickup.Generation,
                    Index = pair.Key, PreviousLeader = pickup.Leader, PickupRequestId = pickup.Request,
                    Bubble = authority.ActiveBubbleId, Epoch = authority.ActiveBubbleEpoch,
                }, DeliveryMethod.ReliableOrdered);
            }
            foreach (ushort index in _nativeThrowCancelDone) _nativeThrowCancels.Remove(index);
            _nativeThrowCancelDone.Clear();
        }

        private void TickPendingThrows()
        {
            if (_pendingThrows.Count == 0 || !SessionGateway.IsConnected()) return;
            if (!SessionGateway.DrivesRemoteBoat(_boatId))
            {
                foreach (var pair in _pendingThrows)
                    if (pair.Value.NativeFence != null) ClearStaleThrowCarry(pair.Key, pair.Value);
                ClearPendingThrows();
                return;
            }
            _pendingThrowDone.Clear();
            bool running = Time.timeScale > 0f;
            float scaledDt = running ? Time.deltaTime : 0f;
            float wallDt = running ? Time.unscaledDeltaTime : 0f;
            foreach (var pair in _pendingThrows)
            {
                var p = pair.Value;
                if (running)
                {
                    p.RemainingScaled -= scaledDt;
                    p.RemainingWall -= wallDt;
                }
                bool timedOut = p.RemainingScaled <= 0f || p.RemainingWall <= 0f;
                if (p.NativeFence?.ScopeCurrent == false || p.NativeFence?.Cancelled == true ||
                    p.Rope == null || p.Rope.transform == null || p.Rope.IsMoored() ||
                    !ItemComponents.Read<bool>(p.Rope, "throwing") || timedOut)
                    _pendingThrowDone.Add(pair.Key);
            }
            for (int i = 0; i < _pendingThrowDone.Count; i++)
            {
                ushort idx = _pendingThrowDone[i];
                if (!_pendingThrows.TryGetValue(idx, out var p)) continue;
                _pendingThrows.Remove(idx);
                // The fallback timer is the second producer for this throw.
                // A former scope must not send either Moor or Drop there.
                if (p.NativeFence?.ScopeCurrent == false)
                {
                    ClearStaleThrowCarry(idx, p);
                    MooringCarryPatches.RetireNativeThrow(p.Rope, p.NativeFence);
                    continue;
                }
                if (p.Rope != null && p.Rope.transform != null)
                {
                    bool native = p.NativeFence != null;
                    if (native && !p.NativeFence.CompletedVisual)
                        p.NativeFence.Cancel(); // timeout is not native completion; do not send an early Moor
                    if ((!native || p.NativeFence.CompletedVisual && p.DeferredDrop && p.Pickup?.ScopeCurrent() == true &&
                            p.Rope.held == null && !p.Rope.IsMoored() && MooringCarryPatches.DockAvailable(p.Dock, p.Rope)) &&
                        DedicatedBoatAccess.CanUseDockMooring(p.Dock, p.Rope, notify: false))
                    {
                        if (p.Dock != null && CoordSpace.Ready) p.DockReal = CoordSpace.LocalToReal(p.Dock.transform.position);
                        float lenSq = p.Rope.currentRopeLengthSquared > 0f ? p.Rope.currentRopeLengthSquared : p.LengthSq;
                        using (InteractionContext.Begin(InteractionSource.LocalInput))
                            NotifyLocal(p.Rope, MooringKind.Moor, p.DockReal, lenSq, p.DockId);
                        MooringPatches.ForgetPickup(p.Rope);
                    }
                    else
                    {
                        // A recent authoritative update may already have moored this end.
                        // Leave its position and joint intact in that case.
                        if (!p.Rope.IsMoored() && p.Rope.held == null)
                        {
                            StopRopeMotion(p.Rope);
                            if (native) MooringCarryPatches.ResetUnheldNativeRopeVisual(p.Rope);
                            else MooringCarryPatches.ReturnRope(p.Rope);
                        }
                        else
                        {
                            MooringPatches.ForgetPickup(p.Rope);
                        }
                    }
                }
                FlushDeferredThrowDrop(idx, p);
                if (p.NativeFence != null) MooringCarryPatches.RetireNativeThrow(p.Rope, p.NativeFence, rollback: false);
            }
            _pendingThrowDone.Clear();
        }

        internal void NotifyThrow(PickupableBoatMooringRope rope, GPButtonDockMooring dock)
        {
            // Keep the guest's ~0.8 s ThrowRopeSequence visual alive instead of sending Moor at t = 0
            // (which would trigger StopRopeMotion and snap the flying rope onto the bollard mid-air).
            if (rope == null) return;
            if (_fleet != null)
            {
                foreach (var c in _fleet.Values)
                    if (c.IndexOf(rope) >= 0) { c.NotifyThrow(rope, dock); break; }
                return;
            }
            if (!SessionGateway.DrivesRemoteBoat(_boatId) || !InteractionContext.HasInput || InteractionContext.Suppressed) return;
            int idx = IndexOf(rope);
            var nativeFence = MooringCarryPatches.GetNativeThrowFence(rope, dock);
            if (MooringCarryPatches.UsesVerifiedNativeThrow && SessionGateway.IsDedicatedPlaying &&
                (nativeFence == null || nativeFence.Cancelled || idx < 0)) return;
            if (idx < 0 || (nativeFence == null && !ItemComponents.Read<bool>(rope, "throwing")))
            {
                NotifyLocalMoor(rope, dock);
                return;
            }
            _pendingThrows[(ushort)idx] = new PendingThrow
            {
                Rope = rope,
                Dock = dock,
                DockReal = dock != null && CoordSpace.Ready ? CoordSpace.LocalToReal(dock.transform.position) : Vector3.zero,
                DockId = DockIdentity(dock),
                LengthSq = rope.currentRopeLengthSquared,
                RemainingScaled = ThrowVisualSeconds,
                RemainingWall = ThrowWallCapSeconds,
                DeferredDrop = false,
                NativeFence = nativeFence,
                Pickup = _carries.TryGetValue(idx * 2, out var carry) ? carry.NativePickup : null,
            };
        }

        internal void CollectPendingHandoverMoorings(ushort boatIndex, List<MooringLinkDto> dest)
        {
            if (dest != null && _recoveries.TryGetValue(boatIndex, out var ledger))
                ledger.MergeInto(dest);
        }

        internal bool HasPendingInitialOrHandoverMooring(ushort boatIndex)
        {
            if (_fleet != null)
            {
                var c = _fleet.Get(boatIndex);
                return c != null && c.HasPendingInitialOrHandoverMooring(boatIndex);
            }
            return boatIndex == _boatId && IsWaitingForDockMooring;
        }

        internal bool BlocksVesselPublication(ushort boatIndex)
        {
            if (_fleet != null)
                return _fleet.Get(boatIndex)?.BlocksVesselPublication(boatIndex) == true;
            // Handover links can retry indefinitely. Once the short physics hold
            // ends, CaptureBoatMoorings merges them into every checkpoint.
            return boatIndex == _boatId &&
                (_pendingInitialMooringDeadline > 0f || _kinematicHoldDeadline > 0f);
        }

        // Restart an expired hold for a new snapshot, but never erase a live
        // deadline. Zero disables the timeout while a body is already held.
        private void BeginDockWait()
        {
            if (_kinematicHoldDeadline < 0f) _kinematicHoldDeadline = 0f;
        }

        internal bool ApplyInitialStarterDockMooring(ushort boatIndex, Transform boat, Vector3 berthPose)
        {
            if (_fleet != null)
            {
                var c = _fleet.Get(boatIndex);
                if (c == null)
                {
                    BoatLocator.ForceRescan();
                    _fleet.Refresh(force: true);
                    c = _fleet.Get(boatIndex);
                }
                if (c != null) return c.ApplyInitialStarterDockMooring(boatIndex, boat, berthPose);
                Plugin.Logger?.LogWarning("[MooringSync] ApplyInitialStarterDockMooring skipped: no context for boat=" + boatIndex);
                return false;
            }
            if (boatIndex != _boatId || !SessionGateway.SimulatesBoat(boatIndex)) return false;
            BeginDockWait();
            _pendingBerthPose = berthPose;
            Transform targetBoat = boat != null ? boat : _boundBoat;
            if (TryAttachStarterDockMoorings(targetBoat))
            {
                _pendingInitialMooringDeadline = 0f;
                bool hadHold = _heldKinematicForMooring != null;
                ReleaseMooringKinematicHold();
                Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.ClearNeedsInitialDockMooring(_boatId);
                FinishPostAttachPhysics(targetBoat, hadHold);
                return true;
            }
            _pendingInitialMooringDeadline = Time.unscaledTime + 6f;
            _nextInitialMooringRetry = Time.unscaledTime + 0.25f;
            HoldKinematicWhileWaitingDock();
            return true;
        }

        private void CancelInitialMooring()
        {
            if (_pendingInitialMooringDeadline <= 0f) return;
            _pendingInitialMooringDeadline = 0f;
            Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.ClearNeedsInitialDockMooring(_boatId);
            if (_pendingHandoverMoorings.Count == 0)
            {
                bool hadHold = _heldKinematicForMooring != null;
                ReleaseMooringKinematicHold();
                if (!hadHold && _boundBoat != null)
                {
                    Rigidbody rb = BoatSync.FindBody(_boundBoat);
                    if (rb != null && rb.isKinematic)
                        NpcBoatPatches.ClearCooldown(rb.GetComponentInChildren<BoatHorizon>(true));
                }
            }
        }

        private void AnchorIfStillUnmoored()
        {
            if (_boundBoat == null) return;
            if (_bm?.ropes != null)
                foreach (var rope in _bm.ropes)
                    if (rope != null && (rope.IsMoored() || rope.held != null)) return;
            var controller = _bm != null ? _bm.GetAnchorController() : null;
            if (controller == null) controller = _boundBoat.GetComponentInChildren<RopeControllerAnchor>(true);
            Anchor anchor = controller != null && controller.joint != null
                ? controller.joint.GetComponent<Anchor>() : null;
            if (anchor == null && _bm != null) anchor = _bm.anchor;
            if (anchor == null) anchor = _boundBoat.GetComponentInChildren<Anchor>(true);
            if (anchor == null || anchor.held != null || anchor.IsSet()) return;
            AnchorSync.ApplyAuthoritativeAnchorState(_boundBoat, anchor, controller, true, VesselSpawnService.DefaultAnchorageAnchorLength);
            Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.MarkColdWakeupMooringHandled(_boatId, fallbackAnchor: true);
            Plugin.Logger?.LogWarning("[MooringSync] No dock available, anchored boat=" + _boatId);
        }

        private static bool IsRelocationOrSceneLoading() =>
            GameState.loadingScenes > 0 || GameState.recovering || VesselRelocationRunner.IsRelocating;

        private void TickInitialStarterMooring()
        {
            if (_pendingInitialMooringDeadline <= 0f) return;
            if (!SessionGateway.SimulatesBoat(_boatId))
            {
                if (Runtime.CoopBehaviour.Instance?.Authority?.IsScopedLeasePending(_boatId) == true)
                {
                    float deferNow = Time.unscaledTime;
                    if (_pendingInitialMooringDeadline < deferNow + 6f)
                        _pendingInitialMooringDeadline = deferNow + 6f;
                    return;
                }
                _pendingInitialMooringDeadline = 0f;
                return;
            }
            float now = Time.unscaledTime;
            if (IsRelocationOrSceneLoading())
            {
                if (_pendingInitialMooringDeadline < now + 6f)
                    _pendingInitialMooringDeadline = now + 6f;
                return;
            }
            if (now >= _pendingInitialMooringDeadline)
            {
                CancelInitialMooring();
                if (_pendingHandoverMoorings.Count == 0) AnchorIfStillUnmoored();
                Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.RequestImmediateCheckpoint();
                return;
            }
            if (now < _nextInitialMooringRetry) return;
            _nextInitialMooringRetry = now + 0.35f;
            if (TryAttachStarterDockMoorings(_boundBoat))
            {
                _pendingInitialMooringDeadline = 0f;
                bool hadHold = _heldKinematicForMooring != null;
                ReleaseMooringKinematicHold();
                Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.ClearNeedsInitialDockMooring(_boatId);
                FinishPostAttachPhysics(_boundBoat, hadHold);
                Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles?.RequestImmediateCheckpoint();
            }
        }

        private static void FinishPostAttachPhysics(Transform boat, bool hadHold)
        {
            if (hadHold || boat == null) return;
            Rigidbody rb = BoatSync.FindBody(boat);
            if (rb == null) return;
            if (rb.isKinematic)
                NpcBoatPatches.ClearCooldown(rb.GetComponentInChildren<BoatHorizon>(true));
            else
                MooringSpringRebinder.RebindForBody(rb);
        }

        private bool TryAttachStarterDockMoorings(Transform boat)
        {
            // A join or handover may arrive before the catalog baseline.
            if (boat == null || !CoordSpace.Ready ||
                !ModApi.ModApiRuntime.TryIdentifyServerBerth(_pendingBerthPose, out _pendingStarterBerth)) return false;
            if (_bm == null || _bm.ropes == null || _bm.ropes.Length == 0) RefetchBoat();
            BoatMooringRopes foundBm = boat.GetComponentInChildren<BoatMooringRopes>(true);
            if (foundBm == null) foundBm = boat.GetComponentInParent<BoatMooringRopes>();
            BoatMooringRopes bm = _bm != null ? _bm : foundBm;
            if (bm == null || bm.ropes == null || bm.ropes.Length == 0) return false;
            PopulateRopesFromMooringSet(bm);

            int ropeCount = 0;
            for (int i = 0; i < bm.ropes.Length; i++)
                if (bm.ropes[i] != null) ropeCount++;
            if (ropeCount == 0) return false;
            int requiredBollards = !string.IsNullOrEmpty(_pendingStarterBerth.FirstBollard) &&
                !string.IsNullOrEmpty(_pendingStarterBerth.SecondBollard) &&
                !string.Equals(_pendingStarterBerth.FirstBollard, _pendingStarterBerth.SecondBollard, StringComparison.Ordinal)
                ? 2
                : 1;
            if (requiredBollards > ropeCount) requiredBollards = ropeCount;
            var mooredBollards = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < bm.ropes.Length; i++)
            {
                var rope = bm.ropes[i];
                if (rope == null || !rope.IsMoored()) continue;
                var spring = GetMooredSpring(rope);
                if (spring == null) continue;
                if (spring.connectedBody == null || spring.connectedBody != rope.GetBoatRigidbody())
                {
                    // A dangling reference is not a secured bollard. Return the
                    // endpoint to the pool used by TryMoorClosestFreeRope below.
                    if (rope.held == null && !HasPendingThrow((ushort)i))
                    {
                        using (InteractionContext.Begin(InteractionSource.RemoteApply))
                        {
                            rope.Unmoor();
                            rope.ResetRopePos();
                        }
                    }
                    continue;
                }
                GPButtonDockMooring existingDock = DockFor(rope);
                if (existingDock != null && _pendingStarterBerth.MatchesBollard(existingDock.name))
                    mooredBollards.Add(existingDock.name);
            }
            if (mooredBollards.Count >= requiredBollards) return true;

            const float MaxStarterDockDistSq = 22f * 22f;
            DynamicBoatCloneManager.HideConflictingUnownedVanillaStarterNear(_pendingStarterBerth.BoatPos, _boatId);
            Vector3 berthLocal = CoordSpace.RealToLocal(_pendingStarterBerth.BoatPos);
            var boats = BoatLocator.FindAllBoats();
            foreach (GPButtonDockMooring dock in UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>())
            {
                if (dock == null || !_pendingStarterBerth.MatchesBollard(dock.name) ||
                    mooredBollards.Contains(dock.name) ||
                    !dock.gameObject.activeInHierarchy ||
                    (dock.transform.position - berthLocal).sqrMagnitude > MaxStarterDockDistSq ||
                    (dock.transform.position - boat.position).sqrMagnitude > MaxStarterDockDistSq ||
                    IsDockOwnedByAnyBoat(dock.transform, boats))
                    continue;
                if (TryMoorClosestFreeRope(bm.ropes, dock))
                    mooredBollards.Add(dock.name);
            }
            return mooredBollards.Count >= requiredBollards;
        }

        private static bool IsDockOwnedByAnyBoat(Transform dockTr, List<Transform> boats)
        {
            if (dockTr == null || boats == null) return false;
            for (int i = 0; i < boats.Count; i++)
            {
                Transform b = boats[i];
                if (b == null) continue;
                if (dockTr.IsChildOf(b)) return true;
                Transform body = BoatSync.ResolveSaveableBody(b);
                if (body != null && dockTr.IsChildOf(body)) return true;
            }
            return false;
        }

        private bool TryMoorClosestFreeRope(PickupableBoatMooringRope[] ropes, GPButtonDockMooring dock)
        {
            if (ropes == null || dock == null || dock.spring == null || dock.spring.connectedBody != null) return false;
            PickupableBoatMooringRope chosen = null;
            int chosenIndex = -1;
            float bestDist = float.MaxValue;
            for (int i = 0; i < ropes.Length; i++)
            {
                PickupableBoatMooringRope r = ropes[i];
                if (r == null || r.IsMoored() || r.held != null || r.GetBoatRigidbody() == null ||
                    r.GetBoatRigidbody() != BoatSync.FindBody(_boundBoat)) continue;
                float d = (dock.transform.position - r.transform.position).sqrMagnitude;
                if (chosen == null || d < bestDist)
                {
                    chosen = r;
                    chosenIndex = i;
                    bestDist = d;
                }
            }
            if (chosen == null) return false;

            _applying = true;
            try
            {
                if (chosen.gameObject.layer == 2) chosen.gameObject.layer = 0;
                Collider ropeCol = chosen.GetComponent<Collider>();
                if (ropeCol != null) ropeCol.enabled = true;
                chosen.transform.position = dock.transform.position;
                chosen.MoorTo(dock);
                RememberDock(dock);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MooringSync] Initial dock moor boat=" + _boatId + " rope #" + chosenIndex + ": " + e.Message);
                return false;
            }
            finally { _applying = false; }

            if (chosen.IsMoored() && chosenIndex >= 0 && GetMooredSpring(chosen) == dock.spring &&
                dock.spring.connectedBody == chosen.GetBoatRigidbody())
            {
                CancelHandoverRetry(chosenIndex);
                SendRopeState((ushort)chosenIndex);
                Remember("starter Moor #" + chosenIndex);
                Plugin.Logger.LogInfo("[MooringSync] Initial starter dock moor applied boat=" + _boatId + " rope #" + chosenIndex);
                return true;
            }
            return false;
        }

        // Initial mooring has its own bounded timeout and anchor fallback. Only a
        // handover can keep retrying after the body is allowed to drift.
        private bool DockHoldExpired(float now) =>
            _pendingInitialMooringDeadline <= 0f && _kinematicHoldDeadline > 0f && now >= _kinematicHoldDeadline;

        private void HoldKinematicWhileWaitingDock()
        {
            // A destroyed Unity body compares equal to null even while its
            // managed reference and publication deadline are still present.
            if (_heldKinematicForMooring == null && _kinematicHoldDeadline > 0f)
                ReleaseMooringKinematicHold();
            if (_boundBoat == null || !SessionGateway.SimulatesBoat(_boatId) || !IsWaitingForDockMooring)
            {
                if (_heldKinematicForMooring) ReleaseMooringKinematicHold();
                return;
            }
            float now = Time.unscaledTime;
            // Never re-freeze a boat every 4.5 seconds while a distant target streams in.
            if (_kinematicHoldDeadline < 0f) return;
            bool loadingOrRelocating = IsRelocationOrSceneLoading();
            if (_heldKinematicForMooring != null)
            {
                if (loadingOrRelocating)
                {
                    if (_kinematicHoldDeadline > 0f && _kinematicHoldDeadline < now + 4.5f)
                        _kinematicHoldDeadline = now + 4.5f;
                    return;
                }
                if (DockHoldExpired(now))
                {
                    ReleaseMooringKinematicHold();
                    if (!_heldKinematicForMooring) _kinematicHoldDeadline = -1f;
                }
                return;
            }
            Rigidbody rb = BoatSync.FindBody(_boundBoat);
            if (rb == null || VesselBodyHoldTable.Instance.IsHeld(rb) || ShipyardSync.HoldsPierBody(rb))
                return;
            BoatLocalItems localItems = rb.GetComponent<BoatLocalItems>();
            if (!loadingOrRelocating && localItems != null && !localItems.SafeToEnableBoatPhysics())
            {
                // A cleared cache can leave itemsLoaded false. Resume the native
                // settling counter even when this hold has not acquired the body.
                if (rb.isKinematic) BoatSync.WaitingForCargo(rb.transform);
                return;
            }
            if (rb.isKinematic || rb.velocity.sqrMagnitude < 0.25f)
            {
                _heldKinematicForMooring = rb;
                _kinematicHoldDeadline = now + 4.5f;
                if (!rb.isKinematic)
                {
                    rb.velocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                    rb.isKinematic = true;
                }
            }
        }

        private void ReleaseMooringKinematicHold()
        {
            var rb = _heldKinematicForMooring;
            _heldKinematicForMooring = null;
            _kinematicHoldDeadline = 0f;
            if (rb == null || VesselBodyHoldTable.Instance.IsHeld(rb) || ShipyardSync.HoldsPierBody(rb))
                return;
            // The context can be invalidated during relocation, a sale or a
            // rebuild. Never unfreeze a replacement body or bypass native gates.
            var horizon = rb.GetComponentInChildren<BoatHorizon>(true);
            NpcBoatPatches.ClearCooldown(horizon);
            if (_boundBoat == null || BoatSync.FindBody(_boundBoat) != rb || !SessionGateway.SimulatesBoat(_boatId) ||
                !GameState.playing || GameState.recovering || GameState.currentlyLoading || GameState.justStarted ||
                GameState.changingStartRegion || GameState.currentShipyard != null || GameState.sleeping ||
                (horizon != null && !horizon.closeToPlayer) || BoatSync.WaitingForCargo(rb.transform)) return;
            rb.isKinematic = false;
            BoatSync.ResetSafetyMonitor(rb.transform);
            MooringSpringRebinder.RebindForBody(rb);
        }

        internal void CancelHandoverRetry(int idx)
        {
            if (idx >= 0) _pendingHandoverMoorings.Supersede((ushort)idx);
        }

        internal void ApplyHandoverMoorings(ushort boatIndex, MooringLinkDto[] moorings)
        {
            if (_fleet != null)
            {
                // A context constructor ticks immediately. It must not retry the
                // outgoing leader's ledger while the new snapshot is being installed.
                var recovery = RecoveryFor(boatIndex);
                recovery.Replace(null);
                var c = _fleet.Get(boatIndex);
                // A continuing pier preview deliberately suspends the normal
                // contexts. Reconcile its lines before ReleasePier enables physics.
                if (c == null && ShipyardSync.IsLocalPierPreview(boatIndex))
                {
                    var hull = BoatLocator.FindByIndex(boatIndex);
                    if (hull != null && ShipyardSync.HoldsPierBody(BoatSync.FindBody(hull)))
                        c = new MooringSync(_clock, hull, boatIndex, recovery);
                }
                if (c == null)
                {
                    BoatLocator.ForceRescan();
                    _fleet.Refresh(force: true);
                    c = _fleet.Get(boatIndex);
                }
                if (c != null) c.ApplyHandoverMoorings(boatIndex, moorings);
                else recovery.Defer(moorings);
                return;
            }
            if (boatIndex != _boatId) return;
            bool deferred = _pendingHandoverMoorings.NeedsProjection;
            var changedSinceSnapshot = _pendingHandoverMoorings.ChangedSinceSnapshot;
            _pendingHandoverMoorings.Replace(moorings);
            BeginDockWait();
            _nextHandoverRetry = Time.unscaledTime + DockRetrySeconds;
            _dockRequests.Clear();
            _missingApplyDock.Clear();
            _remoteTargetLengthSq.Clear();
            _clientStates.Clear();
            _pendingLength.Clear();

            var ropes = _bm != null ? _bm.ropes : null;
            if (ropes == null || ropes.Length == 0)
            {
                RefetchBoat();
                ropes = _bm != null ? _bm.ropes : null;
            }
            if (ropes == null || ropes.Length == 0)
            {
                _pendingHandoverMoorings.Defer(moorings);
                return;
            }
            PopulateRopesFromMooringSet(_bm);

            bool[] active = new bool[ropes.Length];
            GPButtonDockMooring[] sceneDocks = null;
            if (moorings != null)
            {
                for (int i = 0; i < moorings.Length; i++)
                {
                    MooringLinkDto entry = moorings[i];
                    if (entry == null || !entry.IsActive) continue;
                    ushort index = entry.MooringIndex;
                    if (index >= ropes.Length) continue;
                    active[index] = true;
                    var rope = ropes[index];
                    if (rope == null) continue;
                    if (rope.held != null || HasPendingThrow(index))
                    {
                        CancelHandoverRetry(index);
                        continue;
                    }

                    GPButtonDockMooring dock = FindHandoverDock(entry, ref sceneDocks, rope, _boundBoat);
                    if (dock != null && (!deferred || WithinRetryReach(entry, rope, dock)))
                        ApplyHandoverLink(index, entry, rope, dock);
                }
            }

            if (_pendingHandoverMoorings.Count > 0)
                HoldKinematicWhileWaitingDock();

            // Promotion has just reactivated the old springs. A still-pending
            // replacement must not pull the new leader back to its previous dock
            // after the short physics hold expires. Keep the saved link for retry.
            for (int i = 0; i < ropes.Length; i++)
            {
                if (changedSinceSnapshot?.Contains((ushort)i) == true ||
                    (active[i] && !_pendingHandoverMoorings.ContainsKey((ushort)i))) continue;
                var rope = ropes[i];
                if (rope == null || !rope.IsMoored() || rope.held != null || HasPendingThrow((ushort)i)) continue;
                _applying = true;
                try
                {
                    rope.Unmoor();
                    rope.ResetRopePos();
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogWarning("[MooringSync] ApplyHandoverMoorings unmoor boat=" + _boatId + " rope #" + i + ": " + e.Message);
                }
                finally { _applying = false; }
                if (!active[i]) SendRopeState((ushort)i);
            }
        }

        private void RetryHandoverMoorings()
        {
            if (!_pendingHandoverMoorings.NeedsProjection && _pendingHandoverMoorings.Count == 0) return;
            if (!SessionGateway.IsConnected()) return;
            if (!SessionGateway.SimulatesBoat(_boatId)) return;
            if (Time.unscaledTime < _nextHandoverRetry) return;
            // Back off expensive scene scans, not the saved link itself.
            _nextHandoverRetry = Time.unscaledTime + _pendingHandoverMoorings.NextRetryDelay();

            var ropes = _bm != null ? _bm.ropes : null;
            if (ropes == null) { RefetchBoat(); ropes = _bm != null ? _bm.ropes : null; }
            if (ropes == null || ropes.Length == 0) return;
            if (_pendingHandoverMoorings.NeedsProjection)
            {
                ApplyHandoverMoorings(_boatId, _pendingHandoverMoorings.PendingLinks());
                return;
            }
            PopulateRopesFromMooringSet(_bm);

            _handoverRetryScratch.Clear();
            _handoverRetryScratch.AddRange(_pendingHandoverMoorings.Keys);
            GPButtonDockMooring[] sceneDocks = null;
            for (int i = 0; i < _handoverRetryScratch.Count; i++)
            {
                ushort idx = _handoverRetryScratch[i];
                if (!_pendingHandoverMoorings.TryGetValue(idx, out var pending)) continue;
                if (idx >= ropes.Length || ropes[idx] == null) continue;
                var rope = ropes[idx];
                bool carryHeld = _carries.TryGetValue(idx * 2, out var carry) &&
                    (carry.Holder != 0 || (carry.Item != null && carry.Item.held != null));
                if (rope.held != null || carryHeld || HasPendingThrow(idx))
                {
                    _pendingHandoverMoorings.Remove(idx);
                    continue;
                }
                GPButtonDockMooring dock = FindHandoverDock(pending, ref sceneDocks, rope, _boundBoat);
                if (dock == null || !WithinRetryReach(pending, rope, dock)) continue;
                ApplyHandoverLink(idx, pending, rope, dock);
            }
            _handoverRetryScratch.Clear();
        }

        // The hull or the dock may have moved while either end was unavailable.
        private bool WithinRetryReach(MooringLinkDto pending, PickupableBoatMooringRope rope, GPButtonDockMooring dock)
        {
            if (!TryGetRopeAnchorPos(rope, _boundBoat, out Vector3 anchor, out bool exact)) return true;
            float reach = Mathf.Max(0f, pending.SpringLength) + (exact ? 6f : 22f);
            return (dock.transform.position - anchor).sqrMagnitude <= reach * reach;
        }

        private void ApplyHandoverLink(ushort index, MooringLinkDto entry, PickupableBoatMooringRope rope, GPButtonDockMooring dock)
        {
            if (dock == null || dock.spring == null || rope == null || rope.GetBoatRigidbody() == null ||
                rope.GetBoatRigidbody() != BoatSync.FindBody(_boundBoat) || !MooringCarryPatches.DockAvailable(dock, rope)) return;
            float springLen = (!float.IsNaN(entry.SpringLength) && !float.IsInfinity(entry.SpringLength) && entry.SpringLength >= 0f)
                ? entry.SpringLength
                : 0f;
            float lengthSq = springLen * springLen;
            _applying = true;
            try
            {
                _missingApplyDock.Remove(index);
                _remoteTargetLengthSq.Remove(index);
                if (_carries.TryGetValue(index * 2, out var carry))
                {
                    if (carry.Item != null && carry.Item.held == null)
                        carry.Holder = 0;
                    carry.RemoteHeldPose = null;
                    RestoreCarry(carry);
                    if (carry.Item != null && carry.Item.held == null && carry.Item.gameObject.layer == 2)
                        carry.Item.gameObject.layer = 0;
                }
                else if (rope.held == null && rope.gameObject.layer == 2)
                {
                    rope.gameObject.layer = 0;
                }
                if (rope.held == null)
                {
                    var ropeCol = rope.GetComponent<Collider>();
                    if (ropeCol != null) ropeCol.enabled = true;
                }
                // IsMoored only checks the rope's spring reference. A free
                // spring needs the native attachment before restoring its length.
                if (rope.IsMoored() && (DockFor(rope) != dock || dock.spring.connectedBody == null))
                    rope.Unmoor();
                if (!rope.IsMoored())
                {
                    if (ItemComponents.Read<bool>(rope, "throwing")) StopRopeMotion(rope);
                    rope.MoorTo(dock);
                    if (!rope.IsMoored() || GetMooredSpring(rope) != dock.spring ||
                        dock.spring.connectedBody != rope.GetBoatRigidbody()) return;
                    RememberDock(dock);
                }
                else if (DockFor(rope) == dock)
                {
                    // The handover snapshot can be applied before the new lease is published.
                    MooringSpringRebinder.RebindSpringJoint(dock.spring, rope.GetBoatRigidbody());
                }
                ApplyLength(rope, lengthSq);
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[MooringSync] ApplyHandoverMoorings boat=" + _boatId + " rope #" + index + ": " + e.Message);
                return;
            }
            finally { _applying = false; }
            if (!rope.IsMoored() || DockFor(rope) != dock || dock.spring == null ||
                dock.spring.connectedBody == null || dock.spring.connectedBody != rope.GetBoatRigidbody()) return;
            CancelHandoverRetry(index);
            Remember("handover Moor #" + index);
            SendRopeState(index);
        }

        // A Dedicated dock hash is not a native registration slot. Only export
        // a slot that still resolves to this exact bollard in the loaded scene.
        internal static int NativeSaveSlot(MooringLinkDto link)
        {
            if (!Runtime.NativeSailwindBuild.SavesMooringLength || Moorings.instance == null ||
                !CoordSpace.Ready || link.TargetRealPos == Vector3.zero) return 0;
            var docks = Moorings.instance.moorings;
            if (docks == null) return 0;
            var dock = FindHandoverDock(link, ref docks);
            if (dock == null || (CoordSpace.LocalToReal(dock.transform.position) - link.TargetRealPos).sqrMagnitude > 0.04f)
                return 0;
            int slot = dock.mooringIndex;
            return slot > 0 && slot < docks.Length && docks[slot] == dock ? slot : 0;
        }

        private static GPButtonDockMooring FindHandoverDock(
            MooringLinkDto entry,
            ref GPButtonDockMooring[] sceneDocks,
            PickupableBoatMooringRope rope = null,
            Transform boat = null)
        {
            if (entry == null) return null;
            if (entry.IsVesselTarget)
            {
                Transform targetBoat = BoatLocator.FindByIndex(entry.TargetBoatIndex);
                if (targetBoat == null) return null;
                Transform body = BoatSync.ResolveSaveableBody(targetBoat);
                if (entry.TargetDockId != 0)
                {
                    GPButtonDockMooring pathMatch = FindVesselCleatByPathHash(targetBoat, entry.TargetDockId);
                    if (pathMatch == null && body != null && body != targetBoat)
                        pathMatch = FindVesselCleatByPathHash(body, entry.TargetDockId);
                    if (pathMatch != null) return pathMatch;
                }
                GPButtonDockMooring match = FindVesselCleat(targetBoat, entry.TargetCleatIndex);
                if (match == null && body != null && body != targetBoat)
                    match = FindVesselCleat(body, entry.TargetCleatIndex);
                return match;
            }
            if (entry.TargetDockId == 0)
            {
                if (entry.TargetRealPos != Vector3.zero)
                {
                    if (sceneDocks == null) sceneDocks = UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>();
                    return FindDockNear(entry.TargetRealPos, sceneDocks);
                }
                return null;
            }
            if (sceneDocks == null) sceneDocks = UnityEngine.Object.FindObjectsOfType<GPButtonDockMooring>();
            GPButtonDockMooring hashMatch = null;
            for (int i = 0; i < sceneDocks.Length; i++)
            {
                var d = sceneDocks[i];
                if (d == null) continue;
                Vector3 dockReal = CoordSpace.Ready ? CoordSpace.LocalToReal(d.transform.position) : d.transform.position;
                if (BubbleClientController.ComputeStableDockHash(d.name, dockReal) != entry.TargetDockId) continue;
                if (d.transform.GetSiblingIndex() == entry.TargetCleatIndex) return d;
                if (hashMatch == null) hashMatch = d;
            }
            if (hashMatch != null) return hashMatch;

            bool hasAnchor = TryGetRopeAnchorPos(rope, boat, out Vector3 anchorPos, out bool exactAnchor);
            float maxSearchDist = hasAnchor
                ? (Mathf.Max(0f, entry.SpringLength) + (exactAnchor ? 6f : 22f))
                : float.MaxValue;
            float maxSearchSqr = hasAnchor ? maxSearchDist * maxSearchDist : float.MaxValue;

            GPButtonDockMooring quantMatch = null;
            for (int i = 0; i < sceneDocks.Length; i++)
            {
                var d = sceneDocks[i];
                if (d == null) continue;
                if (hasAnchor && (d.transform.position - anchorPos).sqrMagnitude > maxSearchSqr) continue;
                Vector3 dockReal = CoordSpace.Ready ? CoordSpace.LocalToReal(d.transform.position) : d.transform.position;
                int qx = Mathf.RoundToInt(dockReal.x * 10f);
                int qy = Mathf.RoundToInt(dockReal.y * 10f);
                int qz = Mathf.RoundToInt(dockReal.z * 10f);
                bool matchedNeighbor = false;
                for (int dx = -1; dx <= 1 && !matchedNeighbor; dx++)
                    for (int dy = -1; dy <= 1 && !matchedNeighbor; dy++)
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            if (dx == 0 && dy == 0 && dz == 0) continue;
                            if (BubbleClientController.ComputeStableDockHashQuantized(d.name, qx + dx, qy + dy, qz + dz) == entry.TargetDockId)
                            {
                                matchedNeighbor = true;
                                break;
                            }
                        }
                if (!matchedNeighbor) continue;
                if (d.transform.GetSiblingIndex() == entry.TargetCleatIndex) return d;
                if (quantMatch == null) quantMatch = d;
            }
            if (quantMatch != null) return quantMatch;
            // Do not substitute a neighbouring bollard for a modern identified dock
            // that may still be loading. Older saves have no recorded position.
            if (entry.TargetRealPos != Vector3.zero) return null;

            if (!hasAnchor) return null;
            float tolerance = exactAnchor ? 5f : 20f;
            GPButtonDockMooring bestNameMatch = null;
            bool bestSiblingMatch = false;
            float bestDiff = float.MaxValue;
            for (int i = 0; i < sceneDocks.Length; i++)
            {
                var d = sceneDocks[i];
                if (d == null) continue;
                if (entry.TargetBoatIndex != 0 && BubbleClientController.ComputeNameHash16(d.name) != entry.TargetBoatIndex) continue;
                float dist = Vector3.Distance(d.transform.position, anchorPos);
                float diff = entry.SpringLength > 0.01f ? Mathf.Abs(dist - entry.SpringLength) : dist;
                if (diff > tolerance) continue;
                bool siblingMatch = d.transform.GetSiblingIndex() == entry.TargetCleatIndex;
                if (entry.TargetBoatIndex == 0 && !siblingMatch) continue;
                if (bestNameMatch == null ||
                    (siblingMatch && !bestSiblingMatch) ||
                    (siblingMatch == bestSiblingMatch && diff < bestDiff))
                {
                    bestNameMatch = d;
                    bestSiblingMatch = siblingMatch;
                    bestDiff = diff;
                }
            }
            return bestNameMatch;
        }

        private static bool TryGetRopeAnchorPos(PickupableBoatMooringRope rope, Transform boat, out Vector3 anchorPos, out bool exact)
        {
            if (rope != null)
            {
                if (!rope.IsMoored() && rope.held == null)
                {
                    anchorPos = rope.transform.position;
                    exact = true;
                    return true;
                }
                SpringJoint spring = GetMooredSpring(rope);
                if (spring != null && spring.connectedBody != null)
                {
                    anchorPos = spring.connectedBody.transform.TransformPoint(spring.connectedAnchor);
                    exact = true;
                    return true;
                }
            }
            if (boat != null)
            {
                anchorPos = boat.position;
                exact = false;
                return true;
            }
            anchorPos = Vector3.zero;
            exact = false;
            return false;
        }

        private static GPButtonDockMooring FindVesselCleatByPathHash(Transform root, int targetPathHash)
        {
            if (root == null || targetPathHash == 0) return null;
            var cleats = root.GetComponentsInChildren<GPButtonDockMooring>(true);
            if (cleats == null || cleats.Length == 0) return null;
            for (int i = 0; i < cleats.Length; i++)
            {
                var d = cleats[i];
                if (d != null && BubbleClientController.ComputeRelativeCleatPathHash(root, d.transform, d) == targetPathHash)
                    return d;
            }
            return null;
        }

        private static GPButtonDockMooring FindVesselCleat(Transform root, int targetCleatIndex)
        {
            if (root == null) return null;
            var cleats = root.GetComponentsInChildren<GPButtonDockMooring>(true);
            if (cleats == null || cleats.Length == 0) return null;
            for (int i = 0; i < cleats.Length; i++)
            {
                var d = cleats[i];
                if (d != null && d.transform.GetSiblingIndex() == targetCleatIndex) return d;
            }
            if (targetCleatIndex >= 0 && targetCleatIndex < cleats.Length && cleats[targetCleatIndex] != null)
                return cleats[targetCleatIndex];
            return cleats.Length == 1 ? cleats[0] : null;
        }
    }
}
