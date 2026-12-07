using System.Collections.Generic;
using System.IO;
using System.Reflection;
using SailwindCoop.Avatar;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Voice;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Stage 1 — mutual player presence. Sends this machine's player pose (in real
    /// space) at the snapshot rate, and renders every other player as a smoothed
    /// remote avatar via <see cref="NetTransform"/>. The host relays clients' poses
    /// to other clients so 3+ players already work without a rewrite (F2/F3 spirit).
    /// </summary>
    public sealed class PlayerSync
    {
        private sealed class RemoteAvatar
        {
            public GameObject Go;
            public Transform Body;
            public Transform Head;
            public Animator Animator;
            public AvatarPoseDriver PoseDriver;
            public readonly List<PoseSegment> Poses = new List<PoseSegment>();
            public readonly SupportHistory<PlayerStateMsg> History = new SupportHistory<PlayerStateMsg>(m => m.Tick,
                (a, b) => a.Frame == b.Frame && (a.Frame != CoordFrame.Boat || a.BoatIndex == b.BoatIndex));
            public PoseSegment RenderedPose;
            public int PoseAppliedFrame = -1;
            public readonly PlayerPlaybackClock Playback = new PlayerPlaybackClock();
            public int PlaybackFrame = -1;
            public double PlaybackTick;
            public Quaternion HeadWorldRot = Quaternion.identity;
            public bool HeadDrivenByAnimator;
            public float AnimSpeed;
            public float AnimTurn;
            public float AnimCrouch;
            public float AnimTargetSpeed;
            public float NpcTargetSpeedMps;
            public float AnimTargetTurn;
            public float AnimTargetCrouch;
            public bool AnimMoving;
            public Quaternion LastAnimRot;
            public long LastAnimTick;
            public CoordFrame LastAnimFrame;
            public CoordFrame LastPoseFrame;
            public ushort LastPoseBoatIndex;
            public bool HasPoseFrame;
            public long LastPoseTick;
            public bool WaitingForFirstPose;
            public bool HasAnimSnapshot;
            public bool HasSpeedParam;
            public bool HasTurnParam;
            public bool HasCrouchFloatParam;
            public bool HasCrouchBoolParam;
            public bool HasIsCrouchingParam;
            public float VisualOffsetY;
            public NpcLocomotionDriver NpcLoco;   // procedural gait for NPC-skin avatars (no Animator)
            public bool NpcFitPending;            // one-time feet-on-deck fit awaiting valid bounds
            public AvatarRigDriver Rig;           // owns the arm IK; null on the primitive fallback
            public string AppliedAvatarSignature; // resolved NPC signature currently rendered (for in-place restyle & collision refresh)
            public bool AppliedNpcFemale;
            public bool AppliedNpcLegacy;
            public byte Hands;                    // PlayerStateMsg.HandRight / HandLeft / Lying / Sitting, StepSignal bits
            public readonly AvatarStepAudio Steps = new AvatarStepAudio();
            public readonly AvatarActionAudio ActionAudio = new AvatarActionAudio();
            public float StateAt;                 // Time.unscaledTime of the last PlayerState
            public Vector3 LieHead, LieDir;       // last bed pose, in the frame of the player pose (boat or real)
            public Vector3 HandR, HandL;          // grip points in the avatar root's frame
            public GameObject Coin;               // shown in the hand while the player offers money
            public EmoteId Emote;
            public long EmoteTick;                // host-clock start of the current emote
            public long EmoteVoicedTick;          // start tick of the emote whose shout was played
            public long? PendingEmoteVoiceTick;
            public long EmoteSoundTick;
            public bool Sitting;
            public bool SittingLedge;
            public uint NetId;
            public SitGeometry.LeanMode LeanMode;
            public float Drunk;
            public readonly AvatarBodyEffects BodyEffects = new AvatarBodyEffects();
            public VoiceAvatarVisuals.VoiceVisualState VoiceVisual;
            public AvatarSitDriver SitDriver;
            public Vector3 LastSampleVel;
            public float CheersAt = -99f;
            public Vector3 PlacedZeroLocal;
        }

        private sealed class PoseSegment
        {
            public readonly CoordFrame Frame;
            public readonly ushort BoatIndex;
            public long Start { get; private set; }
            public long LastTick;
            public Transform Boat;
            public readonly NetTransform Net = new NetTransform { SmoothUnderruns = true, RecoverStalledPosition = true };
            public readonly SnapshotBuffer<PlayerStateMsg> Details = new SnapshotBuffer<PlayerStateMsg>(m => m.Tick, 32);

            public PoseSegment(PlayerStateMsg first)
            {
                Frame = first.Frame;
                BoatIndex = first.BoatIndex;
                Start = LastTick = first.Tick;
            }

            public bool Matches(PlayerStateMsg msg) => Frame == msg.Frame && (Frame != CoordFrame.Boat || BoatIndex == msg.BoatIndex);

            public void Push(PlayerStateMsg msg)
            {
                LastTick = System.Math.Max(LastTick, msg.Tick);
                Net.Push(msg.Tick, msg.Pos, msg.Rot, msg.Vel);
                Details.Push(msg);
            }

            public bool Resolve()
            {
                if (Frame != CoordFrame.Boat) return true;
                var boat = BoatLocator.FindByIndex(BoatIndex);
                if (boat == null) return false;
                if (Boat != boat)
                {
                    Boat = boat;
                    Net.ToWorldPos = boat.TransformPoint;
                    Net.ToWorldRot = q => boat.rotation * q;
                    Net.ToWorldOffset = boat.TransformVector;
                }
                return true;
            }
        }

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

        private readonly CoopNet _net;
        private readonly Dictionary<uint, RemoteAvatar> _remotes = new Dictionary<uint, RemoteAvatar>();
        // Local player's own avatar shown only in third-person / detached camera views; kept strictly
        // outside _remotes so crew counts, distances, targeting, and voice origins never include self.
        private RemoteAvatar _localAvatar;
        private string _localAvatarKey;
        private float _localNpcRetryAt;
        private float _localAvatarLastYaw;
        private double _localAvatarLastYawTimeMs;
        private bool _localAvatarHaveYaw;
        private bool _localAvatarVisible;
        private const float LocalAvatarFreeCamShowDist = 0.55f;
        private const float LocalAvatarFreeCamHideDist = 0.45f;
        // Per-file bundle cache so two players can use different avatar*.bundle at the same time.
        private readonly Dictionary<string, AssetBundle> _bundleCache = new Dictionary<string, AssetBundle>();
        private readonly Dictionary<string, GameObject> _prefabCache = new Dictionary<string, GameObject>();
        // netId -> bundle file name the remote player chose (default = avatar.bundle).
        private readonly Dictionary<uint, string> _remoteAvatarFile = new Dictionary<uint, string>();
        // netId -> next retry time (realtime) for players whose NPC skin could not be built yet
        // (no template captured) and who are temporarily shown with the fallback bundle avatar.
        private readonly Dictionary<uint, float> _npcRetryAt = new Dictionary<uint, float>();
        private const float NpcRetrySec = 5f;
        private struct CachedVoiceOrigin
        {
            public Vector3 RealPos;
            public Vector3 LocalPos;
        }
        private readonly Dictionary<uint, CachedVoiceOrigin> _voiceOrigins = new Dictionary<uint, CachedVoiceOrigin>();
        private CachedVoiceOrigin _cachedEars;
        private bool _hasCachedEars;

        // World-frame converters are frame-independent, so one shared instance each is enough. Assigning
        // a method group / lambda per packet would allocate a delegate every time.

        private Transform _localPlayer;
        private PlayerEmbarkerNew _emb;
        private float _embRetryAt;
        private const float EmbRetrySec = 0.5f;

        /// <summary>Frame of the last <c>FindObjectOfType&lt;PlayerEmbarkerNew&gt;</c> scan — the search is
        /// reached several times per frame and must not repeat within one.</summary>
        private int _embScanFrame = -1;

        /// <summary>When <c>GameState.playing</c> last became true, or -1 outside a world.</summary>
        private float _inWorldSince = -1f;

        /// <summary>How long after a world comes up the embarker search runs every frame before it
        /// falls back to <see cref="EmbRetrySec"/> polling.</summary>
        private const float EmbEagerSec = 5f;

        /// <summary>How long the deck latch survives once the player is neither embarked nor seen
        /// standing on the boat (see <see cref="CurrentBoat"/>).</summary>
        private const float LatchStaleSec = 5f;
        private const float StepStateMaxAge = 0.5f;
        private Transform _lastLocalBoat;
        private ushort _lastLocalBoatIndex = BoatLocator.NoBoat;

        /// <summary><see cref="BoatLocator.SetEpoch"/> as of when <see cref="_lastLocalBoatIndex"/> was
        /// resolved. The cached index is only reusable while the boat set has not moved under it.</summary>
        private int _lastLocalBoatEpoch = -1;
        private float _lastLocalBoatSeenAt;
        private float _boatSurfaceValidUntil;
        private bool _dumped;
        private float _sendTimer;
        private Vector3 _lastRealPos;
        private double _lastCaptureTimeMs;
        private bool _haveLast;
        private CoordFrame _lastFrame;
        private Transform _lastFrameBoat;
        private PlayerCrouching _localCrouching;
        private bool _lastLocalCrouch;
        private float _lastLocalCrouchHeight;
        private readonly PlayerStateMsg _outboundPose = new PlayerStateMsg();
        private static readonly RaycastHit[] _surfaceHits = new RaycastHit[128];
        private static readonly int AnimSpeedHash = Animator.StringToHash("Speed");
        private static readonly int AnimTurnHash = Animator.StringToHash("Turn");
        private static readonly int AnimCrouchHash = Animator.StringToHash("Crouch");
        private static readonly int AnimIsCrouchingHash = Animator.StringToHash("IsCrouching");
        private static readonly HarmonyLib.AccessTools.FieldRef<PlayerCrouching, bool> RefCrouching = InitCrouchingRef();
        private static readonly FieldInfo CrouchingField =
            typeof(PlayerCrouching).GetField("crouching", BindingFlags.Instance | BindingFlags.NonPublic);

        private static HarmonyLib.AccessTools.FieldRef<PlayerCrouching, bool> InitCrouchingRef()
        {
            try { return HarmonyLib.AccessTools.FieldRefAccess<PlayerCrouching, bool>("crouching"); }
            catch { return null; }
        }

        public float InterpDelayMs = 100f;
        public int SnapshotHz = 20;

        public int RemoteCount => _remotes.Count;

        /// <summary>The model of a remote player, or null while it has none (not created yet, gone).</summary>
        internal GameObject RemoteAvatarObject(uint netId)
            => _remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null ? a.Go : null;
        internal Transform RemoteAvatarBody(uint netId)
            => _remotes.TryGetValue(netId, out RemoteAvatar a)
                ? (a.Body != null ? a.Body : (a.Go != null ? a.Go.transform : null))
                : null;
        internal GameObject LocalAvatarObject()
            => _localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeInHierarchy
                ? _localAvatar.Go
                : null;
        internal Transform LocalAvatarBody()
            => _localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeInHierarchy
                ? (_localAvatar.Body != null ? _localAvatar.Body : _localAvatar.Go.transform)
                : null;
        public bool LocalPlayerFound => _localPlayer != null;
        public int LocalBoatIndex
        {
            get
            {
                Transform boat = CurrentBoat();
                return boat == null ? BoatLocator.NoBoat : ResolveBoatIndex(boat);
            }
        }

        public int GetLastBoatIndex(uint netId)
        {
            if (netId == _net.MyNetId) return LocalBoatIndex;
            if (!_remotes.TryGetValue(netId, out RemoteAvatar avatar) || !avatar.HasPoseFrame)
                return BoatLocator.NoBoat;
            return avatar.LastPoseFrame == CoordFrame.Boat
                ? avatar.LastPoseBoatIndex
                : BoatLocator.NoBoat;
        }

        /// <summary>Whatever we currently track as the local player — normally
        /// <c>PlayerEmbarkerNew.playerObserver</c>, but possibly the main camera fallback (see
        /// <see cref="EnsureLocalPlayer"/>). Fine for distance/diagnostic reads; do NOT write to it.</summary>
        public Transform LocalPlayer => _localPlayer;

        /// <summary>
        /// The real player body (<c>PlayerEmbarkerNew.playerObserver</c>), or null while it does not
        /// exist yet. Unlike <see cref="LocalPlayer"/> this never degrades to the camera transform, so
        /// it is the only thing safe to REPOSITION — <see cref="BoatSync"/> uses it to keep us on the
        /// deck across a boat correction, and writing to the camera there would detach the view from
        /// the body. Resolved live rather than cached because the camera fallback, once taken, sticks
        /// for the rest of the session.
        /// </summary>
        public Transform LocalPlayerBody => _emb != null ? _emb.playerObserver : null;

        /// <summary>
        /// <see cref="LocalPlayerBody"/>, resolving the embarker right now if it has not been found yet.
        ///
        /// The plain property is a pure read of <c>_emb</c>, which <see cref="Tick"/> populates — and Tick
        /// is step 19 of the frame pipeline while <c>BoatSync.ApplyRemote</c> is step 3. On a fresh join
        /// the boat engages before Tick has ever run, so a caller there sees a null body on exactly the
        /// frame that matters and its carry silently no-ops. Same reason and same shape as
        /// <see cref="ResolveLocalBoatNow"/>; <see cref="EnsureLocalPlayer"/> scans at most once per frame,
        /// so calling both costs one scan, not two.
        /// </summary>
        public Transform ResolveLocalPlayerBodyNow()
        {
            EnsureLocalPlayer();
            return LocalPlayerBody;
        }

        /// <summary>
        /// The deck the local player is believed to be on, or null when ashore/unknown. While the game
        /// has the player embarked it is that hull, whatever is under the feet. For a player who is
        /// not embarked it is set on a positive standing-surface probe and cleared only on a positive
        /// NON-boat one, so it survives inconclusive frames (mid-jump) while still going null the
        /// moment the player is seen standing on something that isn't the ship.
        /// </summary>
        public Transform LocalBoat => _lastLocalBoat;

        internal bool TryGetNearestCrewFeet(Transform frame, Vector3 near, float shoreRadius, Transform boat, out Vector3 feet)
        {
            feet = Vector3.zero;
            float best = float.PositiveInfinity;
            ushort boatIndex = BoatLocator.IndexOf(boat);
            foreach (var avatar in _remotes.Values)
            {
                var pose = avatar.RenderedPose;
                if (avatar.Go == null || pose == null || avatar.WaitingForFirstPose) continue;
                if (boat != null ? pose.Frame != CoordFrame.Boat || pose.BoatIndex != boatIndex : pose.Frame == CoordFrame.Boat)
                    continue;
                Vector3 position = avatar.Go.transform.position;
                if (boat == null)
                {
                    Vector3 local = frame.InverseTransformPoint(position);
                    if (local.x * local.x + local.z * local.z > shoreRadius * shoreRadius) continue;
                }
                float distance = (position - near).sqrMagnitude;
                if (distance >= best) continue;
                best = distance;
                feet = position;
            }
            return best < float.PositiveInfinity;
        }

        /// <summary>Where another player stands on this deck, in the hull's own space.</summary>
        public bool TryGetCrewDeckPos(Transform boat, out Vector3 localPos)
        {
            localPos = Vector3.zero;
            ushort index = BoatLocator.IndexOf(boat);
            if (index == BoatLocator.NoBoat) return false;
            foreach (var a in _remotes.Values)
            {
                var pose = a.RenderedPose;
                if (a.Go == null || pose == null || pose.Frame != CoordFrame.Boat || pose.BoatIndex != index ||
                    a.WaitingForFirstPose || pose.Boat != boat) continue;
                localPos = boat.InverseTransformPoint(a.Go.transform.position);
                return true;
            }
            return false;
        }
        public string LocalCrouchText => "local " + (_lastLocalCrouch ? "YES" : "—") +
                                         ", h " + _lastLocalCrouchHeight.ToString("0.00");
        public string NearestRemoteAnim
        {
            get
            {
                RemoteAvatar best = null;
                float bestDist = -1f;
                foreach (var a in _remotes.Values)
                {
                    if (a.Go == null) continue;
                    float d = _localPlayer != null ? Vector3.Distance(_localPlayer.position, a.Go.transform.position) : 0f;
                    if (best == null || d < bestDist)
                    {
                        best = a;
                        bestDist = d;
                    }
                }
                if (best == null) return "—";
                if (best.NpcLoco != null)
                    return "NPC " + (best.NpcLoco.Ready ? "ready" : "missing leg bones") +
                           ", Speed " + best.NpcTargetSpeedMps.ToString("0.00") + " m/s" +
                           ", Turn " + best.AnimTargetTurn.ToString("0.00") +
                           ", Crouch " + best.AnimTargetCrouch.ToString("0.0") +
                           ", Look " + best.NpcLoco.TargetPitch.ToString("0.0") + "/" +
                           best.NpcLoco.TargetYaw.ToString("0.0") + HandsText(best);
                if (best.Animator == null) return "—";
                return "Speed " + best.AnimSpeed.ToString("0.00") +
                       " -> " + best.AnimTargetSpeed.ToString("0.0") +
                       ", Turn " + best.AnimTurn.ToString("0.00") +
                       ", Crouch " + best.AnimCrouch.ToString("0.00") +
                       " -> " + best.AnimTargetCrouch.ToString("0.0") +
                       ", param " + (best.HasCrouchFloatParam ? "float" : best.HasCrouchBoolParam ? "bool" : best.HasIsCrouchingParam ? "IsCrouching" : "NO") +
                       ", moving " + (best.AnimMoving ? "YES" : "—") + HandsText(best);
            }
        }

        private static string HandsText(RemoteAvatar a)
        {
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            return ", Hands " + (ik == null
                ? "no IK"
                : ik.RightWeight.ToString("0.0") + "/" + ik.LeftWeight.ToString("0.0"));
        }

        /// <summary>Distance from the local player to the nearest remote avatar, or -1 if none.</summary>
        public float NearestRemoteDistance
        {
            get
            {
                if (_localPlayer == null) return -1f;
                float best = -1f;
                foreach (var a in _remotes.Values)
                {
                    if (a.Go == null) continue;
                    float d = Vector3.Distance(_localPlayer.position, a.Go.transform.position);
                    if (best < 0f || d < best) best = d;
                }
                return best;
            }
        }

        /// <summary>
        /// Мировые позиции отрисованных сейчас удалённых игроков, дописываются в переданный список.
        ///
        /// Список принимается извне, а не возвращается: единственный потребитель —
        /// <see cref="NpcBoatPatches"/>, который зовёт это из <c>BoatHorizon.DistanceCheck</c>, то есть
        /// потенциально по разу на каждый корабль каждый кадр. Возвращать новый список означало бы
        /// мусор в куче на горячем пути.
        /// </summary>
        public void CollectRemotePositions(List<Vector3> into)
        {
            if (into == null) return;
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null) continue;
                into.Add(a.Go.transform.position);
            }
        }

        private static Vector3 GetAvatarShiftedHeadLocal(RemoteAvatar a)
        {
            Vector3 rawLocal = a.Head != null
                ? a.Head.position
                : (a.Go.transform.position + a.Go.transform.up * 0.75f);
            Vector3 shiftDelta = CoordSpace.RealToLocal(Vector3.zero) - a.PlacedZeroLocal;
            return rawLocal + shiftDelta;
        }

        private float LocalHeadOffset()
        {
            if (_localCrouching != null)
            {
                try
                {
                    float h = _localCrouching.GetCurrentHeadHeight();
                    if (h > 0.05f && h < 1.5f) return h;
                }
                catch { }
            }
            return 0.75f;
        }

        public bool TryGetRemoteVoiceOrigin(uint netId, out Vector3 worldPos)
        {
            if (_remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null && !a.WaitingForFirstPose)
            {
                worldPos = GetAvatarShiftedHeadLocal(a);
                return true;
            }
            if (_voiceOrigins.TryGetValue(netId, out CachedVoiceOrigin cached))
            {
                worldPos = CoordSpace.RealToLocal(cached.RealPos);
                return true;
            }
            worldPos = Vector3.zero;
            return false;
        }

        public bool TryGetRemoteVoiceRealPos(uint netId, out Vector3 realPos)
        {
            if (_remotes.TryGetValue(netId, out RemoteAvatar a) && a.Go != null && !a.WaitingForFirstPose)
            {
                realPos = CoordSpace.LocalToReal(GetAvatarShiftedHeadLocal(a));
                return true;
            }
            if (_voiceOrigins.TryGetValue(netId, out CachedVoiceOrigin cached))
            {
                realPos = cached.RealPos;
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalSpeakerOrigin(out Vector3 worldPos)
        {
            if (!BoatCamera.on && !FreeCamCompat.IsFreeCameraOn && !FreeCamCompat.IsPhotoModeOpen)
            {
                Camera cam = PickRenderCamera();
                if (cam != null)
                {
                    worldPos = cam.transform.position;
                    return true;
                }
            }
            try
            {
                if (GameState.inBed != null)
                {
                    Transform headSpot = GameState.inBed.childCount > 0 ? GameState.inBed.GetChild(0) : GameState.inBed.transform;
                    if (headSpot != null)
                    {
                        worldPos = headSpot.position;
                        return true;
                    }
                }
            }
            catch { }
            Transform body = ResolveLocalPlayerBodyNow() ?? _localPlayer;
            if (body != null)
            {
                bool isRealBody = LocalPlayerBody != null && body == LocalPlayerBody;
                worldPos = isRealBody ? (body.position + body.up * LocalHeadOffset()) : body.position;
                return true;
            }
            worldPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalSpeakerRealPos(out Vector3 realPos)
        {
            if (TryGetLocalSpeakerOrigin(out Vector3 localPos))
            {
                realPos = CoordSpace.LocalToReal(localPos);
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalListenerOrigin(out Vector3 worldPos)
        {
            AudioListener ears = PickAudioListener();
            if (ears != null)
            {
                worldPos = ears.transform.position;
                Vector3 real = CoordSpace.LocalToReal(worldPos);
                _cachedEars = new CachedVoiceOrigin { LocalPos = worldPos, RealPos = real };
                _hasCachedEars = true;
                return true;
            }
            Camera cam = PickRenderCamera();
            if (cam != null)
            {
                worldPos = cam.transform.position;
                Vector3 real = CoordSpace.LocalToReal(worldPos);
                _cachedEars = new CachedVoiceOrigin { LocalPos = worldPos, RealPos = real };
                _hasCachedEars = true;
                return true;
            }
            Transform body = ResolveLocalPlayerBodyNow() ?? _localPlayer;
            if (body != null)
            {
                bool isRealBody = LocalPlayerBody != null && body == LocalPlayerBody;
                worldPos = isRealBody ? (body.position + body.up * LocalHeadOffset()) : body.position;
                Vector3 real = CoordSpace.LocalToReal(worldPos);
                _cachedEars = new CachedVoiceOrigin { LocalPos = worldPos, RealPos = real };
                _hasCachedEars = true;
                return true;
            }
            if (_hasCachedEars)
            {
                worldPos = CoordSpace.RealToLocal(_cachedEars.RealPos);
                return true;
            }
            worldPos = Vector3.zero;
            return false;
        }

        public bool TryGetLocalListenerRealPos(out Vector3 realPos)
        {
            if (TryGetLocalListenerOrigin(out Vector3 localPos))
            {
                realPos = CoordSpace.LocalToReal(localPos);
                return true;
            }
            if (_hasCachedEars)
            {
                realPos = _cachedEars.RealPos;
                return true;
            }
            realPos = Vector3.zero;
            return false;
        }

        public PlayerSync(CoopNet net) { _net = net; }

        // -----------------------------------------------------------------
        // Avatar selection: called by CoopBehaviour on handshake / change
        // -----------------------------------------------------------------

        /// <summary>Host-side: remember which avatar bundle a freshly accepted client chose.
        /// Used when their first PlayerState arrives so we instantiate the right model.</summary>
        public void RegisterRemoteAvatarFile(uint netId, string bundleFile)
        {
            if (netId == 0u || (_net != null && netId == _net.MyNetId) || _gone.Contains(netId)) return;
            string key = ResolveBundleKey(bundleFile);
            _remoteAvatarFile[netId] = key;
            RefreshNpcCollisions();
        }

        /// <summary>Called when an AvatarChange message arrives (host rebroadcast or our own).
        /// Updates the per-player file map and rebuilds (or restyles in place) the remote avatar.</summary>
        public void ApplyAvatarChange(uint netId, string bundleFile)
        {
            if (netId == 0u || (_net != null && netId == _net.MyNetId) || _gone.Contains(netId)) return;
            string key = ResolveBundleKey(bundleFile);
            _remoteAvatarFile[netId] = key;
            _npcRetryAt.Remove(netId); // fresh selection restarts the build/fallback cycle

            if (_remotes.TryGetValue(netId, out var existing) && existing.Go != null)
            {
                if (NpcAppearance.IsNpcKey(key) && existing.NpcLoco != null && existing.Body != null && NpcSkinLibrary.CanBuild)
                {
                    if (ResolveRemoteNpcAppearance(netId, key, out NpcAppearance resolved, out bool isLegacy,
                            out uint tintId, out string sig))
                    {
                        if (string.Equals(existing.AppliedAvatarSignature, sig, System.StringComparison.Ordinal))
                        {
                            RefreshNpcCollisions();
                            return;
                        }

                        if (TryApplyResolvedNpcInPlace(existing, resolved, isLegacy, key, tintId, sig))
                        {
                            Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                                  "' (restyled NPC in place)");
                            RefreshNpcCollisions();
                            return;
                        }
                    }
                }

                Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                      "' (recreating avatar)");
                // Tear down the old avatar; the next PlayerState will rebuild from the new bundle.
                DestroyRemoteAvatarGo(existing);
                _remotes.Remove(netId);
            }
            else
            {
                Plugin.Logger.LogInfo("[PlayerSync] AvatarChange NetId=" + netId + " -> '" + key +
                                      "' (avatar not created yet, selection remembered)");
            }

            RefreshNpcCollisions();
        }

        public void OnLocalSelectionChanged()
        {
            RefreshLocalAvatarAppearance();
            RefreshNpcCollisions();
        }

        public bool ResolveLocalPreview(
            string selection,
            out NpcAppearance resolved,
            out bool isLegacy,
            out string legacyKey,
            out uint tintId,
            out string sig)
        {
            resolved = null;
            isLegacy = false;
            legacyKey = "";
            tintId = 0;
            sig = "";

            string clean = NpcAppearance.SanitizeSelection(selection);
            if (!NpcAppearance.IsNpcKey(clean)) return false;

            string wire = clean;
            if (NpcAppearance.IsAutoKey(clean, out _, out bool hasSeed) && !hasSeed)
            {
                string guid = _net != null ? _net.PlayerGuid : "";
                string name = _net != null ? _net.PlayerName : "Player";
                wire = NpcAppearance.FormatAutoWireKey(guid, name);
            }

            uint myId = (_net != null && _net.State == LinkState.Connected && _net.MyNetId != 0) ? _net.MyNetId : 1u;
            var peers = CollectSessionAvatarPeers();
            peers[myId] = wire;
            NpcAppearance.ResolvePeerAppearance(myId, wire, peers, out resolved, out isLegacy, out tintId, out sig);
            legacyKey = wire;
            return isLegacy || resolved != null;
        }

        private string ResolveBundleKey(string bundleFile)
        {
            string fallback = AvatarCatalog.HasDefaultBundle ? AvatarCatalog.DefaultBundleFile : NpcAppearance.AutoKey;
            if (string.IsNullOrWhiteSpace(bundleFile)) return fallback;
            string s = NpcAppearance.SanitizeSelection(bundleFile);
            return string.IsNullOrEmpty(s) ? fallback : s;
        }

        private Dictionary<uint, string> CollectSessionAvatarPeers()
        {
            var peers = new Dictionary<uint, string>();
            uint myId = _net != null ? _net.MyNetId : 0u;
            foreach (var kv in _remoteAvatarFile)
            {
                if (kv.Key == 0u || kv.Key == myId) continue;
                string k = ResolveBundleKey(kv.Value);
                if (!string.IsNullOrEmpty(k)) peers[kv.Key] = k;
            }
            if (_net != null && myId != 0u)
            {
                string localWire = ResolveBundleKey(AvatarCatalog.WireSelection(_net.PlayerGuid, _net.PlayerName));
                if (!string.IsNullOrEmpty(localWire)) peers[myId] = localWire;
            }
            return peers;
        }

        private bool ResolveRemoteNpcAppearance(
            uint netId,
            string key,
            out NpcAppearance resolved,
            out bool isLegacy,
            out uint tintId,
            out string sig)
        {
            if (!NpcAppearance.IsNpcKey(key))
            {
                resolved = null;
                isLegacy = false;
                tintId = 0;
                sig = "";
                return false;
            }
            var peers = CollectSessionAvatarPeers();
            NpcAppearance.ResolvePeerAppearance(netId, key, peers, out resolved, out isLegacy, out tintId, out sig);
            return isLegacy || resolved != null;
        }

        private bool TryApplyResolvedNpcInPlace(
            RemoteAvatar a,
            NpcAppearance resolved,
            bool isLegacy,
            string legacyKey,
            uint tintId,
            string sig)
        {
            if (a == null || a.Go == null || a.Body == null || a.NpcLoco == null) return false;
            bool ok = isLegacy
                ? NpcSkinLibrary.TryRestyleLegacyModel(a.Body.gameObject, legacyKey, tintId)
                : NpcSkinLibrary.TryRestyleModel(a.Body.gameObject, resolved);
            if (!ok) return false;

            SetLayerRecursive(a.Body, a.Go.layer);
            a.AppliedAvatarSignature = sig;
            bool nextFemale = !isLegacy && resolved != null && resolved.IsFemale;
            if (isLegacy != a.AppliedNpcLegacy || nextFemale != a.AppliedNpcFemale)
                a.NpcFitPending = true;
            a.AppliedNpcFemale = nextFemale;
            a.AppliedNpcLegacy = isLegacy;
            return true;
        }

        public void RefreshNpcCollisions()
        {
            RefreshLocalAvatarAppearance();
            if (_remotes.Count == 0 || !NpcSkinLibrary.CanBuild) return;
            List<uint> ids = null;
            foreach (var kv in _remotes)
            {
                if (kv.Value != null && kv.Value.NpcLoco != null && kv.Value.Body != null)
                {
                    if (ids == null) ids = new List<uint>();
                    ids.Add(kv.Key);
                }
            }
            if (ids == null) return;

            var peers = CollectSessionAvatarPeers();
            for (int i = 0; i < ids.Count; i++)
            {
                uint id = ids[i];
                if (!_remotes.TryGetValue(id, out var a) || a == null || a.Go == null || a.Body == null) continue;
                if (!_remoteAvatarFile.TryGetValue(id, out string rawKey)) continue;
                string key = ResolveBundleKey(rawKey);
                if (!NpcAppearance.IsNpcKey(key)) continue;

                NpcAppearance.ResolvePeerAppearance(id, key, peers,
                    out NpcAppearance resolved, out bool isLegacy, out uint tintId, out string sig);
                if (string.Equals(a.AppliedAvatarSignature, sig, System.StringComparison.Ordinal)) continue;

                if (TryApplyResolvedNpcInPlace(a, resolved, isLegacy, key, tintId, sig))
                    Plugin.Logger.LogInfo("[PlayerSync] Refreshed NPC collision NetId=" + id);
            }
        }

        private void RefreshLocalAvatarAppearance()
        {
            if (_localAvatar == null) return;
            if (_localAvatar.Go == null)
            {
                _localAvatar = null;
                _localAvatarKey = null;
                return;
            }

            string key = ResolveBundleKey(AvatarCatalog.CurrentSelection);
            if (NpcAppearance.IsNpcKey(key))
            {
                if (_localAvatar.NpcLoco != null && _localAvatar.Body != null && NpcSkinLibrary.CanBuild)
                {
                    if (ResolveLocalPreview(key, out NpcAppearance resolved, out bool isLegacy,
                            out string legacyKey, out uint tintId, out string sig))
                    {
                        _localAvatarKey = key;
                        if (string.Equals(_localAvatar.AppliedAvatarSignature, sig, System.StringComparison.Ordinal))
                            return;
                        if (TryApplyResolvedNpcInPlace(_localAvatar, resolved, isLegacy, legacyKey, tintId, sig))
                        {
                            Plugin.Logger.LogInfo("[PlayerSync] Restyled local third-person NPC avatar in place");
                            return;
                        }
                    }
                }
                else if (_localAvatar.NpcLoco == null && !NpcSkinLibrary.CanBuild && NpcAppearance.IsNpcKey(_localAvatarKey))
                {
                    // Fallback avatar is already waiting for an NPC template; remember the updated key
                    // without tearing down and recreating the fallback on every slider change.
                    _localAvatarKey = key;
                    return;
                }
            }

            if (!string.Equals(_localAvatarKey, key, System.StringComparison.Ordinal))
                DestroyLocalAvatar();
        }

        private void DestroyLocalAvatar()
        {
            DestroyRemoteAvatarGo(_localAvatar);
            _localAvatar = null;
            _localAvatarKey = null;
            _localNpcRetryAt = 0f;
            _localAvatarVisible = false;
            _localAvatarHaveYaw = false;
        }

        private float SampleLocalAvatarTurnRate(bool available)
        {
            if (!available) { _localAvatarHaveYaw = false; return 0f; }
            Transform ctrl;
            try { ctrl = Refs.charController != null ? Refs.charController.transform : null; }
            catch { ctrl = null; }
            if (ctrl == null) { _localAvatarHaveYaw = false; return 0f; }

            double nowMs = _net != null ? _net.Clock.LocalTimeMs : Time.realtimeSinceStartup * 1000.0;
            float yaw = ctrl.localEulerAngles.y;
            float rate = 0f;
            if (_localAvatarHaveYaw)
            {
                float secs = (float)((nowMs - _localAvatarLastYawTimeMs) * 0.001);
                if (secs > 0.0001f) rate = Mathf.DeltaAngle(_localAvatarLastYaw, yaw) / secs;
            }
            _localAvatarLastYaw = yaw;
            _localAvatarLastYawTimeMs = nowMs;
            _localAvatarHaveYaw = true;
            return rate;
        }

        /// <summary>
        /// Renders the local player's own avatar while a third-person or detached camera is active
        /// (Sailwind's BoatCamera or FreeCameraAndWaterCollision), in both co-op and solo play.
        /// Runs at LateUpdate order 50: after PlayerControllerMirror (0) and before AvatarRigDriver (100).
        /// </summary>
        internal void UpdateLocalThirdPersonAvatar()
        {
            bool enabled = Plugin.Cfg == null || Plugin.Cfg.ShowLocalAvatarInThirdPerson.Value;
            bool playing = false;
            bool loading = false;
            try
            {
                playing = GameState.playing;
                loading = GameState.currentlyLoading;
            }
            catch { }

            if (enabled && playing && !loading)
                EnsureLocalPlayer();

            Transform body = LocalPlayerBody;
            bool boatCamOn = false;
            bool freeCamOrPhotoOn = false;
            try
            {
                boatCamOn = BoatCamera.on;
                freeCamOrPhotoOn = FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen;
            }
            catch { }

            bool cameraFarFromHead = false;
            if (!boatCamOn && freeCamOrPhotoOn && body != null)
            {
                Camera cam = PickRenderCamera();
                if (cam != null)
                {
                    Vector3 headPos = body.position + body.up * LocalHeadOffset();
                    float distThresh = _localAvatarVisible ? LocalAvatarFreeCamHideDist : LocalAvatarFreeCamShowDist;
                    cameraFarFromHead = (cam.transform.position - headPos).sqrMagnitude >= distThresh * distThresh;
                }
            }

            bool show = CoopSettingsLogic.ShouldShowLocalThirdPersonAvatar(enabled, playing, loading, body != null, boatCamOn, freeCamOrPhotoOn, cameraFarFromHead);
            if (!show)
            {
                if (_localAvatar != null && _localAvatar.Go != null && _localAvatar.Go.activeSelf)
                    _localAvatar.Go.SetActive(false);
                _localAvatarVisible = false;
                _localAvatarHaveYaw = false;
                return;
            }

            if (_localNpcRetryAt > 0f && Time.realtimeSinceStartup >= _localNpcRetryAt)
            {
                NpcSkinLibrary.Scan(force: false);
                if (NpcSkinLibrary.CanBuild)
                {
                    Plugin.Logger.LogInfo("[PlayerSync] NPC template captured — rebuilding local third-person avatar");
                    DestroyLocalAvatar();
                }
                else
                {
                    _localNpcRetryAt = Time.realtimeSinceStartup + NpcRetrySec;
                }
            }

            bool newlyCreated = false;
            if (_localAvatar == null || _localAvatar.Go == null)
            {
                string key = ResolveBundleKey(AvatarCatalog.CurrentSelection);
                _localAvatar = CreateLocalAvatar(key);
                if (_localAvatar == null || _localAvatar.Go == null) return;
                newlyCreated = true;
            }

            RemoteAvatar a = _localAvatar;
            bool sitting = PlayerSit.Instance?.Sitting == true;
            bool lying = LocalLyingWorld(out Vector3 lieHeadWorld, out Vector3 lieDirWorld);
            Transform boat = (sitting || lying) ? CurrentBoat() : null;
            bool crouch = sitting ? false : IsLocalCrouching();
            Quaternion bodyWorldRot = sitting && PlayerSit.Instance.TryGetBodyWorldRotation(boat, out Quaternion sitWorldRot)
                ? sitWorldRot
                : body.rotation;
            Quaternion lookWorldRot = bodyWorldRot;

            Transform root = a.Go.transform;
            root.position = body.position;
            root.rotation = bodyWorldRot;

            bool justActivated = newlyCreated || !a.Go.activeSelf;
            if (justActivated)
            {
                int visibleLayer = PickVisibleLayer();
                if (a.Go.layer != visibleLayer)
                    SetLayerRecursive(root, visibleLayer);
                a.Rig?.RestoreAnimPreRots();
                if (!a.Go.activeSelf)
                    a.Go.SetActive(true);
            }
            _localAvatarVisible = true;

            if (a.Head == null && a.PoseDriver != null && a.PoseDriver.Head != null)
                a.Head = a.PoseDriver.Head;

            bool hasLocalAnim = false;
            float moveSpeed = sitting ? 0f : LocalDeckSpeed(out hasLocalAnim);
            float turnRate = sitting ? 0f : SampleLocalAvatarTurnRate(hasLocalAnim);

            if (a.AnimMoving)
            {
                if (moveSpeed < 0.08f) a.AnimMoving = false;
            }
            else if (moveSpeed > 0.18f)
            {
                a.AnimMoving = true;
            }
            a.AnimTargetSpeed = a.AnimMoving ? 3f : 0f;
            a.NpcTargetSpeedMps = a.AnimMoving ? Mathf.Clamp(moveSpeed, 0f, 6f) : 0f;
            a.AnimTargetCrouch = crouch ? 1f : 0f;
            a.AnimTargetTurn = Mathf.Abs(turnRate) < 15f ? 0f : Mathf.Clamp(turnRate / 180f, -1f, 1f);

            a.HeadWorldRot = lookWorldRot;
            a.Sitting = sitting;
            if (!sitting)
            {
                a.SittingLedge = false;
                a.LeanMode = SitGeometry.LeanMode.None;
            }
            else
            {
                var lean = PlayerSit.Instance.Lean;
                a.LeanMode = lean;
                a.SittingLedge = lean == SitGeometry.LeanMode.None && PlayerSit.Instance.OnLedge;
            }

            float drunk = 0f;
            try { drunk = SitGeometry.NormalizeDrunkFactor((byte)Mathf.Clamp(Mathf.RoundToInt(PlayerNeeds.alcohol), 0, 100)); }
            catch { }
            a.Drunk = drunk;

            long nowTick = _net != null ? _net.Clock.ServerTick : 0L;
            if (_emote != EmoteId.None)
            {
                float emoteSecs = (nowTick - _emoteTick) / 1000f;
                if (emoteSecs >= EmoteCatalog.Duration(_emote) ||
                    (_emote != EmoteId.Offer && emoteSecs > 0.3f && moveSpeed > EmoteCancelSpeed))
                    _emote = EmoteId.None;
            }

            _handProbe.Sample(body);
            byte hands = 0;
            Vector3 handR = Vector3.zero, handL = Vector3.zero;
            if (_handProbe.HasRight && ToHandLocal(_handProbe.RightWorld, body.position, bodyWorldRot, out handR))
                hands |= PlayerStateMsg.HandRight;
            if (_handProbe.HasLeft && ToHandLocal(_handProbe.LeftWorld, body.position, bodyWorldRot, out handL))
                hands |= PlayerStateMsg.HandLeft;
            if (lying) hands |= PlayerStateMsg.Lying;
            if (sitting) hands |= PlayerStateMsg.Sitting;
            a.Hands = hands;
            a.HandR = handR;
            a.HandL = handL;

            AvatarVisualOffsetDriver offset = a.Rig != null ? a.Rig.Offset : null;
            if (offset != null)
            {
                offset.Lying = lying;
                offset.Sitting = a.Sitting && !lying;
                offset.LeanMode = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
                if (lying)
                {
                    Quaternion inv = Quaternion.Inverse(root.rotation);
                    offset.LieHead = inv * (lieHeadWorld - root.position);
                    offset.LieDir = inv * lieDirWorld;
                }
                offset.LieUp = boat;
            }

            if (justActivated)
            {
                a.AnimSpeed = a.Sitting ? 0f : a.AnimTargetSpeed;
                a.AnimTurn = a.Sitting ? 0f : a.AnimTargetTurn;
                a.AnimCrouch = a.Sitting ? 0f : a.AnimTargetCrouch;
            }
            ApplyAnimatorParams(a);
            if (justActivated && a.Animator != null)
                a.Animator.Update(0f);

            ApplyLookPitch(a);
            if (a.PoseDriver != null)
            {
                if (lying)
                {
                    a.PoseDriver.TargetPitch = 0f;
                    a.PoseDriver.TargetYaw = 0f;
                }
                a.PoseDriver.TargetChartLean = 0f;
                a.PoseDriver.TargetDrunk = lying ? 0f : a.Drunk;
                a.PoseDriver.VoicePitch = 0f;
                a.PoseDriver.VoiceRoll = 0f;
                a.PoseDriver.VoiceYaw = 0f;
            }

            ApplyVisualOffset(a);
            if (a.SitDriver != null)
            {
                bool pureSit = a.Sitting && a.LeanMode == SitGeometry.LeanMode.None && !lying;
                a.SitDriver.TargetSit = pureSit;
                a.SitDriver.TargetLedge = pureSit && a.SittingLedge;
                a.SitDriver.TargetLean = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
            }

            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                a.NpcLoco.TargetSpeedMps = (lying || a.Sitting) ? 0f : a.NpcTargetSpeedMps;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting) ? 0f : a.AnimTargetTurn;
                float maxYaw = a.Sitting ? 75f : 60f;
                a.NpcLoco.TargetPitch = lying ? 0f : Mathf.Clamp(LookPitch(a), -35f, 45f);
                a.NpcLoco.TargetYaw = lying ? 0f : Mathf.Clamp(LookYaw(a), -maxYaw, maxYaw);
                a.NpcLoco.VoicePitch = 0f;
                a.NpcLoco.VoiceRoll = 0f;
                a.NpcLoco.VoiceYaw = 0f;
            }

            if (justActivated)
            {
                a.NpcLoco?.SnapToTargets();
                offset?.SnapToTargets();
            }

            if (a.NpcFitPending) FitNpcBody(a);

            bool emoteTookHand = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                bool right = !lying && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !lying && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;

                EmotePose emotePose;
                if (!lying && _emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(_emote, (nowTick - _emoteTick) / 1000f, LookPitch(a), out emotePose))
                {
                    if (emotePose.Right) { right = rightEmote = true; rightTarget = emotePose.RightArm; }
                    if (emotePose.Left) { left = leftEmote = true; leftTarget = emotePose.LeftArm; }
                }
                emoteTookHand = rightEmote || leftEmote;

                ik.SetTarget(true, right, rightTarget, rightEmote);
                ik.SetTarget(false, left, leftTarget, leftEmote);
                if (justActivated) ik.SnapToTargets();
                ShowCoin(a, ik, rightEmote && _emote == EmoteId.Offer);
            }

            if (a.Rig != null)
            {
                a.Rig.NetId = 0u;
                a.Rig.BodyEffects = null;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = lookWorldRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
            }

            if (a.Head != null && !a.HeadDrivenByAnimator && !lying)
            {
                Quaternion localHead = Quaternion.Inverse(root.rotation) * lookWorldRot;
                a.Head.localRotation = localHead;
            }
        }

        // -----------------------------------------------------------------
        // Outbound: send my pose
        // -----------------------------------------------------------------

        internal void SendLocalPose(float unscaledDt)
        {
            if (_net.State != LinkState.Connected) return;
            if (GameState.currentlyLoading)
            {
                _haveLast = false;
                return;
            }
            if (!CoordSpace.Ready) return;

            EnsureLocalPlayer();
            if (_localPlayer == null) return;

            float interval = 1f / Mathf.Max(1, SnapshotHz);
            _sendTimer += unscaledDt;
            if (_sendTimer < interval) return;
            _sendTimer %= interval;

            double captureTimeMs = _net.Clock.LocalTimeMs;
            long tick = (long)System.Math.Round(captureTimeMs + _net.Clock.OffsetMs);
            Transform pl = _localPlayer;
            Transform boat = CurrentBoat();
            ushort boatIndex = BoatLocator.NoBoat;
            if (boat != null)
            {
                boatIndex = ResolveBoatIndex(boat);
                if (boatIndex == BoatLocator.NoBoat)
                    boat = null;
            }
            bool sitting = PlayerSit.Instance?.Sitting == true;
            _lastLocalCrouch = sitting ? false : IsLocalCrouching();

            // On a boat: send pose in BOAT-LOCAL space — identical on both machines and
            // immune to floating origin. Otherwise fall back to origin-stable real space.
            CoordFrame frame;
            Vector3 pos;
            Quaternion rot;
            Quaternion headRot;
            bool detachedCam = false;
            try { detachedCam = BoatCamera.on || FreeCamCompat.IsFreeCameraOn || FreeCamCompat.IsPhotoModeOpen; }
            catch { }
            Camera renderCamera = detachedCam ? null : PickRenderCamera();
            Quaternion bodyWorldRot = sitting && PlayerSit.Instance.TryGetBodyWorldRotation(boat, out Quaternion sitWorldRot)
                ? sitWorldRot
                : pl.rotation;
            Quaternion lookWorldRot = renderCamera != null ? renderCamera.transform.rotation : bodyWorldRot;
            if (boat != null)
            {
                frame = CoordFrame.Boat;
                pos = boat.InverseTransformPoint(pl.position);
                rot = Quaternion.Inverse(boat.rotation) * bodyWorldRot;
                headRot = Quaternion.Inverse(boat.rotation) * lookWorldRot;
            }
            else
            {
                frame = CoordFrame.World;
                pos = CoordSpace.LocalToReal(pl.position);
                rot = bodyWorldRot;
                headRot = lookWorldRot;
            }

            // Velocity in the same frame (reset when the frame or the hull changes).
            Vector3 vel = Vector3.zero;
            if (_haveLast && _lastFrame == frame && _lastFrameBoat == boat)
            {
                float secs = (float)((captureTimeMs - _lastCaptureTimeMs) * 0.001);
                if (secs > 0.0001f) vel = (pos - _lastRealPos) / secs;
            }
            _lastRealPos = pos;
            _lastCaptureTimeMs = captureTimeMs;
            _lastFrame = frame;
            _lastFrameBoat = boat;
            _haveLast = true;

            // Походка/поворот меряются отдельно от позы — см. комментарий у PlayerStateMsg.
            bool hasLocalAnim = true;
            float moveSpeed = sitting ? 0f : LocalDeckSpeed(out hasLocalAnim);
            float turnRate = sitting ? 0f : LocalTurnRate(captureTimeMs, hasLocalAnim);

            _handProbe.Sample(pl);
            byte hands = 0;
            byte sitFlags = 0;
            Vector3 handR = Vector3.zero, handL = Vector3.zero;
            if (_handProbe.HasRight && ToHandLocal(_handProbe.RightWorld, pl.position, bodyWorldRot, out handR))
                hands |= PlayerStateMsg.HandRight;
            if (_handProbe.HasLeft && ToHandLocal(_handProbe.LeftWorld, pl.position, bodyWorldRot, out handL))
                hands |= PlayerStateMsg.HandLeft;
            Vector3 lieHead, lieDir;
            if (LocalLying(boat, out lieHead, out lieDir)) hands |= PlayerStateMsg.Lying;
            if (sitting)
            {
                hands |= PlayerStateMsg.Sitting;
                var lean = PlayerSit.Instance.Lean;
                if (lean == SitGeometry.LeanMode.Back) sitFlags |= PlayerStateMsg.SitLeanBack;
                else if (lean == SitGeometry.LeanMode.Rail) sitFlags |= PlayerStateMsg.SitLeanRail;
                else if (PlayerSit.Instance.OnLedge) sitFlags |= PlayerStateMsg.SitLedge;
            }
            hands |= StepSounds.SampleLocal();

            if (_emote != EmoteId.None)
            {
                float emoteSecs = (tick - _emoteTick) / 1000f;
                // Первые доли секунды шаг не считаем: иначе жест сбивала бы инерция остановки.
                if (emoteSecs >= EmoteCatalog.Duration(_emote) ||
                    (_emote != EmoteId.Offer && emoteSecs > 0.3f && moveSpeed > EmoteCancelSpeed))
                    _emote = EmoteId.None;
            }

            var msg = _outboundPose;
            msg.NetId = _net.MyNetId;
            msg.Tick = tick;
            msg.Frame = frame;
            msg.BoatIndex = boatIndex;
            msg.Pos = pos;
            msg.Rot = rot;
            msg.HeadRot = headRot;
            msg.Vel = vel;
            msg.Crouch = _lastLocalCrouch;
            msg.HasLocalAnim = hasLocalAnim;
            msg.MoveSpeed = moveSpeed;
            msg.TurnRate = turnRate;
            msg.Hands = hands;
            msg.SitFlags = sitFlags;
            msg.HandR = handR;
            msg.HandL = handL;
            msg.LieHead = lieHead;
            msg.LieDir = lieDir;
            msg.Emote = (byte)_emote;
            msg.EmoteTick = _emote != EmoteId.None ? _emoteTick : 0L;
            msg.Alcohol = GameState.playing ? (byte)Mathf.Clamp(Mathf.RoundToInt(PlayerNeeds.alcohol), 0, 100) : (byte)0;
            _net.Broadcast(msg, LiteNetLib.DeliveryMethod.Unreliable);
        }

        /// <summary>
        /// Скорость собственного хода игрока в плоскости, м/с, ОТНОСИТЕЛЬНО опоры.
        ///
        /// <c>Refs.charController</c> — это <see cref="CharacterController"/> на playerController,
        /// который на борту parent-ится к <c>walkCol</c> (неподвижной копии лодки, по которой игрок
        /// ходит на самом деле), а на берегу — к <c>_shifting world</c>. Обе опоры неподвижны, поэтому
        /// скорость контроллера — это шаг человека, а не ход судна. Unity считает её из последнего
        /// <c>Move()</c>, так что ни смена родителя при посадке, ни сдвиг плавающего начала координат
        /// (он телепортирует трансформы, а не двигает их) в неё не попадают.
        /// </summary>
        private float LocalDeckSpeed(out bool available)
        {
            available = false;
            CharacterController cc;
            try { cc = Refs.charController; }
            catch { return 0f; }
            if (cc == null) return 0f;   // мир ещё не загружен — получатель откатится на вывод из Vel
            available = true;
            // Управление могло быть отобрано (ведомый сон, пауза хоста): двигаться нечем, а
            // velocity у выключенного контроллера читать незачем.
            if (!cc.enabled) return 0f;
            Vector3 v = cc.velocity;
            v.y = 0f;
            return v.magnitude;
        }

        /// <summary>
        /// Скорость рыскания игрока, град/с, тоже относительно опоры: <c>localRotation</c> контроллера
        /// задаётся мышью и меряется в кадре той же неподвижной опоры, поэтому поворот лодки в него не
        /// протекает. Начало координат только переносится, но не вращается, так что углу оно не вредит.
        /// </summary>
        private float LocalTurnRate(double captureTimeMs, bool available)
        {
            if (!available) { _haveYaw = false; return 0f; }
            Transform ctrl;
            try { ctrl = Refs.charController != null ? Refs.charController.transform : null; }
            catch { ctrl = null; }
            if (ctrl == null) { _haveYaw = false; return 0f; }

            float yaw = ctrl.localEulerAngles.y;
            float rate = 0f;
            if (_haveYaw)
            {
                float secs = (float)((captureTimeMs - _lastYawTimeMs) * 0.001);
                if (secs > 0.0001f) rate = Mathf.DeltaAngle(_lastYaw, yaw) / secs;
            }
            _lastYaw = yaw;
            _lastYawTimeMs = captureTimeMs;
            _haveYaw = true;
            return rate;
        }

        private float _lastYaw;
        private double _lastYawTimeMs;
        private bool _haveYaw;

        private readonly LocalHandProbe _handProbe = new LocalHandProbe();
        /// <summary>The local avatar reaches with its free right hand for a point on an object for a while.</summary>
        public void ReachFor(Transform anchor, Vector3 local, float seconds) => _handProbe.Reach(anchor, local, seconds);

        private EmoteId _emote;
        private long _emoteTick;
        private float _localCheersAt = -99f;
        private float _lastCheersClinkAt = -99f;

        /// <summary>Шаг быстрее этого прерывает жест.</summary>
        private const float EmoteCancelSpeed = 0.6f;

        /// <summary>Выкрик звучит, только если жест начался не раньше этого (мс): вошедший посреди
        /// жеста и запоздавший пакет его не повторяют.</summary>
        private const long EmoteVoiceWindowMs = 1500;

        /// <summary>Держать жест, пока вызывается каждый кадр: запускает его, если он не идёт.</summary>
        public void SustainEmote(EmoteId id)
        {
            if (_emote != id) StartEmote(id);
        }

        /// <summary>Снять жест, если идёт именно он.</summary>
        public void StopEmote(EmoteId id)
        {
            if (_emote == id) _emote = EmoteId.None;
        }

        /// <summary>
        /// The remote player the local camera looks at from close by: within
        /// <paramref name="maxDistance"/> metres and <paramref name="maxAngleDeg"/> of the view axis.
        /// </summary>
        public bool TryAimedRemote(float maxDistance, float maxAngleDeg, out uint netId)
        {
            netId = 0;
            Camera cam = PickRenderCamera();
            if (cam == null) return false;
            Vector3 eye = cam.transform.position, look = cam.transform.forward;
            float best = maxAngleDeg;
            foreach (var kv in _remotes)
            {
                RemoteAvatar a = kv.Value;
                if (a.Go == null) continue;
                // Chest height: the root of an avatar is at its feet.
                Vector3 to = a.Go.transform.position + a.Go.transform.up * 1.2f - eye;
                if (to.magnitude > maxDistance) continue;
                float angle = Vector3.Angle(look, to);
                if (angle >= best) continue;
                best = angle;
                netId = kv.Key;
            }
            return netId != 0;
        }

        /// <summary>Distance from the local camera to a remote player's chest, or -1 when it is not drawn.</summary>
        public float DistanceToRemote(uint netId)
        {
            Camera cam = PickRenderCamera();
            if (cam == null || !_remotes.TryGetValue(netId, out RemoteAvatar a) || a.Go == null) return -1f;
            return Vector3.Distance(cam.transform.position, a.Go.transform.position + a.Go.transform.up * 1.2f);
        }

        private static Material _coinMaterial;

        /// <summary>A coin in the right hand while the player holds out money.</summary>
        private static void ShowCoin(RemoteAvatar a, AvatarArmIk ik, bool show)
        {
            if (!show || ik == null || ik.RightHand == null)
            {
                if (a.Coin != null && a.Coin.activeSelf) a.Coin.SetActive(false);
                return;
            }
            if (a.Coin == null)
            {
                a.Coin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                a.Coin.name = "CoopOfferCoin";
                Object.DestroyImmediate(a.Coin.GetComponent<Collider>());   // at once: a collider would push things for a frame
                a.Coin.layer = a.Go.layer;
                a.Coin.transform.SetParent(a.Go.transform, false);
                if (_coinMaterial == null)
                    _coinMaterial = new Material(Shader.Find("Sprites/Default")) { color = new Color(0.95f, 0.76f, 0.22f) };
                a.Coin.GetComponent<Renderer>().sharedMaterial = _coinMaterial;
            }
            if (!a.Coin.activeSelf) a.Coin.SetActive(true);
            Transform root = a.Go.transform;
            // The hand bone is the wrist. The coin lies further out, on the palm: along the forearm,
            // by a part of its length, so the offset fits a model of any size. Bone axes and scale
            // differ between models, hence world space.
            Vector3 wrist = ik.RightHand.position;
            Vector3 along = root.forward;
            float forearm = 0.26f;
            if (ik.RightForearm != null)
            {
                Vector3 bone = wrist - ik.RightForearm.position;
                if (bone.sqrMagnitude > 1e-6f)
                {
                    forearm = bone.magnitude;
                    along = bone / forearm;
                }
            }
            a.Coin.transform.position = wrist + along * (forearm * 0.62f) + root.up * (forearm * 0.16f);
            // Face up and tipped towards whoever stands in front, so it reads as a coin and not as a line.
            a.Coin.transform.rotation = Quaternion.LookRotation(along, root.up) * Quaternion.Euler(-35f, 0f, 0f);
            Vector3 s = root.lossyScale;
            a.Coin.transform.localScale = new Vector3(0.06f / Mathf.Max(0.01f, s.x), 0.004f / Mathf.Max(0.01f, s.y), 0.06f / Mathf.Max(0.01f, s.z));
        }

        /// <summary>Запустить жест локального игрока; новый жест заменяет идущий.</summary>
        public void StartEmote(EmoteId id)
        {
            if (EmoteCatalog.Duration(id) <= 0f) return;
            _emote = id;
            _emoteTick = _net.Clock.ServerTick;
            if (id == EmoteId.LandHo) EmoteAudio.PlayLandHoLocal();
            else if (id == EmoteId.Clap)
            {
                PlayerActionAudioCatalog.PlayLocalOneShot(PlayerSoundKind.Clap, 1f, 0.45f);
                PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.Clap);
            }
            else if (id == EmoteId.Cheers)
            {
                _localCheersAt = Time.unscaledTime;
                TryTriggerCheersClink();
            }
        }

        private void TryTriggerCheersClink()
        {
            if (_localPlayer == null) return;
            float now = Time.unscaledTime;
            if (now - _localCheersAt > 1.6f || now - _lastCheersClinkAt <= 1.0f) return;
            if (!(ItemSync.Instance?.LocalHeldItem is ShipItemBottle)) return;
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null || !a.Go.activeInHierarchy) continue;
                if ((a.Hands & (PlayerStateMsg.HandRight | PlayerStateMsg.HandLeft)) == 0) continue;
                if (now - a.CheersAt > 1.6f) continue;
                if (Vector3.Distance(_localPlayer.position, a.Go.transform.position) <= 2.2f)
                {
                    _localCheersAt = -99f;
                    a.CheersAt = -99f;
                    _lastCheersClinkAt = now;
                    PlayerActionAudioCatalog.PlayLocalOneShot(PlayerSoundKind.CheersClink, UnityEngine.Random.Range(0.96f, 1.04f), 0.7f);
                    PlayerActionSoundSync.Instance?.NotifyLocal(PlayerSoundKind.CheersClink);
                    return;
                }
            }
        }

        /// <summary>
        /// Игрок лежит в койке или сбит с ног: мировые координаты головы и горизонтальное направление к ногам.
        /// </summary>
        private static bool LocalLyingWorld(out Vector3 headWorld, out Vector3 feetWorld)
        {
            headWorld = feetWorld = Vector3.zero;
            Vector3 feet = Vector3.zero;
            // Сбит брошенным предметом: голова и ноги — по упавшему телу (PlayerKnockdown).
            var knockdown = CoopBehaviour.Instance?.Knockdown;
            if (knockdown != null && knockdown.TryLying(out headWorld, out feet))
            {
                feet = Vector3.ProjectOnPlane(feet, Vector3.up);
            }
            else
            {
                Transform bed;
                try { bed = GameState.inBed; }
                catch { return false; }
                if (bed == null) return false;

                Transform spot = bed.childCount > 0 ? bed.GetChild(0) : bed;
                headWorld = spot.position;
                feet = Vector3.ProjectOnPlane(BedCentre(bed) - spot.position, Vector3.up);
                if (feet.magnitude < 0.25f)
                {
                    feet = Vector3.ProjectOnPlane(spot.forward, Vector3.up);
                    // Взгляд в потолок: тогда к ногам смотрит низ камеры.
                    if (feet.magnitude < 0.5f) feet = Vector3.ProjectOnPlane(-spot.up, Vector3.up);
                }
            }
            if (feet.sqrMagnitude < 1e-4f) return false;

            feetWorld = feet.normalized;
            return true;
        }

        /// <summary>
        /// Игрок лежит в койке: где его голова и в какую сторону ноги — в том же кадре, что и Pos
        /// (палуба <paramref name="boat"/> или реальное пространство).
        /// Голова — точка сна койки (первый дочерний объект, туда игра ставит камеру). Ноги — в
        /// сторону середины койки; если точка сна стоит над серединой, берётся её ориентация.
        /// </summary>
        private static bool LocalLying(Transform boat, out Vector3 head, out Vector3 feetDir)
        {
            head = feetDir = Vector3.zero;
            if (!LocalLyingWorld(out Vector3 headWorld, out Vector3 feet)) return false;
            head = boat != null ? boat.InverseTransformPoint(headWorld) : CoordSpace.LocalToReal(headWorld);
            feetDir = boat != null ? Quaternion.Inverse(boat.rotation) * feet : feet;
            return true;
        }

        /// <summary>Середина койки по форме её коллайдера. Игра выключает коллайдер занятой койки,
        /// а у выключенного <c>bounds</c> пуст, поэтому берётся локальная форма.</summary>
        private static Vector3 BedCentre(Transform bed)
        {
            Collider col = bed.GetComponent<Collider>();
            var box = col as BoxCollider;
            if (box != null) return bed.TransformPoint(box.center);
            var capsule = col as CapsuleCollider;
            if (capsule != null) return bed.TransformPoint(capsule.center);
            var mesh = col as MeshCollider;
            if (mesh != null && mesh.sharedMesh != null) return bed.TransformPoint(mesh.sharedMesh.bounds.center);
            return bed.position;
        }

        /// <summary>Дальше этого от игрока точка хвата не шлётся: рука всё равно не дотянется.</summary>
        private const float MaxHandReach = 4f;

        /// <summary>Точка хвата в кадре передаваемой позы игрока (см. PlayerStateMsg).</summary>
        private static bool ToHandLocal(Vector3 world, Vector3 bodyPos, Quaternion bodyRot, out Vector3 local)
        {
            local = Quaternion.Inverse(bodyRot) * (world - bodyPos);
            return local.sqrMagnitude <= MaxHandReach * MaxHandReach;
        }

        // -----------------------------------------------------------------
        // Inbound: a player pose arrived
        // -----------------------------------------------------------------

        public void OnPlayerState(PlayerStateMsg msg, LiteNetLib.NetPeer fromPeer)
        {
            // Host relays a client's pose to the other clients (skip the sender).
            if (_net.Role == Role.Host)
            {
                if (_net.PlayerNetIdForPeer(fromPeer) != msg.NetId) return;
                _net.RelayExcept(msg, fromPeer, LiteNetLib.DeliveryMethod.Unreliable);
            }

            // Never render ourselves.
            if (msg.NetId == _net.MyNetId) return;
            // A pose relayed just before the player left may arrive after the roster that dropped them.
            if (_gone.Contains(msg.NetId)) return;

            if (!_remotes.TryGetValue(msg.NetId, out var a))
            {
                a = CreateAvatar(msg.NetId);
                a.WaitingForFirstPose = true;
                if (a.Go != null) a.Go.SetActive(false);
                _remotes[msg.NetId] = a;
            }
            if (a.HasPoseFrame && msg.Tick <= a.LastPoseTick)
            {
                if (msg.Tick < a.LastPoseTick) InsertReorderedPose(a, msg);
                return;
            }
            if (_net.Role == Role.Host)
            {
                BoatAuthority.Instance?.Record(msg, fromPeer);
                _net.SetMemberBoat(msg.NetId, msg.Frame == CoordFrame.Boat ? msg.BoatIndex : BoatLocator.NoBoat);
            }
            double localNow = _net.Clock.LocalTimeMs;
            a.Playback.Observe(msg.Tick, localNow + _net.Clock.OffsetMs, localNow);
            if (!a.History.Push(msg)) return;
            if (a.History.Restarted) a.Poses.Clear();
            if (a.Poses.Count == 0 || !a.Poses[a.Poses.Count - 1].Matches(msg))
            {
                a.Poses.Add(new PoseSegment(msg));
                if (a.Poses.Count > 32) a.Poses.RemoveAt(0);
            }
            a.LastPoseTick = msg.Tick;
            a.LastPoseFrame = msg.Frame;
            a.LastPoseBoatIndex = msg.BoatIndex;
            a.HasPoseFrame = true;

            a.Poses[a.Poses.Count - 1].Push(msg);
            a.StateAt = Time.unscaledTime;

            if (a.WaitingForFirstPose && CoordSpace.Ready && GameState.playing && !GameState.currentlyLoading)
            {
                bool hasSeed = false;
                Vector3 seedReal = Vector3.zero;
                if (msg.Frame == CoordFrame.World)
                {
                    seedReal = msg.Pos;
                    hasSeed = true;
                }
                else if (msg.Frame == CoordFrame.Boat)
                {
                    Transform boat = BoatLocator.FindByIndex(msg.BoatIndex);
                    if (boat != null)
                    {
                        seedReal = CoordSpace.LocalToReal(boat.TransformPoint(msg.Pos));
                        hasSeed = true;
                    }
                }
                if (hasSeed)
                {
                    seedReal += Vector3.up * 0.75f;
                    _voiceOrigins[msg.NetId] = new CachedVoiceOrigin
                    {
                        LocalPos = CoordSpace.RealToLocal(seedReal),
                        RealPos = seedReal,
                    };
                }
            }

            var emote = (EmoteId)msg.Emote;
            if (emote == EmoteId.LandHo && msg.EmoteTick != a.EmoteVoicedTick)
                a.PendingEmoteVoiceTick = msg.EmoteTick;
            if (emote == EmoteId.Cheers && msg.EmoteTick != a.EmoteSoundTick)
            {
                a.CheersAt = Time.unscaledTime;
                a.EmoteSoundTick = msg.EmoteTick;
                TryTriggerCheersClink();
            }
            a.Emote = emote;
            a.EmoteTick = msg.EmoteTick;
        }

        private static void InsertReorderedPose(RemoteAvatar avatar, PlayerStateMsg msg)
        {
            if (!avatar.History.Push(msg)) return;
            for (int i = avatar.Poses.Count - 1; i >= 0; i--)
            {
                var existing = avatar.Poses[i];
                if (msg.Tick < existing.Start) continue;
                if (existing.Matches(msg) && msg.Tick >= existing.Net.OldestTick) { existing.Push(msg); return; }
                break;
            }
            var old = avatar.Poses.ToArray();
            avatar.Poses.Clear();
            for (int start = 0; start < avatar.History.Count;)
            {
                int end = avatar.History.EndOfRun(start);
                var first = avatar.History[start]; var last = avatar.History[end];
                PoseSegment segment = null;
                foreach (var previous in old)
                    if (previous.Start == first.Tick && previous.LastTick == last.Tick && previous.Matches(first) &&
                        (msg.Tick < first.Tick || msg.Tick > last.Tick)) { segment = previous; break; }
                if (segment == null)
                {
                    segment = new PoseSegment(first);
                    for (int i = start; i <= end; i++) segment.Push(avatar.History[i]);
                }
                avatar.Poses.Add(segment);
                start = end + 1;
            }
        }

        // -----------------------------------------------------------------
        // Per-frame: drive remote avatars from their buffers
        // -----------------------------------------------------------------

        public void ApplyRemotes()
        {
            if (!CoordSpace.Ready) return;
            double localNow = _net.Clock.LocalTimeMs;
            double now = localNow + _net.Clock.OffsetMs;
            foreach (var a in _remotes.Values)
            {
                if (a.Go == null || a.Poses.Count == 0) continue;
                double renderTick = RenderTick(a, localNow, now);
                int index = 0;
                while (index + 1 < a.Poses.Count && a.Poses[index + 1].Start <= renderTick) index++;
                var pose = a.Poses[index];
                if (!pose.Resolve()) continue;
                if (index != 0) a.Poses.RemoveRange(0, index);
                var previous = a.RenderedPose;
                if (previous == null || previous.Frame != pose.Frame ||
                    (pose.Frame == CoordFrame.Boat && previous.BoatIndex != pose.BoatIndex)) a.HasAnimSnapshot = false;
                if (previous != null && previous != pose && previous.Resolve())
                    pose.Net.ContinueStalledRecovery(previous.Net, pose.Boat, renderTick);
                a.RenderedPose = pose;
                a.History.Prune((long)System.Math.Floor(renderTick));
                ApplyPoseDetails(a, pose, renderTick);
                // The two positions are in different supports. Bridge only nearby samples,
                // after projecting both through the decks already placed this frame.
                var next = a.Poses.Count > 1 ? a.Poses[1] : null;
                if (next == null || renderTick <= pose.LastTick || !next.Resolve() ||
                    !pose.Net.TryApplyTransition(a.Go.transform, next.Net, pose.LastTick, next.Start, renderTick))
                    pose.Net.ApplyAt(a.Go.transform, renderTick);
                a.PoseAppliedFrame = Time.frameCount;
                a.PlacedZeroLocal = CoordSpace.RealToLocal(Vector3.zero);
                if (a.WaitingForFirstPose)
                {
                    a.WaitingForFirstPose = false;
                    a.Go.SetActive(true);
                }
                if (a.Go.activeInHierarchy && a.PendingEmoteVoiceTick is long voiceTick)
                {
                    a.PendingEmoteVoiceTick = null;
                    if (now - voiceTick < EmoteVoiceWindowMs)
                    {
                        EmoteAudio.PlayLandHoAt(a.Go.transform);
                        a.EmoteVoicedTick = voiceTick;
                    }
                }
                ApplyAvatarPolish(a);
            }
            RetryPendingNpcSkins();
        }

        internal bool TryGetRenderTick(uint netId, double localNow, double serverNow, out double tick)
            => TryGetCarriedPlayback(netId, localNow, serverNow, out tick, out _);

        private double RenderTick(RemoteAvatar avatar, double localNow, double serverNow)
        {
            int frame = Time.frameCount;
            if (avatar.PlaybackFrame != frame)
            {
                avatar.PlaybackTick = avatar.Playback.AdvanceExact(serverNow, localNow, InterpDelayMs);
                avatar.PlaybackFrame = frame;
            }
            return avatar.PlaybackTick;
        }

        private bool TryGetCarriedPlayback(uint holder, double localNow, double serverNow, out double tick, out NetTransform carrier)
        {
            tick = 0;
            carrier = null;
            if (!_remotes.TryGetValue(holder, out var avatar) || !avatar.HasPoseFrame || avatar.Go == null)
                return false;
            tick = RenderTick(avatar, localNow, serverNow);
            if (avatar.PoseAppliedFrame == Time.frameCount) carrier = avatar.RenderedPose.Net;
            return true;
        }

        internal static void ApplyCarriedPose(NetTransform pose, Transform target, uint holder, double localNow, double serverNow,
                                              bool followCarrierPosition = true)
        {
            var players = CoopBehaviour.Instance?.Players;
            if (holder != 0 && players != null &&
                players.TryGetCarriedPlayback(holder, localNow, serverNow, out double tick, out var carrier))
                pose.ApplyAt(target, tick, followCarrierPosition ? carrier : null);
            else
                pose.Apply(target, serverNow);
        }

        internal static void ApplyCarriedPose(SupportPoseBuffer pose, Transform target, uint holder, double localNow, double serverNow)
        {
            var players = CoopBehaviour.Instance?.Players;
            if (holder != 0 && players != null &&
                players.TryGetCarriedPlayback(holder, localNow, serverNow, out double tick, out var carrier))
                pose.ApplyAt(target, tick, carrier);
            else pose.Apply(target, serverNow);
        }

        private void ApplyPoseDetails(RemoteAvatar avatar, PoseSegment pose, double tick)
        {
            var snapshots = pose.Details;
            if (snapshots.Count == 0) return;
            var from = snapshots[0];
            var to = from;
            for (int i = 1; i < snapshots.Count && tick > from.Tick; i++)
            {
                to = snapshots[i];
                if (tick < to.Tick) break;
                from = to;
            }
            float fraction = from == to ? 0f : Mathf.Clamp01((float)((tick - from.Tick) / (to.Tick - from.Tick)));
            if (!avatar.HasAnimSnapshot || from.Tick > avatar.LastAnimTick)
                UpdateAnimatorTargets(avatar, from);
            if (from != to && from.HasLocalAnim && to.HasLocalAnim)
            {
                float blendedSpeed = Mathf.Lerp(from.MoveSpeed, to.MoveSpeed, fraction);
                float blendedTurn = Mathf.Lerp(from.TurnRate, to.TurnRate, fraction);
                if (avatar.AnimMoving)
                {
                    if (blendedSpeed < 0.08f) avatar.AnimMoving = false;
                }
                else if (blendedSpeed > 0.18f)
                {
                    avatar.AnimMoving = true;
                }
                avatar.AnimTargetSpeed = avatar.AnimMoving ? 3f : 0f;
                avatar.NpcTargetSpeedMps = avatar.AnimMoving ? Mathf.Clamp(blendedSpeed, 0f, 6f) : 0f;
                avatar.AnimTargetTurn = Mathf.Abs(blendedTurn) < 15f ? 0f : Mathf.Clamp(blendedTurn / 180f, -1f, 1f);
            }
            var head = Quaternion.Slerp(from.HeadRot, to.HeadRot, fraction);
            avatar.HeadWorldRot = pose.Boat != null ? pose.Boat.rotation * head : head;
            avatar.Hands = from.Hands;
            avatar.Sitting = (from.Hands & PlayerStateMsg.Sitting) != 0;
            if (!avatar.Sitting)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.None;
            }
            else if ((from.SitFlags & PlayerStateMsg.SitLeanBack) != 0)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.Back;
            }
            else if ((from.SitFlags & PlayerStateMsg.SitLeanRail) != 0)
            {
                avatar.SittingLedge = false;
                avatar.LeanMode = SitGeometry.LeanMode.Rail;
            }
            else
            {
                avatar.SittingLedge = (from.SitFlags & PlayerStateMsg.SitLedge) != 0;
                avatar.LeanMode = SitGeometry.LeanMode.None;
            }
            avatar.Drunk = SitGeometry.NormalizeDrunkFactor(from.Alcohol);
            avatar.LastSampleVel = from.Vel;
            avatar.HandR = (from.Hands & to.Hands & PlayerStateMsg.HandRight) != 0
                ? Vector3.Lerp(from.HandR, to.HandR, fraction) : from.HandR;
            avatar.HandL = (from.Hands & to.Hands & PlayerStateMsg.HandLeft) != 0
                ? Vector3.Lerp(from.HandL, to.HandL, fraction) : from.HandL;
            if ((from.Hands & PlayerStateMsg.Lying) != 0)
            {
                avatar.LieHead = from.LieHead;
                avatar.LieDir = from.LieDir;
            }
        }

        /// <summary>
        /// Players whose chosen NPC skin could not be built at avatar-creation time (no template)
        /// are shown with the fallback bundle avatar. Periodically re-scan for a template and,
        /// once one is available, tear the fallback down so the next PlayerState rebuilds it
        /// with the proper NPC skin.
        /// </summary>
        private void RetryPendingNpcSkins()
        {
            if (_npcRetryAt.Count == 0) return;
            float now = Time.realtimeSinceStartup;

            List<uint> ready = null;
            foreach (var kv in _npcRetryAt)
            {
                if (now < kv.Value) continue;
                if (ready == null) ready = new List<uint>();
                ready.Add(kv.Key);
            }
            if (ready == null) return;

            NpcSkinLibrary.Scan(force: false); // rate-limited inside
            foreach (uint netId in ready)
            {
                if (!NpcSkinLibrary.CanBuild)
                {
                    _npcRetryAt[netId] = now + NpcRetrySec;
                    continue;
                }
                _npcRetryAt.Remove(netId);
                if (_remotes.TryGetValue(netId, out var a))
                {
                    Plugin.Logger.LogInfo("[PlayerSync] NPC template captured — rebuilding avatar NetId=" + netId);
                    DestroyRemoteAvatarGo(a);
                    _remotes.Remove(netId);
                }
            }
        }

        private static void DestroyRemoteAvatarGo(RemoteAvatar a)
        {
            if (a == null) return;
            a.ActionAudio.StopAll();
            a.BodyEffects.Clear();
            if (a.Rig != null) a.Rig.BodyEffects = null;
            if (a.Go != null)
            {
                a.Go.SetActive(false);
                Object.Destroy(a.Go);
                a.Go = null;
            }
        }

        private readonly HashSet<uint> _gone = new HashSet<uint>();

        /// <summary>Client: the host no longer lists this player. Its avatar goes and stays gone; the
        /// host does not give the same NetId to anyone else.</summary>
        public void ForgetRemote(uint netId)
        {
            _gone.Add(netId);
            RemoveRemote(netId);
        }

        public void RemoveRemote(uint netId)
        {
            if (_remotes.TryGetValue(netId, out var a))
            {
                DestroyRemoteAvatarGo(a);
                _remotes.Remove(netId);
            }
            _remoteAvatarFile.Remove(netId);
            _npcRetryAt.Remove(netId);
            _voiceOrigins.Remove(netId);
            RefreshNpcCollisions();
        }

        public void PlayRemoteActionSound(PlayerSoundMsg msg)
        {
            if (msg == null || !_remotes.TryGetValue(msg.ActorNetId, out var a) || a.Go == null) return;
            if (msg.Kind == PlayerSoundKind.CheersClink && Time.unscaledTime - _lastCheersClinkAt < 1.2f) return;
            Transform headOrRoot = a.Head != null ? a.Head : a.Go.transform;
            a.ActionAudio.Play(headOrRoot, msg.Kind, msg.Flags, msg.Param, msg.ActorNetId);
            if (msg.Kind == PlayerSoundKind.PipeInhale)
                a.BodyEffects.SetPipeInhale((msg.Flags & 1) != 0);
            else if (msg.Kind == PlayerSoundKind.PipeExhale)
                a.BodyEffects.TriggerPipeExhale(a.Go.transform, Mathf.Clamp(msg.Param / 25f, 0.25f, 5.5f));
            else if (msg.Kind == PlayerSoundKind.OarRow)
                a.BodyEffects.TriggerOarStroke();
        }

        public void Clear()
        {
            BoatAuthority.Instance?.Clear();
            DestroyLocalAvatar();
            foreach (var a in _remotes.Values)
            {
                DestroyRemoteAvatarGo(a);
            }
            _gone.Clear();
            _remotes.Clear();
            _remoteAvatarFile.Clear();
            _npcRetryAt.Clear();
            _voiceOrigins.Clear();
            _cachedEars = default;
            _hasCachedEars = false;
            _localPlayer = null;
            // The next session may run in a different world — drop the embarker too and let the very
            // next EnsureLocalPlayer re-resolve it immediately rather than after the retry interval.
            _emb = null;
            _embRetryAt = 0f;
            _embScanFrame = -1;
            // Re-arm the eager window: the next session starts by loading a world, which is exactly
            // when the embarker has to be found within a frame or two.
            _inWorldSince = -1f;
            _lastLocalBoat = null;
            _lastLocalBoatIndex = BoatLocator.NoBoat;
            _lastLocalBoatEpoch = -1;
            _lastLocalBoatSeenAt = 0f;
            _boatSurfaceValidUntil = 0f;
            _localCrouching = null;
            _renderCam = null;
            _renderCamAt = 0f;
            _audioListener = null;
            _audioListenerAt = 0f;
            _sendTimer = 0f;
            _haveLast = false;
            _haveYaw = false;
            _handProbe.Clear();
            _emote = EmoteId.None;
            foreach (var b in _bundleCache.Values)
                if (b != null) b.Unload(false);
            _bundleCache.Clear();
            _prefabCache.Clear();
        }

        // -----------------------------------------------------------------
        // Helpers
        // -----------------------------------------------------------------

        /// <summary>
        /// Resolves the local player, upgrading from the camera fallback as soon as the real one exists.
        ///
        /// This used to return immediately whenever <c>_localPlayer</c> was set, which meant a camera
        /// fallback taken once (the player object appears only after a world finishes loading) stuck for
        /// the entire session — and, worse, left <c>_emb</c> null forever. With <c>_emb</c> null,
        /// <see cref="CurrentBoat"/> and <see cref="LocalPlayerBody"/> are permanently null too, so every
        /// pose went out in world frame with <c>BoatIndex = NoBoat</c> and the boat-correction carry
        /// could never fire. Now we keep looking until the embarker is found.
        /// </summary>
        private void EnsureLocalPlayer()
        {
            // Sampled BEFORE the resolved-check on purpose. This method short-circuits for the entire
            // time a player is resolved, so tracking the transition below it would never see the world
            // go away: on the second world of a session (the host reloads a save, a shipyard scene) the
            // eager window would still be marked spent from the first one, and the re-resolve would fall
            // back to 0.5 s polling across exactly the frames BoatSync needs the body.
            bool inWorld = false;
            try { inWorld = GameState.playing; } catch { }
            if (!inWorld) _inWorldSince = -1f;
            else if (_inWorldSince < 0f) _inWorldSince = Time.unscaledTime;

            if (_localPlayer != null && _emb != null) return;

            // At most one scene scan per frame. This is now reached from three places in the same frame
            // (SendLocalPose, ResolveLocalBoatNow, ResolveLocalPlayerBodyNow) and FindObjectOfType walks every
            // loaded object — the same hot-path cost BoatLocator was rewritten to remove.
            if (_embScanFrame == Time.frameCount) return;
            _embScanFrame = Time.frameCount;

            // Inside a freshly loaded world, retry EVERY frame for a short while: the window between the
            // world coming up and the player object existing is a frame or two, and it is exactly when
            // BoatSync engages the boat — a 0.5 s backoff there meant up to half a second of broadcasting
            // the camera's pose as the player, with no deck latched.
            //
            // But only for a while. If the embarker still isn't there after EmbEagerSec of a loaded
            // world it isn't coming (a mod conflict, a scene we don't understand), and scanning forever
            // at frame rate is a permanent, invisible frame cost — worse than the problem it solved.
            // Fall back to polling then, and at the menu, where the object legitimately does not exist.
            bool eager = inWorld && Time.unscaledTime - _inWorldSince <= EmbEagerSec;
            if (!eager)
            {
                if (Time.unscaledTime < _embRetryAt) return;
                _embRetryAt = Time.unscaledTime + EmbRetrySec;
            }

            var emb = Object.FindObjectOfType<PlayerEmbarkerNew>();
            if (emb != null && emb.playerObserver != null)
            {
                _emb = emb;
                // playerObserver lives in the render frame (same space as the camera);
                // playerController is in a different frame and must NOT be used here.
                if (_localPlayer != emb.playerObserver)
                {
                    _localPlayer = emb.playerObserver;
                    // The pose source just moved to a different transform — drop the velocity baseline
                    // so the first snapshot after the swap doesn't report a bogus jump.
                    _haveLast = false;
                    DumpHierarchy();
                }
                return;
            }

            if (_localPlayer == null && Camera.main != null)
                _localPlayer = Camera.main.transform;   // fallback before the player exists
        }

        /// <summary>
        /// Resolve the local player's deck RIGHT NOW and return it (see <see cref="LocalBoat"/>).
        ///
        /// Exists because the deck latch is refreshed from <c>Tick</c>, which is step 19 of the frame
        /// pipeline, while <c>BoatSync.ApplyRemote</c> — the thing that most needs to know whether we
        /// are standing on a deck it is about to teleport — is step 3. On a fresh join the boat can
        /// engage before <c>Tick</c> has ever latched anything, so BoatSync asks for an on-demand
        /// resolve instead of depending on step order (or guessing by proximity, which was worse).
        /// </summary>
        public Transform ResolveLocalBoatNow()
        {
            EnsureLocalPlayer();
            if (_localPlayer == null) return null;
            CurrentBoat();
            return _lastLocalBoat;
        }

        /// <summary>The boat the local player is currently standing on, or null.</summary>
        private Transform CurrentBoat()
        {
            // Embarked: the observer is a child of that hull and moves rigidly with it, so the pose is
            // boat-local whatever a ray finds under the feet (rigging and a jump included) and
            // whatever debugOutCurrentBoat names. A world-frame pose from a moving deck lags the
            // swell by the interpolation delay on every viewer.
            Transform embarked = EmbarkedHull();
            if (embarked != null)
            {
                LatchBoat(embarked);
                _lastLocalBoatSeenAt = Time.unscaledTime;
                // The grace below masks a flickering ray; a disembark is not a flicker.
                _boatSurfaceValidUntil = 0f;
                ReportGroundUnderEmbarked(embarked);
                return embarked;
            }

            // Not embarked. debugOutCurrentBoat is the hull of the embark zone entered last (the game
            // never clears it), and the ray says whether the player stands on that boat — the frames
            // before PlayerEmbark — or on the pier next to it.
            Transform boat = _emb != null ? _emb.debugOutCurrentBoat : null;
            int surface = 0;
            bool probed = false;
            if (boat != null)
            {
                surface = ProbeStandingSurface(boat, out _, out Transform deck);
                probed = true;
                if (surface > 0)
                {
                    // The deck under the feet can belong to another boat than the embark zone
                    // entered last: two boats side by side.
                    boat = deck;
                    LatchBoat(boat);
                    _lastLocalBoatSeenAt = Time.unscaledTime;
                    _boatSurfaceValidUntil = Time.unscaledTime + 1.0f;
                    return boat;
                }

                // From here on the question is about the deck confirmed last, which is not always
                // the hull the game reports (see above).
                Transform latched = _lastLocalBoat;
                if (latched != null && Time.unscaledTime < _boatSurfaceValidUntil)
                    return latched;

                // Nothing within reach under the feet, on the boat confirmed last: the shrouds or
                // a mast platform of a boat the game has disembarked the player from (it does so
                // on a touch of the pier). A longer ray finds that boat's deck below. It finds
                // none under a swimmer or under a player who jumped clear, and they must leave
                // the frame of a boat that sails on.
                if (latched != null && surface == 0 &&
                    ProbeStandingSurface(latched, out _, out Transform below, AloftRayM) > 0 && below == latched)
                {
                    _lastLocalBoatSeenAt = Time.unscaledTime;
                    return latched;
                }
            }

            // The latch (LocalBoat) outlives the boat frame: it is BoatSync's licence to carry the
            // player with a boat correction. Forget it on positive evidence of non-boat ground, or
            // when no deck has been confirmed for a while.
            if (_lastLocalBoat != null)
            {
                if (!probed) surface = ProbeStandingSurface(_lastLocalBoat);

                // Positive evidence of non-boat ground.
                bool ashore = surface < 0;

                // "No hit at all" reads as inconclusive: Sailwind's ocean has no walkable collider,
                // so a player who fell overboard and is swimming probes 0 forever.
                bool unconfirmedTooLong = Time.unscaledTime - _lastLocalBoatSeenAt > LatchStaleSec;

                if (ashore || unconfirmedTooLong)
                {
                    _lastLocalBoat = null;
                    _lastLocalBoatIndex = BoatLocator.NoBoat;
                    _lastLocalBoatEpoch = -1;
                }
            }
            _boatSurfaceValidUntil = 0f;

            return null;
        }

        /// <summary>
        /// The hull the game has embarked the local player on, or null. <c>PlayerEmbark</c> parents
        /// <c>playerObserver</c> to the hull and <c>PlayerDisembark</c> to the shifting world, so the
        /// observer's parent chain is the game's own answer.
        /// </summary>
        private Transform EmbarkedHull()
        {
            Transform body = _emb != null ? _emb.playerObserver : null;
            if (body == null) return null;
            // CurrentBoat runs several times a frame, and each locator lookup checks every boat.
            Transform parent = body.parent;
            if (_embarkedFrame == Time.frameCount && _embarkedParent == parent) return _embarkedHull;
            _embarkedFrame = Time.frameCount;
            _embarkedParent = parent;
            _embarkedHull = null;
            Transform reported = _emb.debugOutCurrentBoat;
            for (Transform cur = parent; cur != null; cur = cur.parent)
                if (cur == reported || BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) { _embarkedHull = cur; break; }
            return _embarkedHull;
        }

        private int _embarkedFrame = -1;
        private Transform _embarkedParent, _embarkedHull;

        /// <summary>Taller than any mast in the game.</summary>
        private const float AloftRayM = 40f;

        private float _groundReportAt;
        private readonly HashSet<string> _groundReported = new HashSet<string>();

        /// <summary>
        /// Diagnostics only. The ray under an embarked player used to answer "not a boat" on a
        /// client's machine, and which collider it hit there was never found out. The frame no
        /// longer depends on it; this names the collider in the log, once for each.
        /// </summary>
        private void ReportGroundUnderEmbarked(Transform hull)
        {
            if (Time.unscaledTime < _groundReportAt) return;
            _groundReportAt = Time.unscaledTime + 5f;
            if (_groundReported.Count >= 16) return;
            if (ProbeStandingSurface(hull, out Collider ground, out _) >= 0 || ground == null) return;
            string path = BoatLocator.PathOf(ground.transform);
            if (!_groundReported.Add(path)) return;
            Plugin.Logger.LogInfo("[PlayerSync] embarked on '" + hull.name + "', but the ray under the feet says it is not a boat: '" +
                                  path + "' layer=" + ground.gameObject.layer + " tag=" + ground.tag);
        }

        /// <summary>
        /// Latch a confirmed deck. The cached index belongs to the boat it was read for: carried
        /// over to another hull, <see cref="ResolveBoatIndex"/> would send that hull's pose under
        /// the previous boat's index whenever the locator does not know the new one.
        /// </summary>
        private void LatchBoat(Transform boat)
        {
            if (_lastLocalBoat == boat) return;
            _lastLocalBoat = boat;
            _lastLocalBoatIndex = BoatLocator.NoBoat;
            _lastLocalBoatEpoch = -1;
        }

        private ushort ResolveBoatIndex(Transform boat)
        {
            if (boat == null) return BoatLocator.NoBoat;

            ushort index = BoatLocator.IndexOf(boat);
            if (index != BoatLocator.NoBoat)
            {
                _lastLocalBoat = boat;
                _lastLocalBoatIndex = index;
                _lastLocalBoatEpoch = BoatLocator.SetEpoch;
                return index;
            }

            // Avoid occasional NoBoat samples resetting the receiver's interpolation buffer while
            // the same confirmed deck is still active.
            //
            // Only while the boat set is unchanged (a change may mean a new scene).
            if (boat == _lastLocalBoat && _lastLocalBoatIndex != BoatLocator.NoBoat &&
                _lastLocalBoatEpoch == BoatLocator.SetEpoch)
                return _lastLocalBoatIndex;

            return BoatLocator.NoBoat;
        }

        private int ProbeStandingSurface(Transform boat) => ProbeStandingSurface(boat, out _, out _);

        /// <summary>
        /// What is under the feet: 1 a boat (<paramref name="deck"/> is its hull), -1 other
        /// ground, 0 nothing within <paramref name="range"/>.
        /// </summary>
        private int ProbeStandingSurface(Transform boat, out Collider ground, out Transform deck, float range = 3.0f)
        {
            ground = null;
            deck = null;
            if (boat == null || _localPlayer == null) return 0;
            try
            {
                Vector3 origin = _localPlayer.position + Vector3.up * 0.25f;
                int hitCount = Physics.RaycastNonAlloc(origin, Vector3.down, _surfaceHits, range, ~0, QueryTriggerInteraction.Ignore);
                RaycastHit[] hits = hitCount >= _surfaceHits.Length
                    ? Physics.RaycastAll(origin, Vector3.down, range, ~0, QueryTriggerInteraction.Ignore)
                    : _surfaceHits;
                if (hits != _surfaceHits) hitCount = hits != null ? hits.Length : 0;
                if (hitCount <= 0) return 0;

                float bestDist = float.MaxValue;
                Collider bestCol = null;
                for (int i = 0; i < hitCount; i++)
                {
                    var hit = hits[i];
                    var col = hit.collider;
                    if (col == null || col.isTrigger) continue;
                    if (hit.distance >= bestDist) continue;
                    if (col.transform == _localPlayer || col.transform.IsChildOf(_localPlayer)) continue;
                    if (col.GetComponentInParent<PickupableItem>() != null) continue;
                    bestDist = hit.distance;
                    bestCol = col;
                }
                if (bestCol != null)
                {
                    ground = bestCol;
                    deck = SurfaceHull(bestCol.transform, boat);
                    return deck != null ? 1 : -1;
                }
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerSync] standing surface probe: " + e.Message);
            }
            return 0;
        }

        /// <summary>
        /// The hull a surface belongs to, or null for ground that is not a boat. A boat tag with no
        /// known hull above it (the static walk copy is not under the hull) counts as
        /// <paramref name="boat"/>, the one the caller asked about.
        /// </summary>
        private static Transform SurfaceHull(Transform t, Transform boat)
        {
            bool tagged = false;
            for (Transform cur = t; cur != null; cur = cur.parent)
            {
                if (cur == boat || BoatLocator.IndexOf(cur) != BoatLocator.NoBoat) return cur;
                if (cur.CompareTag("Boat") || cur.CompareTag("WalkColBoat")) tagged = true;
            }
            return tagged ? boat : null;
        }

        private void ApplyAvatarPolish(RemoteAvatar a)
        {
            if (a.Go == null) return;
            if (a.Head == null && a.PoseDriver != null && a.PoseDriver.Head != null)
                a.Head = a.PoseDriver.Head;

            // Лежащий в койке лежит прямо: без шага, приседа, наклона взгляда и рук.
            bool lying = (a.Hands & PlayerStateMsg.Lying) != 0;
            AvatarVisualOffsetDriver offset = a.Rig != null ? a.Rig.Offset : null;
            if (offset != null)
            {
                var pose = a.RenderedPose;
                offset.Lying = lying && pose != null;
                offset.Sitting = a.Sitting && !lying;
                offset.LeanMode = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
                if (offset.Lying)
                {
                    // Койка задана в кадре лодки или мира; драйверу она нужна относительно корня
                    // аватара. Обе стороны берутся в одном кадре, поэтому задержка интерполяции
                    // корня в результат не попадает.
                    Transform root = a.Go.transform;
                    Quaternion inv = Quaternion.Inverse(root.rotation);
                    offset.LieHead = inv * (pose.Net.ToWorldPos(a.LieHead) - root.position);
                    offset.LieDir = inv * (pose.Net.ToWorldRot(Quaternion.identity) * a.LieDir);
                }
                offset.LieUp = pose?.Boat;
            }

            // A player whose packets stopped keeps its last speed; it must not keep on stepping.
            bool silent = lying || a.Sitting || Time.unscaledTime - a.StateAt > StepStateMaxAge;
            Vector3 navRightW = Vector3.zero, navLeftW = Vector3.zero, navLookW = Vector3.zero;
            bool chartNav = !lying && !a.Sitting && (silent ? 0f : a.NpcTargetSpeedMps) < 0.45f &&
                            ChartSync.Instance != null &&
                            ChartSync.Instance.TryGetNavigatorPose(a.NetId, a.Go.transform.position, out navRightW, out navLeftW, out navLookW, out _);
            Quaternion effectiveHeadRot = a.HeadWorldRot;
            float navPitch = 0f, navYaw = 0f;
            if (chartNav)
            {
                Vector3 eyeAnchor = a.Head != null ? a.Head.position : (a.Go.transform.position + a.Go.transform.up * 1.45f);
                Vector3 toChart = navLookW - eyeAnchor;
                if (toChart.sqrMagnitude > 1e-4f)
                {
                    Vector3 dir = toChart.normalized;
                    effectiveHeadRot = Quaternion.LookRotation(dir, a.Go.transform.up);
                    Vector3 localDir = Quaternion.Inverse(a.Go.transform.rotation) * dir;
                    navPitch = Mathf.Clamp(Mathf.Asin(Mathf.Clamp(localDir.y, -1f, 1f)) * Mathf.Rad2Deg, -42f, 45f);
                    navYaw = Mathf.Clamp(Mathf.Atan2(localDir.x, localDir.z) * Mathf.Rad2Deg, -55f, 55f);
                }
            }

            float rawVoiceLevel = 0f;
            bool voiceShout = false;
            bool voiceUnderwater = false;
            VoiceSync voice = CoopBehaviour.Instance?.Voice;
            bool voiceAllowed = !lying && voice != null && voice.IsPeerAudibleEnabled(a.NetId);
            bool hasVoice = voiceAllowed && voice.TryGetPeerVoiceVisual(a.NetId, out rawVoiceLevel, out voiceShout, out voiceUnderwater);
            float voiceDt = Mathf.Clamp(Time.unscaledDeltaTime, 1e-4f, 0.25f);
            VoiceAvatarVisuals.AdvanceState(
                ref a.VoiceVisual,
                voiceAllowed,
                hasVoice ? rawVoiceLevel : 0f,
                voiceShout,
                hasVoice && voiceUnderwater,
                voiceDt,
                out bool visualShout,
                out bool visualUnderwater);

            float voicePitch = 0f, voiceRoll = 0f, voiceYaw = 0f;
            if (!lying && a.VoiceVisual.Envelope > 0.015f)
            {
                VoiceAvatarVisuals.ComputeHeadMotion(
                    a.VoiceVisual.Envelope, visualShout, Time.unscaledTime, (a.NetId * 1.37f) % 6.283f,
                    out voicePitch, out voiceRoll, out voiceYaw);
            }

            if (!chartNav && a.HeadDrivenByAnimator)
            {
                if (lying)
                {
                    effectiveHeadRot = a.Go.transform.rotation;
                }
                else
                {
                    float clampedHeadPitch = Mathf.Clamp(LookPitch(a), -35f, 45f);
                    float maxHeadYaw = a.NpcLoco != null ? (a.Sitting ? 75f : 60f) : (a.Sitting ? 75f : 0f);
                    float clampedHeadYaw = maxHeadYaw > 0f ? Mathf.Clamp(LookYaw(a), -maxHeadYaw, maxHeadYaw) : 0f;
                    effectiveHeadRot = a.Go.transform.rotation *
                        Quaternion.Euler(0f, clampedHeadYaw, 0f) *
                        Quaternion.Euler(-clampedHeadPitch + voicePitch, voiceYaw, voiceRoll);
                }
            }

            ApplyAnimatorParams(a);
            ApplyLookPitch(a);
            if (a.PoseDriver != null)
            {
                if (lying)
                {
                    a.PoseDriver.TargetPitch = 0f;
                    a.PoseDriver.TargetYaw = 0f;
                }
                else if (chartNav)
                {
                    a.PoseDriver.TargetPitch = navPitch;
                    a.PoseDriver.TargetYaw = navYaw;
                }
                a.PoseDriver.TargetChartLean = chartNav ? 1f : 0f;
                a.PoseDriver.TargetDrunk = lying ? 0f : a.Drunk;
                a.PoseDriver.VoicePitch = voicePitch;
                a.PoseDriver.VoiceRoll = voiceRoll;
                a.PoseDriver.VoiceYaw = voiceYaw;
            }
            ApplyVisualOffset(a);
            if (a.SitDriver != null)
            {
                bool pureSit = a.Sitting && a.LeanMode == SitGeometry.LeanMode.None && !lying;
                a.SitDriver.TargetSit = pureSit;
                a.SitDriver.TargetLedge = pureSit && a.SittingLedge;
                a.SitDriver.TargetLean = (a.Sitting && !lying) ? a.LeanMode : SitGeometry.LeanMode.None;
            }
            a.Steps.Tick(a.Go.transform, a.Hands, silent ? 0f : a.NpcTargetSpeedMps, a.LastSampleVel.y, Time.deltaTime, a.ActionAudio);
            a.ActionAudio.Tick(a.Go.transform);
            a.BodyEffects.SetWetFactor(a.Steps.WetFactor);
            if (a.NpcFitPending) FitNpcBody(a);
            a.BodyEffects.Tick(
                a.NetId,
                a.Go.transform,
                a.Body,
                a.Head,
                effectiveHeadRot,
                a.Rig != null && a.Rig.Ik != null ? a.Rig.Ik.RightHand : null,
                a.RenderedPose?.Boat,
                silent ? 0f : a.NpcTargetSpeedMps,
                lying,
                a.VoiceVisual.Envelope,
                visualShout,
                visualUnderwater,
                CoopSettingsLogic.ClampVoiceWavesMode(Plugin.Cfg.VoiceVisualMode.Value));

            if (a.NpcLoco != null)
            {
                bool pureSitNpc = !lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.None;
                a.NpcLoco.TargetSpeedMps = (lying || a.Sitting) ? 0f : a.NpcTargetSpeedMps;
                a.NpcLoco.TargetCrouch = (lying || a.Sitting) ? 0f : a.AnimTargetCrouch;
                a.NpcLoco.TargetSit = pureSitNpc ? 1f : 0f;
                a.NpcLoco.TargetSitLedge = (pureSitNpc && a.SittingLedge) ? 1f : 0f;
                a.NpcLoco.TargetLeanBack = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Back) ? 1f : 0f;
                a.NpcLoco.TargetLeanRail = (!lying && a.Sitting && a.LeanMode == SitGeometry.LeanMode.Rail) ? 1f : 0f;
                a.NpcLoco.TargetChartLean = chartNav ? 1f : 0f;
                a.NpcLoco.TargetDrunk = lying ? 0f : a.Drunk;
                a.NpcLoco.TargetTurn = (lying || a.Sitting) ? 0f : a.AnimTargetTurn;
                if (chartNav)
                {
                    a.NpcLoco.TargetPitch = navPitch;
                    a.NpcLoco.TargetYaw = navYaw;
                }
                else
                {
                    float maxYaw = a.Sitting ? 75f : 60f;
                    a.NpcLoco.TargetPitch = lying ? 0f : Mathf.Clamp(LookPitch(a), -35f, 45f);
                    a.NpcLoco.TargetYaw = lying ? 0f : Mathf.Clamp(LookYaw(a), -maxYaw, maxYaw);
                }
                a.NpcLoco.VoicePitch = voicePitch;
                a.NpcLoco.VoiceRoll = voiceRoll;
                a.NpcLoco.VoiceYaw = voiceYaw;
            }

            bool emoteTookHand = false;
            AvatarArmIk ik = a.Rig != null ? a.Rig.Ik : null;
            if (ik != null)
            {
                bool right = !lying && (a.Hands & PlayerStateMsg.HandRight) != 0;
                bool left = !lying && (a.Hands & PlayerStateMsg.HandLeft) != 0;
                Vector3 rightTarget = a.HandR, leftTarget = a.HandL;
                bool rightEmote = false, leftEmote = false;

                // Жест берёт только те руки, которыми пользуется; вторая остаётся на предмете.
                EmotePose pose;
                if (!lying && a.Emote != EmoteId.None &&
                    EmoteCatalog.Evaluate(a.Emote, (_net.Clock.ServerTick - a.EmoteTick) / 1000f, LookPitch(a), out pose))
                {
                    if (pose.Right) { right = rightEmote = true; rightTarget = pose.RightArm; }
                    if (pose.Left) { left = leftEmote = true; leftTarget = pose.LeftArm; }
                }
                emoteTookHand = rightEmote || leftEmote;
                bool rightRelative = rightEmote, leftRelative = leftEmote;

                if (chartNav)
                {
                    if (!rightEmote) { right = true; rightTarget = a.Go.transform.InverseTransformPoint(navRightW); }
                    if (!leftEmote) { left = true; leftTarget = a.Go.transform.InverseTransformPoint(navLeftW); }
                }
                else
                {
                    float cupYaw = a.NpcLoco != null
                        ? a.NpcLoco.TargetYaw
                        : (a.PoseDriver != null ? a.PoseDriver.TargetYaw : Mathf.Clamp(LookYaw(a), -75f, 75f));
                    if (VoiceAvatarVisuals.TryGetShoutCupHand(
                        a.VoiceVisual.ShoutCupHold > 0.001f,
                        lying,
                        chartNav,
                        emoteTookHand,
                        AvatarBodyEffects.IsHoldingTwoHandedEyeItem(a.NetId),
                        right,
                        left,
                        LookPitch(a),
                        out bool cupRight,
                        out float cx,
                        out float cy,
                        out float cz,
                        cupYaw))
                    {
                        if (cupRight)
                        {
                            right = rightRelative = true;
                            rightTarget = new Vector3(cx, cy, cz);
                        }
                        else
                        {
                            left = leftRelative = true;
                            leftTarget = new Vector3(cx, cy, cz);
                        }
                    }
                }

                ik.SetTarget(true, right, rightTarget, rightRelative);
                ik.SetTarget(false, left, leftTarget, leftRelative);
                ShowCoin(a, ik, rightEmote && a.Emote == EmoteId.Offer);
            }

            if (a.Rig != null)
            {
                a.Rig.NetId = a.NetId;
                a.Rig.BodyEffects = a.BodyEffects;
                a.Rig.HeadTransform = a.Head;
                a.Rig.HeadWorldRot = effectiveHeadRot;
                a.Rig.Lying = lying;
                a.Rig.EmoteActive = emoteTookHand;
            }

            if (a.Head != null && !a.HeadDrivenByAnimator && !lying)
            {
                Quaternion localHead = Quaternion.Inverse(a.Go.transform.rotation) * effectiveHeadRot;
                if (Mathf.Abs(voicePitch) > 0.01f || Mathf.Abs(voiceYaw) > 0.01f || Mathf.Abs(voiceRoll) > 0.01f)
                    localHead = localHead * Quaternion.Euler(voicePitch, voiceYaw, voiceRoll);
                float headDt = Mathf.Max(Time.unscaledDeltaTime, 1e-4f);
                float headBlend = 1f - Mathf.Pow(0.65f, headDt * 60f);
                a.Head.localRotation = Quaternion.Slerp(a.Head.localRotation, localHead, headBlend);
            }

            if (a.NetId != 0u && !a.WaitingForFirstPose)
            {
                Vector3 headLocal = GetAvatarShiftedHeadLocal(a);
                _voiceOrigins[a.NetId] = new CachedVoiceOrigin
                {
                    LocalPos = headLocal,
                    RealPos = CoordSpace.LocalToReal(headLocal),
                };
            }

        }

        private void ApplyLookPitch(RemoteAvatar a)
        {
            if (a.PoseDriver == null) return;
            a.PoseDriver.TargetPitch = Mathf.Clamp(LookPitch(a), -35f, 45f);
            a.PoseDriver.TargetYaw = a.Sitting ? Mathf.Clamp(LookYaw(a), -75f, 75f) : 0f;
        }

        /// <summary>Наклон взгляда удалённого игрока относительно его корпуса, градусы (вверх — плюс).</summary>
        private static float LookPitch(RemoteAvatar a)
        {
            Vector3 localLook = Quaternion.Inverse(a.Go.transform.rotation) * (a.HeadWorldRot * Vector3.forward);
            return Mathf.Asin(Mathf.Clamp(localLook.y, -1f, 1f)) * Mathf.Rad2Deg;
        }

        private static float LookYaw(RemoteAvatar a)
        {
            Vector3 localLook = Quaternion.Inverse(a.Go.transform.rotation) * (a.HeadWorldRot * Vector3.forward);
            Vector3 flat = new Vector3(localLook.x, 0f, localLook.z);
            if (flat.sqrMagnitude < 1e-4f) return 0f;
            return Mathf.Atan2(flat.x, flat.z) * Mathf.Rad2Deg;
        }

        private void ApplyVisualOffset(RemoteAvatar a)
        {
            if (a.Rig != null && a.Rig.Offset != null) return;
            if (a.Body == null || a.Body == a.Go.transform) return;
            a.Body.localPosition = new Vector3(0f, a.VisualOffsetY, 0f);
            a.Body.localRotation = Quaternion.identity;
        }

        private void ApplyAnimatorParams(RemoteAvatar a)
        {
            if (a.Animator == null) return;

            float dt = Mathf.Max(Time.deltaTime, 0.0001f);
            float targetSpeed = a.Sitting ? 0f : a.AnimTargetSpeed;
            float targetCrouch = a.Sitting ? 0f : a.AnimTargetCrouch;
            a.AnimSpeed = Mathf.Lerp(a.AnimSpeed, targetSpeed, 1f - Mathf.Exp(-12f * dt));
            a.AnimTurn = Mathf.Lerp(a.AnimTurn, a.Sitting ? 0f : a.AnimTargetTurn, 1f - Mathf.Exp(-10f * dt));
            a.AnimCrouch = Mathf.Lerp(a.AnimCrouch, targetCrouch, 1f - Mathf.Exp(-12f * dt));

            if (a.HasSpeedParam) a.Animator.SetFloat(AnimSpeedHash, a.AnimSpeed);
            if (a.HasTurnParam) a.Animator.SetFloat(AnimTurnHash, a.AnimTurn);
            if (a.HasCrouchFloatParam) a.Animator.SetFloat(AnimCrouchHash, a.AnimCrouch);
            if (a.HasCrouchBoolParam) a.Animator.SetBool(AnimCrouchHash, targetCrouch > 0.5f);
            if (a.HasIsCrouchingParam) a.Animator.SetBool(AnimIsCrouchingHash, targetCrouch > 0.5f);
        }

        private void UpdateAnimatorTargets(RemoteAvatar a, PlayerStateMsg msg)
        {
            // Предпочитаем скорость, снятую у отправителя относительно опоры. Вывод из Vel остаётся
            // запасным путём (мир у отправителя ещё не поднялся) и врёт на ходу под парусом: в кадре
            // движущегося корпуса ход лодки неотличим от шага человека — см. PlayerStateMsg.
            float speed;
            if (msg.HasLocalAnim)
            {
                speed = msg.MoveSpeed;
            }
            else
            {
                Vector3 planarVel = msg.Vel;
                planarVel.y = 0f; // ignore camera/head bob and small deck height corrections
                speed = planarVel.magnitude;
            }

            // Feed the animator an intent value, not raw metres/sec. This matches simple
            // controllers where Speed=0 is idle and Speed around 3 is run, and avoids
            // half-blends after the walk clip was removed.
            if (a.AnimMoving)
            {
                if (speed < 0.08f) a.AnimMoving = false;
            }
            else
            {
                if (speed > 0.18f) a.AnimMoving = true;
            }
            a.AnimTargetSpeed = a.AnimMoving ? 3f : 0f;
            a.NpcTargetSpeedMps = a.AnimMoving ? Mathf.Clamp(speed, 0f, 6f) : 0f;
            a.AnimTargetCrouch = msg.Crouch ? 1f : 0f;

            // Поворот — та же история, что и скорость: разность передаваемых Rot в кадре корпуса
            // считает рыскание судна поворотом человека. Есть замер у источника — берём его.
            if (msg.HasLocalAnim)
            {
                a.AnimTargetTurn = Mathf.Abs(msg.TurnRate) < 15f
                    ? 0f
                    : Mathf.Clamp(msg.TurnRate / 180f, -1f, 1f);
                a.LastAnimRot = msg.Rot;
                a.LastAnimTick = msg.Tick;
                a.LastAnimFrame = msg.Frame;
                a.HasAnimSnapshot = true;
                return;
            }

            if (!a.HasAnimSnapshot || a.LastAnimFrame != msg.Frame)
            {
                a.LastAnimRot = msg.Rot;
                a.LastAnimTick = msg.Tick;
                a.LastAnimFrame = msg.Frame;
                a.HasAnimSnapshot = true;
                a.AnimTargetTurn = 0f;
                return;
            }

            float secs = (msg.Tick - a.LastAnimTick) / 1000f;
            if (secs > 0.0001f)
            {
                Vector3 prevForward = a.LastAnimRot * Vector3.forward;
                Vector3 nextForward = msg.Rot * Vector3.forward;
                float yawPerSec = Vector3.SignedAngle(prevForward, nextForward, Vector3.up) / secs;
                a.AnimTargetTurn = Mathf.Abs(yawPerSec) < 15f ? 0f : Mathf.Clamp(yawPerSec / 180f, -1f, 1f);
            }

            a.LastAnimRot = msg.Rot;
            a.LastAnimTick = msg.Tick;
            a.LastAnimFrame = msg.Frame;
        }

        private bool IsLocalCrouching()
        {
            try
            {
                if (_localCrouching == null)
                    _localCrouching = Object.FindObjectOfType<PlayerCrouching>();

                if (_localCrouching == null) return false;

                _lastLocalCrouchHeight = _localCrouching.GetCurrentHeadHeight();
                if (RefCrouching != null)
                {
                    bool crouching = RefCrouching(_localCrouching);
                    return crouching || (_lastLocalCrouchHeight > 0.001f && _lastLocalCrouchHeight < 0.6f);
                }
                if (CrouchingField != null)
                {
                    bool crouching = (bool)CrouchingField.GetValue(_localCrouching);
                    return crouching || (_lastLocalCrouchHeight > 0.001f && _lastLocalCrouchHeight < 0.6f);
                }

                return _lastLocalCrouchHeight > 0.001f && _lastLocalCrouchHeight < 0.6f;
            }
            catch (System.Exception e)
            {
                Plugin.Logger.LogWarning("[PlayerSync] Failed to read crouch state: " + e.Message);
                return false;
            }
        }

        /// <summary>One-time hierarchy dump to understand which transform = visible player.</summary>
        private void DumpHierarchy()
        {
            if (_dumped) return;
            _dumped = true;
            Vector3 P(Transform t) => t != null ? t.position : Vector3.zero;
            Plugin.Logger.LogInfo("[PlayerSync] HIER observer@" + P(_emb.playerObserver).ToString("F1") +
                " controller@" + P(_emb.playerController).ToString("F1") +
                " shiftingWorld@" + P(_emb.shiftingWorld).ToString("F1") +
                " curBoat=" + (_emb.debugOutCurrentBoat != null ? _emb.debugOutCurrentBoat.name : "null") +
                "@" + P(_emb.debugOutCurrentBoat).ToString("F1"));

            var cam = PickRenderCamera();
            if (cam != null)
            {
                string chain = "";
                var t = cam.transform;
                for (int i = 0; i < 6 && t != null; i++) { chain += t.name + " < "; t = t.parent; }
                Plugin.Logger.LogInfo("[PlayerSync] HIER cam=" + cam.name + "@" + cam.transform.position.ToString("F1") +
                    " parents: " + chain);
            }
        }

        private RemoteAvatar CreateLocalAvatar(string bundleFile)
        {
            _localAvatarKey = bundleFile;
            if (NpcSkinLibrary.IsNpcKey(bundleFile) && !NpcSkinLibrary.CanBuild)
                NpcSkinLibrary.Scan(force: false);

            RemoteAvatar bundled = TryCreateBundledAvatar(0u, bundleFile, isLocal: true);
            if (bundled != null) return bundled;
            return CreatePrimitiveAvatar(0u, isLocal: true);
        }

        private RemoteAvatar CreateAvatar(uint netId)
        {
            string bundleFile;
            if (!_remoteAvatarFile.TryGetValue(netId, out bundleFile))
                bundleFile = AvatarCatalog.HasDefaultBundle ? AvatarCatalog.DefaultBundleFile : NpcAppearance.AutoKey;
            else
                bundleFile = ResolveBundleKey(bundleFile);
            RemoteAvatar bundled = TryCreateBundledAvatar(netId, bundleFile, isLocal: false);
            if (bundled != null) return bundled;
            return CreatePrimitiveAvatar(netId, isLocal: false);
        }

        private RemoteAvatar CreatePrimitiveAvatar(uint netId, bool isLocal)
        {
            string goName = isLocal ? "CoopLocalAvatar" : ("CoopPlayer_" + netId);
            var go = new GameObject(goName);
            go.name = goName;

            // Put the avatar on a layer the render camera actually draws. The local
            // player sits on a "Player" layer the first-person camera culls (so you
            // don't see your own body); we must avoid that layer and pick one in the
            // camera's culling mask.
            go.layer = PickVisibleLayer();

            // CreatePrimitive's Standard material doesn't render reliably in the shipped
            // build. Use unlit, always-visible materials for the simple Stage 3 proxy.
            Shader sh = Shader.Find("Sprites/Default");
            if (sh == null) sh = Shader.Find("Unlit/Color");
            if (sh == null) sh = Shader.Find("Standard");

            var body = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            body.name = "Body";
            body.transform.SetParent(go.transform, false);
            body.transform.localPosition = new Vector3(0f, -0.45f, 0f);
            body.transform.localScale = new Vector3(0.45f, 0.65f, 0.45f);
            body.layer = go.layer;
            var bodyCol = body.GetComponent<Collider>();
            if (bodyCol != null) Object.Destroy(bodyCol);
            SetUnlit(body.GetComponent<Renderer>(), sh, new Color(0.15f, 0.6f, 1f));

            var head = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            head.name = "Head";
            head.transform.SetParent(go.transform, false);
            head.transform.localPosition = new Vector3(0f, 0.35f, 0f);
            head.transform.localScale = new Vector3(0.32f, 0.32f, 0.32f);
            head.layer = go.layer;
            var headCol = head.GetComponent<Collider>();
            if (headCol != null) Object.Destroy(headCol);
            SetUnlit(head.GetComponent<Renderer>(), sh, new Color(0.95f, 0.85f, 0.65f));

            var look = GameObject.CreatePrimitive(PrimitiveType.Cube);
            look.name = "LookDir";
            look.transform.SetParent(head.transform, false);
            look.transform.localPosition = new Vector3(0f, 0f, 0.28f);
            look.transform.localScale = new Vector3(0.08f, 0.08f, 0.22f);
            look.layer = go.layer;
            var lookCol = look.GetComponent<Collider>();
            if (lookCol != null) Object.Destroy(lookCol);
            SetUnlit(look.GetComponent<Renderer>(), sh, new Color(0.1f, 0.1f, 0.12f));

            Plugin.Logger.LogInfo("[PlayerSync] Avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  " shader='" + (sh != null ? sh.name : "NO") +
                                  "' layer=" + go.layer);

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created player avatar " + (isLocal ? "local" : ("NetId=" + netId)));
            return new RemoteAvatar { NetId = isLocal ? 0u : netId, Go = go, Body = body.transform, Head = head.transform };
        }

        private RemoteAvatar TryCreateBundledAvatar(uint netId, string bundleFile, bool isLocal = false)
        {
            // NPC-скин: строится из клона игрового NPC, а не из бандла. При неудаче
            // (шаблон ещё не захвачен — остров с NPC не подгружался) — обычный fallback.
            if (NpcSkinLibrary.IsNpcKey(bundleFile))
            {
                RemoteAvatar npc = TryCreateNpcAvatar(netId, bundleFile, isLocal);
                if (npc != null)
                {
                    if (isLocal) _localNpcRetryAt = 0f;
                    else _npcRetryAt.Remove(netId);
                    return npc;
                }
                // Remember the debt: retry periodically and rebuild the
                // avatar with the NPC skin once a template gets captured.
                if (isLocal) _localNpcRetryAt = Time.realtimeSinceStartup + NpcRetrySec;
                else _npcRetryAt[netId] = Time.realtimeSinceStartup + NpcRetrySec;
                Plugin.Logger.LogWarning("[PlayerSync] NPC skin unavailable (template missing), fallback to " +
                                         AvatarCatalog.DefaultBundleFile + "; retry scheduled");
                bundleFile = AvatarCatalog.DefaultBundleFile;
            }

            GameObject prefab = GetAvatarPrefab(bundleFile);
            if (prefab == null) return null;

            var go = new GameObject(isLocal ? "CoopLocalAvatar" : ("CoopPlayer_" + netId));
            var model = Object.Instantiate(prefab);
            model.name = prefab.name;
            model.transform.SetParent(go.transform, false);
            float verticalOffset = AvatarVerticalOffset;
            model.transform.localPosition = new Vector3(0f, verticalOffset, 0f);
            model.transform.localRotation = Quaternion.identity;
            model.transform.localScale = Vector3.one;
            var offsetDriver = model.AddComponent<AvatarVisualOffsetDriver>();
            offsetDriver.OffsetY = verticalOffset;
            int layer = PickVisibleLayer();
            SetLayerRecursive(go.transform, layer);
            StripColliders(go);
            StripRigidbodies(go);

            var animator = model.GetComponentInChildren<Animator>(true);
            bool hasSpeed = false;
            bool hasTurn = false;
            bool hasCrouchFloat = false;
            bool hasCrouchBool = false;
            bool hasIsCrouching = false;
            if (animator != null)
            {
                animator.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                animator.updateMode = AnimatorUpdateMode.Normal;
                animator.applyRootMotion = false;
                animator.enabled = true;
                foreach (var p in animator.parameters)
                {
                    if (p.type == AnimatorControllerParameterType.Float)
                    {
                        if (p.name == "Speed") hasSpeed = true;
                        if (p.name == "Turn") hasTurn = true;
                        if (p.name == "Crouch") hasCrouchFloat = true;
                    }
                    else if (p.type == AnimatorControllerParameterType.Bool)
                    {
                        if (p.name == "Crouch") hasCrouchBool = true;
                        if (p.name == "IsCrouching") hasIsCrouching = true;
                    }
                }
                Plugin.Logger.LogInfo("[PlayerSync] Animator params: Speed=" + hasSpeed +
                                      ", Turn=" + hasTurn +
                                      ", CrouchFloat=" + hasCrouchFloat +
                                      ", CrouchBool=" + hasCrouchBool +
                                      ", IsCrouching=" + hasIsCrouching);
            }

            Transform head = null, spine = null, chest = null, neck = null;
            if (animator != null && animator.isHuman)
            {
                try
                {
                    head = animator.GetBoneTransform(HumanBodyBones.Head);
                    neck = animator.GetBoneTransform(HumanBodyBones.Neck);
                    spine = animator.GetBoneTransform(HumanBodyBones.Spine);
                    chest = animator.GetBoneTransform(HumanBodyBones.Chest);
                    if (chest == null) chest = animator.GetBoneTransform(HumanBodyBones.UpperChest);
                }
                catch { }
            }
            if (head == null) head = FindFirstChild(model.transform, "Head", "mixamorig:Head", "Neck", "mixamorig:Neck");
            if (neck == null) neck = FindFirstChild(model.transform, "Neck", "mixamorig:Neck");
            if (spine == null) spine = FindFirstChild(model.transform, "Spine", "Spine_01", "mixamorig:Spine");
            if (chest == null) chest = FindFirstChild(model.transform, "Spine1", "Chest", "Spine_02", "mixamorig:Spine1", "mixamorig:Spine2");
            var pose = model.AddComponent<AvatarPoseDriver>();
            pose.Spine = spine;
            pose.Chest = chest;
            pose.Neck = neck;
            pose.Head = head;
            pose.PhaseOffset = isLocal ? 0.42f : (netId * 1.73f) % 6.283f;
            pose.CaptureBase();

            var sitDriver = model.AddComponent<AvatarSitDriver>();
            sitDriver.SourceAnimator = animator;
            sitDriver.RestoreBind = animator == null;
            offsetDriver.SitDriver = sitDriver;

            AvatarArmIk ik = AvatarArmIk.TryCreate(go.transform, model.transform, animator);
            if (ik != null) ik.RestoreBind = false;
            var rig = model.AddComponent<AvatarRigDriver>();
            rig.Offset = offsetDriver;
            rig.Sit = sitDriver;
            rig.Pose = pose;
            rig.Ik = ik;
            rig.IkRoot = go.transform;
            rig.IkAnimator = animator;
            rig.IkRetryFrames = ik == null && animator != null ? 30 : 0;
            rig.PoseRetryFrames = animator != null && animator.isHuman && (head == null || neck == null || spine == null) ? 30 : 0;

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created avatar.bundle avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  ", head=" + (head != null ? head.name : "none") +
                                  ", offsetY=" + verticalOffset.ToString("F2"));
            Plugin.Logger.LogInfo("[PlayerSync] Pose bones: spine=" + (spine != null ? spine.name : "none") +
                                  ", chest=" + (chest != null ? chest.name : "none") +
                                  ", neck=" + (neck != null ? neck.name : "none") +
                                  ", arms=" + ArmsText(ik));
            return new RemoteAvatar
            {
                NetId = isLocal ? 0u : netId,
                Go = go,
                Body = model.transform,
                Head = head,
                Animator = animator,
                PoseDriver = pose,
                SitDriver = sitDriver,
                HeadDrivenByAnimator = animator != null || (head != null && head.parent != go.transform),
                HasSpeedParam = hasSpeed,
                HasTurnParam = hasTurn,
                HasCrouchFloatParam = hasCrouchFloat,
                HasCrouchBoolParam = hasCrouchBool,
                HasIsCrouchingParam = hasIsCrouching,
                VisualOffsetY = verticalOffset,
                Rig = rig,
            };
        }

        /// <summary>
        /// Аватар из NPC-скина. Модель — клон игрового NPC (кости в естественной позе),
        /// без Animator: походку, приседание и взгляд ведёт NpcLocomotionDriver.
        /// Он восстанавливает исходные повороты костей каждый кадр, поэтому поза
        /// не накапливается. Сетевой корень и вертикальная подгонка остаются отдельными.
        /// </summary>
        private RemoteAvatar TryCreateNpcAvatar(uint netId, string key, bool isLocal = false)
        {
            NpcAppearance resolved;
            bool isLegacy;
            uint tintId;
            string sig;
            string legacyKey = key;
            if (isLocal)
            {
                if (!ResolveLocalPreview(key, out resolved, out isLegacy, out legacyKey, out tintId, out sig))
                    return null;
            }
            else
            {
                if (!ResolveRemoteNpcAppearance(netId, key, out resolved, out isLegacy, out tintId, out sig))
                    return null;
            }

            GameObject model = isLegacy
                ? NpcSkinLibrary.BuildLegacyModel(legacyKey, tintId)
                : NpcSkinLibrary.BuildModel(resolved);
            if (model == null) return null;

            var go = new GameObject(isLocal ? "CoopLocalAvatar" : ("CoopPlayer_" + netId));
            // worldPositionStays:false сохраняет локальный TRS модели — масштаб шаблона
            // (lossyScale исходного NPC) НЕ сбрасываем в 1, иначе получится великан.
            model.transform.SetParent(go.transform, false);
            float verticalOffset = AvatarVerticalOffset;
            model.transform.localPosition = new Vector3(0f, verticalOffset, 0f);
            model.transform.localRotation = Quaternion.identity;
            var offsetDriver = model.AddComponent<AvatarVisualOffsetDriver>();
            offsetDriver.OffsetY = verticalOffset;
            SetLayerRecursive(go.transform, PickVisibleLayer());
            StripColliders(go);
            StripRigidbodies(go);

            Transform head = FindChildRecursive(model.transform, "Head");
            if (head == null) head = FindChildRecursive(model.transform, "Neck");

            var loco = model.AddComponent<NpcLocomotionDriver>();
            loco.Setup();
            loco.PhaseOffset = isLocal ? 0.42f : (netId * 1.73f) % 6.283f;
            offsetDriver.NpcLoco = loco;
            AvatarArmIk ik = AvatarArmIk.TryCreate(go.transform, model.transform, null);
            // Плечо и локоть каждый кадр сбрасывает походка; если она не поднялась — сам IK.
            if (ik != null) ik.RestoreBind = !loco.Ready;
            var rig = model.AddComponent<AvatarRigDriver>();
            rig.Offset = offsetDriver;
            rig.Loco = loco;
            rig.Ik = ik;

            Object.DontDestroyOnLoad(go);
            Plugin.Logger.LogInfo("[PlayerSync] Created NPC skin avatar " + (isLocal ? "local" : ("NetId=" + netId)) +
                                  ", head=" + (head != null ? head.name : "none") +
                                  ", offsetY=" + verticalOffset.ToString("F2") +
                                  ", scale=" + model.transform.localScale.x.ToString("F2") +
                                  ", loco=" + loco.Ready +
                                  ", arms=" + ArmsText(ik));
            return new RemoteAvatar
            {
                NetId = isLocal ? 0u : netId,
                Go = go,
                Body = model.transform,
                Head = head,
                Animator = null,
                PoseDriver = null,
                // Не даём ApplyAvatarPolish крутить кость головы: формула локального
                // поворота рассчитана на голову-примитив (прямой ребёнок корня), а у
                // скелетной кости родитель — шея, и та же формула сворачивает шею.
                HeadDrivenByAnimator = true,
                VisualOffsetY = verticalOffset,
                NpcLoco = loco,
                NpcFitPending = true,
                Rig = rig,
                AppliedAvatarSignature = sig,
                AppliedNpcFemale = !isLegacy && resolved != null && resolved.IsFemale,
                AppliedNpcLegacy = isLegacy,
            };
        }

        private static string ArmsText(AvatarArmIk ik)
        {
            if (ik == null) return "none";
            return (ik.RightUsable ? "R" : "-") + (ik.LeftUsable ? "L" : "-");
        }

        /// <summary>
        /// Разовая вертикальная подгонка NPC-аватара: ставим ноги (низ skinned-bounds) на ту же
        /// локальную высоту, где у bundle-модели находится пивот (VisualOffsetY). Масштаб клона
        /// зависит от захваченного NPC, поэтому фиксированный конфиг-оффсет сам по себе не
        /// гарантирует ноги на палубе. Отложено до валидных bounds (первые кадры они пустые).
        /// </summary>
        private void FitNpcBody(RemoteAvatar a)
        {
            try
            {
                if (a.Body == null || a.Go == null) { a.NpcFitPending = false; return; }
                var drv = a.Body.GetComponent<AvatarVisualOffsetDriver>();
                // Wait until upright and stationary so crouching/sitting/lying blends or leg lift do not bake into VisualOffsetY.
                if (a.Sitting || (a.Hands & (PlayerStateMsg.Sitting | PlayerStateMsg.Lying)) != 0 ||
                    a.AnimTargetCrouch > 0.02f || a.AnimCrouch > 0.02f || a.NpcTargetSpeedMps > 0.15f ||
                    (drv != null && !drv.IsStandingUpright))
                    return;

                var rends = a.Body.GetComponentsInChildren<Renderer>();
                if (rends.Length == 0) { a.NpcFitPending = false; return; }

                Bounds wb = default(Bounds);
                bool hasBounds = false;
                for (int i = 0; i < rends.Length; i++)
                {
                    Renderer r = rends[i];
                    if (r == null || !r.enabled || !r.gameObject.activeInHierarchy) continue;
                    Bounds b = r.bounds;
                    if (b.size.sqrMagnitude < 0.0001f) continue;
                    if (!hasBounds) { wb = b; hasBounds = true; }
                    else wb.Encapsulate(b);
                }
                if (!hasBounds || wb.size.y < 0.5f) return; // bounds ещё не готовы — повторим в следующем кадре

                float feetLocalY = a.Go.transform.InverseTransformPoint(
                    new Vector3(wb.center.x, wb.min.y, wb.center.z)).y;
                float shift = AvatarVerticalOffset - feetLocalY;
                a.VisualOffsetY += shift;
                if (drv != null) drv.OffsetY = a.VisualOffsetY;
                var lp = a.Body.localPosition;
                lp.y = a.VisualOffsetY;
                a.Body.localPosition = lp;
                a.NpcFitPending = false;
                Plugin.Logger.LogInfo("[PlayerSync] NPC body fit: shift=" + shift.ToString("F2") +
                                      ", offsetY=" + a.VisualOffsetY.ToString("F2"));
            }
            catch (System.Exception e)
            {
                a.NpcFitPending = false;
                Plugin.Logger.LogWarning("[PlayerSync] FitNpcBody: " + e.Message);
            }
        }

        private GameObject GetAvatarPrefab(string bundleFile)
        {
            if (string.IsNullOrWhiteSpace(bundleFile)) bundleFile = AvatarCatalog.DefaultBundleFile;
            string key = bundleFile.Trim();

            // Cache hit — return the same prefab for repeat instantiations.
            if (_prefabCache.TryGetValue(key, out var cached) && cached != null)
                return cached;

            string path = AvatarCatalog.ResolvePath(key);
            if (string.IsNullOrEmpty(path))
            {
                // Fallback chain: requested bundle missing locally -> default avatar.bundle -> primitive.
                if (!string.Equals(key, AvatarCatalog.DefaultBundleFile, System.StringComparison.OrdinalIgnoreCase))
                {
                    Plugin.Logger.LogWarning("[PlayerSync] '" + key + "' not found, fallback to " +
                                             AvatarCatalog.DefaultBundleFile);
                    return GetAvatarPrefab(AvatarCatalog.DefaultBundleFile);
                }
                Plugin.Logger.LogInfo("[PlayerSync] " + AvatarCatalog.DefaultBundleFile +
                                      " not found, using primitive avatar");
                return null;
            }

            var bundle = AssetBundle.LoadFromFile(path);
            if (bundle == null)
            {
                Plugin.Logger.LogWarning("[PlayerSync] Failed to load " + key + ": " + path +
                                         " (" + ReadBundleHeader(path) + ")");
                if (!string.Equals(key, AvatarCatalog.DefaultBundleFile, System.StringComparison.OrdinalIgnoreCase))
                    return GetAvatarPrefab(AvatarCatalog.DefaultBundleFile);
                return null;
            }

            var prefab = bundle.LoadAsset<GameObject>("Modular Fantasy Character");
            if (prefab == null) prefab = bundle.LoadAsset<GameObject>("Modular Fantasy Character.prefab");
            if (prefab == null) prefab = bundle.LoadAsset<GameObject>("Cowboy");
            var names = bundle.GetAllAssetNames();
            string listed = names != null && names.Length > 0 ? string.Join(", ", names) : "<empty>";
            Plugin.Logger.LogInfo("[PlayerSync] " + key + " assets: " + listed);

            if (prefab == null && names != null)
                prefab = PickAvatarPrefab(bundle, names, "modular fantasy character");
            if (prefab == null && names != null)
                prefab = PickAvatarPrefab(bundle, names, preferCowboy: true);
            if (prefab == null && names != null)
                prefab = PickAvatarPrefab(bundle, names, preferCowboy: false);

            if (prefab == null)
            {
                Plugin.Logger.LogWarning("[PlayerSync] In " + key + " GameObject prefab not found");
                bundle.Unload(false);
                if (!string.Equals(key, AvatarCatalog.DefaultBundleFile, System.StringComparison.OrdinalIgnoreCase))
                    return GetAvatarPrefab(AvatarCatalog.DefaultBundleFile);
                return null;
            }

            _bundleCache[key] = bundle;
            _prefabCache[key] = prefab;
            Plugin.Logger.LogInfo("[PlayerSync] Loaded '" + key + "' prefab '" + prefab.name + "'");
            return prefab;
        }

        /// <summary>How far the model stands below the networked player position, the same for
        /// every player. It was a config entry (two, host and client) until 2026-10-10.</summary>
        private const float AvatarVerticalOffset = -0.6f;

        private GameObject PickAvatarPrefab(AssetBundle bundle, string[] names, string contains)
        {
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (name.ToLowerInvariant().IndexOf(contains) < 0) continue;

                var go = bundle.LoadAsset<GameObject>(name);
                if (go != null)
                {
                    Plugin.Logger.LogInfo("[PlayerSync] selected asset '" + name + "' -> '" + go.name + "'");
                    return go;
                }
            }
            return null;
        }

        private GameObject PickAvatarPrefab(AssetBundle bundle, string[] names, bool preferCowboy)
        {
            foreach (string name in names)
            {
                if (string.IsNullOrEmpty(name)) continue;
                if (preferCowboy && name.ToLowerInvariant().IndexOf("cowboy") < 0) continue;

                var go = bundle.LoadAsset<GameObject>(name);
                if (go != null)
                {
                    Plugin.Logger.LogInfo("[PlayerSync] selected asset '" + name + "' -> '" + go.name + "'");
                    return go;
                }
            }
            return null;
        }

        private string ReadBundleHeader(string path)
        {
            try
            {
                byte[] bytes = File.ReadAllBytes(path);
                int n = Mathf.Min(bytes.Length, 96);
                string header = System.Text.Encoding.ASCII.GetString(bytes, 0, n).Replace('\0', ' ');
                return header.Trim();
            }
            catch (System.Exception e)
            {
                return "header read failed: " + e.Message;
            }
        }

        private void SetUnlit(Renderer rend, Shader sh, Color color)
        {
            if (rend == null) return;
            var mat = new Material(sh) { color = color };
            rend.material = mat;
            rend.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            rend.receiveShadows = false;
        }

        private void SetLayerRecursive(Transform root, int layer)
        {
            if (root == null) return;
            root.gameObject.layer = layer;
            for (int i = 0; i < root.childCount; i++)
                SetLayerRecursive(root.GetChild(i), layer);
        }

        private void StripColliders(GameObject root)
        {
            if (root == null) return;
            foreach (var col in root.GetComponentsInChildren<Collider>(true))
                if (col != null) Object.Destroy(col);
        }

        private void StripRigidbodies(GameObject root)
        {
            if (root == null) return;
            foreach (var rb in root.GetComponentsInChildren<Rigidbody>(true))
                if (rb != null) Object.Destroy(rb);
        }

        private Transform FindFirstChild(Transform root, params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                Transform found = FindChildRecursive(root, names[i]);
                if (found != null) return found;
            }
            return null;
        }

        private Transform FindChildRecursive(Transform root, string name)
        {
            if (root == null) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), name);
                if (found != null) return found;
            }
            return null;
        }

        private Camera _renderCam;
        private float _renderCamAt;
        private AudioListener _audioListener;
        private float _audioListenerAt;

        private AudioListener PickAudioListener()
        {
            float now = Time.unscaledTime;
            if (_audioListener != null && _audioListener.isActiveAndEnabled && now < _audioListenerAt)
                return _audioListener;
            _audioListenerAt = now + 0.5f;
            try { _audioListener = Object.FindObjectOfType<AudioListener>(); }
            catch { _audioListener = null; }
            return (_audioListener != null && _audioListener.isActiveAndEnabled) ? _audioListener : null;
        }

        /// <summary>The highest-depth enabled camera — usually the one drawing the main view.</summary>
        internal Camera PickRenderCamera()
        {
            float now = Time.unscaledTime;
            if (_renderCam != null && _renderCam.isActiveAndEnabled && now < _renderCamAt) return _renderCam;
            Camera main = Camera.main;
            if (main != null) { _renderCam = main; _renderCamAt = now + 0.5f; return main; }
            _renderCam = null;
            Camera best = null;
            foreach (var c in Camera.allCameras)
                if (c.enabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
            return best;
        }

        /// <summary>Pick a layer the active camera renders, avoiding the player's culled layer.</summary>
        private int PickVisibleLayer()
        {
            Camera cam = Camera.main;
            if (cam == null)
            {
                // Highest-depth enabled camera is usually the main render camera.
                Camera best = null;
                foreach (var c in Camera.allCameras)
                    if (c.enabled && c.targetTexture == null && (best == null || c.depth > best.depth)) best = c;
                cam = best;
            }

            int mask = cam != null ? cam.cullingMask : ~0;
            int playerLayer = _localPlayer != null ? _localPlayer.gameObject.layer : -1;

            // Prefer Default(0) if rendered and not the player's layer.
            if ((mask & 1) != 0 && playerLayer != 0) return 0;
            for (int l = 0; l < 32; l++)
                if (l != playerLayer && (mask & (1 << l)) != 0) return l;
            return 0;
        }
    }
}
