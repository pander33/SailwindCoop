using System;
using System.IO;
using System.Diagnostics;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestNativeShipyardWire()
    {
        var ack = new HelloExtAckMsg
        {
            Mode = 1, WorldEpoch = 5, NativeRescueV2 = true, PreparedMissionHistory = true, AtomicNativeShipyardV1 = true
        };
        var w = new NetDataWriter();
        ack.Serialize(w);
        var decoded = Protocol.ReadBody(ack.Type, new NetDataReader(w.CopyData())) as HelloExtAckMsg;
        Assert(decoded?.AtomicNativeShipyardV1 == true && decoded.NativeRescueV2 && decoded.PreparedMissionHistory &&
            decoded.WorldEpoch == 5 && !decoded.NativeShipyardLeaseContinuity, "legacy opt-in capability preserves sorted neighboring CAP1 IDs");
        ack.NativeShipyardLeaseContinuity = true;
        w.Reset();
        ack.Serialize(w);
        var extended = w.CopyData();
        decoded = Protocol.ReadBody(ack.Type, new NetDataReader(extended)) as HelloExtAckMsg;
        Assert(decoded?.AtomicNativeShipyardV1 == true && decoded.NativeShipyardLeaseContinuity &&
            extended[^4] == 7 && extended[^3] == 0 && extended[^2] == 21 && extended[^1] == 0,
            "scoped opt-in replaces old CAP1 ID 8 with 21 rather than silently admitting legacy clients");
        Assert(ShipyardOrderWire.ProjectionMode(GenerationOrder.Future, false) == ShipyardProjectionMode.AppearanceAndRepair &&
            ShipyardOrderWire.ProjectionMode(GenerationOrder.Current, false) == ShipyardProjectionMode.AppearanceOnly &&
            ShipyardOrderWire.ProjectionMode(GenerationOrder.Future, true) == ShipyardProjectionMode.Wait &&
            ShipyardOrderWire.ProjectionMode(GenerationOrder.Past, true) == ShipyardProjectionMode.Ignore,
            "a same-generation manifest or a handover cannot be overwritten by delayed repair effects");
        Assert(ShipyardOrderWire.ClosedPreviewCutMode(GenerationOrder.Future, false, true, true) ==
                ShipyardProjectionMode.AppearanceAndRepair &&
            ShipyardOrderWire.ClosedPreviewCutMode(GenerationOrder.Future, true, true, true) == ShipyardProjectionMode.Wait &&
            ShipyardOrderWire.ClosedPreviewCutMode(GenerationOrder.Future, false, false, true) == ShipyardProjectionMode.Wait &&
            ShipyardOrderWire.ClosedPreviewCutMode(GenerationOrder.Future, false, true, false) == ShipyardProjectionMode.Wait &&
            ShipyardOrderWire.ClosedPreviewCutMode(GenerationOrder.Current, false, true, true) == ShipyardProjectionMode.AppearanceOnly &&
            ShipyardOrderWire.ClosedPreviewCutMode(GenerationOrder.Past, false, true, true) == ShipyardProjectionMode.Ignore,
            "only a closed, exact body settle permits an early paid cut; real holds and stale repair remain fenced");
        Assert(ShipyardOrderWire.MatchesLeaseCapability(false, true, false) &&
            ShipyardOrderWire.MatchesLeaseCapability(true, false, false) &&
            ShipyardOrderWire.MatchesLeaseCapability(true, true, true) &&
            !ShipyardOrderWire.MatchesLeaseCapability(true, true, false) &&
            !ShipyardOrderWire.MatchesLeaseCapability(false, true, true) &&
            !ShipyardOrderWire.MatchesLeaseCapability(true, false, true),
            "old scoped shipyard is refused without continuity; default and non-scoped checkout are unchanged");
        VesselHandoverFreezeMsg Freeze(uint transfer, uint epoch) => new VesselHandoverFreezeMsg
        { HandoverId = transfer, NewBubbleId = 19, NewEpoch = epoch, NewLeaderNetId = 7, BoatIndices = new[] { (ushort)14 } };
        var retained = new ShipyardOrderWire.OutgoingFinalScope(Freeze(111, 21), 14, 8, 10f);
        Assert(retained.Matches(Freeze(111, 21), 14, 8, 13f) &&
            !retained.Matches(Freeze(112, 21), 14, 8, 13f) && !retained.Matches(Freeze(111, 22), 14, 8, 13f) &&
            !retained.Matches(Freeze(111, 21), 15, 8, 13f) && !retained.Matches(Freeze(111, 21), 14, 9, 13f) &&
            !retained.Matches(Freeze(111, 21), 14, 8, 24f),
            "an exact continuing-source retry can retain the paid cut after reassignment, without a new route or lifetime");
        var damage = new BoatDamageDto { HullDamage = 30f, WaterLevel = 12f, Oakum = .75f };
        Assert(ShipyardOrderWire.TryProjectOutgoingPaidFinal(9, 10, true, damage, out uint paidGeneration) &&
            paidGeneration == 10 && damage.HullDamage == 0f && damage.WaterLevel == 0f && damage.Oakum == .75f,
            "a paid repair updates only the outgoing exact successor and repair scalars");
        damage.HullDamage = 3f;
        damage.WaterLevel = 5f;
        Assert(ShipyardOrderWire.TryProjectOutgoingPaidFinal(10, 10, true, damage, out paidGeneration) &&
            paidGeneration == 10 && damage.HullDamage == 3f && damage.WaterLevel == 5f &&
            !ShipyardOrderWire.TryProjectOutgoingPaidFinal(8, 10, true, damage, out _) &&
            !ShipyardOrderWire.TryProjectOutgoingPaidFinal(11, 10, true, damage, out _),
            "a retry preserves newer damage within the paid generation and never projects onto another generation");
        Assert(!new ServerConfig().AtomicNativeShipyard &&
            ServerConfig.FromJson("{\"AtomicNativeShipyard\":true}").AtomicNativeShipyard, "strict checkout remains explicit opt-in");

        var order = new ShipyardOrderWire.Order { Epoch = 5, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote,
            Boat = 20, Generation = 1, Repair = true, Colors = new[] { -1, 0, -1, -1, -1 } };
        var vessel = new VesselRecord { PrefabIndex = 20, HullDamage = 0.1f };
        Assert(NativeShipyard104.TryPrice(vessel, order, 1, out int cost) && cost == 1947,
            "Sanbuq at rate 1: even rounding fee 262, paint 375, repair 1310");
        vessel.PrefabIndex = 252;
        Assert(!NativeShipyard104.TryPrice(vessel, order, 1, out _), "unsurveyed/fake layout has no payable price");
        vessel.PrefabIndex = 20;
        order.Colors[2] = 0;
        Assert(!NativeShipyard104.TryPrice(vessel, order, 1, out _), "native empty paint slot is not sold");
        order.Colors[2] = -1;
        Assert(!NativeShipyard104.TryPrice(vessel, order, double.NaN, out _), "unusable currency state does not create a quote");

        var packed = ShipyardOrderWire.Pack(order);
        byte[] valid = packed.Payload;
        Assert(ShipyardOrderWire.TryOrder(packed, out var clone) && clone.Id == order.Id &&
            clone.Generation == order.Generation && ShipyardOrderWire.SameColors(order.Colors, clone.Colors), "exact native order wire");
        for (int len = 0; len < valid.Length; ++len)
        {
            packed.Payload = valid.Take(len).ToArray();
            Assert(!ShipyardOrderWire.TryOrder(packed, out _), "truncated order cannot pay");
        }
        packed.Payload = valid.Concat(new byte[] { 0 }).ToArray();
        Assert(!ShipyardOrderWire.TryOrder(packed, out _), "no trailing price or replacement layouts");
    }

    private static void TestNativeShipyardIngress(string root, bool shared = false)
    {
        string world = Path.Combine(root, shared ? "native-shipyard-shared" : "native-shipyard-ingress");
        var cfg = new ServerConfig { WorldId = "native-shipyard-ingress", UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams,
            AtomicNativeShipyard = true };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        host.Tick(50);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "native port known");
        var atPier = new Vector3(port.X, 0, port.Z);
        var vessel = host.Database.AddStarterVessel(20, atPier);
        vessel.PrefabIndex = 20;
        var idA = IdentityCrypto.GenerateIdentity();
        var idB = IdentityCrypto.GenerateIdentity();
        var a = host.Database.GetOrCreatePlayer(idA.PlayerId, "A", "");
        var b = host.Database.GetOrCreatePlayer(idB.PlayerId, "B", "");
        var crew = host.Database.Crews[a.CrewId];
        b.CrewId = a.CrewId;
        if (!crew.MemberPlayerIds.Contains(b.PlayerId)) crew.MemberPlayerIds.Add(b.PlayerId);
        a.Currencies[0] = 600;
        b.Currencies[0] = 4000;
        crew.UseSharedTreasury = shared;
        if (shared) crew.Treasury[0] = 700;
        int[] activeWallet = shared ? crew.Treasury : a.Currencies;
        int quotedBalance = activeWallet[0];
        vessel.OwnerCrewId = a.CrewId;
        vessel.OriginalOwnerPlayerId = a.PlayerId;
        vessel.PrivateControls = false;
        if (!crew.OwnedVesselIds.Contains(vessel.VesselId)) crew.OwnedVesselIds.Add(vessel.VesselId);
        ScopedHello(host, cfg, wire, 69, IdentityCrypto.GenerateIdentity(), HelloExtClientFeatures.None, requiresScope: false, "1.0.4");
        Assert(!host.Sessions.TryGetBySessionId(69, out _), "opt-in world refuses a native debit-capable legacy client before bootstrap");

        WorldClientSession Join(uint sid, ClientIdentity identity, PlayerRecord record)
        {
            record.HasCompletedInitialSpawn = true;
            record.SupportKind = SupportAnchorKind.Shore;
            record.SupportPos = atPier;
            ScopedHello(host, cfg, wire, sid, identity, HelloExtClientFeatures.AtomicNativeShipyardV1, requiresScope: false, "1.0.4");
            Assert(host.Sessions.TryGetBySessionId(sid, out var s) &&
                wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg h && h.Mode == 1 && h.AtomicNativeShipyardV1),
                "real signed Hello negotiates the 1.0.4 path");
            // Unity has no role in the test. Mark the completed bootstrap and submit all order
            // messages through the actual wire dispatcher, never through an economy shortcut.
            s.Stage = PeerJoinStage.Playing;
            s.Routing.RealPos = atPier;
            return s;
        }

        var first = Join(70, idA, a);
        var second = Join(71, idB, b);
        host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
        Assert(first.Routing.BubbleId != 0 && first.Routing.BubbleId == second.Routing.BubbleId &&
            vessel.AssignedBubbleId == first.Routing.BubbleId, "both clients share scope with the same hull");
        uint gen = vessel.Generation;
        ShipyardOrderWire.Order OrderFor(int color) => new ShipyardOrderWire.Order
        {
            Epoch = host.Database.WorldEpoch, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote, Boat = vessel.BoatIndex,
            Generation = gen, Colors = new[] { -1, color, -1, -1, -1 },
        };
        ShipyardOrderWire.Reply Last(uint sid, Guid id) => wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg)
            .OfType<WorldAdminEnvelopeMsg>().Select(m => ShipyardOrderWire.TryReply(m, out var reply) ? reply : null)
            .Last(x => x != null && x.Id == id);
        void Send(uint sid, ShipyardOrderWire.Order order) => ScopedSend(host, sid, ShipyardOrderWire.Pack(order), PeerExt.MarketChannel);
        var qa = OrderFor(0);
        var qb = OrderFor(1);
        Send(70, qa); Send(71, qb);
        var allowed = Last(70, qa.Id); var competing = Last(71, qb.Id);
        Assert(allowed.Result == ShipyardOrderResult.Quote && competing.Result == ShipyardOrderResult.Quote &&
            allowed.Cost == 637 && competing.Cost == 637, "both immutable prices use the actual native hull, not the client");
        Assert(activeWallet[0] == quotedBalance && b.Currencies[0] == 4000, "previews never charge");
        qa.Step = qb.Step = ShipyardOrderStep.Confirm;
        qa.Ticket = allowed.Ticket; qb.Ticket = competing.Ticket;
        int snapshots = wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg);
        first.NativeRescue = new NativeRescuePeer { HoldingWallet = true };
        Send(70, qa);
        Assert(Last(70, qa.Id).Result == ShipyardOrderResult.Refused && activeWallet[0] == quotedBalance && vessel.Generation == gen &&
            wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg) == snapshots,
            "a reserved quote neither debits nor emits a wallet snapshot during recovery");
        first.NativeRescue = null;
        Assert(PeerExt.ChannelFor(MsgType.WalletDelta) == PeerExt.MarketChannel, "wallet flushing and shipyard confirmation share the same ordered lane");
        if (shared)
        {
            ulong op = host.Database.LastOperationId;
            int sent = wire.Sent.Count(p => p.Msg is WalletStateMsg);
            void AssertQuoteHeld(string cause)
            {
                Send(70, qa);
                Assert(Last(70, qa.Id).Result == ShipyardOrderResult.Refused &&
                    activeWallet[0] == quotedBalance && vessel.Generation == gen &&
                    host.Database.LastOperationId == op && wire.Sent.Count(p => p.Msg is WalletStateMsg) == sent,
                    cause + " must not debit, mutate the hull, append a WAL operation or emit a wallet snapshot");
            }

            // This quote is fully funded, so insufficient balance cannot mask a missing guard.
            second.NativeRescue = new NativeRescuePeer { HoldingWallet = true };
            AssertQuoteHeld("Another crew member's wallet hold");
            second.NativeRescue = new NativeRescuePeer { WaitingForShore = true };
            AssertQuoteHeld("Another crew member's shore recovery");
            second.NativeRescue = null;

            Assert(host.ExecuteAdminCommand("drain on").Contains("Draining") && host.IsDraining,
                "operator drain keeps existing sessions but pauses new checkout");
            AssertQuoteHeld("Server drain");
            Assert(host.ExecuteAdminCommand("drain off").Contains("cancelled") && !host.IsDraining,
                "operator can resume checkout on the same connection");
        }
        else
            ScopedSend(host, 70, new WalletDeltaMsg { Seq = 1, Delta = new[] { 100, 0, 0, 0 } });
        Send(70, qa); Send(71, qb);
        var applied = Last(70, qa.Id);
        Assert(applied.Result == ShipyardOrderResult.Committed && vessel.Generation == gen + 1 &&
            activeWallet[0] == 63 && b.Currencies[0] == 4000 && vessel.HullColors[1] == 0,
            (shared ? "same funded shared quote settles once after the guards clear" : "only the accepted generation incurs one debit; the preceding market-lane wallet delta was visible"));
        Assert(Last(71, qb.Id).Result == ShipyardOrderResult.Refused &&
            wire.Sent.Any(p => p.SessionId == 71 && p.Msg is WorldAdminEnvelopeMsg m &&
                ShipyardOrderWire.TryReply(m, out var pr) && pr.Result == ShipyardOrderResult.Projection && pr.Op == applied.Op),
            "stale order loses without a debit and observer receives the winning projection");

        snapshots = wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg);
        first.NativeRescue = new NativeRescuePeer { WaitingForShore = true };
        Send(70, qa);
        Assert(Last(70, qa.Id).Result == ShipyardOrderResult.Refused && activeWallet[0] == 63 &&
            wire.Sent.Count(p => p.SessionId == 70 && p.Msg is WalletStateMsg) == snapshots,
            "a persisted receipt retry does not overwrite the recovery-owned wallet or reapply the payment");
        first.NativeRescue = null;
        Send(70, qa);
        Assert(Last(70, qa.Id).Op == applied.Op && activeWallet[0] == 63 &&
            vessel.Generation == gen + 1, "duplicate confirmation reads its receipt without applying twice");
        var leader = first.Routing.IsBubbleLeader ? first : second;
        ScopedSend(host, leader.SessionId, new RefitStateMsg
        {
            BoatIndex = vessel.BoatIndex, Generation = gen + 2, Outcome = RefitOutcome.Applied, CustomColors = qb.Colors,
        });
        Assert(vessel.Generation == gen + 1 && vessel.HullColors[1] == 0,
            "legacy leader refit cannot bypass authoritatively paid checkout in strict mode");
    }

    private static void TestNativeShipyardLiveMarketRate(string root)
    {
        string world = Path.Combine(root, "native-shipyard-live-fx-" + Guid.NewGuid().ToString("N"));
        var cfg = new ServerConfig { WorldId = "native-shipyard-live-fx", UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, AtomicNativeShipyard = true };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        host.Tick(50);
        Assert(WorldPortCatalog.TryGetPort(0, out var port) && port.Region == 0, "Al'Ankh native port known");
        var atPier = new Vector3(port.X, 0, port.Z);
        var vessel = host.Database.AddStarterVessel(20, atPier);
        vessel.PrefabIndex = 20;
        var id = IdentityCrypto.GenerateIdentity();
        var actor = host.Database.GetOrCreatePlayer(id.PlayerId, "Painter", "");
        var crew = host.Database.Crews[actor.CrewId];
        actor.Currencies[0] = 2000;
        actor.HasCompletedInitialSpawn = true;
        actor.SupportKind = SupportAnchorKind.Shore;
        actor.SupportPos = atPier;
        vessel.OwnerCrewId = actor.CrewId;
        vessel.OriginalOwnerPlayerId = actor.PlayerId;
        vessel.PrivateControls = false;
        if (!crew.OwnedVesselIds.Contains(vessel.VesselId)) crew.OwnedVesselIds.Add(vessel.VesselId);

        ScopedHello(host, cfg, wire, 72, id, HelloExtClientFeatures.AtomicNativeShipyardV1, requiresScope: false, "1.0.4");
        Assert(host.Sessions.TryGetBySessionId(72, out var session), "client session ready");
        session.Stage = PeerJoinStage.Playing;
        session.Routing.RealPos = atPier;
        host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
        Assert(session.Routing.BubbleId != 0 && vessel.AssignedBubbleId == session.Routing.BubbleId, "client shares scope with vessel");

        ShipyardOrderWire.Order MakeQuote() => new ShipyardOrderWire.Order
        {
            Epoch = host.Database.WorldEpoch, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote,
            Boat = vessel.BoatIndex, Generation = vessel.Generation, Colors = new[] { -1, 0, -1, -1, -1 },
        };
        ShipyardOrderWire.Reply Last(Guid reqId) => wire.Sent.Where(p => p.SessionId == 72).Select(p => p.Msg)
            .OfType<WorldAdminEnvelopeMsg>().Select(m => ShipyardOrderWire.TryReply(m, out var reply) ? reply : null)
            .Last(x => x != null && x.Id == reqId);
        void Send(ShipyardOrderWire.Order order) => ScopedSend(host, 72, ShipyardOrderWire.Pack(order), PeerExt.MarketChannel);

        // Before ModCompat receives a live vanilla market snapshot, fallback uses Database.CurrencyRates (1.0 -> 637).
        var fallbackOrder = MakeQuote();
        Send(fallbackOrder);
        var fallbackReply = Last(fallbackOrder.Id);
        Assert(fallbackReply.Result == ShipyardOrderResult.Quote && fallbackReply.Cost == 637,
            "without live vanilla market snapshot, shipyard quote falls back to Database.CurrencyRates");

        // Publish live vanilla market FX rates (0.25 for Al'Ankh instead of stub 1.0).
        var marketSender = new ModCompatSenderContext
        { SessionId = 72, NetId = session.NetId, IsPlaying = true, IsBubbleLeader = true };
        host.ModCompat.SetPrimaryEconomyLeader(session.NetId);
        var baseline = new EconomyStateMsg
        {
            VanillaStock = true, HasFx = true, FxDay = 12,
            Rates = new[] { 0.25d, 1.5d, 0.5d, 0.005d },
            Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 10f } } },
        };
        var marketWriter = new NetDataWriter();
        baseline.Serialize(marketWriter);
        Assert(host.ModCompat.HandleModMessage(baseline.Type, marketWriter.CopyData(), marketSender, wire, new[] { marketSender }),
            "live vanilla market snapshot accepted");

        var liveOrder = MakeQuote();
        Assert(NativeShipyard104.TryPrice(vessel, liveOrder, 0.25f, out int expectedLiveCost) && expectedLiveCost == 160,
            "Sanbuq fee + slot 1 paint at 0.25 FX rate = 160");
        Send(liveOrder);
        var liveReply = Last(liveOrder.Id);
        Assert(liveReply.Result == ShipyardOrderResult.Quote && liveReply.Cost == expectedLiveCost,
            "live vanilla market FX rate overrides Database.CurrencyRates stub in shipyard quotes");

        liveOrder.Step = ShipyardOrderStep.Confirm;
        liveOrder.Ticket = liveReply.Ticket;
        Send(liveOrder);
        var committed = Last(liveOrder.Id);
        Assert(committed.Result == ShipyardOrderResult.Committed && committed.Cost == expectedLiveCost &&
            actor.Currencies[0] == 2000 - expectedLiveCost && vessel.HullColors[1] == 0,
            "confirmed shipyard order charges the live FX quote once and applies hull paint");

        // When ModCompat has market state or an incompatible market mode, fail closed instead of falling back to stubs.
        host.ModCompat.CargoPriceGridActive = true;
        var blockedOrder = new ShipyardOrderWire.Order
        {
            Epoch = host.Database.WorldEpoch, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote,
            Boat = vessel.BoatIndex, Generation = vessel.Generation, Colors = new[] { -1, 1, -1, -1, -1 },
        };
        Send(blockedOrder);
        Assert(Last(blockedOrder.Id).Result == ShipyardOrderResult.Refused,
            "incompatible market state fails closed instead of falling back to Database.CurrencyRates stubs");
        host.ModCompat.CargoPriceGridActive = false;
    }

    private static void TestShipyardRealAndImportedFx(string root)
    {
        Assert(WorldPortCatalog.TryGetPort(9, out var port) && port.Region == 1, "Dragon Cliffs uses the second rate");
        var pier = new Vector3(port.X, 0, port.Z);
        var id = IdentityCrypto.GenerateIdentity();
        var wire = new CapturingTransport();
        const uint sid = 73;
        WorldClientSession Join(WorldServerHost host)
        {
            host.Tick(50);
            wire.Sent.Clear();
            ScopedHello(host, host.Config, wire, sid, id, HelloExtClientFeatures.AtomicNativeShipyardV1, false, "1.0.4");
            Assert(host.Sessions.TryGetBySessionId(sid, out var session), "shipyard client admitted");
            session.Stage = PeerJoinStage.Playing;
            session.Routing.RealPos = pier;
            host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
            return session;
        }

        ShipyardOrderWire.Reply Send(WorldServerHost host, ShipyardOrderWire.Order order)
        {
            wire.Sent.Clear();
            ScopedSend(host, sid, ShipyardOrderWire.Pack(order), PeerExt.MarketChannel);
            return wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Select(m => ShipyardOrderWire.TryReply(m, out var reply) ? reply : null).Single(r => r?.Id == order.Id);
        }

        foreach (bool imported in new[] { false, true })
        {
            string name = imported ? "shipyard-import" : "shipyard-real";
            string world = Path.Combine(root, name + "-" + Guid.NewGuid().ToString("N"));
            var cfg = new ServerConfig { WorldId = name, UseRealStarterWorld = true,
                CrewMode = ServerConfig.CrewModeSoloTeams, AtomicNativeShipyard = true };
            ShipyardOrderWire.Order pending;
            ulong operation;
            using (var host = new WorldServerHost(world, wire, cfg))
            {
                var db = host.Database;
                var actor = db.GetOrCreatePlayer(id.PlayerId, "Painter", "");
                actor.HasCompletedInitialSpawn = true;
                actor.SupportKind = SupportAnchorKind.Shore;
                actor.SupportPos = pier;
                actor.Currencies[1] = 2000;
                var vessel = db.AddStarterVessel(20, pier);
                vessel.OwnerCrewId = actor.CrewId;
                vessel.OriginalOwnerPlayerId = actor.PlayerId;
                db.Crews[actor.CrewId].OwnedVesselIds.Add(vessel.VesselId);
                var session = Join(host);
                var market = host.ModCompat;
                var sender = new ModCompatSenderContext { SessionId = sid, NetId = session.NetId,
                    IsPlaying = true, IsBubbleLeader = true };
                void Publish(ulong revision, bool fx)
                {
                    market.SetPrimaryEconomyLeader(sender.NetId);
                    var state = new EconomyStateMsg { VanillaStock = true, MarketRevision = revision,
                        Ports = new[] { new MarketPort { Port = 9, Supply = new[] { 10f } } },
                        HasFx = fx, FxDay = 1, Rates = fx ? new[] { 1d, .5d, 1d, 1d } : Array.Empty<double>() };
                    Assert(market.HandleModMessage(state, sender, wire, new[] { sender }), "vanilla market update accepted");
                }

                (ShipyardOrderWire.Order, Guid) Quote(string scenario, int? cost = null, int color = 0)
                {
                    var order = new ShipyardOrderWire.Order { Epoch = db.WorldEpoch, Id = Guid.NewGuid(),
                        Step = ShipyardOrderStep.Quote, Boat = vessel.BoatIndex, Generation = vessel.Generation,
                        Colors = new[] { -1, color, -1, -1, -1 } };
                    int balance = actor.Currencies[1];
                    ulong before = db.LastOperationId;
                    var reply = Send(host, order);
                    Assert(cost.HasValue
                        ? reply.Result == ShipyardOrderResult.Quote && reply.Currency == 1 && reply.Cost == cost
                        : reply.Result == ShipyardOrderResult.Refused && reply.Ticket == Guid.Empty,
                        scenario + " returned " + reply.Result + " at " + reply.Cost);
                    Assert(actor.Currencies[1] == balance && db.LastOperationId == before && vessel.Generation == order.Generation,
                        scenario + " must not debit, write WAL or mutate the hull");
                    return (order, reply.Ticket);
                }

                if (!imported)
                {
                    Quote("real starter awaiting live FX");
                    Publish(0, true);
                    Quote("new request after live FX arrives", 318);
                    continue;
                }

                cfg.UseRealStarterWorld = false;
                Quote("synthetic world without market or marker", 160);
                db.Sidecars[VanillaExportState.FxImportKey] = Array.Empty<byte>();
                Quote("corrupt import marker");
                var rates = new[] { 2f, 1f, .5f, .25f };
                VanillaExportState.CaptureCurrencyRates(db, rates);
                cfg.UseRealStarterWorld = true;
                Quote("import without supply", 637);
                cfg.UseRealStarterWorld = false;
                foreach (double invalid in new[] { 0.0001, double.NaN, double.PositiveInfinity, double.MaxValue })
                {
                    db.CurrencyRates.Rates[3] = invalid;
                    Quote("invalid unselected import rate");
                }
                db.CurrencyRates.Rates = new[] { 2d, 1d };
                Quote("short imported vector");
                VanillaExportState.CaptureCurrencyRates(db, rates);
                market.CargoPriceGridActive = true;
                Quote("price grid");
                market.CargoPriceGridActive = false;
                cfg.RequiredModGuids.Add(CargoPriceGridProvider.EconomyOverhaulGuid);
                Quote("Economy Overhaul");
                cfg.RequiredModGuids.Clear();
                db.Sidecars[ServerModCompatCoordinator.SidecarMarket] = new byte[] { 1 };
                market.BindDatabase(db, cfg);
                Quote("unreadable market");

                var supply = new float[10][];
                supply[9] = new[] { 10f };
                ServerModCompatCoordinator.SeedVanillaMarket(db, supply);
                market.BindDatabase(db, cfg);
                db.Sidecars.Remove(VanillaExportState.FxImportKey);
                Quote("seeded supply without imported FX");
                VanillaExportState.CaptureCurrencyRates(db, rates);
                Assert(!market.TryGetNativeShelfRate(1, out _), "imported FX cannot price ordinary shelves");
                // Isolate incompatible flags that normal vanilla publishers cannot send.
                void BlockedWith(string name, object value)
                {
                    var field = typeof(ServerModCompatCoordinator).GetField(name,
                        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    object saved = field.GetValue(market);
                    field.SetValue(market, value);
                    try { Quote(name); }
                    finally { field.SetValue(market, saved); }
                }
                BlockedWith("_marketHasDemand", true);
                BlockedWith("_marketVanillaStock", false);
                BlockedWith("_marketHasFx", true);
                BlockedWith("_marketContinuation", new EoMarketContinuation());
                BlockedWith("_eoFleet", new byte[] { 1 });
                cfg.UseRealStarterWorld = true;
                Guid ticket;
                (pending, ticket) = Quote("seeded supply at revision zero", 637);
                Publish(0, false);
                Quote("revision one without live FX");
                Publish(1, true);
                BlockedWith("_marketRates", new[] { 1d, .5d, 1d, 0d });

                var repeated = Send(host, pending);
                Assert(repeated.Result == ShipyardOrderResult.Quote && repeated.Ticket == ticket && repeated.Cost == 637,
                    "the same preview retains its imported terms after live FX changes");
                pending.Ticket = ticket;
                pending.Step = ShipyardOrderStep.Confirm;
                var paid = Send(host, pending);
                Assert(paid.Result == ShipyardOrderResult.Committed && paid.Cost == 637 && actor.Currencies[1] == 1363,
                    "confirm settles the original imported price once");
                operation = paid.Op;
                Quote("live FX overrides imported FX on the next preview", 318, color: 1);
            }

            using var reopened = new WorldServerHost(world, wire, cfg);
            Join(reopened);
            ulong last = reopened.Database.LastOperationId;
            var retry = Send(reopened, pending);
            Assert(retry.Result == ShipyardOrderResult.Committed && retry.Cost == 637 && retry.Op == operation &&
                reopened.Database.Players[id.PlayerId].Currencies[1] == 1363 && reopened.Database.LastOperationId == last,
                "duplicate confirm after reopen returns the same receipt without another debit");
        }
    }

    private static void TestNativeShipyardScopedLease(string root)
    {
        string world = Path.Combine(root, "native-shipyard-scoped");
        var cfg = new ServerConfig { WorldId = "native-shipyard-scoped", UseRealStarterWorld = false, CrewMode = ServerConfig.CrewModeSoloTeams,
            RequireScopedAuthorityV1 = true, AtomicNativeShipyard = true };
        var wire = new CapturingTransport();
        using var host = new WorldServerHost(world, wire, cfg);
        host.Tick(50);
        Assert(WorldPortCatalog.TryGetPort(0, out var port), "native shipyard port");
        var pier = new Vector3(port.X, 0, port.Z);
        var vessel = host.Database.AddStarterVessel(20, pier);
        vessel.PrefabIndex = 20;
        vessel.RopeLengths = new[] { .2f, .6f };
        vessel.HullDamage = .04f;
        vessel.WaterLevel = .12f;
        vessel.Oakum = .5f;

        WorldClientSession Join(uint sid, Action<PlayerRecord> prepare)
        {
            var key = ScopedBegin(host, cfg, wire, sid, pier, prepare: prepare);
            ScopedSceneReady(host, key);
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
            Assert(host.Sessions.TryGetBySessionId(sid, out var peer) && peer.Stage == PeerJoinStage.Playing &&
                wire.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<HelloExtAckMsg>()
                    .Where(x => x.Mode <= 1).All(x => x.NativeShipyardLeaseContinuity), "both signed phases negotiate scoped shipyard");
            return peer;
        }

        CrewRecord crew = null;
        var a = Join(76, profile =>
        {
            crew = host.Database.Crews[profile.CrewId];
            vessel.OwnerCrewId = crew.CrewId;
            vessel.OriginalOwnerPlayerId = profile.PlayerId;
            vessel.PrivateControls = false;
            crew.OwnedVesselIds.Add(vessel.VesselId);
            profile.Currencies[0] = 4000;
        });
        var b = Join(77, profile =>
        {
            profile.CrewId = crew.CrewId;
            crew.MemberPlayerIds.Add(profile.PlayerId);
            profile.Currencies[0] = 4000;
        });
        host.StepClustering(host.CurrentLogicMsExternal(), forceRun: true);
        Assert(a.Routing.BubbleId != 0 && a.Routing.BubbleId == b.Routing.BubbleId, "real signed peers share the shop's scope");
        var holder = a.Routing.IsBubbleLeader ? a : b;
        var buyer = ReferenceEquals(holder, a) ? b : a;
        var wallet = host.Database.Players[buyer.PlayerId].Currencies;
        var holderWallet = host.Database.Players[holder.PlayerId].Currencies;
        uint gen = vessel.Generation;

        ShipyardOrderWire.Order Order(int paint, bool repair = false) => new ShipyardOrderWire.Order
        {
            Epoch = host.Database.WorldEpoch, Id = Guid.NewGuid(), Step = ShipyardOrderStep.Quote,
            Boat = vessel.BoatIndex, Generation = vessel.Generation, Repair = repair,
            Colors = new[] { -1, paint, -1, -1, -1 },
        };
        void Send(WorldClientSession session, ShipyardOrderWire.Order order) =>
            ScopedSend(host, session.SessionId, ShipyardOrderWire.Pack(order), PeerExt.MarketChannel);
        ShipyardOrderWire.Reply Last(WorldClientSession session, Guid id) =>
            wire.Sent.Where(x => x.SessionId == session.SessionId && x.Channel == PeerExt.MarketChannel &&
                    x.Method == DeliveryMethod.ReliableOrdered).Select(x => x.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Select(x => ShipyardOrderWire.TryReply(x, out var result) ? result : null).Last(x => x?.Id == id);

        var order = Order(2, repair: true);
        ulong unpaid = host.Database.LastOperationId;
        Send(buyer, order);
        Assert(!host.CanPublishScopedVessel(holder, vessel.BoatIndex) &&
            Last(buyer, order.Id).Result == ShipyardOrderResult.Refused && wallet[0] == 4000 &&
            host.Database.LastOperationId == unpaid, "without a vessel grant the signed scope still cannot accept payment");

        host.Tick(100);
        var offered = ScopedSent(wire, holder.SessionId, ScopedAuthorityOp.LeasePrepare).LastOrDefault();
        Assert(ScopedAuthorityWire.TryLease(offered, out var lease) && lease.Vessel == vessel.VesselId,
            "prepare references the exact paid hull");
        ScopedSend(host, holder.SessionId, ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
        Assert(host.CanPublishScopedVessel(holder, vessel.BoatIndex) && !host.CanPublishScopedVessel(buyer, vessel.BoatIndex),
            "buyer and simulator really are distinct");

        BubbleCheckpointMsg Sample(ScopedLease scope, float offset, long tick) => new BubbleCheckpointMsg
        {
            BubbleId = scope.Bubble, BubbleEpoch = scope.Epoch, Tick = Math.Max(scope.SampleTick, 100000L) + tick,
            Vessels = new[] { new VesselCheckpointDto
            {
                VesselId = scope.Vessel, BoatIndex = scope.Boat, Generation = scope.Generation,
                RealPos = pier + new Vector3(offset, 0, 0), Rot = Quaternion.identity, LinearVel = new Vector3(.4f, 0, 0),
                RopeLengths = new[] { .2f, .6f },
                Damage = new BoatDamageDto { HullDamage = vessel.HullDamage, WaterLevel = vessel.WaterLevel, Oakum = .5f },
            } },
        };
        ScopedSend(host, holder.SessionId, Sample(lease, 2, 1), stamps: new[] { new ScopedPoseStamp(lease) });
        Assert(vessel.RealPos.x == pier.x + 2 && vessel.LinearVel.x == .4f, "an unsaved moving hull sample is current");

        order = Order(2, repair: true);
        Send(buyer, order);
        var quote = Last(buyer, order.Id);
        Assert(quote.Result == ShipyardOrderResult.Quote, "the native base price and repair produce a genuine quote");
        order.Step = ShipyardOrderStep.Confirm;
        order.Ticket = quote.Ticket;
        Send(buyer, order);
        var paid = Last(buyer, order.Id);
        var observer = wire.Sent.Where(x => x.SessionId == holder.SessionId && x.Channel == PeerExt.MarketChannel &&
                x.Method == DeliveryMethod.ReliableOrdered).Select(x => x.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Select(x => ShipyardOrderWire.TryReply(x, out var result) ? result : null)
            .Single(x => x?.Result == ShipyardOrderResult.Projection);
        (int Index, ShipyardOrderWire.Reply Result) HolderAuthority(ulong operation) =>
            wire.Sent.Select((packet, index) => (packet, index))
                .Where(x => x.packet.SessionId == holder.SessionId && x.packet.Channel == PeerExt.InteractiveChannel &&
                    x.packet.Method == DeliveryMethod.ReliableOrdered && x.packet.Msg is WorldAdminEnvelopeMsg)
                .Select(x => (Index: x.index, Result: ShipyardOrderWire.TryReply((WorldAdminEnvelopeMsg)x.packet.Msg, out var r) ? r : null))
                .Single(x => x.Result?.Result == ShipyardOrderResult.Projection && x.Result.Op == operation);
        Assert(paid.Result == ShipyardOrderResult.Committed && paid.Op == observer.Op && paid.Generation == gen + 1 &&
            observer.Generation == paid.Generation && observer.Repair && wallet[0] == 4000 - quote.Cost && holderWallet[0] == 4000 &&
            HolderAuthority(paid.Op).Result.Generation == paid.Generation &&
            !wire.Sent.Any(x => x.SessionId == buyer.SessionId && x.Channel == PeerExt.InteractiveChannel &&
                x.Msg is WorldAdminEnvelopeMsg m && ShipyardOrderWire.TryReply(m, out var pr) && pr.Op == paid.Op),
            "payer is debited once; only the real holder gets the extra interactive authority projection");
        Assert(vessel.Generation == gen + 1 && vessel.HullColors[1] == 2 && vessel.HullDamage == 0f && vessel.WaterLevel == 0f &&
            vessel.Oakum == .5f && vessel.RealPos.x == pier.x + 2 && vessel.LinearVel.x == .4f &&
            vessel.RopeLengths.SequenceEqual(new[] { .2f, .6f }), "paid paint and bilge/damage repair leave physical rig and pose intact");

        host.StepClustering(200, forceRun: true);
        Assert(host.CanPublishScopedVessel(holder, vessel.BoatIndex) &&
            !host.Handovers.HasActiveHandover(vessel.BoatIndex), "same scoped lease is not a cold handover after repaint");
        var successor = new ScopedLease(lease.Holder, lease.Vessel, lease.Boat, gen + 1,
            lease.Bubble, lease.Epoch, lease.Transfer, lease.SampleTick);
        ScopedSend(host, holder.SessionId, Sample(lease, 3, 2), stamps: new[] { new ScopedPoseStamp(lease) });
        Assert(vessel.RealPos.x == pier.x + 2, "stale exact previous generation is immediately fenced");
        Send(buyer, order);
        Assert(Last(buyer, order.Id).Op == paid.Op && wallet[0] == 4000 - quote.Cost,
            "an exact receipt retry does not debit or renew again");
        var self = Order(3);
        Send(holder, self);
        var selfQuote = Last(holder, self.Id);
        Assert(selfQuote.Result == ShipyardOrderResult.Quote, "holder sees the price of its own next paint");
        self.Step = ShipyardOrderStep.Confirm;
        self.Ticket = selfQuote.Ticket;
        Send(holder, self);
        Assert(Last(holder, self.Id).Result == ShipyardOrderResult.Refused &&
            vessel.Generation == gen + 1 && holderWallet[0] == 4000,
            "a stale predecessor pose cannot clear the paid generation fence or consume the next quote");

        ScopedSend(host, holder.SessionId, Sample(successor, 4, 3), stamps: new[] { new ScopedPoseStamp(successor) });
        Assert(vessel.RealPos.x == pier.x + 4, "same authenticated transfer accepts successor poses");
        Send(holder, self);
        var ownPaid = Last(holder, self.Id);
        var ownProjection = HolderAuthority(ownPaid.Op);
        var paidLease = new ScopedLease(lease.Holder, lease.Vessel, lease.Boat, gen + 2,
            lease.Bubble, lease.Epoch, lease.Transfer, lease.SampleTick);
        Assert(ownPaid.Result == ShipyardOrderResult.Committed && ownProjection.Result.Generation == gen + 2 &&
            holderWallet[0] == 4000 - selfQuote.Cost && vessel.HullColors[1] == 3,
            "initiating holder gets an independent authority packet even if its order UI no longer accepts the normal receipt");
        var lost = Order(4);
        Send(holder, lost);
        var beforeTurnover = Last(holder, lost.Id);
        Assert(beforeTurnover.Result == ShipyardOrderResult.Quote, "a second quote exists before losing the exact route");
        host.OnPeerDisconnected(buyer.SessionId, "lose a member");
        Assert(!host.Handovers.HasActiveHandover(vessel.BoatIndex) && host.CanPublishScopedVessel(holder, vessel.BoatIndex),
            "member departure keeps the live paid-generation source without freezing");
        ForceSameLeaderNewRoute(host, holder);
        Assert(host.Handovers.TryGetActive(vessel.BoatIndex, out var changing) && changing.ScopedContinuingSource.HasValue &&
            changing.ScopedContinuingSource.Value.Equals(paidLease), "a later genuine route change freezes the live paid-generation source");
        int freeze = wire.Sent.FindIndex(x => x.SessionId == holder.SessionId && x.Channel == PeerExt.InteractiveChannel &&
            x.Msg is VesselHandoverFreezeMsg f && f.HandoverId == changing.HandoverId);
        Assert(ownProjection.Index < freeze, "paid source projection is ordered ahead of Freeze on the same reliable lane");
        lost.Step = ShipyardOrderStep.Confirm;
        lost.Ticket = beforeTurnover.Ticket;
        Send(holder, lost);
        Assert(Last(holder, lost.Id).Result == ShipyardOrderResult.Refused && holderWallet[0] == 4000 - selfQuote.Cost &&
            vessel.Generation == gen + 2 && vessel.HullColors[1] == 3, "pending handover refuses old quotes before any charge");
    }

    private static void TestNativeShipyardWal(string root)
    {
        string world = Path.Combine(root, "native-shipyard-wal");
        var cfg = new ServerConfig { WorldId = "native-shipyard-wal", UseRealStarterWorld = false };
        var who = Guid.NewGuid();
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        EconomyEngine.NativeShipyardTerms terms;
        ushort boat;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var actor = host.Database.GetOrCreatePlayer(who, "Paid", "");
            var vessel = host.Database.AddStarterVessel(20, Vector3.zero);
            vessel.OwnerCrewId = actor.CrewId;
            boat = vessel.BoatIndex;
            var wallet = host.Economy.ResolveActiveWallet(actor, out var shared);
            wallet[0] = 2000;
            vessel.HullDamage = 0.1f; vessel.WaterLevel = 2f;
            vessel.RopeLengths = new[] { 0.25f, 0.75f };
            terms = new EconomyEngine.NativeShipyardTerms
            {
                Request = Guid.NewGuid(), Player = who, Crew = actor.CrewId, Treasury = shared?.CrewId ?? Guid.Empty,
                Vessel = vessel.VesselId, Boat = boat, Generation = vessel.Generation, Port = 0, Currency = 0, Cost = 1947,
                Repair = true, DamageAtQuote = 0.1f, Colors = new[] { -1, 0, -1, -1, -1 },
            };
            host.WriteEmbeddedCheckpoint();
            host.Wal.AfterFrameFlushForTest = () => throw new IOException("injected crash after durable frame");
            ExpectWalFence(() => host.Economy.CommitNativeShipyard(terms, now));
            Assert(wallet[0] == 2000 && vessel.HullColors.Length == 0 && vessel.HullDamage == 0.1f &&
                !host.Receipts.TryGet(who, terms.Request, now, out _), "an uncertain append does not expose a half result");
        }

        WalJournal.ScanReadOnly(world, 0, out var allRecords);
        var nativeFrame = allRecords.Single(x => x.ClientRequestGuid == terms.Request);
        Assert(nativeFrame.OpKind == (ushort)WalOpKind.ShipyardRefit && nativeFrame.Facts[0] == 21,
            "native shipyard uses facts tag 21, distinct from onsen and consumables in the shared dispatcher");
        VerifyLegacyShipyardReaderRefuses(world, cfg);

        using var replayed = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(replayed.Database.TryGetVesselByBoatIndex(boat, out var applied) &&
            applied.Generation == terms.Generation + 1 && applied.HullColors[1] == 0 &&
            applied.HullDamage == 0f && applied.WaterLevel == 0f && applied.RopeLengths.SequenceEqual(new[] { 0.25f, 0.75f }),
            "exact paint and hull repair replay together without changing rope indices");
        var leftover = terms.Treasury == Guid.Empty ? replayed.Database.Players[who].Currencies[0] :
            replayed.Database.Crews[terms.Treasury].Treasury[0];
        Assert(leftover == 53 && replayed.Receipts.TryGet(who, terms.Request, now, out var r) &&
            r.OpKind == (ushort)WalOpKind.ShipyardRefit && r.OperationId != 0,
            "reload contains the exact single debit and its durable receipt");
    }

    // Optional compatibility probe: a known legacy standalone executable reads the actual
    // untouched WAL-only fixture. Normal CI needs only the new reader and the tag assertion.
    private static void VerifyLegacyShipyardReaderRefuses(string world, ServerConfig cfg)
    {
        string executable = Environment.GetEnvironmentVariable("SAILWIND_LEGACY_SHIPYARD_EXE");
        if (string.IsNullOrEmpty(executable)) return;
        Assert(Path.IsPathFullyQualified(executable) && File.Exists(executable), "legacy executable path must be explicit");
        string config = Path.Combine(world, "legacy-test.config.json");
        File.WriteAllText(config, cfg.ToJson());
        string manifest = Path.Combine(world, "current.manifest");
        byte[] before = File.ReadAllBytes(manifest);
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = world, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (string argument in new[] { "--world", world, "--config", config, "--bind", "127.0.0.1", "--port", "0", "--smoke-boot", "--no-pause" })
            start.ArgumentList.Add(argument);
        using var legacy = Process.Start(start);
        var stdout = legacy.StandardOutput.ReadToEndAsync();
        var stderr = legacy.StandardError.ReadToEndAsync();
        if (!legacy.WaitForExit(20000))
        {
            legacy.Kill(entireProcessTree: true);
            throw new Exception("Legacy shipyard reader did not exit promptly.");
        }
        string report = stdout.GetAwaiter().GetResult() + stderr.GetAwaiter().GetResult();
        Assert(legacy.ExitCode == 4 && report.Contains("unsupported facts format", StringComparison.OrdinalIgnoreCase),
            "old server must fail specifically on the new facts tag, not open a world missing the transaction: " + report);
        Assert(File.ReadAllBytes(manifest).SequenceEqual(before), "rejected old binary never checkpoints over the fixture");
        Console.WriteLine("Legacy server refused shipyard tag 21 before checkpointing (exit 4).");
    }

    private static void TestNativeShipyardRopeReset(string root)
    {
        string world = Path.Combine(root, "refit-rope-generation");
        var cfg = new ServerConfig { WorldId = "refit-rope-generation", UseRealStarterWorld = false };
        var actorId = Guid.NewGuid();
        ushort boat;
        uint generation;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var actor = host.Database.GetOrCreatePlayer(actorId, "Sailor", "");
            var vessel = host.Database.AddStarterVessel(20, Vector3.zero);
            boat = vessel.BoatIndex;
            vessel.OwnerCrewId = actor.CrewId;
            vessel.RopeLengths = new[] { 0.2f, 0.6f };
            vessel.AnchorSet = true;
            vessel.AnchorLength = 12f;
            vessel.HullDamage = 0.2f;
            Assert(host.WriteEmbeddedCheckpoint() != null, "save the old rig before writing the refit WAL row");
            Assert(host.Economy.ApplyVesselRefit(actorId, new RefitStateMsg
            {
                BoatIndex = vessel.BoatIndex, Outcome = RefitOutcome.Applied,
                Sails = new[] { new NetSailConfiguration { Prefab = 3, Mast = 0, ScaleY = 1f, ScaleZ = 1f, Health = 1f } },
            }, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), "legacy structural transition still readable and applied");
            Assert(vessel.RopeLengths.Length == 0 && vessel.AnchorSet && vessel.AnchorLength == 12f &&
                vessel.HullDamage == 0.2f, "a cold manifest cannot inherit index-matched lengths from the old layout");
            generation = vessel.Generation;
            host.SimulateCrashDispose();
        }
        using var replayed = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(replayed.ReplayedWalRecords > 0 && replayed.Database.TryGetVesselByBoatIndex(boat, out var applied) &&
            applied.Generation == generation && applied.RopeLengths.Length == 0 &&
            applied.Sails.Length == 1 && applied.AnchorSet && applied.HullDamage == 0.2f,
            "legacy structural WAL replay clears only the incompatible control projection");
    }
}
