using System;
using System.IO;
using System.Linq;
using System.Reflection;
using SailwindCoop.Sync;

internal static partial class Program
{
    // This is the cross-module regression: actual financial intent + atomic local receipt
    // file + the shipped projector + the original native data class. Only disk/clock are synthetic.
    private static void RunIntegratedCargoReceiptTest(string dir) =>
        Test("Cargo receipt projection: real book, outage and crash between printed data and financial close", () => WithRuntimeAssembly(p =>
        {
            string root = Path.Combine(dir, "receipt-integrated");
            var f = new ReceiptFixture(p, root);
            const string world = "integration/market"; const ulong epoch = 41;
            Guid player = Guid.NewGuid(), scope = TradeWorldIdentity.DeriveDedicated(world, epoch);
            CargoTradeIntent Intent() => CargoTradeIntent.Open(root, 1, scope, player, epoch);
            object Book() => f.Open(world, epoch, player, 1);
            const BindingFlags hidden = BindingFlags.NonPublic | BindingFlags.Static;
            var describe = p.GetType("SailwindCoop.Sync.CargoReceiptTerms", true).GetMethod("Create", hidden);
            var apply = p.GetType("SailwindCoop.Runtime.CargoScribeProjection", true).GetMethod("Apply", hidden);
            const int cost = 39;
            int changes = 0;
            bool Store(Guid key, CargoReceiptTerms t)
            {
                var native = describe.Invoke(null, new object[] { t.Port, t.PortName, t.Day, t.Good, t.Quantity, t.Currency, cost, Array.Empty<uint>() });
                var book = Book();
                f.Project(book, key, f.Draft(book), f.Projector((rows, draft) =>
                {
                    changes++;
                    return apply.Invoke(null, new object[] { rows, draft, native, cost, -1, 23 }); // new scene; no previous book
                }));
                return true; // true both for a durable addition and for this store's already-applied cursor
            }
            uint[] granted = { 209, 210 }, sold = Array.Empty<uint>();
            var terms = CargoReceiptTerms.Create(8, "Al’Ankh", 22, 46, 2, 1, cost, sold);
            Guid Begin()
            {
                var id = Guid.NewGuid();
                Assert(Intent().Record(id, Guid.NewGuid(), cost, terms), "financial confirmation could not be recorded");
                return id;
            }
            var key = Begin();
            ExpectFailure(() => Intent().FinishConfirmed(key, 1, cost, granted, sold, false,
                t => { Store(key, t); throw new IOException("injected crash after book commit"); }));
            Assert(Intent().Pending && Intent().FinishConfirmed(key, 1, cost, granted, sold, false, t => Store(key, t)) &&
                changes == 1, "same status after a fresh disk open must settle without running the projector twice");
            var rowsAfterCrash = f.Rows(Book()); var row = rowsAfterCrash.GetValue(0);
            int N(string name) => ((int[])f.RowType.GetField(name).GetValue(row))[0];
            Assert(row != null && f.Day(row) == 22 && (string)f.RowType.GetField("portName").GetValue(row) == "Al’Ankh" &&
                N("goods") == 46 && N("tradeAmounts") == 2 && N("tradeTotals") == 39 && N("tradeCurrencies") == 1 &&
                rowsAfterCrash.GetValue(1) == null, "exact sale provenance and price survive the crash");
            key = Begin();
            Assert(Intent().FinishConfirmed(key, 2, cost, granted, sold, false, t => Store(key, t)) && changes == 2 &&
                f.Rows(Book()).GetValue(1) != null && !Intent().Pending, "a different identical-looking purchase deserves its own row");

            // Corrupt BOTH visible-book copies, leaving real intent files alone. This is not a
            // retry of the sale: all subsequent calls are terminal status delivery for the same key.
            var bookFiles = Directory.GetFiles(Path.Combine(root, "SailwindCoop-Receipts"))
                .Where(x => x.EndsWith(".dat", StringComparison.OrdinalIgnoreCase) || x.EndsWith(".dat.bak", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert(bookFiles.Length == 2, "fresh and previous printed snapshots should exist");
            foreach (var file in bookFiles) File.WriteAllBytes(file, new byte[] { 1, 2 });
            key = Begin(); var budget = new CargoReceiptRetry(); bool lost = false; int corruptReads = 0;
            bool Status(float now) => Intent().FinishConfirmed(key, 3, cost, granted, sold, false, t =>
                budget.Complete(key, now, () =>
                {
                    try { return Store(key, t); }
                    catch (TargetInvocationException e) when (e.InnerException is AggregateException || e.InnerException is IOException ||
                        e.InnerException is InvalidDataException)
                    { corruptReads++; return false; }
                }, out lost));
            Assert(!Status(0) && !Status(0.5f) && !Status(3) && Status(6) && lost && corruptReads == 3 && changes == 2 &&
                !Intent().Pending && Begin() != Guid.Empty, "broken cosmetic state must not block fresh trades or recreate a purchased item");
        }));
}
