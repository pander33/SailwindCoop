using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Client state machine for Freeze -> Snapshot -> Commit vessel handovers between
    /// old and new BubbleLeaders, waiting for BoatLocalItems.SafeToEnableBoatPhysics().
    /// </summary>
    public sealed class VesselHandoverClient
    {
        private const float MaxItemsWaitSec = 3.0f;

        private sealed class PendingTakeover
        {
            public VesselHandoverSnapshotMsg Snapshot;
            public Action<INetMessage, DeliveryMethod> Send;
            public uint BubbleId;
            public float WaitElapsed;
        }

        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        private readonly BubbleClientController _bubbles;
        private readonly List<PendingTakeover> _pendingTakeovers = new List<PendingTakeover>();

        public VesselHandoverClient(CoopSessionContext authority, BoatSync boats, BubbleClientController bubbles = null)
        {
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
            _boats = boats;
            _bubbles = bubbles;
        }

        public void OnFreeze(VesselHandoverFreezeMsg freeze, long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (freeze == null || sendReliable == null || freeze.BoatIndices == null) return;

            for (int i = 0; i < freeze.BoatIndices.Length; i++)
            {
                ushort boatIndex = freeze.BoatIndices[i];
                Transform boat = _boats != null ? _boats.GetBoatByIndex(boatIndex) : BoatLocator.FindByIndex(boatIndex);
                if (boat == null) continue;

                Vector3 realPos = CoordSpace.LocalToReal(boat.position);
                Quaternion rot = boat.rotation;
                Vector3 linVel = Vector3.zero;
                Vector3 angVel = Vector3.zero;

                _boats?.FreezeForHandover(boatIndex, out realPos, out rot, out linVel, out angVel);

                BubbleClientController.CaptureBoatSubsystems(
                    boat,
                    out float[] ropes,
                    out float rudderInput,
                    out bool wheelLocked,
                    out AnchorSnapshotDto anchor,
                    out BoatDamageDto damage);

                var snapshot = new VesselHandoverSnapshotMsg
                {
                    HandoverId = freeze.HandoverId,
                    NewEpoch = freeze.NewEpoch,
                    BoatIndex = boatIndex,
                    Generation = BoatGenerationBook.Session.Get(boatIndex),
                    Tick = serverTick,
                    RealPos = realPos,
                    Rot = rot,
                    LinearVel = linVel,
                    AngularVel = angVel,
                    RopeLengths = ropes,
                    RudderInput = rudderInput,
                    WheelLocked = wheelLocked,
                    Anchor = anchor,
                    Moorings = BubbleClientController.CaptureBoatMoorings(boatIndex, boat),
                    Damage = damage,
                    LiveItems = Array.Empty<DeckItemPoseDto>(),
                };

                sendReliable(snapshot, DeliveryMethod.ReliableOrdered);
                Plugin.Logger?.LogInfo("[Handover] Froze boat #" + boatIndex +
                    " HandoverId=" + freeze.HandoverId + " NewEpoch=" + freeze.NewEpoch);
            }
        }

        public void OnSnapshot(VesselHandoverSnapshotMsg snapshot, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (snapshot == null || sendReliable == null) return;
            if (!_authority.CanApplyVesselHandover(snapshot.BoatIndex, snapshot.NewEpoch))
                return;

            _pendingTakeovers.RemoveAll(item => item.Snapshot.BoatIndex == snapshot.BoatIndex);
            _pendingTakeovers.Add(new PendingTakeover
            {
                Snapshot = snapshot,
                Send = sendReliable,
                BubbleId = _authority.ActiveBubbleId,
                WaitElapsed = 0f,
            });
        }

        public void Tick(float dt, long serverTick)
        {
            if (_pendingTakeovers.Count == 0) return;

            for (int i = _pendingTakeovers.Count - 1; i >= 0; i--)
            {
                PendingTakeover item = _pendingTakeovers[i];
                if (item.BubbleId != _authority.ActiveBubbleId ||
                    !_authority.CanApplyVesselHandover(item.Snapshot.BoatIndex, item.Snapshot.NewEpoch))
                {
                    _pendingTakeovers.RemoveAt(i);
                    continue;
                }
                if (!GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready)
                    continue;
                item.WaitElapsed += dt;

                Transform boat = _boats != null
                    ? _boats.GetBoatByIndex(item.Snapshot.BoatIndex)
                    : BoatLocator.FindByIndex(item.Snapshot.BoatIndex);

                if (boat == null)
                {
                    if (item.WaitElapsed >= MaxItemsWaitSec)
                        _pendingTakeovers.RemoveAt(i);
                    continue;
                }

                BoatLocalItems localItems = boat.GetComponent<BoatLocalItems>();
                if (localItems == null) localItems = boat.GetComponentInParent<BoatLocalItems>();
                if (localItems != null && !localItems.SafeToEnableBoatPhysics())
                {
                    BoatHorizon horizon = boat.GetComponentInChildren<BoatHorizon>(true);
                    if (horizon == null) horizon = boat.GetComponentInParent<BoatHorizon>();
                    if (horizon != null) NpcBoatPatches.ClearCooldown(horizon);
                }
                bool ready = localItems == null || localItems.SafeToEnableBoatPhysics() || item.WaitElapsed >= MaxItemsWaitSec;
                if (!ready) continue;

                ApplyTakeover(item.Snapshot, boat, serverTick, item.Send);
                _pendingTakeovers.RemoveAt(i);
            }
        }

        public void OnCommit(VesselHandoverCommitMsg commit)
        {
            if (commit == null) return;
            Plugin.Logger?.LogInfo("[Handover] Committed boat #" + commit.BoatIndex +
                " HandoverId=" + commit.HandoverId + " Epoch=" + commit.NewEpoch);
        }

        private void ApplyTakeover(
            VesselHandoverSnapshotMsg snap,
            Transform boat,
            long serverTick,
            Action<INetMessage, DeliveryMethod> sendReliable)
        {
            _bubbles?.NotifyHandoverPromoted(snap.BoatIndex);
            _boats?.PromoteToDynamicLeader(snap.BoatIndex, snap.RealPos, snap.Rot, snap.LinearVel, snap.AngularVel);
            BubbleClientController.ApplyBoatSubsystems(boat, snap.RopeLengths, snap.RudderInput, snap.WheelLocked, snap.Anchor, snap.Damage);
            AnchorSync.Instance?.InvalidateHull(snap.BoatIndex);
            BoatDamageSync.Instance?.InvalidateHull(snap.BoatIndex);
            ControlsSync.Instance?.InvalidateHull(snap.BoatIndex);
            MooringSync.Instance?.InvalidateHull(snap.BoatIndex);
            MooringSync.Instance?.ApplyHandoverMoorings(snap.BoatIndex, snap.Moorings);
            if ((snap.Moorings == null || snap.Moorings.Length == 0) &&
                snap.Anchor?.Set != true && snap.LinearVel.sqrMagnitude <= 1f &&
                _bubbles != null && _bubbles.TryGetKnownVesselState(snap.BoatIndex, out VesselManifestDto manifest) &&
                manifest.NeedsInitialDockMooring)
            {
                MooringSync.Instance?.ApplyInitialStarterDockMooring(snap.BoatIndex, boat, manifest.RealPos);
            }

            sendReliable(new VesselHandoverCommitMsg
            {
                HandoverId = snap.HandoverId,
                NewEpoch = snap.NewEpoch,
                BoatIndex = snap.BoatIndex,
                EngagedAtTick = serverTick,
            }, DeliveryMethod.ReliableOrdered);

            Plugin.Logger?.LogInfo("[Handover] Promoted local dynamic leader for boat #" + snap.BoatIndex +
                " HandoverId=" + snap.HandoverId + " Epoch=" + snap.NewEpoch);
        }

        public bool IsHandoverAwaitingSnapshot(ushort boatIndex)
        {
            if (_bubbles != null && _bubbles.IsHandoverAwaitingSnapshot(boatIndex))
                return true;
            for (int i = 0; i < _pendingTakeovers.Count; i++)
            {
                if (_pendingTakeovers[i].Snapshot != null && _pendingTakeovers[i].Snapshot.BoatIndex == boatIndex)
                    return true;
            }
            return false;
        }

        public void Clear()
        {
            _pendingTakeovers.Clear();
        }
    }
}
