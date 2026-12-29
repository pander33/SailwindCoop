using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // A native sign witness stub only. No Unity, EO save or network endpoint is exercised here.
    private sealed class RentalSigns : IRentalNativeAuthority
    {
        internal readonly HashSet<WorldClientSession> Peers = new HashSet<WorldClientSession>();
        internal byte Release = 3;
        public bool IsReady => Peers.Count > 0;
        public bool IsLive(WorldClientSession session) => session != null && Peers.Contains(session);
        public bool VerifySign(WorldClientSession s, int scene, int port, int berth, int day, byte releaseProfile, string settings,
            Guid vessel, uint generation) => Release == releaseProfile && IsLive(s) && berth == 0 && day > 0 && settings == new string('b', 64) &&
            (scene == 20 && port == 0 || scene == 70 && port == 9) && (vessel == Guid.Empty || generation > 0);
    }

    private static void TestOpenWorldRentalLiveFx(string root)
    {
        const ModFeatures features = ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul;
        var cfg = new ServerConfig { WorldId = "rental-fx", UseRealStarterWorld = false };
        cfg.RequiredModGuids.Add(ModCatalog.EconomyOverhaulGuid + "@1.3.3");
        var db = new WorldDatabase { WorldId = cfg.WorldId, GameDay = 7 };
        var compat = new ServerModCompatCoordinator(db, cfg);
        var authority = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 51, NetId = 2,
            BubbleId = 1, BubbleEpoch = 5, ModFeatures = features };
        var peers = new[] { authority };
        var transport = new ModApiSmokeTransport();
        EconomyStateMsg Fx(int day, ulong rev, double home) => new EconomyStateMsg { MarketRevision = rev,
            HasFx = true, FxDay = day, Rates = new[] { 1d, 2d, 3d, 4d }, Basis = new[] { 1d, 2d, 3d, 4d },
            Smooth = new[] { home, 1.9d, 0.5d, 0.006d }, HasDemand = true,
            Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 1f }, Bonus = 10f } } };
        var row = new RentalTariff124 { Scene = 20, Price = 75, Currency = 0, Port = 0, HomeRate = 0.22, Daily = 138,
            Deposit = 550, GoldRate = 0.006, FxDay = 1, SettingsDigest = new string('b', 64),
            EconomyDigest = ModCatalog.EconomyOverhaul133Digest, GameDigest = SailwindBuildProfile.Assembly107 };
        Assert(row.Verified(out var home), "survey input");
        var actor = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = Guid.NewGuid(), IsOnline = true,
            CurrentNetId = 12, SupportPos = home.PlayerDockPos };
        actor.Currencies[0] = 90000; actor.Reputation[0] = 3600;
        var crew = new CrewRecord { CrewId = actor.CrewId, LeaderPlayerId = actor.PlayerId };
        crew.MemberPlayerIds.Add(actor.PlayerId); db.Players.Add(actor.PlayerId, actor); db.Crews.Add(actor.CrewId, crew);
        var session = new WorldClientSession { NetId = 12, SessionId = 11, PlayerId = actor.PlayerId,
            Stage = PeerJoinStage.Playing, IdentityPubKeyHex = "real-a" };
        var signs = new RentalSigns(); signs.Peers.Add(session);
        var order = new RentalIntent(Guid.NewGuid(), 20, false);
        using var wal = new WalJournal(Path.Combine(root, "rental-current-fx"));
        wal.OpenAndScan(0, out _);
        var tx = WalTransactionService.CreateStandardReplayRouter(db, wal, new ReceiptCache(), null, null);
        var checkout = new RentalCheckout(tx, signs, new[] { row }, compat);
        compat.SetPrimaryEconomyLeader(authority.NetId);
        Assert(!checkout.TryOffer(session, order, 1000, out _), "cannot quote from yesterday's survey");
        Assert(compat.HandleModMessage(Fx(7, 0, 0.24), authority, transport, peers), "elected EO publishes live market");
        signs.Release = 2;
        Assert(!checkout.TryOffer(session, order, 1000, out _), "the physical sign witness must attest the same release as the server");
        signs.Release = 3;
        Assert(checkout.TryOffer(session, order, 1001, out var quote) && quote.Debit == 600,
            "actual current world FX must supersede the expired survey; spot price is not the smoothed rate");
        Assert(compat.HandleModMessage(Fx(7, 1, 0.240001), authority, transport, peers), "new FX observation");
        Assert(checkout.Confirm(session, order, quote.Token, quote.Debit, 1002, out _) == null &&
            wal.LastOperationId == 0 && db.Vessels.Count == 0 && actor.Currencies[0] == 90000, "stale FX even if amount rounded identically");
        Assert(checkout.TryOffer(session, order, 1003, out var fresh) && fresh.Token != quote.Token && fresh.Debit == 600,
            "fresh quote after rate change");
        db.WorldEpoch++;
        Assert(checkout.Confirm(session,order,fresh.Token,600,1004,out _) == null && wal.LastOperationId == 0,
            "a confirmation from the prior world epoch cannot charge the replacement world");
        Assert(checkout.TryOffer(session,order,1005,out fresh), "new epoch needs its own confirmation");
        db.GameDay = 8;
        Assert(checkout.Confirm(session,order,fresh.Token,600,1006,out _) == null &&
            !checkout.TryOffer(session,order,1007,out _), "no old price across midnight");
        Assert(compat.HandleModMessage(Fx(8, 2, 0.26), authority, transport, peers) &&
            checkout.TryOffer(session,order,1008,out fresh) && fresh.Debit == 650 &&
            checkout.Confirm(session,order,fresh.Token,650,1009,out _)?.OperationId == 1, "late day renewal from exact source");
    }

    private static void TestOpenWorldRental107(string root)
    {
        foreach (var eo in new[] { CargoPriceGridProvider.ReleasedEoDigest, ModCatalog.EconomyOverhaul133Digest })
            TestOpenWorldRentalRelease(root, eo);
    }

    private static void TestOpenWorldRentalRelease(string root, string eo)
    {
        var db = new WorldDatabase { WorldId = "rental107", GameDay = 7 };
        var signs = new RentalSigns { Release = eo == CargoPriceGridProvider.ReleasedEoDigest ? (byte)2 : (byte)3 };
        var rows = new List<RentalTariff124>();
        foreach (var t in new[] {
            new RentalTariff124 { Scene = 20, Price = 75, Currency = 0, Port = 0, HomeRate = 0.22, Daily = 138, Deposit = 550 },
            new RentalTariff124 { Scene = 70, Price = 333, Currency = 1, Port = 9, HomeRate = 1.9, Daily = 5272, Deposit = 21090 } })
        {
            t.GameDigest = SailwindBuildProfile.Assembly107;
            t.EconomyDigest = eo;
            t.GoldRate = 0.006; t.FxDay = 7; t.SettingsDigest = new string('b', 64);
            Assert(t.Verified(out var home), "1.0.7 rental sign needs the surveyed price, EO release and actual local FX");
            rows.Add(t);
            var p = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = Guid.NewGuid(), IsOnline = true,
                CurrentNetId = (uint)t.Scene, SupportPos = home.PlayerDockPos };
            p.Currencies[t.Currency] = 900000; p.Reputation[t.Currency] = 3600;
            db.Players.Add(p.PlayerId, p);
            var crew = new CrewRecord { CrewId = p.CrewId, LeaderPlayerId = p.PlayerId };
            crew.MemberPlayerIds.Add(p.PlayerId); db.Crews.Add(p.CrewId, crew);
            signs.Peers.Add(new WorldClientSession { NetId = p.CurrentNetId, SessionId = p.CurrentNetId, PlayerId = p.PlayerId,
                Stage = PeerJoinStage.Playing, IdentityPubKeyHex = new string('a',64) });
        }
        var original = db.CloneSnapshot();
        var folder = Path.Combine(root, "rental-107-wal-" + eo.Substring(0,8));
        Guid firstRequest = Guid.Empty; WorldClientSession first = null;
        using (var wal = new WalJournal(folder))
        {
            wal.OpenAndScan(0, out _);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, wal, new ReceiptCache(), null, null);
            var checkout = new RentalCheckout(tx, signs, rows);
            foreach (var row in rows)
            {
                var s = signs.Peers.Single(peer => peer.NetId == row.Scene);
                var intent = new RentalIntent(Guid.NewGuid(), row.Scene, false);
                Assert(checkout.TryOffer(s, intent, 1000, out var quote) && quote.Debit == row.Deposit, "release-specific deposit");
                Assert(checkout.Confirm(s, intent, quote.Token, quote.Debit, 1001, out var view)?.OperationId > 0 &&
                    view.Active && view.Boat != 0 && checkout.TryStatus(s, intent, 1002, out _), "project exact committed ship only");
                Assert(checkout.Confirm(s, intent, quote.Token, quote.Debit, 1003, out _) == null &&
                    !checkout.TryStatus(signs.Peers.Single(peer => peer != s), intent, 1004, out _), "repeat and other payer");
                if (first == null) { first = s; firstRequest = intent.Request; }
            }
            Assert(checkout.Baseline().Length == 2 && db.Vessels.Count == 2 && wal.LastOperationId == 2, "two different ports");
            foreach (var p in db.Players.Values) p.IsOnline = false;
            signs.Peers.Clear();
            db.GameDay = 26;
            Assert(!checkout.TryAdvance(2000,out _), "no premature charges");
            db.GameDay = 27;
            Assert(checkout.TryAdvance(3000,out _) && checkout.TryAdvance(3001,out _) && !checkout.TryAdvance(3002,out _) &&
                wal.LastOperationId == 4, "two offline crews, one installment each");
        }
        original.GameDay = 27;
        using (var wal = new WalJournal(folder))
        {
            wal.OpenAndScan(0, out var records);
            var tx = WalTransactionService.CreateStandardReplayRouter(original, wal, new ReceiptCache(), null, null);
            Assert(tx.ReplayAll(records) == 4 && tx.ReplayAll(records) == 0, "idempotent cold replay");
            var api = new RentalCheckout(tx, signs, rows);
            Assert(api.Baseline().Length == 2, "cold observer baseline must not depend on a loaded sign");
            signs.Peers.Add(first);
            var wrongRows = rows.Select(t => t.Copy()).ToArray();
            foreach (var t in wrongRows) t.EconomyDigest = eo == CargoPriceGridProvider.ReleasedEoDigest
                ? ModCatalog.EconomyOverhaul133Digest : CargoPriceGridProvider.ReleasedEoDigest;
            var wrong = new RentalCheckout(tx, signs, wrongRows);
            original.Vessels[RentalLease.Decode(original.Sidecars[RentalLease.Prefix + "20"]).Vessel].AnchorSet = true;
            Assert(!wrong.TryOffer(first, new RentalIntent(Guid.NewGuid(),20,true),3999,out _) && wal.LastOperationId == 4,
                "same scene and settings do not authorize a return under another signed release");
            Assert(api.TryStatus(first,new RentalIntent(firstRequest,20,false),4000,out _) &&
                !api.TryAdvance(4001,out _) && api.Baseline().All(x => x.Charges == 1), "lost reply after restart");
            foreach (var t in rows)
            {
                var lease = RentalLease.Decode(original.Sidecars[RentalLease.Prefix+t.Scene]);
                Assert(lease.Terms.GameDigest == t.GameDigest && lease.Terms.EconomyDigest == t.EconomyDigest &&
                    original.Players[lease.Payer].Currencies[t.Currency] == 900000 - t.Deposit - 20*t.Daily,
                    "replay preserves the exact EO profile, local currency and charge");
                var corrupt = t.Copy(); corrupt.EconomyDigest = new string('0',64);
                Assert(!corrupt.Verified(out _), "unqualified EO release");
                corrupt = t.Copy(); corrupt.Price++; Assert(!corrupt.Verified(out _), "non-native hull price");
            }
        }
    }
}
