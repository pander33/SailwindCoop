using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Handles mast/sail cleanup, orphaned sail controller stripping, and custom rig application
    /// for cloned and vanilla vessels.
    /// </summary>
    internal static class BoatCloneRigBuilder
    {
        public static bool HasPendingMastStartSails(SaveableObject saveable)
        {
            if (saveable == null) return false;
            Mast[] masts = saveable.GetComponentsInChildren<Mast>(true);
            if (masts == null) return false;
            for (int i = 0; i < masts.Length; i++)
            {
                Mast m = masts[i];
                if (m == null || !m.gameObject.activeInHierarchy) continue;
                bool expectsSail = m.startSailPrefab != null ||
                    (m.startSailPrefabs != null && m.startSailPrefabs.Length > 0);
                if (expectsSail && (m.sails == null || m.sails.Count == 0))
                    return true;
            }
            return false;
        }

        // Check the installed hull, not the donor prefab, before removing any of its sails.
        private static bool Preflight(SaveableObject root, NetSailConfiguration[] rows, out BoatRefs refs,
            Dictionary<int, Mast> rebind = null)
        {
            refs = root == null ? null : root.GetComponent<BoatRefs>();
            var body = root == null ? null : root.GetComponent<Rigidbody>();
            if (refs?.masts == null || body == null || rows == null || !root.gameObject.activeInHierarchy)
                return false;
            var selected = new Dictionary<int, Mast>();
            var occupied = new HashSet<int>();
            foreach (var m in root.GetComponentsInChildren<Mast>(true))
            {
                if (m == null || !m.gameObject.activeInHierarchy || !ReferenceEquals(m.shipRigidbody, body)) continue;
                if (m.sails != null && m.sails.Count != 0) occupied.Add(m.orderIndex);
                if (selected.ContainsKey(m.orderIndex)) selected[m.orderIndex] = null;
                else selected.Add(m.orderIndex, m);
            }
            // Awake registers a newly selected mast; OnEnable only updates winches. On a
            // previously used option the slot can still point at an inactive own mast.
            // Rebind only one unambiguous active option of this body; never a donor.
            foreach (var pair in selected)
            {
                int i = pair.Key; var active = pair.Value;
                if (active == null || i < 0 || i >= refs.masts.Length)
                {
                    if (occupied.Contains(i)) return false;
                    continue; // An unused decorative mast with no sail is not a recorded target.
                }
                var old = refs.masts[i];
                if (!ReferenceEquals(old, active))
                {
                    if (rebind == null || (old != null && (old.gameObject.activeInHierarchy ||
                        !ReferenceEquals(old.shipRigidbody, body) || !old.transform.IsChildOf(root.transform)))) return false;
                    rebind.Add(i, active);
                }
                if (!OwnSails(active, root, body)) return false;
            }
            foreach (var m in refs.masts)
                if (m != null && !OwnSails(m, root, body)) return false;
            var directory = PrefabsDirectory.instance;
            foreach (var row in rows)
            {
                if (row == null || row.Mast < 0 || row.Mast >= refs.masts.Length || !selected.TryGetValue(row.Mast, out var own) || own == null || own.sails == null ||
                    directory?.sails == null || row.Prefab < 0 || row.Prefab >= directory.sails.Length ||
                    directory.sails[row.Prefab] == null || directory.sails[row.Prefab].GetComponent<Sail>() == null ||
                    directory.sailColors == null || row.Color < 0 || row.Color >= directory.sailColors.Length) return false;
            }
            return true;
        }

        private static bool OwnSails(Mast mast, SaveableObject root, Rigidbody body)
        {
            if (!ReferenceEquals(mast.shipRigidbody, body) || !mast.transform.IsChildOf(root.transform)) return false;
            if (mast.sails != null)
                foreach (var existing in mast.sails)
                    if (existing != null && !existing.transform.IsChildOf(mast.transform)) return false;
            return true;
        }

        // SE's data is indexed by ordinal within each mast, not just by sail prefab.
        internal static bool CompleteRows(int[] installed, int requested, Func<int,int> targetOf, Func<int,int,bool> matches)
        {
            var next = new int[installed.Length];
            for (int i = 0; i < requested; i++)
            {
                int m = targetOf(i);
                if (m < 0 || m >= installed.Length || next[m] >= installed[m] || !matches(i, next[m]++)) return false;
            }
            for (int i = 0; i < installed.Length; i++) if (installed[i] != next[i]) return false;
            return true;
        }

        internal static bool MatchesNativeRig(SaveableObject root, NetSailConfiguration[] rows)
        {
            if (!Preflight(root, rows, out var refs)) return false;
            var counts = new int[refs.masts.Length];
            for (int i = 0; i < counts.Length; i++)
            {
                var m = refs.masts[i];
                if (m != null) counts[i] = m.sails?.Count ?? 0;
            }
            return CompleteRows(counts, rows.Length, i => rows[i].Mast, (i, ordinal) =>
            {
                var r = rows[i]; var m = refs.masts[r.Mast]; var go = m.sails[ordinal];
                var s = go == null ? null : go.GetComponent<Sail>();
                return s != null && s.IsInstalled() && s.prefabIndex == r.Prefab &&
                    ReferenceEquals(s.shipRigidbody, m.shipRigidbody) && go.transform.IsChildOf(m.transform) &&
                    Mathf.Abs(s.GetCurrentInstallHeight() - r.Height) <= 0.0001f &&
                    Mathf.Abs(s.minAngle - r.MinAngle) <= 0.0001f && Mathf.Abs(s.maxAngle - r.MaxAngle) <= 0.0001f &&
                    s.activeColor == r.Color && (r.ScaleY == 0f || (Mathf.Abs(s.GetScaleY() - r.ScaleY) <= 0.0001f &&
                    Mathf.Abs(s.GetScaleZ() - r.ScaleZ) <= 0.0001f));
            });
        }

        public static void ApplyRigFromConfig(SaveableObject targetSaveable, NetSailConfiguration[] sails, string modRig, MethodInfo mastDetachAllRopes)
        {
            var refs = targetSaveable == null ? null : targetSaveable.GetComponent<BoatRefs>();
            var custom = targetSaveable == null ? null : targetSaveable.GetComponent<SaveableBoatCustomization>();
            bool strict = DynamicBoatCloneManager.RequiresShipyardProof(true, modRig);
            var rebind = strict ? new Dictionary<int, Mast>() : null;
            if (strict && (!Preflight(targetSaveable, sails, out refs, rebind) ||
                (!string.IsNullOrEmpty(modRig) && (custom == null || !ShipyardExpansionRig.Present))))
                throw new InvalidOperationException("The selected mast, sail prefab or recorded Shipyard Expansion rig is unavailable.");

            if (refs?.masts != null)
            {
                // Preserve both sides of any stale registration for cleanup. Neither can
                // point to another hull: preflight checked every affected mast and sail.
                var cleanup = new List<Mast>(refs.masts);
                if (rebind != null)
                    foreach (var pair in rebind)
                    {
                        refs.masts[pair.Key] = pair.Value;
                        if (!cleanup.Contains(pair.Value)) cleanup.Add(pair.Value);
                    }
                var protectedHullAtts = CollectMastAttachments(cleanup.ToArray());
                foreach (var mast in cleanup)
                {
                    if (mast == null) continue;
                    mast.startSailPrefab = null;
                    mast.startSailPrefabs = Array.Empty<GameObject>();
                    if (mast.sails != null)
                    {
                        foreach (var oldSail in mast.sails.ToArray())
                        {
                            if (oldSail == null) continue;
                            mast.sails.Remove(oldSail);
                            DestroySailAndSatellites(oldSail, cloneRoot: null, protectedHullAtts);
                        }
                        mast.sails.Clear();
                    }
                    if (mastDetachAllRopes != null)
                        try { mastDetachAllRopes.Invoke(mast, null); } catch { }
                    try { mast.UpdateWinchesEnabled(); } catch { }
                }
                var prefabs = PrefabsDirectory.instance?.sails;
                if (sails != null && prefabs != null)
                    foreach (var sc in sails)
                    {
                        if (sc == null || sc.Mast < 0 || sc.Mast >= refs.masts.Length || refs.masts[sc.Mast] == null ||
                            sc.Prefab < 0 || sc.Prefab >= prefabs.Length || prefabs[sc.Prefab] == null)
                        {
                            if (strict) throw new InvalidOperationException("The selected mast or sail changed during projection.");
                            continue; // Stock/non-SE restoration retains its original fallback.
                        }
                        refs.masts[sc.Mast].LoadSail(new SaveSailData
                        {
                            prefabIndex = sc.Prefab, mastIndex = sc.Mast, installHeight = sc.Height,
                            minAngle = sc.MinAngle, maxAngle = sc.MaxAngle, health = sc.Health,
                            sailColor = sc.Color, scaleY = sc.ScaleY, scaleZ = sc.ScaleZ
                        });
                    }
            }
            if (custom != null) ShipyardExpansionRig.Apply(custom, modRig ?? "");
            if (strict && !MatchesNativeRig(targetSaveable, sails))
                throw new InvalidOperationException("The installed sails differ from the recorded rig.");
        }

        public static HashSet<Transform> CollectMastAttachments(Mast[] masts)
        {
            var set = new HashSet<Transform>();
            if (masts == null) return set;
            for (int i = 0; i < masts.Length; i++)
            {
                Mast m = masts[i];
                if (m == null) continue;
                if (m.midRopeAtt != null)
                    for (int j = 0; j < m.midRopeAtt.Length; j++)
                        if (m.midRopeAtt[j] != null) set.Add(m.midRopeAtt[j]);
                if (m.mastReefAtt != null)
                    for (int j = 0; j < m.mastReefAtt.Length; j++)
                        if (m.mastReefAtt[j] != null) set.Add(m.mastReefAtt[j]);
                if (m.mastReefAttExtension != null)
                    for (int j = 0; j < m.mastReefAttExtension.Length; j++)
                        if (m.mastReefAttExtension[j] != null) set.Add(m.mastReefAttExtension[j]);
            }
            return set;
        }

        public static void DestroyCopiedSails(Mast mast, Transform cloneRoot, HashSet<Transform> protectedTransforms, MethodInfo mastDetachAllRopes)
        {
            if (mast == null) return;
            if (mast.sails != null)
            {
                for (int i = 0; i < mast.sails.Count; i++)
                {
                    GameObject sail = mast.sails[i];
                    if (sail != null)
                        DestroySailAndSatellites(sail, cloneRoot, protectedTransforms);
                }
                mast.sails.Clear();
            }
            if (mastDetachAllRopes != null)
            {
                try { mastDetachAllRopes.Invoke(mast, null); } catch { }
            }
        }

        public static void DestroySailAndSatellites(GameObject sail, Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (sail == null) return;
            SailConnections sc = sail.GetComponent<SailConnections>();
            if (sc != null)
            {
                DestroyChildIfUnderRoot(sc.colChecker, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.reefController, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.angleControllerMid, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.angleControllerLeft, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.angleControllerRight, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.midRopeAttachment, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.mastReefAttachment, cloneRoot, protectedTransforms);
                DestroyChildIfUnderRoot(sc.mastReefAttExtension, cloneRoot, protectedTransforms);
            }
            if (protectedTransforms != null && protectedTransforms.Contains(sail.transform)) return;
            if (cloneRoot == null || (sail.transform != cloneRoot && sail.transform.IsChildOf(cloneRoot)))
            {
                SailColorLifecyclePatches.ReleaseMaterialsUnder(sail);
                RopeMaterialIsolationPatches.ClearOverridesUnder(sail);
                UnityEngine.Object.DestroyImmediate(sail);
            }
        }

        public static void StripOrphanedSailControllers(Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (cloneRoot == null) return;
            SailConnections[] strayConnections = cloneRoot.GetComponentsInChildren<SailConnections>(true);
            if (strayConnections != null)
            {
                for (int i = 0; i < strayConnections.Length; i++)
                {
                    if (strayConnections[i] != null && IsActiveRelativeToRoot(strayConnections[i].transform, cloneRoot))
                        DestroySailAndSatellites(strayConnections[i].gameObject, cloneRoot, protectedTransforms);
                }
            }

            var doomed = new List<GameObject>();
            foreach (RopeControllerSailAngle c in cloneRoot.GetComponentsInChildren<RopeControllerSailAngle>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerSailAngleJib c in cloneRoot.GetComponentsInChildren<RopeControllerSailAngleJib>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerSailAngleSquare c in cloneRoot.GetComponentsInChildren<RopeControllerSailAngleSquare>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerSailReef c in cloneRoot.GetComponentsInChildren<RopeControllerSailReef>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (RopeControllerMirror c in cloneRoot.GetComponentsInChildren<RopeControllerMirror>(true))
                if (c != null && IsActiveRelativeToRoot(c.transform, cloneRoot)) doomed.Add(c.gameObject);
            foreach (ShipyardSailColChecker c in cloneRoot.GetComponentsInChildren<ShipyardSailColChecker>(true))
                if (c != null) doomed.Add(c.gameObject);

            for (int i = 0; i < doomed.Count; i++)
            {
                GameObject go = doomed[i];
                if (go != null && go.transform != cloneRoot &&
                    (protectedTransforms == null || !protectedTransforms.Contains(go.transform)))
                    UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static void DestroyChildIfUnderRoot(Component comp, Transform cloneRoot, HashSet<Transform> protectedTransforms)
        {
            if (comp == null) return;
            GameObject go = comp.gameObject;
            if (go == null) return;
            if (protectedTransforms != null && protectedTransforms.Contains(go.transform)) return;
            if (cloneRoot == null || (go.transform != cloneRoot && go.transform.IsChildOf(cloneRoot)))
            {
                RopeMaterialIsolationPatches.ClearOverridesUnder(go);
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        private static bool IsActiveRelativeToRoot(Transform t, Transform root)
        {
            while (t != null)
            {
                if (!t.gameObject.activeSelf) return false;
                if (t == root) return true;
                t = t.parent;
            }
            return true;
        }
    }
}
