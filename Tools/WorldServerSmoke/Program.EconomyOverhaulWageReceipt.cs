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
        var smooth = new[] { 1d, 2d };
        var regionalBefore = MakeOfficeWageSnapshot(false, 80, regional: true);
        var regionalAfter = MakeOfficeWageSnapshot(true, 30, regional: true);
        Assert(OfficeWagesSnapshot.IsPayment(regionalBefore, regionalAfter, debt, smooth),
            "EO 1.3.3 rolls the 30-day regional ledgers and records the converted clerk payment");
        Assert(!OfficeWagesSnapshot.IsPayment(regionalBefore, regionalAfter, debt, new[] { 1d, 3d }) &&
            !OfficeWagesSnapshot.IsPayment(regionalBefore, regionalAfter, debt) &&
            !OfficeWagesSnapshot.IsPayment(regionalBefore, MakeOfficeWageSnapshot(true, 30, regional: true, foreignTotal: 7), debt, smooth),
            "1.3.3 wage totals require the canonical exchange rate and cannot rewrite another region");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 31), debt),
            "Native proposer cannot change treasury by another amount");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 30, otherDebt: 42), debt),
            "Native proposer cannot change another clerk's debt");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 30, kind: 1), debt),
            "Office wage receipt must be the native wage history record");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 80, foreignFunds: 30), debt),
            "Identical currency in another regional treasury cannot fund this office");
        Assert(!OfficeWagesSnapshot.IsPayment(MakeOfficeWageSnapshot(false, 80, routing: false),
            MakeOfficeWageSnapshot(true, 30, routing: false), debt), "Legacy snapshots without a canonical region cannot settle receipts");
        Assert(!OfficeWagesSnapshot.IsPayment(before, MakeOfficeWageSnapshot(true, 30, targetRegion: 0), debt),
            "A proposal may not rewrite the canonical native routing table");
        var history = Enumerable.Repeat(110, 40).Prepend(125).ToArray();
        byte[] beforePrune = MakeOfficeWageSnapshot(false, 80, history: history);
        Assert(OfficeWagesSnapshot.IsPayment(beforePrune, MakeOfficeWageSnapshot(true, 30, history: history, prune: 1), debt) &&
            !OfficeWagesSnapshot.IsPayment(beforePrune, MakeOfficeWageSnapshot(true, 30, history: history, prune: 0), debt),
            "Native history may only prune the oldest row of the region getting paid");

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
            h.Database.GameDay = debt.Day;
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
            h.Database.GameDay++;
            h.HandleAdminEnvelopeExternal(replacement, OfficeWagesReceipt.Proposal(ticket, Hash(before), after));
            Assert(HasResult(guest.SessionId, request, OfficeWagesReceipt.Refused) &&
                h.Database.LastOperationId == previous && Baseline(h).SequenceEqual(before),
                "A correctly shaped native settlement cannot commit after canonical midnight");
            wire.Sent.Clear();
            guest.NextOfficeWagesRequestMs = 0;
            h.HandleAdminEnvelopeExternal(guest, OfficeWagesReceipt.Request(request, debt));
            Assert(wire.Sent.Count == 1 && HasResult(guest.SessionId, request, OfficeWagesReceipt.Refused),
                "The old debt day cannot obtain another execution ticket");

            h.Database.GameDay = debt.Day;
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
        Guid authorityRequest = Guid.NewGuid();
        ulong authorityOp;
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

            // The very same client can both request payment and provide the
            // isolated native staging proposal, but not apply the debit locally.
            restarted.ModCompat.SetPrimaryEconomyLeader(guest.NetId);
            restarted.Database.GameDay = debt.Day;
            SetOffice(restarted, guest, before);
            restarted.WriteEmbeddedCheckpoint();
            op = restarted.Database.LastOperationId;
            int personalBefore = restarted.Database.Players[guest.PlayerId].Currencies[debt.Currency];
            var selfTicket = Order(restarted, guest, authorityRequest, guest);
            Assert(restarted.Database.LastOperationId == op && Baseline(restarted).SequenceEqual(before),
                "authority requesting its own payment cannot debit before a canonical proposal");
            wire.Sent.Clear();
            restarted.HandleAdminEnvelopeExternal(guest, OfficeWagesReceipt.Proposal(selfTicket, Hash(before), after));
            authorityOp = restarted.Database.LastOperationId;
            Assert(authorityOp == op + 1 && HasResult(guest.SessionId, selfTicket, OfficeWagesReceipt.Settled) &&
                HasResult(guest.SessionId, authorityRequest, OfficeWagesReceipt.Settled) &&
                restarted.Database.Players[guest.PlayerId].Currencies[debt.Currency] == personalBefore &&
                Baseline(restarted).SequenceEqual(after), "same-peer authority action commits treasury only, with distinct results");
            restarted.SimulateCrashDispose();
        }
        using (var recovered = new WorldServerHost(world, wire, cfg))
        {
            var guest = Add(recovered, 62, guestId, crew);
            wire.Sent.Clear();
            recovered.HandleAdminEnvelopeExternal(guest, OfficeWagesReceipt.Request(authorityRequest, debt));
            Assert(recovered.Database.LastOperationId == authorityOp && Baseline(recovered).SequenceEqual(after) &&
                wire.Sent.Count == 1 && HasResult(guest.SessionId, authorityRequest, OfficeWagesReceipt.Settled),
                "authority's own payment survives crash before checkpoint without a second debit");
        }
    }

    private static byte[] MakeOfficeWageSnapshot(bool paid, int funds, int otherDebt = 40, int kind = 3,
        int foreignFunds = 80, bool routing = true, int targetRegion = 1, int[] history = null, int prune = -1,
        bool regional = false, int foreignTotal = 6)
    {
        var w = new NetDataWriter();
        w.Put((byte)1); w.Put((byte)((routing ? 12 : 11) + (regional ? 6 : 0)));
        void Ints(string name, params int[] values)
        {
            w.Put(name); w.Put((byte)1); w.Put(values.Length);
            foreach (int value in values) w.Put(value);
        }
        Ints("houses", 110, 125);
        Ints("upgrades", 1, 1);
        Ints("treasury", 5, foreignFunds, 5, funds);
        Ints("treasuryRegions", 2);
        if (routing) Ints(OfficeWagesReceipt.TreasuryRoutingField, targetRegion, 1, 0, 1);
        Ints("wages", paid ? 0 : 50, otherDebt);
        Ints("owedSince", paid ? 0 : 12, 15);
        if (regional)
        {
            Ints("regionDay", paid ? 18 : 17);
            Ints("regionFrom", 7, paid ? 19 : 0);
            foreach (string field in new[] { "regionShares", "regionWages", "regionCouncil", "regionClerk" })
            {
                var totals = new int[60];
                totals[17] = foreignTotal;
                totals[18] = paid ? 0 : 12;
                totals[48] = paid && field == "regionClerk" ? -25 : 0;
                Ints(field, totals);
            }
        }
        int[] oldHouses = (history ?? Array.Empty<int>()).Where((_, i) => i != prune).ToArray();
        int[] Append(int[] old, int value) => paid ? old.Append(value).ToArray() : old;
        Ints("recDay", Append(oldHouses.Select(_ => 15).ToArray(), 18));
        Ints("recHouse", Append(oldHouses, 110));
        Ints("recKind", Append(oldHouses.Select(_ => 4).ToArray(), kind));
        Ints("recCoin", Append(oldHouses.Select(_ => 1).ToArray(), 1));
        Ints("recAmount", Append(oldHouses.Select(_ => 10).ToArray(), -50));
        return w.CopyData();
    }
}
