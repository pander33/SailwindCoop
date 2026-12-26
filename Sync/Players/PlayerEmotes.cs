using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>Цели рук, кистей, ног и акценты корпуса/головы жеста или танца в один момент времени.</summary>
    internal struct EmotePose
    {
        // Векторы — от плеча, в долях полной длины руки: x — наружу от тела, y — вверх,
        // z — вперёд. Так жест не зависит от роста и пропорций модели.
        public bool Right, Left;
        public float Toast;
        public Vector3 RightArm, LeftArm;
        public bool HasRightWrist, HasLeftWrist;
        public AvatarPoseMath.BoneEuler RightWrist, LeftWrist;
        public AvatarPoseMath.BoneEuler SpineAdd;
        public AvatarPoseMath.BoneEuler HeadAdd;
        public AvatarPoseMath.BoneEuler HipsAdd;
        public float WeightShiftX; // meters lateral pelvis shift when standing
        public float KneeBounce;   // 0..1 subtle stance knee soften/bounce when standing
        public float ShrugLift;    // 0..1 clavicle elevation accent

        // Полная хореография ног и вертикальный сдвиг таза (для танцев, поклона, приседаний).
        public bool HasFullLegs;
        public float FullLegsWeight;
        public float RootOffsetY;
        public float RootOffsetZ;
        public AvatarPoseMath.BoneEuler ThighL, ThighR;
        public AvatarPoseMath.BoneEuler ShinL, ShinR;
        public AvatarPoseMath.BoneEuler FootL, FootR;
    }

    /// <summary>
    /// Unity-адаптер поверх чистого C# <see cref="AvatarEmoteMath"/>.
    /// </summary>
    internal static class EmoteCatalog
    {
        /// <summary>Сектора первой страницы колеса (для обратной совместимости).</summary>
        public static EmoteId[] Wheel => AvatarEmoteMath.WheelPageGestures;

        /// <summary>Все страницы колеса жестов и танцев.</summary>
        public static EmoteId[][] WheelPages => AvatarEmoteMath.WheelPages;

        public static string PageTitle(int pageIndex)
        {
            if (pageIndex < 0 || pageIndex >= AvatarEmoteMath.WheelPageTitles.Length)
                return AvatarEmoteMath.WheelPageTitles[0];
            return AvatarEmoteMath.WheelPageTitles[pageIndex];
        }

        public static string Label(EmoteId id) => AvatarEmoteMath.Label(id);

        /// <summary>Длительность жеста в секундах; 0 для неизвестного значения или локального действия.</summary>
        public static float Duration(EmoteId id) => AvatarEmoteMath.Duration(id);

        public static bool IsLooping(EmoteId id) => AvatarEmoteMath.IsLooping(id);
        public static bool IsBeatSynced(EmoteId id) => AvatarEmoteMath.IsBeatSynced(id);
        public static long BeatPeriodMs(EmoteId id) => AvatarEmoteMath.BeatPeriodMs(id);
        public static EmoteFlags FlagsOf(EmoteId id) => AvatarEmoteMath.FlagsOf(id);

        public static bool Evaluate(EmoteId id, float t, float lookPitchDeg, out EmotePose pose)
            => Evaluate(id, t, (long)(t * 1000f), lookPitchDeg, 0f, false, 0.42f, 0.42f, out pose);

        public static bool Evaluate(
            EmoteId id,
            float elapsedSec,
            long serverTickMs,
            float lookPitchDeg,
            float drunkFactor,
            bool rightHandBusy,
            float thighLenM,
            float shinLenM,
            out EmotePose pose)
        {
            pose = default;
            if (!AvatarEmoteMath.Evaluate(id, elapsedSec, serverTickMs, lookPitchDeg, drunkFactor, rightHandBusy, thighLenM, shinLenM, out AvatarEmoteMath.EmoteBodyPose raw))
                return false;

            pose = new EmotePose
            {
                Right = raw.Right,
                Toast = raw.Toast,
                Left = raw.Left,
                RightArm = new Vector3(raw.RightArm.X, raw.RightArm.Y, raw.RightArm.Z),
                LeftArm = new Vector3(raw.LeftArm.X, raw.LeftArm.Y, raw.LeftArm.Z),
                HasRightWrist = raw.HasRightWrist,
                HasLeftWrist = raw.HasLeftWrist,
                RightWrist = raw.RightWrist,
                LeftWrist = raw.LeftWrist,
                SpineAdd = raw.SpineAdd,
                HeadAdd = raw.HeadAdd,
                HipsAdd = raw.HipsAdd,
                WeightShiftX = raw.WeightShiftX,
                KneeBounce = raw.KneeBounce,
                ShrugLift = raw.ShrugLift,
                HasFullLegs = raw.HasFullLegs,
                FullLegsWeight = raw.FullLegsWeight,
                RootOffsetY = raw.RootOffsetY,
                RootOffsetZ = raw.RootOffsetZ,
                ThighL = raw.ThighL,
                ThighR = raw.ThighR,
                ShinL = raw.ShinL,
                ShinR = raw.ShinR,
                FootL = raw.FootL,
                FootR = raw.FootR,
            };
            return true;
        }
    }
}
