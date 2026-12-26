using System;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Value-type snapshot copied from <see cref="PlayerStateMsg"/> so pooled deserialization
    /// scratch instances never escape past synchronous message dispatch.
    /// </summary>
    internal struct PlayerPoseSample
    {
        public long Tick;
        public uint PoseSequence;
        public uint PoseEpoch;
        public CoordFrame Frame;
        public ushort BoatIndex;
        public Vector3 Pos;
        public Quaternion Rot;
        public Quaternion HeadRot;
        public Vector3 Vel;
        public float MoveSpeed;
        public float TurnRate;
        public Vector3 HandR;
        public Vector3 HandL;
        public Vector3 LieHead;
        public Vector3 LieDir;
        public bool Crouch;
        public bool HasLocalAnim;
        public byte Hands;
        public byte SitFlags;
        public byte Alcohol;

        internal static PlayerPoseSample From(PlayerStateMsg m) => new PlayerPoseSample
        {
            Tick = m.Tick,
            PoseSequence = m.PoseSequence,
            PoseEpoch = m.PoseEpoch,
            Frame = m.Frame,
            BoatIndex = m.BoatIndex,
            Pos = m.Pos,
            Rot = m.Rot,
            HeadRot = m.HeadRot,
            Vel = m.Vel,
            MoveSpeed = m.MoveSpeed,
            TurnRate = m.TurnRate,
            HandR = m.HandR,
            HandL = m.HandL,
            LieHead = m.LieHead,
            LieDir = m.LieDir,
            Crouch = m.Crouch,
            HasLocalAnim = m.HasLocalAnim,
            Hands = m.Hands,
            SitFlags = m.SitFlags,
            Alcohol = m.Alcohol,
        };

        internal static bool IsActiveDelta(
            in PlayerPoseSample prev,
            byte prevEmote,
            long prevEmoteTick,
            in PlayerPoseSample cur,
            byte curEmote,
            long curEmoteTick)
        {
            if (prevEmote != curEmote || prevEmoteTick != curEmoteTick) return true;
            if (curEmote != 0 && !AvatarEmoteMath.IsLoopingRaw(curEmote)) return true;
            if (prev.Frame != cur.Frame || (cur.Frame == CoordFrame.Boat && prev.BoatIndex != cur.BoatIndex)) return true;
            if (prev.Crouch != cur.Crouch || prev.HasLocalAnim != cur.HasLocalAnim ||
                prev.Hands != cur.Hands || prev.SitFlags != cur.SitFlags || prev.Alcohol != cur.Alcohol) return true;

            float handDeltaSq = 0f;
            if ((cur.Hands & PlayerStateMsg.HandRight) != 0)
                handDeltaSq = Math.Max(handDeltaSq, (cur.HandR - prev.HandR).sqrMagnitude);
            if ((cur.Hands & PlayerStateMsg.HandLeft) != 0)
                handDeltaSq = Math.Max(handDeltaSq, (cur.HandL - prev.HandL).sqrMagnitude);
            if ((cur.Hands & PlayerStateMsg.Lying) != 0)
            {
                handDeltaSq = Math.Max(handDeltaSq, (cur.LieHead - prev.LieHead).sqrMagnitude);
                handDeltaSq = Math.Max(handDeltaSq, (cur.LieDir - prev.LieDir).sqrMagnitude);
            }

            return PlayerStreamPolicy.IsActiveScalar(
                posDeltaSq: (cur.Pos - prev.Pos).sqrMagnitude,
                rotDeltaDeg: Quaternion.Angle(prev.Rot, cur.Rot),
                headRotDeltaDeg: Quaternion.Angle(prev.HeadRot, cur.HeadRot),
                curVelSq: cur.Vel.sqrMagnitude,
                prevVelSq: prev.Vel.sqrMagnitude,
                prevMoveSpeed: prev.MoveSpeed,
                curMoveSpeed: cur.MoveSpeed,
                prevTurnRate: prev.TurnRate,
                curTurnRate: cur.TurnRate,
                maxHandDeltaSq: handDeltaSq);
        }

        private static float DeltaSq(in Vector3 a, in Vector3 b)
        {
            float dx = a.x - b.x;
            float dy = a.y - b.y;
            float dz = a.z - b.z;
            return dx * dx + dy * dy + dz * dz;
        }

        internal static bool IsStationaryPose(
            in PlayerPoseSample prev, byte prevEmote, long prevEmoteTick,
            in PlayerPoseSample cur, byte curEmote, long curEmoteTick)
        {
            if (prevEmote != curEmote || prevEmoteTick != curEmoteTick) return false;
            if (curEmote != 0 && !AvatarEmoteMath.IsLoopingRaw(curEmote)) return false;
            if (prev.Frame != cur.Frame || (cur.Frame == CoordFrame.Boat && prev.BoatIndex != cur.BoatIndex)) return false;
            if (prev.Crouch != cur.Crouch || prev.Hands != cur.Hands || prev.SitFlags != cur.SitFlags) return false;
            if ((cur.Hands & PlayerStateMsg.HandRight) != 0 &&
                DeltaSq(in prev.HandR, in cur.HandR) > PlayerStreamPolicy.IdleHandPosSqEpsilon) return false;
            if ((cur.Hands & PlayerStateMsg.HandLeft) != 0 &&
                DeltaSq(in prev.HandL, in cur.HandL) > PlayerStreamPolicy.IdleHandPosSqEpsilon) return false;
            if ((cur.Hands & PlayerStateMsg.Lying) != 0 &&
                (DeltaSq(in prev.LieHead, in cur.LieHead) > PlayerStreamPolicy.IdleHandPosSqEpsilon ||
                 DeltaSq(in prev.LieDir, in cur.LieDir) > PlayerStreamPolicy.IdleHandPosSqEpsilon)) return false;
            return PlayerStreamPolicy.IsStationaryKeepaliveScalar(
                gapMs: 100L,
                posDeltaSq: DeltaSq(in prev.Pos, in cur.Pos),
                rotDeltaDeg: Quaternion.Angle(prev.Rot, cur.Rot),
                headRotDeltaDeg: Quaternion.Angle(prev.HeadRot, cur.HeadRot),
                curVelSq: cur.Vel.x * cur.Vel.x + cur.Vel.y * cur.Vel.y + cur.Vel.z * cur.Vel.z,
                prevVelSq: prev.Vel.x * prev.Vel.x + prev.Vel.y * prev.Vel.y + prev.Vel.z * prev.Vel.z,
                hasLocalAnim: cur.HasLocalAnim,
                curMoveSpeed: cur.MoveSpeed,
                curTurnRate: cur.TurnRate);
        }

        internal static bool IsStationaryKeepalive(
            in PlayerPoseSample prev, byte prevEmote, long prevEmoteTick,
            in PlayerPoseSample cur, byte curEmote, long curEmoteTick)
        {
            long gapMs = cur.Tick - prev.Tick;
            if (gapMs <= PlayerStreamPolicy.StationaryKeepaliveMinGapMs ||
                gapMs > PlayerStreamPolicy.StationaryKeepaliveMaxGapMs)
                return false;
            return IsStationaryPose(in prev, prevEmote, prevEmoteTick, in cur, curEmote, curEmoteTick);
        }
    }
}
