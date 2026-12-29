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
        public bool IsReady => true;
        public bool IsLive(WorldClientSession session) => session != null && Peers.Contains(session);
        public bool VerifySign(WorldClientSession s, int scene, int port, int berth, int day, string settings,
            Guid vessel, uint generation) => IsLive(s) && berth == 0 && day > 0 && settings == new string('b', 64) &&
            (scene == 20 && port == 0 || scene == 70 && port == 9) && (vessel == Guid.Empty || generation > 0);
    }

    private static void TestOpenWorldRental107(string root)
    {
        var db = new WorldDatabase { WorldId = "rental107", GameDay = 7 };
        var signs = new RentalSigns();
        var rows = new List<RentalTariff124>();
        foreach (var t in new[] {
            new RentalTariff124 { Scene = 20, Price = 75, Currency = 0, Port = 0, HomeRate = 0.22, Daily = 138, Deposit = 550 },
            new RentalTariff124 { Scene = 70, Price = 333, Currency = 1, Port = 9, HomeRate = 1.9, Daily = 5272, Deposit = 21090 } })
        {
            t.GameDigest = SailwindBuildProfile.Assembly107;
            t.EconomyDigest = t.Scene == 20 ? CargoPriceGridProvider.ReleasedEoDigest : ModCatalog.EconomyOverhaul133Digest;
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
        var folder = Path.Combine(root, "rental-107-wal");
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
            signs.Peers.Add(first);
            var api = new RentalCheckout(tx, signs, rows);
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
