using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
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
        Assert(placement.UsedPierBerth && placement.NeedsInitialDockMooring && !placement.AnchorSet && placement.AnchorLength == 0f,
            "Dragon Cliffs recovery must prefer a free pier berth over harbour anchorage");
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
        var recoverReply = wire.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<VesselLifecycleStateMsg>().Single(m => m.RequestId == 2);
        Assert(recoverReply.BoatIndex == target.BoatIndex && recoverReply.Succeeded &&
               recoverReply.UsedPierBerth && recoverReply.DestinationPortIndex == port.PortIndex &&
               target.RealPos == placement.RealPos && target.Generation == plan.NextGeneration && target.WaterLevel == 0f &&
               target.NeedsInitialDockMooring && !target.AnchorSet && target.AnchorLength == 0f,
            "legacy adapter must apply the planned pier move and reply with UsedPierBerth=true");
        var shorePlan = VesselRelocationPlan.FromServer(recoverReply);
        Assert(shorePlan.PlaceAshore(false) && shorePlan.PlaceAshore(true) &&
            !shorePlan.RideWithVessel && shorePlan.TryGetWater(false, out float water) && water == 0f,
            "normal recovery drains the hull and places the requester ashore even under another simulator");
        Assert(target.Moorings.Count == 0 && inbound.Moorings.Count == 1 &&
               inbound.Moorings[0].TargetDockId == 99 && bystander.Moorings.Count == 1,
            "recovery must preserve dock links and links to other vessels");
        var delayed = new[] { new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = target.BoatIndex },
            inbound.Moorings[0], bystander.Moorings[0] };
        Assert(host.FilterUnavailableMooringsExternal(delayed).SequenceEqual(delayed.Skip(1)),
            "an in-flight source checkpoint cannot restore a line to the just-relocated hull");
        target.SuppressPoseUpdatesUntilLogicMs = 0;
        Assert(host.FilterUnavailableMooringsExternal(delayed).Length == 3,
            "fresh vessel links are allowed again once the relocation fence expires");
        Assert(host.Database.LastOperationId == operation,
            "protocol 143 recovery must not introduce a durable writer without a safe operation identity");

        // 1. ModePlayerAndVesselAboard keeps the player aboard the moved vessel and sets StayAboard flag,
        //    and admin debug teleport carries any other rider aboard that vessel together with it.
        ClientIdentity riderId = IdentityCrypto.GenerateIdentity();
        const uint riderSid = 19;
        AuthenticateModClient(host, wire, riderSid, riderId, "Rider", Array.Empty<ModRegistrationRecord>(), out bool riderRej);
        Assert(!riderRej, "rider admitted");
        Assert(host.SessionsByIdInternal.TryGetValue(sid, out var primarySess), "primary session exists");
        Assert(host.SessionsByIdInternal.TryGetValue(riderSid, out var riderSess), "rider session exists");
        primarySess.AboardBoatIndex = target.BoatIndex;
        riderSess.AboardBoatIndex = target.BoatIndex;

        // Non-starter port #1 (Al'Nilem, activeForSpawn=false in port-berths.json) must prefer a free pier berth,
        // NOT harbour anchorage or raw land (port.X, fallbackY, port.Z).
        Assert(WorldPortCatalog.TryGetPort(1, out PortCatalogEntry alNilem), "Al'Nilem port exists");
        VesselSpawnPlan alNilemPlan = VesselRecoveryPlanner.PlanAnchorage(host.Database, alNilem, target, host.Ports, host.VesselCatalog);
        Assert(alNilemPlan.RealPos.y < -0.1f && alNilemPlan.UsedPierBerth && alNilemPlan.NeedsInitialDockMooring && !alNilemPlan.AnchorSet,
            "Al'Nilem recovery must place boat at a free pier berth in surveyed water (y=" + alNilemPlan.RealPos.y + ", pier=" + alNilemPlan.UsedPierBerth + ")");

        // Regular (non-admin) recovery while another player is aboard must leave the boat with the rider
        // and send shore RealPos + non-zero PoseEpoch to the recovering player.
        wire.Sent.Clear();
        SendModWireMsg(host, sid, new RecoverVesselRequestMsg
        {
            Mode = RecoverVesselRequestMsg.ModePlayerAndVesselAboard,
            BoatIndex = target.BoatIndex,
            DestinationPortIndex = (ushort)alNilem.PortIndex,
            ClientRequestId = 3,
        });
        var occupiedReply = wire.Sent
            .Where(p => p.SessionId == sid && p.Msg is VesselLifecycleStateMsg lc && lc.RequestId == 3)
            .Select(p => (VesselLifecycleStateMsg)p.Msg)
            .FirstOrDefault();
        Assert(occupiedReply != null && !occupiedReply.Succeeded && occupiedReply.PoseEpoch != 0u &&
               occupiedReply.DestinationPortIndex == alNilem.PortIndex &&
               occupiedReply.RealPos == new Vector3(alNilem.X, 1.5f, alNilem.Z) &&
               target.RealPos == placement.RealPos,
            "occupied recovery must leave boat untouched and recover player ashore with shore RealPos");

        // Admin rider/observer routing is covered by TestNonLeaderAdminDebugCommands.
        primarySess.AboardBoatIndex = target.BoatIndex;
        riderSess.AboardBoatIndex = target.BoatIndex;
        wire.Sent.Clear();
        host.ExecuteAdminCommand("passout port");
        Assert(host.PassOutRecoverToPort, "passout port command must enable PassOutRecoverToPort");
        Assert(wire.Sent.Any(p => p.Msg is CrewRosterStateMsg roster && roster.PassOutRecoverToPort),
            "passout port must broadcast updated PassOutRecoverToPort=true in CrewRosterStateMsg");
        wire.Sent.Clear();
        host.ExecuteAdminCommand("passout boat");
        Assert(!host.PassOutRecoverToPort, "passout boat command must restore default PassOutRecoverToPort=false");
        Assert(wire.Sent.Any(p => p.Msg is CrewRosterStateMsg roster && !roster.PassOutRecoverToPort),
            "passout boat must broadcast updated PassOutRecoverToPort=false in CrewRosterStateMsg");

        wire.Sent.Clear();
        host.ExecuteAdminCommand("nightshops on");
        Assert(host.ShopsOpenAtNight && !host.PassOutRecoverToPort &&
            wire.Sent.Any(p => p.Msg is CrewRosterStateMsg roster && roster.ShopsOpenAtNight) &&
            SimpleJson.GetBool(SimpleJson.ParseObject(host.ExecuteAdminCommand("status --json")), "shopsOpenAtNight", false),
            "nightshops on must broadcast only its own rule and report it in panel status");
        wire.Sent.Clear();
        Assert(host.ExecuteAdminCommand("nightshops maybe").StartsWith("Usage") && host.ShopsOpenAtNight &&
            host.ExecuteAdminCommand("nightshops").Contains("ShopsOpenAtNight=True") && wire.Sent.Count == 0,
            "an unknown argument or a query must not change or broadcast the rule");
        host.ExecuteAdminCommand("nightshops off");
        Assert(!host.ShopsOpenAtNight &&
            wire.Sent.Any(p => p.Msg is CrewRosterStateMsg roster && !roster.ShopsOpenAtNight) &&
            !SimpleJson.GetBool(SimpleJson.ParseObject(host.ExecuteAdminCommand("status --json")), "shopsOpenAtNight", true),
            "nightshops off must restore and broadcast vanilla hours");
        Assert(host.TrySetEmbeddedShopsOpenAtNight(null, out bool toggledOn) && toggledOn && host.ShopsOpenAtNight &&
            host.TrySetEmbeddedShopsOpenAtNight(false, out bool toggledOff) && !toggledOff && !host.ShopsOpenAtNight,
            "embedded night shops toggle must update and broadcast the live rule");
        var nightCfg = ServerConfig.FromJson(new ServerConfig { ShopsOpenAtNight = true }.ToJson());
        DedicatedGameplayPolicy.Apply(nightCfg);
        Assert(nightCfg.ShopsOpenAtNight && !new ServerConfig().ShopsOpenAtNight && !ServerConfig.FromJson("{}").ShopsOpenAtNight,
            "ShopsOpenAtNight must survive the config file and default to vanilla hours");

        // Live nightshops command persists to server.config.json and respects AccessChangesSessionOnly.
        string nightPersistDir = Path.Combine(tempRoot, "night-shops-config-persist");
        string nightCfgPath = Path.Combine(nightPersistDir, "server.config.json");
        var diskCfg = ServerConfig.LoadOrCreateFromFile(nightCfgPath, out _, defaultWorldDirectory: ".");
        diskCfg.UseRealStarterWorld = false;
        using (var diskHost = new WorldServerHost(nightPersistDir, new ModApiSmokeTransport(), diskCfg))
        {
            Assert(!diskHost.ExecuteAdminCommand("nightshops on").Contains("failed") &&
                ServerConfig.LoadReadOnlyFromFile(nightCfgPath).ShopsOpenAtNight,
                "nightshops on must persist ShopsOpenAtNight=true to server.config.json");
            Assert(!diskHost.ExecuteAdminCommand("nightshops off").Contains("failed") &&
                !ServerConfig.LoadReadOnlyFromFile(nightCfgPath).ShopsOpenAtNight,
                "nightshops off must persist ShopsOpenAtNight=false to server.config.json");
            diskHost.Config.AccessChangesSessionOnly = true;
            Assert(diskHost.ExecuteAdminCommand("nightshops on").Contains("(this session only)") &&
                diskHost.ShopsOpenAtNight && !ServerConfig.LoadReadOnlyFromFile(nightCfgPath).ShopsOpenAtNight,
                "session-only config must not overwrite server.config.json on disk");
        }

        // ServerConfig JSON round-trip & DedicatedGameplayPolicy preservation.
        var passOutCfg = new ServerConfig { PassOutRecoverToPort = true };
        var parsedPassOut = ServerConfig.FromJson(passOutCfg.ToJson());
        Assert(parsedPassOut.PassOutRecoverToPort, "PassOutRecoverToPort=true must survive ServerConfig JSON round-trip");
        DedicatedGameplayPolicy.Apply(parsedPassOut);
        Assert(parsedPassOut.PassOutRecoverToPort, "DedicatedGameplayPolicy must not retire PassOutRecoverToPort");

        // Solo ModePlayerAndVesselAboard keeps player aboard with StayAboard flag.
        riderSess.AboardBoatIndex = 0;
        var riderPr = host.Database.Players[riderId.PlayerId];
        riderPr.SupportKind = SupportAnchorKind.Shore;
        riderPr.SupportVesselId = Guid.Empty;
        riderSess.Stage = PeerJoinStage.LoadingBootstrap;
        wire.Sent.Clear();
        SendModWireMsg(host, sid, new RecoverVesselRequestMsg
        {
            Mode = RecoverVesselRequestMsg.ModePlayerAndVesselAboard,
            BoatIndex = target.BoatIndex,
            DestinationPortIndex = (ushort)alNilem.PortIndex,
            ClientRequestId = 4,
        });
        var aboardReply = wire.Sent
            .Where(p => p.SessionId == sid && p.Msg is VesselLifecycleStateMsg lc && lc.RequestId == 4)
            .Select(p => (VesselLifecycleStateMsg)p.Msg)
            .FirstOrDefault();
        Assert(aboardReply != null && aboardReply.Succeeded && aboardReply.StayAboard &&
               aboardReply.UsedPierBerth && aboardReply.DestinationPortIndex == alNilem.PortIndex &&
               target.NeedsInitialDockMooring && !target.AnchorSet &&
               primarySess.AboardBoatIndex == target.BoatIndex &&
               player.SupportKind == SupportAnchorKind.Vessel &&
               player.SupportVesselId == target.VesselId,
            "ModePlayerAndVesselAboard must keep solo player aboard with StayAboard=true and UsedPierBerth=true");
        var queued = riderSess.CatchUpQueue.Select(delta => delta.Value).OfType<VesselLifecycleStateMsg>()
            .Single(m => m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.BoatIndex == target.BoatIndex);
        Assert(queued.UsedPierBerth && queued.DestinationPortIndex == alNilem.PortIndex &&
            queued.Manifest.Generation == target.Generation && queued.RealPos == target.RealPos &&
            !queued.StayAboard && queued.PoseEpoch == 0 && queued.RequestId == 0,
            "a loading observer catches up on the new pier and generation without personal rider state");
        riderSess.Stage = PeerJoinStage.Playing;

        // Second vessel recovering to Al'Nilem takes the next free pier berth; once all pier berths are full,
        // a further vessel falls back to the surveyed harbour anchorage.
        var alNilemBerths = host.Ports.GetAllBerthsForPort(alNilem.PortIndex);
        Assert(alNilemBerths.Count >= 2, "Al'Nilem has multiple surveyed pier berths");
        VesselSpawnPlan secondBerth = VesselRecoveryPlanner.PlanAnchorage(host.Database, alNilem, inbound, host.Ports, host.VesselCatalog);
        Assert(secondBerth.UsedPierBerth && (secondBerth.RealPos - target.RealPos).sqrMagnitude > 4f,
            "second vessel recovering to Al'Nilem must pick the next free pier berth");
        var tempBlockers = new System.Collections.Generic.List<Guid>();
        for (int b = 0; b < alNilemBerths.Count; b++)
        {
            if ((alNilemBerths[b].Pos - target.RealPos).sqrMagnitude < 4f) continue;
            var occ = host.Database.AddStarterVessel((ushort)(150 + b), alNilemBerths[b].Pos);
            tempBlockers.Add(occ.VesselId);
        }
        VesselSpawnPlan overflowAnchorage = VesselRecoveryPlanner.PlanAnchorage(host.Database, alNilem, bystander, host.Ports, host.VesselCatalog);
        Assert(!overflowAnchorage.UsedPierBerth && overflowAnchorage.AnchorSet && !overflowAnchorage.NeedsInitialDockMooring,
            "recovery must fall back to surveyed anchorage when all pier berths are occupied");
        foreach (Guid occId in tempBlockers) host.Database.Vessels.Remove(occId);

        // Post-PoseEpoch boat-local PlayerStateMsg on the relocated vessel must be accepted
        // immediately (clearing PendingTeleportGuardUntilMs) instead of being rejected for 4 s.
        Assert(primarySess.PendingTeleportGuardUntilMs > 0L && primarySess.PendingTeleportTargetBoatIndex == target.BoatIndex,
            "ModePlayerAndVesselAboard must arm boat-targeted teleport guard");
        SendModWireMsg(host, sid, new PlayerStateMsg
        {
            NetId = primarySess.NetId,
            Tick = 100,
            PoseSequence = 1,
            PoseEpoch = aboardReply.PoseEpoch,
            Frame = CoordFrame.Boat,
            BoatIndex = target.BoatIndex,
            Pos = new Vector3(0.4f, 1.6f, -0.3f),
            Rot = Quaternion.identity,
        });
        Assert(primarySess.PendingTeleportGuardUntilMs == 0L && primarySess.PendingTeleportTargetBoatIndex == 0,
            "valid post-PoseEpoch CoordFrame.Boat pose must clear PendingTeleportGuardUntilMs immediately");
        Assert((player.SupportPos - new Vector3(0.4f, 1.6f, -0.3f)).sqrMagnitude < 0.01f,
            "accepted post-teleport boat-local pose must update PlayerRecord.SupportPos");
    }
}
