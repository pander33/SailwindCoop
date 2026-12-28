using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal readonly struct RecoveryShorePlacement
    {
        internal readonly Vector3 RealPos;
        internal readonly short PortIndex;
        internal readonly string SceneKey;

        internal RecoveryShorePlacement(PortCatalogEntry port)
            : this(port, new Vector3(port.X, 1.5f, port.Z)) { }

        internal RecoveryShorePlacement(short portIndex,string sceneKey,Vector3 realPos)
        {
            PortIndex=portIndex;SceneKey=sceneKey;RealPos=realPos;
        }

        internal RecoveryShorePlacement(PortCatalogEntry port, Vector3 realPos)
        {
            RealPos = realPos;
            PortIndex = (short)port.PortIndex;
            SceneKey = port.Region == 1 ? "Emerald" : port.Region == 2 ? "Aestrin" : "AlAnkh";
        }
    }

    /// <summary>
    /// Resolved movement facts, without runtime leases or connection identity.
    /// The legacy adapter still applies them directly; this is not yet a durable command.
    /// </summary>
    internal sealed class VesselRecoveryPlan
    {
        internal RecoveryShorePlacement Shore { get; }
        internal Guid VesselId { get; }
        internal ushort BoatIndex { get; }
        internal uint PreviousGeneration { get; }
        internal uint NextGeneration => unchecked(PreviousGeneration + 1u);
        internal VesselSpawnPlan Placement { get; }
        internal IReadOnlyList<Guid> IncomingMooringVessels { get; }

        internal VesselRecoveryPlan(RecoveryShorePlacement shore, VesselRecord vessel,
            VesselSpawnPlan placement, List<Guid> incomingMooringVessels)
        {
            Shore = shore;
            VesselId = vessel.VesselId;
            BoatIndex = vessel.BoatIndex;
            PreviousGeneration = vessel.Generation;
            Placement = placement;
            IncomingMooringVessels = incomingMooringVessels.AsReadOnly();
        }
    }

    internal static class VesselRecoveryPlanner
    {
        internal static VesselSpawnPlan PlanAnchorage(WorldDatabase world, PortCatalogEntry port, VesselRecord vessel,
            PortCatalogService ports, VesselCatalogService vessels)
        {
            float y = vessel.RealPos.y;
            float safeY = !float.IsNaN(y) && !float.IsInfinity(y) ? Math.Max(-1f, Math.Min(2f, y)) : 0f;
            Quaternion levelRot = Quaternion.identity;
            Vector3 forward = vessel.Rot * new Vector3(0f, 0f, 1f);
            forward.y = 0f;
            if (forward.sqrMagnitude > 1e-4f)
            {
                float halfYaw = (float)Math.Atan2(forward.x, forward.z) * 0.5f;
                levelRot = new Quaternion(0f, (float)Math.Sin(halfYaw), 0f, (float)Math.Cos(halfYaw));
            }

            return VesselSpawnService.PlanRecoveryAnchorage(world, port, vessel.PrefabIndex, safeY, levelRot,
                excludeVesselId: vessel.VesselId, portCatalog: ports, vesselCatalog: vessels);
        }

        // Called only after policy and the spawn-planning hook accept the placement.
        internal static VesselRecoveryPlan PlanMovement(WorldDatabase world, RecoveryShorePlacement shore,
            VesselRecord vessel, VesselSpawnPlan acceptedPlacement)
        {
            var sources = new List<Guid>();
            foreach (VesselRecord other in world.Vessels.Values)
            {
                if (other == null || other.VesselId == vessel.VesselId || other.Moorings == null) continue;
                for (int i = 0; i < other.Moorings.Count; i++)
                {
                    if (!IsIncomingMooring(other.Moorings[i], vessel.BoatIndex)) continue;
                    sources.Add(other.VesselId);
                    break;
                }
            }
            sources.Sort();
            return new VesselRecoveryPlan(shore, vessel, acceptedPlacement, sources);
        }

        internal static bool IsIncomingMooring(MooringLinkDto link, ushort targetBoatIndex)
            => link != null && link.IsVesselTarget && link.TargetBoatIndex == targetBoatIndex;
    }
}
