using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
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

        public static bool MoorToNativeHomeBerthOrAnchor(ushort boatIndex, SaveableObject so)
        {
            _ = boatIndex;
            if (so == null) return false;
            BoatMooringRopes ropes = so.GetComponent<BoatMooringRopes>();
            if (ropes == null) ropes = so.GetComponentInChildren<BoatMooringRopes>(true);

            bool moored = false;
            if (ropes != null)
            {
                using (InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (ropes.mooringFront != null)
                    {
                        try { ropes.MoorClosestRope(ropes.mooringFront); } catch { }
                    }
                    if (ropes.mooringBack != null)
                    {
                        try { ropes.MoorClosestRope(ropes.mooringBack); } catch { }
                    }
                }
                try { moored = ropes.AnyRopeMoored(); } catch { moored = false; }
            }

            if (!moored)
            {
                ResolveAnchorComponents(so, ropes, out RopeControllerAnchor anchorCtrl, out Anchor anc);
                if (anc != null || anchorCtrl != null)
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        AnchorSync.ApplyAuthoritativeAnchorState(so.transform, anc, anchorCtrl, set: true, length: 0.35f);
                    }
                }
            }

            return moored;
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
