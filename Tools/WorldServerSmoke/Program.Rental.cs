using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class RentalNativeFixture : IRentalNativeAuthority
    {
        internal WorldClientSession Actor;
        internal bool Sign;
        public bool IsReady { get; set; }
        public bool IsLive(WorldClientSession session) => session == Actor && session.Stage == PeerJoinStage.Playing;
        public bool VerifySign(WorldClientSession session, int scene, int port, int berth, int observedDay,
            byte releaseProfile, string settingsDigest, Guid returningVessel, uint generation) =>
            Sign && releaseProfile == 1 && IsLive(session) && scene == 20 && port == 0 && berth == 0 && observedDay > 0 &&
            settingsDigest == new string('c', 64) && (returningVessel == Guid.Empty || generation > 0);
    }

    private static void TestRentalCheckout(string root)
    {
        var t = new RentalTariff124
        {
            Scene = 20, Port = 0, Berth = 0, Currency = 0, Price = 16000,
            Deposit = 3200, Daily = 800, FxDay = 1, GoldRate = 1, HomeRate = 1,
            EconomyDigest = CargoPriceGridProvider.ReleasedEoDigest,
            GameDigest = CargoPriceGridProvider.GameAssemblyDigest, SettingsDigest = new string('c', 64)
        };
        Assert(t.Verified(out var home), "canonical berth");
        var db = new WorldDatabase { WorldId = "rental-checkout", GameDay = 1 };
        var p = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = Guid.NewGuid(), IsOnline = true,
            CurrentNetId = 12, SupportPos = home.PlayerDockPos };
        var crew = new CrewRecord { CrewId = p.CrewId, LeaderPlayerId = p.PlayerId };
        crew.MemberPlayerIds.Add(p.PlayerId);
        db.Players.Add(p.PlayerId, p);
        db.Crews.Add(crew.CrewId, crew);
        p.Currencies[0] = 55000;
        p.Reputation[0] = 3600;
        var s = new WorldClientSession { NetId = 12, PlayerId = p.PlayerId, Stage = PeerJoinStage.Playing,
            SessionId = 5, IdentityPubKeyHex = new string('d', 64) };
        var req = new RentalIntent(Guid.NewGuid(), 20, false);
        var native = new RentalNativeFixture { Actor = s };
        using (var wal = new WalJournal(Path.Combine(root, "rental-checkout")))
        {
            wal.OpenAndScan(0, out _);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, wal, new ReceiptCache(), null, null);
            var api = new RentalCheckout(tx, native, new[] { t });
            t.HomeRate = 1.5; // operator catalog snapshots cannot mutate an outstanding offer
            Assert(!api.TryOffer(s, req, 1000, out _), "fail closed while native adapter is unready");
            native.IsReady = true;
            Assert(!api.TryOffer(s, req, 1001, out _), "no sign proof");
            native.Sign = true;
            Assert(!api.TryOffer(s, new RentalIntent(req.Request, 30, false), 1002, out _), "no generic shipyard fallback");
            Assert(api.TryOffer(s, req, 1003, out var quote) && quote.Debit == 3200 && quote.Currency == 0,
                "quote calculated only from frozen authored tariff");
            Assert(api.TryOffer(s, req, 1004, out var same) && same.Token == quote.Token, "repeat a quote unchanged");
            Assert(api.Confirm(s, req, Guid.NewGuid(), quote.Debit, 1005, out _) == null &&
                api.Confirm(s, req, quote.Token, quote.Debit + 1, 1005, out _) == null && wal.LastOperationId == 0, "token and amount");
            Assert(api.Confirm(s, req, quote.Token, quote.Debit, 9004, out _) == null, "expires");
            Assert(api.TryOffer(s, req, 9100, out quote), "reconfirm");
            native.Sign = false;
            Assert(api.Confirm(s, req, quote.Token, quote.Debit, 9101, out _) == null, "native guard rechecked");
            native.Sign = true;
            Assert(api.Confirm(s, req, quote.Token, quote.Debit, 9200, out var acquired)?.OperationId == 1 &&
                acquired.Active && acquired.Scene == quote.Scene && acquired.Vessel != Guid.Empty, "confirmed checkout");
            Assert(api.Confirm(s, req, quote.Token, quote.Debit, 9201, out _) == null &&
                api.TryStatus(s, req, 9202, out var status) && status.Vessel == acquired.Vessel,
                "lost reply checks prior committed receipt");
            var imposter = new WorldClientSession { NetId = s.NetId, PlayerId = s.PlayerId, SessionId = s.SessionId,
                Stage = PeerJoinStage.Playing, IdentityPubKeyHex = s.IdentityPubKeyHex };
            Assert(!api.TryStatus(imposter, req, 9204, out _), "unbound session cannot inspect receipt");

            db.GameDay = 20;
            Assert(!api.TryAdvance(20000, out _), "do not collect early");
            db.GameDay = 41;
            Assert(api.TryAdvance(21000, out var recurring) && recurring.Charges == 1 && recurring.Revision == 2 &&
                api.TryAdvance(21001, out recurring) && recurring.Charges == 2 && recurring.Revision == 3 &&
                !api.TryAdvance(21002, out _) && p.Currencies[0] == 19800, "catch-up with bounded once-only processing");
            var returned = new RentalIntent(Guid.NewGuid(), 20, true);
            var ship = db.Vessels[acquired.Vessel];
            ship.AnchorSet = true;
            Assert(api.Baseline().Single().Revision == 3, "new observers see current rent");
            Assert(api.TryOffer(s, returned, 22000, out var end) && end.Debit == -3200, "return unused deposit");
            ship.Generation++;
            Assert(api.Confirm(s, returned, end.Token, end.Debit, 22001, out _) == null, "new hull generation invalidates return proof");
            Assert(api.TryOffer(s, returned, 30100, out end), "fresh return proof");
            Assert(api.Confirm(s, returned, end.Token, end.Debit, 30101, out var removed)?.OperationId == 4 &&
                !removed.Active && removed.Vessel == acquired.Vessel && api.Baseline().Length == 0 &&
                p.Currencies[0] == 23000 && !db.Vessels.ContainsKey(acquired.Vessel), "return view retires clone for observers");
            Assert(!api.TryOffer(s, req, 30102, out _), "old request cannot repeat");
        }
    }

    private static void TestRentalLedger(string root)
    {
        var t = new RentalTariff124
        {
            Scene = 20, Port = 0, Berth = 0, Currency = 0, Price = 16000,
            Deposit = 3200, Daily = 800, FxDay = 1, GoldRate = 1, HomeRate = 1,
            EconomyDigest = CargoPriceGridProvider.ReleasedEoDigest,
            GameDigest = CargoPriceGridProvider.GameAssemblyDigest, SettingsDigest = new string('a', 64)
        };
        Assert(t.Verified(out var home), "canonical berth");
        Assert(VesselCatalogService.Default.GetShipGoldPrice(20) == 75 &&
               t.Price == 16000 && t.Verified(out _), "changing native sale prices must not invalidate v1 leases");
        var repriced = t.Copy();
        repriced.Price = 75;
        repriced.Deposit = 15;
        repriced.Daily = 4;
        Assert(!repriced.Verified(out _), "rental v1 replay accepted the new native sale price");
        t.HomeRate = double.NaN;
        Assert(!t.Verified(out _), "reject NaN FX");
        t.HomeRate = 1; t.Port = 9;
        Assert(!t.Verified(out _), "reject foreign regional market");
        t.Port = 0; t.Daily++;
        Assert(!t.Verified(out _), "reject inconsistent tariff");
        t.Daily--; t.EconomyDigest = new string('a', 64);
        Assert(t.Verified(out _), "alternate EO digest does not change the tariff");
        t.EconomyDigest = CargoPriceGridProvider.ReleasedEoDigest;
        var db = new WorldDatabase { WorldId = "rental", GameDay = 1 };
        var p = new PlayerRecord { PlayerId = Guid.NewGuid(), CrewId = Guid.NewGuid(), IsOnline = true,
            CurrentNetId = 7, SupportPos = home.PlayerDockPos };
        var crew = new CrewRecord { CrewId = p.CrewId, LeaderPlayerId = p.PlayerId };
        crew.MemberPlayerIds.Add(p.PlayerId);
        db.Players.Add(p.PlayerId, p);
        db.Crews.Add(crew.CrewId, crew);
        p.Currencies[0] = 48000;
        p.Reputation[0] = 3600;
        var original = db.CloneSnapshot();
        var s = new WorldClientSession { NetId = 7, PlayerId = p.PlayerId, Stage = PeerJoinStage.Playing,
            SessionId = 11, IdentityPubKeyHex = new string('b', 64) };
        var rent = new RentalLease { Terms = t, Day = 1, Revision = 1, Boat = db.AllocateClonedBoatIndex(),
            Vessel = Guid.NewGuid(), Payer = p.PlayerId, Crew = crew.CrewId, Change = RentalChange.Rent };
        var request = Guid.NewGuid();
        var folder = Path.Combine(root, "rental-wal");
        WorldDatabase midpoint;
        using (var wal = new WalJournal(folder))
        {
            wal.OpenAndScan(0, out _);
            var cache = new ReceiptCache();
            var economy = new EconomyEngine(db, wal, cache);
            var tx = WalTransactionService.CreateStandardReplayRouter(db, wal, cache, economy, null);
            var ledger = new RentalWal(tx);
            bool Rejected() => ledger.Confirm(s, request, rent, 3200, 1000) == null;
            s.Stage = PeerJoinStage.Handshaked; Assert(Rejected(), "must be playing"); s.Stage = PeerJoinStage.Playing;
            rent.Revision = 0; Assert(Rejected(), "invalid revision"); rent.Revision = 1;
            rent.Boat++; Assert(Rejected(), "non-canonical clone index"); rent.Boat--;
            s.NetId = 8; Assert(Rejected(), "stale session"); s.NetId = 7;
            p.Reputation[0]--; Assert(Rejected(), "level below 3"); p.Reputation[0]++;
            p.SupportPos = Vector3.zero; Assert(Rejected(), "remote"); p.SupportPos = home.PlayerDockPos;
            crew.UseSharedTreasury = true; Assert(Rejected(), "no implicit shared debit"); crew.UseSharedTreasury = false;
            Assert(ledger.Confirm(s, request, rent, 3199, 1000) == null && wal.LastOperationId == 0, "wrong quote");
            Assert(ledger.Confirm(s, request, rent, 3200, 1000)?.OperationId == 1, "rent");
            Assert(ledger.Confirm(s, request, rent, 3200, 1001)?.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                p.Currencies[0] == 44800 && db.Vessels.Count == 1 && crew.OwnedVesselIds.Single() == rent.Vessel &&
                RentalWal.IsLeased(db, rent.Vessel), "dedup + scoped clone ownership");
            var ship = db.Vessels[rent.Vessel];
            Assert(ship.BoatIndex == rent.Boat && ship.OwnerCrewId == crew.CrewId &&
                ship.OriginalOwnerPlayerId == p.PlayerId && ship.NeedsInitialDockMooring, "berth spawn");
            Assert(!economy.SellCrewVessel(p.PlayerId, rent.Vessel, rent.Boat, null, null, 1002,
                out _, out _, out string why) && why.Contains("rented vessel") && wal.LastOperationId == 1,
                "no refund from ordinary sale path");
            var other = rent.Copy();
            other.Vessel = Guid.NewGuid();
            Assert(ledger.Confirm(s, request, other, 3200, 1002) == null, "receipt cannot authorize changed identity");
            db.GameDay = 20;
            Assert(ledger.Collect(Guid.NewGuid(), 20, 1, 2000) == null, "early collection");
            db.GameDay = 41;
            Assert(ledger.Collect(Guid.NewGuid(), 20, 1, 2100)?.OperationId == 2 &&
                ledger.Collect(Guid.NewGuid(), 20, 1, 2101) == null &&
                ledger.Collect(Guid.NewGuid(), 20, 2, 2102)?.OperationId == 3 && p.Currencies[0] == 12800, "catch-up + stale revision");
            db.GameDay = 61;
            Assert(ledger.Collect(Guid.NewGuid(), 20, 3, 3000)?.OperationId == 4 &&
                ledger.Collect(Guid.NewGuid(), 20, 4, 3001) == null && p.Currencies[0] == 12800, "single durable default");
            midpoint = db.CloneSnapshot();
            midpoint.LoadWorldState(db.SerializeWorldState());
            var end = RentalLease.Decode(midpoint.Sidecars[rent.Key]);
            Assert(end.Change == RentalChange.Arrears && end.Charges == 2, "checkpoint default");
            end.Revision++;
            end.Change = RentalChange.Return;
            var id = Guid.NewGuid();
            bool ReturnDenied() => ledger.Confirm(s, id, end, 12800, 3003) == null;
            Assert(ReturnDenied(), "unmoored");
            ship.AnchorSet = true;
            ship.HullDamage = 1; Assert(ReturnDenied(), "damage"); ship.HullDamage = 0;
            ship.AssignedBubbleId = 1; Assert(ReturnDenied(), "active lease"); ship.AssignedBubbleId = 0;
            db.Items.Add(1, new ItemRecord { VesselId = ship.VesselId, Placement = ItemPlacementKind.VesselDeck });
            Assert(ReturnDenied(), "cargo aboard"); db.Items.Clear();
            Assert(ledger.Confirm(s, id, end, 12800, 3004)?.OperationId == 5 && p.Currencies[0] == 0 &&
                db.Vessels.Count == 0 && db.VesselByBoatIndex.Count == 0 && crew.OwnedVesselIds.Count == 0, "return charge net of deposit");
            Assert(ledger.Confirm(s, id, end, 12800, 3005)?.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                ledger.Confirm(s, Guid.NewGuid(), end, 12800, 3006) == null, "idempotent return");
        }
        using (var wal = new WalJournal(folder))
        {
            wal.OpenAndScan(0, out var records);
            Assert(records.Count == 5 && records.All(r => r.OpKind == 27 && r.Facts[0] == 253), "WAL markers");
            var corrupt = original.CloneSnapshot();
            var replay = WalTransactionService.CreateStandardReplayRouter(corrupt, null, new ReceiptCache(), null, null, true);
            records[0].Facts[0] = 0;
            bool failed = false;
            try { replay.ReplayOne(records[0]); } catch (InvalidDataException) { failed = true; }
            Assert(failed && corrupt.LastOperationId == 0 && corrupt.Vessels.Count == 0 &&
                corrupt.Players[p.PlayerId].Currencies[0] == 48000, "corrupt WAL fails before mutation");
            records[0].Facts[0] = 253;
            foreach (var target in new[] { original, midpoint })
            {
                var router = WalTransactionService.CreateStandardReplayRouter(target, null, new ReceiptCache(), null, null, true);
                Assert(router.ReplayAll(records) == (target == original ? 5 : 1) && router.ReplayAll(records) == 0 &&
                    target.Players[p.PlayerId].Currencies[0] == 0 && target.Vessels.Count == 0 &&
                    target.Sidecars[rent.Key].SequenceEqual(db.Sidecars[rent.Key]) &&
                    router.TryGetCachedReceipt(p.PlayerId, records.Last().ClientRequestGuid, 4000, out _),
                    "checkpoint and cold WAL both restore exact settlement");
            }
        }
    }
}
