using System;
using System.Collections.Generic;
using System.Reflection;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class DynamicBoatCloneManager
    {
        private static void EnsurePrototypeCaptured(int prefabIndex, SaveableObject templateSaveable)
        {
            if (prefabIndex <= 0 || prefabIndex >= FirstClonedSceneIndex || templateSaveable == null)
                return;
            if (_prototypes.TryGetValue(prefabIndex, out HullPrototype existing) &&
                existing != null && existing.Container != null && existing.Body != null)
                return;

            EnsureReflection();
            GameObject templateBody = templateSaveable.gameObject;
            if (templateBody == null) return;

            if (_prototypeRoot == null)
            {
                _prototypeRoot = new GameObject("CoopBoatPrototypes");
                _prototypeRoot.SetActive(false);
            }

            GameObject container = new GameObject("Proto_" + prefabIndex);
            container.transform.SetParent(_prototypeRoot.transform, false);

            GameObject protoBody = null;
            GameObject protoWalkColObj = null;
            GameObject protoAnchorObj = null;
            try
            {
                BoatMooringRopes templateMoorings = templateBody.GetComponent<BoatMooringRopes>();
                PickupableBoatMooringRope[] templateRopes = templateMoorings != null ? templateMoorings.ropes : null;
                Anchor templateAnchor = templateSaveable.anchor;
                if (templateAnchor == null && templateMoorings != null)
                    templateAnchor = templateMoorings.anchor;

                // 1. Instantiate pristine hull body inside inactive prototype container.
                protoBody = UnityEngine.Object.Instantiate(templateBody, container.transform);
                protoBody.name = templateBody.name;
                int bodyChildIdx = protoBody.transform.GetSiblingIndex();

                var bodyTransformMap = new Dictionary<Transform, Transform>();
                MapHierarchyRecursive(templateBody.transform, protoBody.transform, bodyTransformMap);

                SaveablePrefab[] copiedItems = protoBody.GetComponentsInChildren<SaveablePrefab>(true);
                if (copiedItems != null)
                {
                    for (int i = 0; i < copiedItems.Length; i++)
                        if (copiedItems[i] != null && copiedItems[i].gameObject != protoBody)
                            UnityEngine.Object.DestroyImmediate(copiedItems[i].gameObject);
                }
                StripRuntimeOnlyObjects(protoBody.transform);

                BoatImpactSoundsCollider[] copiedImpactCols = protoBody.GetComponents<BoatImpactSoundsCollider>();
                if (copiedImpactCols != null)
                {
                    for (int i = 0; i < copiedImpactCols.Length; i++)
                        if (copiedImpactCols[i] != null)
                            UnityEngine.Object.DestroyImmediate(copiedImpactCols[i]);
                }

                SaveableObject protoSaveable = protoBody.GetComponent<SaveableObject>();
                if (protoSaveable == null)
                    throw new InvalidOperationException("Template hull missing SaveableObject.");
                protoSaveable.sceneIndex = 0;
                protoSaveable.extraSetting = false;
                ResetSaveableFlags(protoSaveable);

                // 2. Clone walkCol and remap internal hull -> walkCol links inside container.
                BoatRefs protoRefs = protoBody.GetComponent<BoatRefs>();
                Transform walkColParent = null;
                Vector3 walkColBasePos = Vector3.zero;
                Quaternion walkColBaseRot = Quaternion.identity;
                int walkColChildIdx = -1;
                Rigidbody protoHullRb = protoBody.GetComponent<Rigidbody>();

                if (protoRefs != null && protoRefs.walkCol != null)
                {
                    Transform templateWalkCol = protoRefs.walkCol;
                    walkColParent = templateWalkCol.parent;
                    walkColBasePos = templateWalkCol.position;
                    walkColBaseRot = templateWalkCol.rotation;

                    protoWalkColObj = UnityEngine.Object.Instantiate(templateWalkCol.gameObject, container.transform);
                    protoWalkColObj.name = templateWalkCol.name;
                    walkColChildIdx = protoWalkColObj.transform.GetSiblingIndex();

                    var walkMap = new Dictionary<Transform, Transform>();
                    MapHierarchyRecursive(templateWalkCol, protoWalkColObj.transform, walkMap);
                    StripRuntimeOnlyObjects(protoWalkColObj.transform);
                    protoRefs.walkCol = protoWalkColObj.transform;

                    BoatEmbarkCollider[] embarkCols = protoBody.GetComponentsInChildren<BoatEmbarkCollider>(true);
                    if (embarkCols != null)
                    {
                        for (int i = 0; i < embarkCols.Length; i++)
                        {
                            BoatEmbarkCollider ec = embarkCols[i];
                            if (ec != null && ec.walkCollider != null &&
                                walkMap.TryGetValue(ec.walkCollider, out Transform mapped) && mapped != null)
                                ec.walkCollider = mapped;
                        }
                    }

                    BoatPartOption[] partOpts = protoBody.GetComponentsInChildren<BoatPartOption>(true);
                    if (partOpts != null)
                    {
                        for (int i = 0; i < partOpts.Length; i++)
                        {
                            BoatPartOption po = partOpts[i];
                            if (po != null && po.walkColObject != null &&
                                walkMap.TryGetValue(po.walkColObject.transform, out Transform mappedWalkObj) && mappedWalkObj != null)
                                po.walkColObject = mappedWalkObj.gameObject;
                        }
                    }

                    Mast[] protoMasts = protoBody.GetComponentsInChildren<Mast>(true);
                    HashSet<Transform> protectedHullAtts = CollectMastAttachments(protoMasts);
                    if (protoMasts != null)
                    {
                        for (int i = 0; i < protoMasts.Length; i++)
                        {
                            Mast m = protoMasts[i];
                            if (m == null) continue;
                            m.shipRigidbody = protoHullRb;
                            if (m.walkColMast != null &&
                                walkMap.TryGetValue(m.walkColMast, out Transform mappedMast) && mappedMast != null)
                                m.walkColMast = mappedMast;
                            DestroyCopiedSails(m, protoBody.transform, protectedHullAtts);
                        }
                    }
                    protoRefs.masts = Array.Empty<Mast>();
                    StripOrphanedSailControllers(protoBody.transform, protectedHullAtts);
                }
                else
                {
                    Mast[] protoMasts = protoBody.GetComponentsInChildren<Mast>(true);
                    HashSet<Transform> protectedHullAtts = CollectMastAttachments(protoMasts);
                    if (protoMasts != null)
                    {
                        for (int i = 0; i < protoMasts.Length; i++)
                        {
                            Mast m = protoMasts[i];
                            if (m == null) continue;
                            m.shipRigidbody = protoHullRb;
                            DestroyCopiedSails(m, protoBody.transform, protectedHullAtts);
                        }
                    }
                    if (protoRefs != null)
                        protoRefs.masts = Array.Empty<Mast>();
                    StripOrphanedSailControllers(protoBody.transform, protectedHullAtts);
                }

                // 3. Reattach any moored ropes back onto protoBody at exact coil poses.
                var ropeRemap = new Dictionary<PickupableBoatMooringRope, PickupableBoatMooringRope>();
                BoatMooringRopes protoMoorings = protoBody.GetComponent<BoatMooringRopes>();
                if (protoMoorings != null)
                {
                    protoMoorings.mooringFront = null;
                    protoMoorings.mooringBack = null;
                    if (protoMoorings.mooringSet != null && protoMoorings.mooringSet.ropes != null)
                    {
                        int ropeCount = protoMoorings.mooringSet.ropes.Length;
                        protoMoorings.ropes = new PickupableBoatMooringRope[ropeCount];
                        for (int i = 0; i < ropeCount; i++)
                        {
                            SaveableObject ropeSo = protoMoorings.mooringSet.ropes[i];
                            if (ropeSo == null) continue;
                            PickupableBoatMooringRope srcTemplateRope = (templateRopes != null && i < templateRopes.Length) ? templateRopes[i] : null;
                            if (!ropeSo.transform.IsChildOf(protoBody.transform))
                            {
                                Transform targetParent = protoMoorings.mooringSet.transform;
                                if (srcTemplateRope != null && _ropeInitialParent != null)
                                {
                                    var origParent = _ropeInitialParent.GetValue(srcTemplateRope) as Transform;
                                    if (origParent != null && bodyTransformMap.TryGetValue(origParent, out Transform mappedParent))
                                        targetParent = mappedParent;
                                }
                                GameObject dupRopeObj = UnityEngine.Object.Instantiate(ropeSo.gameObject, targetParent);
                                dupRopeObj.name = ropeSo.name;
                                MapHierarchyRecursive(ropeSo.transform, dupRopeObj.transform, bodyTransformMap);
                                SpringJoint dupSpring = dupRopeObj.GetComponent<SpringJoint>();
                                if (dupSpring != null) UnityEngine.Object.DestroyImmediate(dupSpring);
                                Rigidbody dupRb = dupRopeObj.GetComponent<Rigidbody>();
                                if (dupRb != null)
                                {
                                    dupRb.velocity = Vector3.zero;
                                    dupRb.angularVelocity = Vector3.zero;
                                    dupRb.isKinematic = true;
                                }
                                ropeSo = dupRopeObj.GetComponent<SaveableObject>();
                                protoMoorings.mooringSet.ropes[i] = ropeSo;
                            }

                            ropeSo.sceneIndex = 0;
                            ropeSo.extraSetting = false;
                            ResetSaveableFlags(ropeSo);

                            PickupableBoatMooringRope protoRope = ropeSo.GetComponent<PickupableBoatMooringRope>();
                            protoMoorings.ropes[i] = protoRope;
                            if (protoRope != null)
                            {
                                protoRope.held = null;
                                if (protoRope.gameObject.layer == 2) protoRope.gameObject.layer = 0;
                                Collider ropeCol = protoRope.GetComponent<Collider>();
                                if (ropeCol != null) ropeCol.enabled = true;
                                if (srcTemplateRope != null)
                                    ropeRemap[srcTemplateRope] = protoRope;
                                if (_ropeSpring != null) _ropeSpring.SetValue(protoRope, null);
                                if (_ropeInitialParent != null) _ropeInitialParent.SetValue(protoRope, protoRope.transform.parent);
                                if (_ropeBoatRb != null && protoHullRb != null) _ropeBoatRb.SetValue(protoRope, protoHullRb);
                                if (srcTemplateRope != null)
                                {
                                    if (_ropeInitialPos != null && _ropeInitialPos.GetValue(srcTemplateRope) is Vector3 v)
                                        protoRope.transform.localPosition = v;
                                    if (_ropeInitialRot != null && _ropeInitialRot.GetValue(srcTemplateRope) is Quaternion q)
                                        protoRope.transform.localRotation = q;
                                }
                            }
                        }
                    }
                }

                MooringRopeLengthAdjuster[] protoAdjusters = protoBody.GetComponentsInChildren<MooringRopeLengthAdjuster>(true);
                if (protoAdjusters != null)
                {
                    for (int a = 0; a < protoAdjusters.Length; a++)
                    {
                        MooringRopeLengthAdjuster adj = protoAdjusters[a];
                        if (adj == null) continue;
                        adj.held = null;
                        if (adj.gameObject.layer == 2) adj.gameObject.layer = 0;
                        if (adj.mooringRope != null && ropeRemap.TryGetValue(adj.mooringRope, out PickupableBoatMooringRope remappedRope))
                        {
                            adj.mooringRope = remappedRope;
                            if (_ropeLengthAdjuster != null)
                                _ropeLengthAdjuster.SetValue(remappedRope, adj);
                        }
                    }
                }
                PickupableItem[] protoPickups = protoBody.GetComponentsInChildren<PickupableItem>(true);
                if (protoPickups != null)
                {
                    for (int p = 0; p < protoPickups.Length; p++)
                    {
                        if (protoPickups[p] == null) continue;
                        protoPickups[p].held = null;
                        if (protoPickups[p].gameObject.layer == 2) protoPickups[p].gameObject.layer = 0;
                    }
                }
                SaveableObject[] protoChildSaveables = protoBody.GetComponentsInChildren<SaveableObject>(true);
                if (protoChildSaveables != null)
                {
                    for (int i = 0; i < protoChildSaveables.Length; i++)
                    {
                        if (protoChildSaveables[i] == null) continue;
                        protoChildSaveables[i].sceneIndex = 0;
                        protoChildSaveables[i].extraSetting = false;
                        ResetSaveableFlags(protoChildSaveables[i]);
                    }
                }

                // 4. Clone Anchor into container and link serialized references inside container.
                int anchorChildIdx = -1;
                if (templateAnchor != null && protoHullRb != null)
                {
                    protoAnchorObj = UnityEngine.Object.Instantiate(templateAnchor.gameObject, container.transform);
                    protoAnchorObj.name = templateAnchor.name;
                    anchorChildIdx = protoAnchorObj.transform.GetSiblingIndex();
                    MapHierarchyRecursive(templateAnchor.transform, protoAnchorObj.transform, bodyTransformMap);

                    Anchor protoAnchor = protoAnchorObj.GetComponent<Anchor>();
                    ConfigurableJoint protoJoint = protoAnchorObj.GetComponent<ConfigurableJoint>();
                    if (protoJoint != null)
                        protoJoint.connectedBody = protoHullRb;
                    if (protoAnchor != null)
                    {
                        if (_anchorSet != null) _anchorSet.SetValue(protoAnchor, false);
                        SaveableObject anchorSo = protoAnchorObj.GetComponent<SaveableObject>();
                        if (anchorSo != null)
                        {
                            anchorSo.sceneIndex = 0;
                            anchorSo.extraSetting = false;
                            ResetSaveableFlags(anchorSo);
                        }
                        protoSaveable.anchor = protoAnchor;
                        if (protoMoorings != null)
                            protoMoorings.anchor = protoAnchor;

                        RopeControllerAnchor rca = protoBody.GetComponentInChildren<RopeControllerAnchor>(true);
                        if (rca != null)
                        {
                            rca.joint = protoJoint;
                            if (_anchorControllerRopeEffect != null)
                            {
                                var origRope = _anchorControllerRopeEffect.GetValue(rca) as RopeEffect;
                                if (origRope != null && bodyTransformMap.TryGetValue(origRope.transform, out Transform mappedAnchorTransform))
                                {
                                    RopeEffect mappedRe = mappedAnchorTransform.GetComponent<RopeEffect>();
                                    if (mappedRe != null)
                                        _anchorControllerRopeEffect.SetValue(rca, mappedRe);
                                }
                            }
                        }
                    }
                }

                // Remap cross-object RopeEffect attachments and strip any copied ClothRopes across the entire prototype.
                foreach (var effect in container.GetComponentsInChildren<RopeEffect>(true))
                    if (effect.attachment != null && bodyTransformMap.TryGetValue(effect.attachment, out Transform attachment) && attachment != null)
                        effect.attachment = attachment;
                foreach (var cloth in container.GetComponentsInChildren<ClothRope>(true))
                    if (cloth != null && cloth.gameObject != protoBody && cloth.gameObject != container)
                        UnityEngine.Object.DestroyImmediate(cloth.gameObject);
                foreach (var outline in container.GetComponentsInChildren<cakeslice.Outline>(true))
                    if (outline != null)
                        UnityEngine.Object.DestroyImmediate(outline);

                // Prune copied sail HingeJoints from BoatHorizon before first clone.
                BoatHorizon protoHorizon = protoBody.GetComponentInChildren<BoatHorizon>(true);
                if (protoHorizon != null && protoHorizon.sails != null)
                {
                    var joints = protoHorizon.sails;
                    var retained = new List<HingeJoint>(joints.Length);
                    for (int i = 0; i < joints.Length - 1; i++)
                        if (joints[i] != null && joints[i].transform.IsChildOf(protoBody.transform))
                            retained.Add(joints[i]);
                    if (joints.Length > 0)
                    {
                        HingeJoint last = joints[joints.Length - 1];
                        retained.Add(last != null && last.transform.IsChildOf(protoBody.transform) ? last : null);
                    }
                    protoHorizon.sails = retained.ToArray();
                }

                // Capture bare physics baselines before any save/cargo mutates the scene template.
                float baseMass = 0f;
                BoatMass templateMass = templateBody.GetComponent<BoatMass>();
                if (templateMass != null && _boatMassSelfMass != null && _boatMassSelfMass.GetValue(templateMass) is float rawMass && rawMass > 0f)
                {
                    baseMass = rawMass;
                    if (protoHullRb != null) protoHullRb.mass = baseMass;
                }
                else if (protoHullRb != null && protoHullRb.mass > 0f)
                {
                    baseMass = protoHullRb.mass;
                }

                Crest.BoatProbes templateProbes = templateBody.GetComponent<Crest.BoatProbes>();
                Crest.BoatProbes protoProbes = protoBody.GetComponent<Crest.BoatProbes>();
                bool probesAlreadyScaled = templateProbes != null &&
                    templateProbes.appliedBuoyancyForces != null &&
                    templateProbes.appliedBuoyancyForces.Length > 0;
                if (probesAlreadyScaled && protoProbes != null && _boatProbesCustomScale != null)
                    _boatProbesCustomScale.SetValue(protoProbes, Vector3.one);

                float baseBuoyancy = 0f;
                BoatDamage templateDamage = templateBody.GetComponent<BoatDamage>();
                if (templateDamage != null && _boatDamageBaseBuoyancy != null && _boatDamageBaseBuoyancy.GetValue(templateDamage) is float rawBuoy && rawBuoy > 0f)
                {
                    baseBuoyancy = rawBuoy;
                    if (protoProbes != null) protoProbes._forceMultiplier = baseBuoyancy;
                }
                else if (protoProbes != null && protoProbes._forceMultiplier > 0f)
                {
                    baseBuoyancy = protoProbes._forceMultiplier;
                }

                BoatDamage protoDamage = protoBody.GetComponent<BoatDamage>();
                if (protoDamage != null)
                {
                    protoDamage.waterLevel = 0f;
                    protoDamage.hullDamage = 0f;
                    protoDamage.oakum = 1f;
                    protoDamage.sunk = false;
                }

                _prototypes[prefabIndex] = new HullPrototype
                {
                    PrefabIndex = prefabIndex,
                    Container = container,
                    Body = protoBody,
                    WalkCol = protoWalkColObj,
                    AnchorObj = protoAnchorObj,
                    BodyChildIndex = bodyChildIdx,
                    WalkColChildIndex = walkColChildIdx,
                    AnchorChildIndex = anchorChildIdx,
                    WalkColParent = walkColParent,
                    WalkColBasePos = walkColBasePos,
                    WalkColBaseRot = walkColBaseRot,
                    BaseMass = baseMass,
                    BaseBuoyancy = baseBuoyancy,
                    ProbesAlreadyScaled = probesAlreadyScaled,
                };
                Plugin.Logger?.LogInfo("[BoatClone] Captured pristine hull prototype for prefab=#" + prefabIndex +
                    " (mass=" + baseMass.ToString("F0") + ", buoy=" + baseBuoyancy.ToString("F2") +
                    ", probesScaled=" + probesAlreadyScaled + ")");
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[BoatClone] Failed to capture pristine prototype for #" + prefabIndex + ": " + ex.Message);
                if (container != null)
                    UnityEngine.Object.Destroy(container);
            }
        }

    }
}
