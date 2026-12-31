using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;

// Metadata+managed code only. Never starts Unity or uses the installed game's player data.
internal static class VirtualCrew043NativeTests
{
    private const BindingFlags Any = BindingFlags.Static|BindingFlags.Instance|BindingFlags.Public|BindingFlags.NonPublic;
    internal static void Run(Action<string,Action> test)
    {
        test("Virtual Crew 0.4.3: BTB waits for its own WAL receipt and hydrated captain; denial, ambiguous ACK and duplicates never pay", () =>
        {
            var a=Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath()));
            var cut=a.GetType("SailwindCoop.Sync.VirtualCrewBookPayment")??throw new Exception("native BTB still mutates the book before an authoritative wallet receipt");
            var id=Guid.NewGuid();var owner=new object();object active=owner;
            int purse=100,records=0;
            object New() => Activator.CreateInstance(cut,Any,null,new object[]{id,(Func<bool>)(()=>ReferenceEquals(owner,active)),(Action)(()=>{purse-=7;++records;})},null);
            void Proof(object t, Guid guid, int status, ulong op)=>cut.GetMethod("Observe",Any).Invoke(t,new object[]{guid,(byte)status,op});
            void Ack(object t)=>cut.GetMethod("Finish",Any).Invoke(t,null);
            foreach(var bad in new[]{New(),New(),New(),New()}) {Proof(bad,Guid.NewGuid(),0,17);Proof(bad,id,2,17);Proof(bad,id,0,0);Ack(bad);}
            var vague=New();Ack(vague);Proof(vague,id,0,17);Ack(vague);
            var crossed=New();Proof(crossed,id,0,17);active=new object();Ack(crossed);active=owner;Ack(crossed);
            if(purse!=100||records!=0)throw new Exception("charge on a refused, unconfirmed, stale or already closed order");
            var good=New();Proof(good,id,1,17);Proof(good,id,0,17);
            if(records!=0)throw new Exception("charge before the authoritative wallet snapshot");
            Ack(good);Ack(good);Proof(good,id,0,17);Ack(good);
            if(purse!=93||records!=1)throw new Exception("committed native book mutation missing or duplicated");
            using(var il=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath())){
                var vc=il.MainModule.GetType("SailwindCoop.Sync.VirtualCrewCompat");
                var ready=vc.Methods.FirstOrDefault(m=>m.Name=="get_NativeBtbBookReady");
                if(ready==null||!new[]{"_vcReady","_vcJournalReady","_vcSettingsLoaded"}.All(n=>ready.Body.Instructions.Any(i=>i.Operand is Mono.Cecil.FieldReference f&&f.Name==n))||
                    !ready.Body.Instructions.Any(i=>i.Operand is Mono.Cecil.MethodReference r&&r.DeclaringType.Name=="VirtualCrewLocalBinding"&&r.Name=="Matches"))
                    throw new Exception("book not gated by live captain, manager, roster, settings and pending profile");
                if(vc.Methods.Single(m=>m.Name=="BtbCommitted").Body.Instructions.Any(i=>i.Operand is Mono.Cecil.MethodReference r&&r.Name=="RecordNativeBookUnit"))
                    throw new Exception("native completion may debit before server authority");
            }
        });
        test("Virtual Crew 0.4.3: Recover completes confirmed native book entries after the authoritative balance", () =>
        {
            WithWalletFixture((game,a) =>
            {
                foreach (bool recovery in new[] { false, true })
                    foreach (bool sale in new[] { false, true })
                    {
                        int completed = 0;
                        ExerciseBookWallet(game, a, recovery, sale, true, true, true,
                            () => ++completed);
                        if (completed != 1)
                            throw new Exception((recovery ? "Recover" : "wallet snapshot") + " lost or repeated the confirmed " + (sale ? "sale" : "purchase"));
                    }
            });
        });
        test("Virtual Crew 0.4.3: Recover preserves refusal and discards completion for changed captain or wallet mode", () =>
        {
            WithWalletFixture((game,a) =>
            {
                foreach (bool sale in new[] { false, true })
                    foreach (int kind in new[] { 0, 1, 2 })
                    {
                        int completed = 0;
                        ExerciseBookWallet(game, a, true, sale, kind != 0, kind != 1, kind != 2,
                            () => ++completed);
                        if (completed != 0) throw new Exception("Recover completed a refused or out-of-context book entry");
                    }
            });
        });
        test("Virtual Crew 0.4.3: guest BTB wallet waits for its matching terminal cargo batch even after its original deadline", () =>
        {
            var holds=new SailwindCoop.Sync.HeldTrades<object>();var type=holds.GetType();
            var add=type.GetMethods(Any).FirstOrDefault(m=>m.Name=="Add"&&m.GetParameters().Length==8)??throw new Exception("guest has no exact cargo/settlement barrier");
            var reply=type.GetMethod("ResolveBatch",Any);var batch=Guid.NewGuid();
            void Add()=>add.Invoke(holds,new object[]{new[]{100},true,false,10d,new[]{new object()},new uint[]{47},batch,null});
            void Gate(Guid id,bool ok)=>reply.Invoke(holds,new object[]{id,ok});
            Add();Gate(Guid.NewGuid(),true);
            if(holds.Take(1,out _,out _))throw new Exception("foreign cargo batch released payment");
            Gate(batch,false); if(!holds.Take(2,out _,out bool denied)||!denied)throw new Exception("rejected batch sent");
            Add();if(holds.Take(11,out _,out _))throw new Exception("pending batch lost before its terminal response");
            Gate(batch,true);Gate(batch,true);if(!holds.Take(12,out var delayed,out bool expired)||expired||delayed.Ids[0]!=47||holds.Take(13,out _,out _))throw new Exception("late success must dispatch exactly once");
            Add();Gate(batch,true);if(!holds.Take(2,out var trade,out bool late)||late||trade.Ids[0]!=47)throw new Exception("accepted known item did not reach wallet");
        });
        test("Virtual Crew 0.4.3: an unresolved cargo result cannot block another independently confirmed item payment", () =>
        {
            var holds=new SailwindCoop.Sync.HeldTrades<object>();
            var first=Guid.NewGuid();var next=Guid.NewGuid();
            var unresolved=new object();
            holds.Add(new[]{10},true,false,15d,new[]{unresolved},new uint[]{0},first);
            holds.Add(new[]{7},true,false,15d,new[]{new object()},new uint[]{47},next);
            holds.ResolveBatch(next,true);
            if(!holds.Take(32,out var paid,out bool expired)||expired||paid.Ids[0]!=47)
                throw new Exception("unresolved cargo batch blocked another confirmed item payment");
            if(holds.WithoutPending(new[]{110})[0]!=100||holds.Take(33,out _,out _))
                throw new Exception("pending sale leaked into ordinary cash");
            holds.ResolveBatch(first,true);
            holds.Add(new[]{3},true,false,50d,new[]{new object()},new uint[]{53});
            if(!holds.Take(34,out paid,out expired)||expired||paid.Ids[0]!=53)
                throw new Exception("late accepted cargo awaiting its grant blocked ordinary trading");
            holds.Bind(unresolved,62);
            if(!holds.Take(35,out paid,out expired)||expired||paid.Ids[0]!=62||holds.Take(36,out _,out _))
                throw new Exception("original cargo payment missing or repeated");
        });
        test("Virtual Crew 0.4.3: a sale never overtakes an unresolved purchase of the same cargo", () =>
        {
            foreach(bool canonical in new[]{false,true})
            {
                var holds=new SailwindCoop.Sync.HeldTrades<object>();var buy=Guid.NewGuid();var sell=Guid.NewGuid();
                var purchase=new object();var resale=canonical?new object():purchase;
                holds.Add(new[]{-10},false,false,10d,new[]{purchase},new uint[]{canonical?44u:0u},buy);
                holds.Add(new[]{12},true,false,10d,new[]{resale},new uint[]{44},sell);
                holds.ResolveBatch(sell,true);
                if(holds.Take(31,out _,out _))throw new Exception("resale overtook unpaid purchase");
                holds.Bind(purchase,44);holds.ResolveBatch(buy,true);
                if(!holds.Take(32,out var debit,out bool expired)||debit.Sale||expired||
                    !holds.Take(32,out var credit,out expired)||!credit.Sale||expired)throw new Exception("related wallet order was not preserved");
            }
        });
        test("Virtual Crew 0.4.3: purchase funded by a pending sale waits while independent payment proceeds", () =>
        {
            var holds=new SailwindCoop.Sync.HeldTrades<object>();var sale=Guid.NewGuid();var buy=Guid.NewGuid();
            holds.Add(new[]{100,0},true,false,15d,new[]{new object()},new uint[]{40},sale);
            holds.Add(new[]{-60,0},false,false,15d,new[]{new object()},new uint[]{41},buy);
            holds.Add(new[]{0,-8},false,false,15d,new[]{new object()},new uint[]{42});
            if(!holds.WaitsForPurchaseFunds(buy,new[]{10,20},false)||
                holds.WaitsForPurchaseFunds(buy,new[]{70,20},false))
                throw new Exception("native purchase dispatch should wait only when its pending credit is needed");
            holds.ResolveBatch(buy,true);
            if(!holds.Take(32,out var independent,out bool expired,new[]{10,20})||expired||independent.Ids[0]!=42)
                throw new Exception("debit overtook the sale which funds it, or unrelated debit was blocked");
            if(holds.Take(33,out _,out _,new[]{10,12}))throw new Exception("spending proceeds before sale settles");
            holds.ResolveBatch(sale,true);
            if(!holds.Take(40,out var credit,out expired,new[]{10,12})||expired||credit.Ids[0]!=40||credit.Id!=sale)
                throw new Exception("delayed credit missing");
            if(!holds.Take(40,out var debit,out expired,new[]{110,12})||expired||debit.Ids[0]!=41)
                throw new Exception("funded purchase missing");
            var earlier=Guid.NewGuid();
            holds.Add(new[]{30,0},true,false,15d,new[]{new object()},new uint[]{50},earlier);
            holds.Add(new[]{-5,0},false,false,15d,new[]{new object()},new uint[]{51});
            if(!holds.Take(41,out debit,out expired,new[]{10,12})||expired||debit.Ids[0]!=51)
                throw new Exception("purchase using existing same-currency money was delayed");
        });
        test("Virtual Crew 0.4.3: an unsent purchase is undone when the sale that funds it gets no result", () =>
        {
            var holds=new SailwindCoop.Sync.HeldTrades<object>();var sale=Guid.NewGuid();var buy=Guid.NewGuid();
            holds.Add(new[]{100},true,false,15d,new[]{new object()},new uint[]{40},sale);
            holds.Add(new[]{-60},false,false,15d,new[]{new object()},new uint[]{0},buy);
            if(holds.PurchaseFundsExpired(sale,900)||holds.PurchaseFundsExpired(Guid.Empty,900))throw new Exception("a dispatched sale or an ordinary trade must not expire here");
            if(holds.PurchaseFundsExpired(buy,900)||holds.PurchaseFundsExpired(buy,929))throw new Exception("purchase clock did not start at the outbox front");
            if(!holds.PurchaseFundsExpired(buy,930))throw new Exception("an unfunded purchase blocks every later order");
            holds.ResolveBatch(buy,false);
            if(!holds.Take(931,out var undone,out bool expired,new[]{0})||!expired||undone.Delta[0]!=-60||holds.HasBatch(buy))throw new Exception("purchase was not undone");
            if(!holds.HasBatch(sale)||holds.WithoutPending(new[]{100})[0]!=0)throw new Exception("the unconfirmed sale must stay held for its late result");
        });
        test("Virtual Crew 0.4.3: unsent sale waits for its own canonical grants from first dispatch eligibility", () =>
        {
            var holds=new SailwindCoop.Sync.HeldTrades<object>();var batch=Guid.NewGuid();
            var a=new object();var b=new object();
            holds.Add(new[]{12},true,false,15d,new[]{a,b},new uint[]{0,0},batch);
            if(holds.BoundSaleIds(batch,720,out bool expired)!=null||expired)throw new Exception("timer started at click");
            holds.Bind(a,48);holds.Bind(new object(),99);
            if(holds.BoundSaleIds(batch,749,out expired)!=null||expired)throw new Exception("wrong grant selected");
            holds.Bind(b,52);
            var ids=holds.BoundSaleIds(batch,749.5,out expired);
            if(expired||ids==null||!ids.SequenceEqual(new uint[]{48,52}))throw new Exception("canonical IDs do not match exact sold objects");
            ids[0]=99;
            if(holds.BoundSaleIds(batch,800,out expired)[0]!=48||expired)throw new Exception("bound payment modified by outgoing order");
            var unsent=Guid.NewGuid();var neverGranted=new object();
            holds.Add(new[]{7},true,false,15d,new[]{neverGranted},new uint[]{0},unsent);
            holds.BoundSaleIds(unsent,810,out _);
            if(holds.BoundSaleIds(unsent,841,out expired)!=null||!expired)throw new Exception("unsent missing grant blocks future orders indefinitely");
            holds.ResolveBatch(unsent,false);holds.Bind(neverGranted,73);
            if(!holds.Take(842,out _,out expired)||!expired||holds.HasBatch(unsent))throw new Exception("unsubmitted sale revived after rejection");
        });
        test("Virtual Crew 0.4.3: reordered, crossed and malformed pages cannot replace a private cut", () =>
        {
            var a=Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath()));
            var wire=a.GetType("SailwindCoop.Net.VirtualCrewPayrollWire",true);
            byte[] body=Enumerable.Range(0,49101).Select(x=>(byte)(x%251)).ToArray();
            var id=Guid.NewGuid();var list=((IEnumerable)wire.GetMethod("Pages",Any).Invoke(null,new object[]{22UL,id,body})).Cast<byte[]>().ToArray();
            if(list.Length<3)throw new Exception("multiple application pages expected");
            var buffer=Activator.CreateInstance(wire.GetNestedType("AssemblyBuffer",Any),true);
            byte[] result=null;
            bool Add(byte[] packet)
            {
                object[] args={packet,null};
                if(!(bool)wire.GetMethod("ReadPage",Any).Invoke(null,args))return false;
                object[] recv={args[1],null};
                bool ok=(bool)buffer.GetType().GetMethod("Receive",Any).Invoke(buffer,recv);result=(byte[])recv[1];return ok;
            }
            if(Add(list[1])||Add(list[0].Take(11).ToArray())||!Add(list[0])||Add(list[2]))throw new Exception("unexpected acceptance");
            var foreign=(byte[])list[1].Clone();Guid.NewGuid().ToByteArray().CopyTo(foreign,9);
            if(Add(foreign))throw new Exception("wrong exchange");
            for(int i=1;i<list.Length;i++)if(!Add(list[i]))throw new Exception("valid series refused");
            if(!body.SequenceEqual(result))throw new Exception("different bytes");
        });

        test("Virtual Crew 0.4.3: unsettled roster file reopens on reconnect; single-byte damage never silently changes a crew member", () =>
        {
            string dir=Path.Combine(Path.GetTempPath(),"vc043-pending-"+Guid.NewGuid().ToString("N"));Directory.CreateDirectory(dir);
            try
            {
                var a=Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath()));
                var t=a.GetType("SailwindCoop.Sync.VirtualCrewCompat",true);var wire=a.GetType("SailwindCoop.Net.VirtualCrewPayrollWire",true);
                void Set(string name,object value)=>t.GetField(name,Any).SetValue(null,value);
                byte[] Profile(string id)=>(byte[])wire.GetMethod("PackRoster",Any).Invoke(null,new object[]{new System.Collections.Generic.List<System.Collections.Generic.KeyValuePair<string,string>>{new System.Collections.Generic.KeyValuePair<string,string>(id,"{}")},"{}"});
                string path=Path.Combine(dir,"captain.pending");var first=Profile("unpaid-captain");var next=Profile("next");
                Guid intent=Guid.NewGuid();Set("_vcPendingPath",path);Set("_vcIntent",intent);Set("_vcExpected",3u);Set("_vcDesired",first);Set("_vcNext",next);
                t.GetMethod("VcWritePending",Any).Invoke(null,null);Set("_vcDesired",null);Set("_vcNext",null);
                t.GetMethod("VcReadPending",Any).Invoke(null,null);
                if(!first.SequenceEqual((byte[])t.GetField("_vcDesired",Any).GetValue(null))||!next.SequenceEqual((byte[])t.GetField("_vcNext",Any).GetValue(null)))throw new Exception("lost pending changes");
                var f=File.ReadAllBytes(path);int i=System.Text.Encoding.UTF8.GetString(f).IndexOf("unpaid-captain",StringComparison.Ordinal);if(i<0)throw new Exception("test fixture");f[i+1]^=1;File.WriteAllBytes(path,f);
                bool damaged=false;try{t.GetMethod("VcReadPending",Any).Invoke(null,null);}catch(TargetInvocationException ex){damaged=ex.InnerException is InvalidDataException;}
                if(!damaged||!File.Exists(path))throw new Exception("altered roster accepted or evidence removed");
            }
            finally{Directory.Delete(dir,true);}
        });
        test("Virtual Crew 0.4.3: every orderly departure flushes the bound captain before the session is cleared", () =>
        {
            using var a=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var session=a.MainModule.GetType("SailwindCoop.Runtime.DedicatedClientSession");
            var behaviour=a.MainModule.GetType("SailwindCoop.CoopBehaviour")??a.MainModule.Types.Single(x=>x.Name=="CoopBehaviour");
            Mono.Cecil.MethodDefinition Method(Mono.Cecil.TypeDefinition t,string name)=>t.Methods.Single(x=>x.Name==name);
            int Call(Mono.Cecil.MethodDefinition method,string owner,string name)=>Array.FindIndex(method.Body.Instructions.ToArray(),
                op=>op.Operand is Mono.Cecil.MethodReference r&&r.DeclaringType.Name==owner&&r.Name==name);
            var stop=Method(session,"StopCore");
            int flush=Call(stop,"VirtualCrewCompat","BeforeDedicatedStop");
            if(flush<0)throw new Exception("StopCore erases the live world/session before Virtual Crew can persist its departing captain");
            var vc=a.MainModule.GetType("SailwindCoop.Sync.VirtualCrewCompat");
            var adapters=vc.Methods.Concat(vc.NestedTypes.SelectMany(x=>x.Methods)).Where(x=>x.HasBody&&x.Name.Contains("VcFlushBoundProfile")).ToArray();
            if(Call(Method(vc,"BeforeDedicatedStop"),"VirtualCrewCompat","VcFlushBoundProfile")<0||
               !adapters.Any(x=>Call(x,"VirtualCrewLocalBinding","Flush")>=0)||
               !adapters.Any(x=>Call(x,"VirtualCrewCompat","VcSaveLocalAt")>=0))
                throw new Exception("departure bypasses the tested bound-profile writer");
            foreach(string reset in new[]{"ResetScopedJoin","set_WorldId","set_WorldEpoch","set_SessionId"})
                if(Call(stop,"DedicatedClientSession",reset)<=flush)throw new Exception("too late: "+reset);
            if(Call(stop,"VirtualCrewCompat","AfterDedicatedStop")<=Call(stop,"DedicatedClientSession","set_SessionId"))
                throw new Exception("raw connection replacement can restore the old captain too late into a new session");
            if(Call(Method(session,"Stop"),"DedicatedClientSession","StopCore")<0||
               Call(Method(session,"Dispose"),"DedicatedClientSession","Stop")<0||
               Call(Method(behaviour,"OnApplicationQuit"),"DedicatedClientSession","Stop")<0||
               Call(Method(behaviour,"TeardownSession"),"DedicatedClientSession","Stop")<0||
               Call(Method(behaviour,"PrepareToLeaveWorld"),"CoopBehaviour","TeardownSession")<0||
               Call(Method(behaviour,"OnDestroy"),"CoopBehaviour","TeardownSession")<0||
               session.Methods.Any(x=>x.Name=="StopKeepingPrivateRelayLoss"&&Call(x,"DedicatedClientSession","StopCore")<0))
                throw new Exception("quit, reconnect, dispose or menu exit bypasses the common session stop");
        });

        test("Virtual Crew 0.4.3: final settings only reach the bound world, captain, slot, session, ticket and original manager", () =>
        {
            var a=Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath()));
            var type=a.GetType("SailwindCoop.Sync.VirtualCrewLocalBinding")??throw new Exception("no exact capture binding at departure");
            var writer=a.GetType("SailwindCoop.Sync.VirtualCrewProfileFile",true).GetMethod("Write",Any);
            string dir=Path.Combine(Path.GetTempPath(),"vc043-exit-"+Guid.NewGuid().ToString("N")); Directory.CreateDirectory(dir);
            try
            {
                string own=Path.Combine(dir,"a.settings043"),other=Path.Combine(dir,"b.settings043");
                File.WriteAllText(other,"other captain before disconnect");
                var client=new object();var manager=new object();var captain=Guid.NewGuid();
                object[] identity={client,manager,"archipelago",7UL,captain,1,13UL,22L};
                var binding=Activator.CreateInstance(type,Any,null,identity.Concat(new object[]{own}).ToArray(),null);
                const string settings="{\"cargoPayRecords\":{\"53\":17},\"totalSharePaidByCurrency\":[9,0,0,0],\"chart\":\"off\"}";
                int saves=0;
                Action<string> write=p=>{++saves;writer.Invoke(null,new object[]{p,settings,false});};
                bool Flush(object[] values,string loaded)=>(bool)type.GetMethod("Flush",Any).Invoke(binding,values.Concat(new object[]{loaded,write}).ToArray());
                object[] mismatches={new object(),new object(),"west",8UL,Guid.NewGuid(),0,14UL,23L};
                for(int n=0;n<mismatches.Length;n++){var changed=(object[])identity.Clone();changed[n]=mismatches[n];
                    if(Flush(changed,own))throw new Exception("stale identity accepted at field "+n);}
                if(Flush(identity,other)||saves!=0||File.Exists(own))throw new Exception("stale settings captured after another world loaded");
                if(!Flush(identity,own)||saves!=1||File.ReadAllText(own)!=settings||File.ReadAllText(other)!="other captain before disconnect")
                    throw new Exception("final captain settings changed or retargeted");
            }
            finally{Directory.Delete(dir,true);}
        });
        string mod=Environment.GetEnvironmentVariable("SAILWIND_VCREW043_PLUGIN"),core=Environment.GetEnvironmentVariable("SAILWIND_VCREW043_CORE");
        string btb=Environment.GetEnvironmentVariable("SAILWIND_BTB_DLL");
        if(!string.IsNullOrEmpty(mod)&&!string.IsNullOrEmpty(core)&&!string.IsNullOrEmpty(btb))
            test("Virtual Crew 0.4.3: a vendor unit failure cannot swallow other confirmed units or replay the batch", () =>
            {
                WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
                {
                    var gameAsm=Assembly.LoadFrom(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll"));
                    var itemType=gameAsm.GetType("ShipItem",true);
                    var crateType=gameAsm.GetType("ShipItemCrate",true);
                    var cutType=a.GetType("SailwindCoop.Sync.VirtualCrewBookCut",true);
                    var unitType=cutType.GetNestedType("Unit",Any);
                    var units=Array.CreateInstance(unitType,3);
                    var items=Array.CreateInstance(itemType,3);
                    for(int i=0;i<3;i++)
                    {
                        object item=System.Runtime.Serialization.FormatterServices.GetUninitializedObject(crateType);
                        object unit=Activator.CreateInstance(unitType);
                        unitType.GetField("Item",Any).SetValue(unit,item);
                        units.SetValue(unit,i);items.SetValue(item,i);
                    }
                    var paid=new System.Collections.Generic.List<int>();
                    Action<int> settle=id=>{paid.Add(id);if(id==402)throw new InvalidOperationException("test native presentation failure after accounting");};
                    var uParam=System.Linq.Expressions.Expression.Parameter(unitType,"unit");
                    var idParam=System.Linq.Expressions.Expression.Parameter(typeof(int),"id");
                    var callback=System.Linq.Expressions.Expression.Lambda(typeof(Action<,>).MakeGenericType(unitType,typeof(int)),
                        System.Linq.Expressions.Expression.Invoke(System.Linq.Expressions.Expression.Constant(settle),idParam),uParam,idParam).Compile();
                    var batch=Guid.NewGuid();
                    var cut=Activator.CreateInstance(cutType,Any,null,new object[]{units,false,(Func<bool>)(()=>true),callback},null);
                    var payment=cutType.GetMethod("Bind",Any).Invoke(cut,new object[]{batch,items,new uint[]{401,402,403}});
                    var paymentType=payment.GetType();
                    paymentType.GetMethod("Observe",Any).Invoke(payment,new object[]{batch,(byte)1,17UL});
                    paymentType.GetMethod("Finish",Any).Invoke(payment,null);
                    paymentType.GetMethod("Finish",Any).Invoke(payment,null);
                    if(!paid.SequenceEqual(new[]{401,402,403})||!(bool)compat.GetField("_vcLogFailure",Any).GetValue(null))
                        throw new Exception("native failure lost other settled units, warning or replayed accounting");
                });
            });
        if(!string.IsNullOrEmpty(mod)&&!string.IsNullOrEmpty(core)&&!string.IsNullOrEmpty(btb))
            test("Virtual Crew 0.4.3: released BetterTradeBook native commits use actual units only after successful settlement",()=>
            {
                WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
                {
                    var book=a.GetType("SailwindCoop.Sync.VirtualCrewBetterTradeBook")??throw new Exception("native BTB executes a guessed VC prefix instead of committed unit callbacks");
                    var foreign=Assembly.LoadFrom(btb);
                    var method=foreign.GetType("BetterTradeBook.BulkTrade",true).GetMethod("Execute",Any);
                    var binding=book.GetMethod("Bind",Any).Invoke(null,new object[]{method});
                    if(binding==null)throw new Exception("released 1.0.1 must qualify");
                    var quote=method.DeclaringType.GetMethod("Quote",Any);
                    if(book.GetMethod("Bind",Any).Invoke(null,new object[]{quote})!=null)throw new Exception("quote redraw is not a committed transaction");
                    var codes=HarmonyLib.PatchProcessor.GetOriginalInstructions(method);
                    var output=((System.Collections.Generic.IEnumerable<HarmonyLib.CodeInstruction>)book.GetMethod("InsertCompletion",Any).Invoke(null,new object[]{codes,method})).ToArray();
                    var call=output.Single(i=>i.operand is MethodInfo m&&m.Name=="BtbCommitted");
                    int at=Array.IndexOf(output,call);
                    if(at<5||output[at-5].opcode!=System.Reflection.Emit.OpCodes.Nop||
                        !output.Take(at).Any(i=>i.operand is FieldInfo field&&field.Name=="Executing"&&i.opcode==System.Reflection.Emit.OpCodes.Stsfld))
                        throw new Exception("callback inserted outside native post-commit boundary");
                    using(var sha=System.Security.Cryptography.SHA256.Create())
                        if(BitConverter.ToString(sha.ComputeHash(method.GetMethodBody().GetILAsByteArray())).Replace("-","")!="3A5ED4532E9B1C38CAC6E60398882087A4B4CA52F0C289DB6801BCDDC6E3FBFB")
                            throw new Exception("native code digest");
                    var perClick=Activator.CreateInstance(compat.GetNestedType("BtbTrade",Any),true);
                    var commitOnce=perClick.GetType().GetMethod("TryCommit",Any);
                    if(!(bool)commitOnce.Invoke(perClick,null)||(bool)commitOnce.Invoke(perClick,null))
                        throw new Exception("second callback after commit/receipt exception");
                    var recorder=t.GetProperty("Recorder",Any).GetValue(adapter)??throw new Exception("0.4.3 delayed recorder didn't bind");
                    var crewTrade=vendor.GetType("SailwindVirtualCrew.Api.CrewTrade",true);
                    using(var own=(IDisposable)t.GetMethod("EnterServerTradeBook",Any).Invoke(adapter,new object[]{true}))
                    {
                        bool Sole()=>(bool)t.GetMethod("IsSoleBookLease",Any).Invoke(adapter,new object[]{own});
                        if(!Sole())throw new Exception("sole bridge lease not recognized");
                        using((IDisposable)crewTrade.GetMethod("TakeOverTradeBook",Any).Invoke(null,new object[]{"foreign.book"}))
                            if(Sole())throw new Exception("another trade book may pay the same commission");
                        if(!Sole())throw new Exception("other token release corrupted own lease");
                    }
                    // Actual released method's exception exits and successful transaction leave target.
                    // Detouring this native method in the .NET Framework runner cannot JIT Unity ECalls.
                    // Inspect the exact real Harmony IL and Cecil branch topology instead.
                    using(var native=Mono.Cecil.AssemblyDefinition.ReadAssembly(btb))
                    {
                        foreach(var name in new[]{"BulkBuyPatch","BulkSellPatch"})
                        {
                            var prefix=native.MainModule.GetType("BetterTradeBook."+name).Methods.Single(m=>m.Name=="Prefix");
                            var il=prefix.Body.Instructions.ToArray();
                            if(il.Count(i=>i.Operand is Mono.Cecil.MethodReference r&&r.Name=="Execute")==1&&
                                il[il.Length-2].OpCode.Code==Mono.Cecil.Cil.Code.Ldc_I4_0&&il.Last().OpCode.Code==Mono.Cecil.Cil.Code.Ret)continue;
                            throw new Exception("not a qualified replacement for the native "+name);
                        }
                        var execute=native.MainModule.GetType("BetterTradeBook.BulkTrade").Methods.Single(m=>m.Name=="Execute");
                        var ops=execute.Body.Instructions;
                        var success=ops.Single(i=>i.Offset==829);
                        var terminal=ops.Single(i=>i.Offset==1133);
                        bool LeavesTo(Mono.Cecil.Cil.Instruction i,Mono.Cecil.Cil.Instruction target)=>
                            (i.OpCode.Code==Mono.Cecil.Cil.Code.Leave||i.OpCode.Code==Mono.Cecil.Cil.Code.Leave_S)&&ReferenceEquals(i.Operand,target);
                        if(ops.Single(i=>i.Offset==43).OpCode.Code!=Mono.Cecil.Cil.Code.Ret||
                            !LeavesTo(ops.Single(i=>i.Offset==668),success)||
                            !LeavesTo(ops.Single(i=>i.Offset==815),terminal)||
                            !ops.Any(i=>i.Offset>350&&i.Offset<384&&LeavesTo(i,terminal))||
                            !execute.Body.ExceptionHandlers.Any(h=>h.HandlerType==Mono.Cecil.Cil.ExceptionHandlerType.Finally&&h.HandlerStart.Offset==822&&h.HandlerEnd.Offset==829))
                            throw new Exception("native failure branch can reach committed callback");
                    }
                    using(var g=Mono.Cecil.AssemblyDefinition.ReadAssembly(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll")))
                    using(var vc=Mono.Cecil.AssemblyDefinition.ReadAssembly(mod))
                    {
                        var destroy=g.MainModule.GetType("ShipItem").Methods.Single(m=>m.Name=="DestroyItem");
                        var unregister=g.MainModule.GetType("SaveablePrefab").Methods.Single(m=>m.Name=="Unregister");
                        if(!destroy.Body.Instructions.Any(i=>i.Operand is Mono.Cecil.MethodReference r&&r.DeclaringType.FullName=="UnityEngine.Object"&&r.Name=="Destroy")||
                            destroy.Body.Instructions.Any(i=>i.Operand is Mono.Cecil.MethodReference r&&r.Name=="DestroyImmediate")||
                            unregister.Body.Instructions.Any(i=>i.OpCode.Code==Mono.Cecil.Cil.Code.Stfld&&i.Operand is Mono.Cecil.FieldReference field&&field.Name=="instanceId"))
                            throw new Exception("native sold item no longer readable until end of frame");
                        var nativeSale=vc.MainModule.GetType("SailwindVirtualCrew.SupercargoTradeService").Methods.Single(m=>m.Name=="SellCargoAtPort");
                        int nativeIndex(string name)=>Array.FindIndex(nativeSale.Body.Instructions.ToArray(),i=>i.Operand is Mono.Cecil.MethodReference r&&r.Name==name);
                        if(nativeIndex("TrySellCargoAtPort")<0||nativeIndex("RecordCargoSale")<=nativeIndex("TrySellCargoAtPort"))
                            throw new Exception("native VC does not use this post-destruction order");
                    }
                    var gameAsm=Assembly.LoadFrom(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll"));
                    var good=gameAsm.GetType("Good",true);
                    var batchType=foreign.GetType("BetterTradeBook.TradeBatch",true);
                    var unitType=foreign.GetType("BetterTradeBook.TradeUnit",true);
                    var unitsType=typeof(System.Collections.Generic.List<>).MakeGenericType(unitType);
                    var batch=System.Runtime.Serialization.FormatterServices.GetUninitializedObject(batchType);
                    var actionType=batchType.GetField("Action",Any).FieldType;
                    var units=(IList)Activator.CreateInstance(unitsType);
                    var first=System.Runtime.Serialization.FormatterServices.GetUninitializedObject(good);
                    var second=System.Runtime.Serialization.FormatterServices.GetUninitializedObject(good);
                    object Unit(object cargo,int price)
                    {
                        var unit=System.Runtime.Serialization.FormatterServices.GetUninitializedObject(unitType);
                        unitType.GetField("Cargo",Any).SetValue(unit,cargo);unitType.GetField("Price",Any).SetValue(unit,price);return unit;
                    }
                    units.Add(Unit(first,127));units.Add(Unit(second,42));
                    batchType.GetField("Units",Any).SetValue(batch,units);
                    batchType.GetField("Count",Any).SetValue(batch,2);batchType.GetField("Currency",Any).SetValue(batch,3);
                    var callbacks=new System.Collections.Generic.List<string>();
                    Func<object,int> identity=o=>ReferenceEquals(o,first)?47:ReferenceEquals(o,second)?49:0;
                    Action<object,int,int,bool> settle=(o,p,c,b)=>callbacks.Add(identity(o)+":"+p+":"+c+":"+b);
                    bool Record(int direction,IList purchased,int count)=>(bool)book.GetMethod("Record",Any).Invoke(binding,new object[]{batch,purchased,direction,count,identity,settle});
                    batchType.GetField("Action",Any).SetValue(batch,Enum.ToObject(actionType,1));
                    if(Record(1,new ArrayList(),3)||callbacks.Count!=0)throw new Exception("wrong native cardinality charged");
                    units[1]=Unit(first,42);
                    if(Record(1,new ArrayList(),2)||callbacks.Count!=0)throw new Exception("duplicate physical item charged");
                    units[1]=Unit(second,42);
                    if(!Record(1,new ArrayList(),2)||!callbacks.SequenceEqual(new[]{"47:127:3:False","49:42:3:False"}))
                        throw new Exception("successful sale used guessed amount or a different item");
                    callbacks.Clear();
                    batchType.GetField("Action",Any).SetValue(batch,Enum.ToObject(actionType,0));
                    if(Record(0,new ArrayList{first},2)||callbacks.Count!=0)throw new Exception("incomplete placement recorded purchase basis");
                    if(!Record(0,new ArrayList{second,first},2)||!callbacks.SequenceEqual(new[]{"49:127:3:True","47:42:3:True"}))
                        throw new Exception("committed purchase basis must follow actual created unit order");
                    // Official VC Core uses the exact per-unit cost basis and per-role rounded commission.
                    int cash=100;
                    var payType=coreAsm.GetType("SailwindVirtualCrew.Core.CrewPayroll",true);
                    var ports=payType.GetConstructors().Single().GetParameters();
                    var purse=new VendorPort(ports[0].ParameterType,(name,args)=>{
                        if(name=="Balance")return cash;
                        if(name=="Take"){cash-=(int)args[1];return null;}
                        if(name=="Record")return null;
                        throw new Exception(name);
                    });
                    var exchange=new VendorPort(ports[1].ParameterType,(name,args)=>name=="Convert"?args[0]:throw new Exception(name));
                    var pay=Activator.CreateInstance(payType,new[]{purse.GetTransparentProxy(),exchange.GetTransparentProxy()});
                    var purchase=payType.GetMethod("RecordPurchase",Any);var sale=payType.GetMethod("RecordSale",Any);
                    purchase.Invoke(pay,new object[]{47,77,100,3,7,"source"});
                    purchase.Invoke(pay,new object[]{49,77,20,3,7,"source"});
                    settle=(o,p,c,b)=>sale.Invoke(pay,new object[]{identity(o),p,c,9,new[]{7}});
                    batchType.GetField("Action",Any).SetValue(batch,Enum.ToObject(actionType,1));
                    if(Record(1,new ArrayList(),3)||cash!=100)throw new Exception("refused native batch debited the wallet");
                    if(!Record(1,new ArrayList(),2)||cash!=96||!Record(1,new ArrayList(),2)||cash!=96)
                        throw new Exception("committed 2+2 native profit share or duplicate");
                    // Our actual delayed sale adapter handles the native payroll without a live crate.
                    var unitInfo=a.GetType("SailwindCoop.Sync.VirtualCrewBookCut+Unit",true);
                    var committed=Activator.CreateInstance(unitInfo);
                    unitInfo.GetField("Price",Any).SetValue(committed,300);
                    unitInfo.GetField("Currency",Any).SetValue(committed,3);
                    purchase.Invoke(pay,new object[]{873,77,200,3,7,"source"});
                    Action project=()=>recorder.GetType().GetMethod("Apply",Any).Invoke(recorder,
                        new object[]{pay,committed,873,false,10,"destination",new[]{7}});
                    ExerciseBookWallet(gameAsm,a,true,true,false,true,true,project);
                    var map=(IDictionary)payType.GetProperty("Records",Any).GetValue(pay);object entry=map[873];
                    if(cash!=96||(bool)entry.GetType().GetField("Sold",Any).GetValue(entry))throw new Exception("refused VC sale changed native ledger");
                    ExerciseBookWallet(gameAsm,a,true,true,true,true,true,project);
                    if(cash!=89||(int)entry.GetType().GetField("SaleDay",Any).GetValue(entry)!=10||
                       (int)entry.GetType().GetField("SharePaid",Any).GetValue(entry)!=7)
                        throw new Exception("settled real VC ledger must record one payment for ID 873 after Recover");
                    // The actual vendor purchase ledger also waits for the proof, including during recovery.
                    var purchased=Activator.CreateInstance(unitInfo);
                    unitInfo.GetField("Price",Any).SetValue(purchased,120);
                    unitInfo.GetField("Currency",Any).SetValue(purchased,2);
                    unitInfo.GetField("Prefab",Any).SetValue(purchased,77);
                    Action buy=()=>recorder.GetType().GetMethod("Apply",Any).Invoke(recorder,
                        new object[]{pay,purchased,874,true,11,"native port",Array.Empty<int>()});
                    ExerciseBookWallet(gameAsm,a,true,false,false,true,true,buy);
                    if(map.Contains(874))throw new Exception("a refused payment must not touch the native purchase book");
                    ExerciseBookWallet(gameAsm,a,true,false,true,true,true,buy);
                    entry=map[874];
                    if(entry==null||(int)entry.GetType().GetField("PurchasePrice",Any).GetValue(entry)!=120||
                       (int)entry.GetType().GetField("PurchaseDay",Any).GetValue(entry)!=11||
                       (string)entry.GetType().GetField("PurchasePort",Any).GetValue(entry)!="native port"||cash!=89)
                        throw new Exception("confirmed purchase must use click facts and the canonical crate ID");
                });
            });
        if(string.IsNullOrEmpty(mod)||string.IsNullOrEmpty(core)){Console.WriteLine("SKIP Virtual Crew 0.4.3 released managed binder: set SAILWIND_VCREW043_PLUGIN and SAILWIND_VCREW043_CORE.");return;}
        test("Virtual Crew 0.4.3: released plugin and Core instantiate the shipping roster, payday and native save bindings", () =>
        {
            WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
            {
                if(compat.GetMethod("VcPurseTake",Any)!=null)throw new Exception("Do not independently debit native cargo commission before checkout");
                var actual=t.GetField("SalaryHook",Any).GetValue(adapter) as MethodInfo;
                if(actual==null||actual.DeclaringType.Assembly!=coreAsm||actual.GetParameters().Single().ParameterType!=typeof(int))throw new Exception("wrong payroll");
                string src="{\"format\":\"SailwindVirtualCrew\",\"version\":2,\"data\":{\"roster\":{\"shipCrew\":[{}],\"panicRemainingSeconds\":3},\"payroll\":{\"totalSalaryPay\":9,\"totalSharePaidByCurrency\":[13,0,0,0],\"cargoPayRecords\":{},\"payLastShareDay\":7},\"vessels\":{\"vessels\":{\"dhow\":{\"postedCrewIds\":[\"ana\"],\"inactiveCrewIds\":[\"bob\"],\"crewRestLocations\":{},\"keptCargoInstanceIds\":[711]}}},\"future-option\":{\"color\":\"amber\"}}}";
                var sections=t.GetMethod("LocalSections",Any);if(sections==null)throw new Exception("native settings save currently disappears");
                string remainder=(string)sections.Invoke(adapter,new object[]{src});
                if(remainder.Contains("shipCrew")||remainder.Contains("totalSalaryPay")||remainder.Contains("postedCrewIds")||remainder.Contains("inactiveCrewIds")||
                    remainder.Contains("crewRestLocations")||!remainder.Contains("totalSharePaidByCurrency")||!remainder.Contains("cargoPayRecords")||!remainder.Contains("payLastShareDay")||!remainder.Contains("amber")||!remainder.Contains("711")||!remainder.Contains("panicRemainingSeconds"))
                    throw new Exception("native settings did not round-trip separately from server roster/payroll");
                foreach(var n in new[]{"HireHook","CanHireHook","PostHook","FireHook","PurseRecord","SaveHook","LoadHook"})
                    if(((MethodInfo)t.GetField(n,Any).GetValue(adapter)).Module.Assembly!=vendor)throw new Exception("unqualified vendor hook: "+n);
            });
        });
        test("Virtual Crew 0.4.3: Harmony cancellation of native fallback never stages a commission",()=>CheckNativeFallbackPipeline(mod,core));
        test("Virtual Crew 0.4.3: a thrown native warehouse call clears only its own pending receipt",()=>CheckWarehouseFailurePipeline(mod,core));
        test("Virtual Crew 0.4.3: canceled authoritative buy and sale change no wallet or native pending record; exceptions release only our trade book", () =>
        {
            WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
            {
                var api=vendor.GetType("SailwindVirtualCrew.Api.CrewTrade",true);
                bool Taken()=>(bool)api.GetProperty("TradeBookTaken",Any).GetValue(null);
                var state=vendor.GetType("SailwindVirtualCrew.CrewPayPatchState",true);
                var guarded=t.GetMethod("EnterServerTradeBook",Any)??throw new Exception("native no-original postfix can still book a declined cargo sale");
                var close=t.GetMethod("FinishWarehouseTrade",Any)??throw new Exception("no exception-safe release");
                IDisposable Enter(bool authoritative)=>(IDisposable)guarded.Invoke(adapter,new object[]{authoritative});
                void Close(IDisposable lease,bool buy=false,Exception error=null)=>close.Invoke(adapter,new object[]{lease,true,buy,error});
                var nativeGame=Assembly.LoadFrom(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll"));
                var wallet=nativeGame.GetType("PlayerGold",true).GetField("currency",Any);
                var original=wallet.GetValue(null);int[] coins={184,93,42,61};wallet.SetValue(null,(int[])coins.Clone());
                try
                {
                    if(Taken()||Enter(false)!=null||Taken())throw new Exception("ordinary trade book taken");
                    foreach(bool buy in new[]{false,true})
                    {
                        var field=state.GetField(buy?"PendingEconomyPurchase":"PendingEconomySale",Any);
                        field.SetValue(null,Activator.CreateInstance(field.FieldType,true)); // stale last click must not survive
                        var hook=vendor.GetType("SailwindVirtualCrew.EconomyUi"+(buy?"Buy":"Sell")+"GoodCrewPayPatch",true);
                        var lease=Enter(true);
                        try
                        {
                            if(!Taken())throw new Exception("official vendor guard not engaged");
                            // Production prefix clears stale state first. No scene needed: it must exit before touching EconomyUI.
                            hook.GetMethod("Prefix",Any).Invoke(null,new object[]{null});
                            if(field.GetValue(null)!=null)throw new Exception("declined transaction left a pending native trade");
                            // Harmony still calls the real released postfix when the original was skipped.
                            hook.GetMethod("Postfix",Any).Invoke(null,null);
                        }
                        finally{Close(lease,buy);}
                        if(Taken()||!coins.SequenceEqual((int[])wallet.GetValue(null)))throw new Exception("book leaked or native wallet delta != 0");
                    }
                    // Positive control: same tracked, profitable crate through the official Core. A canceled
                    // server sale must leave it unsold; the subsequent actual native sale earns 11, exactly once.
                    var payType=coreAsm.GetType("SailwindVirtualCrew.Core.CrewPayroll",true);
                    var ports=payType.GetConstructors().Single().GetParameters();
                    var purse=new VendorPort(ports[0].ParameterType,(name,args)=>{
                        var current=(int[])wallet.GetValue(null);
                        if(name=="Balance")return current[(int)args[0]];
                        if(name=="Take"){current[(int)args[0]]-=(int)args[1];return null;}
                        if(name=="Record")return null;
                        throw new Exception(name);
                    });
                    var exchange=new VendorPort(ports[1].ParameterType,(name,args)=>name=="Convert"?args[0]:throw new Exception(name));
                    var pay=Activator.CreateInstance(payType,new[]{purse.GetTransparentProxy(),exchange.GetTransparentProxy()});
                    payType.GetMethod("RecordPurchase",Any).Invoke(pay,new object[]{47,77,100,0,3,"source"});
                    int Settle(bool serverOwned)
                    {
                        using(Enter(serverOwned))
                            return Taken()?0:(int)payType.GetMethod("RecordSale",Any).Invoke(pay,new object[]{47,250,0,9,new[]{7}});
                    }
                    if(Settle(true)!=0||!coins.SequenceEqual((int[])wallet.GetValue(null))||
                        Settle(false)!=11||Settle(false)!=0||((int[])wallet.GetValue(null))[0]!=coins[0]-11)
                        throw new Exception("native fallback charged a canceled/replayed trade or lost the legitimate commission");
                    using((IDisposable)api.GetMethod("TakeOverTradeBook",Any).Invoke(null,new object[]{"other.mod"}))
                    {
                        IDisposable lease=Enter(true);
                        try{throw new OperationCanceledException("failed selection");}
                        catch(OperationCanceledException){}
                        finally{Close(lease);}
                        if(!Taken())throw new Exception("disposed another mod's trade-book claim");
                    }
                    // The early authoritative prefix and the later central refusal
                    // acquire separate official tokens for the same Co-op owner.
                    var early=Enter(true);var canceled=Enter(true);
                    Close(early,error:new OperationCanceledException());
                    if(!Taken())throw new Exception("the early finalizer released the central cancellation's token");
                    Close(canceled);
                    Close(null);
                    if(Taken()||Enter(false)!=null)throw new Exception("native fallback suppressed after exception");
                }
                finally{wallet.SetValue(null,original);}
            });
        });
    }

    // A real HarmonyX fixture: native engine geometry is replaced by one valid tracked
    // cargo selection. The same cancellation decision and official VC lease run as in the
    // shipping patch; actual released Core settles the staged cargo if the void VC postfix
    // is allowed to see it. No Unity calls when the official prefix observes its lease.
    private sealed class NativeFallbackFixture
    {
        internal static bool Allow,ThrowAfterSelection,ThrowInVendorPrefix;
        internal static bool TakenByVendor,Stage,VendorPostfix;
        internal static MethodInfo Decide,Close,NativePrefix,NativePostfix;
        internal static FieldInfo Pending;
        internal static Func<bool> BookTaken;
        internal static Action Settle;
        internal static int NativeRuns;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void Sell(){NativeRuns++;if(ThrowAfterSelection)throw new OperationCanceledException("native sell");}
        internal static bool BeforeDecision(out IDisposable __state)
        {
            __state=null;
            // RED executes the pre-fix behavior when the central decision owned no book.
            if(Decide==null)return Allow;
            object[] args={Allow,null};
            bool result=(bool)Decide.Invoke(null,args);__state=(IDisposable)args[1];return result;
        }
        internal static void AfterDecision(IDisposable __state)
        { if(Close!=null)Close.Invoke(null,new object[]{__state}); }
        internal static void VcStage()
        {
            TakenByVendor=BookTaken();
            Pending.SetValue(null,Activator.CreateInstance(Pending.FieldType,true)); // valid recorded crate
            if(TakenByVendor)NativePrefix.Invoke(null,new object[]{null});
            Stage=Pending.GetValue(null)!=null;
            if(ThrowInVendorPrefix)throw new OperationCanceledException("failed vendor stage");
        }
        internal static void VcSettle()
        {
            VendorPostfix=true;
            // The real manager uses Unity components to resolve the crate's SaveablePrefab.
            // Substitute that lookup only; actual released Core RecordSale drives wallet.
            if(Pending.GetValue(null)!=null){Settle();Pending.SetValue(null,null);}
            NativePostfix.Invoke(null,null);
        }
    }

    private static void CheckNativeFallbackPipeline(string mod,string core)
    {
        WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
        {
            var api=vendor.GetType("SailwindVirtualCrew.Api.CrewTrade",true);
            var f=typeof(NativeFallbackFixture);
            var hooks=vendor.GetType("SailwindVirtualCrew.EconomyUiSellGoodCrewPayPatch",true);
            var native=a.GetType("SailwindCoop.Sync.AuthoritativeCargoTradePatches",true);
            NativeFallbackFixture.Decide=native.GetMethod("KeepBlockedTradeBook",Any);
            NativeFallbackFixture.Close=native.GetMethod("ReleaseBlockedTradeBook",Any);
            NativeFallbackFixture.NativePrefix=hooks.GetMethod("Prefix",Any);
            NativeFallbackFixture.NativePostfix=hooks.GetMethod("Postfix",Any);
            NativeFallbackFixture.Pending=vendor.GetType("SailwindVirtualCrew.CrewPayPatchState",true).GetField("PendingEconomySale",Any);
            NativeFallbackFixture.BookTaken=()=> (bool)api.GetProperty("TradeBookTaken",Any).GetValue(null);
            var wallet=Assembly.LoadFrom(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll")).GetType("PlayerGold",true).GetField("currency",Any);
            var saved=wallet.GetValue(null); int[] coins={184,93,42,61}; wallet.SetValue(null,(int[])coins.Clone());
            var original=compat.GetField("_vc",Any).GetValue(null);compat.GetField("_vc",Any).SetValue(null,adapter);
            var payType=coreAsm.GetType("SailwindVirtualCrew.Core.CrewPayroll",true);
            var ports=payType.GetConstructors().Single().GetParameters();
            var purse=new VendorPort(ports[0].ParameterType,(name,args)=>{
                var current=(int[])wallet.GetValue(null);
                if(name=="Balance")return current[(int)args[0]];
                if(name=="Take"){current[(int)args[0]]-=(int)args[1];return null;}
                if(name=="Record")return null;
                throw new Exception(name);
            });
            var exchange=new VendorPort(ports[1].ParameterType,(name,args)=>name=="Convert"?args[0]:throw new Exception(name));
            var pay=Activator.CreateInstance(payType,new[]{purse.GetTransparentProxy(),exchange.GetTransparentProxy()});
            var purchase=payType.GetMethod("RecordPurchase",Any);var sale=payType.GetMethod("RecordSale",Any);
            var target=f.GetMethod("Sell",Any);
            var harmony=new HarmonyLib.Harmony("sailwind.smoke.virtualcrew.fallback");
            try
            {
                purchase.Invoke(pay,new object[]{47,77,100,0,3,"source"});
                NativeFallbackFixture.Settle=()=>sale.Invoke(pay,new object[]{47,250,0,9,new[]{7}});
                // Match the exact production priority and finalizer owner.
                harmony.Patch(target,prefix:new HarmonyLib.HarmonyMethod(f.GetMethod("BeforeDecision",Any)){priority=HarmonyLib.Priority.First},
                    finalizer:new HarmonyLib.HarmonyMethod(f.GetMethod("AfterDecision",Any)));
                harmony.Patch(target,prefix:new HarmonyLib.HarmonyMethod(f.GetMethod("VcStage",Any)){priority=HarmonyLib.Priority.Normal},
                    postfix:new HarmonyLib.HarmonyMethod(f.GetMethod("VcSettle",Any)));
                var run=new NativeFallbackFixture();
                NativeFallbackFixture.Allow=false;NativeFallbackFixture.NativeRuns=0;
                run.Sell();
                if(!NativeFallbackFixture.TakenByVendor||NativeFallbackFixture.Stage||!NativeFallbackFixture.VendorPostfix||
                    NativeFallbackFixture.NativeRuns!=0||!coins.SequenceEqual((int[])wallet.GetValue(null))||NativeFallbackFixture.BookTaken())
                    throw new Exception("Market baseline cancellation still booked the tracked crate and changed the wallet");
                NativeFallbackFixture.Allow=true;run.Sell();run.Sell();
                if(NativeFallbackFixture.TakenByVendor||NativeFallbackFixture.NativeRuns!=2||
                    ((int[])wallet.GetValue(null))[0]!=coins[0]-11||NativeFallbackFixture.BookTaken())
                    throw new Exception("Legitimate native fallback no longer pays its commission exactly once");
                // The native body can throw. The guard must not convert that into a permanent book claim.
                NativeFallbackFixture.Allow=false;NativeFallbackFixture.ThrowInVendorPrefix=true;
                try{run.Sell();throw new Exception("expected vendor selection failure");}
                catch(OperationCanceledException){}
                finally{NativeFallbackFixture.ThrowInVendorPrefix=false;}
                if(NativeFallbackFixture.BookTaken()||((int[])wallet.GetValue(null))[0]!=coins[0]-11)
                    throw new Exception("exception after canceled decision leaked book or commission");
                NativeFallbackFixture.Allow=true;
                NativeFallbackFixture.ThrowAfterSelection=true;
                try{run.Sell();throw new Exception("expected native selection failure");}
                catch(OperationCanceledException){}
                finally{NativeFallbackFixture.ThrowAfterSelection=false;NativeFallbackFixture.Pending.SetValue(null,null);}
                if(NativeFallbackFixture.BookTaken())throw new Exception("native failure leaked a book lease");
                // Cancel on the server while another integration holds the same official trade book.
                using((IDisposable)api.GetMethod("TakeOverTradeBook",Any).Invoke(null,new object[]{"other.mod"}))
                {
                    NativeFallbackFixture.Allow=false;run.Sell();
                    if(!NativeFallbackFixture.BookTaken())throw new Exception("canceled fallback released another mod's book");
                }
            }
            finally
            {
                harmony.UnpatchSelf();
                NativeFallbackFixture.Pending.SetValue(null,null);
                compat.GetField("_vc",Any).SetValue(null,original);wallet.SetValue(null,saved);
            }
        });
    }

    // The released VC stores a guessed purchase in a static field before BuyGood
    // completes. SaveablePrefab.RegisterToSave consumes this field by prefab ID,
    // so an exception before registration must not tag an unrelated later grant.
    private sealed class NativeWarehouseFailure
    {
        internal static object Adapter;
        internal static MethodInfo Finish, OldFinalizer;
        internal static FieldInfo Purchase, Sale;
        internal static Func<bool> Taken;
        internal static bool Throw, World, ForeignStages;
        internal static int Completed;
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void BuyGood(){if(Throw)throw new OperationCanceledException("native failure before registration");Completed++;}
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void SellGood(){if(Throw)throw new OperationCanceledException("native failure before settlement");Completed++;}
        private static FieldInfo Field(MethodBase original)=>original.Name=="BuyGood"?Purchase:Sale;
        internal static void Stage(MethodBase __originalMethod)
        {
            var pending=Field(__originalMethod);
            pending.SetValue(null,null);
            if(!Taken()||ForeignStages)pending.SetValue(null,Activator.CreateInstance(pending.FieldType,true));
        }
        internal static void Complete(MethodBase __originalMethod)
        {
            // Scene-dependent lookup replaced by the corresponding successful native
            // registration/settlement. Its terminal consumes the released pending field.
            Field(__originalMethod).SetValue(null,null);
        }
        internal static void End(MethodBase __originalMethod,Exception __exception)
        {
            if(Finish!=null)Finish.Invoke(Adapter,new object[]{null,World,__originalMethod.Name=="BuyGood",__exception});
            else OldFinalizer.Invoke(null,new object[]{null}); // actual pre-fix terminal
        }
    }

    private static void CheckWarehouseFailurePipeline(string mod,string core)
    {
        WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
        {
            var api=vendor.GetType("SailwindVirtualCrew.Api.CrewTrade",true);
            var native=vendor.GetType("SailwindVirtualCrew.CrewPayPatchState",true);
            var f=typeof(NativeWarehouseFailure);
            NativeWarehouseFailure.Adapter=adapter;
            NativeWarehouseFailure.Finish=t.GetMethod("FinishWarehouseTrade",Any);
            NativeWarehouseFailure.OldFinalizer=compat.GetMethod("VcEndTradeBook",Any);
            NativeWarehouseFailure.Purchase=native.GetField("PendingEconomyPurchase",Any);
            NativeWarehouseFailure.Sale=native.GetField("PendingEconomySale",Any);
            NativeWarehouseFailure.Taken=()=>(bool)api.GetProperty("TradeBookTaken",Any).GetValue(null);
            var harmony=new HarmonyLib.Harmony("sailwind.smoke.virtualcrew.failed-native-warehouse");
            try
            {
                var run=new NativeWarehouseFailure();
                NativeWarehouseFailure.World=true;
                NativeWarehouseFailure.Completed=0;
                foreach(bool buy in new[]{true,false})
                {
                    var target=f.GetMethod(buy?"BuyGood":"SellGood",Any);
                    harmony.Patch(target,prefix:new HarmonyLib.HarmonyMethod(f.GetMethod("Stage",Any)){priority=HarmonyLib.Priority.Normal},
                        postfix:new HarmonyLib.HarmonyMethod(f.GetMethod("Complete",Any)),
                        finalizer:new HarmonyLib.HarmonyMethod(f.GetMethod("End",Any)));
                    var pending=buy?NativeWarehouseFailure.Purchase:NativeWarehouseFailure.Sale;
                    var opposite=buy?NativeWarehouseFailure.Sale:NativeWarehouseFailure.Purchase;
                    object untouched=Activator.CreateInstance(opposite.FieldType,true);opposite.SetValue(null,untouched);
                    Action call=buy?(Action)run.BuyGood:run.SellGood;
                    void Fail(){try{call();throw new Exception("expected original failure");}catch(OperationCanceledException){}}
                    NativeWarehouseFailure.Throw=true;
                    Fail();
                    if(pending.GetValue(null)!=null||!ReferenceEquals(untouched,opposite.GetValue(null)))
                        throw new Exception("native exception leaves a pending receipt for an unrelated future registration or clears the opposite action");
                    NativeWarehouseFailure.Throw=false;call();
                    if(pending.GetValue(null)!=null||!ReferenceEquals(untouched,opposite.GetValue(null)))
                        throw new Exception("successful native settlement changed");
                    NativeWarehouseFailure.Throw=true;
                    using((IDisposable)api.GetMethod("TakeOverTradeBook",Any).Invoke(null,new object[]{"other.mod"}))
                    {
                        NativeWarehouseFailure.ForeignStages=true;Fail();
                        if(pending.GetValue(null)==null||!NativeWarehouseFailure.Taken())throw new Exception("another trade book's pending receipt was erased");
                        NativeWarehouseFailure.ForeignStages=false;
                    }
                    NativeWarehouseFailure.World=false;Fail();
                    if(pending.GetValue(null)==null)throw new Exception("Co-op changed unhosted native trade");
                    pending.SetValue(null,null);opposite.SetValue(null,null);NativeWarehouseFailure.World=true;
                }
                if(NativeWarehouseFailure.Completed!=2||NativeWarehouseFailure.Taken())throw new Exception("native success count / book ownership changed");
            }
            finally
            {
                harmony.UnpatchSelf();
                NativeWarehouseFailure.Purchase.SetValue(null,null);
                NativeWarehouseFailure.Sale.SetValue(null,null);
            }
        });
    }

    // Exercise the released payroll implementation, not a local reimplementation of its prices or percentages.
    private sealed class VendorPort : System.Runtime.Remoting.Proxies.RealProxy
    {
        private readonly Func<string,object[],object> _call;
        private readonly Type _contract;
        internal VendorPort(Type contract,Func<string,object[],object> call):base(contract){_contract=contract;_call=call;}
        public override System.Runtime.Remoting.Messaging.IMessage Invoke(System.Runtime.Remoting.Messaging.IMessage message)
        {
            var call=(System.Runtime.Remoting.Messaging.IMethodCallMessage)message;
            try{return new System.Runtime.Remoting.Messaging.ReturnMessage((call.MethodName=="GetType"?_contract:_call(call.MethodName,call.Args)),null,0,call.LogicalCallContext,call);}
            catch(Exception e){return new System.Runtime.Remoting.Messaging.ReturnMessage(e,call);}
        }
    }

    private static void WithWalletFixture(Action<Assembly,Assembly> run)
    {
        string game=Environment.GetEnvironmentVariable("SAILWIND_GAME_DIR")??@"D:\SteamLibrary\steamapps\common\Sailwind";
        ResolveEventHandler resolver=(s,e)=>
        {
            string name=new AssemblyName(e.Name).Name;
            foreach(var dir in new[]{Path.GetDirectoryName(ItemReliabilityTests.PluginPath()),Path.Combine(game,@"Sailwind_Data\Managed"),Path.Combine(game,@"BepInEx\core")})
            {
                string candidate=Path.Combine(dir,name+".dll");
                if(File.Exists(candidate))return Assembly.LoadFrom(candidate);
            }
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve+=resolver;
        try
        {
            var native=Assembly.LoadFrom(Path.Combine(game,@"Sailwind_Data\Managed\Assembly-CSharp.dll"));
            run(native,Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath())));
        }
        finally { AppDomain.CurrentDomain.AssemblyResolve-=resolver; }
    }

    // Actual client wallet entry points and local book completion, in a managed fixture.
    // No Unity gameplay, network sends, real save or wallet operations.
    private static void ExerciseBookWallet(Assembly game, Assembly plugin, bool recovery, bool sale,
        bool accepted, bool captainCurrent, bool walletModeCurrent, Action completed)
    {
        var walletType=plugin.GetType("SailwindCoop.Sync.WalletSync",true);
        var playing=game.GetType("GameState",true).GetField("playing",Any);
        var coins=game.GetType("PlayerGold",true).GetField("currency",Any);
        var oldPlaying=playing.GetValue(null);var oldCoins=coins.GetValue(null);
        var instance=walletType.GetProperty("Instance",Any);var oldInstance=instance.GetValue(null);
        try
        {
            playing.SetValue(null,true);
            var live=new[]{sale?120:80,0,0,0};
            coins.SetValue(null,live);
            var wallet=Activator.CreateInstance(walletType,true);
            var pending=(IList)walletType.GetField("_dedicatedPending",Any).GetValue(wallet);
            var pendingType=walletType.GetNestedType("DedicatedPendingDelta",Any);
            var receiptType=plugin.GetType("SailwindCoop.Net.OperationReceiptMsg",true);
            var stateType=plugin.GetType("SailwindCoop.Net.WalletStateMsg",true);
            var paymentType=plugin.GetType("SailwindCoop.Sync.VirtualCrewBookPayment",true);
            var request=Guid.NewGuid();
            // Price was applied locally but the recovery charge may only appear in the server balance.
            int balance=(accepted?live[0]:100)-(recovery?10:0);
            int completions=0;
            Action apply=()=>{
                if(live[0]!=balance)throw new Exception("book callback preceded authoritative balance");
                ++completions;completed();
                if(sale)live[0]-=7;
            };
            var payment=Activator.CreateInstance(paymentType,Any,null,new object[]{request,(Func<bool>)(()=>captainCurrent),apply},null);
            var paymentRow=Activator.CreateInstance(pendingType);
            void Set(object o,string field,object value)=>o.GetType().GetField(field,Any).SetValue(o,value);
            Set(paymentRow,"Seq",1u);Set(paymentRow,"WasShared",false);
            Set(paymentRow,"Delta",new[]{sale?20:-20,0,0,0});Set(paymentRow,"CrewBook",payment);
            pending.Add(paymentRow);
            var receipt=Activator.CreateInstance(receiptType);
            Set(receipt,"ClientRequestGuid",request);Set(receipt,"Status",accepted?(byte)0:(byte)2);
            Set(receipt,"OperationId",accepted?25UL:0UL);
            walletType.GetMethod("ObserveNativeBookReceipt",Any).Invoke(wallet,new[]{receipt});
            if(live[0]!=(sale?120:80))throw new Exception("book changed before balance");
            var state=Activator.CreateInstance(stateType);
            Set(state,"Currency",new[]{balance,0,0,0});Set(state,"Shared",!walletModeCurrent);Set(state,"AckSeq",1u);
            if(recovery)
            {
                Set(state,"AckSeq",0u);
                if((bool)walletType.GetMethod("ApplyNativeRescueWallet",Any).Invoke(wallet,new[]{state})||pending.Count!=1)
                    throw new Exception("Recover lost a payment not covered by the cumulative wallet ACK");
                Set(state,"AckSeq",1u);
                if(!(bool)walletType.GetMethod("ApplyNativeRescueWallet",Any).Invoke(wallet,new[]{state}))
                    throw new Exception("Recover refused a settled balance");
            }
            else walletType.GetMethod("ApplyDedicatedSnapshot",Any).Invoke(wallet,new[]{state});
            int expected=balance-(accepted&&captainCurrent&&walletModeCurrent&&sale?7:0);
            if(live[0]!=expected||pending.Count!=0||completions!=(accepted&&captainCurrent&&walletModeCurrent?1:0))
                throw new Exception("wrong final wallet balance or missing/duplicated book completion after ACK");
            // A repeated completion of the already-discharged receipt must be inert.
            walletType.GetMethod("ObserveNativeBookReceipt",Any).Invoke(wallet,new[]{receipt});
            if(walletModeCurrent) paymentType.GetMethod("Finish",Any).Invoke(payment,null);
            Set(state,"Currency",new[]{expected,0,0,0});
            walletType.GetMethod("ApplyDedicatedSnapshot",Any).Invoke(wallet,new[]{state});
            if(live[0]!=expected||completions!=(accepted&&captainCurrent&&walletModeCurrent?1:0))
                throw new Exception("completion repeated the book entry or commission");
        }
        finally
        {
            coins.SetValue(null,oldCoins);playing.SetValue(null,oldPlaying);instance.SetValue(null,oldInstance);
        }
    }

    private static void WithReleased(string mod,string core,Action<string,Assembly,Assembly,Assembly,Type,object,Type> run)
    {
        string game=Environment.GetEnvironmentVariable("SAILWIND_GAME_DIR")??@"D:\SteamLibrary\steamapps\common\Sailwind";
        ResolveEventHandler resolver=(s,e)=>
        {
            string name=new AssemblyName(e.Name).Name;
            if(name=="SailwindVirtualCrew.Core")return Assembly.LoadFrom(core);
            if(name=="SailwindVirtualCrew")return Assembly.LoadFrom(mod);
            foreach(var dir in new[]{Path.GetDirectoryName(ItemReliabilityTests.PluginPath()),Path.Combine(game,@"Sailwind_Data\Managed"),Path.Combine(game,@"BepInEx\core"),Path.Combine(game,@"BepInEx\plugins")})
            {string candidate=Path.Combine(dir,name+".dll");if(File.Exists(candidate))return Assembly.LoadFrom(candidate);}
            return null;
        };
        AppDomain.CurrentDomain.AssemblyResolve+=resolver;
        try
        {
            var coreAsm=Assembly.LoadFrom(core);var vendor=Assembly.LoadFrom(mod);
            var a=Assembly.Load(File.ReadAllBytes(ItemReliabilityTests.PluginPath()));var t=a.GetType("SailwindCoop.Sync.VirtualCrew043Native",true);
            var adapter=Activator.CreateInstance(t,Any,null,new object[]{vendor},null);
            var compat=a.GetType("SailwindCoop.Sync.VirtualCrewCompat",true);
            run(game,vendor,coreAsm,a,t,adapter,compat);
        }
        finally{AppDomain.CurrentDomain.AssemblyResolve-=resolver;}
    }
}
