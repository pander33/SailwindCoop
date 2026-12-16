using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEconomyOverhaulWageReceipt(string tempRoot)
    {
        const ushort house = 110;
        const ModFeatures features = ModFeatures.EconomyOverhaul | ModFeatures.EconomyOfficeActions124 | OfficeWagesReceipt.Feature;
        var debt = new OfficeWagesRequest(house, 18, 12, 50, 1);
        var request = Guid.NewGuid();
        var crew = Guid.NewGuid();
        var guestId = Guid.NewGuid();
        var authorityId = Guid.NewGuid();
        var replacementId = Guid.NewGuid();
        var outsidersId = Guid.NewGuid();
        var cfg = new ServerConfig { WorldId = "eo-wage-receipt", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        var world = Path.Combine(tempRoot, "eo-wage-receipt");
        var wire = new ModApiSmokeTransport();
        byte[] before = MakeOfficeWageSnapshot(false, 80);
        byte[] after = MakeOfficeWageSnapshot(true, 30);
        Assert(OfficeWagesSnapshot.IsPayment(before, after, debt), "EO 1.2.4 exact office payment delta");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 31), debt),
            "Native proposer cannot change treasury by another amount");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 30, otherDebt: 42), debt),
            "Native proposer cannot change another clerk's debt");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 30, kind: 1), debt),
            "Office wage receipt must be the native wage history record");

        static byte[] Hash(byte[] bytes)
        {
            using var sha = SHA256.Create();
            return sha.ComputeHash(bytes);
        }

        WorldClientSession Add(WorldServerHost h, uint sid, Guid id, Guid owner)
        {
            if (!h.Database.Players.ContainsKey(id)) h.Database.Players[id] = new PlayerRecord { PlayerId = id, CrewId = owner };
            var peers = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
                .GetField("_sessionsByNetId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(h);
            var peer = new WorldClientSession
            {
                NetId = sid + 100, SessionId = sid, ModFeatures = features,
                Stage = PeerJoinStage.Playing, PlayerId = id,
            };
            peers[peer.NetId] = peer;
            return peer;
        }

        void SetOffice(WorldServerHost h, WorldClientSession authority, byte[] snapshot)
        {
            Assert(h.ModCompat.HandleModMessage(new OfficeStateMsg { Data = snapshot }, new ModCompatSenderContext
            {
                SessionId = authority.SessionId, NetId = authority.NetId, PlayerId = authority.PlayerId,
                ModFeatures = authority.ModFeatures, IsPlaying = true, IsBubbleLeader = true,
            }, wire, Array.Empty<ModCompatSenderContext>()), "Publish test office baseline as authenticated authority");
        }

        byte[] Baseline(WorldServerHost h) => h.ModCompat.BuildBaselineMessages(features)
            .Select(x => x.Message).OfType<OfficeStateMsg>().Single().Data;

        Guid Order(WorldServerHost h, WorldClientSession actor, Guid id, WorldClientSession authority)
        {
            actor.NextOfficeWagesRequestMs = 0;
            wire.Sent.Clear();
            h.HandleAdminEnvelopeExternal(actor, OfficeWagesReceipt.Request(id, debt));
            var routed = wire.Sent.Single();
            Guid ticket = Guid.Empty;
            Assert(routed.SessionId == authority.SessionId && routed.Channel == PeerExt.MarketChannel &&
                routed.Method == DeliveryMethod.ReliableOrdered &&
                OfficeWagesReceipt.TryOrder((WorldAdminEnvelopeMsg)routed.Msg, out ticket, out var quote) &&
                quote.CanPay(debt, 80) && ticket != id,
                "Only current authority gets the assigned private ticket, not the requester's reply id");
            return ticket;
        }

        bool HasResult(uint sid, Guid id, byte expected) => wire.Sent.Any(p =>
            p.SessionId == sid && p.Channel == PeerExt.MarketChannel && p.Msg is WorldAdminEnvelopeMsg msg &&
            OfficeWagesReceipt.TryResult(msg, out Guid rid, out byte status, out _) &&
            rid == id && status == expected);

        using (var h = new WorldServerHost(world, wire, cfg))
        {
            var guest = Add(h, 51, guestId, crew);
            var auth = Add(h, 52, authorityId, Guid.NewGuid());
            var replacement = Add(h, 53, replacementId, Guid.NewGuid());
            var outsider = Add(h, 54, outsidersId, Guid.NewGuid());
            h.Database.OwnedHouses[house] = crew;
            h.ModCompat.SetPrimaryEconomyLeader(auth.NetId);
            SetOffice(h, auth, before);
            h.WriteEmbeddedCheckpoint(); // the accepted payment must be recovered from WAL alone.
            ulong previous = h.Database.LastOperationId;
            wire.Sent.Clear();
            h.HandleAdminEnvelopeExternal(outsider, OfficeWagesReceipt.Request(request, debt));
            Assert(wire.Sent.Count == 1 && HasResult(outsider.SessionId, request, OfficeWagesReceipt.Refused),
                "A foreign crew receives a private terminal refusal, not an authority route");

            Guid ticket = Order(h, guest, request, auth);
            wire.Sent.Clear();
            h.HandleAdminEnvelopeExternal(outsider, OfficeWagesReceipt.Proposal(ticket, Hash(before), after));
            Assert(wire.Sent.Count == 0 && h.Database.LastOperationId == previous,
                "A different authenticated peer cannot reuse the selected authority's ticket");

            // Model a pending ticket before a leader transition. Its post-state must not survive.
            h.ModCompat.SetPrimaryEconomyLeader(replacement.NetId);
            h.HandleAdminEnvelopeExternal(auth, OfficeWagesReceipt.Proposal(ticket, Hash(before), after));
            Assert(HasResult(guest.SessionId, request, OfficeWagesReceipt.Refused) &&
                Baseline(h).SequenceEqual(before) && h.Database.LastOperationId == previous,
                "A late former authority proposal never settles against the replacement's world");

            ticket = Order(h, guest, request, replacement);
            byte[] alternate = MakeOfficeWageSnapshot(false, 81);
            SetOffice(h, replacement, alternate);
            h.HandleAdminEnvelopeExternal(replacement, OfficeWagesReceipt.Proposal(ticket, Hash(alternate), MakeOfficeWageSnapshot(true, 31)));
            Assert(HasResult(guest.SessionId, request, OfficeWagesReceipt.Refused) &&
                h.Database.LastOperationId == previous && Baseline(h).SequenceEqual(alternate),
                "A changed canonical start state cannot be attributed to an earlier admitted ticket");

            SetOffice(h, replacement, before);
            ticket = Order(h, guest, request, replacement);
            h.HandleAdminEnvelopeExternal(replacement, OfficeWagesReceipt.Proposal(ticket, Hash(before), after));
            Assert(HasResult(guest.SessionId, request, OfficeWagesReceipt.Settled) &&
                HasResult(replacement.SessionId, ticket, OfficeWagesReceipt.Settled) &&
                Baseline(h).SequenceEqual(after) && h.Database.LastOperationId == previous + 1,
                "One durable commit precedes its receipt and canonical late-join baseline");

            wire.Sent.Clear();
            guest.NextOfficeWagesRequestMs = 0;
            h.HandleAdminEnvelopeExternal(guest, OfficeWagesReceipt.Request(request, debt));
            h.HandleAdminEnvelopeExternal(replacement, OfficeWagesReceipt.Proposal(ticket, Hash(before), after));
            Assert(wire.Sent.Count == 1 && HasResult(guest.SessionId, request, OfficeWagesReceipt.Settled) &&
                h.Database.LastOperationId == previous + 1, "Request and proposal replays cannot debit again");
            h.SimulateCrashDispose();
        }
        using (var restarted = new WorldServerHost(world, wire, cfg))
        {
            Assert(restarted.ReplayedWalRecords >= 1 && Baseline(restarted).SequenceEqual(after),
                "Uncheckpointed accepted wages are in the canonical late-join baseline after restart");
            var guest = Add(restarted, 61, guestId, crew);
            wire.Sent.Clear();
            ulong op = restarted.Database.LastOperationId;
            restarted.HandleAdminEnvelopeExternal(guest, OfficeWagesReceipt.Request(request, debt));
            Assert(wire.Sent.Count == 1 && HasResult(guest.SessionId, request, OfficeWagesReceipt.Settled) &&
                restarted.Database.LastOperationId == op,
                "Same signed player and request receive a persisted result even before any authority is elected");
        }
    }

    private static byte[] MakeOfficeWageSnapshot(bool paid, int funds, int otherDebt = 40, int kind = 3)
    {
        var w = new NetDataWriter();
        w.Put((byte)1); w.Put((byte)11);
        void Ints(string name, params int[] values)
        {
            w.Put(name); w.Put((byte)1); w.Put(values.Length);
            foreach (int value in values) w.Put(value);
        }
        Ints("houses", 110, 125);
        Ints("upgrades", 1, 1);
        Ints("treasury", 5, funds);
        Ints("treasuryRegions", 1);
        Ints("wages", paid ? 0 : 50, otherDebt);
        Ints("owedSince", paid ? 0 : 12, 15);
        Ints("recDay", paid ? new[] { 18 } : Array.Empty<int>());
        Ints("recHouse", paid ? new[] { 110 } : Array.Empty<int>());
        Ints("recKind", paid ? new[] { kind } : Array.Empty<int>());
        Ints("recCoin", paid ? new[] { 1 } : Array.Empty<int>());
        Ints("recAmount", paid ? new[] { -50 } : Array.Empty<int>());
        return w.CopyData();
    }
}