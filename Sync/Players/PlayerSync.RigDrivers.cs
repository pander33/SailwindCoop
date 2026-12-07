using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        private sealed class AvatarPoseDriver : MonoBehaviour
        {
            public Transform Spine;
            public Transform Chest;
            public Transform Neck;
            public Transform Head;
            public float TargetPitch;
            public float TargetYaw;
            public float TargetDrunk;
            public float TargetChartLean;
            public float VoicePitch;
            public float VoiceRoll;
            public float VoiceYaw;
            public float PhaseOffset;

            private bool _ready;
            private float _drunk;
            private float _chartLean;

            public void CaptureBase()
            {
                _ready = Spine != null || Chest != null || Neck != null || Head != null;
            }

            public bool TryResolveHumanoid(Animator animator)
            {
                if (animator == null || !animator.isHuman) return false;
                bool added = false;
                try
                {
                    if (Head == null) { Head = animator.GetBoneTransform(HumanBodyBones.Head); added |= Head != null; }
                    if (Neck == null) { Neck = animator.GetBoneTransform(HumanBodyBones.Neck); added |= Neck != null; }
                    if (Spine == null) { Spine = animator.GetBoneTransform(HumanBodyBones.Spine); added |= Spine != null; }
                    if (Chest == null)
                    {
                        Chest = animator.GetBoneTransform(HumanBodyBones.Chest) ?? animator.GetBoneTransform(HumanBodyBones.UpperChest);
                        added |= Chest != null;
                    }
                }
                catch { }
                if (added) CaptureBase();
                return added;
            }

            internal static void ComputeDrunkSway(float drunk, float phaseOffset, out float roll, out float pitch, out float yaw)
            {
                if (drunk <= 0.01f)
                {
                    roll = 0f;
                    pitch = 0f;
                    yaw = 0f;
                    return;
                }
                float t = Time.time * 2.1f + phaseOffset;
                roll = (Mathf.Sin(t) + 0.45f * Mathf.Sin(t * 1.7f + 0.8f)) * 5.2f * drunk;
                pitch = Mathf.Sin(t * 0.78f + 1.1f) * 3.8f * drunk;
                yaw = Mathf.Sin(t * 0.55f + 2.3f) * 3.2f * drunk;
            }

            public void Step()
            {
                if (!_ready) return;

                float dt = Mathf.Max(Time.deltaTime > 0f ? Time.deltaTime : Mathf.Min(Time.unscaledDeltaTime, 0.1f), 1e-4f);
                _drunk = Mathf.Lerp(_drunk, TargetDrunk, 1f - Mathf.Exp(-4f * dt));
                _chartLean = Mathf.Lerp(_chartLean, TargetChartLean, 1f - Mathf.Exp(-8f * dt));

                Transform root = transform.parent != null ? transform.parent : transform;
                if (_chartLean > 0.005f)
                {
                    if (Spine != null) Spine.Rotate(root.right, 10f * _chartLean, Space.World);
                    if (Chest != null) Chest.Rotate(root.right, 8f * _chartLean, Space.World);
                }
                if (_drunk > 0.01f)
                {
                    ComputeDrunkSway(_drunk, PhaseOffset, out float swayRoll, out float swayPitch, out float swayYaw);
                    if (Spine != null)
                    {
                        Spine.Rotate(root.forward, swayRoll * 0.55f, Space.World);
                        Spine.Rotate(root.right, swayPitch * 0.55f, Space.World);
                        Spine.Rotate(root.up, swayYaw * 0.50f, Space.World);
                    }
                    if (Chest != null)
                    {
                        Chest.Rotate(root.forward, swayRoll * 0.45f, Space.World);
                        Chest.Rotate(root.right, swayPitch * 0.45f, Space.World);
                        Chest.Rotate(root.up, swayYaw * 0.50f, Space.World);
                    }
                    if (Head != null)
                        Head.Rotate(root.forward, -swayRoll * 0.25f, Space.World);
                }

                float yaw = Mathf.Clamp(TargetYaw, -75f, 75f);
                if (Mathf.Abs(yaw) > 0.1f)
                {
                    Vector3 up = root.up;
                    if (Spine != null) Spine.Rotate(up, yaw * 0.20f, Space.World);
                    if (Chest != null) Chest.Rotate(up, yaw * 0.25f, Space.World);
                    if (Neck != null) Neck.Rotate(up, yaw * 0.35f, Space.World);
                    if (Head != null) Head.Rotate(up, yaw * 0.20f, Space.World);
                }

                float pitch = Mathf.Clamp(TargetPitch, -35f, 45f);
                if (Spine != null) Spine.localRotation = Spine.localRotation * Quaternion.Euler(-pitch * 0.25f, 0f, 0f);
                if (Chest != null) Chest.localRotation = Chest.localRotation * Quaternion.Euler(-pitch * 0.35f, 0f, 0f);
                if (Neck != null) Neck.localRotation = Neck.localRotation * Quaternion.Euler(-pitch * 0.20f, 0f, 0f);

                if (Mathf.Abs(VoicePitch) > 0.01f || Mathf.Abs(VoiceRoll) > 0.01f || Mathf.Abs(VoiceYaw) > 0.01f)
                {
                    Quaternion voiceYawRot = Mathf.Abs(yaw) > 0.1f ? Quaternion.AngleAxis(yaw, root.up) : Quaternion.identity;
                    Vector3 voiceRight = voiceYawRot * root.right;
                    Vector3 voiceFwd = voiceYawRot * root.forward;
                    float headShare = Neck != null && Head != null ? 0.65f : 1f;
                    if (Neck != null)
                    {
                        float neckShare = Head != null ? 0.35f : 1f;
                        Neck.Rotate(voiceRight, VoicePitch * neckShare, Space.World);
                        Neck.Rotate(root.up, VoiceYaw * neckShare, Space.World);
                    }
                    if (Head != null)
                    {
                        Head.Rotate(voiceRight, VoicePitch * headShare, Space.World);
                        Head.Rotate(root.up, VoiceYaw * headShare, Space.World);
                        Head.Rotate(voiceFwd, VoiceRoll, Space.World);
                    }
                }
            }
        }

        /// <summary>
        /// Процедурная посадка для Humanoid/bundle аватаров поверх Idle-позы Animator:
        /// опускает таз до высоты опоры и укладывает ноги в позу на палубе или на скамье/борту.
        /// </summary>
        internal sealed class AvatarSitDriver : MonoBehaviour
        {
            private const float SitBlendSec = 0.30f;
            private const float LedgeBlendSec = 0.25f;
            private const float LeanBlendSec = 0.28f;

            public bool TargetSit;
            public bool TargetLedge;
            public SitGeometry.LeanMode TargetLean;
            public Animator SourceAnimator;
            public bool RestoreBind;

            private Transform _hips, _spine, _legL, _legR, _kneeL, _kneeR, _footL, _footR;
            private Transform _armL, _armR, _elbowL, _elbowR;
            private Quaternion _qSpine, _qLegL, _qLegR, _qKneeL, _qKneeR, _qFootL, _qFootR;
            private Quaternion _qArmL, _qArmR, _qElbowL, _qElbowR;
            private bool _resolved;
            private bool _bindCaptured;
            private bool _hadSitPose;
            private int _retries;
            private float _sit;
            private float _ledge;
            private float _leanBack;
            private float _leanRail;
            private float _sitDropLocal = 0.78f;

            public bool BonesResolved => _resolved;

            internal void CollectRigBones(List<Transform> list)
            {
                if (!_resolved || list == null) return;
                AddUniqueBone(list, _spine);
                AddUniqueBone(list, _legL);
                AddUniqueBone(list, _legR);
                AddUniqueBone(list, _kneeL);
                AddUniqueBone(list, _kneeR);
                AddUniqueBone(list, _footL);
                AddUniqueBone(list, _footR);
                AddUniqueBone(list, _armL);
                AddUniqueBone(list, _armR);
                AddUniqueBone(list, _elbowL);
                AddUniqueBone(list, _elbowR);
            }

            private static void AddUniqueBone(List<Transform> list, Transform t)
            {
                if (t != null && !list.Contains(t))
                    list.Add(t);
            }

            public float SitOffsetY => -_sitDropLocal * Mathf.SmoothStep(0f, 1f, _sit)
                                       - 0.04f * Mathf.SmoothStep(0f, 1f, _leanBack)
                                       - 0.06f * Mathf.SmoothStep(0f, 1f, _leanRail);

            public void AdvanceBlend(float dt)
            {
                if (dt <= 0f) dt = 0.0001f;
                _sit = Mathf.MoveTowards(_sit, TargetSit ? 1f : 0f, dt / SitBlendSec);
                _ledge = Mathf.MoveTowards(_ledge, TargetLedge ? 1f : 0f, dt / LedgeBlendSec);
                _leanBack = Mathf.MoveTowards(_leanBack, TargetLean == SitGeometry.LeanMode.Back ? 1f : 0f, dt / LeanBlendSec);
                _leanRail = Mathf.MoveTowards(_leanRail, TargetLean == SitGeometry.LeanMode.Rail ? 1f : 0f, dt / LeanBlendSec);
            }

            public void SnapToTargets()
            {
                _sit = TargetSit ? 1f : 0f;
                _ledge = TargetLedge ? 1f : 0f;
                _leanBack = TargetLean == SitGeometry.LeanMode.Back ? 1f : 0f;
                _leanRail = TargetLean == SitGeometry.LeanMode.Rail ? 1f : 0f;
            }

            internal static float LeanSpinePitch(float lb, float lr) => -11f * lb + 18f * lr;

            internal static void ApplyLeanLimbs(
                Vector3 right,
                float lb,
                float lr,
                Transform legL, Transform legR,
                Transform kneeL, Transform kneeR,
                Transform armL, Transform armR,
                Transform elbowL, Transform elbowR)
            {
                if (lb > 0.001f)
                {
                    if (legL != null) legL.Rotate(right, -6f * lb, Space.World);
                    if (kneeL != null) kneeL.Rotate(right, 10f * lb, Space.World);
                    if (legR != null) legR.Rotate(right, 8f * lb, Space.World);
                    if (kneeR != null) kneeR.Rotate(right, 22f * lb, Space.World);
                    if (armL != null) armL.Rotate(right, 6f * lb, Space.World);
                    if (armR != null) armR.Rotate(right, 6f * lb, Space.World);
                    if (elbowL != null) elbowL.Rotate(right, -18f * lb, Space.World);
                    if (elbowR != null) elbowR.Rotate(right, -18f * lb, Space.World);
                }

                if (lr > 0.001f)
                {
                    if (legL != null) legL.Rotate(right, 8f * lr, Space.World);
                    if (kneeL != null) kneeL.Rotate(right, 12f * lr, Space.World);
                    if (legR != null) legR.Rotate(right, 5f * lr, Space.World);
                    if (kneeR != null) kneeR.Rotate(right, 10f * lr, Space.World);
                    if (armL != null) armL.Rotate(right, -34f * lr, Space.World);
                    if (armR != null) armR.Rotate(right, -34f * lr, Space.World);
                    if (elbowL != null) elbowL.Rotate(right, -55f * lr, Space.World);
                    if (elbowR != null) elbowR.Rotate(right, -55f * lr, Space.World);
                }
            }

            public void Step()
            {
                if (!EnsureBones()) return;
                if (_sit <= 0.001f && _leanBack <= 0.001f && _leanRail <= 0.001f)
                {
                    if (RestoreBind && _bindCaptured && _hadSitPose)
                    {
                        RestoreBindPose();
                        _hadSitPose = false;
                    }
                    return;
                }

                if (RestoreBind && _bindCaptured)
                    RestoreBindPose();
                _hadSitPose = true;

                float s = Mathf.SmoothStep(0f, 1f, _sit);
                float lb = Mathf.SmoothStep(0f, 1f, _leanBack);
                float lr = Mathf.SmoothStep(0f, 1f, _leanRail);
                Vector3 right = transform.right;
                Vector3 up = transform.up;

                if (s > 0.001f)
                {
                    float leftPitch = Mathf.Lerp(-94f, -88f, _ledge) * s;
                    float rightPitch = Mathf.Lerp(-126f, -88f, _ledge) * s;
                    float leftYaw = Mathf.Lerp(-16f, -7f, _ledge) * s;
                    float rightYaw = Mathf.Lerp(18f, 7f, _ledge) * s;
                    float leftKnee = Mathf.Lerp(12f, 92f, _ledge) * s;
                    float rightKnee = Mathf.Lerp(82f, 92f, _ledge) * s;
                    float leftFoot = Mathf.Lerp(-10f, 12f, _ledge) * s;
                    float rightFoot = Mathf.Lerp(44f, 12f, _ledge) * s;

                    ApplyLeg(_legL, _kneeL, _footL, right, up, leftPitch, leftYaw, leftKnee, leftFoot);
                    ApplyLeg(_legR, _kneeR, _footR, right, up, rightPitch, rightYaw, rightKnee, rightFoot);

                    if (_armL != null) _armL.Rotate(right, -22f * s, Space.World);
                    if (_armR != null) _armR.Rotate(right, -22f * s, Space.World);
                    if (_elbowL != null) _elbowL.Rotate(right, -32f * s, Space.World);
                    if (_elbowR != null) _elbowR.Rotate(right, -32f * s, Space.World);
                }

                ApplyLeanLimbs(right, lb, lr, _legL, _legR, _kneeL, _kneeR, _armL, _armR, _elbowL, _elbowR);

                if (_spine != null)
                    _spine.Rotate(right, Mathf.Lerp(-7f, -3f, _ledge) * s + LeanSpinePitch(lb, lr), Space.World);
            }

            private void RestoreBindPose()
            {
                if (_spine != null) _spine.localRotation = _qSpine;
                if (_legL != null) _legL.localRotation = _qLegL;
                if (_legR != null) _legR.localRotation = _qLegR;
                if (_kneeL != null) _kneeL.localRotation = _qKneeL;
                if (_kneeR != null) _kneeR.localRotation = _qKneeR;
                if (_footL != null) _footL.localRotation = _qFootL;
                if (_footR != null) _footR.localRotation = _qFootR;
                if (_armL != null) _armL.localRotation = _qArmL;
                if (_armR != null) _armR.localRotation = _qArmR;
                if (_elbowL != null) _elbowL.localRotation = _qElbowL;
                if (_elbowR != null) _elbowR.localRotation = _qElbowR;
            }

            private static void ApplyLeg(
                Transform thigh, Transform knee, Transform foot,
                Vector3 right, Vector3 up,
                float thighPitch, float thighYaw, float kneeBend, float footPitch)
            {
                if (thigh != null)
                {
                    thigh.Rotate(right, thighPitch, Space.World);
                    if (Mathf.Abs(thighYaw) > 0.01f)
                        thigh.Rotate(up, thighYaw, Space.World);
                }
                Vector3 axis = Mathf.Abs(thighYaw) > 0.01f
                    ? Quaternion.AngleAxis(thighYaw, up) * right
                    : right;
                if (knee != null) knee.Rotate(axis, kneeBend, Space.World);
                if (foot != null && Mathf.Abs(footPitch) > 0.01f) foot.Rotate(axis, footPitch, Space.World);
            }

            internal bool EnsureBones()
            {
                if (_resolved) return true;
                if (_retries >= 30) return false;
                _retries++;

                bool human = SourceAnimator != null && SourceAnimator.isHuman;
                if (human)
                {
                    _hips = SourceAnimator.GetBoneTransform(HumanBodyBones.Hips);
                    _spine = SourceAnimator.GetBoneTransform(HumanBodyBones.Spine);
                    _legL = SourceAnimator.GetBoneTransform(HumanBodyBones.LeftUpperLeg);
                    _legR = SourceAnimator.GetBoneTransform(HumanBodyBones.RightUpperLeg);
                    _kneeL = SourceAnimator.GetBoneTransform(HumanBodyBones.LeftLowerLeg);
                    _kneeR = SourceAnimator.GetBoneTransform(HumanBodyBones.RightLowerLeg);
                    _footL = SourceAnimator.GetBoneTransform(HumanBodyBones.LeftFoot);
                    _footR = SourceAnimator.GetBoneTransform(HumanBodyBones.RightFoot);
                    _armL = SourceAnimator.GetBoneTransform(HumanBodyBones.LeftUpperArm);
                    _armR = SourceAnimator.GetBoneTransform(HumanBodyBones.RightUpperArm);
                    _elbowL = SourceAnimator.GetBoneTransform(HumanBodyBones.LeftLowerArm);
                    _elbowR = SourceAnimator.GetBoneTransform(HumanBodyBones.RightLowerArm);
                }

                if (_hips == null) _hips = FindFirst(transform, "Hips", "Pelvis", "mixamorig:Hips");
                if (_spine == null) _spine = FindFirst(transform, "Spine_01", "Spine", "mixamorig:Spine");
                if (_legL == null) _legL = FindFirst(transform, "UpperLeg_L", "mixamorig:LeftUpLeg", "LeftUpLeg", "Thigh_L");
                if (_legR == null) _legR = FindFirst(transform, "UpperLeg_R", "mixamorig:RightUpLeg", "RightUpLeg", "Thigh_R");
                if (_kneeL == null) _kneeL = FindFirst(transform, "LowerLeg_L", "mixamorig:LeftLeg", "LeftLeg", "Shin_L");
                if (_kneeR == null) _kneeR = FindFirst(transform, "LowerLeg_R", "mixamorig:RightLeg", "RightLeg", "Shin_R");
                if (_footL == null) _footL = FindFirst(transform, "Foot_L", "mixamorig:LeftFoot", "LeftFoot");
                if (_footR == null) _footR = FindFirst(transform, "Foot_R", "mixamorig:RightFoot", "RightFoot");
                if (_armL == null) _armL = FindFirst(transform, "Shoulder_L", "mixamorig:LeftArm", "LeftArm");
                if (_armR == null) _armR = FindFirst(transform, "Shoulder_R", "mixamorig:RightArm", "RightArm");
                if (_elbowL == null) _elbowL = FindFirst(transform, "Elbow_L", "mixamorig:LeftForeArm", "LeftForeArm");
                if (_elbowR == null) _elbowR = FindFirst(transform, "Elbow_R", "mixamorig:RightForeArm", "RightForeArm");

                if (_legL == null || _legR == null) return false;

                MeasureSitDrop();
                if (RestoreBind && !_bindCaptured)
                {
                    if (_spine != null) _qSpine = _spine.localRotation;
                    if (_legL != null) _qLegL = _legL.localRotation;
                    if (_legR != null) _qLegR = _legR.localRotation;
                    if (_kneeL != null) _qKneeL = _kneeL.localRotation;
                    if (_kneeR != null) _qKneeR = _kneeR.localRotation;
                    if (_footL != null) _qFootL = _footL.localRotation;
                    if (_footR != null) _qFootR = _footR.localRotation;
                    if (_armL != null) _qArmL = _armL.localRotation;
                    if (_armR != null) _qArmR = _armR.localRotation;
                    if (_elbowL != null) _qElbowL = _elbowL.localRotation;
                    if (_elbowR != null) _qElbowR = _elbowR.localRotation;
                    _bindCaptured = true;
                }
                _resolved = true;
                return true;
            }

            private void MeasureSitDrop()
            {
                Transform root = transform.parent != null ? transform.parent : transform;
                float hipWorld = 0f;
                int legMeasures = 0;
                if (_legL != null && _kneeL != null && _footL != null)
                {
                    hipWorld += Vector3.Distance(_legL.position, _kneeL.position) +
                                Vector3.Distance(_kneeL.position, _footL.position) + 0.08f * root.lossyScale.y;
                    legMeasures++;
                }
                if (_legR != null && _kneeR != null && _footR != null)
                {
                    hipWorld += Vector3.Distance(_legR.position, _kneeR.position) +
                                Vector3.Distance(_kneeR.position, _footR.position) + 0.08f * root.lossyScale.y;
                    legMeasures++;
                }
                if (legMeasures > 0)
                    hipWorld /= legMeasures;
                else if (_hips != null)
                    hipWorld = Vector3.Dot(_hips.position - transform.position, root.up);
                else if (_legL != null && _kneeL != null)
                    hipWorld = 2f * Vector3.Distance(_legL.position, _kneeL.position);

                float dropWorld = SitGeometry.ComputeSitDrop(hipWorld);
                if (transform.parent != null)
                {
                    float localDrop = transform.parent.InverseTransformVector(root.up * dropWorld).magnitude;
                    if (localDrop > 0.2f && localDrop < 2f) _sitDropLocal = localDrop;
                }
                else
                {
                    _sitDropLocal = dropWorld;
                }
            }

            private static Transform FindFirst(Transform root, params string[] names)
            {
                for (int i = 0; i < names.Length; i++)
                {
                    Transform found = FindBoneRecursive(root, names[i]);
                    if (found != null) return found;
                }
                return null;
            }

            private static Transform FindBoneRecursive(Transform root, string name)
            {
                if (root == null) return null;
                if (root.name == name) return root;
                for (int i = 0; i < root.childCount; i++)
                {
                    Transform found = FindBoneRecursive(root.GetChild(i), name);
                    if (found != null) return found;
                }
                return null;
            }
        }

        /// <summary>
        /// Процедурная походка/дыхание для NPC-скина: у игровых NPC нет Animator-контроллера,
        /// поэтому кости качаются синусоидой вручную:
        /// каждый кадр кость сбрасывается в bind-позу и добавляется качание; ноги/руки —
        /// противофазой по фазе шага, позвоночник — медленное «дыхание». Имена костей — Synty-риг.
        /// </summary>
        internal sealed class NpcLocomotionDriver : MonoBehaviour
        {
            /// <summary>Желаемая скорость походки, м/с (0 = стоим). Задаёт PlayerSync каждый кадр.</summary>
            public float TargetSpeedMps;
            public float TargetCrouch;
            public float TargetSit;
            public float TargetSitLedge;
            public float TargetLeanBack;
            public float TargetLeanRail;
            public float TargetChartLean;
            public float TargetDrunk;
            public float PhaseOffset;
            public float TargetTurn;
            public float TargetPitch;
            public float TargetYaw;
            public float VoicePitch;
            public float VoiceRoll;
            public float VoiceYaw;
            public bool Ready { get; private set; }

            private float _speed;
            private float _phase;
            private float _crouch, _sit, _sitLedge, _leanBack, _leanRail, _chartLean, _drunk, _turn, _pitch, _yaw;
            private Transform _neck, _head;
            private Quaternion _qNeck, _qHead;
            private float _crouchDepthY;
            public float CrouchOffsetY => -_crouchDepthY * (1f - Mathf.Cos(60f * Mathf.Deg2Rad * (_crouch * (1f - Mathf.Clamp01(_sit + _leanBack + _leanRail)))));
            public float SitOffsetY => -_crouchDepthY * 0.88f * Mathf.SmoothStep(0f, 1f, _sit)
                                       - 0.04f * Mathf.SmoothStep(0f, 1f, _leanBack)
                                       - 0.06f * Mathf.SmoothStep(0f, 1f, _leanRail);
            private Transform _spine, _legL, _legR, _kneeL, _kneeR, _footL, _footR, _armL, _armR, _elbowL, _elbowR;
            private Quaternion _qSpine, _qLegL, _qLegR, _qKneeL, _qKneeR, _qFootL, _qFootR, _qArmL, _qArmR, _qElbowL, _qElbowR;

            public void Setup()
            {
                _spine = Find(transform, "Spine_01");
                _neck = Find(transform, "Neck");
                _head = Find(transform, "Head");
                _legL = Find(transform, "UpperLeg_L"); _legR = Find(transform, "UpperLeg_R");
                _kneeL = Find(transform, "LowerLeg_L"); _kneeR = Find(transform, "LowerLeg_R");
                _footL = Find(transform, "Foot_L"); _footR = Find(transform, "Foot_R");
                _armL = Find(transform, "Shoulder_L"); _armR = Find(transform, "Shoulder_R");
                _elbowL = Find(transform, "Elbow_L"); _elbowR = Find(transform, "Elbow_R");
                if (_legL != null && _legR != null && _kneeL != null && _kneeR != null)
                {
                    float thighLength = (Vector3.Distance(_legL.position, _kneeL.position) +
                        Vector3.Distance(_legR.position, _kneeR.position)) * 0.5f;
                    _crouchDepthY = transform.parent.InverseTransformVector(transform.up * (2f * thighLength)).magnitude;
                }

                if (_spine != null) _qSpine = _spine.localRotation;
                if (_neck != null) _qNeck = _neck.localRotation;
                if (_head != null) _qHead = _head.localRotation;
                if (_legL != null) _qLegL = _legL.localRotation;
                if (_legR != null) _qLegR = _legR.localRotation;
                if (_kneeL != null) _qKneeL = _kneeL.localRotation;
                if (_kneeR != null) _qKneeR = _kneeR.localRotation;
                if (_footL != null) _qFootL = _footL.localRotation;
                if (_footR != null) _qFootR = _footR.localRotation;
                if (_armL != null) _qArmL = _armL.localRotation;
                if (_armR != null) _qArmR = _armR.localRotation;
                if (_elbowL != null) _qElbowL = _elbowL.localRotation;
                if (_elbowR != null) _qElbowR = _elbowR.localRotation;

                Ready = _legL != null && _legR != null; // минимум для походки — ноги
            }

            public void SnapToTargets()
            {
                _speed = TargetSpeedMps;
                _crouch = TargetCrouch;
                _sit = TargetSit;
                _sitLedge = TargetSitLedge;
                _leanBack = TargetLeanBack;
                _leanRail = TargetLeanRail;
                _chartLean = TargetChartLean;
                _drunk = TargetDrunk;
                _turn = TargetTurn;
                _pitch = TargetPitch;
                _yaw = TargetYaw;
            }

            public void Step()
            {
                if (!Ready) return;

                const float WalkFullSpeed = 1.4f;  // м/с полной амплитуды шага
                const float StrideRadPerM = 4.2f;  // фаза шага на метр пути (каденс)
                const float LegAmp = 28f;          // размах бедра, град
                const float KneeAmp = 40f;         // сгиб колена (однонаправленный), град
                const float KneePhase = 1.1f;      // сдвиг сгиба колена внутри шага, рад
                const float ArmAmp = 22f;          // размах руки, град
                const float ElbowAmp = 16f;        // сгиб локтя, град
                const float BreatheAmp = 2.2f;     // «дыхание» позвоночника, град
                const float BreatheHz = 0.22f;     // вдохов в секунду

                float dt = Mathf.Max(Time.deltaTime, 1e-4f);
                float poseDt = Mathf.Max(Time.deltaTime > 0f ? Time.deltaTime : Mathf.Min(Time.unscaledDeltaTime, 0.1f), 1e-4f);
                _speed = Mathf.Lerp(_speed, TargetSpeedMps, 1f - Mathf.Exp(-8f * dt));
                float poseBlend = 1f - Mathf.Exp(-10f * poseDt);
                _crouch = Mathf.Lerp(_crouch, TargetCrouch, poseBlend);
                _sit = Mathf.Lerp(_sit, TargetSit, poseBlend);
                _sitLedge = Mathf.Lerp(_sitLedge, TargetSitLedge, poseBlend);
                _leanBack = Mathf.Lerp(_leanBack, TargetLeanBack, poseBlend);
                _leanRail = Mathf.Lerp(_leanRail, TargetLeanRail, poseBlend);
                _chartLean = Mathf.Lerp(_chartLean, TargetChartLean, poseBlend);
                _drunk = Mathf.Lerp(_drunk, TargetDrunk, 1f - Mathf.Exp(-4f * poseDt));
                _turn = Mathf.Lerp(_turn, TargetTurn, poseBlend);
                _pitch = Mathf.Lerp(_pitch, TargetPitch, poseBlend);
                _yaw = Mathf.Lerp(_yaw, TargetYaw, poseBlend);
                float poseSuppression = Mathf.Clamp01(_sit + _leanBack + _leanRail);
                float blend = Mathf.Clamp01(_speed / WalkFullSpeed) * (1f - poseSuppression);
                // Ограничиваем каденс бега; реальная скорость остаётся независимой от хода лодки.
                _phase = Mathf.Repeat(_phase + Mathf.Min(_speed, 3.5f) * StrideRadPerM * dt, 2f * Mathf.PI);
                float crouchEff = _crouch * (1f - poseSuppression);
                float sitSmooth = Mathf.SmoothStep(0f, 1f, _sit);
                float lb = Mathf.SmoothStep(0f, 1f, _leanBack);
                float lr = Mathf.SmoothStep(0f, 1f, _leanRail);
                float stride = blend * Mathf.Lerp(1f, 0.55f, crouchEff);

                float s = Mathf.Sin(_phase);
                float sOpp = Mathf.Sin(_phase + Mathf.PI);

                Swing(_legL, _qLegL, Vector3.up, 0f);
                Swing(_legR, _qLegR, Vector3.up, 0f);
                _legL.Rotate(transform.right, LegAmp * stride * s, Space.World);
                _legR.Rotate(transform.right, LegAmp * stride * sOpp, Space.World);
                Swing(_kneeL, _qKneeL, Vector3.back, 0f);
                Swing(_kneeR, _qKneeR, Vector3.back, 0f);
                if (_kneeL != null) _kneeL.Rotate(transform.right, KneeAmp * stride * Mathf.Max(0f, Mathf.Sin(_phase + KneePhase)), Space.World);
                if (_kneeR != null) _kneeR.Rotate(transform.right, KneeAmp * stride * Mathf.Max(0f, Mathf.Sin(_phase + Mathf.PI + KneePhase)), Space.World);
                if (_footL != null) _footL.localRotation = _qFootL;
                if (_footR != null) _footR.localRotation = _qFootR;

                // Сгибаем в сагиттальной плоскости модели, независимо от локальных осей Synty.
                float leftPitch = Mathf.Lerp(-94f, -88f, _sitLedge) * sitSmooth;
                float rightPitch = Mathf.Lerp(-126f, -88f, _sitLedge) * sitSmooth;
                float leftYaw = Mathf.Lerp(-16f, -7f, _sitLedge) * sitSmooth;
                float rightYaw = Mathf.Lerp(18f, 7f, _sitLedge) * sitSmooth;
                float leftKnee = Mathf.Lerp(12f, 92f, _sitLedge) * sitSmooth;
                float rightKnee = Mathf.Lerp(82f, 92f, _sitLedge) * sitSmooth;
                float leftFoot = Mathf.Lerp(-10f, 12f, _sitLedge) * sitSmooth;
                float rightFoot = Mathf.Lerp(44f, 12f, _sitLedge) * sitSmooth;

                _legL.Rotate(transform.right, -60f * crouchEff + leftPitch, Space.World);
                _legR.Rotate(transform.right, -60f * crouchEff + rightPitch, Space.World);
                if (Mathf.Abs(leftYaw) > 0.01f) _legL.Rotate(transform.up, leftYaw, Space.World);
                if (Mathf.Abs(rightYaw) > 0.01f) _legR.Rotate(transform.up, rightYaw, Space.World);
                Vector3 axisL = Mathf.Abs(leftYaw) > 0.01f ? Quaternion.AngleAxis(leftYaw, transform.up) * transform.right : transform.right;
                Vector3 axisR = Mathf.Abs(rightYaw) > 0.01f ? Quaternion.AngleAxis(rightYaw, transform.up) * transform.right : transform.right;
                if (_kneeL != null) _kneeL.Rotate(axisL, 120f * crouchEff + leftKnee, Space.World);
                if (_kneeR != null) _kneeR.Rotate(axisR, 120f * crouchEff + rightKnee, Space.World);
                if (_footL != null && Mathf.Abs(leftFoot) > 0.01f) _footL.Rotate(axisL, leftFoot, Space.World);
                if (_footR != null && Mathf.Abs(rightFoot) > 0.01f) _footR.Rotate(axisR, rightFoot, Space.World);

                Swing(_armL, _qArmL, Vector3.down, ArmAmp * blend * sOpp);
                Swing(_armR, _qArmR, Vector3.down, ArmAmp * blend * s);
                Swing(_elbowL, _qElbowL, Vector3.down, ElbowAmp * blend * (0.5f + 0.5f * sOpp));
                Swing(_elbowR, _qElbowR, Vector3.down, ElbowAmp * blend * (0.5f + 0.5f * s));
                if (sitSmooth > 0.001f)
                {
                    if (_armL != null) _armL.Rotate(transform.right, -22f * sitSmooth, Space.World);
                    if (_armR != null) _armR.Rotate(transform.right, -22f * sitSmooth, Space.World);
                    if (_elbowL != null) _elbowL.Rotate(transform.right, -32f * sitSmooth, Space.World);
                    if (_elbowR != null) _elbowR.Rotate(transform.right, -32f * sitSmooth, Space.World);
                }
                AvatarSitDriver.ApplyLeanLimbs(transform.right, lb, lr, _legL, _legR, _kneeL, _kneeR, _armL, _armR, _elbowL, _elbowR);

                AvatarPoseDriver.ComputeDrunkSway(_drunk, PhaseOffset, out float swayRoll, out float swayPitch, out float swayYaw);
                Swing(_spine, _qSpine, Vector3.forward, Mathf.Sin(Time.time * BreatheHz * 2f * Mathf.PI) * BreatheAmp);
                // Оси модели, а не локальные оси костей: у Synty они различаются.
                if (_spine != null)
                {
                    _spine.Rotate(transform.right, 15f * crouchEff + Mathf.Lerp(-7f, -3f, _sitLedge) * sitSmooth + AvatarSitDriver.LeanSpinePitch(lb, lr) + 18f * _chartLean + swayPitch - _pitch * 0.25f, Space.World);
                    _spine.Rotate(transform.up, _turn * 8f + _yaw * 0.2f + swayYaw, Space.World);
                    if (Mathf.Abs(swayRoll) > 0.01f) _spine.Rotate(transform.forward, swayRoll, Space.World);
                }
                Swing(_neck, _qNeck, Vector3.up, 0f);
                if (_neck != null)
                {
                    bool inheritsLean = _spine != null && _neck.IsChildOf(_spine);
                    _neck.Rotate(transform.right, -_pitch * 0.35f - (inheritsLean ? 15f * crouchEff : 0f), Space.World);
                    _neck.Rotate(transform.up, _yaw * 0.4f, Space.World);
                }
                Swing(_head, _qHead, Vector3.up, 0f);
                if (_head != null)
                {
                    bool inheritsLean = _spine != null && _head.IsChildOf(_spine);
                    bool inheritsCorrection = _neck != null && _head.IsChildOf(_neck) && _spine != null && _neck.IsChildOf(_spine);
                    _head.Rotate(transform.right, -_pitch * 0.4f - (inheritsLean && !inheritsCorrection ? 15f * crouchEff : 0f), Space.World);
                    _head.Rotate(transform.up, _yaw * 0.4f, Space.World);
                    if (Mathf.Abs(swayRoll) > 0.01f) _head.Rotate(transform.forward, -swayRoll * 0.25f, Space.World);
                }
                if (Mathf.Abs(VoicePitch) > 0.01f || Mathf.Abs(VoiceRoll) > 0.01f || Mathf.Abs(VoiceYaw) > 0.01f)
                {
                    float totalHeadYaw = _turn * 8f + _yaw + swayYaw;
                    Quaternion voiceYawRot = Mathf.Abs(totalHeadYaw) > 0.1f ? Quaternion.AngleAxis(totalHeadYaw, transform.up) : Quaternion.identity;
                    Vector3 voiceRight = voiceYawRot * transform.right;
                    Vector3 voiceFwd = voiceYawRot * transform.forward;
                    if (_neck != null)
                    {
                        float neckShare = _head != null ? 0.35f : 1f;
                        _neck.Rotate(voiceRight, VoicePitch * neckShare, Space.World);
                        _neck.Rotate(transform.up, VoiceYaw * neckShare, Space.World);
                    }
                    if (_head != null)
                    {
                        float headShare = _neck != null ? 0.65f : 1f;
                        _head.Rotate(voiceRight, VoicePitch * headShare, Space.World);
                        _head.Rotate(transform.up, VoiceYaw * headShare, Space.World);
                        _head.Rotate(voiceFwd, VoiceRoll, Space.World);
                    }
                }
            }

            private static void Swing(Transform t, Quaternion bind, Vector3 axis, float deg)
            {
                if (t == null) return;
                t.localRotation = bind; // сброс в bind-позу, затем добавка — без накопления
                t.Rotate(axis, deg, Space.Self);
            }

            private static Transform Find(Transform root, string name)
            {
                if (root.name == name) return root;
                for (int i = 0; i < root.childCount; i++)
                {
                    var r = Find(root.GetChild(i), name);
                    if (r != null) return r;
                }
                return null;
            }
        }

        private sealed class AvatarVisualOffsetDriver : MonoBehaviour
        {
            public float OffsetY;
            public NpcLocomotionDriver NpcLoco;
            public AvatarSitDriver SitDriver;

            // Лёжа: точка головы и направление к ногам в кадре корня аватара. «Верх» — палуба
            // лодки, на которой лежит игрок, или мир (LieUp == null).
            public bool Lying;
            public bool Sitting;
            public SitGeometry.LeanMode LeanMode;
            public Vector3 LieHead, LieDir;
            public Transform LieUp;

            private const float LieBlendSeconds = 0.6f;
            private const float SitBlendSeconds = 0.30f;
            /// <summary>Насколько центр головы ниже глаз лежащего игрока, м.</summary>
            private const float LieDrop = 0.1f;
            private float _lie;               // 0 — стоит, 1 — лежит
            private float _sitBlend;
            private float _leanBackBlend;
            private float _leanRailBlend;
            private float _headHeight = -1f;  // от пивота модели до головы вдоль её оси, м

            public bool IsStandingUpright =>
                !Lying && !Sitting &&
                _lie <= 0.001f && _sitBlend <= 0.001f &&
                _leanBackBlend <= 0.001f && _leanRailBlend <= 0.001f &&
                (NpcLoco == null || (Mathf.Abs(NpcLoco.CrouchOffsetY) <= 0.005f && Mathf.Abs(NpcLoco.SitOffsetY) <= 0.005f));

            public void SnapToTargets()
            {
                bool activePose = Sitting && !Lying;
                _sitBlend = activePose && LeanMode == SitGeometry.LeanMode.None ? 1f : 0f;
                _leanBackBlend = activePose && LeanMode == SitGeometry.LeanMode.Back ? 1f : 0f;
                _leanRailBlend = activePose && LeanMode == SitGeometry.LeanMode.Rail ? 1f : 0f;
                _lie = Lying ? 1f : 0f;
                if (SitDriver != null) SitDriver.SnapToTargets();
            }

            public void Step()
            {
                bool activePose = Sitting && !Lying;
                _sitBlend = Mathf.MoveTowards(_sitBlend, activePose && LeanMode == SitGeometry.LeanMode.None ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                _leanBackBlend = Mathf.MoveTowards(_leanBackBlend, activePose && LeanMode == SitGeometry.LeanMode.Back ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                _leanRailBlend = Mathf.MoveTowards(_leanRailBlend, activePose && LeanMode == SitGeometry.LeanMode.Rail ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                if (SitDriver != null) SitDriver.AdvanceBlend(Time.unscaledDeltaTime);
                float sitY = NpcLoco != null
                    ? NpcLoco.SitOffsetY
                    : (SitDriver != null
                        ? SitDriver.SitOffsetY
                        : -0.78f * Mathf.SmoothStep(0f, 1f, _sitBlend)
                          - 0.04f * Mathf.SmoothStep(0f, 1f, _leanBackBlend)
                          - 0.06f * Mathf.SmoothStep(0f, 1f, _leanRailBlend));
                transform.localPosition = new Vector3(0f, OffsetY + (NpcLoco != null ? NpcLoco.CrouchOffsetY : 0f) + sitY, 0f);
                transform.localRotation = Quaternion.identity;

                _lie = Mathf.MoveTowards(_lie, Lying ? 1f : 0f, Time.unscaledDeltaTime / LieBlendSeconds);
                Transform root = transform.parent;
                if (_lie <= 0f || root == null) return;
                // Модель только что поставлена стоя — рост меряется в этой позе, один раз.
                if (_headHeight < 0f) _headHeight = MeasureHeadHeight();

                Vector3 up = LieUp != null ? LieUp.up : Vector3.up;
                Vector3 feet = Vector3.ProjectOnPlane(root.rotation * LieDir, up);
                if (feet.sqrMagnitude < 1e-4f) feet = Vector3.ProjectOnPlane(root.forward, up);
                if (feet.sqrMagnitude < 1e-4f) return;
                feet.Normalize();

                // На спине: лицо вверх, макушка — против направления к ногам.
                Quaternion rot = Quaternion.LookRotation(up, -feet);
                Vector3 head = root.position + root.rotation * LieHead;
                Vector3 pos = head - up * LieDrop + feet * _headHeight;
                float t = Mathf.SmoothStep(0f, 1f, _lie);
                transform.position = Vector3.Lerp(transform.position, pos, t);
                transform.rotation = Quaternion.Slerp(transform.rotation, rot, t);
            }

            private float MeasureHeadHeight()
            {
                Transform head = null;
                try
                {
                    var animator = GetComponentInChildren<Animator>();
                    if (animator != null && animator.isHuman) head = animator.GetBoneTransform(HumanBodyBones.Head);
                }
                catch { head = null; }
                if (head == null) head = FindBone(transform, "Head");
                float height = head != null ? Vector3.Dot(head.position - transform.position, transform.up) : 0f;
                return height > 0.3f ? height : 1.5f * transform.lossyScale.y;
            }

            private static Transform FindBone(Transform root, string name)
            {
                if (root.name == name) return root;
                for (int i = 0; i < root.childCount; i++)
                {
                    Transform found = FindBone(root.GetChild(i), name);
                    if (found != null) return found;
                }
                return null;
            }
        }

        /// <summary>
        /// Единственный LateUpdate аватара. Порядок шагов важен и поэтому задан явно, а не оставлен
        /// порядку компонентов: положение модели → кости походки/взгляда → IK рук поверх них.
        /// </summary>
        [DefaultExecutionOrder(100)]
        private sealed class AvatarRigDriver : MonoBehaviour
        {
            public AvatarVisualOffsetDriver Offset;
            public NpcLocomotionDriver Loco;
            public AvatarSitDriver Sit;
            public AvatarPoseDriver Pose;
            public AvatarArmIk Ik;               // null, пока у модели не найдены кости рук

            public uint NetId;
            public AvatarBodyEffects BodyEffects;
            public Transform HeadTransform;
            public Quaternion HeadWorldRot = Quaternion.identity;
            public bool Lying;
            public bool EmoteActive;

            // Humanoid-кости Animator отдаёт только после своей инициализации, а аватар создаётся
            // в том же кадре, что и модель. Поэтому поиск повторяется несколько кадров.
            public Transform IkRoot;
            public Animator IkAnimator;
            public int IkRetryFrames;
            public int PoseRetryFrames;

            private static readonly List<Transform> _animCollectScratch = new List<Transform>(16);
            private Transform[] _animBones;
            private Quaternion[] _animPreRots;
            private bool _hasAnimPreRots;
            private bool _hadSitResolved;
            private bool _hadIkResolved;

            private void Update()
            {
                RestoreAnimPreRots();
            }

            public void RestoreAnimPreRots()
            {
                if (!_hasAnimPreRots || _animBones == null) return;
                for (int i = 0; i < _animBones.Length; i++)
                {
                    if (_animBones[i] != null)
                        _animBones[i].localRotation = _animPreRots[i];
                }
                _hasAnimPreRots = false;
            }

            private void LateUpdate()
            {
                if (Ik == null && IkRetryFrames > 0)
                {
                    IkRetryFrames--;
                    Ik = AvatarArmIk.TryCreate(IkRoot, transform, IkAnimator);
                    if (Ik != null)
                    {
                        Ik.RestoreBind = IkAnimator == null && Pose == null;
                        Plugin.Logger.LogInfo("[PlayerSync] Arm bones found after animator init: arms=" + ArmsText(Ik));
                    }
                }
                if (Pose != null && PoseRetryFrames > 0)
                {
                    PoseRetryFrames--;
                    if (Pose.TryResolveHumanoid(IkAnimator))
                    {
                        if (HeadTransform == null && Pose.Head != null)
                            HeadTransform = Pose.Head;
                        _animBones = null;
                        if (Pose.Head != null && Pose.Neck != null && Pose.Spine != null)
                            PoseRetryFrames = 0;
                    }
                }
                if (IkAnimator != null || Pose != null)
                    CaptureAnimPreRots();
                if (Offset != null) Offset.Step();
                if (Loco != null) Loco.Step();
                if (Sit != null) Sit.Step();
                if (Pose != null) Pose.Step();
                if (BodyEffects != null)
                {
                    Transform root = transform.parent != null ? transform.parent : transform;
                    BodyEffects.LateTickHeldItems(NetId, root, HeadTransform, HeadWorldRot, Ik, Lying, EmoteActive);
                }
                if (Ik != null) Ik.Solve();
            }

            private void CaptureAnimPreRots()
            {
                if (Sit != null && !Sit.BonesResolved)
                    Sit.EnsureBones();
                bool sitReady = Sit != null && Sit.BonesResolved;
                bool ikReady = Ik != null;
                if (_animBones == null || sitReady != _hadSitResolved || ikReady != _hadIkResolved)
                {
                    _animCollectScratch.Clear();
                    if (Pose != null)
                    {
                        AddRigBone(Pose.Spine);
                        AddRigBone(Pose.Chest);
                        AddRigBone(Pose.Neck);
                        AddRigBone(Pose.Head);
                    }
                    if (Sit != null)
                        Sit.CollectRigBones(_animCollectScratch);
                    if (Ik != null)
                    {
                        AddRigBone(Ik.RightUpper);
                        AddRigBone(Ik.RightForearm);
                        AddRigBone(Ik.LeftUpper);
                        AddRigBone(Ik.LeftForearm);
                    }
                    _animBones = _animCollectScratch.ToArray();
                    _animPreRots = new Quaternion[_animBones.Length];
                    _animCollectScratch.Clear();
                    _hadSitResolved = sitReady;
                    _hadIkResolved = ikReady;
                }

                for (int i = 0; i < _animBones.Length; i++)
                {
                    if (_animBones[i] != null)
                        _animPreRots[i] = _animBones[i].localRotation;
                }
                _hasAnimPreRots = _animBones.Length > 0;
            }

            private static void AddRigBone(Transform t)
            {
                if (t != null && !_animCollectScratch.Contains(t))
                    _animCollectScratch.Add(t);
            }
        }
    }
}
