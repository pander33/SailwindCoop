using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using Mono.Cecil;

internal static partial class Program
{
    private static void RunPrintedReceiptTests(string root)
    {

        void Case(string title, Action<ReceiptFixture> action) => Test("Printed receipts: " + title, () =>
            WithRuntimeAssembly(a => action(new ReceiptFixture(a, Path.Combine(root, Guid.NewGuid().ToString("N").Substring(0,8))))));
        Case("native receipt list survives cold open, duplicates and twelve-entry rollover", f =>
        {
            var book = f.Open();
            var uiType = f.RowType.Assembly.GetType("TradeReceiptsUI", true);
            var ui = FormatterServices.GetUninitializedObject(uiType);
            var list = Array.CreateInstance(f.RowType, 12);
            uiType.GetMethod("LoadData").Invoke(ui, new object[]{list});
            foreach (int d in Enumerable.Range(1,13).Concat(new[]{13}))
            {
                object row=f.Receipt(d);
                uiType.GetMethod("ReceiveReceipt").Invoke(ui,new[]{row});
                f.ApplyNativePrint(book,ui,row,false);
                f.RowType.GetField("day").SetValue(row,999);
            }
            var restored=f.Rows(f.Open());
            Assert(restored.Length==12 && f.Day(restored,0)==13 && f.Day(restored,1)==13 &&
                f.Day(restored,11)==3,"real native push event lost, shared source, duplicate collapsed or wrong cap");
            var cold=f.ColdRows(f.Open());
            uiType.GetMethod("LoadData").Invoke(ui,new object[]{cold});
            Assert(f.Day((Array)uiType.GetMethod("GetData").Invoke(ui,null),11)==3,"cold game load lost history");
        });
        Case("scope includes exact world string, epoch, player and local profile slot", f =>
        {
            var book=f.Open();
            f.Call(book,"Printed",f.Receipt(42),false);
            foreach(var other in new[]{f.Open(world:"sea "),f.Open(epoch:2),f.Open(player:Guid.NewGuid()),f.Open(slot:1)})
                Assert(f.Rows(other).GetValue(0)==null,"foreign receipt");
        });
        Case("bound import can seed once, empty and stale seed do not replace a real print", f =>
        {
            var imported=Array.CreateInstance(f.RowType,12); imported.SetValue(f.Receipt(2),0);
            var book=f.Open(); f.Call(book,"Seed",imported); f.Call(book,"SaveSeed");
            book=f.Open(); f.Call(book,"Printed",f.Receipt(4),false);
            f.Call(book,"Seed",imported); f.Call(book,"Seed",Array.CreateInstance(f.RowType,12)); f.Call(book,"SaveSeed");
            var rows=f.Rows(f.Open());
            Assert(f.Day(rows,0)==4 && f.Day(rows,1)==2,"import/bootstrap replaced a newer scoped list");
        });
        Case("torn primary recovers backup, total corruption stays untouched", f =>
        {
            var book=f.Open(); f.Call(book,"Printed",f.Receipt(1),false); f.Call(book,"Printed",f.Receipt(2),false);
            var path=Directory.GetFiles(f.Root,"*.dat",SearchOption.AllDirectories).Single();
            File.WriteAllBytes(path,new byte[]{42});
            Assert(f.Day(f.Rows(f.Open()),0)==1,"backup not recovered");
            File.WriteAllBytes(path+".bak",new byte[]{7});
            ExpectFailure(()=>f.Open());
            Assert(File.ReadAllBytes(path).SequenceEqual(new byte[]{42}) &&
                File.ReadAllBytes(path+".bak").SequenceEqual(new byte[]{7}),"bad files replaced");
        });
        Case("temporary primary sharing violation retains the latest print and queued native events", f =>
        {
            var book=f.Open();
            f.Call(book,"Printed",f.Receipt(11),false);
            f.Call(book,"Printed",f.Receipt(22),false);
            string path=Directory.GetFiles(f.Root,"*.dat",SearchOption.AllDirectories).Single();
            byte[] goodPrimary=File.ReadAllBytes(path);
            object delayed;
            using(var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                delayed=f.Open();
                Assert(f.Rows(delayed).GetValue(0)==null,"unavailable primary is not an authoritative older backup");
                var ui=f.UI(Array.CreateInstance(f.RowType,12));
                var row=f.Receipt(33);
                f.Print(ui,row);
                ExpectFailure(()=>f.ApplyNativePrint(delayed,ui,row,false));
                Assert(f.Day((Array)ui.GetType().GetMethod("GetData").Invoke(ui,null),0)==33,
                    "failed write must leave live native receipt visible");
            }
            Assert(goodPrimary.SequenceEqual(File.ReadAllBytes(path)),"busy read must not change any committed bytes");
            f.Call(delayed,"SaveSeed"); f.Call(delayed,"SaveSeed");
            var rows=f.ColdRows(f.Open());
            Assert(f.Day(rows,0)==33 && f.Day(rows,1)==22 && f.Day(rows,2)==11 && rows.GetValue(3)==null,
                "recover latest primary before merging queued native prints exactly once");
        });
        Case("temporary primary-only interruption and bounded duplicate-looking native prints", f =>
        {
            f.Call(f.Open(),"Printed",f.Receipt(1),false);
            string path=Directory.GetFiles(f.Root,"*.dat",SearchOption.AllDirectories).Single();
            Assert(!File.Exists(path+".bak"),"first write is primary only");
            object delayed;
            using(var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                delayed=f.Open();
                Assert(f.Rows(delayed).GetValue(0)==null,"do not adopt provisional rows");
                // Each represents its own real native print, even identical-looking rows.
                foreach(int d in Enumerable.Range(2,13).Concat(new[]{14}))
                    ExpectFailure(()=>f.Call(delayed,"Printed",f.Receipt(d),false));
            }
            f.Call(delayed,"SaveSeed"); f.Call(delayed,"SaveSeed");
            var rows=f.ColdRows(f.Open());
            Assert(rows.Length==12 && f.Day(rows,0)==14 && f.Day(rows,1)==14 && f.Day(rows,11)==4,
                "deferred native events preserve the original order, repeats and twelve-print bound");
        });
        Case("temporary sharing interruption retains prior committed projection marker and does not settle without a book", f =>
        {
            var book=f.Open(); var previous=Guid.NewGuid(); var next=Guid.NewGuid(); int builds=0;
            var projection=f.Projector((rows,draft)=>{builds++;return f.Receipt(7);});
            Assert(f.Project(book,previous,null,projection) && builds==1,"prior projection commit");
            string path=Directory.GetFiles(f.Root,"*.dat",SearchOption.AllDirectories).Single();
            object delayed;
            using(var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                delayed=f.Open();
                ExpectFailure(()=>f.Project(delayed,previous,null,projection));
                ExpectFailure(()=>f.Project(delayed,next,null,projection));
                ExpectFailure(()=>f.Call(delayed,"Printed",f.Receipt(8),false));
                Assert(builds==1,"no projection or settlement may run against an unknown base");
            }
            f.Call(delayed,"SaveSeed");
            Assert(!f.Project(delayed,previous,f.Draft(delayed),projection) && builds==1 && f.Day(f.Draft(delayed))==7,
                "recover exactly the prior cursor and draft, not a duplicate projection");
            Assert(f.Project(delayed,next,f.Draft(delayed),projection) && builds==2 && !f.Project(f.Open(),next,null,projection),
                "fresh projection after recovery is durable once");
            Assert(f.Day(f.Rows(f.Open()),0)==8,"outstanding native print survives deferred projection");
        });
        Case("temporary read failure preserves scoped import isolation and permits retry on departure", f =>
        {
            f.Call(f.Open(),"Printed",f.Receipt(11),false);
            string path=Directory.GetFiles(f.Root,"*.dat",SearchOption.AllDirectories).Single();
            object delayed;
            using(var reader=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.None))
            {
                delayed=f.Open();
                // A failed provisional join may have a bound import but must not publish it.
                var imported=Array.CreateInstance(f.RowType,12); imported.SetValue(f.Receipt(99),0);
                f.Call(delayed,"Seed",imported);
                var overlay=(Array)f.Call(delayed,"OverlayRows",imported);
                Assert(ReferenceEquals(overlay,imported),"unknown store may not overlay an authenticated live/owner list");
                f.Call(delayed,"Depart");
                // The second join reaches publication while the existing primary is still busy.
                // A genuine native print is retained; departure warns by throwing if it is still unsaved.
                ExpectFailure(()=>f.Call(delayed,"SaveSeed"));
                ExpectFailure(()=>f.Call(delayed,"Printed",f.Receipt(22),false));
                ExpectFailure(()=>f.Call(delayed,"Depart"));
            }
            f.Call(delayed,"SaveSeed"); f.Call(delayed,"Depart"); // same-profile in-place recovery
            var rows=f.ColdRows(f.Open());
            Assert(f.Day(rows,0)==22 && f.Day(rows,1)==11 && rows.GetValue(2)==null,
                "neither abandoned seed nor duplicate print may escape to the recovered file");
        });
        Test("Printed receipts: hosted slot export recovers rows after transient interruption and preserves source if still unavailable", () =>
            WithVanillaSaveTypes((asm, save) =>
        {
            string sub = Path.Combine(root, Guid.NewGuid().ToString("N").Substring(0,8));
            var receipt = new ReceiptFixture(asm, sub);
            using var hosted = new HostedSlotFixture(asm, save, Path.Combine(sub, "hosted"));
            var book = receipt.Open();
            receipt.Call(book, "Printed", receipt.Receipt(10), false);
            receipt.Call(book, "Printed", receipt.Receipt(20), false);
            string path = Directory.GetFiles(sub, "*.dat", SearchOption.AllDirectories)
                .Single(x => x.Contains("SailwindCoop-Receipts"));
            byte[] goodPrimary = File.ReadAllBytes(path);
            Array Rows(int day)
            {
                var rows = Array.CreateInstance(receipt.RowType, 12);
                rows.SetValue(receipt.Receipt(day), 0);
                return rows;
            }
            // Native slot initially knows only its old pre-host receipt. The deferred
            // cold load has a stale (but nonempty) owner's journal view of another day.
            var source = hosted.ReadSlot();
            save.GetField("tradeReceipts").SetValue(source, Rows(1));
            byte[] sourceBytes;
            using (var stream = new MemoryStream())
            {
                new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Serialize(stream, source);
                sourceBytes = stream.ToArray();
            }
            var overlayType = asm.GetType("SailwindCoop.Sync.LiveSceneExportOverlay", true);
            var exporter = asm.GetType("SailwindCoop.Sync.WorldPackExporter", true);
            var session = asm.GetType("SailwindCoop.Runtime.DedicatedClientSession", true);
            var capture = session.GetMethod("CaptureScopedTradeReceiptRowsForSave", AnyMember);
            Array Export(object deferred, Array live)
            {
                // In the old product CapturePersonal simply uses GetData. The new
                // scoped capture uses the same helper as the real final export.
                var rows = capture == null ? live : (Array)capture.Invoke(null, new object[] { deferred, live });
                var overlay = Activator.CreateInstance(overlayType);
                overlayType.GetField("TradeReceipts").SetValue(overlay, rows);
                byte[] built = (byte[])exporter.GetMethod("BuildHostedSave", AnyMember)
                    .Invoke(null, new[] { hosted.View(), hosted.Owner, null, sourceBytes, overlay });
                object container = exporter.GetMethod("ReadTrustedLocalSave", AnyMember).Invoke(null, new object[] { built });
                return (Array)save.GetField("tradeReceipts").GetValue(container);
            }
            object delayed;
            Array native;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                delayed = receipt.Open();
                native = receipt.ColdRows(delayed, Rows(7));
                ExpectFailure(() => receipt.Call(delayed, "SaveSeed")); // publication retry still blocked
            }
            // The transient lock cleared, but no receipt window or native print was opened.
            Array exported = Export(delayed, native); // exact hosted save exporter, before Depart
            receipt.Call(delayed, "Depart");
            Assert(receipt.Day(receipt.Rows(delayed), 0) == 20, "the newer scoped rows really exist");
            Assert(receipt.Day(exported, 0) == 20 && receipt.Day(exported, 1) == 10,
                "Save and stop lost the latest durable receipt rows before slot publication");

            // A permanently unavailable cosmetic book cannot block the stop or overwrite
            // the already reviewed source with an unverified stale list.
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                var unresolved = receipt.Open();
                var unavailable = Export(unresolved, receipt.ColdRows(unresolved, Rows(7)));
                Assert(receipt.Day(unavailable, 0) == 1, "unresolved receipt scope must preserve the prior native slot");
            }
            Assert(File.ReadAllBytes(path).SequenceEqual(goodPrimary), "export must not rewrite healthy receipt data");

            // A real native print may be queued while the read was deferred. The
            // final export resolves the base, prepends it once, and publishes both.
            object queued;
            using (File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                queued = receipt.Open();
                ExpectFailure(() => receipt.Call(queued, "Printed", receipt.Receipt(30), false));
            }
            var withQueued = Export(queued, Rows(30));
            receipt.Call(queued, "Depart");
            Assert(receipt.Day(withQueued, 0) == 30 && receipt.Day(withQueued, 1) == 20 &&
                receipt.Day(withQueued, 2) == 10 && withQueued.GetValue(3) == null,
                "queued native print must reach the slot once, in newest-first order");
            var persisted = receipt.Rows(receipt.Open());
            Assert(receipt.Day(persisted, 0) == 30 && receipt.Day(persisted, 1) == 20 && persisted.GetValue(3) == null,
                "final capture and departure must not double-print");
            // The real slot Stage calls CaptureFromLiveSceneCore, and the final-only
            // capture branch uses the published/session-bound adapter tested above.
            using var cecil = AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var merger = cecil.MainModule.GetType("SailwindCoop.Sync.LiveSceneSaveMerger");
            var core = merger.Methods.Single(m => m.Name == "CaptureFromLiveSceneCore");
            var instruction = core.Body.Instructions.Single(i => i.Operand is MethodReference mr && mr.Name == "CapturePersonal");
            Assert(instruction.Previous.OpCode.Code == Mono.Cecil.Cil.Code.Ldc_I4_1,
                "final slot export must explicitly request the scoped recovery cut");
            Assert(merger.Methods.Concat(merger.NestedTypes.SelectMany(t => t.Methods)).Any(m => m.HasBody &&
                m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CaptureTradeReceiptRowsForSave")),
                "native live capture must use the scoped book rather than a stale UI");
            var client = cecil.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var scopeGate = client.Methods.Single(m => m.Name == "CaptureTradeReceiptRowsForSave");
            Assert(scopeGate.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "CurrentReceiptBook") &&
                scopeGate.Body.Instructions.Any(i => i.Operand is FieldReference fr && fr.Name == "_confirmedReceiptTicket"),
                "owner export must respect the current auth scope and confirmed ticket");
        }));
        Case("wider modded owner source and live list retain every slot after twelve", f =>
        {
            var book=f.Open(); var wide=Array.CreateInstance(f.RowType,14);
            wide.SetValue(f.Receipt(42),0); wide.SetValue(f.Receipt(13),12); wide.SetValue(f.Receipt(14),13);
            f.Call(book,"Seed",wide); f.Call(book,"SaveSeed");
            var cold=f.ColdRows(book,wide);
            Assert(cold.Length==14 && f.Day(cold,12)==13 && f.Day(cold,13)==14,"owner cold source was shrunk");
            var ui=f.UI(wide); var next=f.Receipt(77);
            f.Print(ui,next); f.ApplyNativePrint(book,ui,next,false);
            var active=(Array)ui.GetType().GetMethod("GetData").Invoke(ui,null);
            Assert(active.Length==14 && f.Day(active,13)==13 && f.Day(active,0)==77,"native modded list was shrunk");
        });
        Case("failed join cannot seed the next Start new or create a receipt file", f =>
        {
            var book=f.Open(); var imported=Array.CreateInstance(f.RowType,12);
            imported.SetValue(f.Receipt(8),0); f.Call(book,"Seed",imported); f.Call(book,"Depart");
            Assert(f.Rows(book).GetValue(0)==null && f.Rows(f.Open()).GetValue(0)==null &&
                !Directory.Exists(f.Root),"unpublished import escaped its join");
        });
        Case("server projection writes its draft and one marker together; native print retires the draft atomically", f =>
        {
            var book=f.Open(); var request=Guid.NewGuid(); int changes=0;
            var make=f.Projector((rows,draft)=>{ changes++; return f.Receipt(9); });
            Assert(f.Project(book,request,null,make),"first presentation not acknowledged");
            book=f.Open();
            Assert(!f.Project(book,request,null,make) && changes==1 && f.Day(f.Draft(book))==9,"duplicate or lost draft");
            var native=f.UI(f.Rows(book)); var row=f.Draft(book);
            f.Print(native,row); f.ApplyNativePrint(book,native,row,true);
            book=f.Open();
            Assert(f.Draft(book)==null && f.Day(f.Rows(book),0)==9 && f.Rows(book).GetValue(1)==null &&
                !f.Project(book,request,null,make) && changes==1,"printed draft resurrected on crash/retry");
        });
        Case("off-port printed projection does not capture an unrelated native draft; current draft updates and discard", f =>
        {
            var book=f.Open(); var own=f.Receipt(12);
            var project=f.Projector((rows,draft)=>{ rows.SetValue(f.Receipt(11),0); return draft; });
            Assert(f.Project(book,Guid.NewGuid(),own,project) && f.Draft(f.Open())==null &&
                f.Day(f.Rows(f.Open()),0)==11 && f.Day(own)==12,"unrelated draft escaped");
            Assert(f.Project(book,Guid.NewGuid(),null,f.Projector((rows,draft)=>f.Receipt(7))),"tracked draft missing");
            f.Call(book,"TrackDraft",f.Receipt(8)); Assert(f.Day(f.Draft(f.Open()))==8,"native additions to tracked draft lost");
            f.Call(book,"Printed",f.Receipt(9),false); Assert(f.Day(f.Draft(f.Open()))==8,"foreign print consumed draft");
            f.Call(book,"TrackDraft",f.Receipt(-1)); Assert(f.Draft(f.Open())==null,"native port/day discard resurrected");
        });
        Case("view refuses only malformed or unavailable receipt; modded good from installed catalog is supported", f =>
        {
            var book=f.Open(); var mod=f.Receipt(5); var bad=f.Receipt(4);
            ((int[])f.RowType.GetField("goods").GetValue(mod))[0]=831;
            ((int[])f.RowType.GetField("tradeCurrencies").GetValue(bad))[0]=4;
            f.Call(book,"Printed",mod,false); f.Call(book,"Printed",bad,false);
            var rows=f.ColdRows(f.Open()); var valid=rows.GetValue(1);
            Assert(!f.CanShow(rows.GetValue(0),i=>true) && !f.CanShow(valid,i=>false) &&
                !f.CanShow(valid,i=>throw new IndexOutOfRangeException()) &&
                f.CanShow(valid,i=>i==831) && f.Day(valid)==5,"unsafe native renderer or lost valid neighbor");
        });
        Case("durable projection succeeds once even when real-time UI presentation throws", f =>
        {
            var book=f.Open(); var request=Guid.NewGuid(); int builds=0;
            var project=f.Projector((rows,draft)=>{builds++;return f.Receipt(31);});
            Assert(f.CommitAndPresent(book,request,project,_=>throw new InvalidOperationException("closed window"),out var first) && first,
                "UI failure kept a financially settled intent pending");
            book=f.Open(); Assert(f.Day(f.Draft(book))==31 &&
                f.CommitAndPresent(book,request,project,_=>{},out first) && !first && builds==1,"lost durable data or replayed line");
        });
        Case("failed projection I/O does not advance replay marker; native failed print survives a retry", f =>
        {
            var book=f.Open(); Directory.CreateDirectory(f.Root);
            string folder=Path.Combine(f.Root,"SailwindCoop-Receipts"); File.WriteAllText(folder,"busy");
            var req=Guid.NewGuid(); int n=0;
            var project=f.Projector((rows,draft)=>{ n++; return f.Receipt(7); });
            ExpectFailure(()=>f.Project(book,req,null,project));
            Assert(f.Draft(book)==null && f.Rows(book).GetValue(0)==null,"failed commit published display");
            ExpectFailure(()=>f.Call(book,"Printed",f.Receipt(6),false));
            File.Delete(folder); f.Call(book,"SaveSeed");
            Assert(f.Day(f.Rows(f.Open()),0)==6 && f.Project(book,req,null,project) &&
                !f.Project(f.Open(),req,null,project) && n==2,"failed write lost a native print or duplicated a confirmed line");
        });
        Case("scope inside the file is checked even when valid bytes are copied under another player's path", f =>
        {
            f.Call(f.Open(),"Printed",f.Receipt(17),false);
            var second=Guid.NewGuid(); f.Call(f.Open(player:second),"Printed",f.Receipt(99),false);
            var files=Directory.GetFiles(f.Root,"*.dat",SearchOption.AllDirectories);
            var original=File.ReadAllBytes(files[0]); File.Copy(files[1],files[0],true);
            ExpectFailure(()=>{f.Open();f.Open(player:second);});
            Assert(!original.SequenceEqual(File.ReadAllBytes(files[0])),"test did not swap exact valid frames");
        });
        Test("Printed receipts: scoped bootstrap, publish and native hooks are wired in distribution", () =>
        {
            using var dll=AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var types=dll.MainModule.Types.ToDictionary(t=>t.Name,t=>t);
            bool Calls(string type,string method,string target)=>types.TryGetValue(type,out var t) &&
                t.Methods.Where(m=>m.Name==method&&m.HasBody).Any(m=>m.Body.Instructions.Any(i=>i.Operand is MethodReference r && r.Name==target));
            Assert(Calls("ClientBootstrapSynthesizer","OnJoinBootstrapEnd","PrepareReceiptBook") &&
                Calls("ClientBootstrapSynthesizer","CompleteJoinSaveBytes","RestoreCold") &&
                Calls("DedicatedClientSession","TryCompleteCatchUp","PublishTradeReceipts") &&
                Calls("DedicatedClientSession","FinishScopedGrant","PublishTradeReceipts") &&
                Calls("DedicatedClientSession","FinishScopedRefresh","PublishTradeReceipts") &&
                Calls("DedicatedClientSession","CompletePublishedLegacyGuestPersonalSource","ConfirmTradeReceipts") &&
                Calls("PrintedReceiptPatches","BeforeShow","CanShow") &&
                Calls("PrintedReceiptPatches","AfterPrint","OnNativeReceiptPrinted") &&
                Calls("PrintedReceiptPatches","AfterDiscard","OnNativeDraftChanged") &&
                Calls("DedicatedClientSession","CurrentReceiptBook","IsPublishedJoin") &&
                Calls("DedicatedClientSession","CurrentReceiptBook","IsActiveOwnerLease"),
                "no authenticated save/restore path spanning native print and cold/published join");
        });
    }

    private sealed class ReceiptFixture
    {
        private const BindingFlags All=BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
        internal readonly string Root;
        internal readonly Type RowType;
        private readonly Type _book;
        private readonly Guid _player=Guid.NewGuid();
        internal ReceiptFixture(Assembly assembly,string root)
        {
            Root=root;
            _book=assembly.GetType("SailwindCoop.Sync.PrintedReceiptBook",true);
            RowType=Assembly.Load("Assembly-CSharp").GetType("TradeReceipt",true);
        }
        internal object Open(string world="sea",ulong epoch=1,Guid? player=null,int slot=0)=>
            _book.GetMethod("Open",All).Invoke(null,new object[]{Root,slot,world,epoch,player??_player});
        internal void ApplyNativePrint(object book,object ui,object row,bool fromDraft) =>
            _book.Assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession",true)
                .GetMethod("ApplyNativePrint",All).Invoke(null,new[]{book,ui,row,fromDraft});
        internal object Call(object book,string name,params object[] args)=>_book.GetMethod(name,All).Invoke(book,args);
        internal Array Rows(object book)=>(Array)_book.GetProperty("Rows",All).GetValue(book);
        internal int Day(Array rows,int index)=>Day(rows.GetValue(index));
        internal int Day(object row)=>(int)RowType.GetField("day").GetValue(row);
        internal object Draft(object book)=>_book.GetProperty("Draft",All).GetValue(book);
        internal Delegate Projector(Func<Array,object,object> apply)
        {
            var rows=System.Linq.Expressions.Expression.Parameter(RowType.MakeArrayType());
            var draft=System.Linq.Expressions.Expression.Parameter(RowType);
            var invoke=System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(apply),rows,draft);
            return System.Linq.Expressions.Expression.Lambda(typeof(Func<,,>).MakeGenericType(rows.Type,RowType,RowType),
                System.Linq.Expressions.Expression.Convert(invoke,RowType),rows,draft).Compile();
        }
        internal bool Project(object book,Guid request,object native,Delegate func) =>
            (bool)_book.GetMethod("Project",All).Invoke(book,new object[]{request,native,func,false});
        internal Array ColdRows(object book, Array existing=null)
        {
            var save=FormatterServices.GetUninitializedObject(RowType.Assembly.GetType("SaveContainer",true));
            if(existing!=null) save.GetType().GetField("tradeReceipts").SetValue(save,existing);
            var itemType=_book.Assembly.GetType("SailwindCoop.WorldServer.ItemRecord",true);
            var deferred=Activator.CreateInstance(typeof(System.Collections.Generic.List<>).MakeGenericType(itemType));
            var bytes=(byte[])_book.Assembly.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer",true)
                .GetMethod("CompleteJoinSaveBytes",All).Invoke(null,new[]{save,deferred,null,book});
            using(var stream=new MemoryStream(bytes))
            {
                var cold=new System.Runtime.Serialization.Formatters.Binary.BinaryFormatter().Deserialize(stream);
                return (Array)cold.GetType().GetField("tradeReceipts").GetValue(cold);
            }
        }
        internal bool CanShow(object row,Func<int,bool> good)=>(bool)_book.Assembly
            .GetType("SailwindCoop.Sync.PrintedReceiptPatches",true).GetMethod("CanShow",All)
            .Invoke(null,new object[]{row,4,good});
        internal bool CommitAndPresent(object book,Guid request,Delegate project,Action<bool> present,out bool first)
        {
            var a=new object[]{book,request,null,project,present,false};
            bool ok=(bool)_book.Assembly.GetType("SailwindCoop.Runtime.DedicatedClientSession",true)
                .GetMethod("CommitAndPresent",All).Invoke(null,a);
            first=(bool)a[5]; return ok;
        }
        internal object UI(Array rows)
        {
            var type=RowType.Assembly.GetType("TradeReceiptsUI",true); var ui=FormatterServices.GetUninitializedObject(type);
            type.GetMethod("LoadData").Invoke(ui,new object[]{rows}); return ui;
        }
        internal void Print(object ui,object row)=>ui.GetType().GetMethod("ReceiveReceipt").Invoke(ui,new[]{row});
        internal object Receipt(int day)
        {
            var row=Activator.CreateInstance(RowType);
            RowType.GetField("day").SetValue(row,day);
            RowType.GetField("portName").SetValue(row,"Neverdin");
            ((int[])RowType.GetField("goods").GetValue(row))[0]=2;
            ((int[])RowType.GetField("tradeAmounts").GetValue(row))[0]=-1;
            ((int[])RowType.GetField("tradeTotals").GetValue(row))[0]=day;
            return row;
        }
    }
}
