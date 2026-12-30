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
        test("Virtual Crew 0.4.3: canceled authoritative buy and sale change no wallet or native pending record; exceptions release only our trade book", () =>
        {
            WithReleased(mod,core,(game,vendor,coreAsm,a,t,adapter,compat)=>
            {
                var api=vendor.GetType("SailwindVirtualCrew.Api.CrewTrade",true);
                bool Taken()=>(bool)api.GetProperty("TradeBookTaken",Any).GetValue(null);
                var state=vendor.GetType("SailwindVirtualCrew.CrewPayPatchState",true);
                var guarded=t.GetMethod("EnterServerTradeBook",Any)??throw new Exception("native no-original postfix can still book a declined cargo sale");
                var close=compat.GetMethod("VcEndTradeBook",Any)??throw new Exception("no exception-safe release");
                IDisposable Enter(bool authoritative)=>(IDisposable)guarded.Invoke(adapter,new object[]{authoritative});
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
                        finally{close.Invoke(null,new object[]{lease});}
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
                        finally{close.Invoke(null,new object[]{lease});}
                        if(!Taken())throw new Exception("disposed another mod's trade-book claim");
                    }
                    close.Invoke(null,new object[]{null});
                    if(Taken()||Enter(false)!=null)throw new Exception("native fallback suppressed after exception");
                }
                finally{wallet.SetValue(null,original);}
            });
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
