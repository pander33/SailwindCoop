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
            if (curEmote != 0 || prevEmote != 0 || prevEmoteTick != curEmoteTick) return true;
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

        internal static bool IsStationaryKeepalive(in PlayerPoseSample prev, byte prevEmote, in PlayerPoseSample cur, byte curEmote)
        {
            if (prevEmote != 0 || curEmote != 0) return false;
            if (prev.Frame != cur.Frame || (cur.Frame == CoordFrame.Boat && prev.BoatIndex != cur.BoatIndex)) return false;
            if (prev.Crouch != cur.Crouch || prev.Hands != cur.Hands || prev.SitFlags != cur.SitFlags) return false;
            return PlayerStreamPolicy.IsStationaryKeepaliveScalar(
                gapMs: cur.Tick - prev.Tick,
                posDeltaSq: (cur.Pos - prev.Pos).sqrMagnitude,
                rotDeltaDeg: Quaternion.Angle(prev.Rot, cur.Rot),
                headRotDeltaDeg: Quaternion.Angle(prev.HeadRot, cur.HeadRot),
                curVelSq: cur.Vel.sqrMagnitude,
                prevVelSq: prev.Vel.sqrMagnitude,
                hasLocalAnim: cur.HasLocalAnim,
                curMoveSpeed: cur.MoveSpeed,
                curTurnRate: cur.TurnRate);
        }
    }
}
