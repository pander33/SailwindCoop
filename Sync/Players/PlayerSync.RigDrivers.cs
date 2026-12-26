using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class PlayerSync
    {
        internal static Quaternion TryReadAvatarHipsRotation(Transform body, ref object cachedLoco)
        {
            if (body == null) return Quaternion.identity;
            NpcLocomotionDriver loco = cachedLoco as NpcLocomotionDriver;
            if (loco == null || loco.transform != body)
            {
                loco = body.GetComponent<NpcLocomotionDriver>();
                cachedLoco = loco;
            }
            if (loco == null || !loco.Ready) return Quaternion.identity;
            AvatarPoseMath.BoneEuler h = loco.CurrentPose.Hips;
            return Quaternion.Euler(h.Pitch, h.Yaw, h.Roll);
        }

        /// <summary>
        /// Calibrated 360-degree procedural locomotion, posture, swimming, airborne/landing, sea-legs,
        /// and action-overlay driver for game-native Synty NPC avatars.
        /// Evaluates <see cref="AvatarPoseMath"/> and resets/writes bone local rotations from captured
        /// bind poses every LateUpdate with zero drift and zero FBX bone-axis skew.
        /// </summary>
        internal sealed class NpcLocomotionDriver : MonoBehaviour
        {
            public float TargetSpeedMps;
            public float TargetForwardMps;
            public float TargetStrafeMps;
            public float TargetVerticalMps;
            public float TargetCrouch;
            public float TargetSit;
            public float TargetSitLedge;
            public float TargetLeanBack;
            public float TargetLeanRail;
            public float TargetChartLean;
            public float TargetDrunk;
            public float TargetCarryHeavy;

            public bool InWater;
            public bool Grounded = true;
            public bool Lying;
            public bool KnockedDown;
            public float LyingBlend;

            public float DeckRollDeg;
            public float DeckPitchDeg;
            public float ChillFactor;
            public float StormBrace;

            public float PhaseOffset;
            public float TargetTurn;
            public float TargetPitch;
            public float TargetYaw;
            public float VoicePitch;
            public float VoiceRoll;
            public float VoiceYaw;

            public bool EmoteActive;
            public bool AnyEmoteActive;
            public AvatarActionOverlays ActionOverlays;

            public bool Ready { get; private set; }
            internal SyntyRigMap RigMap => _rig;
            internal AvatarPoseMath.FullBodyPose CurrentPose => _pose;
            internal AvatarActionOverlays.OverlayPose ActiveOverlay => _overlay;
            public float ChestHeightM => _rig != null ? _rig.ChestHeightAboveSolesM : 1.22f;

            public bool IsStandingNeutral =>
                Ready && _state.Initialized && !InWater && Grounded && !Lying && LyingBlend <= 0.005f &&
                !EmoteActive && !AnyEmoteActive && _emoteFullLegsBlend <= 0.005f && Mathf.Abs(_emoteWeightShift) <= 0.002f &&
                _state.SwimBlend <= 0.005f && _state.AirBlend <= 0.005f && Mathf.Abs(_state.LandingPos) <= 0.003f &&
                _state.Crouch <= 0.01f && _state.Sit <= 0.005f &&
                _state.LeanBack <= 0.005f && _state.LeanRail <= 0.005f &&
                Mathf.Abs(_pose.RootOffset.Y) <= 0.006f;

            private SyntyRigMap _rig;
            private AvatarPoseMath.LocomotionState _state;
            private AvatarPoseMath.FullBodyPose _pose;
            private AvatarActionOverlays.OverlayPose _overlay;
            private bool _pendingStep;
            private bool _hasDirectionalTargets;
            private bool _lastLyingKnockedDown;
            private float _emoteWeightShiftTarget;
            private float _emoteKneeBounceTarget;
            private AvatarPoseMath.BoneEuler _emoteHipsTarget;
            private AvatarPoseMath.EmoteFullLegsPose _emoteFullLegsTarget;
            private float _emoteWeightShift;
            private float _emoteKneeBounce;
            private AvatarPoseMath.BoneEuler _emoteHips;
            private AvatarPoseMath.EmoteFullLegsPose _emoteFullLegs;
            private float _emoteFullLegsBlend;

            public void SetEmoteLowerBody(float weightShiftX, float kneeBounce, in AvatarPoseMath.BoneEuler hipsAdd)
            {
                _emoteWeightShiftTarget = weightShiftX;
                _emoteKneeBounceTarget = kneeBounce;
                _emoteHipsTarget = hipsAdd;
                _emoteFullLegsTarget = default;
            }

            public void SetEmoteLowerBody(in EmotePose pose)
            {
                _emoteWeightShiftTarget = pose.WeightShiftX;
                _emoteKneeBounceTarget = pose.KneeBounce;
                _emoteHipsTarget = pose.HipsAdd;
                if (pose.HasFullLegs)
                {
                    _emoteFullLegsTarget = new AvatarPoseMath.EmoteFullLegsPose
                    {
                        Active = true,
                        Weight = pose.FullLegsWeight,
                        RootOffsetY = pose.RootOffsetY,
                        RootOffsetZ = pose.RootOffsetZ,
                        ThighL = pose.ThighL,
                        ThighR = pose.ThighR,
                        ShinL = pose.ShinL,
                        ShinR = pose.ShinR,
                        FootL = pose.FootL,
                        FootR = pose.FootR,
                    };
                }
                else
                {
                    _emoteFullLegsTarget = default;
                }
            }

            public void ClearEmoteLowerBody()
            {
                _emoteWeightShiftTarget = 0f;
                _emoteKneeBounceTarget = 0f;
                _emoteHipsTarget = default;
                _emoteFullLegsTarget = default;
            }

            public void Setup()
            {
                _rig = SyntyRigMap.Capture(transform);
                Ready = _rig != null && _rig.HasLegs;
            }

            public void SetPlanarVelocity(float forwardMps, float strafeMps)
            {
                TargetForwardMps = forwardMps;
                TargetStrafeMps = strafeMps;
                TargetSpeedMps = Mathf.Sqrt(forwardMps * forwardMps + strafeMps * strafeMps);
                _hasDirectionalTargets = true;
            }

            public bool ConsumeStepTrigger()
            {
                bool s = _pendingStep;
                _pendingStep = false;
                return s;
            }

            public void SnapToTargets()
            {
                AvatarPoseMath.LocomotionInputs inp = BuildInputs(Time.time);
                _state.Snap(in inp);
                _emoteWeightShift = _emoteWeightShiftTarget;
                _emoteKneeBounce = _emoteKneeBounceTarget;
                _emoteHips = _emoteHipsTarget;
                _emoteFullLegs = _emoteFullLegsTarget;
                _emoteFullLegsBlend = _emoteFullLegsTarget.Active ? _emoteFullLegsTarget.Weight : 0f;
                _pose = AvatarPoseMath.Evaluate(ref _state, in inp, 1f / 60f, 1f / 60f);
                _pendingStep = false;
            }

            public void EvaluateFrame(float? customTimeSec = null, float? customDt = null)
            {
                if (!Ready) return;

                float dt = customDt ?? Mathf.Max(Time.deltaTime, 0f);
                float poseDt = customDt ?? Mathf.Max(Time.deltaTime > 0f ? Time.deltaTime : Mathf.Min(Time.unscaledDeltaTime, 0.1f), 0f);
                float timeSec = customTimeSec ?? Time.time;

                AvatarPoseMath.LocomotionInputs inp = BuildInputs(timeSec);
                _pose = AvatarPoseMath.Evaluate(ref _state, in inp, dt, poseDt);
                if (_state.SteppedLeft || _state.SteppedRight)
                    _pendingStep = true;

                float emoteBlend = 1f - Mathf.Exp(-12f * poseDt);
                _emoteWeightShift += (_emoteWeightShiftTarget - _emoteWeightShift) * emoteBlend;
                _emoteKneeBounce += (_emoteKneeBounceTarget - _emoteKneeBounce) * emoteBlend;
                _emoteHips = AvatarPoseMath.BoneEuler.Lerp(in _emoteHips, in _emoteHipsTarget, emoteBlend);

                float legsTargetW = _emoteFullLegsTarget.Active ? Mathf.Clamp01(_emoteFullLegsTarget.Weight) : 0f;
                _emoteFullLegsBlend += (legsTargetW - _emoteFullLegsBlend) * emoteBlend;
                if (_emoteFullLegsTarget.Active)
                {
                    if (!_emoteFullLegs.Active)
                    {
                        _emoteFullLegs = _emoteFullLegsTarget;
                    }
                    else
                    {
                        _emoteFullLegs.RootOffsetY += (_emoteFullLegsTarget.RootOffsetY - _emoteFullLegs.RootOffsetY) * emoteBlend;
                        _emoteFullLegs.RootOffsetZ += (_emoteFullLegsTarget.RootOffsetZ - _emoteFullLegs.RootOffsetZ) * emoteBlend;
                        _emoteFullLegs.ThighL = AvatarPoseMath.BoneEuler.Lerp(in _emoteFullLegs.ThighL, in _emoteFullLegsTarget.ThighL, emoteBlend);
                        _emoteFullLegs.ThighR = AvatarPoseMath.BoneEuler.Lerp(in _emoteFullLegs.ThighR, in _emoteFullLegsTarget.ThighR, emoteBlend);
                        _emoteFullLegs.ShinL = AvatarPoseMath.BoneEuler.Lerp(in _emoteFullLegs.ShinL, in _emoteFullLegsTarget.ShinL, emoteBlend);
                        _emoteFullLegs.ShinR = AvatarPoseMath.BoneEuler.Lerp(in _emoteFullLegs.ShinR, in _emoteFullLegsTarget.ShinR, emoteBlend);
                        _emoteFullLegs.FootL = AvatarPoseMath.BoneEuler.Lerp(in _emoteFullLegs.FootL, in _emoteFullLegsTarget.FootL, emoteBlend);
                        _emoteFullLegs.FootR = AvatarPoseMath.BoneEuler.Lerp(in _emoteFullLegs.FootR, in _emoteFullLegsTarget.FootR, emoteBlend);
                    }
                }
                else if (_emoteFullLegsBlend <= 1e-3f)
                {
                    _emoteFullLegs = default;
                    _emoteFullLegsBlend = 0f;
                }

                bool suppressOverlaysForLie = Lying || LyingBlend > 0.25f;
                if (!suppressOverlaysForLie &&
                    (Mathf.Abs(_emoteWeightShift) > 1e-4f || _emoteKneeBounce > 1e-3f || _emoteFullLegsBlend > 1e-3f ||
                     Mathf.Abs(_emoteHips.Pitch) > 0.01f || Mathf.Abs(_emoteHips.Yaw) > 0.01f || Mathf.Abs(_emoteHips.Roll) > 0.01f))
                {
                    float standMask = (1f - Mathf.Clamp01(_state.Sit + _state.LeanBack + _state.LeanRail)) *
                                      (1f - _state.SwimBlend) * (1f - _state.AirBlend) *
                                      (1f - Mathf.Clamp01(LyingBlend)) *
                                      (1f - Mathf.Clamp01(_state.SpeedMps / 0.8f));
                    AvatarPoseMath.ApplyEmoteLowerBody(ref _pose, _emoteWeightShift, _emoteKneeBounce, in _emoteHips, standMask);
                    if (_emoteFullLegs.Active && _emoteFullLegsBlend > 1e-3f)
                    {
                        var scaledLegs = _emoteFullLegs;
                        scaledLegs.Weight = _emoteFullLegsBlend;
                        AvatarPoseMath.ApplyEmoteFullLegs(ref _pose, in scaledLegs, standMask);
                    }
                }

                _overlay = default;
                if (ActionOverlays != null &&
                    ActionOverlays.Evaluate(Time.unscaledTime, _state.Pitch, _state.Yaw, suppressOverlaysForLie, EmoteActive, out _overlay) &&
                    _overlay.Active)
                {
                    _pose.Spine1 = AvatarPoseMath.BoneEuler.Add(in _pose.Spine1, AvatarPoseMath.BoneEuler.Scale(in _overlay.SpineAdd, 0.48f));
                    _pose.Spine2 = AvatarPoseMath.BoneEuler.Add(in _pose.Spine2, AvatarPoseMath.BoneEuler.Scale(in _overlay.SpineAdd, 0.52f));
                    _pose.Neck = AvatarPoseMath.BoneEuler.Add(in _pose.Neck, AvatarPoseMath.BoneEuler.Scale(in _overlay.HeadAdd, 0.38f));
                    _pose.Head = AvatarPoseMath.BoneEuler.Add(in _pose.Head, AvatarPoseMath.BoneEuler.Scale(in _overlay.HeadAdd, 0.62f));
                    if (_overlay.HasClimbLegs)
                    {
                        // Blend cleanly toward climbing leg flexion instead of stacking on top of airborne/walk angles.
                        float climbMask = Mathf.Clamp01(Mathf.Max(
                            Mathf.Abs(_overlay.ThighLAdd.Pitch),
                            Mathf.Abs(_overlay.ThighRAdd.Pitch)) / 34f);
                        _pose.ThighL = AvatarPoseMath.BoneEuler.Lerp(in _pose.ThighL, in _overlay.ThighLAdd, climbMask);
                        _pose.ShinL = AvatarPoseMath.BoneEuler.Lerp(in _pose.ShinL, in _overlay.ShinLAdd, climbMask);
                        _pose.ThighR = AvatarPoseMath.BoneEuler.Lerp(in _pose.ThighR, in _overlay.ThighRAdd, climbMask);
                        _pose.ShinR = AvatarPoseMath.BoneEuler.Lerp(in _pose.ShinR, in _overlay.ShinRAdd, climbMask);
                        var footLClimb = new AvatarPoseMath.BoneEuler(-(_overlay.ThighLAdd.Pitch + _overlay.ShinLAdd.Pitch) * 0.55f, 0f, 0f);
                        var footRClimb = new AvatarPoseMath.BoneEuler(-(_overlay.ThighRAdd.Pitch + _overlay.ShinRAdd.Pitch) * 0.55f, 0f, 0f);
                        _pose.FootL = AvatarPoseMath.BoneEuler.Lerp(in _pose.FootL, in footLClimb, climbMask);
                        _pose.FootR = AvatarPoseMath.BoneEuler.Lerp(in _pose.FootR, in footRClimb, climbMask);
                    }
                    AvatarPoseMath.ClampAnatomicalJoints(ref _pose);
                }
                else if (!suppressOverlaysForLie)
                {
                    AvatarPoseMath.ClampAnatomicalJoints(ref _pose);
                }
            }

            public void ApplyBones()
            {
                if (!Ready || _rig == null) return;
                _rig.ApplyPose(in _pose);
            }

            private AvatarPoseMath.LocomotionInputs BuildInputs(float timeSec)
            {
                float fwd = _hasDirectionalTargets ? TargetForwardMps : TargetSpeedMps;
                float str = _hasDirectionalTargets ? TargetStrafeMps : 0f;
                if (Lying) _lastLyingKnockedDown = KnockedDown;
                else if (LyingBlend <= 0.001f) _lastLyingKnockedDown = false;
                bool effectiveKnockedDown = Lying ? KnockedDown : (LyingBlend > 0.001f && _lastLyingKnockedDown);
                return new AvatarPoseMath.LocomotionInputs
                {
                    ForwardMps = fwd,
                    StrafeMps = str,
                    VerticalMps = TargetVerticalMps,
                    TurnNorm = TargetTurn,
                    LookPitchDeg = TargetPitch,
                    LookYawDeg = TargetYaw,
                    VoicePitchDeg = VoicePitch,
                    VoiceYawDeg = VoiceYaw,
                    VoiceRollDeg = VoiceRoll,
                    TargetCrouch = TargetCrouch,
                    TargetSit = TargetSit,
                    TargetSitLedge = TargetSitLedge,
                    TargetLeanBack = TargetLeanBack,
                    TargetLeanRail = TargetLeanRail,
                    TargetChartLean = TargetChartLean,
                    TargetDrunk = TargetDrunk,
                    CarryHeavy = TargetCarryHeavy,
                    InWater = InWater,
                    Grounded = Grounded,
                    Lying = Lying,
                    KnockedDown = effectiveKnockedDown,
                    LyingBlend = LyingBlend,
                    DeckRollDeg = DeckRollDeg,
                    DeckPitchDeg = DeckPitchDeg,
                    ChillFactor = ChillFactor,
                    StormBrace = StormBrace,
                    SuppressIdleFidget = EmoteActive || AnyEmoteActive || (ActionOverlays != null && _overlay.Active),
                    HipHeightM = _rig != null ? _rig.HipHeightAboveSolesM : 0.92f,
                    ThighLenM = _rig != null ? _rig.ThighLengthM : 0.42f,
                    ShinLenM = _rig != null ? _rig.ShinLengthM : 0.42f,
                    TimeSec = timeSec,
                    PhaseOffset = PhaseOffset,
                };
            }
        }

        private sealed class AvatarVisualOffsetDriver : MonoBehaviour
        {
            public float OffsetY;
            public NpcLocomotionDriver NpcLoco;

            // Lying: head anchor and direction toward feet in the avatar root's frame.
            public bool Lying;
            public bool Sitting;
            public SitGeometry.LeanMode LeanMode;
            public Vector3 LieHead, LieDir;
            public Transform LieUp;

            private const float LieBlendSeconds = 0.55f;
            private const float SitBlendSeconds = 0.30f;
            /// <summary>How far the center of the head sits below the lying player's eyes, m.</summary>
            private const float LieDrop = 0.1f;
            private float _lie;
            private float _fallbackSitBlend;
            private float _fallbackLeanBack;
            private float _fallbackLeanRail;
            private float _headHeight = -1f;

            private bool _hasCachedLieAnchor;
            private Transform _cachedLieBoat;
            private Vector3 _cachedLieHeadLocalOrReal;
            private Vector3 _cachedLieFeetLocalOrWorld;
            private bool _cachedLieInRealSpace;

            public float LieBlend => _lie;

            public bool IsStandingUpright =>
                !Lying && !Sitting &&
                _lie <= 0.001f &&
                (NpcLoco != null
                    ? NpcLoco.IsStandingNeutral
                    : (_fallbackSitBlend <= 0.001f && _fallbackLeanBack <= 0.001f && _fallbackLeanRail <= 0.001f));

            public void SnapToTargets()
            {
                bool activePose = Sitting && !Lying;
                _fallbackSitBlend = activePose && LeanMode == SitGeometry.LeanMode.None ? 1f : 0f;
                _fallbackLeanBack = activePose && LeanMode == SitGeometry.LeanMode.Back ? 1f : 0f;
                _fallbackLeanRail = activePose && LeanMode == SitGeometry.LeanMode.Rail ? 1f : 0f;
                _lie = Lying ? 1f : 0f;
                if (!Lying)
                {
                    _hasCachedLieAnchor = false;
                    _cachedLieBoat = null;
                }
            }

            public void AdvanceBlend()
            {
                _lie = Mathf.MoveTowards(_lie, Lying ? 1f : 0f, Time.unscaledDeltaTime / LieBlendSeconds);
                if (_lie <= 0f)
                {
                    _hasCachedLieAnchor = false;
                    _cachedLieBoat = null;
                }
            }

            public void Step()
            {
                AdvanceBlend();
                ApplyTransform();
            }

            public void ApplyTransform()
            {
                if (NpcLoco != null && NpcLoco.Ready)
                {
                    AvatarPoseMath.FullBodyPose p = NpcLoco.CurrentPose;
                    Vector3 localPos = new Vector3(p.RootOffset.X, OffsetY + p.RootOffset.Y, p.RootOffset.Z);
                    Quaternion localRot = Quaternion.identity;

                    if (Mathf.Abs(p.BodyPitchDeg) > 0.01f || Mathf.Abs(p.BodyRollDeg) > 0.01f)
                    {
                        Quaternion swimTilt = Quaternion.Euler(p.BodyPitchDeg, 0f, p.BodyRollDeg);
                        Vector3 chestPivot = new Vector3(0f, OffsetY + NpcLoco.ChestHeightM, 0f);
                        localPos = chestPivot + swimTilt * (localPos - chestPivot);
                        localRot = swimTilt;
                    }

                    transform.localPosition = localPos;
                    transform.localRotation = localRot;
                }
                else
                {
                    bool activePose = Sitting && !Lying;
                    _fallbackSitBlend = Mathf.MoveTowards(_fallbackSitBlend, activePose && LeanMode == SitGeometry.LeanMode.None ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                    _fallbackLeanBack = Mathf.MoveTowards(_fallbackLeanBack, activePose && LeanMode == SitGeometry.LeanMode.Back ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                    _fallbackLeanRail = Mathf.MoveTowards(_fallbackLeanRail, activePose && LeanMode == SitGeometry.LeanMode.Rail ? 1f : 0f, Time.unscaledDeltaTime / SitBlendSeconds);
                    float sitY = -0.78f * Mathf.SmoothStep(0f, 1f, _fallbackSitBlend)
                                 - 0.04f * Mathf.SmoothStep(0f, 1f, _fallbackLeanBack)
                                 - 0.06f * Mathf.SmoothStep(0f, 1f, _fallbackLeanRail);
                    transform.localPosition = new Vector3(0f, OffsetY + sitY, 0f);
                    transform.localRotation = Quaternion.identity;
                }

                Transform root = transform.parent;
                if (_headHeight < 0f && IsStandingUpright && !Lying && _lie <= 0.001f)
                    _headHeight = MeasureHeadHeight();
                if (_lie <= 0f || root == null) return;
                float headHeight = _headHeight > 0f ? _headHeight : 1.5f * transform.lossyScale.y;

                Vector3 up;
                Vector3 head;
                Vector3 feet;
                if (Lying)
                {
                    up = LieUp != null ? LieUp.up : Vector3.up;
                    feet = Vector3.ProjectOnPlane(root.rotation * LieDir, up);
                    if (feet.sqrMagnitude < 1e-4f) feet = Vector3.ProjectOnPlane(root.forward, up);
                    if (feet.sqrMagnitude < 1e-4f) return;
                    feet.Normalize();
                    head = root.position + root.rotation * LieHead;

                    if (LieUp != null)
                    {
                        _cachedLieBoat = LieUp;
                        _cachedLieHeadLocalOrReal = LieUp.InverseTransformPoint(head);
                        _cachedLieFeetLocalOrWorld = LieUp.InverseTransformDirection(feet);
                        _cachedLieInRealSpace = false;
                        _hasCachedLieAnchor = true;
                    }
                    else
                    {
                        _cachedLieBoat = null;
                        _cachedLieInRealSpace = CoordSpace.Ready;
                        _cachedLieHeadLocalOrReal = _cachedLieInRealSpace ? CoordSpace.LocalToReal(head) : head;
                        _cachedLieFeetLocalOrWorld = feet;
                        _hasCachedLieAnchor = true;
                    }
                }
                else if (_hasCachedLieAnchor)
                {
                    if (_cachedLieBoat != null)
                    {
                        up = _cachedLieBoat.up;
                        head = _cachedLieBoat.TransformPoint(_cachedLieHeadLocalOrReal);
                        feet = Vector3.ProjectOnPlane(_cachedLieBoat.TransformDirection(_cachedLieFeetLocalOrWorld), up);
                    }
                    else
                    {
                        up = Vector3.up;
                        head = (_cachedLieInRealSpace && CoordSpace.Ready)
                            ? CoordSpace.RealToLocal(_cachedLieHeadLocalOrReal)
                            : _cachedLieHeadLocalOrReal;
                        feet = Vector3.ProjectOnPlane(_cachedLieFeetLocalOrWorld, up);
                    }
                    if (feet.sqrMagnitude < 1e-4f) return;
                    feet.Normalize();
                }
                else
                {
                    up = LieUp != null ? LieUp.up : Vector3.up;
                    feet = Vector3.ProjectOnPlane(root.rotation * LieDir, up);
                    if (feet.sqrMagnitude < 1e-4f) feet = Vector3.ProjectOnPlane(root.forward, up);
                    if (feet.sqrMagnitude < 1e-4f) return;
                    feet.Normalize();
                    head = root.position + root.rotation * LieHead;
                }

                Quaternion rot = Quaternion.LookRotation(up, -feet);
                Vector3 pos = head - up * LieDrop + feet * headHeight;
                float t = Mathf.SmoothStep(0f, 1f, _lie);
                transform.position = Vector3.Lerp(transform.position, pos, t);
                transform.rotation = Quaternion.Slerp(transform.rotation, rot, t);
            }

            private float MeasureHeadHeight()
            {
                Transform head = FindBone(transform, "Head");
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
        /// Single ordered LateUpdate pipeline for an avatar:
        /// 1) Evaluate locomotion & action overlays -> 2) Position/tilt visual root ->
        /// 3) Apply calibrated skeleton pose -> 4) Eye-level instruments -> 5) Two-bone arm & wrist IK.
        /// </summary>
        [DefaultExecutionOrder(100)]
        private sealed class AvatarRigDriver : MonoBehaviour
        {
            public AvatarVisualOffsetDriver Offset;
            public NpcLocomotionDriver Loco;
            public AvatarArmIk Ik;

            public uint NetId;
            public AvatarBodyEffects BodyEffects;
            public Transform HeadTransform;
            public Quaternion HeadWorldRot = Quaternion.identity;
            public bool Lying;
            public bool EmoteActive;
            public bool ShowOfferCoin;
            public float Toast;
            public RemoteRotaryAnchor RotaryAnchor;
            internal RemoteAvatar OwnerAvatar;
            public void CancelHeldItemShift()
            {
                _lastOverrideOverlayKind = 0;
                _lastOverlayItemRot = default;
                Ik?.CancelHeldItemShift();
            }

            private readonly NativePropContact _nativeContact = new NativePropContact();
            private byte _lastOverrideOverlayKind;
            private AvatarPoseMath.BoneEuler _lastOverlayItemRot;
            private uint _lastCrewStrikeSeq;
            private float _lastBroomSweepStart = -999f;

            private void LateUpdate()
            {
                // Item networking can change custody after Update sampled the animation.
                ShipItem held = NetId != 0u ? ItemSync.Instance?.HeldItemOf(NetId) : ItemSync.Instance?.LocalHeldItem;
                if (OwnerAvatar != null)
                {
                    if (NetId != 0u)
                        ObserveRemoteHeldProp(OwnerAvatar, held);
                    else
                        ObserveLocalHeldProp(Loco?.ActionOverlays, OwnerAvatar, held);
                }
                if (Offset != null) Offset.AdvanceBlend();
                bool inLiePose = Lying || (Offset != null && Offset.LieBlend > 0.25f);

                if (Loco != null)
                {
                    if (Loco.ActionOverlays != null)
                    {
                        float nowSec = Time.unscaledTime;
                        byte instParam = 0;
                        uint strikeSeq = 0;
                        bool instActive = !inLiePose && !EmoteActive &&
                                          CrewMusic.TryGetActorInstrument(NetId, out instParam, out strikeSeq);
                        if (instActive)
                        {
                            if (instParam == 0)
                            {
                                if (strikeSeq != _lastCrewStrikeSeq)
                                {
                                    _lastCrewStrikeSeq = strikeSeq;
                                    Loco.ActionOverlays.Notify(AvatarActionOverlays.KindPlayInstrument, 1, 0, nowSec);
                                }
                            }
                            else
                            {
                                Loco.ActionOverlays.SetInstrumentPlaying(true, instParam, nowSec);
                            }
                        }
                        else
                        {
                            Loco.ActionOverlays.SetInstrumentPlaying(false, 0, nowSec);
                        }

                        bool mooringActive = !inLiePose && !EmoteActive && !instActive &&
                            (NetId == 0u
                                ? LocalHandProbe.ActiveMooringHaul
                                : (Ik != null && ObserverMooringHands.IsRemoteHauling(NetId, Ik)));
                        Loco.ActionOverlays.SetMooringHaul(mooringActive, nowSec);
                    }

                    Loco.LyingBlend = Offset != null ? Offset.LieBlend : (Lying ? 1f : 0f);
                    Loco.EmoteActive = EmoteActive;
                    Loco.EvaluateFrame();
                    Loco.ApplyBones();

                    if (NetId != 0u && Loco.ActionOverlays != null && Loco.ActiveOverlay.Active &&
                        Loco.ActiveOverlay.Kind == AvatarActionOverlays.KindBroomSweep)
                    {
                        float sweepStart = Loco.ActionOverlays.OneShotStartTime;
                        if (!Mathf.Approximately(sweepStart, _lastBroomSweepStart))
                        {
                            _lastBroomSweepStart = sweepStart;
                            ItemSync.Instance?.PulseBroomFromSweep(NetId);
                        }
                    }
                    else
                    {
                        _lastBroomSweepStart = -999f;
                    }
                }
                if (Offset != null) Offset.ApplyTransform();

                Transform root = transform.parent != null ? transform.parent : transform;
                bool eyeOverride = false;
                if (BodyEffects != null)
                    eyeOverride = BodyEffects.LateTickHeldItems(NetId, root, HeadTransform, HeadWorldRot, Ik, inLiePose,
                        EmoteActive, Loco != null && Loco.ActiveOverlay.Kind == AvatarActionOverlays.KindRodReel);

                bool present = Ik != null && BodyEffects != null && !inLiePose && !eyeOverride &&
                               (NetId == 0u || held == null || held.held == null) &&
                               BodyEffects.HeldPresentation.Prepare(held, root, Ik, Toast);
                if (Ik != null && Loco != null && !inLiePose && !EmoteActive && !eyeOverride)
                {
                    AvatarActionOverlays.OverlayPose ov = Loco.ActiveOverlay;
                    if (ov.Active)
                    {
                        bool bothHandsBusy = Ik.RightActive && Ik.LeftActive;
                        bool allowHeldMove = ov.OverridesHeldItem && !Ik.LeftActive &&
                            (present ? BodyEffects.HeldPresentation.Tool &&
                                       AvatarActionOverlays.MatchesHeldAction(ov.Kind, NativePropContact.RoleOf(held))
                                     : AvatarBodyEffects.CanShiftRemoteHeldItem(NetId, ov.Kind));
                        if (allowHeldMove) _lastOverrideOverlayKind = ov.Kind;
                        // Food/pipe presentation has already placed the wrist. Retain the native
                        // grip for bottles and unknown models without usable visual geometry.
                        if (ov.RightHand && AvatarActionOverlays.UsesNativeConsumableGrip(ov.Kind))
                        {
                            if (!present && Ik.RightActive && !Ik.LeftActive &&
                                Ik.TryGetTargetWorld(true, out Vector3 sampled) &&
                                _nativeContact.TryGrip(NetId, ov.Kind, sampled, out Vector3 grip))
                                Ik.SetTarget(true, true, root.InverseTransformPoint(grip), relative: false, smooth: false);
                        }
                        else if (ov.RightHand && (!bothHandsBusy || !Ik.RightActive))
                            Ik.SetOverlayTarget(true, new Vector3(ov.RightRelTarget.X, ov.RightRelTarget.Y, ov.RightRelTarget.Z),
                                ov.HasRightWrist, ov.RightWrist, overridesActive: allowHeldMove);
                        if (ov.LeftHand && (!bothHandsBusy || !Ik.LeftActive))
                            Ik.SetOverlayTarget(false, new Vector3(ov.LeftRelTarget.X, ov.LeftRelTarget.Y, ov.LeftRelTarget.Z),
                                ov.HasLeftWrist, ov.LeftWrist, overridesActive: false);
                    }
                }

                if (Ik != null)
                {
                    if (!inLiePose && !EmoteActive && !eyeOverride && RotaryAnchor.IsValid &&
                        ObserverRotaryHands.TryReanchorLate(in RotaryAnchor, out Vector3 rotRightLocal, out Vector3 rotLeftLocal))
                    {
                        if (RotaryAnchor.AnchorRight) Ik.UpdateLockstepTarget(true, rotRightLocal);
                        if (RotaryAnchor.AnchorLeft) Ik.UpdateLockstepTarget(false, rotLeftLocal);
                    }
                    Ik.Solve();
                    AvatarPoseMath.BoneEuler itemRot = default;
                    if (BodyEffects != null && !eyeOverride && _lastOverrideOverlayKind != 0 &&
                        Ik.TryGetRightOverlayWorldShift(out Vector3 itemShift, out float returnWeight))
                    {
                        if (Loco != null && Loco.ActiveOverlay.Active)
                            _lastOverlayItemRot = Loco.ActiveOverlay.HeldItemRotDelta;
                        itemRot = AvatarPoseMath.BoneEuler.Scale(in _lastOverlayItemRot, returnWeight);
                        if (!present) BodyEffects.ApplyOverlayHeldItemShift(NetId, itemShift, _lastOverrideOverlayKind, root, itemRot);
                    }
                    else
                    {
                        _lastOverrideOverlayKind = 0;
                        _lastOverlayItemRot = default;
                    }
                    if (present) BodyEffects.PresentHeld(root, Ik, itemRot);
                    else if (!inLiePose && held == null && OwnerAvatar != null && OwnerAvatar.UnsoldHeldPrefab > 0)
                        AvatarHeldPresentation.PlacePreview(OwnerAvatar.UnsoldHeldGo, OwnerAvatar.UnsoldHeldPrefab, Ik);
                    if (OwnerAvatar != null)
                        ShowCoin(OwnerAvatar, Ik, ShowOfferCoin);
                }

                if (BodyEffects != null)
                    BodyEffects.TickPipeEmber(NetId, root, HeadTransform, Ik != null ? Ik.RightHand : null);
            }
        }
    }
}
