using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Discovers the Synty modular NPC skeleton once, calibrates each bone's rest orientation in
    /// character model space (<c>+X right, +Y up, +Z forward</c>), normalizes posed world-NPC arms if
    /// needed, and applies <see cref="AvatarPoseMath.FullBodyPose"/> with zero Maya/FBX axis skew or drift.
    /// </summary>
    internal sealed class SyntyRigMap
    {
        public struct CalibratedBone
        {
            public Transform Transform;
            public Quaternion BindLocalRot;
            public Quaternion ModelToBoneRot; // Inverse(BindModelRot)
            public Quaternion BoneToModelRot; // BindModelRot
            public bool Valid => Transform != null;

            public void Reset()
            {
                if (Transform != null)
                    Transform.localRotation = BindLocalRot;
            }

            public void Apply(in AvatarPoseMath.BoneEuler e)
            {
                if (Transform == null) return;
                if (Mathf.Abs(e.Pitch) < 1e-4f && Mathf.Abs(e.Yaw) < 1e-4f && Mathf.Abs(e.Roll) < 1e-4f)
                {
                    Transform.localRotation = BindLocalRot;
                    return;
                }
                // Yaw -> Pitch -> Roll in calibrated model frame, conjugated into the bone's local basis.
                // Because this is applied right-multiplied on BindLocalRot, parent bone rotations (e.g. Neck yaw,
                // Hips swim pitch) carry child hinge axes naturally without diagonal roll-leak.
                Quaternion modelDelta = Quaternion.Euler(e.Pitch, e.Yaw, e.Roll);
                Quaternion localDelta = ModelToBoneRot * modelDelta * BoneToModelRot;
                Transform.localRotation = BindLocalRot * localDelta;
            }
        }

        public Transform ModelRoot { get; private set; }
        public Vector3 HipsBindLocalPos { get; private set; }
        public bool HasHipsPos { get; private set; }

        public CalibratedBone Hips;
        public CalibratedBone Spine1;
        public CalibratedBone Spine2;
        public CalibratedBone Neck;
        public CalibratedBone Head;

        public CalibratedBone ClavicleL, ClavicleR;
        public CalibratedBone UpperArmL, UpperArmR;
        public CalibratedBone ForearmL, ForearmR;
        public CalibratedBone HandL, HandR;

        public CalibratedBone ThighL, ThighR;
        public CalibratedBone ShinL, ShinR;
        public CalibratedBone FootL, FootR;

        public float ThighLengthM { get; private set; } = 0.42f;
        public float ShinLengthM { get; private set; } = 0.42f;
        public float HipHeightAboveSolesM { get; private set; } = 0.92f;
        public float ChestHeightAboveSolesM { get; private set; } = 1.22f;

        public bool HasLegs => ThighL.Valid && ThighR.Valid && ShinL.Valid && ShinR.Valid;

        public static SyntyRigMap Capture(Transform modelRoot)
        {
            if (modelRoot == null) return null;
            var map = new SyntyRigMap { ModelRoot = modelRoot };
            Quaternion invModel = Quaternion.Inverse(modelRoot.rotation);

            Transform hipsT = FindFirst(modelRoot, "Hips", "Pelvis");
            Transform spine1T = FindFirst(modelRoot, "Spine_01", "Spine1", "Spine");
            Transform spine2T = FindFirst(modelRoot, "Spine_02", "Spine_03", "Spine2", "Chest");
            if (spine2T == spine1T) spine2T = null;
            Transform neckT = FindFirst(modelRoot, "Neck");
            Transform headT = FindFirst(modelRoot, "Head");

            Transform clavLT = FindFirst(modelRoot, "Clavicle_L", "LeftShoulder");
            Transform clavRT = FindFirst(modelRoot, "Clavicle_R", "RightShoulder");
            Transform armLT = FindFirst(modelRoot, "Shoulder_L", "UpperArm_L", "LeftArm");
            Transform armRT = FindFirst(modelRoot, "Shoulder_R", "UpperArm_R", "RightArm");
            Transform foreLT = armLT != null ? FindFirst(armLT, "Elbow_L", "LowerArm_L", "LeftForeArm") : null;
            Transform foreRT = armRT != null ? FindFirst(armRT, "Elbow_R", "LowerArm_R", "RightForeArm") : null;
            Transform handLT = foreLT != null ? FindFirst(foreLT, "Hand_L", "LeftHand") : null;
            Transform handRT = foreRT != null ? FindFirst(foreRT, "Hand_R", "RightHand") : null;

            Transform thighLT = FindFirst(modelRoot, "UpperLeg_L", "LeftUpLeg");
            Transform thighRT = FindFirst(modelRoot, "UpperLeg_R", "RightUpLeg");
            Transform shinLT = thighLT != null ? FindFirst(thighLT, "LowerLeg_L", "LeftLeg") : null;
            Transform shinRT = thighRT != null ? FindFirst(thighRT, "LowerLeg_R", "RightLeg") : null;
            Transform footLT = shinLT != null ? FindFirst(shinLT, "Foot_L", "Ankle_L", "LeftFoot") : null;
            Transform footRT = shinRT != null ? FindFirst(shinRT, "Foot_R", "Ankle_R", "RightFoot") : null;

            // Defensive arm stance normalization: if the template came from a world NPC with crossed/raised
            // arms (> 26° away from relaxed A-pose), align rest rotations once before capturing bind quaternions.
            NormalizeArmStanceIfPosed(modelRoot, -1f, armLT, foreLT);
            NormalizeArmStanceIfPosed(modelRoot, +1f, armRT, foreRT);

            map.Hips = MakeBone(hipsT, invModel);
            if (hipsT != null)
            {
                map.HipsBindLocalPos = hipsT.localPosition;
                map.HasHipsPos = true;
            }
            map.Spine1 = MakeBone(spine1T, invModel);
            map.Spine2 = MakeBone(spine2T, invModel);
            map.Neck = MakeBone(neckT, invModel);
            map.Head = MakeBone(headT, invModel);

            map.ClavicleL = MakeBone(clavLT, invModel);
            map.ClavicleR = MakeBone(clavRT, invModel);
            map.UpperArmL = MakeBone(armLT, invModel);
            map.UpperArmR = MakeBone(armRT, invModel);
            map.ForearmL = MakeBone(foreLT, invModel);
            map.ForearmR = MakeBone(foreRT, invModel);
            map.HandL = MakeBone(handLT, invModel);
            map.HandR = MakeBone(handRT, invModel);

            map.ThighL = MakeBone(thighLT, invModel);
            map.ThighR = MakeBone(thighRT, invModel);
            map.ShinL = MakeBone(shinLT, invModel);
            map.ShinR = MakeBone(shinRT, invModel);
            map.FootL = MakeBone(footLT, invModel);
            map.FootR = MakeBone(footRT, invModel);

            map.MeasureProportions(modelRoot);
            return map;
        }

        public void ApplyPose(in AvatarPoseMath.FullBodyPose p)
        {
            if (HasHipsPos && Hips.Valid)
                Hips.Transform.localPosition = HipsBindLocalPos;

            Hips.Apply(in p.Hips);
            Spine1.Apply(in p.Spine1);
            Spine2.Apply(in p.Spine2);
            Neck.Apply(in p.Neck);
            Head.Apply(in p.Head);

            ClavicleL.Apply(in p.ClavicleL);
            ClavicleR.Apply(in p.ClavicleR);
            UpperArmL.Apply(in p.UpperArmL);
            UpperArmR.Apply(in p.UpperArmR);
            ForearmL.Apply(in p.ForearmL);
            ForearmR.Apply(in p.ForearmR);
            HandL.Apply(in p.HandL);
            HandR.Apply(in p.HandR);

            ThighL.Apply(in p.ThighL);
            ThighR.Apply(in p.ThighR);
            ShinL.Apply(in p.ShinL);
            ShinR.Apply(in p.ShinR);
            FootL.Apply(in p.FootL);
            FootR.Apply(in p.FootR);
        }

        public void ResetAll()
        {
            if (HasHipsPos && Hips.Valid)
                Hips.Transform.localPosition = HipsBindLocalPos;

            Hips.Reset();
            Spine1.Reset();
            Spine2.Reset();
            Neck.Reset();
            Head.Reset();

            ClavicleL.Reset();
            ClavicleR.Reset();
            UpperArmL.Reset();
            UpperArmR.Reset();
            ForearmL.Reset();
            ForearmR.Reset();
            HandL.Reset();
            HandR.Reset();

            ThighL.Reset();
            ThighR.Reset();
            ShinL.Reset();
            ShinR.Reset();
            FootL.Reset();
            FootR.Reset();
        }

        private void MeasureProportions(Transform modelRoot)
        {
            Vector3 up = modelRoot.up;
            Transform parent = modelRoot.parent;
            float toRootScale = parent != null
                ? parent.InverseTransformVector(up).magnitude
                : 1f;
            if (toRootScale < 0.01f) toRootScale = 1f;

            if (ThighL.Valid && ThighR.Valid && ShinL.Valid && ShinR.Valid)
            {
                float tLen = 0.5f * (Vector3.Distance(ThighL.Transform.position, ShinL.Transform.position) +
                                     Vector3.Distance(ThighR.Transform.position, ShinR.Transform.position));
                if (tLen > 0.12f) ThighLengthM = tLen * toRootScale;

                if (FootL.Valid && FootR.Valid)
                {
                    float sLen = 0.5f * (Vector3.Distance(ShinL.Transform.position, FootL.Transform.position) +
                                         Vector3.Distance(ShinR.Transform.position, FootR.Transform.position));
                    if (sLen > 0.12f) ShinLengthM = sLen * toRootScale;
                }
                else
                {
                    ShinLengthM = ThighLengthM;
                }
            }

            // Estimate sole height from ankle bones minus anatomical ankle-to-sole height (~8.5 cm scaled)
            float soleY = Vector3.Dot(modelRoot.position, up);
            if (FootL.Valid || FootR.Valid)
            {
                float ankleY = FootL.Valid && FootR.Valid
                    ? 0.5f * (Vector3.Dot(FootL.Transform.position, up) + Vector3.Dot(FootR.Transform.position, up))
                    : Vector3.Dot((FootL.Valid ? FootL.Transform : FootR.Transform).position, up);
                float ankleDrop = 0.085f * Mathf.Clamp((ThighLengthM + ShinLengthM) / 0.84f, 0.6f, 1.5f) / toRootScale;
                soleY = ankleY - ankleDrop;
            }

            Transform hipRef = Hips.Valid ? Hips.Transform : (ThighL.Valid ? ThighL.Transform : null);
            if (hipRef != null)
            {
                float hipH = (Vector3.Dot(hipRef.position, up) - soleY) * toRootScale;
                if (hipH > 0.35f && hipH < 1.8f)
                    HipHeightAboveSolesM = hipH;
            }
            else
            {
                HipHeightAboveSolesM = ThighLengthM + ShinLengthM + 0.08f;
            }

            Transform chestRef = Spine2.Valid ? Spine2.Transform : (Neck.Valid ? Neck.Transform : Spine1.Transform);
            if (chestRef != null)
            {
                float chestH = (Vector3.Dot(chestRef.position, up) - soleY) * toRootScale;
                if (chestH > 0.55f && chestH < 2.2f)
                    ChestHeightAboveSolesM = chestH;
            }
            else
            {
                ChestHeightAboveSolesM = HipHeightAboveSolesM + 0.32f;
            }
        }

        private static void NormalizeArmStanceIfPosed(Transform modelRoot, float side, Transform upper, Transform lower)
        {
            if (upper == null || lower == null) return;
            Vector3 seg = lower.position - upper.position;
            if (seg.sqrMagnitude < 1e-5f) return;

            Vector3 idealUpper = (modelRoot.right * (side * 0.17f) - modelRoot.up * 0.985f).normalized;
            float angle = Vector3.Angle(seg.normalized, idealUpper);
            if (angle > 26f)
            {
                upper.rotation = Quaternion.FromToRotation(seg.normalized, idealUpper) * upper.rotation;
            }

            if (lower.childCount > 0)
            {
                Transform hand = FindFirst(lower, side > 0f ? "Hand_R" : "Hand_L") ?? lower.GetChild(0);
                Vector3 foreSeg = hand.position - lower.position;
                if (foreSeg.sqrMagnitude > 1e-5f)
                {
                    Vector3 idealFore = (modelRoot.right * (side * 0.13f) - modelRoot.up * 0.975f + modelRoot.forward * 0.16f).normalized;
                    if (Vector3.Angle(foreSeg.normalized, idealFore) > 32f)
                        lower.rotation = Quaternion.FromToRotation(foreSeg.normalized, idealFore) * lower.rotation;
                }
            }
        }

        private static CalibratedBone MakeBone(Transform t, Quaternion invModel)
        {
            if (t == null) return default;
            Quaternion bindModel = invModel * t.rotation;
            return new CalibratedBone
            {
                Transform = t,
                BindLocalRot = t.localRotation,
                BoneToModelRot = bindModel,
                ModelToBoneRot = Quaternion.Inverse(bindModel),
            };
        }

        private static Transform FindFirst(Transform root, params string[] names)
        {
            if (root == null || names == null) return null;
            for (int i = 0; i < names.Length; i++)
            {
                Transform found = FindExact(root, names[i]);
                if (found != null) return found;
            }
            return null;
        }

        private static Transform FindExact(Transform root, string name)
        {
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindExact(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }
    }
}
