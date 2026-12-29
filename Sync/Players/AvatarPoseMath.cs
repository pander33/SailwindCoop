using System;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Pure-C# procedural biomechanics, 360-degree gait synthesizer, posture curves, swimming/airborne
    /// transitions, sea-legs balance, and helmsman hand-over-hand wheel grip math.
    /// Kept free of UnityEngine references so <c>Tools/RuntimeSmoke</c> tests all equations directly.
    /// </summary>
    public static class AvatarPoseMath
    {
        // Below the shoulder-reach cap, geometry controls span; tiny/unknown shapes use vanilla fallback.
        internal static float CargoHalfGrip(float halfWidth) =>
            halfWidth > 0.04f && !float.IsInfinity(halfWidth) ? Math.Min(0.44f, halfWidth * 0.65f) : 0f;

        public const float WalkRefSpeedMps = 2.45f;
        public const float RunStartSpeedMps = 2.35f;
        public const float RunFullSpeedMps = 4.65f;
        public const float SwimPitchMaxDeg = 64f;

        /// <summary>Anatomical Euler delta in calibrated model axes (+X right, +Y up, +Z forward), degrees.</summary>
        public struct BoneEuler
        {
            public float Pitch; // around model +X: spine + is forward lean; hanging limb - is forward swing, + is backward
            public float Yaw;   // around model +Y: + turns right, - turns left
            public float Roll;  // around model +Z: spine + tilts left; hanging limb Side*+ spreads outward

            public BoneEuler(float pitch, float yaw, float roll)
            {
                Pitch = pitch;
                Yaw = yaw;
                Roll = roll;
            }

            public static BoneEuler Lerp(in BoneEuler a, in BoneEuler b, float t)
            {
                float k = Clamp01(t);
                return new BoneEuler(
                    a.Pitch + (b.Pitch - a.Pitch) * k,
                    a.Yaw + (b.Yaw - a.Yaw) * k,
                    a.Roll + (b.Roll - a.Roll) * k);
            }

            public static BoneEuler Add(in BoneEuler a, in BoneEuler b)
                => new BoneEuler(a.Pitch + b.Pitch, a.Yaw + b.Yaw, a.Roll + b.Roll);

            public static BoneEuler Scale(in BoneEuler a, float s)
                => new BoneEuler(a.Pitch * s, a.Yaw * s, a.Roll * s);
        }

        // Finite blend-out even when the ordinary hand target cannot be reached.
        public static float HeldOverlayReturnWeight(float elapsed)
        {
            float t = Clamp01(elapsed / 0.18f);
            return 1f - t * t * (3f - 2f * t);
        }

        public static float SpyglassNearestProjection(in Vec3 center, in Vec3 extent, in Vec3 axis)
            => center.X * axis.X + center.Y * axis.Y + center.Z * axis.Z -
               Math.Abs(axis.X * extent.X) - Math.Abs(axis.Y * extent.Y) - Math.Abs(axis.Z * extent.Z);

        // Presenting a long barrel by its pivot lets the rear sweep through the head.
        // Keep its nearest projected bound outside the interpolated clearance plane.
        public static float SpyglassClearanceCorrection(float startNear, float candidateNear, float clearance, float blend)
        {
            float start = Math.Min(startNear, clearance);
            float limit = start + (clearance - start) * Clamp01(blend);
            return Math.Max(0f, limit - candidateNear);
        }

        public static float CompactBeltSpyglassScale(float length, float normalScale)
            => length > 0.01f ? Math.Min(normalScale, 0.34f / length) : normalScale;

        public struct Vec3
        {
            public float X, Y, Z;

            public Vec3(float x, float y, float z) { X = x; Y = y; Z = z; }

            public static Vec3 Lerp(in Vec3 a, in Vec3 b, float t)
            {
                float k = Clamp01(t);
                return new Vec3(a.X + (b.X - a.X) * k, a.Y + (b.Y - a.Y) * k, a.Z + (b.Z - a.Z) * k);
            }
        }

        /// <summary>
        /// Smallest angle in degrees between a view axis and any point of a body line, with the distance to
        /// its nearest point. Both ends are relative to the eye. A single aim point fails up close, where the
        /// face and the belt of the same person are more than 40 degrees apart.
        /// </summary>
        public static float AimAngleToBody(in Vec3 look, in Vec3 feet, in Vec3 head, out float distance)
            => AimAngleToBody(look, feet, head, float.PositiveInfinity, out distance);

        internal static float AimAngleToBody(in Vec3 look, in Vec3 feet, in Vec3 head, float reach, out float distance)
        {
            var line = new Vec3(head.X - feet.X, head.Y - feet.Y, head.Z - feet.Z);
            float lineLook = Dot(line, look), lineLine = Dot(line, line);
            float feetLook = Dot(feet, look), feetLine = Dot(feet, line);

            Vec3 nearest = Vec3.Lerp(feet, head, lineLine > 1e-8f ? -feetLine / lineLine : 0f);
            distance = (float)Math.Sqrt(Dot(nearest, nearest));

            if (!(distance <= reach)) return 180f;
            float first = 0f, last = 1f;
            if (lineLine > 1e-8f && (Dot(feet, feet) > reach * reach || Dot(head, head) > reach * reach))
            {
                // Clip the body line to the reach sphere before measuring aim. The closest part
                // may be in reach while the only part in the view cone is outside it.
                double centre = -feetLine / (double)lineLine;
                double x = feet.X + centre * line.X, y = feet.Y + centre * line.Y, z = feet.Z + centre * line.Z;
                double span = Math.Sqrt(Math.Max(0.0, ((double)reach * reach - x * x - y * y - z * z) / lineLine));
                first = Clamp01((float)(centre - span));
                last = Clamp01((float)(centre + span));
            }

            float angle = Math.Min(AngleDeg(look, Vec3.Lerp(feet, head, first)),
                                   AngleDeg(look, Vec3.Lerp(feet, head, last)));
            // The angle along a line has one stationary point.
            float denominator = lineLook * feetLine - feetLook * lineLine;
            if (Math.Abs(denominator) > 1e-8f)
            {
                float t = (feetLook * feetLine - lineLook * Dot(feet, feet)) / denominator;
                angle = Math.Min(angle, AngleDeg(look, Vec3.Lerp(feet, head, Math.Max(first, Math.Min(last, t)))));
            }
            return angle;
        }

        // Half the width of a body, for telling a look at someone from a look past them.
        private const float BodyRadius = 0.25f;

        /// <summary>
        /// Whether a body at this angle and distance is a better aim than the best so far. The view passing
        /// through several bodies takes the nearest one; otherwise the one the view misses least wins.
        /// </summary>
        public static bool AimsBetter(float angle, float distance, float bestAngle, float bestDistance)
        {
            float miss = MissDeg(angle, distance), bestMiss = MissDeg(bestAngle, bestDistance);
            return miss < bestMiss || miss == bestMiss && distance < bestDistance;
        }

        private static float MissDeg(float angle, float distance) =>
            Math.Max(0f, angle - (float)(Math.Atan2(BodyRadius, Math.Max(0f, distance)) * 180.0 / Math.PI));

        private static float Dot(in Vec3 a, in Vec3 b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;

        private static float AngleDeg(in Vec3 a, in Vec3 b)
        {
            double lengths = Math.Sqrt((double)Dot(a, a) * Dot(b, b));
            if (!(lengths > 1e-8)) return 180f;
            return (float)(Math.Acos(Math.Max(-1.0, Math.Min(1.0, Dot(a, b) / lengths))) * 180.0 / Math.PI);
        }

        public struct FullBodyPose
        {
            /// <summary>Pelvis/model offset in meters relative to upright standing soles-on-deck baseline.</summary>
            public Vec3 RootOffset;
            /// <summary>Whole-body forward pitch around chest/waterline pivot (used for swimming/treading), degrees.</summary>
            public float BodyPitchDeg;
            /// <summary>Whole-body roll around chest/waterline pivot, degrees.</summary>
            public float BodyRollDeg;

            public BoneEuler Hips;
            public BoneEuler Spine1;
            public BoneEuler Spine2;
            public BoneEuler Neck;
            public BoneEuler Head;

            public BoneEuler ClavicleL, ClavicleR;
            public BoneEuler UpperArmL, UpperArmR;
            public BoneEuler ForearmL, ForearmR;
            public BoneEuler HandL, HandR;

            public BoneEuler ThighL, ThighR;
            public BoneEuler ShinL, ShinR;
            public BoneEuler FootL, FootR;
        }

        public struct LocomotionInputs
        {
            public float ForwardMps;
            public float StrafeMps;
            public float VerticalMps;
            public float TurnNorm;         // -1..+1
            public float LookPitchDeg;     // + is looking up
            public float LookYawDeg;       // + is looking right
            public float VoicePitchDeg;
            public float VoiceYawDeg;
            public float VoiceRollDeg;

            public float TargetCrouch;     // 0..1
            public float TargetSit;        // 0..1 (pure sit, not leaning)
            public float TargetSitLedge;   // 0..1
            public float TargetLeanBack;   // 0..1
            public float TargetLeanRail;   // 0..1
            public float TargetChartLean;  // 0..1
            public float TargetDrunk;      // 0..1
            public float CarryHeavy;       // 0..1 (carrying big crate/barrel)

            public bool InWater;
            public bool Grounded;
            public bool Lying;
            public bool KnockedDown;
            /// <summary>Optional smooth 0..1 lying/wake-up blend weight from <c>AvatarVisualOffsetDriver</c>.</summary>
            public float LyingBlend;

            public float DeckRollDeg;      // boat roll in avatar frame (+ tilts deck left)
            public float DeckPitchDeg;     // boat pitch in avatar frame (+ pitches deck nose-down)
            public float ChillFactor;      // 0..1 cold exposure without nearby lit stove
            public float StormBrace;       // 0..1 storm rain/wind intensity on open deck
            public bool SuppressIdleFidget;

            public float HipHeightM;       // measured Hips height above soles (default ~0.92 m)
            public float ThighLenM;        // measured thigh length (default ~0.42 m)
            public float ShinLenM;         // measured shin length (default ~0.42 m)

            public float TimeSec;
            public float PhaseOffset;
        }

        public struct LocomotionState
        {
            public float ForwardMps;
            public float StrafeMps;
            public float SpeedMps;
            public float Phase;            // 0 .. 2*PI
            public float ShufflePhase;     // 0 .. 2*PI (turn-in-place)
            public float SwimPhase;        // 0 .. 2*PI

            public float Crouch;
            public float Sit;
            public float SitLedge;
            public float LeanBack;
            public float LeanRail;
            public float ChartLean;
            public float Drunk;
            public float CarryHeavy;
            public float Turn;
            public float Pitch;
            public float Yaw;

            public float SwimBlend;        // 0 = dry/wading, 1 = deep water swim/tread
            public float WadeBlend;        // 0..1 shallow water wading
            public float AirBlend;         // 0..1 airborne jump/fall pose
            public float AirTimeSec;
            public float LastAirVertMps;
            public float LandingPos;       // meters of downward landing compression (>= 0)
            public float LandingVel;       // spring velocity
            public bool WasGrounded;
            public bool Initialized;

            public float DeckRoll;
            public float DeckPitch;
            public float Chill;
            public float Storm;
            public float IdleStillSec;

            public bool SteppedLeft;
            public bool SteppedRight;

            public void Snap(in LocomotionInputs inp)
            {
                ForwardMps = Sanitize(inp.ForwardMps);
                StrafeMps = Sanitize(inp.StrafeMps);
                SpeedMps = (float)Math.Sqrt(ForwardMps * ForwardMps + StrafeMps * StrafeMps);
                Crouch = Clamp01(inp.TargetCrouch);
                Sit = Clamp01(inp.TargetSit);
                SitLedge = Clamp01(inp.TargetSitLedge);
                LeanBack = Clamp01(inp.TargetLeanBack);
                LeanRail = Clamp01(inp.TargetLeanRail);
                ChartLean = Clamp01(inp.TargetChartLean);
                Drunk = Clamp01(inp.TargetDrunk);
                CarryHeavy = Clamp01(inp.CarryHeavy);
                Turn = Clamp(Sanitize(inp.TurnNorm), -1f, 1f);
                Pitch = Clamp(Sanitize(inp.LookPitchDeg), -45f, 55f);
                Yaw = Clamp(Sanitize(inp.LookYawDeg), -80f, 80f);
                bool deepSwim = inp.InWater && !inp.Grounded && !inp.Lying && inp.TargetSit < 0.5f;
                SwimBlend = deepSwim ? 1f : 0f;
                WadeBlend = (inp.InWater && inp.Grounded && !inp.Lying) ? 1f : 0f;
                AirBlend = 0f;
                AirTimeSec = 0f;
                LastAirVertMps = 0f;
                LandingPos = 0f;
                LandingVel = 0f;
                WasGrounded = inp.Grounded || inp.InWater || inp.Lying || inp.TargetSit > 0.5f;
                DeckRoll = Clamp(Sanitize(inp.DeckRollDeg), -20f, 20f);
                DeckPitch = Clamp(Sanitize(inp.DeckPitchDeg), -20f, 20f);
                Chill = Clamp01(Sanitize(inp.ChillFactor));
                Storm = Clamp01(Sanitize(inp.StormBrace));
                IdleStillSec = 0f;
                SteppedLeft = false;
                SteppedRight = false;
                Initialized = true;
            }
        }

        /// <summary>
        /// Recovers support-relative signed <c>(forwardMps, strafeMps)</c> in avatar local axes from
        /// scalar <paramref name="moveSpeed"/> and frame-local <c>Quaternion.Inverse(Rot) * Vel</c>
        /// without any changes to Wire Protocol 132.
        /// </summary>
        public static void ExtractPlanarVelocity(
            bool hasLocalAnim,
            float moveSpeed,
            float localVelX,
            float localVelZ,
            bool isBoatFrame,
            out float forwardMps,
            out float strafeMps)
        {
            float vx = Sanitize(localVelX);
            float vz = Sanitize(localVelZ);
            float planarMag = (float)Math.Sqrt(vx * vx + vz * vz);

            if (!hasLocalAnim)
            {
                if (planarMag <= 0.05f)
                {
                    forwardMps = 0f;
                    strafeMps = 0f;
                    return;
                }
                float scale = Math.Min(6f, planarMag) / planarMag;
                forwardMps = vz * scale;
                strafeMps = vx * scale;
                return;
            }

            float spd = Clamp(Sanitize(moveSpeed), 0f, 6f);
            if (spd <= 0.05f)
            {
                forwardMps = 0f;
                strafeMps = 0f;
                return;
            }

            // In Boat frame (ship-local) and ashore in World frame, planar Vel matches MoveSpeed and carries exact 360° direction.
            // If unlatched in World frame on a fast-moving surface, |planarMag - spd| diverges: fall back to pure forward gait.
            if (planarMag > 0.08f && (isBoatFrame || Math.Abs(planarMag - spd) <= 1.35f))
            {
                float inv = spd / planarMag;
                forwardMps = vz * inv;
                strafeMps = vx * inv;
            }
            else
            {
                forwardMps = spd;
                strafeMps = 0f;
            }
        }

        public static FullBodyPose Evaluate(ref LocomotionState s, in LocomotionInputs inp, float dt, float poseDt)
        {
            if (!s.Initialized)
                s.Snap(in inp);

            float safeDt = Clamp(Sanitize(dt), 0f, 0.1f);
            float safePoseDt = Clamp(Sanitize(poseDt), 0f, 0.1f);

            s.SteppedLeft = false;
            s.SteppedRight = false;

            float velBlend = 1f - (float)Math.Exp(-10.0 * safeDt);
            float poseBlend = 1f - (float)Math.Exp(-10.0 * safePoseDt);
            float slowBlend = 1f - (float)Math.Exp(-4.5 * safePoseDt);

            float targetFwd = inp.Lying ? 0f : Sanitize(inp.ForwardMps);
            float targetStr = inp.Lying ? 0f : Sanitize(inp.StrafeMps);
            s.ForwardMps += (targetFwd - s.ForwardMps) * velBlend;
            s.StrafeMps += (targetStr - s.StrafeMps) * velBlend;
            s.SpeedMps = (float)Math.Sqrt(s.ForwardMps * s.ForwardMps + s.StrafeMps * s.StrafeMps);

            s.Crouch += (Clamp01(inp.TargetCrouch) - s.Crouch) * poseBlend;
            s.Sit += (Clamp01(inp.TargetSit) - s.Sit) * poseBlend;
            s.SitLedge += (Clamp01(inp.TargetSitLedge) - s.SitLedge) * poseBlend;
            s.LeanBack += (Clamp01(inp.TargetLeanBack) - s.LeanBack) * poseBlend;
            s.LeanRail += (Clamp01(inp.TargetLeanRail) - s.LeanRail) * poseBlend;
            s.ChartLean += (Clamp01(inp.TargetChartLean) - s.ChartLean) * poseBlend;
            s.Drunk += (Clamp01(inp.TargetDrunk) - s.Drunk) * slowBlend;
            s.CarryHeavy += (Clamp01(inp.CarryHeavy) - s.CarryHeavy) * poseBlend;
            s.Turn += (Clamp(Sanitize(inp.TurnNorm), -1f, 1f) - s.Turn) * poseBlend;
            s.Pitch += (Clamp(Sanitize(inp.LookPitchDeg), -45f, 55f) - s.Pitch) * poseBlend;
            s.Yaw += (Clamp(Sanitize(inp.LookYawDeg), -80f, 80f) - s.Yaw) * poseBlend;

            s.DeckRoll += (Clamp(Sanitize(inp.DeckRollDeg), -20f, 20f) - s.DeckRoll) * slowBlend;
            s.DeckPitch += (Clamp(Sanitize(inp.DeckPitchDeg), -20f, 20f) - s.DeckPitch) * slowBlend;
            s.Chill += (Clamp01(Sanitize(inp.ChillFactor)) - s.Chill) * slowBlend;
            s.Storm += (Clamp01(Sanitize(inp.StormBrace)) - s.Storm) * slowBlend;

            float seatedOrLean = Clamp01(s.Sit + s.LeanBack + s.LeanRail);
            bool deepWater = inp.InWater && !inp.Grounded && !inp.Lying && seatedOrLean < 0.35f;
            bool wading = inp.InWater && inp.Grounded && !inp.Lying && seatedOrLean < 0.35f;
            s.SwimBlend += ((deepWater ? 1f : 0f) - s.SwimBlend) * (1f - (float)Math.Exp(-6.5 * safePoseDt));
            s.WadeBlend += ((wading ? 1f : 0f) - s.WadeBlend) * (1f - (float)Math.Exp(-6.5 * safePoseDt));

            bool standingIdle = !inp.Lying && !inp.SuppressIdleFidget &&
                                seatedOrLean < 0.1f && s.SwimBlend < 0.1f && s.AirBlend < 0.1f &&
                                s.CarryHeavy < 0.1f && s.ChartLean < 0.1f && s.Drunk < 0.35f &&
                                s.SpeedMps < 0.08f && Math.Abs(s.Turn) < 0.1f;
            s.IdleStillSec = standingIdle ? Math.Min(60f, s.IdleStillSec + safeDt) : 0f;

            // Airborne & landing shock-absorber spring
            bool effectivelyGrounded = inp.Grounded || inp.InWater || inp.Lying || seatedOrLean > 0.2f;
            float vertVel = Sanitize(inp.VerticalMps);
            if (!effectivelyGrounded)
            {
                s.AirTimeSec += safeDt;
                s.LastAirVertMps = Math.Min(s.LastAirVertMps, vertVel);
                // Short 65 ms grace avoids false jump poses on tiny deck/stair steps.
                float targetAir = s.AirTimeSec > 0.065f ? 1f : 0f;
                s.AirBlend += (targetAir - s.AirBlend) * (1f - (float)Math.Exp(-12.0 * safeDt));
            }
            else
            {
                if (!s.WasGrounded && s.AirTimeSec > 0.10f)
                {
                    const float landingOmega = 15f;
                    float impactSpeed = Math.Max(0.9f, -s.LastAirVertMps);
                    float targetPeakM = Clamp(impactSpeed * 0.034f, 0.035f, 0.14f);
                    s.LandingVel = Math.Max(s.LandingVel, targetPeakM * 2.7182818f * landingOmega);
                }
                s.AirTimeSec = 0f;
                s.LastAirVertMps = 0f;
                s.AirBlend += (0f - s.AirBlend) * (1f - (float)Math.Exp(-16.0 * safeDt));
            }
            s.WasGrounded = effectivelyGrounded;

            // Exact frame-rate-independent critically damped landing spring (omega = 15 rad/s)
            if (s.LandingPos > 1e-5f || Math.Abs(s.LandingVel) > 1e-4f)
            {
                const float omega = 15f;
                float decay = (float)Math.Exp(-omega * safeDt);
                float c1 = s.LandingPos;
                float c2 = s.LandingVel + omega * s.LandingPos;
                s.LandingPos = (c1 + c2 * safeDt) * decay;
                s.LandingVel = (s.LandingVel - omega * c2 * safeDt) * decay;
                if (s.LandingPos <= 1e-4f && Math.Abs(s.LandingVel) <= 1e-3f)
                {
                    s.LandingPos = 0f;
                    s.LandingVel = 0f;
                }
                else
                {
                    s.LandingPos = Clamp(s.LandingPos, 0f, 0.16f);
                }
            }

            FullBodyPose pose = default;

            float lieWeight = Clamp01(Math.Max(inp.Lying ? 1f : 0f, Sanitize(inp.LyingBlend)));
            // Full lying / knockdown fast-path
            if (lieWeight >= 0.999f)
            {
                EvaluateLyingPose(inp.KnockedDown, inp.TimeSec + inp.PhaseOffset, ref pose);
                return pose;
            }

            float thighLen = inp.ThighLenM > 0.15f ? inp.ThighLenM : 0.42f;
            float shinLen = inp.ShinLenM > 0.15f ? inp.ShinLenM : 0.42f;
            float hipHeight = inp.HipHeightM > 0.35f ? inp.HipHeightM : (thighLen + shinLen + 0.08f);

            // 1. Base standing + locomotion gait
            EvaluateStandingAndGait(ref s, in inp, safeDt, thighLen, shinLen, seatedOrLean, ref pose);

            // 2. Crouch layer
            float crouchEff = s.Crouch * (1f - seatedOrLean) * (1f - s.SwimBlend);
            if (crouchEff > 0.001f)
                ApplyCrouchLayer(crouchEff, thighLen, shinLen, ref pose);

            // 3. Sit & Lean layers
            float sitSmooth = SmoothStep01(s.Sit) * (1f - s.SwimBlend);
            if (sitSmooth > 0.001f)
                ApplySitLayer(sitSmooth, SmoothStep01(s.SitLedge), hipHeight, ref pose);

            float lb = SmoothStep01(s.LeanBack) * (1f - s.SwimBlend);
            float lr = SmoothStep01(s.LeanRail) * (1f - s.SwimBlend);
            if (lb > 0.001f || lr > 0.001f)
                ApplyLeanLayer(lb, lr, ref pose);

            // 4. Airborne jump/fall & landing compression
            float airEff = s.AirBlend * (1f - seatedOrLean) * (1f - s.SwimBlend);
            if (airEff > 0.001f)
                ApplyAirborneLayer(airEff, vertVel, ref pose);

            if (s.LandingPos > 0.0005f && seatedOrLean < 0.5f && s.SwimBlend < 0.5f)
                ApplyLandingCompression(s.LandingPos * (1f - seatedOrLean), thighLen, shinLen, ref pose);

            // 5. Sea-legs balance on rolling/pitching ship deck
            float seaActive = (1f - seatedOrLean * 0.65f) * (1f - s.SwimBlend) * (1f - airEff);
            if (seaActive > 0.01f && (Math.Abs(s.DeckRoll) > 0.15f || Math.Abs(s.DeckPitch) > 0.15f))
                ApplySeaLegsLayer(s.DeckRoll, s.DeckPitch, seaActive, ref pose);

            // 6. Swimming / Treading water blend
            if (s.SwimBlend > 0.001f)
            {
                FullBodyPose swimPose = EvaluateSwimPose(ref s, in inp, safeDt);
                pose = BlendFullPose(in pose, in swimPose, SmoothStep01(s.SwimBlend));
            }

            // 7. Upper-body gaze, chart lean, heavy carry, drunk sway, idle fidgets, weather & voice syllable motion
            ApplyGazeAndOverlays(in s, in inp, crouchEff, sitSmooth, lb, lr, ref pose);
            ApplyIdleFidgetAndWeather(in s, in inp, seatedOrLean, ref pose);
            ClampAnatomicalJoints(ref pose);

            // 8. Smooth lying <-> standing transition so waking from bed/knockdown never pedals upright legs while horizontal
            if (lieWeight > 0.001f)
            {
                FullBodyPose liePose = default;
                EvaluateLyingPose(inp.KnockedDown, inp.TimeSec + inp.PhaseOffset, ref liePose);
                pose = BlendFullPose(in pose, in liePose, SmoothStep01(lieWeight));
            }

            return pose;
        }

        private static void EvaluateStandingAndGait(
            ref LocomotionState s,
            in LocomotionInputs inp,
            float dt,
            float thighLen,
            float shinLen,
            float poseSuppression,
            ref FullBodyPose p)
        {
            float t = Sanitize(inp.TimeSec) + Sanitize(inp.PhaseOffset);
            float activeMove = (1f - poseSuppression) * (1f - s.SwimBlend);
            float speed = s.SpeedMps * activeMove;

            // Idle breathing (sagittal chest expansion, NOT sideways coronal roll) & subtle weight shift
            float breathe = (float)Math.Sin(t * (2.0 * Math.PI * 0.23));
            float idleSway = (float)Math.Sin(t * 0.55);
            float idleWeight = 1f - Clamp01(speed / 0.6f);

            p.RootOffset.X += 0.007f * idleSway * idleWeight * (1f - poseSuppression);
            p.Hips.Roll += 0.8f * idleSway * idleWeight * (1f - poseSuppression);
            p.Hips.Yaw += 0.9f * (float)Math.Sin(t * 0.37) * idleWeight * (1f - poseSuppression);
            p.Spine1.Pitch += 1.0f * breathe;
            p.Spine2.Pitch += 1.3f * breathe;
            p.Spine1.Roll -= 0.6f * idleSway * idleWeight * (1f - poseSuppression);
            p.ClavicleL.Roll -= 0.8f * breathe;
            p.ClavicleR.Roll += 0.8f * breathe;
            // Subtle natural A-pose rest relaxation so arms never press rigidly into bulky coats
            p.UpperArmL.Roll -= 3.5f;
            p.UpperArmR.Roll += 3.5f;
            p.ForearmL.Pitch -= 7.0f;
            p.ForearmR.Pitch -= 7.0f;

            // Turn-in-place foot shuffle when rotating fast without walking
            float turnMag = Math.Abs(s.Turn) * activeMove;
            float shuffleBlend = Clamp01((turnMag - 0.10f) / 0.35f) * Clamp01(1f - speed / 0.25f);
            if (shuffleBlend > 0.005f)
            {
                s.ShufflePhase = RepeatTwoPi(s.ShufflePhase + dt * (5.2f + 3.0f * turnMag));
                float shL = Math.Max(0f, (float)Math.Sin(s.ShufflePhase));
                float shR = Math.Max(0f, (float)Math.Sin(s.ShufflePhase + Math.PI));
                p.RootOffset.X += 0.014f * (float)Math.Sin(s.ShufflePhase) * shuffleBlend;
                p.Hips.Yaw += s.Turn * 7.5f * shuffleBlend;
                p.Spine1.Yaw -= s.Turn * 3.5f * shuffleBlend;

                p.ThighL.Pitch -= 11f * shL * shuffleBlend;
                p.ShinL.Pitch += 22f * shL * shuffleBlend;
                p.FootL.Pitch -= 11f * shL * shuffleBlend;
                p.ThighL.Yaw += s.Turn * 6f * shL * shuffleBlend;

                p.ThighR.Pitch -= 11f * shR * shuffleBlend;
                p.ShinR.Pitch += 22f * shR * shuffleBlend;
                p.FootR.Pitch -= 11f * shR * shuffleBlend;
                p.ThighR.Yaw += s.Turn * 6f * shR * shuffleBlend;
            }

            if (speed <= 0.02f)
                return;

            float walkBlend = Clamp01(speed / 1.35f);
            float runFactor = InverseLerp(RunStartSpeedMps, RunFullSpeedMps, speed) * (1f - 0.7f * s.Crouch) * (1f - 0.5f * s.WadeBlend);
            float crouchStrideScale = 1f - 0.38f * Clamp01(s.Crouch);

            // Backwards movement reverses phase direction so heel/toe and knee swing play in true reverse gait
            bool backingUp = s.ForwardMps < -0.15f && Math.Abs(s.ForwardMps) >= Math.Abs(s.StrafeMps) * 0.45f;
            float phaseSign = backingUp ? -1f : 1f;

            // Non-linear cadence prevents foot-skating up to 6 m/s sprint
            float radPerMeter = Lerp(3.75f, 2.55f, runFactor) / Math.Max(0.55f, crouchStrideScale);
            float prevPhase = s.Phase;
            float deltaPhase = speed * radPerMeter * dt * phaseSign;
            s.Phase = RepeatTwoPi(prevPhase + deltaPhase);

            // Detect left/right foot touchdown events (left plants near PI*0.5, right plants near PI*1.5 in forward gait)
            if (inp.Grounded && Math.Abs(deltaPhase) > 1e-4f)
            {
                float plantL = phaseSign > 0f ? (float)(Math.PI * 0.48) : (float)(Math.PI * 1.52);
                float plantR = phaseSign > 0f ? (float)(Math.PI * 1.48) : (float)(Math.PI * 0.52);
                if (CrossedPhase(prevPhase, deltaPhase, plantL)) s.SteppedLeft = true;
                if (CrossedPhase(prevPhase, deltaPhase, plantR)) s.SteppedRight = true;
            }

            // Directional decomposition: diagonal pelvis alignment + lateral strafe abduction
            float absFwd = Math.Abs(s.ForwardMps);
            float strafeRatio = Clamp(s.StrafeMps / Math.Max(0.35f, speed), -1f, 1f);
            float diagYawDeg = 0f;
            if (speed > 0.1f)
            {
                // When strafing right (+X) and moving forward (+Z), twist hips +26° right; when backing right, twist -22°.
                float signedDiag = (float)Math.Atan2(s.StrafeMps, Math.Max(0.25f, absFwd)) * Rad2Deg;
                if (backingUp) signedDiag = -signedDiag * 0.8f;
                diagYawDeg = Clamp(signedDiag * 0.48f, -26f, 26f) * walkBlend;
            }

            float phL = s.Phase;
            float phR = s.Phase + (float)Math.PI;
            float sinL = (float)Math.Sin(phL);
            float sinR = -sinL;
            float cos2 = (float)Math.Cos(2.0 * phL);

            // Pelvis 2*omega vertical bob, lateral weight transfer & counter-twist
            float legScale = Clamp((thighLen + shinLen) / 0.84f, 0.7f, 1.35f);
            float bobAmp = Lerp(0.022f, 0.046f, runFactor) * walkBlend * crouchStrideScale * legScale;
            // Lowest at double-support (sin = ±1 -> cos(2*ph) = -1), highest at mid-stance (sin = 0 -> cos(2*ph) = +1)
            float bobY = -bobAmp * (0.5f - 0.5f * cos2) + (runFactor * 0.014f * Math.Max(0f, cos2));
            float swayX = -0.020f * sinL * walkBlend * (1f - 0.35f * runFactor) * legScale;

            p.RootOffset.Y += bobY;
            p.RootOffset.X += swayX;

            float hipYawCycle = Lerp(5.2f, 7.8f, runFactor) * sinL * walkBlend * (1f - 0.45f * Math.Abs(strafeRatio));
            float hipRollCycle = -Lerp(2.6f, 3.8f, runFactor) * sinL * walkBlend;

            p.Hips.Yaw += diagYawDeg + hipYawCycle;
            p.Hips.Roll += hipRollCycle - strafeRatio * 2.5f * walkBlend;
            p.Hips.Pitch += Lerp(1.5f, 4.5f, runFactor) * walkBlend * (backingUp ? -0.6f : 1f);

            // Spine counter-twist & forward run lean
            float runLean = Lerp(1.5f, 10.5f, runFactor) * walkBlend * (backingUp ? -0.45f : 1f);
            p.Spine1.Yaw += -diagYawDeg * 0.52f - hipYawCycle * 0.55f + s.Turn * 5.0f;
            p.Spine2.Yaw += -diagYawDeg * 0.48f - hipYawCycle * 0.65f + s.Turn * 4.0f;
            p.Spine1.Roll += -hipRollCycle * 0.65f - s.Turn * 2.5f * runFactor;
            p.Spine2.Roll += -hipRollCycle * 0.35f - s.Turn * 2.0f * runFactor;
            p.Spine1.Pitch += runLean * 0.48f + 1.2f * cos2 * runFactor;
            p.Spine2.Pitch += runLean * 0.52f + 1.0f * cos2 * runFactor;
            p.Neck.Pitch -= runLean * 0.55f;
            p.Head.Pitch -= runLean * 0.35f;

            // Bilateral legs (asymmetric extension/flexion, stance knee yield + swing lift, 3-phase ankle)
            float strideGain = walkBlend * crouchStrideScale * (backingUp ? 0.78f : 1f) * Lerp(1f, 0.72f, Math.Abs(strafeRatio) * 0.7f);
            EvaluateLegCycle(phL, -1f, strideGain, runFactor, s.WadeBlend, strafeRatio, walkBlend,
                out BoneEuler thighL, out BoneEuler shinL, out BoneEuler footL);
            EvaluateLegCycle(phR, +1f, strideGain, runFactor, s.WadeBlend, strafeRatio, walkBlend,
                out BoneEuler thighR, out BoneEuler shinR, out BoneEuler footR);

            p.ThighL = BoneEuler.Add(in p.ThighL, in thighL);
            p.ShinL = BoneEuler.Add(in p.ShinL, in shinL);
            p.FootL = BoneEuler.Add(in p.FootL, in footL);

            p.ThighR = BoneEuler.Add(in p.ThighR, in thighR);
            p.ShinR = BoneEuler.Add(in p.ShinR, in shinR);
            p.FootR = BoneEuler.Add(in p.FootR, in footR);

            // Natural model-space sagittal arm swing + pumped elbows on run
            float armSuppress = 1f - 0.65f * s.CarryHeavy;
            float armSwingAmp = Lerp(20f, 36f, runFactor) * walkBlend * crouchStrideScale * armSuppress;
            float wadeArmLift = 11f * s.WadeBlend;

            // Left arm swings forward (-Pitch) when right leg swings forward (sinR > 0)
            EvaluateArmSwing(sinR, -1f, armSwingAmp, walkBlend, runFactor, wadeArmLift,
                out BoneEuler clavL, out BoneEuler armL, out BoneEuler foreL);
            EvaluateArmSwing(sinL, +1f, armSwingAmp, walkBlend, runFactor, wadeArmLift,
                out BoneEuler clavR, out BoneEuler armR, out BoneEuler foreR);

            p.ClavicleL = BoneEuler.Add(in p.ClavicleL, in clavL);
            p.UpperArmL = BoneEuler.Add(in p.UpperArmL, in armL);
            p.ForearmL = BoneEuler.Add(in p.ForearmL, in foreL);

            p.ClavicleR = BoneEuler.Add(in p.ClavicleR, in clavR);
            p.UpperArmR = BoneEuler.Add(in p.UpperArmR, in armR);
            p.ForearmR = BoneEuler.Add(in p.ForearmR, in foreR);
        }

        private static void EvaluateLegCycle(
            float ph,
            float side, // -1 left, +1 right
            float strideGain,
            float runFactor,
            float wadeBlend,
            float strafeRatio,
            float walkBlend,
            out BoneEuler thigh,
            out BoneEuler shin,
            out BoneEuler foot)
        {
            float s = (float)Math.Sin(ph);
            float c = (float)Math.Cos(ph);

            // sin(ph) > 0: thigh swings forward (-Pitch around +X); sin(ph) < 0: thigh extends back (+Pitch)
            float fwdAmp = Lerp(30f, 46f, runFactor) + 7f * wadeBlend;
            float backAmp = Lerp(23f, 31f, runFactor);
            float thighPitch = (s >= 0f ? -fwdAmp * s : -backAmp * s) * strideGain;

            // Knee flexion (+Pitch around +X):
            // 1) Main swing clearance peaks at mid-swing (ph ~ 0 -> cos > 0) when foot passes under hips
            float swingWave = Math.Max(0f, (float)Math.Cos(ph + 0.18f));
            float swingKnee = (Lerp(46f, 78f, runFactor) + 16f * wadeBlend) * swingWave * swingWave;
            // 2) Stance shock-absorption yield right after heel-strike (ph around 0.65*PI..1.05*PI)
            float stanceWave = Math.Max(0f, (float)Math.Sin(ph - 0.75f)) * Math.Max(0f, -c);
            float stanceKnee = Lerp(11f, 18f, runFactor) * stanceWave;
            float kneePitch = (swingKnee + stanceKnee) * strideGain;

            // 3-phase Ankle (+Pitch = plantarflexion toes-down, -Pitch = dorsiflexion toes-up):
            // - At heel strike (ph ~ +PI/2, s ~ +1): lift toes up (-14° relative to world -> compensate thigh+knee + extra -12°)!
            // - During mid-stance (c < 0): keep sole roughly level with deck: -(thighPitch + kneePitch) * stanceWeight
            // - At toe-off (ph ~ -PI/2, s ~ -1): push off deck (+20..30° plantarflexion)
            float stanceWeight = Clamp01((-c + 0.2f) / 0.8f);
            float levelComp = -(thighPitch + kneePitch) * stanceWeight * 0.72f;
            float heelDorsi = -13f * Math.Max(0f, s) * (1f - 0.45f * runFactor) * strideGain;
            float toePush = Lerp(19f, 30f, runFactor) * Math.Max(0f, -s) * strideGain;
            float swingClearDorsi = -10f * swingWave * strideGain;
            float footPitch = Clamp(levelComp + heelDorsi + toePush + swingClearDorsi, -38f, 42f);

            // Lateral strafe hip abduction/adduction:
            // Swing leg (c > 0) reaches laterally in direction of strafe; stance leg pushes against deck.
            // Remember around +Z: +Roll moves hanging leg (-Y) toward +X (right)!
            float lateralStep = strafeRatio * (14f * c) * walkBlend;
            float naturalOut = side * 1.5f * walkBlend;

            thigh = new BoneEuler(thighPitch, strafeRatio * 5f * c * walkBlend, lateralStep + naturalOut);
            shin = new BoneEuler(kneePitch, 0f, 0f);
            foot = new BoneEuler(footPitch, 0f, -lateralStep * 0.55f);
        }

        private static void EvaluateArmSwing(
            float swingSin, // +1 = swing arm forward
            float side,     // -1 left, +1 right
            float ampDeg,
            float walkBlend,
            float runFactor,
            float wadeLiftDeg,
            out BoneEuler clavicle,
            out BoneEuler upperArm,
            out BoneEuler forearm)
        {
            // Forward swing (-Pitch around +X) is slightly larger than backswing (+Pitch)
            float armPitch = (swingSin >= 0f ? -ampDeg * 1.08f * swingSin : -ampDeg * 0.82f * swingSin);
            // Slight forward bias on run
            armPitch -= 8f * runFactor * walkBlend;

            // Forearm flexion (-Pitch around +X bends elbow forward!)
            float baseElbow = Lerp(10f, 58f, runFactor) * walkBlend;
            float dynamicElbow = Lerp(12f, 22f, runFactor) * Math.Max(0f, swingSin) * walkBlend;

            clavicle = new BoneEuler(-2.0f * swingSin * walkBlend, -side * 3.0f * swingSin * walkBlend, side * (wadeLiftDeg * 0.25f));
            upperArm = new BoneEuler(armPitch, -side * (4f * runFactor * walkBlend), side * (2.5f * walkBlend + 4f * runFactor + wadeLiftDeg * 0.75f));
            forearm = new BoneEuler(-(baseElbow + dynamicElbow), -side * (8f * runFactor * walkBlend), 0f);
        }

        private static void ApplyCrouchLayer(float c, float thighLen, float shinLen, ref FullBodyPose p)
        {
            float cs = SmoothStep01(c);
            const float thighDeg = -56f;
            const float kneeDeg = 110f;
            // Exact trigonometric leg shortening so feet stay glued to the deck surface
            float thighRad = 56f * Deg2Rad * cs;
            float shinWorldRad = (110f - 56f) * Deg2Rad * cs;
            float drop = thighLen * (1f - (float)Math.Cos(thighRad)) + shinLen * (1f - (float)Math.Cos(shinWorldRad));

            p.RootOffset.Y -= drop;
            p.RootOffset.Z -= 0.05f * cs;

            p.ThighL.Pitch += thighDeg * cs;
            p.ThighR.Pitch += thighDeg * cs;
            p.ThighL.Yaw -= 9f * cs;
            p.ThighR.Yaw += 9f * cs;
            p.ThighL.Roll -= 3f * cs;
            p.ThighR.Roll += 3f * cs;

            p.ShinL.Pitch += kneeDeg * cs;
            p.ShinR.Pitch += kneeDeg * cs;

            // Compensate net shin angle (+54°) so soles lie flat on deck instead of stabbing toes through planks
            const float ankleComp = -(thighDeg + kneeDeg); // -54°
            p.FootL.Pitch += ankleComp * cs;
            p.FootR.Pitch += ankleComp * cs;

            p.Spine1.Pitch += 12f * cs;
            p.Spine2.Pitch += 10f * cs;
            p.Neck.Pitch -= 13f * cs;
            p.Head.Pitch -= 9f * cs;

            p.UpperArmL.Pitch -= 12f * cs;
            p.UpperArmR.Pitch -= 12f * cs;
            p.UpperArmL.Roll -= 4f * cs;
            p.UpperArmR.Roll += 4f * cs;
            p.ForearmL.Pitch -= 18f * cs;
            p.ForearmR.Pitch -= 18f * cs;
        }

        private static void ApplySitLayer(float sit, float ledge, float hipHeight, ref FullBodyPose p)
        {
            float drop = SitGeometry.ComputeSitDrop(hipHeight);
            // On deck allow for the thickness of the seated thighs. Ledge seats
            // keep their original anchor and the lower legs hang below the edge.
            float deckLift = Lerp(0.11f, 0f, ledge);
            p.RootOffset.Y = Lerp(p.RootOffset.Y, deckLift - drop, sit);
            p.RootOffset.Z = Lerp(p.RootOffset.Z, Lerp(-0.06f, -0.02f, ledge), sit);

            // Ledge (ledge=1): thighs forward -84°, knees +86° hanging down, ankles relaxed +6°.
            // Flat deck (ledge=0): comfortable bent-knee sailor sit with soles planted in front on deck, zero rib clipping.
            BoneEuler thighL = new BoneEuler(Lerp(-108f, -84f, ledge), Lerp(-13f, -7f, ledge), Lerp(-4f, -2f, ledge));
            BoneEuler thighR = new BoneEuler(Lerp(-110f, -84f, ledge), Lerp(15f, 7f, ledge), Lerp(4f, 2f, ledge));
            BoneEuler shinL = new BoneEuler(Lerp(65f, 86f, ledge), 0f, 0f);
            BoneEuler shinR = new BoneEuler(Lerp(72f, 86f, ledge), 0f, 0f);
            // Deck sit: -(thigh + shin) + slight forward sole rest keeps feet planted on deck
            BoneEuler footL = new BoneEuler(Lerp(43f, 8f, ledge), 0f, 0f);
            BoneEuler footR = new BoneEuler(Lerp(38f, 8f, ledge), 0f, 0f);

            p.ThighL = BoneEuler.Lerp(in p.ThighL, in thighL, sit);
            p.ThighR = BoneEuler.Lerp(in p.ThighR, in thighR, sit);
            p.ShinL = BoneEuler.Lerp(in p.ShinL, in shinL, sit);
            p.ShinR = BoneEuler.Lerp(in p.ShinR, in shinR, sit);
            p.FootL = BoneEuler.Lerp(in p.FootL, in footL, sit);
            p.FootR = BoneEuler.Lerp(in p.FootR, in footR, sit);

            p.Hips.Pitch = Lerp(p.Hips.Pitch, Lerp(-6f, -3f, ledge), sit);
            p.Spine1.Pitch += Lerp(4f, -2f, ledge) * sit;
            p.Spine2.Pitch += Lerp(7f, 3f, ledge) * sit;
            p.Neck.Pitch -= Lerp(5f, 1f, ledge) * sit;

            // Relaxed arms resting over knees (deck) or thighs (ledge) without intersecting torso
            BoneEuler armL = new BoneEuler(Lerp(-34f, -18f, ledge), Lerp(10f, 8f, ledge), Lerp(-11f, -6f, ledge));
            BoneEuler armR = new BoneEuler(Lerp(-34f, -18f, ledge), Lerp(-10f, -8f, ledge), Lerp(11f, 6f, ledge));
            BoneEuler foreL = new BoneEuler(Lerp(-44f, -38f, ledge), Lerp(18f, 14f, ledge), 0f);
            BoneEuler foreR = new BoneEuler(Lerp(-44f, -38f, ledge), Lerp(-18f, -14f, ledge), 0f);

            p.UpperArmL = BoneEuler.Lerp(in p.UpperArmL, in armL, sit);
            p.UpperArmR = BoneEuler.Lerp(in p.UpperArmR, in armR, sit);
            p.ForearmL = BoneEuler.Lerp(in p.ForearmL, in foreL, sit);
            p.ForearmR = BoneEuler.Lerp(in p.ForearmR, in foreR, sit);
        }

        private static void ApplyLeanLayer(float lb, float lr, ref FullBodyPose p)
        {
            if (lb > 0.001f)
            {
                // Leaning back against bulkhead / mast: pelvis forward, shoulders back, right foot propped back
                p.RootOffset.Y -= 0.035f * lb;
                p.RootOffset.Z += 0.05f * lb;
                p.Hips.Pitch -= 5f * lb;
                p.Spine1.Pitch -= 7f * lb;
                p.Spine2.Pitch -= 5f * lb;
                p.Neck.Pitch += 11f * lb;
                p.Head.Pitch += 5f * lb;

                p.ThighL.Pitch -= 7f * lb;
                p.ShinL.Pitch += 8f * lb;
                p.FootL.Pitch -= 2f * lb;

                p.ThighR.Pitch += 10f * lb;
                p.ShinR.Pitch += 46f * lb;
                p.FootR.Pitch += 22f * lb;

                p.UpperArmL.Pitch += 7f * lb;
                p.UpperArmR.Pitch += 7f * lb;
                p.UpperArmL.Roll -= 4f * lb;
                p.UpperArmR.Roll += 4f * lb;
                p.ForearmL.Pitch -= 18f * lb;
                p.ForearmR.Pitch -= 18f * lb;
            }

            if (lr > 0.001f)
            {
                // Leaning forward over ship railing: chest pitched forward, forearms folded resting on rail
                p.RootOffset.Y -= 0.055f * lr;
                p.RootOffset.Z -= 0.04f * lr;
                p.Spine1.Pitch += 12f * lr;
                p.Spine2.Pitch += 9f * lr;
                p.Neck.Pitch -= 12f * lr;
                p.Head.Pitch -= 7f * lr;

                p.ThighL.Pitch += 6f * lr;
                p.ShinL.Pitch += 10f * lr;
                p.FootL.Pitch -= 14f * lr;
                p.ThighR.Pitch += 3f * lr;
                p.ShinR.Pitch += 8f * lr;
                p.FootR.Pitch -= 10f * lr;

                p.UpperArmL.Pitch -= 42f * lr;
                p.UpperArmR.Pitch -= 42f * lr;
                p.UpperArmL.Roll -= 8f * lr;
                p.UpperArmR.Roll += 8f * lr;
                p.ForearmL.Pitch -= 58f * lr;
                p.ForearmR.Pitch -= 58f * lr;
                p.ForearmL.Yaw += 26f * lr;
                p.ForearmR.Yaw -= 26f * lr;
            }
        }

        private static void ApplyAirborneLayer(float air, float vertMps, ref FullBodyPose p)
        {
            float a = SmoothStep01(air);
            float rise = Clamp(vertMps / 2.8f, -1f, 1f);
            float tuck = 0.55f + 0.45f * Math.Max(0f, rise);

            BoneEuler thighL = new BoneEuler(-32f * tuck, -5f, -3f);
            BoneEuler thighR = new BoneEuler(-22f * tuck, 5f, 3f);
            BoneEuler shinL = new BoneEuler(54f * tuck, 0f, 0f);
            BoneEuler shinR = new BoneEuler(38f * tuck, 0f, 0f);
            BoneEuler footL = new BoneEuler(12f - 10f * rise, 0f, 0f);
            BoneEuler footR = new BoneEuler(16f - 10f * rise, 0f, 0f);

            p.ThighL = BoneEuler.Lerp(in p.ThighL, in thighL, a * 0.85f);
            p.ThighR = BoneEuler.Lerp(in p.ThighR, in thighR, a * 0.85f);
            p.ShinL = BoneEuler.Lerp(in p.ShinL, in shinL, a * 0.85f);
            p.ShinR = BoneEuler.Lerp(in p.ShinR, in shinR, a * 0.85f);
            p.FootL = BoneEuler.Lerp(in p.FootL, in footL, a * 0.85f);
            p.FootR = BoneEuler.Lerp(in p.FootR, in footR, a * 0.85f);

            p.Spine1.Pitch += (6f - 5f * rise) * a;
            p.UpperArmL.Roll -= 20f * a;
            p.UpperArmR.Roll += 20f * a;
            p.UpperArmL.Pitch -= 18f * a;
            p.UpperArmR.Pitch -= 18f * a;
            p.ForearmL.Pitch -= 26f * a;
            p.ForearmR.Pitch -= 26f * a;
        }

        private static void ApplyLandingCompression(float dropM, float thighLen, float shinLen, ref FullBodyPose p)
        {
            float legLen = Math.Max(0.5f, thighLen + shinLen);
            float norm = Clamp01(dropM / (0.16f * (legLen / 0.84f)));
            float kneeAdd = 34f * norm;
            float thighAdd = -17f * norm;

            p.RootOffset.Y -= dropM;
            p.ThighL.Pitch += thighAdd;
            p.ThighR.Pitch += thighAdd;
            p.ShinL.Pitch += kneeAdd;
            p.ShinR.Pitch += kneeAdd;
            p.FootL.Pitch -= (thighAdd + kneeAdd);
            p.FootR.Pitch -= (thighAdd + kneeAdd);
            p.Spine1.Pitch += 7f * norm;
            p.Spine2.Pitch += 5f * norm;
            p.Neck.Pitch -= 8f * norm;
        }

        private static void ApplySeaLegsLayer(float deckRollDeg, float deckPitchDeg, float weight, ref FullBodyPose p)
        {
            // Counter-lean upper body partly back toward world vertical & flex knees slightly to brace against swell
            float counterRoll = Clamp(-deckRollDeg * 0.34f, -7.5f, 7.5f) * weight;
            float counterPitch = Clamp(-deckPitchDeg * 0.28f, -6.5f, 6.5f) * weight;
            float brace = Clamp01((Math.Abs(deckRollDeg) + Math.Abs(deckPitchDeg) * 0.7f) / 18f) * weight;

            p.Hips.Roll -= counterRoll * 0.25f;
            p.RootOffset.X += Clamp(deckRollDeg / 18f, -1f, 1f) * 0.018f * weight;
            p.RootOffset.Y -= 0.018f * brace;

            p.Spine1.Roll += counterRoll * 0.55f;
            p.Spine2.Roll += counterRoll * 0.45f;
            p.Spine1.Pitch += counterPitch * 0.55f;
            p.Spine2.Pitch += counterPitch * 0.45f;

            p.ThighL.Roll -= 2.5f * brace;
            p.ThighR.Roll += 2.5f * brace;
            p.ThighL.Pitch -= 4f * brace;
            p.ThighR.Pitch -= 4f * brace;
            p.ShinL.Pitch += 8f * brace;
            p.ShinR.Pitch += 8f * brace;
            p.FootL.Pitch -= 4f * brace;
            p.FootR.Pitch -= 4f * brace;
        }

        private static FullBodyPose EvaluateSwimPose(ref LocomotionState s, in LocomotionInputs inp, float dt)
        {
            FullBodyPose p = default;
            float speed = s.SpeedMps;
            float swimActive = InverseLerp(0.18f, 1.35f, speed);
            // Forward breaststroke pitches body forward (+64°); backing up in water stays upright / slightly back-tilted
            float fwdSwim = s.ForwardMps >= 0f
                ? InverseLerp(0.18f, 1.35f, s.ForwardMps)
                : -0.25f * InverseLerp(0.18f, 1.35f, -s.ForwardMps);
            float rate = Lerp(3.2f, 6.6f, Clamp01(speed / 2.4f));
            float phaseDir = s.ForwardMps < -0.15f ? -1f : 1f;
            s.SwimPhase = RepeatTwoPi(s.SwimPhase + rate * dt * phaseDir);

            float ph = s.SwimPhase;
            float sin = (float)Math.Sin(ph);
            float cos = (float)Math.Cos(ph);
            float sinOpp = -sin;

            // Body tilts from upright tread (+12°) to horizontal swim (+64°) around chest/waterline pivot,
            // angling downward when diving (LookPitch < 0) and upward when surfacing (LookPitch > 0).
            float fwdActive = Math.Max(0f, fwdSwim);
            float diveTilt = Clamp(-s.Pitch * 0.35f, -20f, 18f) * fwdActive;
            p.BodyPitchDeg = (fwdSwim >= 0f ? Lerp(12f, SwimPitchMaxDeg, fwdActive) : (12f + 28f * fwdSwim)) + diveTilt + 2.5f * cos;
            p.BodyRollDeg = 3.5f * sin * swimActive;
            p.RootOffset.Y = Lerp(0.035f * sin, 0.022f * cos, swimActive);

            // Counter-pitch neck & head so face stays above water looking ahead
            float headCounter = Math.Max(0f, p.BodyPitchDeg) * 0.84f;
            p.Spine1.Pitch = -p.BodyPitchDeg * 0.08f;
            p.Spine2.Pitch = -p.BodyPitchDeg * 0.10f;
            p.Neck.Pitch = -headCounter * 0.48f;
            p.Head.Pitch = -headCounter * 0.52f;

            // Treading scull <-> Breaststroke arm sweep
            float reachWave = 0.5f + 0.5f * cos;         // 1 = reaching forward, 0 = pulled back
            float sweepOut = Math.Max(0f, sin);          // 1 = sweeping wide outward
            float armPitch = Lerp(-26f - 10f * sin, Lerp(-34f, -118f, reachWave), swimActive);
            float armRollOut = Lerp(34f + 12f * sin, 16f + 46f * sweepOut, swimActive);
            float elbowFlex = Lerp(-46f - 12f * cos, -22f - 48f * sweepOut, swimActive);

            p.ClavicleL = new BoneEuler(-6f * reachWave * swimActive, 0f, -8f * armRollOut / 60f);
            p.ClavicleR = new BoneEuler(-6f * reachWave * swimActive, 0f, +8f * armRollOut / 60f);
            p.UpperArmL = new BoneEuler(armPitch, 10f * (1f - sweepOut), -armRollOut);
            p.UpperArmR = new BoneEuler(armPitch, -10f * (1f - sweepOut), +armRollOut);
            p.ForearmL = new BoneEuler(elbowFlex, 16f, 0f);
            p.ForearmR = new BoneEuler(elbowFlex, -16f, 0f);
            p.HandL = new BoneEuler(10f * sweepOut, 0f, 12f);
            p.HandR = new BoneEuler(10f * sweepOut, 0f, -12f);

            // Alternating flutter / frog kick legs
            float kickL = Lerp(0.5f + 0.5f * sin, sin, swimActive);
            float kickR = Lerp(0.5f + 0.5f * sinOpp, sinOpp, swimActive);

            p.ThighL = new BoneEuler(Lerp(-28f * kickL, -18f * sin, swimActive), -7f, -7f - 6f * Math.Max(0f, kickL));
            p.ThighR = new BoneEuler(Lerp(-28f * kickR, -18f * sinOpp, swimActive), 7f, +7f + 6f * Math.Max(0f, kickR));
            p.ShinL = new BoneEuler(Lerp(26f + 36f * kickL, 24f + 30f * Math.Max(0f, cos), swimActive), 0f, 0f);
            p.ShinR = new BoneEuler(Lerp(26f + 36f * kickR, 24f + 30f * Math.Max(0f, -cos), swimActive), 0f, 0f);
            p.FootL = new BoneEuler(24f + 10f * sin, 0f, 0f);
            p.FootR = new BoneEuler(24f + 10f * sinOpp, 0f, 0f);

            return p;
        }

        private static void EvaluateLyingPose(bool knockedDown, float t, ref FullBodyPose p)
        {
            float breathe = (float)Math.Sin(t * (2.0 * Math.PI * (knockedDown ? 0.34 : 0.16)));
            p.Spine1.Pitch = 1.2f * breathe;
            p.Spine2.Pitch = 1.4f * breathe;

            if (knockedDown)
            {
                // Sprawled recovery pose on deck
                p.Head = new BoneEuler(-4f, 16f, -6f);
                p.Neck = new BoneEuler(-3f, 8f, 0f);
                p.UpperArmL = new BoneEuler(-8f, -10f, -38f);
                p.UpperArmR = new BoneEuler(-14f, 12f, 48f);
                p.ForearmL = new BoneEuler(-22f, 0f, 0f);
                p.ForearmR = new BoneEuler(-30f, 0f, 0f);
                p.ThighL = new BoneEuler(-8f, -16f, -6f);
                p.ThighR = new BoneEuler(-18f, 20f, 8f);
                p.ShinL = new BoneEuler(16f, 0f, 0f);
                p.ShinR = new BoneEuler(34f, 0f, 0f);
                p.FootL = new BoneEuler(14f, -8f, 0f);
                p.FootR = new BoneEuler(16f, 10f, 0f);
            }
            else
            {
                // Relaxed sleeping pose in bunk: soft knees, hands resting gently on abdomen
                p.Head = new BoneEuler(4f, 6f, 2f);
                p.Neck = new BoneEuler(3f, 3f, 0f);
                p.UpperArmL = new BoneEuler(-10f, 10f, -6f);
                p.UpperArmR = new BoneEuler(-12f, -10f, 6f);
                p.ForearmL = new BoneEuler(-38f, 24f, 0f);
                p.ForearmR = new BoneEuler(-42f, -26f, 0f);
                p.ThighL = new BoneEuler(-11f, -6f, -2f);
                p.ThighR = new BoneEuler(-14f, 8f, 2f);
                p.ShinL = new BoneEuler(20f, 0f, 0f);
                p.ShinR = new BoneEuler(25f, 0f, 0f);
                p.FootL = new BoneEuler(12f, -5f, 0f);
                p.FootR = new BoneEuler(14f, 6f, 0f);
            }
        }

        private static void ApplyGazeAndOverlays(
            in LocomotionState s,
            in LocomotionInputs inp,
            float crouchEff,
            float sitSmooth,
            float lb,
            float lr,
            ref FullBodyPose p)
        {
            float swimSuppress = 1f - s.SwimBlend * 0.7f;

            // Drunk sway
            ComputeDrunkSway(s.Drunk * (1f - s.SwimBlend), inp.TimeSec, inp.PhaseOffset,
                out float swayRoll, out float swayPitch, out float swayYaw);

            // Heavy crate/barrel counterweight lean
            float heavy = s.CarryHeavy * (1f - sitSmooth) * (1f - s.SwimBlend);
            if (heavy > 0.001f)
            {
                p.Spine1.Pitch -= 3.5f * heavy;
                p.Spine2.Pitch -= 4.0f * heavy;
                p.Neck.Pitch += 5.0f * heavy;
                p.RootOffset.Y -= 0.018f * heavy;
                p.ThighL.Pitch -= 4f * heavy;
                p.ThighR.Pitch -= 4f * heavy;
                p.ShinL.Pitch += 8f * heavy;
                p.ShinR.Pitch += 8f * heavy;
                p.FootL.Pitch -= 4f * heavy;
                p.FootR.Pitch -= 4f * heavy;
            }

            // Chart table lean
            float chart = s.ChartLean * (1f - sitSmooth) * (1f - s.SwimBlend);
            p.Spine1.Pitch += 10f * chart + swayPitch * 0.55f;
            p.Spine2.Pitch += 8f * chart + swayPitch * 0.45f;
            p.Spine1.Yaw += swayYaw * 0.50f;
            p.Spine2.Yaw += swayYaw * 0.50f;
            p.Spine1.Roll += swayRoll * 0.55f;
            p.Spine2.Roll += swayRoll * 0.45f;
            p.Head.Roll -= swayRoll * 0.25f;

            // Gaze distribution across Spine1, Spine2, Neck, Head (in calibrated local frames -> zero roll-leak!)
            float yaw = s.Yaw;
            float pitch = s.Pitch * swimSuppress;

            p.Spine1.Yaw += yaw * 0.12f;
            p.Spine2.Yaw += yaw * 0.18f;
            p.Neck.Yaw += yaw * 0.35f;
            p.Head.Yaw += yaw * 0.35f;

            // +LookPitchDeg means looking UP -> negative model +X pitch tilts spine/head upward
            p.Spine1.Pitch += -pitch * 0.12f;
            p.Spine2.Pitch += -pitch * 0.16f;
            p.Neck.Pitch += -pitch * 0.34f;
            p.Head.Pitch += -pitch * 0.38f;

            // Voice syllable head/neck motion
            float vp = Sanitize(inp.VoicePitchDeg);
            float vy = Sanitize(inp.VoiceYawDeg);
            float vr = Sanitize(inp.VoiceRollDeg);
            p.Neck.Pitch += vp * 0.35f;
            p.Head.Pitch += vp * 0.65f;
            p.Neck.Yaw += vy * 0.35f;
            p.Head.Yaw += vy * 0.65f;
            p.Head.Roll += vr;
        }

        private static void ApplyIdleFidgetAndWeather(
            in LocomotionState s,
            in LocomotionInputs inp,
            float seatedOrLean,
            ref FullBodyPose p)
        {
            float t = Sanitize(inp.TimeSec) + Sanitize(inp.PhaseOffset);

            // 1. Subtle deterministic idle micro-gestures after 10 s of standing still (zero wire cost)
            if (s.IdleStillSec > 10f && !inp.SuppressIdleFidget && s.SwimBlend < 0.1f && seatedOrLean < 0.1f)
            {
                float ready = SmoothStep01((s.IdleStillSec - 10f) / 2.5f);
                const float period = 19f;
                const float win = 2.8f;
                float cyclePos = t % period;
                if (cyclePos < 0f) cyclePos += period;
                if (cyclePos < win)
                {
                    float u = cyclePos / win;
                    float bell = (float)Math.Sin(u * Math.PI);
                    float w = bell * bell * ready;
                    int kind = Math.Abs((int)Math.Floor(t / period)) % 3;
                    if (kind == 0)
                    {
                        // Gentle weight shift onto one leg
                        float dir = (Math.Abs((int)Math.Floor(t / period)) & 1) == 0 ? 1f : -1f;
                        p.RootOffset.X += 0.020f * dir * w;
                        p.Hips.Roll -= 2.4f * dir * w;
                        p.Spine1.Roll += 1.7f * dir * w;
                        if (dir > 0f)
                        {
                            p.ThighL.Pitch -= 4f * w;
                            p.ShinL.Pitch += 8f * w;
                            p.FootL.Pitch -= 4f * w;
                        }
                        else
                        {
                            p.ThighR.Pitch -= 4f * w;
                            p.ShinR.Pitch += 8f * w;
                            p.FootR.Pitch -= 4f * w;
                        }
                    }
                    else if (kind == 1)
                    {
                        // Subtle shoulder roll & neck stretch
                        float roll = (float)Math.Sin(u * Math.PI * 2f);
                        p.ClavicleL.Roll -= 3.5f * w;
                        p.ClavicleR.Roll += 3.5f * w;
                        p.Spine2.Pitch -= 2.2f * w;
                        p.Head.Roll += 6.5f * roll * w;
                        p.Head.Pitch -= 2.5f * w;
                    }
                    else if (Math.Abs(s.Yaw) < 25f)
                    {
                        // Casual glance around when head is otherwise near center
                        float glance = (float)Math.Sin(u * Math.PI * 2f);
                        p.Head.Yaw += 11f * glance * w;
                        p.Neck.Yaw += 5f * glance * w;
                    }
                }
            }

            // 2. Cold exposure hunch & intermittent shoulder shiver (when away from a lit stove)
            float chillLevel = InverseLerp(0.42f, 0.95f, s.Chill) * (1f - s.SwimBlend);
            if (chillLevel > 0.01f && !inp.Lying && !inp.SuppressIdleFidget)
            {
                p.Spine1.Pitch += 3.2f * chillLevel;
                p.Spine2.Pitch += 2.4f * chillLevel;
                p.ClavicleL.Roll -= 3.0f * chillLevel;
                p.ClavicleR.Roll += 3.0f * chillLevel;

                const float shiverPeriod = 7.6f;
                const float shiverWin = 0.78f;
                float sp = t % shiverPeriod;
                if (sp < 0f) sp += shiverPeriod;
                if (sp < shiverWin)
                {
                    float u = sp / shiverWin;
                    float env = (float)Math.Sin(u * Math.PI);
                    float osc = (float)Math.Sin(sp * 38.0f);
                    float sh = env * osc * chillLevel;
                    p.Spine2.Yaw += 1.9f * sh;
                    p.Spine2.Roll += 1.4f * sh;
                    p.ClavicleL.Roll -= 2.2f * Math.Abs(sh);
                    p.ClavicleR.Roll += 2.2f * Math.Abs(sh);
                    p.Head.Yaw += 1.5f * sh;
                }
            }

            // 3. Heavy storm rain/wind protective lean
            float stormLevel = InverseLerp(0.35f, 0.95f, s.Storm) * (1f - seatedOrLean * 0.7f) * (1f - s.SwimBlend);
            if (stormLevel > 0.01f && !inp.Lying)
            {
                p.Spine1.Pitch += 4.5f * stormLevel;
                p.Spine2.Pitch += 3.5f * stormLevel;
                p.Neck.Pitch -= 4.2f * stormLevel;
                p.Head.Pitch += 3.0f * stormLevel;
                p.ClavicleL.Roll -= 2.5f * stormLevel;
                p.ClavicleR.Roll += 2.5f * stormLevel;
            }
        }

        public struct EmoteFullLegsPose
        {
            public bool Active;
            public float Weight;
            public float RootOffsetY;
            public float RootOffsetZ;
            public BoneEuler ThighL, ThighR;
            public BoneEuler ShinL, ShinR;
            public BoneEuler FootL, FootR;
        }

        public static void ApplyEmoteFullLegs(
            ref FullBodyPose p,
            in EmoteFullLegsPose legs,
            float standMask)
        {
            if (!legs.Active) return;
            float m = Clamp01(Sanitize(legs.Weight)) * Clamp01(Sanitize(standMask));
            if (m <= 0.001f) return;

            p.RootOffset.Y = Lerp(p.RootOffset.Y, Clamp(Sanitize(legs.RootOffsetY), -0.45f, 0.08f), m);
            p.RootOffset.Z += Clamp(Sanitize(legs.RootOffsetZ), -0.15f, 0.15f) * m;

            p.ThighL = BoneEuler.Lerp(in p.ThighL, in legs.ThighL, m);
            p.ThighR = BoneEuler.Lerp(in p.ThighR, in legs.ThighR, m);
            p.ShinL = BoneEuler.Lerp(in p.ShinL, in legs.ShinL, m);
            p.ShinR = BoneEuler.Lerp(in p.ShinR, in legs.ShinR, m);
            p.FootL = BoneEuler.Lerp(in p.FootL, in legs.FootL, m);
            p.FootR = BoneEuler.Lerp(in p.FootR, in legs.FootR, m);
        }

        public static void ApplyEmoteLowerBody(
            ref FullBodyPose p,
            float weightShiftX,
            float kneeBounce,
            in BoneEuler hipsAdd,
            float standMask)
        {
            float m = Clamp01(Sanitize(standMask));
            if (m <= 0.001f) return;

            p.RootOffset.X += Clamp(Sanitize(weightShiftX), -0.05f, 0.05f) * m;
            p.Hips = BoneEuler.Add(in p.Hips, BoneEuler.Scale(in hipsAdd, m));

            float kb = Clamp01(Sanitize(kneeBounce)) * m;
            if (kb > 0.001f)
            {
                float knee = 16f * kb;
                float thigh = -8f * kb;
                p.RootOffset.Y -= 0.028f * kb;
                p.ThighL.Pitch += thigh;
                p.ThighR.Pitch += thigh;
                p.ShinL.Pitch += knee;
                p.ShinR.Pitch += knee;
                p.FootL.Pitch -= (thigh + knee);
                p.FootR.Pitch -= (thigh + knee);
            }
        }

        /// <summary>
        /// Keeps cumulative additive layers (crouch-walk knees, gaze + action spine/neck tilt, climbing legs)
        /// inside natural anatomical bounds while preserving exact stationary crouch sole-flatness (-54 deg).
        /// </summary>
        public static void ClampAnatomicalJoints(ref FullBodyPose p)
        {
            p.ShinL.Pitch = Clamp(p.ShinL.Pitch, 0f, 128f);
            p.ShinR.Pitch = Clamp(p.ShinR.Pitch, 0f, 128f);

            p.ThighL.Pitch = Clamp(p.ThighL.Pitch, -112f, 55f);
            p.ThighR.Pitch = Clamp(p.ThighR.Pitch, -112f, 55f);

            p.FootL.Pitch = Clamp(p.FootL.Pitch, -56f, 48f);
            p.FootR.Pitch = Clamp(p.FootR.Pitch, -56f, 48f);

            p.Spine1.Pitch = Clamp(p.Spine1.Pitch, -28f, 36f);
            p.Spine2.Pitch = Clamp(p.Spine2.Pitch, -28f, 36f);
            p.Spine1.Roll = Clamp(p.Spine1.Roll, -22f, 22f);
            p.Spine2.Roll = Clamp(p.Spine2.Roll, -22f, 22f);

            p.Neck.Pitch = Clamp(p.Neck.Pitch, -44f, 44f);
            p.Head.Pitch = Clamp(p.Head.Pitch, -48f, 48f);
            p.Neck.Roll = Clamp(p.Neck.Roll, -26f, 26f);
            p.Head.Roll = Clamp(p.Head.Roll, -26f, 26f);
        }

        public static void ComputeDrunkSway(float drunk, float timeSec, float phaseOffset, out float roll, out float pitch, out float yaw)
        {
            float d = Clamp01(drunk);
            if (d <= 0.01f)
            {
                roll = pitch = yaw = 0f;
                return;
            }
            float t = Sanitize(timeSec) * 2.1f + Sanitize(phaseOffset);
            roll = ((float)Math.Sin(t) + 0.45f * (float)Math.Sin(t * 1.7f + 0.8f)) * 5.2f * d;
            pitch = (float)Math.Sin(t * 0.78f + 1.1f) * 3.8f * d;
            yaw = (float)Math.Sin(t * 0.55f + 2.3f) * 3.2f * d;
        }

        /// <summary>
        /// Computes realistic helmsman hand-over-hand rim grip angles (in degrees around the wheel rim,
        /// where +90° is 3 o'clock right and -90° is 9 o'clock left) and temporary axle pullback lift
        /// while a hand slides to re-grip the next spoke, so arms never cross into a pretzel over multiple turns.
        /// </summary>
        public static void ComputeWheelRimGrips(
            float wheelAngleDeg,
            out float rightRimAngleDeg,
            out float leftRimAngleDeg,
            out float rightLiftM,
            out float leftLiftM)
        {
            const float sectorDeg = 110f;
            const float halfSector = sectorDeg * 0.5f;
            const float transitionHalf = 16f; // 32° smooth regrip window

            float a = Sanitize(wheelAngleDeg);

            // Symmetric quarter-sector phase offsets (-27.5° / +27.5°): regrip windows stay 55° apart
            // (both hands never release simultaneously), and at neutral 0° helm both hands sit firmly on the rim (lift == 0).
            EvaluateSingleWheelHand(a, homeDeg: 82f, phaseShiftDeg: -halfSector * 0.5f, sectorDeg, halfSector, transitionHalf,
                out rightRimAngleDeg, out rightLiftM);
            EvaluateSingleWheelHand(a, homeDeg: -82f, phaseShiftDeg: halfSector * 0.5f, sectorDeg, halfSector, transitionHalf,
                out leftRimAngleDeg, out leftLiftM);
        }

        private static void EvaluateSingleWheelHand(
            float wheelAngleDeg,
            float homeDeg,
            float phaseShiftDeg,
            float sectorDeg,
            float halfSector,
            float transitionHalf,
            out float rimAngleDeg,
            out float liftM)
        {
            float shifted = wheelAngleDeg + phaseShiftDeg;
            float cell = (float)Math.Floor((shifted + halfSector) / sectorDeg);
            float local = shifted - cell * sectorDeg; // in [-halfSector, +halfSector)

            // Near the sector boundary (±halfSector), smoothly slide from +halfSector to -halfSector (regripping one sector back)
            float distToEdge = halfSector - Math.Abs(local);
            if (distToEdge < transitionHalf)
            {
                // Map [-transitionHalf..+transitionHalf] across the cell wrap so grip is C1-continuous with zero jump.
                float u = local >= 0f
                    ? 0.5f * (1f - distToEdge / transitionHalf)          // 0 -> 0.5 as local approaches +halfSector
                    : 0.5f + 0.5f * (distToEdge / transitionHalf);       // 0.5 -> 1.0 as local leaves -halfSector
                float smoothU = SmoothStep01(u);
                float continuousLocal = local >= 0f ? local : (local + sectorDeg);
                float nextSpokeLocal = continuousLocal - sectorDeg;
                float blendedLocal = Lerp(continuousLocal, nextSpokeLocal, smoothU);
                rimAngleDeg = homeDeg + blendedLocal;
                float bell = (float)Math.Sin(Clamp01(u) * Math.PI);
                liftM = 0.055f * bell * bell;
                return;
            }

            rimAngleDeg = homeDeg + local;
            liftM = 0f;
        }

        /// <summary>
        /// Computes adaptive elbow pole hint in model space (+X right, +Y up, +Z forward) from normalized
        /// shoulder-to-target vector so overhead/face reaches never flip or hyper-pinch the elbow backward.
        /// </summary>
        public static Vec3 ComputeAdaptiveArmPole(float side, float dirX, float dirY, float dirZ)
        {
            float s = side >= 0f ? 1f : -1f;
            // Elevation: -1 straight down, 0 shoulder height, +1 straight overhead
            float elev = Clamp(Sanitize(dirY), -1f, 1f);
            float highBlend = SmoothStep01(InverseLerp(-0.15f, 0.72f, elev));
            // Cross-body reach (e.g. left hand reaching right or salute/clap): bring elbow slightly forward
            float crossBlend = SmoothStep01(InverseLerp(0.05f, 0.55f, -s * Sanitize(dirX)));

            float px = s * Lerp(0.55f, 0.82f, highBlend) * (1f - 0.30f * crossBlend);
            float py = Lerp(-1.00f, -0.35f, highBlend);
            float pz = Lerp(-0.32f, 0.38f, Math.Max(highBlend, crossBlend * 0.85f));
            return new Vec3(px, py, pz);
        }

        public static FullBodyPose BlendFullPose(in FullBodyPose a, in FullBodyPose b, float t)
        {
            float k = Clamp01(t);
            return new FullBodyPose
            {
                RootOffset = Vec3.Lerp(in a.RootOffset, in b.RootOffset, k),
                BodyPitchDeg = Lerp(a.BodyPitchDeg, b.BodyPitchDeg, k),
                BodyRollDeg = Lerp(a.BodyRollDeg, b.BodyRollDeg, k),
                Hips = BoneEuler.Lerp(in a.Hips, in b.Hips, k),
                Spine1 = BoneEuler.Lerp(in a.Spine1, in b.Spine1, k),
                Spine2 = BoneEuler.Lerp(in a.Spine2, in b.Spine2, k),
                Neck = BoneEuler.Lerp(in a.Neck, in b.Neck, k),
                Head = BoneEuler.Lerp(in a.Head, in b.Head, k),
                ClavicleL = BoneEuler.Lerp(in a.ClavicleL, in b.ClavicleL, k),
                ClavicleR = BoneEuler.Lerp(in a.ClavicleR, in b.ClavicleR, k),
                UpperArmL = BoneEuler.Lerp(in a.UpperArmL, in b.UpperArmL, k),
                UpperArmR = BoneEuler.Lerp(in a.UpperArmR, in b.UpperArmR, k),
                ForearmL = BoneEuler.Lerp(in a.ForearmL, in b.ForearmL, k),
                ForearmR = BoneEuler.Lerp(in a.ForearmR, in b.ForearmR, k),
                HandL = BoneEuler.Lerp(in a.HandL, in b.HandL, k),
                HandR = BoneEuler.Lerp(in a.HandR, in b.HandR, k),
                ThighL = BoneEuler.Lerp(in a.ThighL, in b.ThighL, k),
                ThighR = BoneEuler.Lerp(in a.ThighR, in b.ThighR, k),
                ShinL = BoneEuler.Lerp(in a.ShinL, in b.ShinL, k),
                ShinR = BoneEuler.Lerp(in a.ShinR, in b.ShinR, k),
                FootL = BoneEuler.Lerp(in a.FootL, in b.FootL, k),
                FootR = BoneEuler.Lerp(in a.FootR, in b.FootR, k),
            };
        }

        private static bool CrossedPhase(float prev, float delta, float target)
        {
            if (delta > 0f)
            {
                float d = RepeatTwoPi(target - prev);
                return d > 0f && d <= delta;
            }
            if (delta < 0f)
            {
                float d = RepeatTwoPi(prev - target);
                return d > 0f && d <= -delta;
            }
            return false;
        }

        private const float TwoPi = (float)(2.0 * Math.PI);
        private const float Deg2Rad = (float)(Math.PI / 180.0);
        private const float Rad2Deg = (float)(180.0 / Math.PI);

        public static float RepeatTwoPi(float rad)
        {
            float r = rad % TwoPi;
            if (r < 0f) r += TwoPi;
            return r >= TwoPi ? 0f : r;
        }

        public static float SmoothStep01(float x)
        {
            float t = Clamp01(x);
            return t * t * (3f - 2f * t);
        }

        public static float Lerp(float a, float b, float t) => a + (b - a) * Clamp01(t);

        public static float InverseLerp(float a, float b, float v)
            => b <= a ? 0f : Clamp01((Sanitize(v) - a) / (b - a));

        public static float Clamp01(float v)
        {
            if (float.IsNaN(v)) return 0f;
            return v < 0f ? 0f : (v > 1f ? 1f : v);
        }

        public static float Clamp(float v, float min, float max)
        {
            if (float.IsNaN(v)) return min;
            return v < min ? min : (v > max ? max : v);
        }

        private static float Sanitize(float v)
            => (float.IsNaN(v) || float.IsInfinity(v)) ? 0f : v;
    }
}
