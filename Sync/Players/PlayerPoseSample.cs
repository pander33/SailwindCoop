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
        public int UnsoldHeldPrefab;
        public Vector3 UnsoldHeldPos;
        public Quaternion UnsoldHeldRot;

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
            UnsoldHeldPrefab = m.UnsoldHeldPrefab > 0 ? m.UnsoldHeldPrefab : 0,
            UnsoldHeldPos = m.UnsoldHeldPrefab > 0 ? m.UnsoldHeldPos : Vector3.zero,
            UnsoldHeldRot = m.UnsoldHeldPrefab > 0 ? NormalizeOrIdentity(m.UnsoldHeldRot) : Quaternion.identity,
        };

        private static Quaternion NormalizeOrIdentity(Quaternion q)
        {
            float lenSq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            if (float.IsNaN(lenSq) || float.IsInfinity(lenSq) || lenSq < 1e-6f)
                return Quaternion.identity;
            float inv = 1f / (float)Math.Sqrt(lenSq);
            return new Quaternion(q.x * inv, q.y * inv, q.z * inv, q.w * inv);
        }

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
                prev.Hands != cur.Hands || prev.SitFlags != cur.SitFlags || prev.Alcohol != cur.Alcohol ||
                prev.UnsoldHeldPrefab != cur.UnsoldHeldPrefab) return true;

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
            if (cur.UnsoldHeldPrefab > 0)
            {
                handDeltaSq = Math.Max(handDeltaSq, (cur.UnsoldHeldPos - prev.UnsoldHeldPos).sqrMagnitude);
                if (Quaternion.Angle(prev.UnsoldHeldRot, cur.UnsoldHeldRot) > 0.5f) return true;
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
            if (prev.Crouch != cur.Crouch || prev.Hands != cur.Hands || prev.SitFlags != cur.SitFlags ||
                prev.UnsoldHeldPrefab != cur.UnsoldHeldPrefab) return false;
            if ((cur.Hands & PlayerStateMsg.HandRight) != 0 &&
                DeltaSq(in prev.HandR, in cur.HandR) > PlayerStreamPolicy.IdleHandPosSqEpsilon) return false;
            if ((cur.Hands & PlayerStateMsg.HandLeft) != 0 &&
                DeltaSq(in prev.HandL, in cur.HandL) > PlayerStreamPolicy.IdleHandPosSqEpsilon) return false;
            if ((cur.Hands & PlayerStateMsg.Lying) != 0 &&
                (DeltaSq(in prev.LieHead, in cur.LieHead) > PlayerStreamPolicy.IdleHandPosSqEpsilon ||
                 DeltaSq(in prev.LieDir, in cur.LieDir) > PlayerStreamPolicy.IdleHandPosSqEpsilon)) return false;
            if (cur.UnsoldHeldPrefab > 0 &&
                (DeltaSq(in prev.UnsoldHeldPos, in cur.UnsoldHeldPos) > PlayerStreamPolicy.IdleHandPosSqEpsilon ||
                 Quaternion.Angle(prev.UnsoldHeldRot, cur.UnsoldHeldRot) > 0.5f)) return false;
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
