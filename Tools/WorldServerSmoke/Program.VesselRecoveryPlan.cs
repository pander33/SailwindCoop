using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestVesselRecoveryPlanParity(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "vessel-recovery-plan-parity");
        var wire = new ModApiSmokeTransport();
        var cfg = new ServerConfig { WorldId = "vessel-recovery-plan-parity", UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams };
        using var host = new WorldServerHost(world, wire, cfg);
        ClientIdentity identity = IdentityCrypto.GenerateIdentity();
        const uint sid = 18;
        AuthenticateModClient(host, wire, sid, identity, "Rescue", Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected, "legacy recovery requester admitted");

        PlayerRecord player = host.Database.Players[identity.PlayerId];
        VesselRecord target = host.Database.AddStarterVessel(101, new Vector3(10f, 0f, 10f));
        VesselRecord inbound = host.Database.AddStarterVessel(102, new Vector3(20f, 0f, 20f));
        VesselRecord bystander = host.Database.AddStarterVessel(103, new Vector3(30f, 0f, 30f));
        target.OwnerCrewId = player.CrewId;
        target.WaterLevel = 0.5f;
        target.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = inbound.BoatIndex });
        inbound.Moorings.Add(new MooringLinkDto { MooringIndex = 0, IsVesselTarget = true, TargetBoatIndex = target.BoatIndex });
        inbound.Moorings.Add(new MooringLinkDto { MooringIndex = 1, IsVesselTarget = true, TargetBoatIndex = target.BoatIndex });
        inbound.Moorings.Add(new MooringLinkDto { MooringIndex = 2, TargetBoatIndex = target.BoatIndex, TargetDockId = 99 });
        bystander.Moorings.Add(new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = inbound.BoatIndex });

        Assert(WorldPortCatalog.TryGetPort(9, out PortCatalogEntry port), "Dragon Cliffs fixture exists");
        var shore = new RecoveryShorePlacement(port);
        VesselSpawnPlan placement = VesselRecoveryPlanner.PlanAnchorage(host.Database, port, target, host.Ports, host.VesselCatalog);
        VesselRecoveryPlan plan = VesselRecoveryPlanner.PlanMovement(host.Database, shore, target, placement);
        var before = target.RealPos;
        ulong operation = host.Database.LastOperationId;

        Assert(shore.SceneKey == "Emerald" && shore.RealPos == new Vector3(port.X, 1.5f, port.Z) &&
               plan.VesselId == target.VesselId && plan.NextGeneration == target.Generation + 1 &&
               plan.IncomingMooringVessels.SequenceEqual(new[] { inbound.VesselId }),
            "plan must identify the exact vessel, resolved shore and inbound links");
        Assert(target.RealPos == before && target.WaterLevel == 0.5f &&
               inbound.Moorings.Count == 3 && bystander.Moorings.Count == 1,
            "planning must not mutate vessels or links");

        SendModWireMsg(host, sid, new RecoverVesselRequestMsg
        {
            Mode = RecoverVesselRequestMsg.ModePlayerOnly, DestinationPortIndex = (ushort)port.PortIndex, ClientRequestId = 1,
        });
        Assert(wire.Sent.Any(p => p.SessionId == sid && p.Msg is VesselLifecycleStateMsg lifecycle &&
               lifecycle.RequestId == 1 && lifecycle.BoatIndex == 0 && lifecycle.Succeeded) &&
               player.SupportKind == SupportAnchorKind.Shore && player.SupportPos == shore.RealPos &&
               target.RealPos == before && target.Moorings.Count == 1 && inbound.Moorings.Count == 3,
            "player-only recovery must move the sailor without moving the boat or severing moorings");

        SendModWireMsg(host, sid, new RecoverVesselRequestMsg
        {
            Mode = RecoverVesselRequestMsg.ModePlayerAndVessel, BoatIndex = target.BoatIndex,
            DestinationPortIndex = (ushort)port.PortIndex, ClientRequestId = 2,
        });
        Assert(wire.Sent.Any(p => p.SessionId == sid && p.Msg is VesselLifecycleStateMsg lifecycle &&
               lifecycle.RequestId == 2 && lifecycle.BoatIndex == target.BoatIndex && lifecycle.Succeeded) &&
               target.RealPos == placement.RealPos && target.Generation == plan.NextGeneration && target.WaterLevel == 0f,
            "legacy adapter must apply the planned move and reply with the same wire contract");
        Assert(target.Moorings.Count == 0 && inbound.Moorings.Count == 1 &&
               inbound.Moorings[0].TargetDockId == 99 && bystander.Moorings.Count == 1,
            "recovery must preserve dock links and links to other vessels");
        Assert(host.Database.LastOperationId == operation,
            "protocol 143 recovery must not introduce a durable writer without a safe operation identity");
    }
}
