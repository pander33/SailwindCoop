using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MooringSync
    {
        internal static bool TargetsVessel(MooringLinkDto link, ushort target)
            => link != null && link.IsVesselTarget && link.TargetBoatIndex == target;

        internal static MooringLinkDto[] WithoutVesselTarget(MooringLinkDto[] links, ushort target)
            => links != null && Array.Exists(links, link => TargetsVessel(link, target))
                ? Array.FindAll(links, link => !TargetsVessel(link, target))
                : links;

        private void ForgetIncomingMoorings(ushort target)
        {
            // Recoveries outlive their fleet contexts, including boats outside the bubble.
            foreach (var pair in _recoveries)
            {
                if (pair.Key == target || pair.Value.Count == 0) continue;
                var ledger = pair.Value;
                foreach (ushort index in new List<ushort>(ledger.Keys))
                    if (ledger.TryGetValue(index, out var link) && TargetsVessel(link, target))
                        ledger.Remove(index);
            }
        }

        internal static void ReleaseIncomingMoorings(ushort target, Transform retiring)
        {
            Instance?.ForgetIncomingMoorings(target);
            var dedicated = Runtime.CoopBehaviour.Instance?.Dedicated;
            dedicated?.Handovers?.ForgetIncomingMoorings(target);
            if (dedicated?.Bubbles != null)
                foreach (var manifest in dedicated.Bubbles.KnownVesselStates)
                    if (manifest != null && manifest.BoatIndex != target)
                        manifest.Moorings = WithoutVesselTarget(manifest.Moorings, target);

            if (retiring == null) return;

            // Live requests and replica states use the scene path, not the
            // vessel ID. A cleat keeps that path when its hull teleports.
            if (Instance?._fleet != null)
            {
                string path = DockPath(retiring);
                foreach (var context in Instance._fleet.Existing)
                {
                    if (context._boatId == target) continue;
                    context.ForgetDeferredDocks(path);
                    context.CancelThrowsTo(path, retiring);
                }
            }

            // Moored ropes are reparented to shiftingWorld. Follow the actual spring and
            // button from the source boat's rope array, including distance-disabled hulls.
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                foreach (Transform boat in BoatLocator.FindAllBoats())
                {
                    if (boat == null || BoatLocator.IndexOf(boat) == target) continue;
                    // The ropes belong to the body. GetComponentInParent skips it while distance-disabled.
                    ReleaseRopesTo(MooringNodes(BoatSync.ResolveSaveableBody(boat)), retiring);
                }
            }
            foreach (var pair in new List<KeyValuePair<SpringJoint, GPButtonDockMooring>>(_dockBySpring))
                if (pair.Key == null || pair.Value == null || pair.Key.transform.IsChildOf(retiring) ||
                    pair.Value.transform.IsChildOf(retiring))
                    _dockBySpring.Remove(pair.Key);
        }

        private static bool IsDockOnHull(string dockId, string hullPath) =>
            !string.IsNullOrEmpty(dockId) && dockId.StartsWith(hullPath, StringComparison.Ordinal) &&
            (dockId.Length == hullPath.Length || dockId[hullPath.Length] == '/');

        private void ForgetDeferredDocks(string hullPath)
        {
            foreach (var pair in _clientStates)
                if (pair.Value.DiscardIf(msg => msg.Kind == MooringKind.Moor && IsDockOnHull(msg.DockId, hullPath)))
                    _missingApplyDock.Remove(pair.Key);

            if (_dockRequests.Count == 0) return;
            foreach (var index in new List<ushort>(_dockRequests.Keys))
            {
                var deferred = _dockRequests[index];
                if (!IsDockOnHull(deferred.Request.DockId, hullPath)) continue;
                _dockRequests.Remove(index);
                _missingApplyDock.Remove(index);
                if (SessionGateway.SimulatesBoat(_boatId))
                    SendMissingObject(deferred.Request, deferred.Actor);
            }
        }

        private void CancelThrowsTo(string hullPath, Transform retiring)
        {
            if (_pendingThrows.Count == 0) return;
            foreach (var index in new List<ushort>(_pendingThrows.Keys))
            {
                var pending = _pendingThrows[index];
                if (!IsDockOnHull(pending.DockId, hullPath) &&
                    (pending.Dock == null || !pending.Dock.transform.IsChildOf(retiring))) continue;
                _pendingThrows.Remove(index);
                if (pending.NativeFence != null)
                {
                    ClearStaleThrowCarry(index, pending);
                    MooringCarryPatches.RetireNativeThrow(pending.Rope, pending.NativeFence);
                }
                else
                {
                    if (pending.Rope != null && pending.Rope.held == null && !pending.Rope.IsMoored())
                    {
                        StopRopeMotion(pending.Rope);
                        pending.Rope.ResetRopePos();
                    }
                    if (SessionGateway.DrivesRemoteBoat(_boatId)) FlushDeferredThrowDrop(index, pending);
                }
            }
        }

        private static void ReleaseRopesTo(PickupableBoatMooringRope[] ropes, Transform retiring)
        {
            foreach (var rope in ropes)
            {
                if (rope == null) continue;
                if (!rope.IsMoored())
                {
                    MooringCarryPatches.RetireNativeThrowTo(rope, retiring);
                    continue;
                }
                var spring = GetMooredSpring(rope);
                var dock = DockFor(rope);
                if ((spring == null || !spring.transform.IsChildOf(retiring)) &&
                    (dock == null || !dock.transform.IsChildOf(retiring))) continue;
                rope.Unmoor();
                rope.ResetRopePos();
            }
        }
    }

    /// <summary>
    /// Handles mooring rope wiring, length adjuster reset, and authoritative mooring/anchor
    /// reconciliation for cloned and vanilla vessels during join, reconnect, and unown flows.
    /// </summary>
    internal static class BoatCloneMooringAnchorBinder
    {
        public static void ResetClonedMooringsAndAdjusters(
            GameObject clonedBody,
            Rigidbody clonedHullRb,
            int cloneSceneIndex,
            Dictionary<int, SaveableObject> registeredIndices,
            Action<SaveableObject> resetSaveableFlags,
            FieldInfo ropeSpring,
            FieldInfo ropeInitialParent,
            FieldInfo ropeBoatRb,
            FieldInfo ropeLengthAdjuster)
        {
            if (clonedBody == null) return;

            BoatMooringRopes clonedMoorings = clonedBody.GetComponent<BoatMooringRopes>();
            if (clonedMoorings != null)
            {
                clonedMoorings.mooringFront = null;
                clonedMoorings.mooringBack = null;
                bool hasMooringSet = clonedMoorings.mooringSet != null &&
                    clonedMoorings.mooringSet.ropes != null &&
                    clonedMoorings.mooringSet.ropes.Length > 0;
                int ropeCount = hasMooringSet
                    ? clonedMoorings.mooringSet.ropes.Length
                    : (clonedMoorings.ropes != null ? clonedMoorings.ropes.Length : 0);
                if (ropeCount > 0)
                {
                    if (clonedMoorings.ropes == null || clonedMoorings.ropes.Length != ropeCount)
                        clonedMoorings.ropes = new PickupableBoatMooringRope[ropeCount];
                    for (int i = 0; i < ropeCount; i++)
                    {
                        SaveableObject ropeSo = hasMooringSet
                            ? clonedMoorings.mooringSet.ropes[i]
                            : (clonedMoorings.ropes[i] != null ? clonedMoorings.ropes[i].GetComponent<SaveableObject>() : null);
                        PickupableBoatMooringRope clonedRope = ropeSo != null
                            ? ropeSo.GetComponent<PickupableBoatMooringRope>()
                            : clonedMoorings.ropes[i];
                        if (ropeSo != null)
                        {
                            int expectedIdx = DynamicBoatCloneManager.RegisterAttachment(cloneSceneIndex, i + 1, ropeSo, registeredIndices);
                            ropeSo.sceneIndex = expectedIdx;
                            ropeSo.extraSetting = false;
                            resetSaveableFlags?.Invoke(ropeSo);
                        }

                        clonedMoorings.ropes[i] = clonedRope;
                        if (clonedRope != null)
                        {
                            clonedRope.held = null;
                            if (clonedRope.gameObject.layer == 2) clonedRope.gameObject.layer = 0;
                            Collider ropeCol = clonedRope.GetComponent<Collider>();
                            if (ropeCol != null) ropeCol.enabled = true;
                            if (ropeSpring != null) ropeSpring.SetValue(clonedRope, null);
                            if (ropeInitialParent != null) ropeInitialParent.SetValue(clonedRope, clonedRope.transform.parent);
                            if (ropeBoatRb != null && clonedHullRb != null) ropeBoatRb.SetValue(clonedRope, clonedHullRb);
                        }
                    }
                }
            }

            MooringRopeLengthAdjuster[] clonedAdjusters = clonedBody.GetComponentsInChildren<MooringRopeLengthAdjuster>(true);
            if (clonedAdjusters != null)
            {
                for (int a = 0; a < clonedAdjusters.Length; a++)
                {
                    MooringRopeLengthAdjuster adj = clonedAdjusters[a];
                    if (adj == null) continue;
                    adj.held = null;
                    if (adj.gameObject.layer == 2) adj.gameObject.layer = 0;
                    if (adj.mooringRope != null && ropeLengthAdjuster != null)
                        ropeLengthAdjuster.SetValue(adj.mooringRope, adj);
                }
            }
        }

        public static void ReconcileAllInPlace(IList<VesselRecord> vessels)
        {
            if (SaveLoadManager.instance == null || !GameState.playing || GameState.currentlyLoading || vessels == null)
                return;
            if (MooringSync.Instance != null)
            {
                BoatLocator.ForceRescan();
                MooringSync.Instance.RefreshFleetNow();
                MooringSync.Instance.Tick(0f);
            }
            for (int i = 0; i < vessels.Count; i++)
            {
                VesselRecord vr = vessels[i];
                if (vr == null || vr.BoatIndex == 0)
                    continue;
                SaveableObject so = DynamicBoatCloneManager.RegisteredObject(vr.BoatIndex);
                if (so != null)
                    ReconcileVesselInPlace(vr.BoatIndex, so, vr, rescanMoorings: false);
            }
        }

        public static void ReconcileVesselInPlace(ushort boatIndex, SaveableObject so, VesselRecord vr, bool rescanMoorings = true)
        {
            if (so == null || vr == null ||
                (vr.IsDynamicClone && !DynamicBoatCloneManager.OwnsRoot(boatIndex, so))) return;
            BoatMooringRopes ropes = so.GetComponent<BoatMooringRopes>();
            if (ropes == null) ropes = so.GetComponentInChildren<BoatMooringRopes>(true);

            if (vr.Moorings == null || vr.Moorings.Count == 0)
            {
                MooringSync.Instance?.UnmoorAll(boatIndex, so.transform);
                if (ropes != null)
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        try { ropes.UnmoorAllRopes(); } catch { }
                    }
                }
            }
            else if (MooringSync.Instance != null)
            {
                if (rescanMoorings)
                {
                    BoatLocator.ForceRescan();
                    MooringSync.Instance.RefreshFleetNow();
                    MooringSync.Instance.Tick(0f);
                }
                MooringSync.Instance.ApplyHandoverMoorings(boatIndex, vr.Moorings.ToArray());
            }

            ResolveAnchorComponents(so, ropes, out RopeControllerAnchor anchorCtrl, out Anchor anc);
            AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anc, anchorCtrl, vr.AnchorSet, vr.AnchorLength);
        }

        public static void UnmoorAndResetAnchor(ushort boatIndex, SaveableObject so)
        {
            if (so == null) return;
            MooringSync.Instance?.UnmoorAll(boatIndex, so.transform);
            BoatMooringRopes ropes = so.GetComponent<BoatMooringRopes>();
            if (ropes == null) ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            if (ropes != null)
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    try { ropes.UnmoorAllRopes(); } catch { }
                }
            }

            ResolveAnchorComponents(so, ropes, out RopeControllerAnchor anchorCtrl, out Anchor anc);
            if (anchorCtrl != null)
            {
                anchorCtrl.currentLength = 0f;
                anchorCtrl.changed = true;
                if (AnchorSync.IsAnchorStartComplete(anchorCtrl))
                {
                    try { anchorCtrl.ResetAnchor(); } catch { }
                }
            }
            if (anc != null)
                AnchorSync.ApplyHandoverAnchorState(anc, false);
        }

        public static bool HasHomeBollardConflict(SaveableObject so)
        {
            if (so == null) return false;
            BoatMooringRopes ropes = so.GetComponent<BoatMooringRopes>();
            if (ropes == null) ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            if (ropes == null) return false;
            Rigidbody ownRb = so.GetComponent<Rigidbody>();
            return IsBollardOccupiedByOtherHull(ropes.mooringFront, ownRb) ||
                   IsBollardOccupiedByOtherHull(ropes.mooringBack, ownRb);
        }

        private const float MaxBollardDistanceSq = 22f * 22f;

        private static bool AttachedTo(Transform bollard, Rigidbody body)
        {
            if (bollard == null || body == null ||
                !((bollard.position - body.position).sqrMagnitude <= MaxBollardDistanceSq)) return false;
            var dock = bollard.GetComponent<GPButtonDockMooring>();
            return dock != null && dock.spring != null && dock.spring.connectedBody == body;
        }

        internal static bool IsAtNativeHomeBollard(SaveableObject so)
        {
            var ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            var body = so.GetComponent<Rigidbody>();
            return ropes != null && (AttachedTo(ropes.mooringFront, body) || AttachedTo(ropes.mooringBack, body));
        }

        internal static bool CanAttach(BoatMooringRopes ropes, Transform bollard, Rigidbody body)
        {
            if (ropes == null || bollard == null || body == null || !bollard.gameObject.activeInHierarchy ||
                !VesselRelocationMooringPolicy.IsRecoveryPortBollardInRange((bollard.position - body.position).sqrMagnitude) ||
                ropes.ropes == null) return false;
            var dock = bollard.GetComponent<GPButtonDockMooring>();
            if (dock == null || dock.spring == null || dock.spring.connectedBody != null) return false;

            // Native MoorClosestRope falls back to ropes[0] when none are on deck.
            // Check the candidate it will actually choose, especially on a partial retry.
            PickupableBoatMooringRope closest = null;
            float best = float.PositiveInfinity;
            foreach (var rope in ropes.ropes)
            {
                if (rope == null) return false;
                if (!rope.IsAtInitialPos()) continue;
                float distance = (rope.transform.position - bollard.position).sqrMagnitude;
                if (distance >= best) continue;
                best = distance;
                closest = rope;
            }
            return closest != null && best <= MaxBollardDistanceSq && !closest.IsMoored() &&
                   closest.held == null && closest.GetBoatRigidbody() == body;
        }

        internal static bool IsSecured(SaveableObject so)
        {
            var ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            if (ropes != null && ropes.ropes != null)
                foreach (var rope in ropes.ropes)
                    if (rope != null && rope.IsMoored()) return true;
            ResolveAnchorComponents(so, ropes, out _, out var anchor);
            return anchor != null && anchor.IsSet();
        }

        internal static void AnchorInPlace(SaveableObject so)
        {
            var ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            ResolveAnchorComponents(so, ropes, out var controller, out var anchor);
            using (InteractionContext.Begin(InteractionSource.RemoteApply))
                AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anchor, controller, set: true, length: 0.35f);
        }

        internal static bool MoorToNativeHomeBerthOrAnchor(SaveableObject so, bool retry = false)
        {
            var ropes = so.GetComponentInChildren<BoatMooringRopes>(true);
            var body = so.GetComponent<Rigidbody>();
            var front = ropes != null ? ropes.mooringFront : null;
            var back = ropes != null ? ropes.mooringBack : null;
            if (retry && !CanAttach(ropes, front, body) && !CanAttach(ropes, back, body))
                return HomeMooringComplete(ropes, front, back, body);

            using (InteractionContext.Begin(InteractionSource.RemoteApply))
            {
                // The controller joint can own a separate save slot even when so.anchor is null.
                ResolveAnchorComponents(so, ropes, out var controller, out var anchor);
                AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anchor, controller, set: false, length: 0f);
                try
                {
                    if (CanAttach(ropes, front, body)) ropes.MoorClosestRope(front);
                    if (CanAttach(ropes, back, body)) ropes.MoorClosestRope(back);
                }
                catch (Exception ex)
                {
                    Plugin.Logger?.LogWarning("[BoatClone] Native home mooring failed for #" + so.sceneIndex + ": " + ex.Message);
                }
                if (!AttachedTo(front, body) && !AttachedTo(back, body))
                    AnchorInPlace(so);
            }
            return HomeMooringComplete(ropes, front, back, body);
        }

        private static bool HomeMooringComplete(BoatMooringRopes ropes, Transform front, Transform back, Rigidbody body)
        {
            // AnyRopeMoored also counts a set anchor. Inspect both native springs instead.
            bool bow = AttachedTo(front, body);
            bool stern = AttachedTo(back, body);
            if (!bow && !stern) return false;
            // A destroyed (Unity-null) berth reference can come back with its island.
            return ReferenceEquals(front, null) || ReferenceEquals(back, null) || front == back ||
                   (ropes.ropes != null && ropes.ropes.Length == 1) || (bow && stern);
        }

        private static bool IsBollardOccupiedByOtherHull(Transform bollard, Rigidbody ownRb)
        {
            if (bollard == null) return false;
            GPButtonDockMooring dock = bollard.GetComponent<GPButtonDockMooring>();
            if (dock == null || dock.spring == null) return false;
            Rigidbody connected = dock.spring.connectedBody;
            return connected != null && connected != ownRb;
        }

        private static void ResolveAnchorComponents(SaveableObject so, BoatMooringRopes ropes, out RopeControllerAnchor anchorCtrl, out Anchor anc)
        {
            anchorCtrl = ropes != null ? ropes.GetAnchorController() : null;
            if (anchorCtrl == null) anchorCtrl = so.GetComponentInChildren<RopeControllerAnchor>(true);
            anc = anchorCtrl != null && anchorCtrl.joint != null ? anchorCtrl.joint.GetComponent<Anchor>() : null;
            if (anc == null && so.anchor != null) anc = so.anchor.GetComponent<Anchor>();
            if (anc == null) anc = so.GetComponentInChildren<Anchor>(true);
        }
    }
}
