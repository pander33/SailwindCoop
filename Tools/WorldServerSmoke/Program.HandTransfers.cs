using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private const HelloExtClientFeatures HandFeatures = HelloExtClientFeatures.ExactMoneyOffers |
        HelloExtClientFeatures.HandTransfersV1;

    private static void TestHandTransferWire()
    {
        foreach (bool rescue in new[] { false, true })
        foreach (bool transfer in new[] { false, true })
        foreach (ulong? ports in new ulong?[] { null, 0, (1UL << 0) | (1UL << 32) })
        {
            var ack = new HelloExtAckMsg
            {
                Mode = 1, WorldEpoch = 192, NativeRescueV2 = rescue, HandTransfersV1 = transfer,
                PreparedMissionPortMask = ports, ServerFlags = (uint)HelloExtServerFlags.NoMissionDeadline,
            };
            var w = new NetDataWriter();
            ack.Serialize(w);
            var parsed = Protocol.ReadBody(ack.Type, new NetDataReader(w.CopyData())) as HelloExtAckMsg;
            Assert(parsed != null && parsed.NativeRescueV2 == rescue && parsed.HandTransfersV1 == transfer &&
                parsed.PreparedMissionPortMask == ports && parsed.WorldEpoch == 192 && parsed.ServerFlags == ack.ServerFlags,
                "hand transfer is an independent sorted CAP1 ID and preserves the exact mission port mask");
            if (transfer)
            {
                byte[] unknown = w.CopyData();
                unknown[unknown.Length - 2] = 9; // Unknown higher ID is a reader-compatible no-op.
                var future = Protocol.ReadBody(ack.Type, new NetDataReader(unknown)) as HelloExtAckMsg;
                Assert(future != null && !future.HandTransfersV1 && future.NativeRescueV2 == rescue &&
                    future.PreparedMissionPortMask == ports, "unknown optional CAP1 IDs cannot corrupt existing capabilities");
                if (rescue)
                {
                    unknown[unknown.Length - 2] = 1;
                    Assert(Protocol.ReadBody(ack.Type, new NetDataReader(unknown)) == null, "duplicate CAP1 rejected");
                    unknown[unknown.Length - 4] = 3;
                    unknown[unknown.Length - 2] = 2;
                    Assert(Protocol.ReadBody(ack.Type, new NetDataReader(unknown)) == null, "unordered CAP1 rejected");
                }
            }
        }
        foreach (HandTransferWire.Kind action in Enum.GetValues<HandTransferWire.Kind>())
        {
            var msg = new HandTransferWire.Control(action, 26, Guid.NewGuid(), Guid.NewGuid(), 2, 1, 25,
                HandTransferWire.Outcome.Committed, 4);
            bool server = action == HandTransferWire.Kind.Authorize || action == HandTransferWire.Kind.Result;
            var env = msg.Encode();
            Assert(HandTransferWire.TryRead(env, server, out var decoded) && decoded.Ticket == msg.Ticket &&
                decoded.Epoch == msg.Epoch && !HandTransferWire.TryRead(env, !server, out _),
                "typed extension uses separate authenticated directions");
            byte[] valid = env.Payload;
            for (int length = 0; length < valid.Length; length++)
            {
                env.Payload = valid.Take(length).ToArray();
                Assert(!HandTransferWire.TryRead(env, server, out _), "all truncated hand controls fail closed");
            }
            env.Payload = valid.Concat(new byte[] { 0 }).ToArray();
            Assert(!HandTransferWire.TryRead(env, server, out _), "no trailing body may change exact terms");
        }
        var config = ServerConfig.FromJson("{\"DurableCommandWorld\":true,\"DurableHandTransfersV1\":true}");
        Assert(config.DurableCommandWorld == true && config.DurableHandTransfersV1 == true,
            "typed hand transfer only activates by configuration");
    }

    private static void SendHandTest(WorldServerHost host, uint sid, INetMessage msg, byte channel = PeerExt.MarketChannel,
        DeliveryMethod method = DeliveryMethod.ReliableOrdered)
    {
        var w = new NetDataWriter();
        msg.Serialize(w);
        host.OnPacketReceived(sid, channel, method, msg.Type, new ArraySegment<byte>(w.CopyData()));
    }

    private static MoneyOfferMsg TestHandMoneyOffer(uint net, Guid nonce, MoneyOfferKind kind, int amount) =>
        new MoneyOfferMsg { ToNetId = net, Generation = nonce, Kind = kind, Currency = 0, Amount = amount };

    private static HandTransferWire.Control FindHandResponse(ModApiSmokeTransport wire, uint sid,
        HandTransferWire.Kind action, Guid key = default)
    {
        foreach (var packet in wire.Sent.AsEnumerable().Reverse())
            if (packet.SessionId == sid && packet.Channel == PeerExt.MarketChannel &&
                packet.Method == DeliveryMethod.ReliableOrdered && packet.Msg is BubbleControlEnvelopeMsg e &&
                HandTransferWire.TryRead(e, true, out var reply) && reply.Action == action &&
                (key == Guid.Empty || reply.Ticket == key)) return reply;
        throw new Exception("Missing typed hand-transfer response.");
    }

    private static void TestDurableHandTransfers(string tempRoot)
    {
        string legacyWorld = Path.Combine(tempRoot, "hand-layout-legacy");
        using (var baseline = new WorldServerHost(legacyWorld, new NullTransport(),
            new ServerConfig { WorldId = "hand-layout-legacy", UseRealStarterWorld = false, Port = 0 }))
            Assert(!baseline.Database.RequiresHandTransfers && !baseline.Database.IsDurableCommandWorld,
                "ordinary worlds retain original on-disk and network behavior");
        AssertLayoutRefused(() =>
        {
            using var invalid = new WorldServerHost(legacyWorld, new NullTransport(), new ServerConfig
                { WorldId = "hand-layout-legacy", DurableHandTransfersV1 = true, UseRealStarterWorld = false, Port = 0 });
        });
        var cfg = new ServerConfig { WorldId = "durable-hand-transfers", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            DurableCommandWorld = true, DurableHandTransfersV1 = true, CrewMode = ServerConfig.CrewModeSoloTeams };
        string world = Path.Combine(tempRoot, cfg.WorldId);
        var payer = IdentityCrypto.GenerateIdentity();
        var payee = IdentityCrypto.GenerateIdentity();
        var old = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        const uint from = 31, to = 32, legacy = 33;
        ulong epoch, firstOp, crashOp;
        HandTransferWire.Control first, crash;
        var shore = WorldServerHost.GoldRockHandInCenter;
        uint Join(WorldServerHost h, ModApiSmokeTransport w, uint sid, ClientIdentity identity, bool supports, bool seed = false)
        {
            if (seed)
            {
                var player = h.Database.GetOrCreatePlayer(identity.PlayerId, "Sailor " + sid, "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = shore + new Vector3(sid % 3, 0, 0);
            }
            uint net = AuthenticateModClient(h, w, sid, identity, "Sailor " + sid, null, out bool rejected,
                coreFeatures: supports ? HandFeatures : HelloExtClientFeatures.ExactMoneyOffers);
            var ack = w.Sent.Where(s => s.SessionId == sid).Select(s => s.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!rejected && net != 0 && ack.HandTransfersV1 == supports, "adapter is opt-in per admitted peer");
            SendModWireMsg(h, sid, new PlayerStateMsg { NetId = net, Frame = CoordFrame.World,
                Pos = shore + new Vector3(sid % 3, 0, 0), Rot = Quaternion.identity });
            return net;
        }
        HandTransferWire.Control ReadStatus(WorldServerHost h, ModApiSmokeTransport w, uint sid, Guid key)
        {
            SendHandTest(h, sid, new HandTransferWire.Control(HandTransferWire.Kind.Status, h.Database.WorldEpoch, key).Encode());
            return FindHandResponse(w, sid, HandTransferWire.Kind.Result, key);
        }
        using (var host = new WorldServerHost(world, tx, cfg))
        {
            epoch = host.Database.WorldEpoch;
            uint giver = Join(host, tx, from, payer, true, seed: true);
            uint receiver = Join(host, tx, to, payee, true, seed: true);
            uint oldNet = Join(host, tx, legacy, old, false, seed: true);
            long virtualNow = host.ClockMs + 2000L;
            host.Tick(virtualNow);
            var sender = host.Database.Players[payer.PlayerId];
            var dest = host.Database.Players[payee.PlayerId];
            var oldPlayer = host.Database.Players[old.PlayerId];
            sender.Currencies[0] = 100;
            dest.Currencies[0] = 10;
            oldPlayer.Currencies[0] = 500;

            ulong before = host.Database.LastOperationId;
            SendModWireMsg(host, from, new MoneyTransferMsg { ToNetId = receiver, Currency = 0, Amount = 75 });
            SendModWireMsg(host, legacy, new MoneyTransferMsg { ToNetId = receiver, Currency = 0, Amount = 75 });
            SendHandTest(host, from, TestHandMoneyOffer(oldNet, Guid.NewGuid(), MoneyOfferKind.OfferExact, 25));
            Assert(host.Database.LastOperationId == before && sender.Currencies[0] == 100 && dest.Currencies[0] == 10 &&
                oldPlayer.Currencies[0] == 500 && tx.Sent.Count(p => p.Msg is MoneyTransferMsg t && t.Returned) == 2 &&
                tx.Sent.Any(p => p.SessionId == from && p.Msg is MoneyOfferMsg m && m.Kind == MoneyOfferKind.UpgradeRequiredExact),
                "no legacy cutaround and no misleading offer to an unupgraded wallet");

            int Authorizations() => tx.Sent.Count(m => m.Msg is BubbleControlEnvelopeMsg e &&
                HandTransferWire.TryRead(e, true, out var p) && p.Action == HandTransferWire.Kind.Authorize);
            void Offer(Guid nonce, int amount, byte channel = PeerExt.MarketChannel) =>
                SendHandTest(host, from, TestHandMoneyOffer(receiver, nonce, MoneyOfferKind.OfferExact, amount), channel);
            uint receivingSession = to;
            void Answer(Guid nonce, int amount, MoneyOfferKind k) => SendHandTest(host, receivingSession, TestHandMoneyOffer(giver, nonce, k, amount));
            HandTransferWire.Control Take(Guid nonce, int amount)
            {
                Answer(nonce, amount, MoneyOfferKind.ReceivedExact);
                Answer(nonce, amount, MoneyOfferKind.TakeExact);
                var response = FindHandResponse(tx, from, HandTransferWire.Kind.Authorize);
                Assert(response.Nonce == nonce && response.Amount == amount, "only exact displayed terms can be authorized");
                return response;
            }
            Guid expired = Guid.NewGuid();
            Offer(expired, 25);
            host.Tick(virtualNow += 16_000L);
            Offer(expired, 25);
            Answer(expired, 25, MoneyOfferKind.ReceivedExact);
            Answer(expired, 25, MoneyOfferKind.TakeExact);
            Assert(Authorizations() == 0, "a repeated offer does not renew its original deadline");

            Guid nonce = Guid.NewGuid();
            Offer(nonce, 25, PeerExt.InteractiveChannel);
            Answer(nonce, 25, MoneyOfferKind.ReceivedExact);
            Answer(nonce, 25, MoneyOfferKind.TakeExact);
            Offer(nonce, 25);
            Answer(nonce, 25, MoneyOfferKind.TakeExact);
            Offer(nonce, 30); // invalid modification of the immutable nonce
            Answer(nonce, 30, MoneyOfferKind.ReceivedExact);
            Answer(nonce, 30, MoneyOfferKind.TakeExact);
            Assert(Authorizations() == 0, "wrong channel, take before display, and changed terms never mint a payment");

            var withdrawn = Take(nonce, 25);
            SendHandTest(host, from, TestHandMoneyOffer(receiver, nonce, MoneyOfferKind.WithdrawExact, 0));
            SendHandTest(host, from, withdrawn.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, withdrawn.Ticket).Status == HandTransferWire.Outcome.Refused &&
                sender.Currencies[0] == 100, "cancel before confirm leaves both balances alone");

            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            var replaced = Take(nonce, 25);
            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            SendHandTest(host, from, replaced.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, replaced.Ticket).Status == HandTransferWire.Outcome.Unknown,
                "same amount reoffered under a new generation retires the old ticket");

            var changedRoute = Take(nonce, 25);
            Guid priorCrew = dest.CrewId, migratedCrew = Guid.NewGuid();
            var changed = new CrewRecord { CrewId = migratedCrew, UseSharedTreasury = true, IsExplicitTeam = true };
            changed.MemberPlayerIds.Add(dest.PlayerId);
            host.Database.Crews.Add(migratedCrew, changed);
            dest.CrewId = migratedCrew;
            SendHandTest(host, from, changedRoute.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, changedRoute.Ticket).Status == HandTransferWire.Outcome.Refused &&
                sender.Currencies[0] == 100 && dest.Currencies[0] == 10 && changed.Treasury[0] == 0,
                "a wallet rebind after acceptance cannot redirect the credit to a different account");
            dest.CrewId = priorCrew;
            host.Database.Crews.Remove(migratedCrew);

            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            var departed = Take(nonce, 25);
            host.OnPeerDisconnected(to, "fixture recipient reconnects");
            SendHandTest(host, from, departed.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, departed.Ticket).Status == HandTransferWire.Outcome.Refused &&
                sender.Currencies[0] == 100 && dest.Currencies[0] == 10, "recipient departure revokes the live authorization");
            // A new receiver session/NetId cannot complete the cancelled transaction.
            const uint returnedTo = 34;
            receivingSession = returnedTo;
            receiver = Join(host, tx, receivingSession, payee, true);
            host.Tick(virtualNow += 1000L);
            SendHandTest(host, from, departed.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, departed.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                sender.Currencies[0] == 100 && dest.Currencies[0] == 10, "recipient reconnect does not rebind an old ticket");

            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            var paused = Take(nonce, 25);
            host.ExecuteAdminCommand("pause on");
            SendHandTest(host, from, paused.Confirm().Encode());
            Assert(host.IsPaused && FindHandResponse(tx, from, HandTransferWire.Kind.Result, paused.Ticket).Status ==
                HandTransferWire.Outcome.Refused && ReadStatus(host, tx, from, paused.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                sender.Currencies[0] == 100, "paused worlds refuse new payment but still allow read-only status");
            host.ExecuteAdminCommand("pause off");
            SendHandTest(host, from, paused.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, paused.Ticket).Status ==
                HandTransferWire.Outcome.Unknown && sender.Currencies[0] == 100, "unpause does not reopen a consumed refusal");
            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            var overBudget = Take(nonce, 25);
            int balanceBefore = sender.Currencies[0];
            int recipientBefore = dest.Currencies[0];
            SendHandTest(host, from, new WalletDeltaMsg { Seq = 1, Delta = new[] { -80, 0, 0, 0 } });
            ulong noFundsCut = host.Database.LastOperationId;
            SendHandTest(host, from, overBudget.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, overBudget.Ticket).Status == HandTransferWire.Outcome.Refused &&
                host.Database.LastOperationId == noFundsCut && sender.Currencies[0] == balanceBefore - 80 &&
                dest.Currencies[0] == recipientBefore, "spending after authorization cannot overdraw or credit the recipient");
            SendHandTest(host, from, new WalletDeltaMsg { Seq = 2, Delta = new[] { 80, 0, 0, 0 } });
            ulong replenishedCut = host.Database.LastOperationId;
            SendHandTest(host, from, overBudget.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, overBudget.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                host.Database.LastOperationId == replenishedCut && sender.Currencies[0] == balanceBefore &&
                dest.Currencies[0] == recipientBefore, "replenishment must not revive the declined authorization");

            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            var unsealed = Take(nonce, 25);
            host.Checkpoints.BeforeStagedVerificationForTest = _ => throw new IOException("injected pre-append checkpoint failure");
            before = host.Database.LastOperationId;
            SendHandTest(host, from, unsealed.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, unsealed.Ticket).Status != HandTransferWire.Outcome.Committed &&
                !host.RequiresStorageRecovery && host.Database.LastOperationId == before && sender.Currencies[0] == 100,
                "fault before verified predecessor checkpoint cannot debit or append");
            host.Checkpoints.BeforeStagedVerificationForTest = null;
            host.Tick(virtualNow += 3000L);
            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            first = Take(nonce, 25);
            Answer(nonce, 25, MoneyOfferKind.TakeExact);
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Authorize).Ticket == first.Ticket,
                "duplicate acceptance returns the single server-minted ticket");
            SendHandTest(host, receivingSession, first.Confirm().Encode());
            Assert(FindHandResponse(tx, receivingSession, HandTransferWire.Kind.Result, first.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                ReadStatus(host, tx, from, first.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                host.Database.LastOperationId == before,
                "recipient cannot confirm as payer, and pending status does not settle money");
            SendHandTest(host, from, first.Confirm().Encode(), method: DeliveryMethod.Unreliable);
            Assert(host.Database.LastOperationId == before, "unreliable confirmation is inert");
            SendHandTest(host, from, new WalletDeltaMsg { Seq = 3, Delta = new[] { -5, 0, 0, 0 } });
            SendHandTest(host, from, first.Confirm().Encode());
            var committed = FindHandResponse(tx, from, HandTransferWire.Kind.Result, first.Ticket);
            firstOp = committed.Operation;
            Assert(committed.Status == HandTransferWire.Outcome.Committed && firstOp != 0 &&
                sender.Currencies[0] == 70 && dest.Currencies[0] == 35 && host.Database.LastOperationId == firstOp,
                "only confirm debits once, ordered after the native wallet delta");
            SendHandTest(host, from, first.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, first.Ticket).Operation == firstOp &&
                ReadStatus(host, tx, from, first.Ticket).Operation == firstOp &&
                ReadStatus(host, tx, receivingSession, first.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                tx.Sent.Count(p => p.SessionId == receivingSession && p.Msg is MoneyTransferMsg m && !m.Returned) == 1,
                "duplicate confirm and private status return the same durable receipt, without recipient re-notification");

            // Advance beyond same server's rate limit and accept a second deliberate payment.
            host.Tick(virtualNow += 3000L);
            nonce = Guid.NewGuid();
            Offer(nonce, 25);
            crash = Take(nonce, 25);
            crashOp = host.Database.LastOperationId + 1;
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected termination after durable hand-transfer flush");
            SendHandTest(host, from, crash.Confirm().Encode());
            Assert(FindHandResponse(tx, from, HandTransferWire.Kind.Result, crash.Ticket).Status == HandTransferWire.Outcome.Uncertain &&
                host.RequiresStorageRecovery && sender.Currencies[0] == 70 && dest.Currencies[0] == 35,
                "a crash after flush does not claim failure or mutate the uncertain in-memory state");
            host.SimulateCrashDispose();
        }
        AssertLayoutRefused(() =>
        {
            using var incompatible = new WorldServerHost(world, new NullTransport(), new ServerConfig
                { WorldId = cfg.WorldId, DurableHandTransfersV1 = false, UseRealStarterWorld = false, Port = 0 });
        });
        var restart = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, restart, cfg))
        {
            Assert(host.Database.WorldEpoch == epoch && host.Database.LastOperationId == crashOp &&
                host.Database.Players[payer.PlayerId].Currencies[0] == 45 && host.Database.Players[payee.PlayerId].Currencies[0] == 60,
                "startup replays both wallet preimages exactly once and bootstraps the final balances");
            Join(host, restart, 41, payer, true);
            Assert(ReadStatus(host, restart, 41, first.Ticket).Operation == firstOp &&
                ReadStatus(host, restart, 41, crash.Ticket).Operation == crashOp, "both covered and recovered receipts survive reconnect");
            SendHandTest(host, 41, crash.Confirm().Encode());
            Assert(FindHandResponse(restart, 41, HandTransferWire.Kind.Result, crash.Ticket).Operation == crashOp &&
                host.Database.Players[payer.PlayerId].Currencies[0] == 45,
                "a lost positive reply cannot pay twice after reconnect and restart");
            var changed = new HandTransferWire.Control(HandTransferWire.Kind.Confirm, epoch, crash.Ticket, crash.Nonce,
                crash.Other, crash.Currency, crash.Amount + 1);
            SendHandTest(host, 41, changed.Encode());
            Assert(FindHandResponse(restart, 41, HandTransferWire.Kind.Result, crash.Ticket).Status == HandTransferWire.Outcome.Conflict &&
                host.Database.Players[payee.PlayerId].Currencies[0] == 60,
                "committed operation cannot match a different request under the same ticket");
            Assert(host.Receipts.TryGet(payer.PlayerId, crash.Ticket, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out var receipt),
                "inspect only our fixture's own status");
            receipt = receipt.Clone();
            receipt.UtcMs -= 48L * 3600L * 1000L;
            host.Receipts.Add(receipt);
            SendHandTest(host, 41, crash.Confirm().Encode());
            Assert(FindHandResponse(restart, 41, HandTransferWire.Kind.Result, crash.Ticket).Status == HandTransferWire.Outcome.Unknown &&
                host.Database.Players[payee.PlayerId].Currencies[0] == 60,
                "expired receipt cannot reexecute, even after a deliberate retry");
        }
    }

    private static void TestHandTransferWalletRoutes(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "durable-hand-routes", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            DurableCommandWorld = true, DurableHandTransfersV1 = true, CrewMode = ServerConfig.CrewModeSoloTeams };
        string world = Path.Combine(tempRoot, cfg.WorldId);
        using var tx = new LiteNetLibWorldTransport(10, 10000);
        Assert(tx.Start("127.0.0.1", 0, 4), "bind isolated hand transfer UDP transport");
        using var host = new WorldServerHost(world, tx, cfg, prelockedCheckpoints: null, standardStandaloneWorlds: true);
        Assert(host.Database.RequiresNativeConsumption && host.Database.RequiresHandTransfers && !host.RequiresScopedAuthorityV1,
            "fresh standalone persists both enabled features without requiring scoped authority");
        using var giver = new TestUdpClient { PendingCoreFeatures = HandFeatures | HelloExtClientFeatures.NativeConsumptionV1, PendingGameBuild = "1.0.4" };
        using var taker = new TestUdpClient { PendingCoreFeatures = HandFeatures | HelloExtClientFeatures.NativeConsumptionV1, PendingGameBuild = "1.0.4" };
        SpawnSelectMsg Pick(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
        JoinInteractiveClient(host, tx.BoundPort, cfg, giver, "Giver", Pick);
        JoinInteractiveClient(host, tx.BoundPort, cfg, taker, "Recipient", Pick, giver);
        PumpUntilAll(() => host.PlayingCount == 2, 5000, host, giver, taker);
        var payer = host.Database.Players[giver.Identity.PlayerId];
        var payee = host.Database.Players[taker.Identity.PlayerId];
        var dock = WorldServerHost.GoldRockHandInCenter;
        giver.Send(new PlayerStateMsg { NetId = giver.AssignedNetId, Frame = CoordFrame.World, Pos = dock, Rot = Quaternion.identity }, DeliveryMethod.Unreliable);
        taker.Send(new PlayerStateMsg { NetId = taker.AssignedNetId, Frame = CoordFrame.World, Pos = dock + new Vector3(1, 0, 0),
            Rot = Quaternion.identity }, DeliveryMethod.Unreliable);
        WorldClientSession pair(Guid id) => host.Sessions.ById.Values.Single(p => p.PlayerId == id);
        PumpUntilAll(() => host.Clusterer.CurrentBubbles.Values.Any(b => b.MemberNetIds.Count == 2) &&
            (pair(payer.PlayerId).Routing.RealPos - dock).sqrMagnitude < 4f &&
            (pair(payee.PlayerId).Routing.RealPos - dock).sqrMagnitude < 4f, 5000, host, giver, taker);
        Assert(giver.ReceivedAll.OfType<HelloExtAckMsg>().Any(m => m.Mode == 1 && m.HandTransfersV1),
            "real transport admits the new extension after exact core feature advertisement");

        var crew = host.Database.Crews[payer.CrewId];
        crew.IsExplicitTeam = true;
        crew.UseSharedTreasury = true;
        Assert(crew.MemberPlayerIds.Contains(giver.Identity.PlayerId) && payer.CrewId != payee.CrewId,
            "fixture has a valid private treasury and different recipient account");
        crew.Treasury[0] = 100;
        payer.Currencies[0] = 400;
        payee.Currencies[0] = 10;
        Guid nonce = Guid.NewGuid();
        void Send(TestUdpClient to, INetMessage msg) =>
            to.Peer.Send(Protocol.WriteShared(msg), PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered);
        Send(giver, TestHandMoneyOffer(taker.AssignedNetId, nonce, MoneyOfferKind.OfferExact, 75));
        PumpUntilAll(() => taker.ReceivedAll.OfType<MoneyOfferMsg>().Any(o => o.Generation == nonce) ||
            giver.ReceivedAll.OfType<MoneyOfferMsg>().Any(o => o.Generation == nonce),
            3000, host, giver, taker);
        var refused = giver.ReceivedAll.OfType<MoneyOfferMsg>().FirstOrDefault(o => o.Generation == nonce);
        Assert(refused == null, "hand offer should open on real UDP: " + refused?.Kind);
        Send(taker, TestHandMoneyOffer(giver.AssignedNetId, nonce, MoneyOfferKind.ReceivedExact, 75));
        Send(taker, TestHandMoneyOffer(giver.AssignedNetId, nonce, MoneyOfferKind.TakeExact, 75));
        HandTransferWire.Control grant = default;
        PumpUntilAll(() => giver.ReceivedAll.OfType<BubbleControlEnvelopeMsg>()
            .Any(e => HandTransferWire.TryRead(e, true, out grant) && grant.Action == HandTransferWire.Kind.Authorize),
            3000, host, giver, taker);
        giver.Send(new WalletDeltaMsg { Seq = 0x80000001u, Delta = new[] { -10, 0, 0, 0 } });
        Send(giver, grant.Confirm().Encode());
        PumpUntilAll(() => giver.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Any(e =>
            HandTransferWire.TryRead(e, true, out var r) && r.Action == HandTransferWire.Kind.Result &&
            r.Ticket == grant.Ticket && r.Status == HandTransferWire.Outcome.Committed), 5000, host, giver, taker);
        Assert(crew.Treasury[0] == 15 && payer.Currencies[0] == 400 && payee.Currencies[0] == 85 &&
            giver.ReceivedAll.OfType<WalletStateMsg>().Any(w => w.Shared && w.Currency[0] == 15 && w.AckSeq == 1u),
            "real UDP orders spending before payment and atomically transfers between the pinned treasury and personal account");
    }
}
