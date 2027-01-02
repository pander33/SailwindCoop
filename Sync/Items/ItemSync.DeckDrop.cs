using System;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal readonly struct DeckDropScope
    {
        internal readonly ulong World;
        internal readonly uint Bubble, Epoch, Leader, Generation, Transfer;
        internal readonly int Item;
        internal readonly ushort Boat;
        internal readonly Guid Vessel;
        internal DeckDropScope(ulong world,uint bubble,uint epoch,uint leader,int item,ushort boat,Guid vessel,uint generation,uint transfer)
        { World=world; Bubble=bubble; Epoch=epoch; Leader=leader; Item=item; Boat=boat; Vessel=vessel; Generation=generation; Transfer=transfer; }
        // A missing projection (held, in a cart, attached, streamed out or not the simulator) has no deck.
        internal static bool CanWake(ushort accepted, ushort resolved, bool kinematic) =>
            !kinematic && accepted != 0 && accepted != BoatLocator.NoBoat && accepted == resolved;
        internal bool Same(DeckDropScope other) => Item>0 && World!=0 && Bubble!=0 && Epoch!=0 && Leader!=0 &&
            World==other.World && Bubble==other.Bubble && Epoch==other.Epoch && Leader==other.Leader && Item==other.Item &&
            Boat==other.Boat && Vessel==other.Vessel && Generation==other.Generation && Transfer==other.Transfer;
    }

    internal enum PendingDeckReleaseAction : byte { Wait, Cancel, ReleaseVelocity, ReleaseZero, Reconcile }
    internal enum PendingDeckLedgerDisposition : byte { Replay, CurrentOnly, Wait, Cancel }
    internal enum PendingDeckWaitReason : byte
    {
        None = 0,
        TimerOrSupport = 1,
        AdminFloor = 2,
        PendingRestore = 3,
        AwaitingDeferredSpawn = 4,
        ConflictingLedger = 5,
        DeferredFollowerSupport = 6,
    }

    internal enum PendingDropDemotionAction : byte
    {
        Cancel = 0,
        KeepBlocked = 1,
        RestoreFollowerInteractive = 2,
    }

    internal enum PendingDropReceiptAction : byte
    {
        Ignore = 0,
        CancelWithoutPhysics = 1,
        CompleteFollowerInteractive = 2,
        DeferFollowerInteraction = 3,
        CompleteLeaderReconcile = 4,
        DeferLeaderReconcile = 5,
    }

    internal enum PendingDropQueueAction : byte
    {
        Wait = 0,
        WaitWithBaselineRequest = 1,
        Cancel = 2,
        RetryAcceptedProjection = 3,
        ReleaseVelocity = 4,
        ReleaseZero = 5,
        ReconcileLeader = 6,
        RestoreFollowerInteractive = 7,
    }

    internal readonly struct PendingDropRouteKey : IEquatable<PendingDropRouteKey>
    {
        internal readonly ulong World;
        internal readonly uint Bubble, Epoch, Leader;
        internal readonly bool IsLeader;

        internal PendingDropRouteKey(ulong world, uint bubble, uint epoch, uint leader, bool isLeader)
        {
            World = world;
            Bubble = bubble;
            Epoch = epoch;
            Leader = leader;
            IsLeader = isLeader;
        }

        internal bool IsValid => World != 0 && Bubble != 0 && Epoch != 0;

        public bool Equals(PendingDropRouteKey other) =>
            World == other.World && Bubble == other.Bubble && Epoch == other.Epoch &&
            Leader == other.Leader && IsLeader == other.IsLeader;

        public override bool Equals(object obj) => obj is PendingDropRouteKey other && Equals(other);

        public override int GetHashCode()
        {
            unchecked
            {
                int h = World.GetHashCode();
                h = (h * 397) ^ (int)Bubble;
                h = (h * 397) ^ (int)Epoch;
                h = (h * 397) ^ (int)Leader;
                h = (h * 397) ^ (IsLeader ? 1 : 0);
                return h;
            }
        }
    }

    // Rate-limited, route-deduplicated standard baseline request gate for blocked pending drops.
    internal struct PendingDropBaselineRequestGate
    {
        internal const float MinIntervalSeconds = 5f;
        internal const int MaxRequestsPerRoute = 3;

        private PendingDropRouteKey _route;
        private float _nextAllowedAt;
        private int _sentForRoute;

        internal void Reset()
        {
            _route = default;
            _nextAllowedAt = 0f;
            _sentForRoute = 0;
        }

        internal bool TryRequest(PendingDropRouteKey route, float now, bool canSendBaselineRequest)
        {
            if (!route.IsValid) return false;
            if (!_route.Equals(route))
            {
                _route = route;
                _nextAllowedAt = 0f;
                _sentForRoute = 0;
            }
            if (!canSendBaselineRequest) return false;
            if (_sentForRoute >= MaxRequestsPerRoute || now < _nextAllowedAt) return false;
            _sentForRoute++;
            _nextAllowedAt = now + MinIntervalSeconds;
            return true;
        }
    }

    internal readonly struct PendingDropDemotionInput
    {
        internal readonly bool SameIdentityAndWorld;
        internal readonly bool Tombstoned;
        internal readonly bool Superseded;
        internal readonly bool Hidden;
        internal readonly bool AwaitingAuthoritativePlacement;
        internal readonly bool AdminFloor;

        internal PendingDropDemotionInput(
            bool sameIdentityAndWorld,
            bool tombstoned,
            bool superseded,
            bool hidden,
            bool awaitingAuthoritativePlacement,
            bool adminFloor)
        {
            SameIdentityAndWorld = sameIdentityAndWorld;
            Tombstoned = tombstoned;
            Superseded = superseded;
            Hidden = hidden;
            AwaitingAuthoritativePlacement = awaitingAuthoritativePlacement;
            AdminFloor = adminFloor;
        }
    }

    internal readonly struct PendingDropReceiptInput
    {
        internal readonly bool SameIdentityAndWorld;
        internal readonly bool Tombstoned;
        internal readonly bool AdminFloor;
        internal readonly uint AcceptedRevision;
        internal readonly uint IncomingRevision;
        internal readonly bool PlacementApplied;
        internal readonly bool ScalarOnly;
        internal readonly bool LoosePlacement;
        internal readonly bool OriginalRouteLost;
        internal readonly bool SupportChanged;
        internal readonly bool PoseChanged;
        internal readonly bool LedgerConflictsWithIncoming;
        internal readonly bool IsLeader;
        internal readonly bool LeaderSimulationReady;
        internal readonly bool FollowerSupportReady;

        internal PendingDropReceiptInput(
            bool sameIdentityAndWorld,
            bool tombstoned,
            bool adminFloor,
            uint acceptedRevision,
            uint incomingRevision,
            bool placementApplied,
            bool scalarOnly,
            bool loosePlacement,
            bool originalRouteLost,
            bool supportChanged,
            bool poseChanged,
            bool ledgerConflictsWithIncoming,
            bool isLeader,
            bool leaderSimulationReady,
            bool followerSupportReady)
        {
            SameIdentityAndWorld = sameIdentityAndWorld;
            Tombstoned = tombstoned;
            AdminFloor = adminFloor;
            AcceptedRevision = acceptedRevision;
            IncomingRevision = incomingRevision;
            PlacementApplied = placementApplied;
            ScalarOnly = scalarOnly;
            LoosePlacement = loosePlacement;
            OriginalRouteLost = originalRouteLost;
            SupportChanged = supportChanged;
            PoseChanged = poseChanged;
            LedgerConflictsWithIncoming = ledgerConflictsWithIncoming;
            IsLeader = isLeader;
            LeaderSimulationReady = leaderSimulationReady;
            FollowerSupportReady = followerSupportReady;
        }
    }

    internal readonly struct PendingDropQueueInput
    {
        internal readonly bool SameIdentityAndWorld;
        internal readonly bool Superseded;
        internal readonly PendingDeckLedgerDisposition Ledger;
        internal readonly bool AdminFloor;
        internal readonly bool PendingRestore;
        internal readonly bool AwaitingDeferredSpawn;
        internal readonly bool PlacementSuperseded;
        internal readonly bool PlacementMatchesCurrentLedger;
        internal readonly bool BlockPlacementReplay;
        internal readonly bool OriginalRouteLost;
        internal readonly bool IsLeader;
        internal readonly bool CurrentRoute;
        internal readonly bool ExpectedSupportReady;
        internal readonly bool FollowerSupportReady;
        internal readonly bool DeferFollowerInteraction;
        internal readonly bool Hidden;
        internal readonly bool Due;
        internal readonly bool RetryDue;

        internal PendingDropQueueInput(
            bool sameIdentityAndWorld,
            bool superseded,
            PendingDeckLedgerDisposition ledger,
            bool adminFloor,
            bool pendingRestore,
            bool awaitingDeferredSpawn,
            bool placementSuperseded,
            bool placementMatchesCurrentLedger,
            bool blockPlacementReplay,
            bool originalRouteLost,
            bool isLeader,
            bool currentRoute,
            bool expectedSupportReady,
            bool followerSupportReady,
            bool deferFollowerInteraction,
            bool hidden,
            bool due,
            bool retryDue)
        {
            SameIdentityAndWorld = sameIdentityAndWorld;
            Superseded = superseded;
            Ledger = ledger;
            AdminFloor = adminFloor;
            PendingRestore = pendingRestore;
            AwaitingDeferredSpawn = awaitingDeferredSpawn;
            PlacementSuperseded = placementSuperseded;
            PlacementMatchesCurrentLedger = placementMatchesCurrentLedger;
            BlockPlacementReplay = blockPlacementReplay;
            OriginalRouteLost = originalRouteLost;
            IsLeader = isLeader;
            CurrentRoute = currentRoute;
            ExpectedSupportReady = expectedSupportReady;
            FollowerSupportReady = followerSupportReady;
            DeferFollowerInteraction = deferFollowerInteraction;
            Hidden = hidden;
            Due = due;
            RetryDue = retryDue;
        }
    }

    internal readonly struct PendingDropQueueDecision
    {
        internal readonly PendingDropQueueAction Action;
        internal readonly PendingDeckWaitReason WaitReason;
        internal readonly bool RetireThrow;
        internal readonly bool BlockPlacementReplay;

        internal PendingDropQueueDecision(
            PendingDropQueueAction action,
            PendingDeckWaitReason waitReason = PendingDeckWaitReason.None,
            bool retireThrow = false,
            bool blockPlacementReplay = false)
        {
            Action = action;
            WaitReason = waitReason;
            RetireThrow = retireThrow;
            BlockPlacementReplay = blockPlacementReplay;
        }
    }

    // Pure state decision machine separating follower display posture from ownership of the
    // original drop impulse across demotion, authoritative placement receipt, and re-promotion.
    internal static class PendingDeckDropDecision
    {
        internal const float ProlongedWaitLogDelaySeconds = 5f;
        internal const float ProlongedWaitLogIntervalSeconds = 10f;

        internal static bool ShouldHoldPhysicsOnPromotion(bool hasPendingDynamic) => hasPendingDynamic;

        internal static PendingDeckWaitReason ClassifyWaitReason(
            PendingDeckLedgerDisposition ledger,
            bool floor,
            bool pendingRestore,
            bool awaitingDeferredSpawn,
            bool placementMatchesCurrentLedger)
        {
            if (floor) return PendingDeckWaitReason.AdminFloor;
            if (pendingRestore) return PendingDeckWaitReason.PendingRestore;
            if (awaitingDeferredSpawn) return PendingDeckWaitReason.AwaitingDeferredSpawn;
            if (ledger == PendingDeckLedgerDisposition.Wait && !placementMatchesCurrentLedger)
                return PendingDeckWaitReason.ConflictingLedger;
            return PendingDeckWaitReason.None;
        }

        internal static bool LedgerConflictsWithIncoming(
            bool found,
            bool tombstone,
            bool floor,
            bool preDropObservation,
            bool scalarReceipt,
            uint ledgerRevision,
            ushort ledgerBoat,
            uint ledgerParent,
            uint incomingRevision,
            ushort incomingBoat,
            uint incomingParent)
        {
            if (!found || tombstone || floor || preDropObservation || scalarReceipt) return false;
            if (ledgerRevision > incomingRevision) return true;
            return ledgerRevision == incomingRevision && (ledgerBoat != incomingBoat || ledgerParent != incomingParent);
        }

        internal static PendingDropDemotionAction DecideDemotion(in PendingDropDemotionInput input)
        {
            if (!input.SameIdentityAndWorld || input.Tombstoned || input.Superseded)
                return PendingDropDemotionAction.Cancel;
            if (input.Hidden || input.AwaitingAuthoritativePlacement || input.AdminFloor)
                return PendingDropDemotionAction.KeepBlocked;
            return PendingDropDemotionAction.RestoreFollowerInteractive;
        }

        internal static PendingDropReceiptAction DecidePlacementReceipt(in PendingDropReceiptInput input)
        {
            if (!input.SameIdentityAndWorld || input.Tombstoned)
                return PendingDropReceiptAction.CancelWithoutPhysics;
            if (input.AdminFloor || input.ScalarOnly || !input.PlacementApplied ||
                input.IncomingRevision < input.AcceptedRevision || input.LedgerConflictsWithIncoming)
                return PendingDropReceiptAction.Ignore;
            if (!input.LoosePlacement)
                return PendingDropReceiptAction.CancelWithoutPhysics;

            bool changed = input.SupportChanged || input.PoseChanged;
            bool supersedes = PendingDeckPlacementWitness.Supersedes(
                input.AcceptedRevision, input.IncomingRevision, placementApplied: true, changed: changed);
            bool completesRetiredMatch = input.OriginalRouteLost &&
                input.IncomingRevision == input.AcceptedRevision && !changed;
            if (!supersedes && !completesRetiredMatch)
                return PendingDropReceiptAction.Ignore;

            if (input.IsLeader)
                return input.LeaderSimulationReady
                    ? PendingDropReceiptAction.CompleteLeaderReconcile
                    : PendingDropReceiptAction.DeferLeaderReconcile;

            return input.FollowerSupportReady
                ? PendingDropReceiptAction.CompleteFollowerInteractive
                : PendingDropReceiptAction.DeferFollowerInteraction;
        }

        // Evaluates identity, ledger disposition, wait reason, follower branch, and leader
        // pre-gate retry before the final PendingDeckReleaseGate.Observe release check.
        // Returns true when handled (Wait/WaitWithBaselineRequest/Cancel/Retry/RestoreFollowerInteractive).
        internal static bool TryDecideQueuePreGate(
            in PendingDropQueueInput input,
            out PendingDropQueueDecision decision,
            out bool retireThrow)
        {
            retireThrow = false;
            if (!input.SameIdentityAndWorld || input.Superseded || input.Ledger == PendingDeckLedgerDisposition.Cancel)
            {
                decision = new PendingDropQueueDecision(PendingDropQueueAction.Cancel);
                return true;
            }

            var waitReason = ClassifyWaitReason(
                input.Ledger,
                input.AdminFloor,
                input.PendingRestore,
                input.AwaitingDeferredSpawn,
                input.PlacementMatchesCurrentLedger);
            if (waitReason != PendingDeckWaitReason.None)
            {
                retireThrow = true;
                decision = new PendingDropQueueDecision(
                    PendingDropQueueAction.WaitWithBaselineRequest,
                    waitReason,
                    retireThrow: true,
                    blockPlacementReplay: true);
                return true;
            }

            if (!input.IsLeader)
            {
                decision = input.DeferFollowerInteraction
                    ? (input.FollowerSupportReady && !input.Hidden
                        ? new PendingDropQueueDecision(PendingDropQueueAction.RestoreFollowerInteractive)
                        : new PendingDropQueueDecision(PendingDropQueueAction.Wait, PendingDeckWaitReason.DeferredFollowerSupport))
                    : new PendingDropQueueDecision(PendingDropQueueAction.Wait, PendingDeckWaitReason.TimerOrSupport);
                return true;
            }

            bool canRepair = input.Ledger == PendingDeckLedgerDisposition.Replay &&
                !input.BlockPlacementReplay && !input.OriginalRouteLost;
            if (!canRepair) retireThrow = true;

            // Route loss alone never proves a new pose on an arbitrary deck.
            // ExpectedSupportReady always checks the validated support (either the original drop
            // support or the proven applied superseding placement's support).
            if (!input.ExpectedSupportReady && canRepair && input.CurrentRoute && !input.OriginalRouteLost &&
                input.Due && input.RetryDue)
            {
                decision = new PendingDropQueueDecision(PendingDropQueueAction.RetryAcceptedProjection);
                return true;
            }

            decision = default;
            return false;
        }

        internal static PendingDropQueueDecision DecideQueueStep(in PendingDropQueueInput input, PendingDeckReleaseGate gate)
        {
            if (TryDecideQueuePreGate(in input, out var preDecision, out bool retireThrow))
            {
                if (retireThrow) gate?.RetireThrow();
                return preDecision;
            }
            if (retireThrow) gate?.RetireThrow();

            bool effectiveDue = input.Due || input.PlacementSuperseded;
            var action = gate != null
                ? gate.Observe(identity: true, superseded: false, currentRoute: input.CurrentRoute, projection: input.ExpectedSupportReady, due: effectiveDue)
                : PendingDeckReleaseAction.Cancel;
            switch (action)
            {
                case PendingDeckReleaseAction.Cancel:
                    return new PendingDropQueueDecision(PendingDropQueueAction.Cancel);
                case PendingDeckReleaseAction.ReleaseVelocity:
                    return new PendingDropQueueDecision(PendingDropQueueAction.ReleaseVelocity);
                case PendingDeckReleaseAction.ReleaseZero:
                    return new PendingDropQueueDecision(PendingDropQueueAction.ReleaseZero);
                case PendingDeckReleaseAction.Reconcile:
                    return new PendingDropQueueDecision(PendingDropQueueAction.ReconcileLeader);
                default:
                    return new PendingDropQueueDecision(
                        PendingDropQueueAction.Wait,
                        PendingDeckWaitReason.TimerOrSupport,
                        retireThrow: retireThrow);
            }
        }

        internal static bool ShouldLogProlongedWait(
            float now,
            float createdAt,
            float nextLogAt,
            PendingDeckWaitReason current,
            PendingDeckWaitReason previous)
        {
            if (current == PendingDeckWaitReason.None) return false;
            if (now < createdAt + ProlongedWaitLogDelaySeconds) return false;
            return now >= nextLogAt || current != previous;
        }
    }

    // One queued Drop's accepted placement witness; no persisted history or replay log.
    internal static class PendingDeckPlacementWitness
    {
        internal static bool NeedsDelayedRelease(bool surfaceOrContainer, bool looseBoatDrop, bool projectionReady) =>
            surfaceOrContainer || (looseBoatDrop && !projectionReady);

        // These effects change the item's content/presentation, not its holder,
        // support or parent. RodHook changes the rod, not the separate hook item.
        internal static bool PreservePendingRelease(ItemAction action, bool pending) =>
            pending && (action == ItemAction.State || action == ItemAction.Unseal || action == ItemAction.RodHook);

        // The semantic drop has already been accepted. The native body may still be
        // attached to the old support until its target walk copy materializes.
        internal static void WriteAcceptedPose(ItemStateMsg state, CoordFrame frame, ushort boat,
            Vector3 pos, Quaternion rot)
        {
            state.Frame=frame;
            state.BoatIndex=boat;
            state.Pos=pos;
            state.Rot=rot;
            state.Vel=default; // never extrapolate a throw that has not been projected
            state.PoseTick=long.MinValue;
        }

        internal static bool Supersedes(uint accepted,uint incoming,bool placementApplied,bool changed) =>
            placementApplied && incoming>=accepted && (incoming>accepted || changed);

        internal static bool MayReplay(uint accepted,uint observed,ushort expectedBoat,ushort observedBoat,
            uint observedParent,bool retired) =>
            !retired && observed<=accepted && (observed<accepted ||
                (observedBoat==expectedBoat && observedParent==0));

        internal static bool SamePlacementObservation(ulong before, ulong observed) => before!=0 && before==observed;

        internal static PendingDeckLedgerDisposition ClassifyLedger(uint accepted,uint observed,
            ushort expectedBoat,ushort observedBoat,uint observedParent,bool found,bool floor,bool tombstone,bool scalarOnly,
            bool preAcceptedHandRow)
        {
            if(tombstone) return PendingDeckLedgerDisposition.Cancel;
            if(floor) return PendingDeckLedgerDisposition.Wait;
            if(scalarOnly) return PendingDeckLedgerDisposition.CurrentOnly;
            // A locally accepted request may have no prior SpawnObject ledger row
            // (locally authored item). Replay is still gated by exact item/lease/route.
            if(!found) return PendingDeckLedgerDisposition.Replay;
            // Confirmed custody was released after this exact row was observed.
            // The same revision can still describe its old support until our ACK;
            // a new observation receives no exemption, even with identical bytes.
            if(preAcceptedHandRow && observed<=accepted) return PendingDeckLedgerDisposition.Replay;
            if(MayReplay(accepted,observed,expectedBoat,observedBoat,observedParent,false))
                return PendingDeckLedgerDisposition.Replay;
            if(observedBoat!=expectedBoat || observedParent!=0) return PendingDeckLedgerDisposition.Wait;
            return PendingDeckLedgerDisposition.CurrentOnly;
        }
    }

    // A semantic Drop survives transient projection loss, but its original throw cannot.
    // These are not persisted operations; the ordinary item/session cancellation paths
    // own the lifetime of the queued release.
    internal sealed class PendingDeckReleaseGate
    {
        private bool _velocity;
        private bool _completed;
        internal bool OriginalRouteLost { get; private set; }

        internal PendingDeckReleaseGate(bool witness) { _velocity = witness; }
        internal void RetireThrow() { _velocity = false; }
        internal void RetireRoute() { OriginalRouteLost = true; RetireThrow(); }

        internal PendingDeckReleaseAction Observe(bool identity, bool superseded,
            bool currentRoute, bool projection, bool due)
        {
            if (_completed || !identity || superseded)
            {
                _completed = true;
                return PendingDeckReleaseAction.Cancel;
            }
            if (!currentRoute) RetireRoute();
            if (!projection) _velocity = false;
            if (!projection || !due) return PendingDeckReleaseAction.Wait;
            _completed = true;
            return _velocity ? PendingDeckReleaseAction.ReleaseVelocity :
                OriginalRouteLost ? PendingDeckReleaseAction.Reconcile : PendingDeckReleaseAction.ReleaseZero;
        }
    }

    public sealed partial class ItemSync
    {
        internal static bool LooseSimulatedDeck(ShipItem item, ItemRigidbody proxy, out ushort boat)
        {
            boat = BoatLocator.NoBoat;
            var sync = Instance;
            if (sync == null || item == null || proxy == null || item.itemRigidbodyC != proxy || !proxy.enabled ||
                !item.sold || item.nailed || item.held != null || LocalHand(item) || !sync._byItem.TryGetValue(item, out var e) ||
                e.NativeContainerReplica || sync._localHeld.ContainsKey(item) || _hiddenVisuals.ContainsKey(item) ||
                sync._pendingCargoRequests.ContainsKey(e.InstanceId) || sync._pendingCrateRequests.ContainsKey(e.InstanceId) ||
                sync.IsOperationCreated(item) || !sync.CanEnterPendingDynamic(item) || HooksHangMoreCompat.IsAttached(item) ||
                !TryGetSimulatedDeck(item,out ushort id)) return false;
            var walk = item.currentWalkCol;
            if (walk == null || !proxy.transform.IsChildOf(walk)) return false;
            boat=id;
            return true;
        }

        // The native distance timer deliberately runs every 5-8 s. An accepted transition
        // must not lose velocity merely because its previous projection still has the far bit.
        private static bool EffectiveOutOfRange(ShipItem item, ItemRigidbody proxy, bool native)
        {
            if (!native || !ItemPatches.NativeDeckRangeBound) return native;
            try
            {
                if (!LooseSimulatedDeck(item,proxy,out _)) return true;
                if (_refOutOfRange != null) _refOutOfRange(proxy) = false;
                else if (_fOutOfRange != null) _fOutOfRange.SetValue(proxy,false);
                else return true;
                return false;
            }
            catch { return true; }
        }

        private static void RefreshNativeDeckRange(ShipItem item, ItemRigidbody proxy)
        {
            if (proxy == null || !ItemPatches.NativeDeckRangeBound) return;
            ReadItemRigidbodyKinematicGuards(proxy, out bool native, out _);
            EffectiveOutOfRange(item, proxy, native); // clearing a bit never wakes a settled body
        }

        private bool TryCaptureDropRoute(ShipItem item, CoordFrame frame, ushort expectedBoat, out ItemEntry entry, out DeckDropScope scope)
        {
            scope = default;
            entry = null;
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var auth = coop?.Authority;
            if (!SessionGateway.IsBubbleLeader() || session == null || auth == null || session.WorldEpoch == 0 ||
                auth.ActiveBubbleId == 0 || auth.ActiveBubbleEpoch == 0 || item == null ||
                !_byItem.TryGetValue(item,out entry) || !IsCurrentItemEntry(entry) ||
                !_byInstanceId.TryGetValue(entry.InstanceId,out var current) || !ReferenceEquals(current,entry)) return false;
            uint transfer = 0, generation = 0;
            Guid vessel = Guid.Empty;
            ushort boat = BoatLocator.NoBoat;
            if (frame == CoordFrame.Boat)
            {
                boat = expectedBoat;
                if (boat == 0 || boat == BoatLocator.NoBoat || !SessionGateway.SimulatesBoat(boat) || DeckAuthorityHeld(boat) ||
                    session.Bubbles == null) return false;
                bool known = session.Bubbles.TryGetKnownVesselState(boat,out var currentHull) &&
                    currentHull != null && currentHull.VesselId != Guid.Empty && currentHull.Generation != 0;
                if (auth.TryGetActiveScopedLease(boat,out var lease))
                {
                    // A current, exact scoped lease witnesses the accepted transition
                    // even if the native geometry/manifest has not materialized yet.
                    if (lease.Vessel == Guid.Empty || lease.Generation == 0 || lease.Transfer == 0 ||
                        (known && (lease.Vessel != currentHull.VesselId || lease.Generation != currentHull.Generation)))
                        return false;
                    vessel = lease.Vessel; generation = lease.Generation; transfer = lease.Transfer;
                }
                else
                {
                    if (session.SupportsScopedAuthorityV1 || !known) return false;
                    vessel = currentHull.VesselId; generation = currentHull.Generation;
                }
            }
            else if (frame != CoordFrame.World) return false;
            scope = new DeckDropScope(session.WorldEpoch,auth.ActiveBubbleId,auth.ActiveBubbleEpoch,
                auth.LeaderNetId,entry.InstanceId,boat,vessel,generation,transfer);
            return true;
        }

        private bool SamePendingReleaseItem(PendingDynamicRelease p)
        {
            return p.Item != null && p.World != 0 && CoopBehaviour.Instance?.Dedicated?.WorldEpoch == p.World &&
                _byItem.TryGetValue(p.Item,out var entry) && ReferenceEquals(entry,p.Entry) && IsCurrentItemEntry(entry) &&
                _byInstanceId.TryGetValue(entry.InstanceId,out var current) && ReferenceEquals(entry,current) &&
                !_tombstones.Contains(entry.InstanceId);
        }

        private bool PendingReleaseSuperseded(PendingDynamicRelease p)
        {
            var item=p.Item;
            var irb=item != null ? item.itemRigidbodyC : null;
            return item==null || item.held!=null || LocalHand(item) || p.Entry.HolderNetId!=0 || p.Entry.InventorySlot>=0 ||
                _localHeld.ContainsKey(item) || InPersonalInventory(item) || CrateIdOf(p.Entry)!=0 || CargoPortOf(item)>=0 ||
                p.Entry.NativeContainerReplica || item.nailed || ItemComponents.InStove(item) ||
                IsHanging(item) || HooksHangMoreCompat.IsAttached(item) || HooksHangMoreCompat.VerifiedHook(item)!=null ||
                HangingHammocksCompat.IsHung(item) ||
                (irb!=null && (irb.attached || irb.inStove || irb.GetCurrentBox()!=null || irb.GetCurrentInventorySlot()!=null));
        }

        private bool IsPendingDropHidden(PendingDynamicRelease p) =>
            p?.Item == null || _hiddenVisuals.ContainsKey(p.Item) || !p.Item.gameObject.activeInHierarchy ||
            p.Entry.ParkedRemoteHand || IsBeltProjectionPending(p.Entry.InstanceId);

        // Follower support readiness: never requires leader simulation, checks only visual/geometry availability.
        private bool FollowerSupportReady(ShipItem item, CoordFrame frame, ushort expectedBoat)
        {
            if (item == null || !GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                !item.gameObject.activeInHierarchy || _hiddenVisuals.ContainsKey(item))
                return false;
            if (frame == CoordFrame.World) return CoordSpace.Ready;
            if (frame != CoordFrame.Boat || expectedBoat == 0 || expectedBoat == BoatLocator.NoBoat) return false;
            var hull = BoatLocator.FindByIndex(expectedBoat);
            return hull != null && hull.gameObject.activeInHierarchy;
        }

        // Separate logical route from current physical support. Missing geometry is
        // not shore and does not permit a second simulator, even for an accepted Drop.
        private bool DropProjectionReady(ShipItem item, CoordFrame frame, ushort expectedBoat)
        {
            var proxy=item.itemRigidbodyC;
            if (!SessionGateway.IsBubbleLeader() || !GameState.playing || GameState.currentlyLoading || GameState.recovering ||
                proxy==null || proxy.GetBody()==null || !item.gameObject.activeInHierarchy ||
                !proxy.gameObject.activeInHierarchy || !CanEnterPendingDynamic(item) || DeckAuthorityHeld(item))
                return false;
            if (frame==CoordFrame.World) return ItemSupportBoat(item)==null;
            return frame==CoordFrame.Boat && TryGetSimulatedDeck(item,out var boat) && boat==expectedBoat &&
                proxy.transform.IsChildOf(item.currentWalkCol);
        }

        private PendingDynamicRelease FindPendingDynamic(ItemEntry entry)
        {
            foreach(var pending in _pendingDynamic)
                if(ReferenceEquals(pending.Entry,entry)) return pending;
            return null;
        }

        private bool HasPendingDynamicForPromotion(ItemEntry entry) =>
            PendingDeckDropDecision.ShouldHoldPhysicsOnPromotion(FindPendingDynamic(entry) != null);

        private bool CanPublishPendingDropPose(PendingDynamicRelease p)
        {
            return p!=null && !p.Gate.OriginalRouteLost && !p.BlockPlacementReplay &&
                SamePendingReleaseItem(p) && !PendingReleaseSuperseded(p) &&
                !AwaitingAuthoritativeDropPlacement(p) &&
                ReadPendingDropLedger(p)==PendingDeckLedgerDisposition.Replay &&
                TryCaptureDropRoute(p.Item,p.Frame,p.Boat,out _,out var route) && p.Scope.Same(route);
        }

        private bool TryWritePendingDropPose(ItemEntry entry, ItemStateMsg state)
        {
            var p=FindPendingDynamic(entry);
            if(p?.Frame!=CoordFrame.Boat || !CanPublishPendingDropPose(p)) return false;
            PendingDeckPlacementWitness.WriteAcceptedPose(state,p.Frame,p.Boat,p.Pos,p.Rot);
            entry.HaveLast=false;
            return true;
        }

        private static bool IsBoatDropEntry(PendingDynamicRelease p) =>
            p != null && (p.Frame == CoordFrame.Boat || (p.Scope.Boat != 0 && p.Scope.Boat != BoatLocator.NoBoat));

        private bool PendingBoatDrop(ItemEntry entry) => IsBoatDropEntry(FindPendingDynamic(entry));

        private bool BlocksPendingBoatDropPublication(ItemEntry entry)
        {
            var p=FindPendingDynamic(entry);
            return IsBoatDropEntry(p) && !CanPublishPendingDropPose(p);
        }

        // The normal Drop and later semantic replies use the same publication
        // guard. A newer semantic revision is not a newer physical placement.
        private bool TryBuildAcceptedItemState(ItemEntry entry, out ItemStateMsg state, out bool pendingRelease)
        {
            var pending=FindPendingDynamic(entry);
            if(pending!=null && PendingReleaseSuperseded(pending))
            {
                CancelPendingDynamic(entry.Item); // actual membership/attachment changed
                pending=null;
            }
            pendingRelease=pending!=null;
            // The new authoritative baseline owns a retired placement witness.
            if(BlocksPendingBoatDropPublication(entry))
            {
                state=null;
                return false;
            }
            state=BuildState(entry,_clock.ServerTick);
            if(pendingRelease) RecordPublishedDrop(entry,state.Revision);
            return true;
        }

        private void RecordPublishedDrop(ItemEntry entry,uint revision)
        {
            foreach(var p in _pendingDynamic)
                if(ReferenceEquals(p.Entry,entry))
                    p.AcceptedRevision=Math.Max(p.AcceptedRevision,revision);
        }

        private void CheckAwaitingDropDetails(PendingDynamicRelease p, out bool pendingRestore, out bool awaitingDeferredSpawn)
        {
            int id=p.Entry.InstanceId;
            pendingRestore=_restoringItems.TryGetValue(id,out var restore) && restore.Revision>=p.AcceptedRevision;
            awaitingDeferredSpawn=_pendingDedicatedBootstrapSpawns.TryGet(id,out var deferred) &&
                deferred?.Record!=null && deferred.Record.ItemRevision>=p.AcceptedRevision;
        }

        private bool AwaitingAuthoritativeDropPlacement(PendingDynamicRelease p)
        {
            CheckAwaitingDropDetails(p, out bool pendingRestore, out bool awaitingDeferredSpawn);
            return pendingRestore || awaitingDeferredSpawn;
        }

        private static ulong CapturePreDropPlacementObservation(int id)
        {
            var ledger=CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            return ledger!=null && ledger.TryGet((uint)id,out var row) && !row.IsTombstone ? row.PlacementObservation : 0;
        }

        private static PendingDeckLedgerDisposition ReadPendingDropLedger(PendingDynamicRelease p)
        {
            uint id=(uint)p.Entry.InstanceId;
            var ledger=CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            ushort deck=p.Frame==CoordFrame.Boat ? p.Boat : (ushort)0;
            ClientItemLedgerEntry row=default;
            bool found=ledger!=null && ledger.TryGet(id,out row);
            bool scalar=found && p.HasScalarReceipt && p.ScalarReceipt.Revision==row.Revision &&
                p.ScalarReceipt.BoatIndex==row.BoatIndex && p.ScalarReceipt.ParentItemId==row.ParentItemId &&
                PendingDeckPlacementWitness.SamePlacementObservation(p.ScalarReceipt.PlacementObservation,row.PlacementObservation);
            bool priorHand=found && PendingDeckPlacementWitness.SamePlacementObservation(p.PreDropPlacementObservation,row.PlacementObservation);
            return PendingDeckPlacementWitness.ClassifyLedger(p.AcceptedRevision,row.Revision,deck,row.BoatIndex,
                row.ParentItemId,found,ledger?.BlocksAdminProjection(id,p.AcceptedRevision)==true,
                ledger?.IsTombstoned(id)==true,scalar,priorHand);
        }

        private static void ReadPendingDropLedgerDetails(
            PendingDynamicRelease p,
            out bool found,
            out bool floor,
            out ClientItemLedgerEntry row)
        {
            uint id = (uint)p.Entry.InstanceId;
            var ledger = CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            row = default;
            found = ledger != null && ledger.TryGet(id, out row);
            floor = ledger?.BlocksAdminProjection(id, p.AcceptedRevision) == true;
        }

        // The direct consumable receipt did not apply placement, even if its common
        // snapshot wrapper described a nominal shore/box row. It cannot authorize
        // a throw or old positional repair; only this exact scalar receipt is exempt
        // from the conflicting-placement wait.
        private void ObservePendingDropScalarOnly(ItemEntry entry,uint revision)
        {
            var ledger=CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if(ledger==null || !ledger.TryGet((uint)entry.InstanceId,out var row) ||
                row.IsTombstone || row.Revision!=revision) return;
            foreach(var p in _pendingDynamic)
            {
                if(!ReferenceEquals(p.Entry,entry) || revision<p.AcceptedRevision) continue;
                p.HasScalarReceipt=true;
                p.ScalarReceipt=row;
                p.Gate.RetireThrow();
                p.BlockPlacementReplay=true;
            }
        }

        // Called only at the actual authoritative placement application, after revision,
        // native custody, spatial and attachment guards all passed.
        private PendingDynamicRelease SupersedePendingDropPlacement(ItemEntry entry,uint revision,
            CoordFrame frame,ushort boat,Vector3 pos,Quaternion rot,
            bool loose=true,bool placementApplied=true,uint crateId=0)
        {
            if (entry == null || _pendingDynamic.Count == 0) return null;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || !ReferenceEquals(p.Entry, entry)) continue;
                bool sameIdentity = SamePendingReleaseItem(p);
                var ledger = CoopBehaviour.Instance?.Dedicated?.ItemLedger;
                uint id = (uint)entry.InstanceId;
                ClientItemLedgerEntry row = default;
                bool found = ledger != null && ledger.TryGet(id, out row);
                bool tombstone = _tombstones.Contains(entry.InstanceId) || ledger?.IsTombstoned(id) == true;
                bool floor = ledger?.BlocksAdminProjection(id, revision) == true;
                bool scalar = found && p.HasScalarReceipt && p.ScalarReceipt.Revision == row.Revision &&
                    p.ScalarReceipt.BoatIndex == row.BoatIndex && p.ScalarReceipt.ParentItemId == row.ParentItemId &&
                    PendingDeckPlacementWitness.SamePlacementObservation(p.ScalarReceipt.PlacementObservation, row.PlacementObservation);
                bool priorHand = found && PendingDeckPlacementWitness.SamePlacementObservation(p.PreDropPlacementObservation, row.PlacementObservation);
                ushort incomingBoat = frame == CoordFrame.Boat ? boat : (ushort)0;
                bool ledgerConflicts = PendingDeckDropDecision.LedgerConflictsWithIncoming(
                    found, tombstone, floor, priorHand, scalar,
                    row.Revision, row.BoatIndex, row.ParentItemId,
                    revision, incomingBoat, crateId);
                bool supportChanged = p.Frame != frame || (frame == CoordFrame.Boat && p.Boat != boat);
                bool poseChanged = (p.Pos - pos).sqrMagnitude > 1e-8f || Quaternion.Angle(p.Rot, rot) > 0.01f;
                if (sameIdentity && !tombstone && !floor && !ledgerConflicts && placementApplied && revision >= p.AcceptedRevision)
                    p.Gate.RetireThrow(); // even a matching current snapshot does not replay a throw

                bool isLeader = SessionGateway.IsBubbleLeader();
                var receipt = new PendingDropReceiptInput(
                    sameIdentityAndWorld: sameIdentity,
                    tombstoned: tombstone,
                    adminFloor: floor,
                    acceptedRevision: p.AcceptedRevision,
                    incomingRevision: revision,
                    placementApplied: placementApplied,
                    scalarOnly: false,
                    loosePlacement: loose,
                    originalRouteLost: p.Gate.OriginalRouteLost,
                    supportChanged: supportChanged,
                    poseChanged: poseChanged,
                    ledgerConflictsWithIncoming: ledgerConflicts,
                    isLeader: isLeader,
                    leaderSimulationReady: isLeader && DropProjectionReady(p.Item, frame, boat),
                    followerSupportReady: !isLeader && FollowerSupportReady(p.Item, frame, boat));

                var decision = PendingDeckDropDecision.DecidePlacementReceipt(in receipt);
                if (decision == PendingDropReceiptAction.Ignore) return null;
                p.Gate.RetireRoute();
                p.HasScalarReceipt = false;
                p.BlockPlacementReplay = true;
                if (decision == PendingDropReceiptAction.CancelWithoutPhysics)
                {
                    p.PendingCancel = true;
                    return p;
                }
                p.PendingCancel = false;
                p.PlacementSuperseded = true;
                p.Frame = frame;
                p.Boat = boat;
                p.Pos = pos;
                p.Rot = rot;
                p.AcceptedRevision = revision;
                p.AppliedPlacementObservation = found && !tombstone ? row.PlacementObservation : 0;
                // Do not write the retired pose; the authoritative projection writes the new pose.
                return p;
            }
            return null;
        }

        private void CompleteSupersedingDropPlacement(PendingDynamicRelease p,bool loose)
        {
            if(p==null) return;
            bool sameIdentity = SamePendingReleaseItem(p);
            var ledger = CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            uint id = p.Entry != null ? (uint)p.Entry.InstanceId : 0u;
            bool tombstone = id == 0u || _tombstones.Contains((int)id) || ledger?.IsTombstoned(id) == true;
            if(p.PendingCancel || !sameIdentity || tombstone || !loose || PendingReleaseSuperseded(p))
            {
                CancelPendingDynamic(p.Item);
                return;
            }
            bool floor = ledger?.BlocksAdminProjection(id, p.AcceptedRevision) == true;
            if (floor || AwaitingAuthoritativeDropPlacement(p))
                return;
            if (!SessionGateway.IsBubbleLeader())
            {
                // Follower branch: NEVER release physics to vanilla via RestoreAcceptedFreeProjection.
                // Clear the old pending drop only after the valid pose is in playback and support is ready;
                // otherwise defer interaction until support becomes available.
                if (FollowerSupportReady(p.Item, p.Frame, p.Boat) && !IsPendingDropHidden(p))
                {
                    RestoreFollowerPendingDropPosture(p.Item);
                    CancelPendingDynamic(p.Item);
                }
                else
                {
                    p.DeferFollowerInteraction = true;
                    SetRootCollider(p.Item, false);
                    SetPuppet(p.Item, true);
                    MoveProxyToItem(p.Item, kinematic: true, Vector3.zero);
                }
                return;
            }
            // Leader branch: if local simulation/geometry is temporarily unavailable, the retained
            // marker only reconciles this new placement later, never retries the old accepted Drop.
            p.DeferFollowerInteraction = false;
            if(!DropProjectionReady(p.Item,p.Frame,p.Boat)) return;
            RestoreAcceptedFreeProjection(p.Item);
            InvalidateLooseCache();
            CancelPendingDynamic(p.Item);
        }

        private void ApplyPendingDropPlacementFromState(ItemEntry entry, ItemStateMsg msg, bool poseApplied, bool loose)
        {
            if (_pendingDynamic.Count == 0 || entry == null || msg == null) return;
            bool placementApplied = !loose || poseApplied;
            var retired = SupersedePendingDropPlacement(
                entry, msg.Revision, msg.Frame, msg.BoatIndex, msg.Pos, msg.Rot,
                loose: loose, placementApplied: placementApplied, crateId: (uint)Math.Max(0, msg.CrateId));
            CompleteSupersedingDropPlacement(retired, loose);
        }

        private void OnPendingDynamicDemoted(ushort? onlyBoat = null)
        {
            if (_pendingDynamic.Count == 0) return;
            var ledger = CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            for (int i = _pendingDynamic.Count - 1; i >= 0; i--)
            {
                var p = _pendingDynamic[i];
                if (p == null || p.Item == null || p.Entry == null)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                if (onlyBoat.HasValue && (p.Frame != CoordFrame.Boat || p.Boat != onlyBoat.Value))
                    continue;
                p.Gate.RetireRoute();
                uint id = (uint)p.Entry.InstanceId;
                bool sameIdentity = SamePendingReleaseItem(p);
                bool tombstone = _tombstones.Contains(p.Entry.InstanceId) || ledger?.IsTombstoned(id) == true;
                bool superseded = sameIdentity && PendingReleaseSuperseded(p);
                bool hidden = !sameIdentity || IsPendingDropHidden(p);
                bool awaiting = sameIdentity && AwaitingAuthoritativeDropPlacement(p);
                bool floor = ledger?.BlocksAdminProjection(id, p.AcceptedRevision) == true;

                var action = PendingDeckDropDecision.DecideDemotion(new PendingDropDemotionInput(
                    sameIdentityAndWorld: sameIdentity,
                    tombstoned: tombstone,
                    superseded: superseded,
                    hidden: hidden,
                    awaitingAuthoritativePlacement: awaiting,
                    adminFloor: floor));

                if (action == PendingDropDemotionAction.Cancel)
                {
                    _pendingDynamic.RemoveAt(i);
                    continue;
                }
                if (action == PendingDropDemotionAction.RestoreFollowerInteractive)
                {
                    RestoreFollowerPendingDropPosture(p.Item);
                }
                else
                {
                    SetPuppet(p.Item, true);
                }
            }
        }

        private static void RestoreFollowerPendingDropPosture(ShipItem item)
        {
            if (item == null) return;
            // Restore follower clickability while staying a kinematic puppet; never release to vanilla physics.
            RestoreInteractableLayer(item);
            SetRootCollider(item, true);
            SetPuppet(item, true);
            MoveProxyToItem(item, kinematic: true, Vector3.zero);
        }

        private PendingDropRouteKey CurrentPendingDropRouteKey()
        {
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var auth = coop?.Authority;
            return new PendingDropRouteKey(
                world: session?.WorldEpoch ?? 0UL,
                bubble: auth?.ActiveBubbleId ?? 0u,
                epoch: auth?.ActiveBubbleEpoch ?? 0u,
                leader: auth?.LeaderNetId ?? 0u,
                isLeader: SessionGateway.IsBubbleLeader());
        }

        private void TryRequestPendingDropBaseline(PendingDynamicRelease p, PendingDeckWaitReason reason)
        {
            if (reason == PendingDeckWaitReason.PendingRestore) _nextRestoreCheck = 0f;
            else if (reason == PendingDeckWaitReason.AwaitingDeferredSpawn) _nextBootstrapSpawnCheck = 0f;

            bool canSend = SessionGateway.IsBubbleMember() && _baselineReady &&
                GameState.playing && !GameState.currentlyLoading;
            if (_pendingDropBaselineGate.TryRequest(CurrentPendingDropRouteKey(), Time.unscaledTime, canSend))
                SendReadyPing();
        }

        private void LogProlongedPendingDropWait(PendingDynamicRelease p, PendingDeckWaitReason reason, bool isLeader)
        {
            float now = Time.unscaledTime;
            if (!PendingDeckDropDecision.ShouldLogProlongedWait(now, p.CreatedAt, p.NextWaitLogAt, reason, p.LastWaitReason))
                return;
            p.LastWaitReason = reason;
            p.NextWaitLogAt = now + PendingDeckDropDecision.ProlongedWaitLogIntervalSeconds;
            Plugin.Logger?.LogWarning(
                "[ItemSync] Pending drop wait #" + (p.Entry?.InstanceId ?? 0) +
                " role=" + (isLeader ? "Leader" : "Follower") +
                " reason=" + reason +
                " frame=" + p.Frame + " boat=" + p.Boat +
                " rev=" + p.AcceptedRevision +
                " retired=" + p.Gate.OriginalRouteLost +
                " superseded=" + p.PlacementSuperseded +
                " elapsed=" + (now - p.CreatedAt).ToString("F1") + "s");
        }

        private void RestoreAcceptedFreeProjection(ShipItem item)
        {
            // Current item pose may come from a newer authoritative snapshot. Restore
            // interaction and native physics only; never overwrite it with an old throw.
            SetRemoteInventoryVisual(item,hidden:false);
            RestoreInteractableLayer(item);
            SetRootCollider(item,true);
            SetPuppet(item,false,releaseToVanilla:true);
            RefreshNativeDeckRange(item,item.itemRigidbodyC);
        }

        private void CancelDeferredDeckVelocity(ushort boat)
        {
            for(int i=_pendingDynamic.Count-1;i>=0;i--)
                if(_pendingDynamic[i].Frame==CoordFrame.Boat && _pendingDynamic[i].Boat==boat)
                    _pendingDynamic[i].Gate.RetireRoute();
        }

        private void RetryAcceptedDropProjection(PendingDynamicRelease p)
        {
            if (p.Frame!=CoordFrame.Boat || !CanEnterPendingDynamic(p.Item) || p.Gate.OriginalRouteLost ||
                DeckAuthorityHeld(p.Item) || !GameState.playing || GameState.currentlyLoading || GameState.recovering) return;
            var bubbles=CoopBehaviour.Instance?.Dedicated?.Bubbles;
            if (bubbles==null || !bubbles.TryGetKnownVesselState(p.Boat,out var known) || known==null ||
                known.VesselId!=p.Scope.Vessel || known.Generation!=p.Scope.Generation) return;
            var hull=BoatLocator.FindByIndex(p.Boat);
            if (hull==null || !hull.gameObject.activeInHierarchy) return;
            var item=p.Item;
            // Same accepted transition, same lease and hull, hasn't been superseded.
            // Reconstruct from the boat-local wire pose (not a stale world-space position).
            item.transform.SetPositionAndRotation(hull.TransformPoint(p.Pos),hull.rotation*p.Rot);
            EnsureBoatParentState(item,p.Boat);
            MoveProxyToItem(item,kinematic:true,Vector3.zero);
        }

        private AcceptedRequestRouteKey CurrentAcceptedRequestRouteKey()
        {
            if (!SessionGateway.IsBubbleLeader()) return default;
            var coop = CoopBehaviour.Instance;
            var session = coop?.Dedicated;
            var auth = coop?.Authority;
            if (session == null || auth == null) return default;
            return new AcceptedRequestRouteKey(
                world: session.WorldEpoch,
                bubble: auth.ActiveBubbleId,
                epoch: auth.ActiveBubbleEpoch,
                leader: auth.LeaderNetId);
        }

        private bool HasBlockingPendingBoatDrop(ItemEntry entry, out bool hasPending)
        {
            var pending = FindPendingDynamic(entry);
            if (pending != null && PendingReleaseSuperseded(pending))
            {
                CancelPendingDynamic(entry.Item);
                pending = null;
            }
            hasPending = pending != null;
            return BlocksPendingBoatDropPublication(entry);
        }

        private AcceptedRequestPrepAction EvaluateAcceptedRequestPreparation(
            ItemEntry e,
            ItemRequestMsg msg,
            uint actor,
            bool ignoreExistingDeferredOrder,
            out AcceptedRequestRouteKey route,
            out bool hasValidBoatDropScope,
            out DeckDropScope validatedDropScope,
            out bool blocksPublication)
        {
            route = default;
            hasValidBoatDropScope = false;
            validatedDropScope = default;
            blocksPublication = false;

            bool requiresReply = AcceptedRequestAckPolicy.RequiresReply(msg.Action);
            if (!requiresReply)
                return AcceptedRequestPrepAction.ExecuteNow;

            route = CurrentAcceptedRequestRouteKey();
            blocksPublication = HasBlockingPendingBoatDrop(e, out bool hasPending);
            bool preservePending = PendingDeckPlacementWitness.PreservePendingRelease(msg.Action, hasPending);
            bool attachedDrop = msg.Action == ItemAction.Drop && msg.Attached;
            bool delayedContainerDrop = msg.Action == ItemAction.Drop && msg.CargoIndex == -2;
            bool looseBoatDrop = msg.Action == ItemAction.Drop && msg.Frame == CoordFrame.Boat && !attachedDrop &&
                !msg.Nailed && !e.Item.nailed && !InCrate(e.Item) && CargoPortOf(e.Item) < 0 &&
                !ItemComponents.InStove(e.Item) && !IsHanging(e.Item) && !HooksHangMoreCompat.IsAttached(e.Item) &&
                !HangingHammocksCompat.IsHung(e.Item);
            bool needsBoatDropScope = msg.Action == ItemAction.Drop && msg.Frame == CoordFrame.Boat &&
                !attachedDrop && (looseBoatDrop || delayedContainerDrop);

            bool boatDropObstacleTransient = false;
            if (needsBoatDropScope)
            {
                hasValidBoatDropScope = TryCaptureDropRoute(e.Item, CoordFrame.Boat, msg.BoatIndex, out _, out validatedDropScope);
                boatDropObstacleTransient = !hasValidBoatDropScope &&
                    msg.BoatIndex != 0 && msg.BoatIndex != BoatLocator.NoBoat &&
                    SessionGateway.SimulatesBoat(msg.BoatIndex);
            }

            var input = new AcceptedRequestPrepInput(
                requiresReply: true,
                hasValidLeaderRoute: route.IsValid,
                hasExistingDeferredOrder: !ignoreExistingDeferredOrder && _deferredAcceptedRequests.HasPendingFor(actor, e.InstanceId),
                preservePendingRelease: preservePending,
                blocksPendingPublication: blocksPublication,
                needsBoatDropScope: needsBoatDropScope,
                hasValidBoatDropScope: hasValidBoatDropScope,
                boatDropObstacleTransient: boatDropObstacleTransient,
                canBuildConfirmedState: route.IsValid && !blocksPublication);
            return AcceptedRequestAckPolicy.DecidePreparation(in input);
        }

        private bool PrepareAcceptedItemRequest(
            ItemEntry e,
            ItemRequestMsg msg,
            LiteNetLib.NetPeer fromPeer,
            uint actor,
            bool replayOrdered,
            bool drainingDeferred,
            out bool hasValidBoatDropScope,
            out DeckDropScope validatedDropScope)
        {
            var action = EvaluateAcceptedRequestPreparation(
                e, msg, actor, ignoreExistingDeferredOrder: drainingDeferred,
                out var route, out hasValidBoatDropScope, out validatedDropScope, out bool blocksPublication);

            if (action == AcceptedRequestPrepAction.ExecuteNow)
                return true;

            if (action == AcceptedRequestPrepAction.DeferBeforeApply)
            {
                var result = _deferredAcceptedRequests.TryEnqueueBeforeApply(
                    actor, e.InstanceId, e.PrefabIndex, msg, replayOrdered, route, e, e.Item, fromPeer, Time.unscaledTime);
                if (result == DeferredAcceptedEnqueueResult.Overflow && !blocksPublication)
                    SendCorrelatedRefusalState(e, actor, msg.RequestId);
                return false;
            }

            if (action == AcceptedRequestPrepAction.RefuseConfirmedState)
            {
                SendCorrelatedRefusalState(e, actor, msg.RequestId);
                return false;
            }

            return false;
        }

        private bool SendCorrelatedRefusalState(ItemEntry entry, uint actor, uint requestId)
        {
            if (entry == null || entry.Item == null || actor == 0 || requestId == 0 || !IsCurrentItemEntry(entry))
                return false;
            if (BlocksPendingBoatDropPublication(entry))
                return false;
            uint prevRequester = entry.AckRequester;
            uint prevRequest = entry.AckRequest;
            var state = BuildState(entry, _clock.ServerTick);
            entry.AckRequester = prevRequester;
            entry.AckRequest = prevRequest;
            if (ReferenceEquals(entry.LastSemantic, state))
                state = AcceptedRequestAckPolicy.CloneStateForRefusal(state);
            state.Requester = actor;
            state.RequestId = requestId;
            ZeroInactiveStateVelocity(entry, state);
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            return true;
        }

        private static void StageAcceptedAckCorrelation(
            ItemEntry entry,
            uint actor,
            uint requestId,
            bool allowCorrelation,
            out AcceptedRequestAckSnapshot snapshot,
            bool? previousWasActiveOverride = null)
        {
            AcceptedRequestAckPolicy.StageCorrelation(
                ref entry.AckRequester,
                ref entry.AckRequest,
                previousWasActiveOverride ?? entry.WasActive,
                actor,
                requestId,
                allowCorrelation,
                out snapshot);
        }

        private static void RestoreAcceptedAckCorrelation(ItemEntry entry, in AcceptedRequestAckSnapshot snapshot)
        {
            AcceptedRequestAckPolicy.RestoreCorrelation(
                ref entry.AckRequester,
                ref entry.AckRequest,
                ref entry.WasActive,
                in snapshot);
        }

        private static void ApplyAcceptedReplyCorrelation(ItemStateMsg state, in AcceptedRequestAckSnapshot snapshot)
            => AcceptedRequestAckPolicy.ApplyReplyCorrelation(state, in snapshot);

        private DeferredReplyStamp CaptureDeferredReplyStamp(ItemEntry entry)
        {
            ReadInventoryAndCargo(entry.Item, out int slot, out int cargo);
            return new DeferredReplyStamp(entry.Revision, entry.AckRequester, entry.AckRequest, entry.HolderNetId,
                CapturePreDropPlacementObservation(entry.InstanceId), ItemSupportBoat(entry.Item), CrateIdOf(entry), cargo,
                slot >= 0 ? slot : entry.InventorySlot, IsProxyAttached(entry.Item), entry.Item.nailed);
        }
        private void EnqueueDeferredAppliedReply(
            ItemEntry entry,
            ItemRequestMsg msg,
            uint actor,
            bool attachedDrop,
            bool memberReleased,
            bool atHead)
        {
            if (entry == null || entry.Item == null || msg == null || actor == 0 || msg.RequestId == 0)
                return;
            var route = CurrentAcceptedRequestRouteKey();
            if (!route.IsValid) return;
            _deferredAcceptedRequests.TryEnqueueAppliedReply(
                actor,
                entry.InstanceId,
                entry.PrefabIndex,
                msg.RequestId,
                msg.Action,
                route,
                entry,
                entry.Item,
                msg.Tick,
                msg.Frame,
                msg.BoatIndex,
                msg.Vel,
                attachedDrop,
                memberReleased,
                Time.unscaledTime,
                atHead, CaptureDeferredReplyStamp(entry));
        }

        private static Vector3 ConvertDropWireVelocity(ItemStateMsg state, CoordFrame srcFrame, ushort srcBoatIndex, Vector3 srcVel)
        {
            Vector3 dropVel = srcVel;
            if (srcFrame == CoordFrame.Boat && state.Frame == CoordFrame.World)
            {
                Transform srcBoat = BoatLocator.FindByIndex(srcBoatIndex);
                if (srcBoat != null) dropVel = srcBoat.TransformDirection(dropVel);
            }
            else if (srcFrame == CoordFrame.World && state.Frame == CoordFrame.Boat)
            {
                Transform dstBoat = BoatLocator.FindByIndex(state.BoatIndex);
                if (dstBoat != null) dropVel = dstBoat.InverseTransformDirection(dropVel);
            }
            else if (srcFrame == CoordFrame.Boat && state.Frame == CoordFrame.Boat && srcBoatIndex != state.BoatIndex)
            {
                Transform srcBoat = BoatLocator.FindByIndex(srcBoatIndex);
                Transform dstBoat = BoatLocator.FindByIndex(state.BoatIndex);
                if (srcBoat != null && dstBoat != null)
                    dropVel = dstBoat.InverseTransformDirection(srcBoat.TransformDirection(dropVel));
            }
            return dropVel;
        }

        private bool TryDispatchDeferredAppliedReply(
            DeferredAcceptedRequest<ItemEntry, ShipItem, LiteNetLib.NetPeer> deferred,
            ItemEntry entry)
        {
            // The action already ran. A late reply describes the *current* authoritative state,
            // not the old throw or an earlier holder's pose. In particular it must not replace
            // the correlation used by a newer cargo-release witness or ambient snapshots.
            // Correlation also identifies the requester to ordinary server cargo accounting.
            // When a later placement supersedes this action, never attach the old requester to it.
            // The member's normal pending timeout requests a fresh current baseline instead.
            if (!deferred.ReplyStamp.Equals(CaptureDeferredReplyStamp(entry)) ||
                !AcceptedRequestAckPolicy.ShouldAdvanceCorrelation(entry.AckRequester, entry.AckRequest, deferred.Actor, deferred.RequestId))
                return true;
            if (DeckAuthorityHeld(entry)) return false;
            StageAcceptedAckCorrelation(entry, deferred.Actor, deferred.RequestId, allowCorrelation: true, out var ack);
            if (!TryBuildAcceptedItemState(entry, out var state, out _))
            {
                RestoreAcceptedAckCorrelation(entry, in ack);
                return false;
            }
            ApplyAcceptedReplyCorrelation(state, in ack);
            RecordHostSentPose(entry, state, clearDeferredFar: true);
            CommitDeferredCargoReleaseWitness(entry, deferred, state);
            SessionGateway.Send(state, LiteNetLib.DeliveryMethod.ReliableOrdered);
            return true;
        }

        private static void CommitDeferredCargoReleaseWitness(ItemEntry entry,
            DeferredAcceptedRequest<ItemEntry, ShipItem, LiteNetLib.NetPeer> deferred, ItemStateMsg state)
        {
            // Restore evidence only for the exact unsuperseded member drop. Its original 5s
            // release window keeps running while the reply waits; never restart the clock.
            if (deferred.Action != ItemAction.Drop || !deferred.MemberReleased || state.HolderNetId != 0 ||
                state.CrateId != 0 || state.CargoPort >= 0 || state.InventorySlot >= 0 || state.Attached || state.Nailed)
                return;
            float remaining = deferred.Deadline + (5f - AcceptedRequestAckPolicy.DeferredLifetimeSeconds) - Time.unscaledTime;
            if (remaining <= 0f) return;
            entry.ReleasedCargoRevision = state.Revision;
            entry.ReleasedCargoUntil = Time.realtimeSinceStartup + remaining;
        }
        private bool DeferredAcceptedActorCurrent(uint actor)
        {
            if (actor == 0 || !SessionGateway.IsBubbleLeader()) return false;
            if (actor == SessionGateway.LocalNetId()) return true;
            if (!SessionGateway.IsDedicatedPlaying) return true;
            var bubbles = CoopBehaviour.Instance?.Dedicated?.Bubbles;
            return bubbles != null && bubbles.HasMember(actor);
        }

        private void DrainDeferredAcceptedRequests()
        {
            if (_deferredAcceptedRequests.Count == 0) return;
            var currentRoute = CurrentAcceptedRequestRouteKey();
            if (!currentRoute.IsValid)
            {
                _deferredAcceptedRequests.Clear();
                return;
            }
            _deferredAcceptedRequests.RemoveMismatchedRoutes(currentRoute);
            if (_deferredAcceptedRequests.Count == 0) return;

            float now = Time.unscaledTime;
            _deferredAcceptedBlockedScratch.Clear();
            int guard = _deferredAcceptedRequests.Count * 2 + 8;
            while (guard-- > 0 && _deferredAcceptedRequests.TryDequeueHeadForDrain(_deferredAcceptedBlockedScratch, out var head))
            {
                var key = new AcceptedRequestActorItemKey(head.Actor, head.InstanceId);
                ItemEntry live = null;
                bool liveValid = head.Route.Equals(currentRoute) &&
                    _byInstanceId.TryGetValue(head.InstanceId, out live) &&
                    ReferenceEquals(live, head.Entry) &&
                    ReferenceEquals(live.Item, head.Item) &&
                    IsCurrentItemEntry(live) &&
                    !_tombstones.Contains(head.InstanceId) &&
                    DeferredAcceptedActorCurrent(head.Actor);
                if (!liveValid)
                    continue;

                if (now >= head.Deadline)
                {
                    if (head.Kind == DeferredAcceptedRequestKind.AppliedReply)
                        TryDispatchDeferredAppliedReply(head, live);
                    else if (!HasBlockingPendingBoatDrop(live, out _))
                        SendCorrelatedRefusalState(live, head.Actor, head.RequestId);
                    continue;
                }

                if (head.Kind == DeferredAcceptedRequestKind.AppliedReply)
                {
                    if (!TryDispatchDeferredAppliedReply(head, live))
                    {
                        _deferredAcceptedRequests.RequeueAtHead(head);
                        _deferredAcceptedBlockedScratch.Add(key);
                    }
                    continue;
                }

                // Deferred BeforeApply request: re-check deck handover and custody before preparation.
                if (DeckAuthorityHeld(live) || DeckAuthorityHeld(head.Message.BoatIndex))
                {
                    _deferredAcceptedRequests.RequeueAtHead(head);
                    _deferredAcceptedBlockedScratch.Add(key);
                    continue;
                }

                bool physicalConsume = SessionGateway.IsDedicatedPlaying && head.Message.IsPhysicalConsumption;
                if (live.ParkedRemoteHand || (live.HolderNetId != 0 && live.HolderNetId != head.Actor) || LocalHand(live.Item) ||
                    (physicalConsume && !MayUseUp(live, head.Actor)) ||
                    (live.InventorySlot >= 0 && head.Message.Action != ItemAction.Inventory) ||
                    (head.Message.Action == ItemAction.Inventory && (head.Message.InventorySlot < -1 ||
                        head.Message.InventorySlot >= 5 || (head.Message.InventorySlot >= 0 && live.HolderNetId != head.Actor))))
                {
                    if (!HasBlockingPendingBoatDrop(live, out _))
                        SendCorrelatedRefusalState(live, head.Actor, head.RequestId);
                    continue;
                }

                var prep = EvaluateAcceptedRequestPreparation(
                    live, head.Message, head.Actor, ignoreExistingDeferredOrder: true,
                    out _, out _, out _, out _);
                if (prep == AcceptedRequestPrepAction.DeferBeforeApply)
                {
                    _deferredAcceptedRequests.RequeueAtHead(head);
                    _deferredAcceptedBlockedScratch.Add(key);
                    continue;
                }
                if (prep == AcceptedRequestPrepAction.DropWithoutReply)
                    continue;
                if (prep == AcceptedRequestPrepAction.RefuseConfirmedState)
                {
                    SendCorrelatedRefusalState(live, head.Actor, head.RequestId);
                    continue;
                }

                ApplyAcceptedItemRequest(head.Message, head.Peer, head.Actor,
                    replayOrdered: head.ReplayOrdered, exactEntry: live, drainingDeferred: true);
                // If execution fell back to an AppliedReply at head, stop draining this (actor, item) for this tick.
                if (_deferredAcceptedRequests.HasPendingFor(head.Actor, head.InstanceId))
                    _deferredAcceptedBlockedScratch.Add(key);
            }
            _deferredAcceptedBlockedScratch.Clear();
        }
    }
}
