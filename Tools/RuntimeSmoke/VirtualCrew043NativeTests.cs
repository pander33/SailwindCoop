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
        string mod=Environment.GetEnvironmentVariable("SAILWIND_VCREW043_PLUGIN"),core=Environment.GetEnvironmentVariable("SAILWIND_VCREW043_CORE");
        if(string.IsNullOrEmpty(mod)||string.IsNullOrEmpty(core)){Console.WriteLine("SKIP Virtual Crew 0.4.3 released managed binder: set SAILWIND_VCREW043_PLUGIN and SAILWIND_VCREW043_CORE.");return;}
        test("Virtual Crew 0.4.3: released plugin and Core instantiate the shipping roster, payday and native save bindings", () =>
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
            }
            finally{AppDomain.CurrentDomain.AssemblyResolve-=resolver;}
        });
    }
}
