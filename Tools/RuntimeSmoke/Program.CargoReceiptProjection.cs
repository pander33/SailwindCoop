using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using SailwindCoop.Sync;

internal static partial class Program
{
    private static void RunCargoReceiptProjectionTests(string dir)
    {
        const string prefix = "Cargo receipt projection: ";
        RunIntegratedCargoReceiptTest(dir);
        Test(prefix + "settled financed sale persists gross even when repayment exceeds the sale", () =>
        {
            string root = Path.Combine(dir, "financed-native-print"); var world=Guid.NewGuid(); var owner=Guid.NewGuid();
            var id=Guid.NewGuid(); uint[] sold={402,403};
            var parts=new[] { new CargoReceiptUnit(70,100,30), new CargoReceiptUnit(40,0,0) };
            var row=CargoReceiptTerms.CreateFinanced(2,"Gold Rock",8,41,-2,0,20,parts,sold);
            Assert(row != null, "typed financed merchandise receipt is missing");
            CargoTradeIntent Open() => CargoTradeIntent.Open(root,1,world,owner,1);
            Assert(Open().Record(id,Guid.NewGuid(),20,row), "record the original gross 110 and net cost +20");
            int projections=0;
            Assert(!Open().FinishConfirmed(id,6,20,Array.Empty<uint>(),sold,false,_=>true) &&
                Open().FinishConfirmed(id,6,20,Array.Empty<uint>(),sold,true,t=>{
                    projections++;
                    return t.MerchandiseTotal==110 && t.PrincipalTotal==100 && t.InterestTotal==30 && t.Unit(0).Wallet(false)==-60 && t.Unit(1).Wallet(false)==40;
                }) && !Open().Pending && projections==1, "cold status prints gross once, not the loss or principal");
        });

        Test(prefix + "typed mixed sale prints the native EO wallet groups without consuming an unrelated draft", () => WithRuntimeAssembly(p =>
        {
            const BindingFlags hidden=BindingFlags.Static|BindingFlags.NonPublic;
            Type Net(string n) => p.GetType("SailwindCoop.Net."+n,true);
            object New(string n) => Activator.CreateInstance(Net(n));
            void Set(object o,string key,object value) => o.GetType().GetField(key).SetValue(o,value);
            var request=New("CargoTradeQuoteRequestMsg"); var quote=New("CargoTradeQuoteMsg"); var id=Guid.NewGuid();
            Set(request,"RequestId",id); Set(request,"PortId",5); Set(quote,"RequestId",id); Set(quote,"QuoteId",Guid.NewGuid());
            Set(quote,"NetCost",20); Set(quote,"Detail","this text does not contain a number");
            var rows=Array.CreateInstance(Net("CargoUnitTerm"),2); var offered=Array.CreateInstance(Net("CargoSellLine"),2);
            for (int i=0;i<2;i++)
            {
                var u=New("CargoUnitTerm"); var s=New("CargoSellLine"); uint item=(uint)(44+i);
                Set(u,"ItemId",item); Set(s,"ItemId",item); Set(u,"Good",4); Set(u,"Price",i==0?70:40);
                Set(u,"Principal",i==0?100:0); Set(u,"Interest",i==0?30:0); rows.SetValue(u,i); offered.SetValue(s,i);
            }
            Set(request,"Sales",offered); Set(quote,"UnitTerms",rows);
            var projection=p.GetType("SailwindCoop.Runtime.CargoScribeProjection",true);
            object Capture()=>projection.GetMethod("Describe",hidden).Invoke(null,new object[]{request,quote,5,"Aestrin",6,4});
            var terms=Capture(); Assert(terms!=null,"real quote captures both the lien and the ordinary unit");
            var fixture=new CargoNativeReceiptTest(p); var draft=fixture.Apply(null,2,1,7,0,5,6);
            var result=projection.GetMethod("Apply",hidden).Invoke(null,new object[]{fixture.Printed,draft,terms,20,5,6});
            Assert(ReferenceEquals(result,draft),"unknown existing native draft stays intact");
            var page=fixture.Printed.GetValue(0); fixture.Row(page,0,4,-1,-60,0); fixture.Row(page,1,4,-1,40,0);
            Set(quote,"NetCost",-20); Assert(Capture()==null,"wrong settlement may not print");
            Set(quote,"NetCost",20); var other=offered.GetValue(0); Set(other,"ItemId",99u); offered.SetValue(other,0);
            Assert(Capture()==null,"wrong offered ID may not print");
        }));
        Test(prefix + "commit durably captures native terms before clearing the book", () =>
        {
            using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var c = asm.MainModule.Types.Single(t => t.Name == "DedicatedCargoTradeModule")
                    .Methods.Single(m => m.Name == "Commit").Body.Instructions;
                int capture = c.ToList().FindIndex(i => i.Operand is MethodReference m && m.Name == "CaptureReceiptTerms");
                int clear = c.ToList().FindIndex(i => i.Operand is MethodReference m && m.Name == "ClearQuote");
                Assert(capture >= 0 && capture < clear && c.Any(i => i.Operand is MethodReference m &&
                    m.Name == "Record" && m.Parameters.Count == 4), "original port/day/good/quantity/currency must survive a closed or different market and reconnect");
            }
        });
        Test(prefix + "terminal success stores the proven row before it forgets the pending request", () =>
        {
            using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var receive = asm.MainModule.Types.Single(t => t.Name == "DedicatedCargoTradeModule")
                    .Methods.Single(m => m.Name == "ReceiveReceipt");
                var calls = receive.Body.Instructions.Select(i => (i.Operand as MethodReference)?.Name).ToList();
                var confirmed = asm.MainModule.Types.Single(t => t.Name == "CargoTradeIntent")
                    .Methods.SingleOrDefault(m => m.Name == "FinishConfirmed");
                var steps = confirmed?.Body.Instructions.Select(i => (i.Operand as MethodReference)?.Name).ToList();
                Assert(calls.IndexOf("FinishConfirmed") >= 0 && steps != null && steps.IndexOf("Invoke") >= 0 &&
                    steps.IndexOf("Invoke") < steps.IndexOf("Resolve"),
                    "do not lose or duplicate a confirmed trade between presenting it and closing the durable intent");
            }
        });
        Test(prefix + "a reconnect recovers the exact bounded sale and rejects mismatched outcomes", () =>
        {
            string root = Path.Combine(dir, "receipt-sale");
            var scope = Guid.NewGuid(); var player = Guid.NewGuid(); var id = Guid.NewGuid(); var q = Guid.NewGuid();
            CargoTradeIntent Open() => CargoTradeIntent.Open(root, 1, scope, player, 7);
            var ids = new uint[] { 402, 403, 404 };
            var terms = CargoReceiptTerms.Create(8, "Île de l’Alchimiste", 17, 41, -3, 2, -10, ids);
            Assert(terms != null && Open().Record(id, q, -10, terms), "record the original sale for 10 across three units, not an imaginary unit price");
            ids[0] = 999;
            var recovered = Open();
            int projections = 0;
            bool Show(CargoReceiptTerms row)
            {
                projections++;
                Assert(row.Port == 8 && row.Day == 17 && row.PortName == "Île de l’Alchimiste" && row.Good == 41 &&
                    row.Quantity == -3 && row.Currency == 2, "identical original row after teardown and disk reopen");
                return true;
            }
            uint[] empty = Array.Empty<uint>(), sold = { 404, 402, 403 };
            Assert(!recovered.FinishConfirmed(Guid.NewGuid(), 8, -10, empty, sold, false, Show) &&
                !recovered.FinishConfirmed(id, 0, -10, empty, sold, false, Show) &&
                !recovered.FinishConfirmed(id, 8, -11, empty, sold, false, Show) &&
                !recovered.FinishConfirmed(id, 8, -10, empty, new uint[] { 401, 403, 404 }, false, Show) &&
                !recovered.FinishConfirmed(id, 8, -10, empty, new uint[] { 402, 402, 404 }, false, Show) &&
                !recovered.FinishConfirmed(id, 8, -10, sold, empty, false, Show) &&
                !recovered.FinishConfirmed(id, 8, -10, empty, sold, true, Show) && projections == 0 && Open().Pending,
                "wrong request, operation, total, IDs, direction or credit terms never earn a receipt");
            Assert(!CargoTradeIntent.Open(root, 1, scope, Guid.NewGuid(), 7).Pending &&
                !CargoTradeIntent.Open(root, 2, scope, player, 7).Pending &&
                !CargoTradeIntent.Open(root, 1, Guid.NewGuid(), player, 7).Pending, "no cross-player/slot/world reads");
            Assert(recovered.FinishConfirmed(id, 8, -10, empty, sold, false, Show) &&
                !Open().FinishConfirmed(id, 8, -10, empty, sold, false, Show) && projections == 1, "one accepted status then no duplicate");
        });
        Test(prefix + "display failure and a crash between display and close recover without another trade", () =>
        {
            string root = Path.Combine(dir, "receipt-crash");
            var scope = Guid.NewGuid(); var player = Guid.NewGuid(); var id = Guid.NewGuid();
            CargoTradeIntent Open() => CargoTradeIntent.Open(root, 0, scope, player, 99);
            var terms = CargoReceiptTerms.Create(1, "Dragon Cliffs", 4, 33, 2, 0, 0, Array.Empty<uint>());
            var granted = new uint[] { 281, 282 };
            Assert(Open().Record(id, Guid.NewGuid(), 0, terms), "free purchase is still a purchase");
            Assert(!Open().FinishConfirmed(id, 5, 0, granted, Array.Empty<uint>(), false, _ => false) && Open().Pending,
                "a failed durable presentation keeps status, not a resubmission");
            // Stand-in for the store's atomic snapshot+last-request write. Its persistence and native
            // restore have independent tests; inject a crash immediately after that success.
            Guid cursor = Guid.Empty; int count = 0;
            bool AppendOnce(Guid key) { if (cursor != key) { count++; cursor = key; } return true; }
            ExpectFailure(() => Open().FinishConfirmed(id, 5, 0, granted, Array.Empty<uint>(), false,
                _ => { AppendOnce(id); throw new IOException("injected crash before clearing intent"); }));
            Assert(Open().Pending && Open().FinishConfirmed(id, 5, 0, granted, Array.Empty<uint>(), false, _ => AppendOnce(id)) &&
                !Open().Pending && count == 1, "status for the persisted request closes it without duplicating a displayed receipt");
            var id2 = Guid.NewGuid();
            Assert(Open().Record(id2, Guid.NewGuid(), 0, terms) && Open().FinishConfirmed(id2, 6, 0, granted,
                Array.Empty<uint>(), false, _ => AppendOnce(id2)) && count == 2, "two different matching-looking trades are not collapsed");
        });
        Test(prefix + "rejected, payoff and pre-upgrade intents do not create a cargo row", () =>
        {
            string root = Path.Combine(dir, "receipt-legacy");
            var scope = Guid.NewGuid(); var player = Guid.NewGuid(); var old = Guid.NewGuid();
            string folder = Path.Combine(root, "SailwindCoop-CargoIntents", "3", player.ToString("N"));
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, scope.ToString("N") + ".dat");
            using (var w = new BinaryWriter(File.Create(file)))
            {
                w.Write(1); w.Write(scope.ToByteArray()); w.Write(player.ToByteArray()); w.Write(1UL);
                w.Write(old.ToByteArray()); w.Write(Guid.NewGuid().ToByteArray()); w.Write(200);
            }
            CargoTradeIntent Open() => CargoTradeIntent.Open(root, 3, scope, player, 1);
            Assert(Open().Presentation == null && Open().FinishConfirmed(old, 99, 200, new uint[] { 9 },
                Array.Empty<uint>(), false, _ => throw new Exception("legacy cannot invent the port/good/day")), "actual 80-byte V1");
            var id = Guid.NewGuid();
            Assert(Open().Record(id, Guid.NewGuid(), 5) && Open().FinishConfirmed(id, 10, 5, Array.Empty<uint>(),
                Array.Empty<uint>(), true, _ => throw new Exception("repaying a crate is not a trade")), "legacy/no-display confirmations close normally");
            id = Guid.NewGuid();
            Assert(Open().Record(id, Guid.NewGuid(), 5, CargoReceiptTerms.Create(0, "Gold Rock", 1, 21, 1, 0, 5, Array.Empty<uint>())) &&
                Open().Resolve(id) && new FileInfo(file).Length == 80 && !Open().Pending, "negative terminal result clears; no presentation callback or incompatible idle file");
        });
        Test(prefix + "unavailable display retries on status ticks then releases the next checkout", () =>
        {
            string root = Path.Combine(dir, "receipt-unavailable");
            var scope = Guid.NewGuid(); var player = Guid.NewGuid(); var id = Guid.NewGuid();
            CargoTradeIntent Open() => CargoTradeIntent.Open(root, 1, scope, player, 35);
            var terms = CargoReceiptTerms.Create(3, "Fort Aestrin", 9, 21, 1, 0, 7, Array.Empty<uint>());
            Assert(Open().Record(id, Guid.NewGuid(), 7, terms), "trade already sent and confirmed on server");
            var policy = new CargoReceiptRetry(); int writes = 0; bool unavailable = false;
            bool Status(float time, bool available) => Open().FinishConfirmed(id, 88, 7, new uint[] { 117 }, Array.Empty<uint>(), false,
                t => policy.Complete(id, time, () => { writes++; return available; }, out unavailable));
            // No GUI or corrupt/read-only book => false; never send another economic operation to fix display.
            Assert(!Status(0, false) && !Status(0.1f, false) && writes == 1 && !unavailable &&
                !Status(3, false) && !Status(3.2f, false) && writes == 2 && Open().Pending, "burst duplicates are not new attempts");
            Assert(Status(6, false) && unavailable && writes == 3 && !Open().Pending &&
                !Status(7, false) && writes == 3, "known financial success closes with explicit missing-receipt outcome");
            id = Guid.NewGuid();
            Assert(Open().Record(id, Guid.NewGuid(), 7, terms) && !Status(8, false) && !unavailable &&
                Status(11, true) && !unavailable && writes == 5 && !Open().Pending, "a new purchase is immediately eligible; transient loss recovers");
        });
        Test(prefix + "damaged cosmetic bytes do not block settlement or fabricate a plausible wrong port/day", () =>
        {
            string root = Path.Combine(dir, "receipt-damaged-terms");
            var scope = Guid.NewGuid(); var player = Guid.NewGuid(); var id = Guid.NewGuid();
            CargoTradeIntent Open() => CargoTradeIntent.Open(root, 2, scope, player, 3);
            var terms = CargoReceiptTerms.Create(3, "Fort Aestrin", 9, 21, 1, 0, 7, Array.Empty<uint>());
            Assert(Open().Record(id, Guid.NewGuid(), 7, terms), "durable original request");
            var file = Path.Combine(root, "SailwindCoop-CargoIntents", "2", player.ToString("N"), scope.ToString("N") + ".dat");
            var bytes = File.ReadAllBytes(file);
            bytes[86] ^= 1; // 80 byte economic header + 2 byte bounded length + 4 byte port => day
            File.WriteAllBytes(file, bytes);
            var recovered = Open();
            Assert(recovered.Pending && recovered.LostPresentation && recovered.Presentation == null &&
                recovered.FinishConfirmed(id, 17, 7, new uint[] { 171 }, Array.Empty<uint>(), false,
                    _ => throw new Exception("do not print corrupt terms")), "scope/request intact; only cosmetic data is rejected");
            Assert(Open().Record(Guid.NewGuid(), Guid.NewGuid(), 7, terms), "a new transaction is no longer blocked");
        });
        Test(prefix + "only single-good, unfinanced, correctly quoted native or pilot trades have exact receipt terms", () => WithRuntimeAssembly(p =>
        {
            Type Req(string name) => p.GetType("SailwindCoop.Net." + name, true);
            void Field(object o, string name, object value) => o.GetType().GetField(name).SetValue(o, value);
            var request = Activator.CreateInstance(Req("CargoTradeQuoteRequestMsg"));
            var quote = Activator.CreateInstance(Req("CargoTradeQuoteMsg"));
            var buy = Activator.CreateInstance(Req("CargoBuyLine"));
            var buys = Array.CreateInstance(buy.GetType(), 1);
            Field(buy, "Good", 32); Field(buy, "Quantity", (ushort)3); buys.SetValue(buy, 0);
            var id = Guid.NewGuid();
            Field(request, "RequestId", id); Field(request, "PortId", 2);
            Field(request, "Currency", (byte)3); Field(request, "Buys", buys);
            Field(quote, "RequestId", id); Field(quote, "QuoteId", Guid.NewGuid()); Field(quote, "NetCost", 16);
            var method = p.GetType("SailwindCoop.Runtime.CargoScribeProjection").GetMethod("Describe", BindingFlags.NonPublic | BindingFlags.Static);
            object Capture() => method.Invoke(null, new object[] { request, quote, 2, "Gold Rock", 87, 32 });
            var ordinary = Capture();
            Assert(ordinary != null && (int)ordinary.GetType().GetField("Quantity", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(ordinary) == 3,
                "three identical goods keep exact server total: no guessed per-unit division");
            Field(request, "Borrow", true); Assert(Capture() == null, "loan downpayment is not merchandise gross");
            Field(request, "Borrow", false); Field(quote, "Detail", "Repays cargo credit of 20 local coins.");
            Assert(Capture() == null, "cannot use credit-adjusted net as cargo value");
            Field(quote, "Detail", ""); Field(request, "PayoffItemId", 99u);
            Assert(Capture() == null, "standalone payoff is not a cargo purchase");
            Field(request, "PayoffItemId", 0u); Field(quote, "RequestId", Guid.NewGuid());
            Assert(Capture() == null, "a later selection cannot be attributed to an earlier quote");
        }));
        Test(prefix + "credit-adjusted sales explain the absent printed receipt exactly once", () => WithRuntimeAssembly(p =>
        {
            using (var asm = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath()))
            {
                var receive = asm.MainModule.Types.Single(x => x.Name == "DedicatedCargoTradeModule")
                    .Methods.Single(x => x.Name == "ReceiveReceipt");
                var calls = receive.Body.Instructions.Select(i => (i.Operand as MethodReference)?.Name).ToList();
                Assert(calls.IndexOf("ConfirmedTradeNotice") > calls.IndexOf("FinishConfirmed") &&
                    calls.LastIndexOf("Notify") > calls.IndexOf("ConfirmedTradeNotice"),
                    "confirmed financed sales must visibly distinguish the server receipt from a missing printed one");
            }
            const string detail = "Repays cargo credit of 8499 local coins.";
            var saleIds = new uint[] { 402, 403 }; var none = Array.Empty<uint>();
            var receiptType = p.GetType("SailwindCoop.Net.CargoTradeReceiptMsg", true);
            var msg = Activator.CreateInstance(receiptType);
            var notice = p.GetType("SailwindCoop.Runtime.DedicatedCargoTradeModule", true)
                .GetMethod("ConfirmedTradeNotice", BindingFlags.Static | BindingFlags.NonPublic);
            string Notice(uint[] granted, uint[] sold, string explanation, bool captured, bool lost)
            {
                receiptType.GetField("GrantedIds").SetValue(msg, granted); receiptType.GetField("SoldIds").SetValue(msg, sold);
                receiptType.GetField("Detail").SetValue(msg, explanation);
                return (string)notice.Invoke(null, new object[] { msg, captured, lost });
            }
            var root = Path.Combine(dir, "credit-receipt-notice"); var world = Guid.NewGuid(); var owner = Guid.NewGuid();
            CargoTradeIntent Open() => CargoTradeIntent.Open(root, 1, world, owner, 1);
            // Both a mixed sale and two financed crates return one adjusted net, not individual gross prices.
            foreach (var total in new[] { -5501, -9580 })
            {
                var id = Guid.NewGuid();
                Assert(Open().Record(id, Guid.NewGuid(), total) && Open().FinishConfirmed(id, 17, total,
                    none, saleIds, true, _ => throw new Exception("do not print a net wallet change as a cargo price")) &&
                    !Open().FinishConfirmed(id, 17, total, none, saleIds, true, _ => false), "settles only once on status/duplicate");
                string message = Notice(none, saleIds, total == -5501 ? detail : "Repays cargo credit of 4420 local coins.", false, false);
                Assert(message.StartsWith("Trade confirmed.", StringComparison.Ordinal) && message.Contains("No printed receipt"),
                    "the successful sale must explicitly explain the missing printed check");
            }
            Assert(Notice(none, none, detail, false, false) == "Loan repaid. Your crate is still sealed." &&
                Notice(none, saleIds, "", true, false) == "Trade confirmed by the server." &&
                Notice(none, saleIds, "", true, true).Contains("could not be saved") &&
                Notice(new uint[] { 920 }, none, "", false, false).Contains("No printed receipt"),
                "payoff, an ordinary itemized sale, failed book storage and a legacy purchase have distinct notices");
        }));
        Test(prefix + "native CloseUI preserves selected market, AddTransaction reads it and Print settles the draft", () =>
        {
            string file = Path.Combine(ResolveGameRootDir(FindRepoRoot()), "Sailwind_Data", "Managed", "Assembly-CSharp.dll");
            using (var game = AssemblyDefinition.ReadAssembly(file))
            {
                MethodDefinition Native(string t, string n) => game.MainModule.Types.Single(x => x.Name == t).Methods.Single(m => m.Name == n);
                bool Calls(MethodDefinition m, string n) => m.Body.Instructions.Any(i => i.Operand is MethodReference c && c.Name == n);
                var close = Native("EconomyUI", "CloseUI"); var add = Native("EconomyUIReceiptScribe", "AddTransaction");
                Assert(!close.Body.Instructions.Any(i => i.OpCode.Code == Mono.Cecil.Cil.Code.Stfld && i.Operand is FieldReference f && f.Name == "currentIsland") &&
                    Calls(add, "GetCurrentPortName") && Calls(Native("EconomyUIReceiptScribe", "RequestCurrentReceipt"), "SendCurrentReceipt") &&
                    Calls(Native("EconomyUIReceiptScribe", "SendCurrentReceipt"), "ReceiveReceipt"), "native 1.0.7 book ABI changed");
            }
        });

        Test(prefix + "native closed-book grouping, per-good currency and direction, exact bulk total", () => WithRuntimeAssembly(p =>
        {
            var h = new CargoNativeReceiptTest(p);
            var draft = h.Apply(null, 32, 2, 10, 1, 5, 6); // current market read from a closed book
            draft = h.Apply(draft, 32, 3, 19, 1, 5, 6);
            draft = h.Apply(draft, 32, -2, -7, 1, 5, 6);
            draft = h.Apply(draft, 32, 1, 4, 2, 5, 6);
            h.Row(draft, 0, 32, 5, 29, 1); h.Row(draft, 1, 32, -2, 7, 1); h.Row(draft, 2, 32, 1, 4, 2);
            Assert((string)h.Field(draft, "portName") == "Aestrin" && (int)h.Field(draft, "day") == 6 &&
                h.Printed.GetValue(0) == null, "original-day native unprinted draft awaiting Get receipt");
        }));
        Test(prefix + "changed or missing port, changed day and an incompatible draft preserve the other book", () => WithRuntimeAssembly(p =>
        {
            var h = new CargoNativeReceiptTest(p);
            var foreignDraft = h.Apply(null, 9, 1, 7, 0, 5, 6);
            foreach (var route in new[] { new[] { 8, 6 }, new[] { -1, 6 }, new[] { 5, 7 } })
            {
                var same = h.Apply(foreignDraft, 32, 3, 10, 1, route[0], route[1]);
                Assert(ReferenceEquals(same, foreignDraft), "must not replace/move the other live draft");
                h.Row(h.Printed.GetValue(0), 0, 32, 3, 10, 1); h.Row(foreignDraft, 0, 9, 1, 7, 0);
                Assert((string)h.Field(h.Printed.GetValue(0), "portName") == "Aestrin" &&
                    (int)h.Field(h.Printed.GetValue(0), "day") == 6, "late receipt must not name the live market/day");
            }
            foreignDraft.GetType().GetField("portName").SetValue(foreignDraft, "Other port");
            Assert(ReferenceEquals(foreignDraft, h.Apply(foreignDraft, 32, 3, 10, 1, 5, 6)) &&
                (string)h.Field(foreignDraft, "portName") == "Other port", "foreign draft survives even if UI selection is back at original port");
        }));
        Test(prefix + "native 12-line rollover and signed total overflow never invent a price", () => WithRuntimeAssembly(p =>
        {
            var h = new CargoNativeReceiptTest(p);
            object draft = null;
            for (int good = 1; good <= 12; good++) draft = h.Apply(draft, good, 1, 1, 0, 5, 6);
            Assert(h.Printed.GetValue(0) == null, "the native draft is twelve lines");
            var next = h.Apply(draft, 13, 1, int.MaxValue, 0, 5, 6);
            Assert(ReferenceEquals(draft, h.Printed.GetValue(0)), "native full page is printed first");
            h.Row(next, 0, 13, 1, int.MaxValue, 0);
            var after = h.Apply(next, 13, 1, 5, 0, 5, 6);
            h.Row(after, 0, 13, 1, 5, 0); h.Row(h.Printed.GetValue(0), 0, 13, 1, int.MaxValue, 0);
            Assert(ReferenceEquals(draft, h.Printed.GetValue(1)), "unrepresentable gross totals roll rather than overflow");
        }));
    }

    // TradeReceipt is the installed game's data-only class; no Unity scene or profile is opened.
    private sealed class CargoNativeReceiptTest
    {
        private readonly MethodInfo _terms, _apply;
        internal readonly Array Printed;
        internal CargoNativeReceiptTest(Assembly p)
        {
            const BindingFlags bindings = BindingFlags.Static | BindingFlags.NonPublic;
            _terms = p.GetType("SailwindCoop.Sync.CargoReceiptTerms", true).GetMethod("Create", bindings);
            _apply = p.GetType("SailwindCoop.Runtime.CargoScribeProjection", true).GetMethod("Apply", bindings);
            Printed = Array.CreateInstance(_apply.GetParameters()[1].ParameterType, 12);
        }
        internal object Field(object r, string field) => r.GetType().GetField(field).GetValue(r);
        internal void Row(object r, int line, int good, int amount, int total, int currency)
        {
            int Get(string n) => ((int[])Field(r, n))[line];
            Assert(Get("goods") == good && Get("tradeAmounts") == amount && Get("tradeTotals") == total &&
                Get("tradeCurrencies") == currency, "incorrect native receipt at line " + line);
        }
        internal object Apply(object draft, int good, int quantity, int cost, int currency, int currentPort, int currentDay)
        {
            uint[] offered = Enumerable.Range(1, Math.Max(0, -quantity)).Select(i => (uint)i).ToArray();
            object terms = _terms.Invoke(null, new object[] { 5, "Aestrin", 6, good, quantity, currency, cost, offered });
            return _apply.Invoke(null, new[] { Printed, draft, terms, cost, currentPort, currentDay });
        }
    }
}
