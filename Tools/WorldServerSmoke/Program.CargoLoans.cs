using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestOwnerBoundCargo(string tempRoot)
    {
        const ModFeatures flags = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.DedicatedFinancedCargo124;
        var cfg = new ServerConfig { OwnerBoundFinancedCargo = true, PinFirstClientMods = false };
        var db = WorldDatabase.CreateStarterWorld("dedicated-loans");
        var server = new ServerModCompatCoordinator(db, cfg);
        var tx = new ModApiSmokeTransport();
        var cap = new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid,
            Version = "1.2.4", FeatureFlags = (ulong)flags };
        bool Admit() => server.EvaluateCapabilities(new HelloExtMsg { Capabilities = new[] { cap } },
            cfg, out _, out _, out _, false);
        Assert(Admit(), "negotiated 1.2.4 finance adapter");
        cap.Version = "1.3.3";
        cap.FeatureFlags = (ulong)(flags | ModFeatures.EconomyCargoCondition124 | ModFeatures.EoTraderVisual124 |
            ModFeatures.EconomyOfficeActions124 | OfficeWagesReceipt.Feature | ModFeatures.EconomyTradeSales);
        Assert(Admit(), "EO 1.3.3 delegated finance, offices, cargo and NPC visuals");
        var required = new ServerConfig { PinFirstClientMods = false };
        required.RequiredModGuids.Add("DogEggz.EconomyOverhaul@1.3.3");
        bool Required() => server.EvaluateCapabilities(new HelloExtMsg { Capabilities = new[] { cap } },
            required, out _, out _, out _, false);
        Assert(ServerModCompatCoordinator.RequiresEo133Condition(required) && Required(),
            "an exact 1.3.3 requirement enables condition sync without first-client pinning");
        cap.FeatureFlags &= ~(ulong)ModFeatures.EconomyCargoCondition124;
        Assert(!Required(), "a client without the physical adapter must not enter this world");
        cap.FeatureFlags |= (ulong)ModFeatures.EconomyCargoCondition124;
        foreach (var pilot in new[] { ModFeatures.EoTraderFleet124, ModFeatures.AtomicCargoCredit124,
            ModFeatures.EconomyNativeQuotes124, ModFeatures.EoMarketContinuation124 })
        {
            cap.FeatureFlags |= (ulong)pilot;
            Assert(!Admit(), "1.3.3 cannot claim " + pilot);
            cap.FeatureFlags &= ~(ulong)pilot;
        }
        var modernConfig = new ServerConfig { PinFirstClientMods = true };
        var modern = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("eo133"), modernConfig);
        bool ModernPin() => modern.EvaluateCapabilities(new HelloExtMsg { Capabilities = new[] { cap } },
            modernConfig, out _, out _, out _);
        Assert(ModernPin() && ModernPin(), "1.3.3 peers can join the same pinned world");
        cap.Version = "1.2.4";
        Assert(ModernPin(), "a pinned world does not compare third-party mod versions");
        cap.Version = "1.3.4";
        Assert(Admit(), "a future version may claim the adapter");
        cap.FeatureFlags = (ulong)flags;
        cap.Version = "1.2.3";
        Assert(Admit(), "an older version may claim the adapter");
        cap.Version = "1.2.4";
        cap.FeatureFlags &= ~(ulong)ModFeatures.DedicatedFinancedCargo124;
        Assert(!Admit(), "legacy adapter cannot join");

        var pinned = new ServerConfig { PinFirstClientMods = true };
        var old = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("older"), pinned);
        bool Pin() => old.EvaluateCapabilities(new HelloExtMsg { Capabilities = new[] { cap } },
            pinned, out _, out _, out _);
        Assert(Pin(), "pre-adapter pin");
        cap.FeatureFlags = (ulong)flags;
        Assert(Pin(), "additive adapter can join pre-adapter pins");
        cap.FeatureFlags |= (ulong)ModFeatures.EconomyCargoCondition124;
        Assert(Pin(), "both additive adapters can join a pre-adapter pin");
        Assert(((ModFeatures)old.GetPinnedCapabilities().Single().FeatureFlags &
            (ModFeatures.DedicatedFinancedCargo124 | ModFeatures.EconomyCargoCondition124)) == ModFeatures.None,
            "optional capabilities do not rewrite the older world pin");
        cap.FeatureFlags &= ~(ulong)ModFeatures.SharedMarkets;
        Assert(!Pin(), "additive capability cannot replace shared markets");

        ModCompatSenderContext NewPeer(uint id) => new ModCompatSenderContext
        {
            SessionId = id, NetId = id, PlayerId = Guid.NewGuid(), IsPlaying = true,
            IsBubbleLeader = true, ModFeatures = flags
        };
        var a = NewPeer(1); var b = NewPeer(2);
        var peers = new[] { a, b };
        CargoLoanTerms Loan(int id) => new CargoLoanTerms { Id = id, Region = 1, Gold = true,
            Interest = 12, Principal = 48, Port = 3, Reservation = 9.5 };
        var first = Loan(101); var second = Loan(102);
        FinancedCargoMsg View(ModCompatSenderContext p) =>
            server.BuildBaselineMessages(flags, playerId: p.PlayerId).Select(i => i.Message).OfType<FinancedCargoMsg>().Single();
        FinancedCargoMsg Change(ModCompatSenderContext p, CargoLoanTerms t, bool close = false)
        {
            var v = View(p);
            v.InstanceIds = Array.Empty<int>();
            v.Owned = close ? Array.Empty<CargoLoanTerms>() : new[] { t };
            v.Closed = close ? new[] { t } : Array.Empty<CargoLoanTerms>();
            return v;
        }
        bool Submit(ModCompatSenderContext p, FinancedCargoMsg msg)
        {
            var w = new NetDataWriter();
            msg.Serialize(w);
            return server.HandleModMessage(MsgType.FinancedCargo, w.CopyData(), p, tx, peers);
        }

        server.SetPrimaryEconomyLeader(a.NetId);
        Assert(!Submit(a, new FinancedCargoMsg { Enabled = true }), "no downgrade to ID stream");
        var open = Change(a, first);
        Assert(Submit(a, open) && !Submit(a, open), "open exactly once");
        Assert(View(a).Owned.Single().Equals(first) && View(b).Owned.Length == 0 &&
            View(b).InstanceIds.SequenceEqual(new[] { 101 }), "private terms, public collateral");
        Assert(tx.Sent.Where(s => s.SessionId == b.SessionId).All(s => ((FinancedCargoMsg)s.Msg).Owned.Length == 0),
            "no foreign terms on live fanout");
        server.SetPrimaryEconomyLeader(b.NetId);
        Assert(!Submit(b, Change(b, first, true)) && !Submit(b, Change(b, first)), "new leader cannot close or claim another loan");
        Assert(!Submit(a, Change(a, first, true)), "previous leader cannot post");
        Assert(Submit(b, Change(b, second)), "new leader can open its own loan");
        var stale = Change(b, second, true);
        stale.WorldEpoch++;
        Assert(!Submit(b, stale), "wrong epoch");
        var malformed = second; malformed.Reservation = double.NaN;
        Assert(!Submit(b, Change(b, malformed, true)), "non-finite terms rejected");

        void Restart()
        {
            var next = new WorldDatabase();
            next.LoadWorldState(db.SerializeWorldState());
            db = next;
            server = new ServerModCompatCoordinator(db, cfg);
        }
        Restart();
        a.SessionId = 41; a.NetId = 11;
        server.SetPrimaryEconomyLeader(a.NetId);
        Assert(View(a).Owned.Single().Equals(first) && View(b).Owned.Single().Equals(second) &&
            View(a).Revision == 3, "same identity recovers only its own terms after reconnect");
        var changed = first; changed.Interest++;
        Assert(!Submit(a, Change(a, changed, true)), "exact terms required");
        var close = Change(a, first, true);
        Assert(Submit(a, close) && !Submit(a, close), "single close");
        Restart();
        server.SetPrimaryEconomyLeader(a.NetId);
        Assert(!Submit(a, close) && !Submit(a, open) && View(a).Revision == 4 &&
            View(a).Owned.Length == 0 && View(a).InstanceIds.SequenceEqual(new[] { 102 }),
            "durable checkpoint does not reopen or reapply a closed loan");
        Assert(server.PruneDeletedEntities(0, new uint[] { 102 }) == 1, "administrative hard delete");
        Restart();
        Assert(View(b).InstanceIds.Length == 0 && View(b).Revision == 5, "admin removal persisted");
        bool Refused(WorldDatabase world, ServerConfig config)
        {
            try { new ServerModCompatCoordinator(world, config); return false; }
            catch (InvalidDataException) { return true; }
        }
        Assert(Refused(db, new ServerConfig()), "pinned world cannot downgrade");
        Assert(Refused(new WorldDatabase(), cfg), "no implicit migration of imported saves");
        var legacy = WorldDatabase.CreateStarterWorld("old-loans");
        legacy.Sidecars[ServerModCompatCoordinator.SidecarFinancedCargo] = new byte[] { 0 };
        Assert(Refused(legacy, cfg), "no ownership guessing from legacy IDs");
        Assert(Refused(db, new ServerConfig { OwnerBoundFinancedCargo = true, AuthoritativeCargoTrade = true }),
            "no interaction with authoritative checkout");

        string world = Path.Combine(tempRoot, "eo-owner-bound");
        var config = new ServerConfig { WorldId = "eo-owner-bound", Port = 0, ShareMods = false,
            OwnerBoundFinancedCargo = true, UseRealStarterWorld = true };
        var identity = IdentityCrypto.GenerateIdentity();
        cap.FeatureFlags = (ulong)flags;
        using (var host = new WorldServerHost(world, tx, config))
        {
            server = host.ModCompat;
            a.PlayerId = identity.PlayerId;
            a.SessionId = 83;
            a.NetId = AuthenticateModClient(host, tx, a.SessionId, identity, "Lender", null,
                out bool rejected, new[] { cap });
            Assert(!rejected && tx.Sent.Any(s => s.SessionId == a.SessionId && s.Msg is FinancedCargoMsg m &&
                m.Revision == 1), "negotiated empty loan baseline");
            SendModWireMsg(host, a.SessionId, new PlayerStateMsg { NetId = a.NetId,
                Frame = CoordFrame.World, Pos = host.Database.DefaultSpawnPos, Rot = UnityEngine.Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            Assert(server.PrimaryEconomyNetId == a.NetId, "EO client elected");
            var player = host.Database.Players[identity.PlayerId];
            var wallet = host.Economy.ResolveActiveWallet(player, out _);
            int[] before = (int[])wallet.Clone();
            SendModWireMsg(host, a.SessionId, Change(a, first));
            Assert(View(a).Owned.Single().Equals(first), "open reached world handler");
            var crate = new ItemRecord { ItemId = (uint)first.Id, MissionIndex = -1, AccessMode = ItemAccessMode.Public };
            Assert(!host.Economy.CanSellCargo(player, crate), "server checkout cannot book an outright sale");
            var release = Change(a, first, true);
            SendModWireMsg(host, a.SessionId, release);
            SendModWireMsg(host, a.SessionId, release);
            Assert(View(a).Owned.Length == 0 && View(a).Revision == 3 && host.Economy.CanSellCargo(player, crate) &&
                before.SequenceEqual(wallet), "release once with no second wallet mutation");
            SendModWireMsg(host, a.SessionId, Change(a, second));
            host.WriteEmbeddedCheckpoint();
        }
        using (var host = new WorldServerHost(world, tx, config))
        {
            server = host.ModCompat;
            Assert(View(a).Owned.Single().Equals(second) && View(b).Owned.Length == 0, "restart from host checkpoint");
        }
    }
}
