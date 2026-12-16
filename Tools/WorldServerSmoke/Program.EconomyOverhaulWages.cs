using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEconomyOverhaulOfficeWages(string tempRoot)
    {
        const ushort house = 110;
        const ModFeatures feature = OfficeWagesRequest.Feature;
        var debt = new OfficeWagesRequest(house, 18, 12, 50, 1);
        var msg = debt.Encode();
        Assert(OfficeWagesRequest.TryRead(msg, out var saved) && saved.CanPay(debt, 50),
            "An exactly covered native debt can be paid");
        Assert(!saved.CanPay(debt, 49) && !saved.CanPay(new OfficeWagesRequest(house, 18, 12, 0, 1), 50) &&
            !saved.CanPay(new OfficeWagesRequest(house, 19, 12, 50, 1), 50) &&
            !saved.CanPay(new OfficeWagesRequest(house, 18, 13, 50, 1), 50) &&
            !saved.CanPay(new OfficeWagesRequest(house, 18, 12, 51, 1), 100) &&
            !saved.CanPay(new OfficeWagesRequest(house, 18, 12, 50, 2), 50),
            "Stale, already settled, changed or wallet-funded requests cannot enter native PayWages");
        Assert(!OfficeWagesRequest.TryRead(new OfficeWagesRequest(house, 18, 12, -1, 1).Encode(), out _) &&
            !OfficeWagesRequest.TryRead(new OfficeWagesRequest(house, 18, 20, 50, 1).Encode(), out _),
            "Invalid debt fields rejected");
        var malformed = debt.Encode();
        malformed.Payload = malformed.Payload.Concat(new byte[] { 0 }).ToArray();
        Assert(!OfficeWagesRequest.TryRead(malformed, out _), "No trailing bytes accepted in envelope");

        var cfg = new ServerConfig { WorldId = "eo-wages", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, "eo-wages"), transport, cfg);
        var sessions = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
            .GetField("_sessionsByNetId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
        WorldClientSession Add(uint sid, Guid crew)
        {
            var p = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = crew };
            host.Database.Players[p.PlayerId] = p;
            var peer = new WorldClientSession { NetId = sid + 100, SessionId = sid, ModFeatures = feature | ModFeatures.EconomyOverhaul,
                Stage = PeerJoinStage.Playing, PlayerId = p.PlayerId };
            sessions[peer.NetId] = peer;
            return peer;
        }
        var crewId = Guid.NewGuid();
        var owner = Add(51, crewId);
        var other = Add(52, Guid.NewGuid());
        var authority = Add(53, Guid.NewGuid());
        var next = Add(54, Guid.NewGuid());
        host.Database.OwnedHouses[house] = crewId;
        host.ModCompat.SetPrimaryEconomyLeader(authority.NetId);

        host.HandleAdminEnvelopeExternal(other, msg);
        host.HandleAdminEnvelopeExternal(owner, malformed);
        Assert(transport.Sent.Count == 0, "A foreign crew or malformed request must not reach the authority");
        host.HandleAdminEnvelopeExternal(owner, msg);
        host.HandleAdminEnvelopeExternal(owner, msg);
        var forwarded = transport.Sent.Single();
        Assert(forwarded.SessionId == authority.SessionId && forwarded.Channel == PeerExt.MarketChannel &&
            forwarded.Method == DeliveryMethod.ReliableOrdered &&
            OfficeWagesRequest.TryRead((WorldAdminEnvelopeMsg)forwarded.Msg, out var canonical) &&
            canonical.CanPay(debt, 50), "Owner crew request is forwarded exactly once to the authenticated authority");

        host.Identity.GrantAdmin(other.PlayerId.ToString("N"));
        other.NextOfficeWagesRequestMs = 0;
        host.ModCompat.SetPrimaryEconomyLeader(next.NetId);
        transport.Sent.Clear();
        host.HandleAdminEnvelopeExternal(other, msg);
        Assert(transport.Sent.Single().SessionId == next.SessionId,
            "An operator in any crew uses the current authority after handover");
        next.ModFeatures = ModFeatures.EconomyOverhaul;
        transport.Sent.Clear();
        owner.NextOfficeWagesRequestMs = 0;
        host.HandleAdminEnvelopeExternal(owner, msg);
        Assert(transport.Sent.Count == 0, "Do not forward to an authority without the wage adapter");
    }
}
