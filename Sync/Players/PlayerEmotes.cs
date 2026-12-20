using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Жест аватара. Значения идут в <c>PlayerStateMsg.Emote</c> — только дописывать.</summary>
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
    }

    /// <summary>Цели рук, кистей и акценты корпуса/головы жеста в один момент времени.</summary>
    internal struct EmotePose
    {
        // Векторы — от плеча, в долях полной длины руки: x — наружу от тела, y — вверх,
        // z — вперёд. Так жест не зависит от роста и пропорций модели.
        public bool Right, Left;
        public Vector3 RightArm, LeftArm;
        public bool HasRightWrist, HasLeftWrist;
        public AvatarPoseMath.BoneEuler RightWrist, LeftWrist;
        public AvatarPoseMath.BoneEuler SpineAdd;
        public AvatarPoseMath.BoneEuler HeadAdd;
        public AvatarPoseMath.BoneEuler HipsAdd;
        public float WeightShiftX; // meters lateral pelvis shift when standing
        public float KneeBounce;   // 0..1 subtle stance knee soften/bounce when standing
        public float ShrugLift; // 0..1 clavicle elevation accent
    }

    /// <summary>
    /// Процедурные жесты с плавными огибающими входа/выхода, анатомической ориентацией кистей
    /// и живым участием корпуса и головы.
    /// </summary>
    internal static class EmoteCatalog
    {
        /// <summary>Порядок секторов колеса, начиная сверху по часовой стрелке.</summary>
        public static readonly EmoteId[] Wheel =
        {
            EmoteId.Wave, EmoteId.LandHo, EmoteId.Point, EmoteId.ComeHere,
            EmoteId.Clap, EmoteId.Shrug, EmoteId.Salute, EmoteId.Hooray,
            EmoteId.Cheers, EmoteId.Sit, EmoteId.Lean, EmoteId.DiceTable,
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
                default: return "";
            }
        }

        /// <summary>Длительность жеста в секундах; 0 для неизвестного значения.</summary>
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
                default: return 0f;
            }
        }

        public static bool Evaluate(EmoteId id, float t, float lookPitchDeg, out EmotePose pose)
        {
            pose = default(EmotePose);
            float duration = Duration(id);
            if (duration <= 0f || t < 0f || t >= duration) return false;

            float env = Envelope(t, duration, 0.24f, 0.28f);
            Vector3 restRight = new Vector3(0.08f, -0.78f, 0.14f);
            Vector3 restLeft = new Vector3(0.08f, -0.78f, 0.14f);

            switch (id)
            {
                case EmoteId.Wave:
                {
                    float wave = Mathf.Sin(t * 9.5f);
                    Vector3 active = new Vector3(0.36f + 0.14f * wave, 0.74f - 0.03f * Mathf.Abs(wave), 0.28f);
                    pose.Right = true;
                    pose.RightArm = Vector3.Lerp(restRight, active, env);
                    pose.HasRightWrist = true;
                    // Plane-aligned overhead IK already faces palm forward (+Z); gentle Yaw -12° keeps palm open to viewer
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(22f * wave * env, -12f * env, 8f * env);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-3f * env, 0f, (-4f + 2.5f * wave) * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-2f * env, -3f * env, -3.5f * env);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, 3f * env, 2.5f * env);
                    pose.WeightShiftX = -0.022f * env;
                    return true;
                }

                case EmoteId.LandHo:
                {
                    pose.Right = true;
                    Vector3 aim = Pointing(lookPitchDeg);
                    aim.x += 0.08f;
                    aim.y += 0.06f;
                    pose.RightArm = Vector3.Lerp(restRight, aim, env);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-4f * env, -18f * env, 4f * env);

                    // Left hand shades brow with wider elbow flare so silhouette clearly separates from Point even under wide hats
                    pose.Left = true;
                    pose.LeftArm = Vector3.Lerp(restLeft, new Vector3(-0.08f, 0.44f, 0.34f), env);
                    pose.HasLeftWrist = true;
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * env, 22f * env, -8f * env);

                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(7f * env, 9f * env, -2f * env);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-4f * env, -5f * env, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -5f * env, 0f);
                    pose.WeightShiftX = 0.018f * env;
                    pose.KneeBounce = 0.14f * env;
                    return true;
                }

                case EmoteId.Point:
                {
                    pose.Right = true;
                    pose.RightArm = Vector3.Lerp(restRight, Pointing(lookPitchDeg), env);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-4f * env, -18f * env, 4f * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(3f * env, 11f * env, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -6f * env, 0f);
                    pose.WeightShiftX = 0.014f * env;
                    return true;
                }

                case EmoteId.Offer:
                {
                    float holdEnv = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(t / 0.25f));
                    Vector3 offerArm = new Vector3(0.04f, -0.04f + 0.018f * Mathf.Sin(t * 2.4f), 0.78f);
                    pose.Right = true;
                    pose.RightArm = Vector3.Lerp(restRight, offerArm, holdEnv);
                    pose.HasRightWrist = true;
                    // Yaw +80° (split across forearm + wrist) supinates palm straight up so the coin rests squarely on open palm
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(0f, 80f * holdEnv, 6f * holdEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(3f * holdEnv, 4f * holdEnv, 0f);
                    return true;
                }

                case EmoteId.Cheers:
                {
                    float raise = Envelope(t, duration, 0.30f, 0.35f);
                    float clink = Mathf.Exp(-Mathf.Pow((t - 0.58f) / 0.13f, 2f));
                    Vector3 cheersArm = new Vector3(0.10f - 0.05f * clink, 0.28f + 0.16f * clink, 0.56f + 0.24f * clink);
                    pose.Right = true;
                    pose.RightArm = Vector3.Lerp(restRight, cheersArm, raise);
                    pose.HasRightWrist = true;
                    pose.RightWrist = new AvatarPoseMath.BoneEuler((-12f + 10f * clink) * raise, 0f, -6f * raise);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((-4f + 9f * clink) * raise, 5f * raise, -2f * raise);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler((-5f + 8f * clink) * raise, 0f, 0f);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, -3f * raise, 1.5f * raise);
                    pose.WeightShiftX = 0.016f * raise;
                    pose.KneeBounce = (0.10f + 0.14f * clink) * raise;
                    return true;
                }

                case EmoteId.Salute:
                {
                    float crisp = Envelope(t, duration, 0.18f, 0.24f);
                    pose.Right = true;
                    pose.RightArm = Vector3.Lerp(restRight, new Vector3(-0.11f, 0.46f, 0.28f), crisp);
                    pose.HasRightWrist = true;
                    // Plane-aligned brow reach aligns fingers neatly; gentle -20° pronation sets flat salute palm
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-4f * crisp, -20f * crisp, 0f);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-6f * crisp, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-2f * crisp, 0f, 0f);
                    return true;
                }

                case EmoteId.ComeHere:
                {
                    float pull = 0.5f + 0.5f * Mathf.Sin(t * 7.2f);
                    Vector3 beckon = new Vector3(0.10f, 0.14f + 0.20f * pull, 0.84f - 0.44f * pull);
                    pose.Right = true;
                    pose.RightArm = Vector3.Lerp(restRight, beckon, env);
                    pose.HasRightWrist = true;
                    // Yaw +74° supinates palm up (split across forearm + wrist); negative Roll curls fingers inward
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(0f, 74f * env, (-8f - 36f * pull) * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((3f - 5f * pull) * env, 4f * env, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-4f * pull * env, 0f, 0f);
                    pose.WeightShiftX = -0.012f * pull * env;
                    return true;
                }

                case EmoteId.Clap:
                {
                    float rawSin = Mathf.Abs(Mathf.Sin(t * 9.6f));
                    float apart = Mathf.Pow(rawSin, 0.68f);
                    Vector3 clapArm = new Vector3(-0.24f + 0.24f * apart, 0.12f + 0.03f * (1f - apart), 0.56f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = Vector3.Lerp(restRight, clapArm, env);
                    pose.LeftArm = Vector3.Lerp(restLeft, clapArm, env);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // At Yaw 0 palms naturally face each other; radial Pitch -20° tilts fingers upward
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-20f * env, 0f, 8f * env);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-20f * env, 0f, -8f * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(2.5f * (1f - apart) * env, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(2f * (1f - apart) * env, 0f, 0f);
                    pose.KneeBounce = 0.14f * (1f - apart) * env;
                    return true;
                }

                case EmoteId.Shrug:
                {
                    float shrugEnv = Envelope(t, duration, 0.22f, 0.28f);
                    Vector3 shrugArm = new Vector3(0.38f, -0.04f, 0.34f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = Vector3.Lerp(restRight, shrugArm, shrugEnv);
                    pose.LeftArm = Vector3.Lerp(restLeft, shrugArm, shrugEnv);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // Yaw +-62° (62% forearm + 38% wrist) turns palms cleanly upward without splaying the wrists
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(-6f * shrugEnv, 62f * shrugEnv, 8f * shrugEnv);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(-6f * shrugEnv, -62f * shrugEnv, -8f * shrugEnv);
                    pose.ShrugLift = shrugEnv;
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-3f * shrugEnv, 0f, 11f * shrugEnv);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler(-3f * shrugEnv, 0f, -2f * shrugEnv);
                    pose.HipsAdd = new AvatarPoseMath.BoneEuler(0f, 0f, 2f * shrugEnv);
                    pose.WeightShiftX = -0.020f * shrugEnv;
                    pose.KneeBounce = 0.16f * shrugEnv;
                    return true;
                }

                case EmoteId.Hooray:
                {
                    float pump = Mathf.Sin(t * 9.5f);
                    Vector3 cheerArm = new Vector3(0.32f, 0.86f + 0.08f * pump, 0.16f);
                    pose.Right = pose.Left = true;
                    pose.RightArm = Vector3.Lerp(restRight, cheerArm, env);
                    pose.LeftArm = Vector3.Lerp(restLeft, cheerArm, env);
                    pose.HasRightWrist = pose.HasLeftWrist = true;
                    // Plane-aligned overhead IK naturally faces raised palms forward (+Z) with zero sleeve twist
                    pose.RightWrist = new AvatarPoseMath.BoneEuler(0f, -10f * env, 6f * env);
                    pose.LeftWrist = new AvatarPoseMath.BoneEuler(0f, 10f * env, -6f * env);
                    pose.SpineAdd = new AvatarPoseMath.BoneEuler((-7f - 2.5f * pump) * env, 0f, 0f);
                    pose.HeadAdd = new AvatarPoseMath.BoneEuler(-9f * env, 0f, 0f);
                    pose.KneeBounce = 0.28f * (0.5f - 0.5f * pump) * env;
                    return true;
                }
            }
            return false;
        }

        private static float Envelope(float t, float duration, float attackSec, float releaseSec)
        {
            float a = attackSec > 1e-4f ? Mathf.Clamp01(t / attackSec) : 1f;
            float r = releaseSec > 1e-4f ? Mathf.Clamp01((duration - t) / releaseSec) : 1f;
            return Mathf.SmoothStep(0f, 1f, Mathf.Min(a, r));
        }

        private static Vector3 Pointing(float lookPitchDeg)
        {
            float pitch = Mathf.Clamp(lookPitchDeg, -40f, 60f) * Mathf.Deg2Rad;
            return new Vector3(0.06f, 0.10f + 0.94f * Mathf.Sin(pitch), 0.94f * Mathf.Cos(pitch));
        }
    }
}
