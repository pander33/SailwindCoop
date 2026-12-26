using System;
using System.Collections.Generic;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // One-shot diagnostic gate per unknown hull prefab so hot pose paths never format logs repeatedly.
        private readonly HashSet<int> _warnedUnknownHullPrefabs = new HashSet<int>();

        internal int UnknownHullFallbackCount { get; private set; }

        internal static Quaternion NormalizePlayerSupportRot(Quaternion rot)
            => WorldPortCatalog.NormalizeOrIdentity(rot);

        internal static bool HasSavedDeckLocalOffset(Vector3 pos)
            => IsFinite(pos) && pos != Vector3.zero && pos.sqrMagnitude < 10000f;

        internal static bool PlayerMatchesSupportVessel(PlayerRecord player, VesselRecord vessel)
        {
            if (player == null || vessel == null || vessel.IsStored || player.SupportKind != SupportAnchorKind.Vessel)
                return false;
            if (player.SupportVesselId != Guid.Empty)
            {
                return player.SupportVesselId == vessel.VesselId &&
                       (player.SupportBoatIndex == 0 || player.SupportBoatIndex == vessel.BoatIndex);
            }
            return player.SupportBoatIndex != 0 && player.SupportBoatIndex == vessel.BoatIndex;
        }

        internal bool TryFindPlayerSupportVessel(PlayerRecord player, out VesselRecord vessel)
        {
            vessel = null;
            if (player == null || player.SupportKind != SupportAnchorKind.Vessel)
                return false;

            if (player.SupportVesselId != Guid.Empty)
            {
                if (!Database.Vessels.TryGetValue(player.SupportVesselId, out VesselRecord byId) ||
                    byId == null || byId.IsStored)
                    return false;
                if (player.SupportBoatIndex != 0 && player.SupportBoatIndex != byId.BoatIndex)
                    return false;
                vessel = byId;
                return true;
            }

            if (player.SupportBoatIndex > 0 && player.SupportBoatIndex != ushort.MaxValue &&
                Database.TryGetVesselByBoatIndex(player.SupportBoatIndex, out VesselRecord byIdx) &&
                byIdx != null && !byIdx.IsStored)
            {
                vessel = byIdx;
                return true;
            }

            return false;
        }

        internal bool TryResolveVesselHullLocalToWorldPose(
            VesselRecord vessel,
            Vector3 hullLocalPos,
            Quaternion hullLocalRot,
            out Vector3 worldPos,
            out Quaternion worldRot,
            out bool knownHull)
        {
            worldPos = Vector3.zero;
            worldRot = Quaternion.identity;
            knownHull = false;
            if (vessel == null || !IsReasonablePos(vessel.RealPos) || !IsFinite(vessel.Rot) || !IsFinite(hullLocalPos))
                return false;

            knownHull = WorldPortCatalog.ConvertHullLocalToWorldPose(
                vessel.PrefabIndex, vessel.RealPos, vessel.Rot, hullLocalPos, hullLocalRot,
                out Vector3 candidatePos, out Quaternion candidateRot);

            if (!knownHull)
            {
                UnknownHullFallbackCount++;
                if (_warnedUnknownHullPrefabs.Add(vessel.PrefabIndex))
                {
                    EmitLog("[Geometry] Unknown vessel PrefabIndex=" + vessel.PrefabIndex +
                            " (boat #" + vessel.BoatIndex + "); using identity hull-in-body approximation.");
                }
            }

            if (!IsReasonablePos(candidatePos) || !IsFinite(candidateRot))
                return false;

            worldPos = candidatePos;
            worldRot = candidateRot;
            return true;
        }

        internal bool TryResolveVesselHullLocalToWorldPos(VesselRecord vessel, Vector3 hullLocalPos, out Vector3 worldPos)
            => TryResolveVesselHullLocalToWorldPose(vessel, hullLocalPos, Quaternion.identity, out worldPos, out _, out _);

        internal static bool TryResolveVesselBodyLocalToWorldPos(VesselRecord vessel, Vector3 bodyLocalPos, out Vector3 worldPos)
        {
            worldPos = Vector3.zero;
            if (vessel == null || !IsReasonablePos(vessel.RealPos) || !IsFinite(vessel.Rot) || !IsFinite(bodyLocalPos))
                return false;

            Vector3 candidate = WorldPortCatalog.ConvertBodyLocalToWorldPos(vessel.RealPos, vessel.Rot, bodyLocalPos);
            if (!IsReasonablePos(candidate))
                return false;

            worldPos = candidate;
            return true;
        }

        internal bool TryResolveAboardPlayerWorldPose(
            WorldClientSession session,
            PlayerRecord player,
            VesselRecord vessel,
            out Vector3 worldPos,
            out Quaternion worldRot,
            out bool isTemporaryVesselCenter)
        {
            worldPos = Vector3.zero;
            worldRot = Quaternion.identity;
            isTemporaryVesselCenter = false;
            if (!PlayerMatchesSupportVessel(player, vessel) || !IsReasonablePos(vessel.RealPos) || !IsFinite(vessel.Rot))
                return false;

            if (HasSavedDeckLocalOffset(player.SupportPos))
            {
                return TryResolveVesselHullLocalToWorldPose(
                    vessel, player.SupportPos, player.SupportRot,
                    out worldPos, out worldRot, out _);
            }

            if (session != null && session.HasMirrorPose &&
                session.MirrorPoseVessel == vessel.VesselId &&
                session.MirrorPoseGeneration == vessel.Generation &&
                IsFinite(session.MirrorPose) && session.MirrorPose.sqrMagnitude < 10000f)
            {
                return TryResolveVesselHullLocalToWorldPose(
                    vessel, session.MirrorPose, player.SupportRot,
                    out worldPos, out worldRot, out _);
            }

            // Before the first accepted deck snapshot (when SupportPos is still uninitialized zero),
            // report the temporary vessel body center distinctly from a computed passenger deck point.
            isTemporaryVesselCenter = true;
            worldPos = vessel.RealPos;
            if (!TryResolveVesselHullLocalToWorldPose(vessel, Vector3.zero, player.SupportRot, out _, out worldRot, out _))
                worldRot = WorldPortCatalog.NormalizeOrIdentity(vessel.Rot);
            return true;
        }
    }
}
