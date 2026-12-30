using System.Reflection;
using System.Reflection.Emit;
using System.Security.Cryptography;
using Mono.Cecil;
using Mono.Cecil.Cil;
using SailwindCoop.WorldServer;
using EOp = System.Reflection.Emit.OpCode;

if (args.Length != 2) { Console.Error.WriteLine("Usage: EconomyOverhaulPriceWitness <released EO 1.3.3 DLL> <built SailwindCoop.dll>"); return 2; }
using var source = File.OpenRead(args[0]);
if(Convert.ToHexStringLower(SHA256.HashData(source)) != "428aaf5168c69e8097678ecf25442588d716d767a96a65bcfa7bc127f1a69ec2") { Console.Error.WriteLine("Wrong EO pricing release."); return 2; }
source.Position = 0;
using var eo = ModuleDefinition.ReadModule(source);
int checkedUnits=0;
try
{
    // CouncilFull is initialized from the actual release's embedded numeric data, never from a save.
    var ctor=eo.GetType("EconomyOverhaul.Rules").Methods.Single(x=>x.Name==".cctor").Body.Instructions;
    var store=ctor.Single(i=>i.OpCode.Code==Code.Stsfld && i.Operand is FieldReference f && f.Name=="CouncilFull");
    var token=store.Previous?.Previous;
    if(token?.OpCode.Code!=Code.Ldtoken || token.Operand is not FieldDefinition packed || packed.InitialValue?.Length!=40)
        throw new InvalidDataException("CouncilFull initialization differs.");
    NumericSource.Weights=Enumerable.Range(0,5).Select(i=>BitConverter.Int64BitsToDouble(
        System.Buffers.Binary.BinaryPrimitives.ReadInt64LittleEndian(packed.InitialValue.AsSpan(i*8,8)))).ToArray();
    var nativePart = Extract<Func<int,bool,double>>("CouncilTrade","Part",2);
    var nativeStep = Extract<Func<int,double>>("CouncilTrade","Step",1);
    var nativeFee = Extract<Func<double,int,double>>("Fx","FeeAt",2);
    var rawOf = Extract<Func<int,double,int>>("CouncilTrade","Raw",2);
    var resale = Extract<Func<int,int,double,double,int>>("Rules","ResaleRaw",4);
    var quote = Extract<Func<double,int,double[],double>>("FxRules","Quote",3);
    var coins = Extract<Func<double,bool,double,int>>("FxRules","Coins",3);
    var up = Extract<Func<double,int>>("FxRules","CoinsUp",1);
    // Compare the actual released low-level numeric instructions, not two copies of the settlement algorithm.
    // State is explicit and synthetic: no Unity object or saved player/world is opened here.
    foreach(bool buy in new[]{true,false})
    foreach(int market in new[]{0,1,25,90,100,101,103,1013,47815})
    foreach(double bonus in new[]{-1.0,0.0,0.5,1.0,2.0})
    foreach(double rate in new[]{0.5,1.0,1.25,1.9375})
    foreach(double factor in new[]{0.75,1.0})
    foreach(double fee in new[]{0d,0.001d,0.0475d})
    foreach(bool same in buy ? new[]{false} : new[]{false,true})
    foreach(bool gold in new[]{false,true})
    {
        NumericSource.BonusValue=bonus;
        var part=nativePart(0,buy);
        var adjusted=rawOf(market,part);
        double paid=37.0/1.125; float cut=0.66f;
        if(!buy && same) adjusted=resale(adjusted,market,paid,cut);
        var amount=quote(adjusted,1,new[]{1d,rate,2d,1d});
        int gross=gold ? up(amount) : coins(amount,buy,0d);
        if(!buy) gross=gold ? up(gross*factor) : (int)Math.Floor(gross*factor);
        int expected=gold ? up(gross*(buy?1+fee:1-fee)) : coins(gross,buy,fee);
        if(!EoObservedCouncilPrice133.TryUnit(market,buy,bonus,rate,factor,fee,gold,same,paid,cut,out var gotRaw,out var gotGross,out var got) ||
            adjusted!=gotRaw || gross!=gotGross || expected!=got) throw new InvalidDataException($"Mismatch: buy={buy} market={market}, native={adjusted}/{gross}/{expected} predicted={gotRaw}/{gotGross}/{got}.");
        checkedUnits++;
    }
    foreach(double bad in new[]{double.NaN,double.NegativeInfinity,double.PositiveInfinity,-1d,0d})
        if(EoObservedCouncilPrice133.TryUnit(3,true,0,bad,1,0,false,false,0,0,out _,out _,out _)) throw new InvalidDataException("Invalid smooth FX accepted.");
    var inadmissible = new (int market, double bonus, double condition, double fee, double paid, float cut)[] {
        (int.MaxValue, 1, 1, 0, 0, 0.1f), (100, double.MaxValue, 1, 0, 0, 0.1f),
        (100, double.NaN, 1, 0, 0, 0.5f), (100, 0, double.NaN, 0, 0, 0.5f),
        (100, 0, 1, double.PositiveInfinity, 0, 0.5f), (100, 0, 1, 0, -1, 0.5f),
        (100, 0, 1, 0, double.PositiveInfinity, 0.5f), (100, 0, 1, 0, double.NaN, 0.5f),
        (100, 0, 1, 0, 0, float.NaN), (100, 0, 1, 0, 0, 1.01f) };
    foreach (var b in inadmissible)
        if (EoObservedCouncilPrice133.TryUnit(b.market,false,b.bonus,1,b.condition,b.fee,false,true,b.paid,b.cut,out _,out _,out _))
            throw new InvalidDataException("A later same-port cap must not mask unrepresentable native terms.");
    int nativeLargeBasis=resale(100,100,double.MaxValue,0.5);
    if (!EoObservedCouncilPrice133.TryUnit(100,false,0,1,1,0,false,true,double.MaxValue,0.5f,out var largeRaw,out _,out _) ||
        nativeLargeBasis!=largeRaw) throw new InvalidDataException("A large but finite financed basis should keep the native bounded price.");
    int stockCases=0;
    foreach(double boon in new[]{0d,3.75,50d,99.999,150d})
    {
        NumericSource.BoonValue=boon;
        var step=nativeStep(0);
        if(step!=Math.Max(.1,1-boon/100) || nativeFee(.05,0)!=.05*Math.Max(0,1-boon/100))
            throw new InvalidDataException("Council stock step or fee boon changed.");
        foreach(bool buy in new[]{false,true})
        {
            double cursor=17.625f;
            for(int i=0;i<20;i++)
            {
                if(!EoObservedCouncilPrice133.TryPreviewSupply(17.625f,step,buy,i,out var sample) ||
                   sample!=(float)(cursor+(buy?0d:1d))) throw new InvalidDataException("Wrong preview supply or sale +1.");
                cursor += buy ? -step : step;
                stockCases++;
            }
        }
    }
    using var coop=ModuleDefinition.ReadModule(args[1]);
    var compat=coop.GetType("SailwindCoop.Sync.EconomyOverhaulCompat");
    var hook=compat.Methods.Single(x=>x.Name=="ObserveCouncilPriceResult");
    var install=compat.Methods.Single(x=>x.Name=="InstallCouncilPriceObservation");
    var calls=hook.Body.Instructions.Where(i=>i.Operand is MethodReference).Select(i=>((MethodReference)i.Operand).Name).ToHashSet();
    if(!calls.Contains("get_CanUseSoloWorldFiles") || !calls.Contains("TryUnit") || !calls.Contains("TryPreviewSupply") ||
       calls.Overlaps(new[]{"Execute","ReadFx","FxState","Track","Ensure","Send","CommitCargo","QuoteCargo"}) ||
       !install.Body.Instructions.Any(i=>i.Operand is MethodReference x && x.Name=="GetCommandLineArgs") ||
       !install.Body.Instructions.Any(i=>i.Operand is MethodReference x && x.Name=="ResolveReferenceOutput"))
        throw new InvalidDataException("Optional offline native observer confinement changed.");
    var nativeBulk=eo.GetType("EconomyOverhaul.BulkTrade");
    var nativeCalls=nativeBulk.Methods.Single(x=>x.Name=="Quote").Body.Instructions.Select(i=>i.Operand).OfType<MethodReference>().ToArray();
    var nativeExecute=nativeBulk.Methods.Single(x=>x.Name=="Execute").Body.Instructions.Select(i=>i.Operand).OfType<MethodReference>().ToArray();
    if(!new[]{"Step","Part","Raw","Sale"}.All(n=>nativeCalls.Any(x=>x.DeclaringType.Name=="CouncilTrade" && x.Name==n)) ||
       !nativeCalls.Any(x=>x.DeclaringType.Name=="Fx" && x.Name=="Quote") ||
       !new[]{"Moved","Bought"}.All(n=>nativeExecute.Any(x=>x.DeclaringType.Name=="CouncilTrade" && x.Name==n)))
        throw new InvalidDataException("Ordinary native buy/sell wiring changed.");
    Console.WriteLine($"EO 1.3.3: {checkedUnits}/{checkedUnits} unit prices; {stockCases}/{stockCases} fractional supply samples; 5/5 invalid FX; {inadmissible.Length}/{inadmissible.Length} invalid sale terms; compiled observer and native call paths checked. Actual release arithmetic, synthetic world inputs; no game, order or deployment."); return 0;
}
catch(Exception ex) { Console.Error.WriteLine($"{checkedUnits} units passed before failure: {ex.Message}"); return 1; }

// Do not load the vendor module or game into the CLR. Re-emit only the named, closed arithmetic
// functions of declared primitive inputs. The only injected context is a numeric council bonus/boon
// and the five weights decoded from this release. No static constructor or Unity method is run.
T Extract<T>(string owner,string name,int arity) where T:Delegate
{
    var m=eo.GetType("EconomyOverhaul."+owner)?.Methods.Single(x=>x.Name==name && x.Parameters.Count==arity);
    if(m?.HasBody!=true || !m.IsStatic || m.Body.HasExceptionHandlers) throw new InvalidDataException(name);
    var runtimeOps=typeof(System.Reflection.Emit.OpCodes).GetFields(BindingFlags.Public|BindingFlags.Static)
        .Select(f=>(EOp)f.GetValue(null)).GroupBy(o=>o.Value).ToDictionary(g=>g.Key,g=>g.First());
    Type Clr(TypeReference t) => t.FullName switch { "System.Int32"=>typeof(int), "System.Double"=>typeof(double), "System.Single"=>typeof(float),
        "System.Boolean"=>typeof(bool),"System.Double[]"=>typeof(double[]),"System.String"=>typeof(string),"System.Math"=>typeof(Math),
        "System.MidpointRounding"=>typeof(MidpointRounding),"System.OverflowException"=>typeof(OverflowException), _=>throw new NotSupportedException(t.FullName) };
    var dm=new DynamicMethod(owner+name,Clr(m.ReturnType),m.Parameters.Select(p=>Clr(p.ParameterType)).ToArray(),typeof(Program).Module,true);
    var il=dm.GetILGenerator(); var locals=m.Body.Variables.Select(v=>il.DeclareLocal(Clr(v.VariableType))).ToArray();
    var labels=m.Body.Instructions.ToDictionary(i=>i,i=>il.DefineLabel());
    foreach(var i in m.Body.Instructions)
    {
        il.MarkLabel(labels[i]); var op=runtimeOps[i.OpCode.Value];
        switch(i.Operand)
        {
            case FieldReference f when op==System.Reflection.Emit.OpCodes.Ldsfld && f.FullName=="System.Double[] EconomyOverhaul.Rules::CouncilFull":
                il.Emit(op,typeof(NumericSource).GetField(nameof(NumericSource.Weights))); break;
            case MethodReference c when op==System.Reflection.Emit.OpCodes.Call && c.DeclaringType.FullName=="EconomyOverhaul.FleetTraderEntry/Council" &&
                (c.Name=="Bonus" || c.Name=="Boon") && c.Parameters.Count==2:
                il.Emit(op,typeof(NumericSource).GetMethod(c.Name)); break;
            case MethodReference c:
                var t=Clr(c.DeclaringType); var a=c.Parameters.Select(p=>Clr(p.ParameterType)).ToArray();
                if (op==System.Reflection.Emit.OpCodes.Newobj && t==typeof(OverflowException)) {il.Emit(op,t.GetConstructor(a));break;}
                if (op!=System.Reflection.Emit.OpCodes.Call || !((t==typeof(Math) && new[]{"Round","Min","Max","Floor","Ceiling"}.Contains(c.Name)) ||
                    (t==typeof(double) && new[]{"IsNaN","IsInfinity"}.Contains(c.Name)))) throw new NotSupportedException(c.FullName);
                il.Emit(op,t.GetMethod(c.Name,BindingFlags.Static|BindingFlags.Public,null,a,null)); break;
            case Instruction target: il.Emit(op,labels[target]); break;
            case VariableDefinition v: il.Emit(op,locals[v.Index]); break;
            case ParameterDefinition p: il.Emit(op,(short)p.Index); break;
            case double d: il.Emit(op,d); break;
            case float f: il.Emit(op,f); break;
            case int n: il.Emit(op,n); break;
            case sbyte b: il.Emit(op,b); break;
            case string s: il.Emit(op,s); break;
            case null: il.Emit(op); break;
            default: throw new NotSupportedException(i.OpCode.Name);
        }
    }
    return (T)dm.CreateDelegate(typeof(T));
}
internal static class NumericSource
{
    public static double[] Weights;
    public static double BonusValue,BoonValue;
    public static double Bonus(int region,int role) => region==0 && (role==0||role==1) ? BonusValue : throw new InvalidDataException("Unexpected trading council seat.");
    public static double Boon(int region,int source) => region==0 && (source==0||source==5) ? BoonValue : throw new InvalidDataException("Unexpected council origin.");
}
