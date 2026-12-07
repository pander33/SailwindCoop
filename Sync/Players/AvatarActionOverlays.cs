using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# procedural upper-body, wrist, and limb overlays driven by already-synced
    /// <c>PlayerSoundKind</c> action events (drinking, eating, pipe smoking, axe/hammer/knife/broom/oakum
    /// tool strokes, oar rowing, fishing rod cast/reel, rigging/ladder climbing, catching, and yawning).
    /// Zero UnityEngine references so <c>Tools/RuntimeSmoke</c> tests all curves directly.
    /// </summary>
    public sealed class AvatarActionOverlays
    {
        // Wire enum ordinals matching SailwindCoop.Net.PlayerSoundKind
        public const byte KindNone = 0;
        public const byte KindEatLoop = 1;
        public const byte KindDrink = 2;
        public const byte KindElixir = 3;
        public const byte KindPour = 4;
        public const byte KindPipeSpark = 5;
        public const byte KindPipeInhale = 6;
        public const byte KindPipeExhale = 7;
        public const byte KindAxeSwing = 10;
        public const byte KindAxeBreak = 11;
        public const byte KindKnifeCut = 12;
        public const byte KindLightSpark = 13;
        public const byte KindRodCast = 18;
        public const byte KindRodReel = 19;
        public const byte KindBroomSweep = 21;
        public const byte KindSleepBreath = 22;
        public const byte KindOarRow = 23;
        public const byte KindHammerTap = 24;
        public const byte KindOakumCaulk = 25;
        public const byte KindRiggingClimb = 26;
        public const byte KindItemCatch = 28;

        public struct OverlayPose
        {
            public bool Active;
            public AvatarPoseMath.BoneEuler SpineAdd;
            public AvatarPoseMath.BoneEuler HeadAdd;

            public bool RightHand;
            public AvatarPoseMath.Vec3 RightRelTarget;
            public bool HasRightWrist;
            public AvatarPoseMath.BoneEuler RightWrist;
            /// <summary>True when a 1-handed held prop (pipe, elixir/bottle, oakum) should travel with the overlay trajectory.</summary>
            public bool OverridesHeldItem;

            public bool LeftHand;
            public AvatarPoseMath.Vec3 LeftRelTarget;
            public bool HasLeftWrist;
            public AvatarPoseMath.BoneEuler LeftWrist;

            public bool HasClimbLegs;
            public AvatarPoseMath.BoneEuler ThighLAdd, ShinLAdd;
            public AvatarPoseMath.BoneEuler ThighRAdd, ShinRAdd;
        }

        private byte _oneShotKind;
        private float _oneShotStart = -999f;
        private float _oneShotDuration;
        private int _climbStepParity;
        private int _sweepParity;

        private bool _eating;
        private float _eatUntil;
        private float _eatPhaseOffset;

        private bool _pipeInhaling;
        private float _pipeInhaleUntil;

        private bool _rodReeling;
        private float _rodReelUntil;

        public void Clear()
        {
            _oneShotKind = KindNone;
            _oneShotStart = -999f;
            _oneShotDuration = 0f;
            _eating = false;
            _eatUntil = 0f;
            _pipeInhaling = false;
            _pipeInhaleUntil = 0f;
            _rodReeling = false;
            _rodReelUntil = 0f;
        }

        public void Notify(byte kind, byte flags, byte param, float nowSec)
        {
            float now = Sanitize(nowSec);
            switch (kind)
            {
                case KindEatLoop:
                    if ((flags & 1) != 0)
                    {
                        if (!_eating) _eatPhaseOffset = now;
                        _eating = true;
                        _eatUntil = now + 4.3f;
                    }
                    else
                    {
                        _eating = false;
                    }
                    return;

                case KindPipeInhale:
                    if ((flags & 1) != 0)
                    {
                        _pipeInhaling = true;
                        _pipeInhaleUntil = now + 4.5f;
                    }
                    else
                    {
                        _pipeInhaling = false;
                    }
                    return;

                case KindRodReel:
                    if ((flags & 1) != 0)
                    {
                        _rodReeling = true;
                        _rodReelUntil = now + 4.3f;
                    }
                    else
                    {
                        _rodReeling = false;
                    }
                    return;

                case KindPipeExhale:
                    _pipeInhaling = false;
                    StartOneShot(KindPipeExhale, now, Math.Min(1.6f, Math.Max(0.75f, param / 25f)));
                    return;

                case KindDrink:
                case KindElixir:
                    StartOneShot(KindDrink, now, 1.18f);
                    return;

                case KindPour:
                    StartOneShot(KindPour, now, 1.05f);
                    return;

                case KindPipeSpark:
                case KindLightSpark:
                    StartOneShot(KindLightSpark, now, 0.55f);
                    return;

                case KindAxeSwing:
                case KindAxeBreak:
                    StartOneShot(KindAxeSwing, now, 0.56f);
                    return;

                case KindHammerTap:
                    StartOneShot(KindHammerTap, now, 0.38f);
                    return;

                case KindKnifeCut:
                    StartOneShot(KindKnifeCut, now, 0.46f);
                    return;

                case KindBroomSweep:
                    _sweepParity ^= 1;
                    StartOneShot(KindBroomSweep, now, 0.68f);
                    return;

                case KindOakumCaulk:
                    StartOneShot(KindOakumCaulk, now, 0.52f);
                    return;

                case KindOarRow:
                    StartOneShot(KindOarRow, now, 0.82f);
                    return;

                case KindRodCast:
                    StartOneShot(KindRodCast, now, 0.68f);
                    return;

                case KindRiggingClimb:
                    _climbStepParity ^= 1;
                    StartOneShot(KindRiggingClimb, now, 0.68f);
                    return;

                case KindItemCatch:
                    StartOneShot(KindItemCatch, now, 0.34f);
                    return;

                case KindSleepBreath:
                    // param == 0 is awake yawn (param == 1 is sleeping snore)
                    if (param == 0)
                        StartOneShot(KindSleepBreath, now, 1.65f);
                    return;
            }
        }

        private void StartOneShot(byte kind, float now, float duration)
        {
            _oneShotKind = kind;
            _oneShotStart = now;
            _oneShotDuration = duration;
        }

        public bool Evaluate(
            float nowSec,
            float lookPitchDeg,
            float lookYawDeg,
            bool lying,
            bool emoteActive,
            out OverlayPose pose)
        {
            pose = default;
            if (lying)
                return false;

            float now = Sanitize(nowSec);
            if (_eating && now >= _eatUntil) _eating = false;
            if (_pipeInhaling && now >= _pipeInhaleUntil) _pipeInhaling = false;
            if (_rodReeling && now >= _rodReelUntil) _rodReeling = false;

            bool hasOneShot = _oneShotKind != KindNone && _oneShotDuration > 0.01f &&
                              now >= _oneShotStart && (now - _oneShotStart) < _oneShotDuration;
            if (!hasOneShot && _oneShotKind != KindNone && now >= _oneShotStart + _oneShotDuration)
                _oneShotKind = KindNone;

            if (!hasOneShot && !_eating && !_pipeInhaling && !_rodReeling)
                return false;

            // Priority: active one-shot first, then sustained loops (pipe inhale, eat, rod reel)
            if (hasOneShot)
            {
                float elapsed = now - _oneShotStart;
                float u = AvatarPoseMath.Clamp01(elapsed / _oneShotDuration);
                EvaluateOneShot(_oneShotKind, u, elapsed, lookPitchDeg, lookYawDeg, emoteActive, ref pose);
                if (pose.Active) return true;
            }

            if (_pipeInhaling && !emoteActive)
            {
                ComputeMouthRelativeTarget(rightHand: true, mouthSideOffset: 0.07f, upOffset: 0.25f, fwdDist: 0.31f,
                    lookPitchDeg, lookYawDeg, out AvatarPoseMath.Vec3 target);
                pose.Active = true;
                pose.RightHand = true;
                pose.RightRelTarget = target;
                pose.OverridesHeldItem = true;
                pose.HasRightWrist = true;
                pose.RightWrist = new AvatarPoseMath.BoneEuler(-14f, -24f, -12f);
                pose.HeadAdd = new AvatarPoseMath.BoneEuler(2.5f, 0f, 0f);
                return true;
            }

            if (_eating && !emoteActive)
            {
                float chew = (float)Math.Sin((now - _eatPhaseOffset) * 9.2f);
                ComputeMouthRelativeTarget(rightHand: true, mouthSideOffset: 0.03f, upOffset: 0.23f + 0.025f * chew, fwdDist: 0.31f,
                    lookPitchDeg, lookYawDeg, out AvatarPoseMath.Vec3 target);
                pose.Active = true;
                pose.RightHand = true;
                pose.RightRelTarget = target;
                pose.OverridesHeldItem = true;
                pose.HasRightWrist = true;
                pose.RightWrist = new AvatarPoseMath.BoneEuler(-18f, -26f, -14f);
                pose.HeadAdd = new AvatarPoseMath.BoneEuler(3.4f * chew, 0f, 0f);
                return true;
            }

            if (_rodReeling && !emoteActive)
            {
                float ang = now * 11.5f;
                pose.Active = true;
                pose.LeftHand = true;
                pose.LeftRelTarget = new AvatarPoseMath.Vec3(
                    -0.18f,
                    -0.02f + 0.085f * (float)Math.Sin(ang),
                    0.48f + 0.085f * (float)Math.Cos(ang));
                pose.HasLeftWrist = true;
                pose.LeftWrist = new AvatarPoseMath.BoneEuler(0f, 22f, -14f);
                return true;
            }

            return false;
        }

        private void EvaluateOneShot(
            byte kind,
            float u,
            float elapsed,
            float lookPitchDeg,
            float lookYawDeg,
            bool emoteActive,
            ref OverlayPose p)
        {
            float bell = EnvelopeHold(u, 0.24f, 0.76f);
            float pulse = (float)Math.Sin(u * Math.PI);

            switch (kind)
            {
                case KindDrink:
                {
                    if (emoteActive) return;
                    ComputeMouthRelativeTarget(rightHand: true, mouthSideOffset: 0.01f, upOffset: 0.31f * bell, fwdDist: 0.33f,
                        lookPitchDeg, lookYawDeg, out AvatarPoseMath.Vec3 target);
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = AvatarPoseMath.Vec3.Lerp(new AvatarPoseMath.Vec3(0.06f, -0.06f, 0.44f), in target, bell);
                    p.OverridesHeldItem = true;
                    p.HasRightWrist = true;
                    p.RightWrist = new AvatarPoseMath.BoneEuler(-22f * bell, -32f * bell, -18f * bell);
                    p.HeadAdd = new AvatarPoseMath.BoneEuler(-15f * bell, 0f, 0f); // tilt head back
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(-3.5f * bell, 0f, 0f);
                    return;
                }

                case KindPipeExhale:
                {
                    p.Active = true;
                    p.HeadAdd = new AvatarPoseMath.BoneEuler(-5.5f * bell, 0f, 0f);
                    if (!emoteActive)
                    {
                        p.RightHand = true;
                        p.RightRelTarget = new AvatarPoseMath.Vec3(0.06f, 0.04f, 0.44f);
                        p.OverridesHeldItem = true;
                        p.HasRightWrist = true;
                        p.RightWrist = new AvatarPoseMath.BoneEuler(-10f * bell, -15f * bell, -6f * bell);
                    }
                    return;
                }

                case KindPour:
                {
                    if (emoteActive) return;
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = new AvatarPoseMath.Vec3(-0.04f, 0.04f * bell, 0.58f);
                    p.OverridesHeldItem = true;
                    p.HasRightWrist = true;
                    // Yaw -75° pronates right hand inward around forearm axis to tip bottle/kettle upside-down
                    p.RightWrist = new AvatarPoseMath.BoneEuler(14f * bell, -75f * bell, 0f);
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(5f * bell, 0f, 0f);
                    return;
                }

                case KindLightSpark:
                {
                    if (emoteActive) return;
                    float flick = (float)Math.Sin(u * Math.PI * 2f);
                    p.Active = true;
                    p.LeftHand = true;
                    p.LeftRelTarget = new AvatarPoseMath.Vec3(-0.22f, 0.05f + 0.04f * flick, 0.46f);
                    p.HasLeftWrist = true;
                    p.LeftWrist = new AvatarPoseMath.BoneEuler(0f, 20f * pulse, -18f * flick);
                    p.HeadAdd = new AvatarPoseMath.BoneEuler(6f * pulse, 0f, 0f);
                    return;
                }

                case KindAxeSwing:
                {
                    if (emoteActive) return;
                    // Wind-up (0..0.32) -> fast chop strike (0.32..0.62) -> recovery (0.62..1.0)
                    float chop = u < 0.32f
                        ? -AvatarPoseMath.SmoothStep01(u / 0.32f)
                        : (u < 0.62f
                            ? AvatarPoseMath.Lerp(-1f, 1f, AvatarPoseMath.SmoothStep01((u - 0.32f) / 0.30f))
                            : (1f - AvatarPoseMath.SmoothStep01((u - 0.62f) / 0.38f)));
                    float active = EnvelopeHold(u, 0.14f, 0.85f);
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = new AvatarPoseMath.Vec3(
                        0.06f - 0.12f * Math.Max(0f, chop),
                        0.22f - 0.44f * chop,
                        0.48f + 0.24f * Math.Max(0f, chop));
                    p.OverridesHeldItem = true;
                    p.HasRightWrist = true;
                    p.RightWrist = new AvatarPoseMath.BoneEuler(32f * chop, 0f, 0f);
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(14f * chop * active, -6f * chop * active, 0f);
                    return;
                }

                case KindHammerTap:
                {
                    if (emoteActive) return;
                    float strike = (float)Math.Sin(u * Math.PI * 2f); // up then down
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = new AvatarPoseMath.Vec3(0.04f, 0.14f + 0.20f * strike, 0.56f - 0.10f * strike);
                    p.OverridesHeldItem = true;
                    p.HasRightWrist = true;
                    p.RightWrist = new AvatarPoseMath.BoneEuler(-28f * strike, 0f, 0f);
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(-5f * strike * pulse, 0f, 0f);
                    return;
                }

                case KindKnifeCut:
                {
                    if (emoteActive) return;
                    float slice = (float)Math.Sin(u * Math.PI * 2f);
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = new AvatarPoseMath.Vec3(-0.04f, -0.02f, 0.52f + 0.16f * slice);
                    p.OverridesHeldItem = true;
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(6f * pulse, 0f, 0f);
                    return;
                }

                case KindBroomSweep:
                {
                    if (emoteActive) return;
                    // Both hands stay anchored to the live 3D ShipItemBroom handle via LocalHandProbe;
                    // overlay adds upper-body sweeping lean and alternating yaw twist.
                    float dir = _sweepParity == 0 ? 1f : -1f;
                    float sweep = dir * (float)Math.Sin(u * Math.PI);
                    p.Active = true;
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(13f * pulse, sweep * 8.5f, 0f);
                    p.HeadAdd = new AvatarPoseMath.BoneEuler(6f * pulse, 0f, 0f);
                    return;
                }

                case KindOakumCaulk:
                {
                    if (emoteActive) return;
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = new AvatarPoseMath.Vec3(0.02f, -0.04f, 0.48f + 0.22f * pulse);
                    p.OverridesHeldItem = true;
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(10f * pulse, 0f, 0f);
                    return;
                }

                case KindOarRow:
                {
                    // Pull phase leans torso back, recovery leans forward
                    float pull = (float)Math.Sin(u * Math.PI * 2f);
                    p.Active = true;
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(-11f * pull * pulse, 0f, 0f);
                    p.HeadAdd = new AvatarPoseMath.BoneEuler(5f * pull * pulse, 0f, 0f);
                    return;
                }

                case KindRodCast:
                {
                    if (emoteActive) return;
                    float cast = u < 0.35f
                        ? -AvatarPoseMath.SmoothStep01(u / 0.35f)
                        : AvatarPoseMath.Lerp(-1f, 1f, AvatarPoseMath.SmoothStep01((u - 0.35f) / 0.65f));
                    p.Active = true;
                    p.RightHand = true;
                    p.RightRelTarget = new AvatarPoseMath.Vec3(0.08f, 0.38f - 0.22f * cast, 0.38f + 0.42f * Math.Max(0f, cast));
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(10f * cast * pulse, 0f, 0f);
                    return;
                }

                case KindRiggingClimb:
                {
                    float w = pulse;
                    bool leftLead = _climbStepParity == 0;
                    p.Active = true;
                    if (!emoteActive)
                    {
                        p.RightHand = true;
                        p.LeftHand = true;
                        float rY = leftLead ? (0.34f + 0.14f * (1f - u)) : (0.42f + 0.40f * w);
                        float lY = leftLead ? (0.42f + 0.40f * w) : (0.34f + 0.14f * (1f - u));
                        p.RightRelTarget = new AvatarPoseMath.Vec3(-0.08f, rY, 0.38f);
                        p.LeftRelTarget = new AvatarPoseMath.Vec3(-0.08f, lY, 0.38f);
                    }
                    p.HasClimbLegs = true;
                    if (leftLead)
                    {
                        p.ThighLAdd = new AvatarPoseMath.BoneEuler(-34f * w, 0f, -3f * w);
                        p.ShinLAdd = new AvatarPoseMath.BoneEuler(64f * w, 0f, 0f);
                    }
                    else
                    {
                        p.ThighRAdd = new AvatarPoseMath.BoneEuler(-34f * w, 0f, 3f * w);
                        p.ShinRAdd = new AvatarPoseMath.BoneEuler(64f * w, 0f, 0f);
                    }
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(-5f * w, (leftLead ? -4f : 4f) * w, 0f);
                    return;
                }

                case KindItemCatch:
                {
                    p.Active = true;
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(-5f * pulse, 0f, 0f);
                    return;
                }

                case KindSleepBreath:
                {
                    // Awake yawn: tilt head back slightly and cover mouth with right hand
                    p.Active = true;
                    p.HeadAdd = new AvatarPoseMath.BoneEuler(-11f * bell, 0f, 0f);
                    p.SpineAdd = new AvatarPoseMath.BoneEuler(-3f * bell, 0f, 0f);
                    if (!emoteActive)
                    {
                        ComputeMouthRelativeTarget(rightHand: true, mouthSideOffset: 0.02f, upOffset: 0.27f, fwdDist: 0.29f,
                            lookPitchDeg, lookYawDeg, out AvatarPoseMath.Vec3 target);
                        p.RightHand = true;
                        p.RightRelTarget = AvatarPoseMath.Vec3.Lerp(new AvatarPoseMath.Vec3(0.08f, -0.10f, 0.36f), in target, bell);
                        p.HasRightWrist = true;
                        p.RightWrist = new AvatarPoseMath.BoneEuler(-20f * bell, -45f * bell, -15f * bell);
                    }
                    return;
                }
            }
        }

        private static void ComputeMouthRelativeTarget(
            bool rightHand,
            float mouthSideOffset,
            float upOffset,
            float fwdDist,
            float lookPitchDeg,
            float lookYawDeg,
            out AvatarPoseMath.Vec3 rel)
        {
            float pitch = AvatarPoseMath.Clamp(Sanitize(lookPitchDeg), -35f, 45f) * (float)(Math.PI / 180.0);
            float yaw = AvatarPoseMath.Clamp(Sanitize(lookYawDeg), -75f, 75f) * (float)(Math.PI / 180.0);
            float spineYaw = yaw * 0.30f;

            float side = rightHand ? 1f : -1f;
            float rz = fwdDist * (float)Math.Cos(pitch) + 0.03f;
            float cosY = (float)Math.Cos(yaw);
            float sinY = (float)Math.Sin(yaw);
            float cosS = (float)Math.Cos(spineYaw);
            float sinS = (float)Math.Sin(spineYaw);

            float x = mouthSideOffset * cosY + side * rz * sinY - 0.28f * cosS;
            float y = upOffset + 0.16f * (float)Math.Sin(pitch);
            float z = rz * cosY - side * mouthSideOffset * sinY + side * 0.28f * sinS;
            rel = new AvatarPoseMath.Vec3(x, y, z);
        }

        private static float EnvelopeHold(float u, float attackEnd, float releaseStart)
        {
            if (u <= 0f || u >= 1f) return 0f;
            if (u < attackEnd) return AvatarPoseMath.SmoothStep01(u / Math.Max(1e-4f, attackEnd));
            if (u > releaseStart) return 1f - AvatarPoseMath.SmoothStep01((u - releaseStart) / Math.Max(1e-4f, 1f - releaseStart));
            return 1f;
        }

        private static float Sanitize(float v)
            => (float.IsNaN(v) || float.IsInfinity(v)) ? 0f : v;
    }
}
