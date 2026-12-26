using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNonLeaderAdminDebugCommands(string tempRoot)
    {
        var config = new ServerConfig
        {
            WorldId = "admin-debug-ops", Port = 0, UseRealStarterWorld = false, ShareMods = false,
        };
        var guestId = IdentityCrypto.GenerateIdentity();
        var adminId = IdentityCrypto.GenerateIdentity();
        config.AdminIds.Add(adminId.PlayerId.ToString("N"));
        var position = EconomyEngine.MerchantAnchor(0);
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, config.WorldId), transport, config);
        VesselRecord vessel = host.Database.AddStarterVessel(10, position);
        var guest = host.Database.GetOrCreatePlayer(guestId.PlayerId, "Leader", "");
        var admin = host.Database.GetOrCreatePlayer(adminId.PlayerId, "AdminMember", "");
        guest.SupportKind = admin.SupportKind = SupportAnchorKind.Shore;
        guest.SupportPos = admin.SupportPos = position;

        uint guestNet = AuthenticateModClient(host, transport, 90, guestId, "Leader",
            Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected, "debug-ops non-operator leader admitted");
        uint adminNet = AuthenticateModClient(host, transport, 91, adminId, "AdminMember",
            Array.Empty<ModRegistrationRecord>(), out rejected);
        Assert(!rejected, "debug-ops non-leader admin admitted");
        SendModWireMsg(host, 90, new PlayerStateMsg { NetId = guestNet, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        SendModWireMsg(host, 91, new PlayerStateMsg { NetId = adminNet, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
        host.Tick(host.ClockMs + 2000L);
        var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(adminNet));
        Assert(bubble.LeaderNetId != adminNet, "admin must not be the bubble leader for debug commands");

        void SendAdmin(string command)
        {
            SendModWireMsg(host, 91, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.None,
                Payload = Encoding.UTF8.GetBytes("token:\n" + command),
            });
        }

        // Time: the server owns the dedicated clock, so the admin command advances it for everyone.
        double beforeHours = host.Database.GameDay * 24.0 + host.Database.TimeOfDay;
        transport.Sent.Clear();
        SendAdmin("debug time 1");
        double afterHours = host.Database.GameDay * 24.0 + host.Database.TimeOfDay;
        Assert(Math.Abs(afterHours - beforeHours - 1.0) < 0.0001,
            "non-leader admin debug time must advance the server clock");
        Assert(transport.Sent.Any(p => p.Msg is WorldClockStateMsg),
            "debug time must broadcast the new server clock");

        // Storm: the server forwards the request to the bubble leader, which owns storm simulation.
        transport.Sent.Clear();
        SendAdmin("debug storm");
        var stormDirective = transport.Sent
            .Where(p => p.SessionId == 90u)
            .Select(p => p.Msg)
            .OfType<WorldAdminEnvelopeMsg>()
            .FirstOrDefault(m => m.SubType == (ushort)WorldAdminSubType.DebugForceStorm);
        Assert(stormDirective != null && stormDirective.Payload != null && stormDirective.Payload.Length == 12,
            "non-leader admin debug storm must reach the bubble leader");

        // The hull is simulated by a third party. Only the two riders should move.
        var passenger = IdentityCrypto.GenerateIdentity();
        AuthenticateModClient(host, transport, 92, passenger, "Rider",
            Array.Empty<ModRegistrationRecord>(), out rejected);
        Assert(!rejected && bubble.LeaderNetId == guestNet && bubble.SimulatedBoatIndices.Contains(vessel.BoatIndex),
            "the observer must be the current simulator of the departing hull");
        host.SessionsByIdInternal[91].AboardBoatIndex = vessel.BoatIndex;
        host.SessionsByIdInternal[92].AboardBoatIndex = vessel.BoatIndex;
        vessel.WaterLevel = .5f;
        transport.Sent.Clear();
        SendAdmin("debug tp-confirm 5 " + vessel.BoatIndex + " 2147483648");
        VesselLifecycleStateMsg Receipt(uint sid) => transport.Sent.Where(p => p.SessionId == sid)
            .Select(p => p.Msg).OfType<VesselLifecycleStateMsg>()
            .Single(m => m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.Succeeded);
        var observer = VesselRelocationPlan.FromServer(Receipt(90));
        var rider = VesselRelocationPlan.FromServer(Receipt(92));
        Assert(Receipt(90).RequestId == 0 && Receipt(90).PoseEpoch == 0 &&
            !observer.RideWithVessel && !observer.PlaceAshore(false) && !observer.PlaceAshore(true) &&
            guest.SupportPos == position,
            "an observer must never enter global player recovery, even as the active simulator");
        Assert(Receipt(92).RequestId == 0 && Receipt(92).PoseEpoch != 0 &&
            rider.RideWithVessel &&
            !rider.PlaceAshore(false) && Receipt(91).RequestId == 2147483648u && Receipt(91).StayAboard,
            "passenger with a zero request id must follow the admin on a slaved hull");
        foreach (uint sid in new uint[] { 90, 91, 92 })
        {
            var plan = VesselRelocationPlan.FromServer(Receipt(sid));
            Assert(plan.TryGetWater(false, out float water) && water == .5f && water == vessel.WaterLevel,
                "all three recipients must preserve authoritative water after admin teleport");
        }
        Assert(!VesselRelocationPlan.LocalDebug.TryGetWater(false, out _) &&
            VesselRelocationPlan.LocalDebug.TryGetWater(true, out float drained) && drained == 0f,
            "offline debug teleport drains only a sunken hull");

        var firstMove = Receipt(90);
        transport.Sent.Clear();
        vessel.WaterLevel = 1f;
        SendAdmin("debug tp-confirm 9 " + vessel.BoatIndex + " 2147483651");
        var secondMove = Receipt(90);
        var generations = new BoatGenerationBook();
        generations.Set(vessel.BoatIndex, secondMove.Manifest.Generation);
        Assert(secondMove.RealPos != firstMove.RealPos &&
            generations.Compare(vessel.BoatIndex, firstMove.Manifest.Generation) == GenerationOrder.Past &&
            !VesselRelocationPlan.FromServer(secondMove).RideWithVessel,
            "a second move supersedes the first hull pose without leaving delayed observer writes");
        foreach (uint sid in new uint[] { 90, 91, 92 })
            Assert(VesselRelocationPlan.FromServer(Receipt(sid)).TryGetWater(true, out float water) &&
                water == 0f && vessel.WaterLevel == 0f, "a sunken boat must be drained for all recipients");

        // Teleport on foot through the server recovery path.
        SendAdmin("debug tp 0 0");
        Assert(admin.SupportKind == SupportAnchorKind.Shore && admin.LastVisitedPort == 0,
            "non-leader admin debug tp must move the player to port 0");

        // Teleport the vessel: admin override ignores crew ownership for debug operations.
        uint generationBefore = vessel.Generation;
        SendAdmin("debug tp 5 " + vessel.BoatIndex);
        Assert(admin.LastVisitedPort == 5 && vessel.Generation > generationBefore,
            "non-leader admin debug tp must move the vessel even without crew ownership");

        transport.Sent.Clear();
        SendAdmin("debug tp-confirm 0 65534 2147483649");
        Assert(admin.LastVisitedPort == 5 && transport.Sent.Any(p => p.SessionId == 91 &&
            p.Msg is VesselLifecycleStateMsg result && !result.Succeeded && result.RequestId == 2147483649u),
            "unknown admin vessel must yield a correlated denial without moving the player");
        transport.Sent.Clear();
        SendAdmin("debug tp-confirm 0 " + vessel.BoatIndex + " 2147483650");
        Assert(admin.LastVisitedPort == 0 && transport.Sent.Any(p => p.SessionId == 91 &&
            p.Msg is VesselLifecycleStateMsg result && result.Succeeded && result.RequestId == 2147483650u) &&
            transport.Sent.Any(p => p.SessionId == 90 && p.Msg is VesselLifecycleStateMsg shared && shared.RequestId == 0u),
            "admin confirmation is personal; other clients receive only world projection");
    }
}
