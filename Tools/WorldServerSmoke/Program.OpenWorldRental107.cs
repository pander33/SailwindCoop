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
    private class RentalSigns : IRentalNativeAuthority
    {
        internal readonly HashSet<WorldClientSession> Peers = new HashSet<WorldClientSession>();
        internal byte Release = 3;
        public bool IsReady => Peers.Count > 0;
        public bool IsLive(WorldClientSession session) => session != null && Peers.Contains(session);
        public bool VerifySign(WorldClientSession s, int scene, int port, int berth, int day, byte releaseProfile, string settings,
            Guid vessel, uint generation) => Release == releaseProfile && IsLive(s) && berth == 0 && day > 0 && settings == new string('b', 64) &&
            (scene == 20 && port == 0 || scene == 70 && port == 9) && (vessel == Guid.Empty || generation > 0);
    }

    private static EconomyStateMsg RentalFx(int day, ulong revision, double home, string settings)
    {
        return new EconomyStateMsg { MarketRevision = revision,
            HasFx = true, FxDay = day, Rates = new[] { 1d, 2d, 3d, 4d }, Basis = new[] { 1d, 2d, 3d, 4d },
            Smooth = new[] { home, 1.9d, 0.5d, 0.006d }, Closes = new[] {1d,2d,3d,4d}, HasDemand = true,
            Ports = new short[] {0,9}.Select(p => new MarketPort {Port=p,Supply=new[]{1f},Bonus=10f}).ToArray(),
            NativeContinuation = settings == null ? null : new EoMarketContinuation {
                SettingsSha256 = settings, Clocks = new short[] {0,9}.Select(p => new EoMarketContinuation.Clock {Port=p}).ToArray() } };
    }

    private static ServerModCompatCoordinator RentalFixtureMarket(WorldDatabase db, bool release133, string settings, ulong previousRevision = 0)
    {
        var cfg = new ServerConfig {WorldId=db.WorldId, UseRealStarterWorld=false};
        cfg.RequiredModGuids.Add(ModCatalog.EconomyOverhaulGuid + (release133 ? "@1.3.3" : "@1.2.4"));
        var result = new ServerModCompatCoordinator(db,cfg);
        var leader = new ModCompatSenderContext { IsPlaying=true, IsBubbleLeader=true, NetId=83, SessionId=74, BubbleId=1,
            BubbleEpoch=2, ModFeatures=ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul |
                (settings==null ? ModFeatures.None : ModFeatures.EoMarketContinuation124), EoMarketSettings=settings };
        result.SetPrimaryEconomyLeader(leader.NetId);
        Assert(result.HandleModMessage(RentalFx(db.GameDay,previousRevision,0.22,settings),leader,new ModApiSmokeTransport(),new[]{leader}),
            "accepted current fixture FX from elected producer");
        return result;
    }

    private static void TestOpenWorldRentalLiveFx(string root)
    {
        const ModFeatures features = ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul | ModFeatures.EoMarketContinuation124;
        var cfg = new ServerConfig { WorldId = Guid.NewGuid().ToString("N"), UseRealStarterWorld = false };
        cfg.RequiredModGuids.Add(ModCatalog.EconomyOverhaulGuid + "@1.3.3");
        var db = new WorldDatabase { WorldId = cfg.WorldId, GameDay = 7 };
        var compat = new ServerModCompatCoordinator(db, cfg);
        var authority = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 51, NetId = 2,
            BubbleId = 1, BubbleEpoch = 5, ModFeatures = features, EoMarketSettings = new string('b',64) };
        var peers = new[] { authority };
        var transport = new ModApiSmokeTransport();
        EconomyStateMsg Fx(int day, ulong rev, double home) => RentalFx(day,rev,home,authority.EoMarketSettings);
        var row = new RentalTariff124 { Scene = 20, Price = 75, Currency = 0, Port = 0, HomeRate = 0.22, Daily = 138,
            Deposit = 550, GoldRate = 0.006, FxDay = 1, SettingsDigest = new string('b', 64),
            EconomyDigest = ModCatalog.EconomyOverhaul133Digest, GameDigest = SailwindBuildProfile.Assembly107 };
        Assert(row.Verified(out var home), "survey input");
        var oldDb = new WorldDatabase { WorldId = Guid.NewGuid().ToString("N"), GameDay=db.GameDay };
        var settingsUnknown = RentalFixtureMarket(oldDb,true,null);
        Assert(!settingsUnknown.TryPriceOpenWorldRental(oldDb,row,out _),
            "legacy elected FX snapshot without its authenticated settings is insufficient for a modern rental");
        var actor = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = Guid.NewGuid(), IsOnline = true,
            CurrentNetId = 12, SupportPos = home.PlayerDockPos };
        actor.Currencies[0] = 90000; actor.Reputation[0] = 3600;
        var crew = new CrewRecord { CrewId = actor.CrewId, LeaderPlayerId = actor.PlayerId };
        crew.MemberPlayerIds.Add(actor.PlayerId); db.Players.Add(actor.PlayerId, actor); db.Crews.Add(actor.CrewId, crew);
        var session = new WorldClientSession { NetId = 12, SessionId = 11, PlayerId = actor.PlayerId,
            Stage = PeerJoinStage.Playing, IdentityPubKeyHex = "real-a" };
        var signs = new RentalSigns(); signs.Peers.Add(session);
        var order = new RentalIntent(Guid.NewGuid(), 20, false);
        var dir = Path.Combine(root, "rental-current-fx");
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        using var checkpoints = new CheckpointWriter(dir);
        checkpoints.AcquireWorldLock();
        checkpoints.CreateFreshDurableCommandLayout(DedicatedWorldProfile.RequiredFeatures);
        checkpoints.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        using var wal = new WalJournal(dir);
        wal.BindDurableCommandGate(() => true, () => db.RequiredDurableFeatures);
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
            checkout.Confirm(session,order,fresh.Token,650,1009,out _) == null &&
            wal.LastOperationId == 0 && db.Vessels.Count == 0 && actor.Currencies[0] == 90000,
            "a valid quote must not charge or create a vessel in an unpromoted world");
        checkpoints.FenceOptionalFeature(db, RentalWal.Feature);
        Assert(checkout.TryOffer(session,order,1010,out fresh) && fresh.Debit == 650 &&
            checkout.Confirm(session,order,fresh.Token,650,1011,out _)?.OperationId == 1, "late day renewal from exact source");
    }

    private static void TestOpenWorldRentalTransfers(string root)
    {
        var plain = new M5OwnedPackFixture(root, pending:false);
        var cfg = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(plain.Source, "server.config.json"), true, out _);
        string controlJson = Path.Combine(plain.Root, "plain.json");
        SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(plain.Source, controlJson, cfg);
        var controlBytes = File.ReadAllBytes(controlJson);
        var control = PortableTransferReader.Parse(controlBytes);
        var text = System.Text.Encoding.UTF8.GetString(controlBytes);
        string field = "\"requiredFeatures\":" + (int)control.RequiredFeatures;
        string forged = text.Replace(field, "\"requiredFeatures\":" + (int)(control.RequiredFeatures | RentalWal.Feature));
        Assert(forged != text, "actual V2 envelope with synthetic RNT1 marker");
        int begin = forged.IndexOf("\"payload\":", StringComparison.Ordinal) + 10;
        byte[] body = System.Text.Encoding.UTF8.GetBytes(forged.Substring(begin, forged.Length - begin - 1));
        forged = forged.Replace(control.Digest, Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(body)));
        Refused(() => PortableTransferReader.Parse(System.Text.Encoding.UTF8.GetBytes(forged)),
            "block a correctly checksummed portable input which claims modern rentals");

        var payer = Guid.NewGuid(); var request = Guid.NewGuid();
        var leased = new M5OwnedPackFixture(root, pending:false, beforeStop:host => {
            var db = host.Database;
            var t = new RentalTariff124 { Scene = 70, Price = 333, Currency = 1, Port = 9, HomeRate = 1.9,
                Daily = 5272, Deposit = 21090, GoldRate = 0.006, FxDay = db.GameDay,
                SettingsDigest = new string('b', 64), GameDigest = SailwindBuildProfile.Assembly107,
                EconomyDigest = ModCatalog.EconomyOverhaul133Digest };
            Assert(t.Verified(out var home), "real rental tariff on the disposable pack fixture");
            var p = db.GetOrCreatePlayer(payer,"renter","");
            var crew = new CrewRecord { CrewId = Guid.NewGuid(), LeaderPlayerId = payer };
            crew.MemberPlayerIds.Add(payer); db.Crews.Add(crew.CrewId,crew);
            p.CrewId = crew.CrewId; p.IsOnline = true; p.CurrentNetId = 18; p.SupportPos = home.PlayerDockPos;
            p.SupportKind = SupportAnchorKind.Shore; p.Currencies[1] = 900000; p.Reputation[1] = 3600;
            var s = new WorldClientSession { NetId = 18, SessionId = 19, PlayerId = payer,
                Stage = PeerJoinStage.Playing, IdentityPubKeyHex = new string('a',64) };
            var signs = new RentalSigns(); signs.Peers.Add(s);
            var api = new RentalCheckout(host.WalTx,signs,new[] { t },RentalFixtureMarket(db,true,t.SettingsDigest));
            var q = new RentalIntent(request, t.Scene,false);
            host.Checkpoints.FenceOptionalFeature(db, RentalWal.Feature);
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            Assert(api.TryOffer(s,q,now,out var offer), "actual rental deposit quoted before pack");
            Assert(api.Confirm(s,q,offer.Token,offer.Debit,now+1,out var view)?.OperationId > 0 && view.Active,
                "actual rental deposit, technical receipt and hull committed before WorldPack");
            p.IsOnline = false;
        });
        cfg = ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(leased.Source, "server.config.json"),true,out _);
        cfg.ImportOwnerPlayerId = payer;
        foreach (Guid owner in new[] {Guid.Empty,payer}) {
            string json = Path.Combine(leased.Root,"lossy-" + owner + ".json");
            Refused(() => SailwindCoop.Server.PortableWorldTransferCli.WriteCopy(leased.Source,json,cfg,owner), "lossy rental JSON");
            Assert(!File.Exists(json),"no partial portable rental export");
        }
        var expected = new List<byte[]>();
        string dedicated = M5EmptyPackStage(leased.Root,"rental-dedicated");
        string embedded = M5EmptyPackStage(leased.Root,"rental-embedded");
        using (var copy = StoppedWorldPackPreparation.CreateVerifiedStage(leased.Source,dedicated,
            Path.Combine(Path.GetDirectoryName(dedicated),"dedicated-target"), StoppedWorldPackPreparation.TargetShell.Dedicated,
            leased.Fingerprint,leased.OwnerKey)) copy.ConfirmPreparation(copy.Preview);
        using (var copy = StoppedWorldPackPreparation.CreateVerifiedStage(dedicated,embedded,
            Path.Combine(Path.GetDirectoryName(embedded),leased.WorldId.ToString("N")), StoppedWorldPackPreparation.TargetShell.Embedded,
            leased.Fingerprint,leased.OwnerKey)) copy.ConfirmPreparation(copy.Preview);
        foreach (string dir in new[] {leased.Source,dedicated,embedded}) {
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir,out var db,out var receipts,out _) &&
                (db.RequiredDurableFeatures & RentalWal.Feature) != 0, "RNT1 survives both pack directions");
            bool stopRefused = false;
            try { OwnerExportView.Create(db,payer); }
            catch (InvalidDataException ex) { stopRefused = ex.Message.IndexOf("rental",StringComparison.OrdinalIgnoreCase) >= 0; }
            Assert(stopRefused,"native Solo/hosted Save and stop must not publish the rented hull without its lease");
            byte[] raw = db.Sidecars[RentalLease.Prefix+"70"]; var lease = RentalLease.Decode(raw);
            byte[] receipt = receipts.Single(r => r.PlayerId == payer && r.ClientRequestGuid == request).ResultPayload;
            if (expected.Count == 0) { expected.Add(raw); expected.Add(receipt); }
            Assert(raw.SequenceEqual(expected[0]) && receipt.SequenceEqual(expected[1]) &&
                db.Vessels[lease.Vessel].OwnerCrewId == lease.Crew && db.Players[payer].Currencies[1] == 900000-21090,
                "full pack retains exact lease, receipt, charged wallet and vessel");
        }
        TestRentalBasisPreviousReader(leased, payer);
        string old = Environment.GetEnvironmentVariable("SAILWIND_RENTAL_BASELINE_DLL");
        if (string.IsNullOrEmpty(old)) return;
        Assert(RunOldServer(old,out var report,SmokeBoot(plain.Source)) == 0, "control old binary: " + report);
        var markerOnly = new M5OwnedPackFixture(root, pending:false);
        using (var host=M5OrdinaryStartup(markerOnly.Source).Open(new NullTransport())) {
            host.Checkpoints.FenceOptionalFeature(host.Database,RentalWal.Feature);
            host.SimulateCrashDispose();
        }
        foreach (string source in new[] {leased.Source,markerOnly.Source}) {
            var before = M4FileSnapshot(source);
            var target = Path.Combine(leased.Root, "old-output.json");
            foreach (var args in new[] {SmokeBoot(source),new[]{"--inspect-world-json",source,"--no-pause"},
                new[]{"--export-transfer",target,"--world-only","--world",source,"--no-pause"}}) {
                Assert(RunOldServer(old,out report,args) != 0 && !File.Exists(target) && ChangedFiles(source,before) == "",
                    "old reader refused the marker without mutating files or exporting: "+report);
            }
        }
    }

    private static void TestOpenWorldRental107(string root)
    {
        const DurableWorldFeatures claimed = (DurableWorldFeatures)(1u << 28);
        WalRecord Frame(byte release) => new WalRecord { OpKind = (ushort)WalOpKind.EconomyRental, Facts = new byte[] { 253, release } };
        Assert(WalJournal.RequiredFeatureFor(Frame(1)) == DurableWorldFeatures.None &&
            WalJournal.RequiredFeatureFor(Frame(2)) == claimed && WalJournal.RequiredFeatureFor(Frame(3)) == claimed,
            "only new 1.0.7 rental facts need the physical RNT1 marker before the first append");
        foreach (var eo in new[] { CargoPriceGridProvider.ReleasedEoDigest, ModCatalog.EconomyOverhaul133Digest })
            TestOpenWorldRentalRelease(root, eo);
    }

    private static void TestOpenWorldRentalRelease(string root, string eo)
    {
        var db = new WorldDatabase { WorldId = Guid.NewGuid().ToString("N"), GameDay = 7 };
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
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        var original = db.CloneSnapshot();
        var folder = Path.Combine(root, "rental-107-wal-" + eo.Substring(0,8));
        using var checkpoints = new CheckpointWriter(folder);
        checkpoints.AcquireWorldLock();
        checkpoints.CreateFreshDurableCommandLayout(DedicatedWorldProfile.RequiredFeatures);
        checkpoints.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        checkpoints.FenceOptionalFeature(db, RentalWal.Feature);
        Guid firstRequest = Guid.Empty; WorldClientSession first = null;
        using (var wal = new WalJournal(folder))
        {
            wal.OpenAndScan(0, out _);
            wal.BindDurableCommandGate(() => true, () => db.RequiredDurableFeatures);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, wal, new ReceiptCache(), null, null);
            var checkout = new RentalCheckout(tx, signs, rows,
                RentalFixtureMarket(db,signs.Release == 3,rows[0].SettingsDigest));
            var unbound = new RentalCheckout(tx, signs, rows);
            Assert(!unbound.TryOffer(signs.Peers.First(s => s.NetId == 20), new RentalIntent(Guid.NewGuid(),20,false),995,out _) &&
                wal.LastOperationId == 0, "a current-day approved static survey is not actual server FX, even if its rounded charge matches");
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
            Assert(tx.ReplayAll(records) == 4 && tx.ReplayAll(records) == 0 &&
                (original.RequiredDurableFeatures & RentalWal.Feature) != 0, "idempotent cold replay promotes the older checkpoint");
            var unmarked = original.CloneSnapshot();
            unmarked.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(DedicatedWorldProfile.RequiredFeatures);
            Refused(() => unmarked.SerializeWorldState(), "missing rental WST marker");
            var generic = new ServerModCompatCoordinator(original,new ServerConfig { WorldId=original.WorldId });
            string privateKey = RentalLease.Prefix+"20";
            byte[] intact = (byte[])original.Sidecars[privateKey].Clone();
            Assert(!generic.TryGetSidecarBlob(privateKey,out _) && !generic.SetCustomSidecar(privateKey,null) &&
                !generic.SetCustomSidecar(privateKey,new byte[]{1}) && original.Sidecars[privateKey].SequenceEqual(intact),
                "generic adapters cannot read, replace or erase the contract ledger");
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
            original.Players[first.PlayerId].IsOnline = true;
            original.Players[first.PlayerId].CurrentNetId = first.NetId;
            Assert(!api.TryOffer(first, new RentalIntent(Guid.NewGuid(),20,true),4000,out _) && wal.LastOperationId == 4,
                "RNT1 sign identity and a clean server hull do not prove dirt, sail, pledge or the rate for a refund");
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
