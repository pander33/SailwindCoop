using System;

namespace SailwindCoop.Voice
{
    /// <summary>
    /// Pure audio-visual mapping helpers for remote avatar voice feedback
    /// (envelope smoothing, syllable head motion, shout cupped-hand IK, and mouth particles).
    /// Kept free of UnityEngine/BepInEx references so Tools/RuntimeSmoke runs it directly.
    /// </summary>
    public static class VoiceAvatarVisuals
    {
        public const int WavesOff = 0;
        public const int WavesShoutOnly = 1;
        public const int WavesAlways = 2;

        public struct VoiceVisualState
        {
            public float Envelope;
            public float ShoutCupHold;
            public bool LatchShout;
            public bool LatchUnderwater;
        }

        public static void AdvanceState(
            ref VoiceVisualState state,
            bool voiceAllowed,
            float normalizedLevel,
            bool rawShout,
            bool rawUnderwater,
            float dt,
            out bool visualShout,
            out bool visualUnderwater)
        {
            if (!voiceAllowed)
            {
                state = default(VoiceVisualState);
                visualShout = false;
                visualUnderwater = false;
                return;
            }

            float level = (float.IsNaN(normalizedLevel) || float.IsInfinity(normalizedLevel) || normalizedLevel <= 0f)
                ? 0f
                : (normalizedLevel > 1f ? 1f : normalizedLevel);
            bool hasActiveAudio = level > 0.005f;

            if (hasActiveAudio)
            {
                state.LatchShout = rawShout;
                state.LatchUnderwater = rawUnderwater;
            }

            state.Envelope = StepEnvelope(state.Envelope, hasActiveAudio ? level : 0f, dt);
            state.ShoutCupHold = StepShoutCupHold(state.ShoutCupHold, rawShout, hasActiveAudio ? level : 0f, dt);

            if (!hasActiveAudio && state.Envelope <= 0.001f)
            {
                state.LatchShout = false;
                state.LatchUnderwater = false;
            }

            visualShout = hasActiveAudio ? rawShout : state.LatchShout;
            visualUnderwater = hasActiveAudio ? rawUnderwater : state.LatchUnderwater;
        }

        public static float NormalizeSpeakingLevel(float rawSpeakingLevel)
        {
            if (float.IsNaN(rawSpeakingLevel) || float.IsInfinity(rawSpeakingLevel) || rawSpeakingLevel <= 0.02f)
                return 0f;
            float norm = (rawSpeakingLevel - 0.02f) / 0.53f;
            return norm >= 1f ? 1f : norm;
        }

        public static float StepEnvelope(float current, float targetLevel, float dt)
        {
            if (float.IsNaN(current) || float.IsInfinity(current) || current < 0f) current = 0f;
            else if (current > 1f) current = 1f;

            if (float.IsNaN(targetLevel) || float.IsInfinity(targetLevel) || targetLevel <= 0f) targetLevel = 0f;
            else if (targetLevel > 1f) targetLevel = 1f;

            if (float.IsNaN(dt) || float.IsInfinity(dt) || dt <= 0f) return current;
            if (dt > 0.25f) dt = 0.25f;

            double rate = targetLevel > current ? 22.0 : 9.0;
            float k = 1f - (float)Math.Exp(-rate * dt);
            float next = current + (targetLevel - current) * k;

            if (next < 0.002f && targetLevel <= 0.001f)
                return 0f;
            if (next < 0f) return 0f;
            if (next > 1f) return 1f;
            return next;
        }

        public static float StepShoutCupHold(float remainingSec, bool shoutActive, float normalizedLevel, float dt)
        {
            if (float.IsNaN(remainingSec) || float.IsInfinity(remainingSec) || remainingSec < 0f) remainingSec = 0f;
            if (float.IsNaN(normalizedLevel) || float.IsInfinity(normalizedLevel) || normalizedLevel < 0f) normalizedLevel = 0f;
            if (float.IsNaN(dt) || float.IsInfinity(dt) || dt < 0f) dt = 0f;
            else if (dt > 0.25f) dt = 0.25f;

            if (!shoutActive)
            {
                if (remainingSec > 0.12f) remainingSec = 0.12f;
                return Math.Max(0f, remainingSec - dt);
            }

            if (normalizedLevel >= 0.05f)
                return 0.45f;

            return Math.Max(0f, remainingSec - dt);
        }

        public static void ComputeHeadMotion(
            float envelope,
            bool shout,
            float timeSec,
            float phaseOffset,
            out float pitchDeg,
            out float rollDeg,
            out float yawDeg)
        {
            if (float.IsNaN(envelope) || float.IsInfinity(envelope) || envelope <= 0.015f)
            {
                pitchDeg = 0f;
                rollDeg = 0f;
                yawDeg = 0f;
                return;
            }

            if (float.IsNaN(timeSec) || float.IsInfinity(timeSec)) timeSec = 0f;
            if (float.IsNaN(phaseOffset) || float.IsInfinity(phaseOffset)) phaseOffset = 0f;

            float env = envelope > 1f ? 1f : envelope;
            float amp = Math.Min(1f, env * (shout ? 1.35f : 1.0f));
            double w = timeSec * 8.4 + phaseOffset;
            float nodWave = 0.65f * (float)Math.Sin(w) + 0.35f * (float)Math.Sin(w * 1.63 + 0.9);
            float tiltWave = (float)Math.Sin(w * 0.53 + 1.7);
            float yawWave = (float)Math.Sin(w * 0.37 + 2.6);

            pitchDeg = amp * (0.45f + (shout ? 2.9f : 2.1f) * nodWave);
            rollDeg = amp * (shout ? 1.8f : 1.3f) * tiltWave;
            yawDeg = amp * (shout ? 1.2f : 0.8f) * yawWave;
        }

        public static bool IsAudioSeqNewest(
            bool hasPrev,
            ushort prevSeq,
            float prevAt,
            ushort seq,
            float now,
            float expirySec = 1.0f)
        {
            if (!hasPrev) return true;
            if (float.IsNaN(prevAt) || float.IsInfinity(prevAt) ||
                float.IsNaN(now) || float.IsInfinity(now) ||
                (now - prevAt) > expirySec || now < prevAt)
            {
                return true;
            }
            return unchecked((short)(seq - prevSeq)) >= 0;
        }

        public static bool TryGetShoutCupHand(
            bool shoutCupActive,
            bool lying,
            bool chartNav,
            bool emoteActive,
            bool twoHandedEyeItem,
            bool rightHandBusy,
            bool leftHandBusy,
            float lookPitchDeg,
            out bool useRightHand,
            out float x,
            out float y,
            out float z,
            float lookYawDeg = 0f)
        {
            useRightHand = false;
            x = 0f;
            y = 0f;
            z = 0f;

            if (!shoutCupActive || lying || chartNav || emoteActive || twoHandedEyeItem || (rightHandBusy && leftHandBusy))
                return false;

            useRightHand = !rightHandBusy;

            float clampedPitch = (float.IsNaN(lookPitchDeg) || float.IsInfinity(lookPitchDeg)) ? 0f : lookPitchDeg;
            if (clampedPitch < -35f) clampedPitch = -35f;
            else if (clampedPitch > 45f) clampedPitch = 45f;

            float clampedYaw = (float.IsNaN(lookYawDeg) || float.IsInfinity(lookYawDeg)) ? 0f : lookYawDeg;
            if (clampedYaw < -75f) clampedYaw = -75f;
            else if (clampedYaw > 75f) clampedYaw = 75f;

            double pitchRad = clampedPitch * (Math.PI / 180.0);
            double yawRad = clampedYaw * (Math.PI / 180.0);
            double spineYawRad = yawRad * 0.2;

            float side = useRightHand ? 1f : -1f;
            float rz = 0.28f * (float)Math.Cos(pitchRad) + 0.04f;
            float cosY = (float)Math.Cos(yawRad);
            float sinY = (float)Math.Sin(yawRad);
            float cosS = (float)Math.Cos(spineYawRad);
            float sinS = (float)Math.Sin(spineYawRad);

            // Mouth corner (side * 0.10, y, rz) rotated by head yaw minus shoulder (side * 0.28, 0, 0) rotated by 0.2 * yaw.
            x = 0.10f * cosY + side * rz * sinY - 0.28f * cosS;
            y = 0.28f + 0.14f * (float)Math.Sin(pitchRad);
            z = rz * cosY - side * 0.10f * sinY + side * 0.28f * sinS;
            return true;
        }

        public static void ComputeMouthEffects(
            float envelope,
            bool shout,
            bool underwater,
            int waveMode,
            float chillFactor,
            bool smoking,
            bool lying,
            out float waveRateHz,
            out float waveScale,
            out float bubbleRateHz,
            out float speechBreathRateHz)
        {
            waveRateHz = 0f;
            waveScale = 1f;
            bubbleRateHz = 0f;
            speechBreathRateHz = 0f;

            float env = (float.IsNaN(envelope) || float.IsInfinity(envelope) || envelope <= 0f) ? 0f : (envelope > 1f ? 1f : envelope);
            float chill = (float.IsNaN(chillFactor) || float.IsInfinity(chillFactor) || chillFactor <= 0f) ? 0f : (chillFactor > 1f ? 1f : chillFactor);

            if (underwater)
            {
                if (env > 0.03f)
                    bubbleRateHz = (shout ? 18f : 11f) * (0.35f + 0.65f * env);
                return;
            }

            bool wavesAllowed = env > 0.04f && (waveMode == WavesAlways || (waveMode == WavesShoutOnly && shout));
            if (wavesAllowed)
            {
                if (shout)
                {
                    waveRateHz = 4.2f + 3.2f * env;
                    waveScale = 1.35f + 0.45f * env;
                }
                else
                {
                    waveRateHz = 2.6f + 2.4f * env;
                    waveScale = 0.85f + 0.30f * env;
                }
            }

            if (chill > 0.12f && !smoking && !lying && env > 0.04f)
                speechBreathRateHz = (6f + 8f * env) * chill * (shout ? 1.35f : 1.0f);
        }
    }
}
