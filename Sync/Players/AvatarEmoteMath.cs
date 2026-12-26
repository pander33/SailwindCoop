using System;

namespace SailwindCoop.Sync
{
    /// <summary>Жест или танец аватара. Значения идут в <c>PlayerStateMsg.Emote</c> — только дописывать.</summary>
    public enum EmoteId : byte
    {
        None = 0,
        Wave = 1,
        LandHo = 2,
        Salute = 3,
        ComeHere = 4,
        Clap = 5,
        Shrug = 6,
        Hooray = 7,
        Point = 8,
        /// <summary>Рука протянута с деньгами. Не из колеса: держится, пока игрок предлагает деньги.</summary>
        Offer = 9,
        /// <summary>Сектор колеса «поставить столик для костей». Действие локальное, по сети не передаётся.</summary>
        DiceTable = 10,
        /// <summary>Сектор колеса «сесть / встать». Действие локальное, поза передаётся через PlayerStateMsg.Sitting.</summary>
        Sit = 11,
        Cheers = 12,
        /// <summary>Сектор колеса «прислониться / встать». Действие локальное, поза передаётся через PlayerStateMsg.SitFlags.</summary>
        Lean = 13,

        // Append-only additions (zero wire protocol change; older peers safely ignore unknown IDs).
        SeaJig = 14,
        TavernStomp = 15,
        Sway = 16,
        Nod = 17,
        HeadShake = 18,
        Facepalm = 19,
        WipeBrow = 20,
        Bow = 21,
        HatTip = 22,
        CrossedArms = 23,
        HandsOnHips = 24,
        Squats = 25,
    }

    [Flags]
    public enum EmoteFlags : byte
    {
        None = 0,
        /// <summary>Long looping stance/dance: repeat selection cancels it, and unchanged pose keeps idle keepalive throttling.</summary>
        Looping = 1 << 0,
        /// <summary>Cycle phase is anchored to global server clock (<c>serverTickMs % periodMs</c>) so crewmates dance in lockstep.</summary>
        BeatSynced = 1 << 1,
        /// <summary>Walking faster than <c>EmoteCancelSpeed</c> cancels the emote after the initial grace window.</summary>
        CancelOnMove = 1 << 2,
        /// <summary>Sitting, leaning, crouching, swimming, airborne, or lying cancels the emote.</summary>
        CancelOnPosture = 1 << 3,
        /// <summary>If holding an item in the right hand, keep the right hand on the held prop instead of overriding it.</summary>
        YieldRightToHeldItem = 1 << 4,
    }

    /// <summary>
    /// Pure-C# emote, stance, and beat-synced dance pose evaluator and wheel-page catalog.
    /// Zero UnityEngine references so <c>Tools/RuntimeSmoke</c> tests every pose, phase invariant,
    /// cancellation rule, and wheel page directly.
    /// </summary>
    public static class AvatarEmoteMath
    {
        public const float DefaultLoopDurationSec = 600f;
        public const float EmoteCancelSpeedMps = 0.6f;

        public struct EmoteBodyPose
        {
            // Vectors relative to each shoulder in fractions of full arm length:
            // X = outward from body (+ outward, - across chest), Y = up, Z = forward.
            public bool Right, Left;
            public float Toast;
            public AvatarPoseMath.Vec3 RightArm, LeftArm;
            public bool HasRightWrist, HasLeftWrist;
            public AvatarPoseMath.BoneEuler RightWrist, LeftWrist;
            public AvatarPoseMath.BoneEuler SpineAdd;
            public AvatarPoseMath.BoneEuler HeadAdd;
            public AvatarPoseMath.BoneEuler HipsAdd;
            public float WeightShiftX; // meters lateral pelvis shift when standing
            public float KneeBounce;   // 0..1 subtle stance knee soften/bounce when standing
            public float ShrugLift;    // 0..1 clavicle elevation accent

            // Optional full lower-body choreography (dances, Bow, Squats).
            public bool HasFullLegs;
            public float FullLegsWeight; // 0..1 blend over standing posture
            public float RootOffsetY;    // meters vertical pelvis offset (hop / squat)
            public float RootOffsetZ;    // meters fore/aft pelvis offset
            public AvatarPoseMath.BoneEuler ThighL, ThighR;
            public AvatarPoseMath.BoneEuler ShinL, ShinR;
            public AvatarPoseMath.BoneEuler FootL, FootR;
        }

        /// <summary>Page 1 keeps the original 12-sector layout unchanged for muscle memory.</summary>
        public static readonly EmoteId[] WheelPageGestures =
        {
            EmoteId.Wave, EmoteId.LandHo, EmoteId.Point, EmoteId.ComeHere,
            EmoteId.Clap, EmoteId.Shrug, EmoteId.Salute, EmoteId.Hooray,
            EmoteId.Cheers, EmoteId.Sit, EmoteId.Lean, EmoteId.DiceTable,
        };

        /// <summary>Page 2 holds dances, captain stances, and quick non-verbal gestures.</summary>
        public static readonly EmoteId[] WheelPageDancesAndPoses =
        {
            EmoteId.SeaJig, EmoteId.TavernStomp, EmoteId.Sway, EmoteId.Squats,
            EmoteId.CrossedArms, EmoteId.HandsOnHips, EmoteId.Bow, EmoteId.HatTip,
            EmoteId.Facepalm, EmoteId.WipeBrow, EmoteId.Nod, EmoteId.HeadShake,
        };

        public static readonly EmoteId[][] WheelPages =
        {
            WheelPageGestures,
            WheelPageDancesAndPoses,
        };

        public static readonly string[] WheelPageTitles =
        {
            "Gestures",
            "Dances & Poses",
        };

        public static string Label(EmoteId id)
        {
            switch (id)
            {
                case EmoteId.Wave: return "Wave";
                case EmoteId.LandHo: return "Land ho!";
                case EmoteId.Salute: return "Salute";
                case EmoteId.ComeHere: return "Come here";
                case EmoteId.Clap: return "Applause";
                case EmoteId.Shrug: return "Shrug";
                case EmoteId.Hooray: return "Hooray";
                case EmoteId.Point: return "Point";
                case EmoteId.Cheers: return "Cheers!";
                case EmoteId.Sit: return "Sit";
                case EmoteId.Lean: return "Lean";
                case EmoteId.DiceTable: return "Dice table";
                case EmoteId.SeaJig: return "Sea jig";
                case EmoteId.TavernStomp: return "Tavern stomp";
                case EmoteId.Sway: return "Sway";
                case EmoteId.Nod: return "Nod (Yes)";
                case EmoteId.HeadShake: return "Shake (No)";
                case EmoteId.Facepalm: return "Facepalm";
                case EmoteId.WipeBrow: return "Wipe brow";
                case EmoteId.Bow: return "Bow";
                case EmoteId.HatTip: return "Hat tip";
                case EmoteId.CrossedArms: return "Crossed arms";
                case EmoteId.HandsOnHips: return "Hands on hips";
                case EmoteId.Squats: return "Squats";
                default: return "";
            }
        }

        public static EmoteFlags FlagsOf(EmoteId id)
        {
            switch (id)
            {
                case EmoteId.Wave:
                case EmoteId.LandHo:
                case EmoteId.Salute:
                case EmoteId.ComeHere:
                case EmoteId.Clap:
                case EmoteId.Shrug:
                case EmoteId.Hooray:
                case EmoteId.Point:
                case EmoteId.Cheers:
                case EmoteId.Facepalm:
                case EmoteId.WipeBrow:
                case EmoteId.HatTip:
                    return EmoteFlags.CancelOnMove;

                case EmoteId.Bow:
                    return EmoteFlags.CancelOnMove | EmoteFlags.CancelOnPosture;

                case EmoteId.Offer:
                case EmoteId.Nod:
                case EmoteId.HeadShake:
                    return EmoteFlags.None;

                case EmoteId.SeaJig:
                    return EmoteFlags.Looping | EmoteFlags.BeatSynced | EmoteFlags.CancelOnMove |
                           EmoteFlags.CancelOnPosture | EmoteFlags.YieldRightToHeldItem;

                case EmoteId.TavernStomp:
                case EmoteId.Squats:
                    return EmoteFlags.Looping | EmoteFlags.BeatSynced | EmoteFlags.CancelOnMove |
                           EmoteFlags.CancelOnPosture;

                case EmoteId.Sway:
                    return EmoteFlags.Looping | EmoteFlags.BeatSynced | EmoteFlags.CancelOnMove |
                           EmoteFlags.YieldRightToHeldItem;

                case EmoteId.CrossedArms:
                case EmoteId.HandsOnHips:
                    return EmoteFlags.Looping | EmoteFlags.CancelOnMove | EmoteFlags.CancelOnPosture;

                default:
                    return EmoteFlags.None;
            }
        }

        public static bool IsLooping(EmoteId id) => (FlagsOf(id) & EmoteFlags.Looping) != 0;
        public static bool IsLoopingRaw(byte rawEmote) => IsLooping((EmoteId)rawEmote);
        public static bool IsBeatSynced(EmoteId id) => (FlagsOf(id) & EmoteFlags.BeatSynced) != 0;

        /// <summary>Beat loop period in milliseconds (4-beat phrase for dances, 1-rep cycle for squats).</summary>
        public static long BeatPeriodMs(EmoteId id)
        {
            switch (id)
            {
                case EmoteId.SeaJig: return 2000L;      // 120 BPM (500 ms per beat, 4-beat bar)
                case EmoteId.TavernStomp: return 2222L; // ~108 BPM (555.5 ms per beat, 4-beat bar)
                case EmoteId.Sway: return 2608L;        // ~92 BPM (652 ms per beat, 4-beat bar)
                case EmoteId.Squats: return 1600L;      // 1.6 s per squat repetition
                default: return 0L;
            }
        }

        /// <summary>Duration in seconds; 0 for local-only wheel actions or unknown IDs.</summary>
        public static float Duration(EmoteId id)
        {
            switch (id)
            {
                case EmoteId.Wave: return 2.4f;
                case EmoteId.LandHo: return 3.0f;
                case EmoteId.Salute: return 2.0f;
                case EmoteId.ComeHere: return 2.6f;
                case EmoteId.Clap: return 2.6f;
                case EmoteId.Shrug: return 1.6f;
                case EmoteId.Hooray: return 2.4f;
                case EmoteId.Point: return 2.5f;
                case EmoteId.Cheers: return 2.2f;
                case EmoteId.Offer: return 120f;
                case EmoteId.Nod: return 1.3f;
                case EmoteId.HeadShake: return 1.4f;
                case EmoteId.Facepalm: return 2.2f;
                case EmoteId.WipeBrow: return 1.9f;
                case EmoteId.Bow: return 2.2f;
                case EmoteId.HatTip: return 1.8f;
                case EmoteId.SeaJig:
                case EmoteId.TavernStomp:
                case EmoteId.Sway:
                case EmoteId.CrossedArms:
                case EmoteId.HandsOnHips:
                case EmoteId.Squats:
                    return DefaultLoopDurationSec;
                default:
                    return 0f;
            }
        }

        /// <summary>
        /// Computes normalized 0..1 loop phase from a 64-bit server clock without float32 precision loss,
        /// even on Dedicated WorldServers running continuously for months.
        /// </summary>
        public static float ComputeBeatPhase01(long serverTickMs, long periodMs)
        {
            if (periodMs <= 0L) return 0f;
            long mod = serverTickMs % periodMs;
            if (mod < 0L) mod += periodMs;
            return (float)((double)mod / (double)periodMs);
        }

        /// <summary>
        /// Detects discrete dance rhythm triggers (foot stomp / clap) between consecutive normalized bar phases.
        /// Keeps local sound feedback 100% deterministic with zero extra wire traffic.
        /// </summary>
        public static void DetectDanceRhythmPulses(
            EmoteId id,
            float prevPhase01,
            float curPhase01,
            out bool stepPulse,
            out bool clapPulse)
        {
            stepPulse = false;
            clapPulse = false;
            if (prevPhase01 < 0f || curPhase01 < 0f) return;
            float delta = curPhase01 - prevPhase01;
            if (delta < 0f) delta += 1f;
            if (delta <= 1e-5f || delta > 0.35f) return; // ignore huge jumps / initial frame

            if (id == EmoteId.SeaJig)
            {
                if (CrossedUnit(prevPhase01, curPhase01, 0.00f) ||
                    CrossedUnit(prevPhase01, curPhase01, 0.25f) ||
                    CrossedUnit(prevPhase01, curPhase01, 0.50f) ||
                    CrossedUnit(prevPhase01, curPhase01, 0.75f))
                {
                    stepPulse = true;
                }
            }
            else if (id == EmoteId.TavernStomp)
            {
                if (CrossedUnit(prevPhase01, curPhase01, 0.02f) ||
                    CrossedUnit(prevPhase01, curPhase01, 0.52f))
                {
                    stepPulse = true;
                }
                if (CrossedUnit(prevPhase01, curPhase01, 0.26f) ||
                    CrossedUnit(prevPhase01, curPhase01, 0.76f))
                {
                    clapPulse = true;
                }
            }
        }

        public static bool ShouldCancelEmote(
            EmoteId id,
            float elapsedSec,
            float moveSpeedMps,
            bool sittingOrLeaning,
            bool crouching,
            bool lying,
            bool inWater,
            bool grounded)
        {
            if (id == EmoteId.None) return false;
            float duration = Duration(id);
            if (duration <= 0f || elapsedSec >= duration) return true;
            if (lying) return true;

            EmoteFlags flags = FlagsOf(id);
            if ((flags & EmoteFlags.CancelOnMove) != 0 && elapsedSec > 0.3f && moveSpeedMps > EmoteCancelSpeedMps)
                return true;
            if ((flags & EmoteFlags.CancelOnPosture) != 0 && (sittingOrLeaning || crouching || inWater || !grounded))
                return true;

            return false;
        }

        public static bool Evaluate(
            EmoteId id,
            float elapsedSec,
            long serverTickMs,
            float lookPitchDeg,
            float drunkFactor,
            bool rightHandBusy,
            float thighLenM,
            float shinLenM,
            out EmoteBodyPose pose)
        {
            pose = default;
            float duration = Duration(id);
            if (duration <= 0f || elapsedSec < 0f || elapsedSec >= duration) return false;

            float t = Sanitize(elapsedSec);
            float env = Envelope(t, duration, 0.24f, 0.28f);
            float loopEnv = Envelope(t, duration, 0.28f, 0.35f);
            float drunk = AvatarPoseMath.Clamp01(Sanitize(drunkFactor));
            float drunkBoost = 1f + 0.45f * AvatarPoseMath.InverseLerp(0.25f, 1.0f, drunk);
            float thighLen = thighLenM > 0.15f ? thighLenM : 0.42f;
            float shinLen = shinLenM > 0.15f ? shinLenM : 0.42f;

            var restRight = new AvatarPoseMath.Vec3(0.08f, -0.78f, 0.14f);
            var restLeft = new AvatarPoseMath.Vec3(0.08f, -0.78f, 0.14f);

            bool ok = false;
            switch (id)
            {
                case EmoteId.Wave:
                {
                    float wave = (float)Math.Sin(t * 9.5f);
                    var active = new AvatarPoseMath.Vec3(0.36f + 0.14f * wave, 0.74f - 0.03f * Math.Abs(wave), 0.28f);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in active, env);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(22f * wave * env, -12f * env, 8f * env);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-3f * env, 0f, (-4f + 2.5f * wave) * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-2f * env, -3f * env, -3.5f * env);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, 3f * env, 2.5f * env);
                    pose.WeightShiftX = -0.022f * env;
                    ok = true;
                    break;
                }

                case EmoteId.LandHo:
                {
                    pose.Right = true;
                    var aim = Pointing(lookPitchDeg);
                    aim.X += 0.08f;
                    aim.Y += 0.06f;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in aim, env);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-4f * env, -18f * env, 4f * env);

                    var brow = new AvatarPoseMath.Vec3(-0.08f, 0.44f, 0.34f);
                    pose.Left = true;
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in brow, env);
                    pose.HasLeftWrist = true;
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * env, 22f * env, -8f * env);

                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(7f * env, 9f * env, -2f * env);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-4f * env, -5f * env, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -5f * env, 0f);
                    pose.WeightShiftX = 0.018f * env;
                    pose.KneeBounce = 0.14f * env;
                    ok = true;
                    break;
                }

                case EmoteId.Point:
                {
                    var aim = Pointing(lookPitchDeg);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in aim, env);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-4f * env, -18f * env, 4f * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(3f * env, 11f * env, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -6f * env, 0f);
                    pose.WeightShiftX = 0.014f * env;
                    ok = true;
                    break;
                }

                case EmoteId.Offer:
                {
                    float holdEnv = AvatarPoseMath.SmoothStep01(t / 0.25f);
                    var offerArm = new AvatarPoseMath.Vec3(0.04f, -0.04f + 0.018f * (float)Math.Sin(t * 2.4f), 0.78f);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in offerArm, holdEnv);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(0f, 80f * holdEnv, 6f * holdEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(3f * holdEnv, 4f * holdEnv, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.Cheers:
                {
                    float raise = Envelope(t, duration, 0.30f, 0.35f);
                    float d = (t - 0.58f) / 0.13f;
                    float clink = (float)Math.Exp(-(d * d));
                    pose.Toast = raise * (0.75f + 0.25f * clink);
                    var cheersArm = new AvatarPoseMath.Vec3(0.10f - 0.05f * clink, 0.28f + 0.16f * clink, 0.56f + 0.24f * clink);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in cheersArm, raise);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler((-12f + 10f * clink) * raise, 0f, -6f * raise);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((-4f + 9f * clink) * raise, 5f * raise, -2f * raise);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler((-5f + 8f * clink) * raise, 0f, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -3f * raise, 1.5f * raise);
                    pose.WeightShiftX = 0.016f * raise;
                    pose.KneeBounce = (0.10f + 0.14f * clink) * raise;
                    ok = true;
                    break;
                }

                case EmoteId.Salute:
                {
                    float crisp = Envelope(t, duration, 0.18f, 0.24f);
                    var sal = new AvatarPoseMath.Vec3(-0.11f, 0.46f, 0.28f);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in sal, crisp);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-4f * crisp, -20f * crisp, 0f);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-6f * crisp, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-2f * crisp, 0f, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.ComeHere:
                {
                    float pull = 0.5f + 0.5f * (float)Math.Sin(t * 7.2f);
                    var beckon = new AvatarPoseMath.Vec3(0.10f, 0.14f + 0.20f * pull, 0.84f - 0.44f * pull);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in beckon, env);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(0f, 74f * env, (-8f - 36f * pull) * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((3f - 5f * pull) * env, 4f * env, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-4f * pull * env, 0f, 0f);
                    pose.WeightShiftX = -0.012f * pull * env;
                    ok = true;
                    break;
                }

                case EmoteId.Clap:
                {
                    float rawSin = Math.Abs((float)Math.Sin(t * 9.6f));
                    float apart = (float)Math.Pow(rawSin, 0.68);
                    var clapArm = new AvatarPoseMath.Vec3(-0.24f + 0.24f * apart, 0.12f + 0.03f * (1f - apart), 0.56f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in clapArm, env);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in clapArm, env);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-20f * env, 0f, 8f * env);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-20f * env, 0f, -8f * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(2.5f * (1f - apart) * env, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(2f * (1f - apart) * env, 0f, 0f);
                    pose.KneeBounce = 0.14f * (1f - apart) * env;
                    ok = true;
                    break;
                }

                case EmoteId.Shrug:
                {
                    float shrugEnv = Envelope(t, duration, 0.22f, 0.28f);
                    var shrugArm = new AvatarPoseMath.Vec3(0.38f, -0.04f, 0.34f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in shrugArm, shrugEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in shrugArm, shrugEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * shrugEnv, 62f * shrugEnv, 8f * shrugEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * shrugEnv, -62f * shrugEnv, -8f * shrugEnv);
                    pose.ShrugLift = shrugEnv;
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-3f * shrugEnv, 0f, 11f * shrugEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-3f * shrugEnv, 0f, -2f * shrugEnv);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, 0f, 2f * shrugEnv);
                    pose.WeightShiftX = -0.020f * shrugEnv;
                    pose.KneeBounce = 0.16f * shrugEnv;
                    ok = true;
                    break;
                }

                case EmoteId.Hooray:
                {
                    float pump = (float)Math.Sin(t * 9.5f);
                    var cheerArm = new AvatarPoseMath.Vec3(0.32f, 0.86f + 0.08f * pump, 0.16f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in cheerArm, env);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in cheerArm, env);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(0f, -10f * env, 6f * env);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(0f, 10f * env, -6f * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((-7f - 2.5f * pump) * env, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-9f * env, 0f, 0f);
                    pose.KneeBounce = 0.28f * (0.5f - 0.5f * pump) * env;
                    ok = true;
                    break;
                }

                // --- Dances (beat-synced across crew via serverTickMs) ---

                case EmoteId.SeaJig:
                {
                    float bar01 = ComputeBeatPhase01(serverTickMs, BeatPeriodMs(EmoteId.SeaJig));
                    float barRad = bar01 * TwoPi;
                    float halfRad = barRad * 2f; // 2 beats per half-bar
                    float beatRad = barRad * 4f; // 4 beats per bar

                    float sideWave = (float)Math.Sin(barRad);      // alternates left/right every 2 beats
                    float hop = (float)Math.Sin(beatRad);          // brisk 120 BPM bounce
                    float liftL = Math.Max(0f, (float)Math.Sin(halfRad));
                    float liftR = Math.Max(0f, -(float)Math.Sin(halfRad));
                    float kickAccent = Math.Max(0f, (float)Math.Sin(barRad - 0.4f));

                    // Classic sailor hornpipe: folded arms across mid-chest with lively bounce, opening slightly on bar accent
                    var jigRight = new AvatarPoseMath.Vec3(-0.26f + 0.06f * kickAccent, -0.18f + 0.06f * hop, 0.42f);
                    var jigLeft = new AvatarPoseMath.Vec3(-0.24f + 0.06f * kickAccent, -0.29f + 0.06f * hop, 0.38f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in jigRight, loopEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in jigLeft, loopEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * loopEnv, 34f * loopEnv, 6f * loopEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * loopEnv, -34f * loopEnv, -6f * loopEnv);

                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(
                        (-3f + 3.5f * Math.Max(0f, -hop)) * loopEnv,
                        (10f * sideWave * drunkBoost) * loopEnv,
                        (-6.5f * sideWave * drunkBoost) * loopEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(
                        (-3f + 2.5f * hop) * loopEnv,
                        (-6f * sideWave) * loopEnv,
                        (5f * sideWave * drunkBoost) * loopEnv);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(
                        0f,
                        (-12f * sideWave) * loopEnv,
                        (5.5f * sideWave * drunkBoost) * loopEnv);
                    pose.WeightShiftX = -0.036f * sideWave * loopEnv;

                    // Full leg choreography: alternating brisk knee lifts & heel kicks + spring bounce
                    // (RootOffsetY/Z are full-weight targets; ApplyEmoteFullLegs blends them by FullLegsWeight * standMask.)
                    pose.HasFullLegs = true;
                    pose.FullLegsWeight = loopEnv;
                    float dip = Math.Max(0f, -hop);
                    pose.RootOffsetY = 0.028f * Math.Max(0f, hop) - 0.034f * dip;

                    float lThigh = -44f * liftL - 10f * dip;
                    float lShin = 72f * liftL + 22f * dip;
                    float rThigh = -44f * liftR - 10f * dip;
                    float rShin = 72f * liftR + 22f * dip;
                    pose.ThighL = new AvatarPoseMath.BoneEuler(lThigh, -10f * liftL, -7f * liftL);
                    pose.ShinL = new AvatarPoseMath.BoneEuler(lShin, 0f, 0f);
                    pose.FootL = new AvatarPoseMath.BoneEuler(liftL > 0.2f ? 20f * liftL : -(lThigh + lShin), 0f, 0f);

                    pose.ThighR = new AvatarPoseMath.BoneEuler(rThigh, 10f * liftR, 7f * liftR);
                    pose.ShinR = new AvatarPoseMath.BoneEuler(rShin, 0f, 0f);
                    pose.FootR = new AvatarPoseMath.BoneEuler(liftR > 0.2f ? 20f * liftR : -(rThigh + rShin), 0f, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.TavernStomp:
                {
                    float bar01 = ComputeBeatPhase01(serverTickMs, BeatPeriodMs(EmoteId.TavernStomp));
                    float barRad = bar01 * TwoPi;
                    float beat2 = barRad * 2f; // 2 cycles per 4-beat bar: beat 0/2 stomp, beat 1/3 clap

                    // Stomp impact peaks right after 0.0 and 0.5; clap peaks at 0.25 and 0.75
                    float clapWave = Math.Max(0f, (float)Math.Sin(beat2));
                    float slapWave = Math.Max(0f, -(float)Math.Sin(beat2));
                    float stompL = Math.Max(0f, (float)Math.Sin(barRad + 0.55f));
                    float stompR = Math.Max(0f, -(float)Math.Sin(barRad + 0.55f));
                    float kneeDip = 0.25f + 0.75f * slapWave;

                    // Alternate clapping in front of chest and slapping thighs/knees
                    var clapPos = new AvatarPoseMath.Vec3(-0.24f + 0.18f * (1f - clapWave), -0.06f + 0.05f * clapWave, 0.52f);
                    var slapPos = new AvatarPoseMath.Vec3(0.06f, -0.54f, 0.36f);
                    var armTarget = AvatarPoseMath.Vec3.Lerp(in clapPos, in slapPos, slapWave);

                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in armTarget, loopEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in armTarget, loopEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler((-18f + 26f * slapWave) * loopEnv, -56f * slapWave * loopEnv, 8f * clapWave * loopEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler((-18f + 26f * slapWave) * loopEnv, 56f * slapWave * loopEnv, -8f * clapWave * loopEnv);

                    float sideSway = (float)Math.Cos(barRad);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(
                        (7f + 8f * slapWave) * loopEnv,
                        (7f * sideSway * drunkBoost) * loopEnv,
                        (-5f * sideSway * drunkBoost) * loopEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler((4f * slapWave - 2f * clapWave) * loopEnv, 0f, (3.5f * sideSway) * loopEnv);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(2f * slapWave * loopEnv, -5f * sideSway * loopEnv, 4f * sideSway * loopEnv);
                    pose.WeightShiftX = 0.030f * sideSway * loopEnv;

                    // Trigonometric root drop keeps the planted foot glued to planks during stomp knee bend
                    pose.HasFullLegs = true;
                    pose.FullLegsWeight = loopEnv;
                    float baseThigh = -22f * kneeDip;
                    float baseShin = 44f * kneeDip;
                    float legDrop = ComputeLegShortening(baseThigh, baseShin, thighLen, shinLen);
                    pose.RootOffsetY = -legDrop;

                    float lThigh = baseThigh - 28f * stompL;
                    float lShin = baseShin + 44f * stompL;
                    float rThigh = baseThigh - 28f * stompR;
                    float rShin = baseShin + 44f * stompR;
                    pose.ThighL = new AvatarPoseMath.BoneEuler(lThigh, -8f, -5f);
                    pose.ShinL = new AvatarPoseMath.BoneEuler(lShin, 0f, 0f);
                    pose.FootL = new AvatarPoseMath.BoneEuler(stompL > 0.25f ? 10f * stompL : -(lThigh + lShin), 0f, 0f);

                    pose.ThighR = new AvatarPoseMath.BoneEuler(rThigh, 8f, 5f);
                    pose.ShinR = new AvatarPoseMath.BoneEuler(rShin, 0f, 0f);
                    pose.FootR = new AvatarPoseMath.BoneEuler(stompR > 0.25f ? 10f * stompR : -(rThigh + rShin), 0f, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.Sway:
                {
                    float bar01 = ComputeBeatPhase01(serverTickMs, BeatPeriodMs(EmoteId.Sway));
                    float barRad = bar01 * TwoPi;
                    float beatRad = barRad * 2f;

                    float sway = (float)Math.Sin(barRad);
                    float groove = 0.5f - 0.5f * (float)Math.Cos(beatRad); // soft double-time knee pulse

                    // Relaxed rhythmic sway — free hand bobs casually; right hand yields to held mug/lantern
                    var swayRight = new AvatarPoseMath.Vec3(0.20f + 0.05f * sway, -0.24f + 0.08f * groove, 0.28f);
                    var swayLeft = new AvatarPoseMath.Vec3(0.20f - 0.05f * sway, -0.24f + 0.08f * groove, 0.28f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in swayRight, loopEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in swayLeft, loopEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-8f * groove * loopEnv, 18f * loopEnv, 6f * sway * loopEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-8f * groove * loopEnv, -18f * loopEnv, 6f * sway * loopEnv);

                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(
                        (2.5f * groove) * loopEnv,
                        (7.5f * sway * drunkBoost) * loopEnv,
                        (-6.5f * sway * drunkBoost) * loopEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(
                        (4.5f * groove - 1.5f) * loopEnv,
                        (-4f * sway) * loopEnv,
                        (7.5f * sway * drunkBoost) * loopEnv);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(
                        0f,
                        (-6f * sway) * loopEnv,
                        (4.5f * sway * drunkBoost) * loopEnv);
                    pose.WeightShiftX = 0.036f * sway * loopEnv;
                    pose.KneeBounce = (0.14f + 0.24f * groove) * loopEnv;
                    ok = true;
                    break;
                }

                // --- Non-verbal social gestures ---

                case EmoteId.Nod:
                {
                    // Two crisp, C1-smooth friendly nods; zero hands taken so it works at the helm or seated.
                    float nEnv = Envelope(t, duration, 0.12f, 0.22f);
                    float nodCycle = 0.5f - 0.5f * (float)Math.Cos((t / duration) * TwoPi * 2f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler((-4f + 24f * nodCycle) * nEnv, 0f, 0f);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(3.5f * nodCycle * nEnv, 0f, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.HeadShake:
                {
                    // Three crisp side-to-side shakes; zero hands taken.
                    float sEnv = Envelope(t, duration, 0.14f, 0.22f);
                    float shake = (float)Math.Sin((t / duration) * TwoPi * 2.5f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(2f * sEnv, 24f * shake * sEnv, -4f * shake * sEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(0f, -3f * shake * sEnv, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.Facepalm:
                {
                    float fpEnv = Envelope(t, duration, 0.28f, 0.34f);
                    float shake = (float)Math.Sin(t * 5.2f) * AvatarPoseMath.SmoothStep01((t - 0.35f) / 0.35f);
                    var brow = new AvatarPoseMath.Vec3(-0.14f + 0.02f * shake, 0.42f, 0.28f);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in brow, fpEnv);
                    pose.HasRightWrist = true;
                    // Positive Yaw supinates right palm inward (-lBack) squarely onto the forehead
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * fpEnv, 78f * fpEnv, 6f * fpEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(13f * fpEnv, 5.5f * shake * fpEnv, 3f * fpEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(6.5f * fpEnv, 0f, -2f * fpEnv);
                    pose.WeightShiftX = -0.014f * fpEnv;
                    ok = true;
                    break;
                }

                case EmoteId.WipeBrow:
                {
                    float wEnv = Envelope(t, duration, 0.24f, 0.32f);
                    float sweep = AvatarPoseMath.SmoothStep01((t - 0.30f) / 0.85f); // 0 = left brow, 1 = right temple + flick
                    float sweepX = AvatarPoseMath.Lerp(-0.18f, 0.16f, sweep);
                    float sweepY = 0.44f - 0.04f * sweep;
                    float sweepZ = 0.29f + 0.05f * (float)Math.Sin(sweep * Math.PI);
                    var target = new AvatarPoseMath.Vec3(sweepX, sweepY, sweepZ);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in target, wEnv);
                    pose.HasRightWrist = true;
                    // Positive Yaw turns right palm toward brow, easing outward on the flick
                    pose.RightWrist = new AvatarPoseMath.BoneEuler((-6f + 10f * sweep) * wEnv, (62f - 22f * sweep) * wEnv, 4f * wEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler((-6f + 8f * sweep) * wEnv, (-4f + 8f * sweep) * wEnv, -4f * wEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((-4f + 6f * sweep) * wEnv, 0f, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.Bow:
                {
                    float bEnv = Envelope(t, duration, 0.36f, 0.44f);
                    // Right arm sweeps smoothly across mid-chest; left arm opens gracefully back/outward
                    var rightChest = new AvatarPoseMath.Vec3(-0.24f, -0.20f, 0.35f);
                    var leftOpen = new AvatarPoseMath.Vec3(0.42f, -0.38f, -0.10f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in rightChest, bEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in leftOpen, bEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // Positive Yaw on right presses palm flat against chest; negative Yaw on left opens palm gracefully
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * bEnv, 64f * bEnv, 4f * bEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(8f * bEnv, -34f * bEnv, 8f * bEnv);

                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(24f * bEnv, -4f * bEnv, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(8f * bEnv, 0f, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(10f * bEnv, 6f * bEnv, 0f);

                    // Subtle staggered gentleman's bow stance with planted soles
                    pose.HasFullLegs = true;
                    pose.FullLegsWeight = bEnv;
                    float legDrop = ComputeLegShortening(-14f, 24f, thighLen, shinLen);
                    pose.RootOffsetY = -legDrop;
                    pose.RootOffsetZ = -0.04f;
                    pose.ThighL = new AvatarPoseMath.BoneEuler(-16f, -6f, -3f);
                    pose.ShinL = new AvatarPoseMath.BoneEuler(26f, 0f, 0f);
                    pose.FootL = new AvatarPoseMath.BoneEuler(-10f, 0f, 0f);
                    pose.ThighR = new AvatarPoseMath.BoneEuler(10f, 10f, 4f);
                    pose.ShinR = new AvatarPoseMath.BoneEuler(12f, 0f, 0f);
                    pose.FootR = new AvatarPoseMath.BoneEuler(-14f, 0f, 0f);
                    ok = true;
                    break;
                }

                case EmoteId.HatTip:
                {
                    float hEnv = Envelope(t, duration, 0.22f, 0.30f);
                    float dip = (float)Math.Sin(AvatarPoseMath.Clamp01((t - 0.24f) / 0.72f) * Math.PI);
                    var brim = new AvatarPoseMath.Vec3(-0.04f, 0.56f - 0.05f * dip, 0.30f + 0.06f * dip);
                    pose.Right = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in brim, hEnv);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler((-8f + 18f * dip) * hEnv, -22f * hEnv, 4f * hEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(10f * dip * hEnv, -3f * hEnv, -4f * hEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(3.5f * dip * hEnv, 0f, 0f);
                    ok = true;
                    break;
                }

                // --- Captain stances & deck squats (looping) ---

                case EmoteId.CrossedArms:
                {
                    float breathe = (float)Math.Sin(t * 1.5f);
                    // Staggered Y/Z at mid-chest height so forearms stack cleanly in front of bulky coats
                    var rFold = new AvatarPoseMath.Vec3(-0.28f, -0.18f + 0.008f * breathe, 0.39f);
                    var lFold = new AvatarPoseMath.Vec3(-0.26f, -0.26f + 0.008f * breathe, 0.35f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in rFold, loopEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in lFold, loopEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // Positive R / negative L supinates palms inward against chest/arms
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * loopEnv, 38f * loopEnv, 6f * loopEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * loopEnv, -38f * loopEnv, -6f * loopEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-3.5f * loopEnv, 3f * loopEnv, -2f * loopEnv);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-1.5f * loopEnv, -3f * loopEnv, 2f * loopEnv);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -4f * loopEnv, 3f * loopEnv);
                    pose.WeightShiftX = -0.024f * loopEnv;
                    ok = true;
                    break;
                }

                case EmoteId.HandsOnHips:
                {
                    float breathe = (float)Math.Sin(t * 1.5f);
                    // Placed cleanly on outer waist just above the belt ellipse so knuckles rest at hip level
                    // This is the wrist. The fingers extend another ~16 cm towards the belt.
                    var hipGrip = new AvatarPoseMath.Vec3(0.145f, -0.62f + 0.008f * breathe, 0.10f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in hipGrip, loopEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in hipGrip, loopEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // Positive R / negative L turns palms inward onto waist/hips
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-14f * loopEnv, 36f * loopEnv, -8f * loopEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-14f * loopEnv, -36f * loopEnv, 8f * loopEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-4.5f * loopEnv, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-2f * loopEnv, 0f, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(-2f * loopEnv, 0f, 0f);
                    pose.WeightShiftX = 0.012f * loopEnv;
                    ok = true;
                    break;
                }

                case EmoteId.Squats:
                {
                    float rep01 = ComputeBeatPhase01(serverTickMs, BeatPeriodMs(EmoteId.Squats));
                    float raw = 0.5f - 0.5f * (float)Math.Cos(rep01 * TwoPi);
                    float sq = AvatarPoseMath.SmoothStep01(raw);

                    var armFwd = new AvatarPoseMath.Vec3(0.06f, -0.32f + 0.42f * sq, 0.24f + 0.50f * sq);
                    pose.Right = pose.Left = true;
                    pose.RightArm = AvatarPoseMath.Vec3.Lerp(in restRight, in armFwd, loopEnv);
                    pose.LeftArm = AvatarPoseMath.Vec3.Lerp(in restLeft, in armFwd, loopEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // Pronate palms downward (-R / +L) for balanced forward arms during squats
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * sq * loopEnv, -48f * sq * loopEnv, 0f);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * sq * loopEnv, 48f * sq * loopEnv, 0f);

                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(14f * sq * loopEnv, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-10f * sq * loopEnv, 0f, 0f);

                    // Exact trigonometric shortening keeps soles planted flat on the deck
                    pose.HasFullLegs = true;
                    pose.FullLegsWeight = loopEnv;
                    float thighDeg = -64f * sq;
                    float shinDeg = 120f * sq;
                    float drop = ComputeLegShortening(thighDeg, shinDeg, thighLen, shinLen);
                    pose.RootOffsetY = -drop;
                    pose.RootOffsetZ = -0.065f * sq;

                    float ankleComp = -(thighDeg + shinDeg);
                    pose.ThighL = new AvatarPoseMath.BoneEuler(thighDeg, -10f * sq, -4f * sq);
                    pose.ThighR = new AvatarPoseMath.BoneEuler(thighDeg, 10f * sq, 4f * sq);
                    pose.ShinL = new AvatarPoseMath.BoneEuler(shinDeg, 0f, 0f);
                    pose.ShinR = new AvatarPoseMath.BoneEuler(shinDeg, 0f, 0f);
                    pose.FootL = new AvatarPoseMath.BoneEuler(ankleComp, 0f, 0f);
                    pose.FootR = new AvatarPoseMath.BoneEuler(ankleComp, 0f, 0f);
                    ok = true;
                    break;
                }
            }

            if (!ok) return false;

            // Grip ownership takes precedence over choreography. Mirror a one-handed
            // gesture onto the free side, except when the gesture itself needs a prop.
            if (rightHandBusy && pose.Right)
            {
                if (!pose.Left && id != EmoteId.Cheers)
                {
                    pose.Left = true;
                    pose.LeftArm = pose.RightArm;
                    pose.HasLeftWrist = pose.HasRightWrist;
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(
                        pose.RightWrist.Pitch, -pose.RightWrist.Yaw, -pose.RightWrist.Roll);
                }
                pose.Right = false;
                pose.HasRightWrist = false;
                pose.RightWrist = default;
            }

            return true;
        }

        private const float TwoPi = (float)(2.0 * Math.PI);
        private const float Deg2Rad = (float)(Math.PI / 180.0);

        private static float ComputeLegShortening(float thighPitchDeg, float shinPitchDeg, float thighLen, float shinLen)
        {
            float thighRad = Math.Abs(thighPitchDeg) * Deg2Rad;
            float shinWorldRad = Math.Abs(shinPitchDeg + thighPitchDeg) * Deg2Rad;
            return thighLen * (1f - (float)Math.Cos(thighRad)) + shinLen * (1f - (float)Math.Cos(shinWorldRad));
        }

        private static bool CrossedUnit(float prev, float cur, float target)
        {
            float dTarget = target - prev;
            if (dTarget < 0f) dTarget += 1f;
            float dCur = cur - prev;
            if (dCur < 0f) dCur += 1f;
            return dTarget > 0f && dTarget <= dCur;
        }

        private static float Envelope(float t, float duration, float attackSec, float releaseSec)
        {
            float a = attackSec > 1e-4f ? AvatarPoseMath.Clamp01(t / attackSec) : 1f;
            float r = releaseSec > 1e-4f ? AvatarPoseMath.Clamp01((duration - t) / releaseSec) : 1f;
            return AvatarPoseMath.SmoothStep01(Math.Min(a, r));
        }

        private static AvatarPoseMath.Vec3 Pointing(float lookPitchDeg)
        {
            float pitch = AvatarPoseMath.Clamp(Sanitize(lookPitchDeg), -40f, 60f) * Deg2Rad;
            return new AvatarPoseMath.Vec3(0.06f, 0.10f + 0.94f * (float)Math.Sin(pitch), 0.94f * (float)Math.Cos(pitch));
        }

        private static float Sanitize(float v)
            => (float.IsNaN(v) || float.IsInfinity(v)) ? 0f : v;
    }
}
