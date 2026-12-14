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

        public static void ApplyRigFromConfig(SaveableObject targetSaveable, NetSailConfiguration[] sails, string modRig, MethodInfo mastDetachAllRopes)
        {
            if (targetSaveable == null) return;
            BoatRefs refs = targetSaveable.GetComponent<BoatRefs>();
            if (refs != null && refs.masts != null)
            {
                HashSet<Transform> protectedHullAtts = CollectMastAttachments(refs.masts);
                for (int m = 0; m < refs.masts.Length; m++)
                {
                    Mast mast = refs.masts[m];
                    if (mast != null)
                    {
                        // Prevent Mast.Start() from spawning duplicate default sails on the next frame
                        // when ApplyRigFromConfig runs on a freshly instantiated clone.
                        mast.startSailPrefab = null;
                        mast.startSailPrefabs = Array.Empty<GameObject>();
                        if (mast.sails != null)
                        {
                            GameObject[] existingSails = mast.sails.ToArray();
                            for (int si = 0; si < existingSails.Length; si++)
                            {
                                GameObject oldSail = existingSails[si];
                                if (oldSail == null) continue;
                                mast.sails.Remove(oldSail);
                                DestroySailAndSatellites(oldSail, cloneRoot: null, protectedHullAtts);
                            }
                            mast.sails.Clear();
                        }
                        if (mastDetachAllRopes != null)
                        {
                            try { mastDetachAllRopes.Invoke(mast, null); } catch { }
                        }
                        try { mast.UpdateWinchesEnabled(); } catch { }
                    }
                }
                if (sails != null && PrefabsDirectory.instance != null && PrefabsDirectory.instance.sails != null)
                {
                    for (int s = 0; s < sails.Length; s++)
                    {
                        NetSailConfiguration sc = sails[s];
                        if (sc == null || sc.Mast < 0 || sc.Mast >= refs.masts.Length || refs.masts[sc.Mast] == null)
                            continue;
                        if (sc.Prefab < 0 || sc.Prefab >= PrefabsDirectory.instance.sails.Length ||
                            PrefabsDirectory.instance.sails[sc.Prefab] == null)
                            continue;
                        refs.masts[sc.Mast].LoadSail(new SaveSailData
                        {
                            prefabIndex = sc.Prefab,
                            mastIndex = sc.Mast,
                            installHeight = sc.Height,
                            minAngle = sc.MinAngle,
                            maxAngle = sc.MaxAngle,
                            health = sc.Health,
                            sailColor = sc.Color,
                            scaleY = sc.ScaleY,
                            scaleZ = sc.ScaleZ,
                        });
                    }
                }
            }
            SaveableBoatCustomization custom = targetSaveable.GetComponent<SaveableBoatCustomization>();
            if (custom != null)
                ShipyardExpansionRig.Apply(custom, modRig ?? "");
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
                UnityEngine.Object.DestroyImmediate(sail);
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
                UnityEngine.Object.DestroyImmediate(go);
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
