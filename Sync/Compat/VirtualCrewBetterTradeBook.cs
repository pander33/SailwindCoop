using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    // Exact released BetterTradeBook 1.0.1. The native Execute has no committed
    // callback: it registers purchases before placement and its failed quote
    // still returns through EconomyUI's Harmony postfixes.
    internal sealed class VirtualCrewBetterTradeBook
    {
        private static readonly Guid ReleasedModule=new Guid("264bc38f-ed9a-493f-87a9-ecbdebc9c393");
        private const string ReleasedExecuteSha="3A5ED4532E9B1C38CAC6E60398882087A4B4CA52F0C289DB6801BCDDC6E3FBFB";
        private readonly FieldInfo _units,_currency,_count,_action,_cargo,_price;

        private VirtualCrewBetterTradeBook(MethodBase method)
        {
            var a=method.DeclaringType.Assembly;
            Type batch=a.GetType("BetterTradeBook.TradeBatch",true),unit=a.GetType("BetterTradeBook.TradeUnit",true);
            _units=AccessTools.Field(batch,"Units");_currency=AccessTools.Field(batch,"Currency");
            _count=AccessTools.Field(batch,"Count");_action=AccessTools.Field(batch,"Action");
            _cargo=AccessTools.Field(unit,"Cargo");_price=AccessTools.Field(unit,"Price");
            if(_units?.FieldType!=typeof(List<>).MakeGenericType(unit)||_currency?.FieldType!=typeof(int)||
                _count?.FieldType!=typeof(int)||_action?.FieldType!=method.GetParameters()[1].ParameterType||
                _cargo?.FieldType!=typeof(Good)||_price?.FieldType!=typeof(int))throw new MissingMemberException("BTB native committed unit fields");
        }

        internal static VirtualCrewBetterTradeBook Bind(MethodBase method)
        {
            if(method==null||method.Module.ModuleVersionId!=ReleasedModule||
                method.DeclaringType.FullName!="BetterTradeBook.BulkTrade"||method.Name!="Execute"||
                !(method is MethodInfo m)||m.ReturnType!=typeof(void))return null;
            var p=method.GetParameters();
            var body=method.GetMethodBody();
            if(p.Length!=3||p[0].ParameterType!=typeof(EconomyUI)||p[1].ParameterType.FullName!="BetterTradeBook.TradeAction"||
                p[2].ParameterType!=typeof(int)||body==null||body.LocalVariables.Count!=24||
                body.LocalVariables[0].LocalType.FullName!="BetterTradeBook.TradeBatch"||
                body.LocalVariables[4].LocalType!=typeof(List<Good>))return null;
            using(var sha=System.Security.Cryptography.SHA256.Create())
                if(BitConverter.ToString(sha.ComputeHash(body.GetILAsByteArray())).Replace("-","")!=ReleasedExecuteSha)return null;
            return new VirtualCrewBetterTradeBook(method);
        }

        // Successful transaction leaves its protected block to the nop after
        // resetting Executing in finally. Both failure handlers return elsewhere.
        // Leave the native labels and exception boundaries on their own instructions.
        internal static IEnumerable<CodeInstruction> InsertCompletion(IEnumerable<CodeInstruction> instructions,MethodBase original)
        {
            var code=instructions.ToList();
            if(Bind(original)==null)throw new InvalidOperationException("Unqualified BetterTradeBook release.");
            var field=AccessTools.Field(original.DeclaringType,"Executing");
            var anchors=Enumerable.Range(1,code.Count-3).Where(i=>
                code[i-1].opcode==OpCodes.Ldc_I4_0&&code[i].opcode==OpCodes.Stsfld&&Equals(code[i].operand,field)&&
                code[i+1].opcode==OpCodes.Endfinally&&code[i+2].opcode==OpCodes.Nop).ToArray();
            if(anchors.Length!=1)throw new InvalidOperationException("Unable to identify BetterTradeBook success boundary.");
            int target=anchors[0]+2;
            if(code[target+1].opcode!=OpCodes.Ldc_I4_0||
                code.Take(target).Count(i=>(i.opcode==OpCodes.Leave||i.opcode==OpCodes.Leave_S)&&
                i.operand is Label label&&code[target].labels.Contains(label))!=1||
                code.Count(i=>i.operand is Label label&&code[target].labels.Contains(label))!=1)
                throw new InvalidOperationException("Unqualified BetterTradeBook committed branch.");
            var created=code.Select(i=>i.operand as LocalBuilder).FirstOrDefault(local=>local!=null&&local.LocalIndex==4);
            if(created==null)throw new InvalidOperationException("Missing native Good list local.");
            code.InsertRange(target+1,new[]{
                new CodeInstruction(OpCodes.Ldloc_0),new CodeInstruction(OpCodes.Ldloc_S,created),
                new CodeInstruction(OpCodes.Ldarg_1),new CodeInstruction(OpCodes.Ldarg_2),
                new CodeInstruction(OpCodes.Call,AccessTools.DeclaredMethod(typeof(VirtualCrewCompat),"BtbCommitted"))});
            return code;
        }

        // Read the native committed TradeBatch, never infer a price from aggregate
        // wallet movement or from a new quote after stock has changed.
        internal bool Record(object batch,IList created,int action,int count,Func<object,int> identity,
            Action<object,int,int,bool> settle)
        {
            if(batch==null||count<1||count>20||(action!=0&&action!=1)||
                (int)_count.GetValue(batch)!=count||Convert.ToInt32(_action.GetValue(batch))!=action||
                !(_units.GetValue(batch) is IList units)||units.Count!=count||created==null||
                (action==0?created.Count!=count:created.Count!=0))return false;
            int currency=(int)_currency.GetValue(batch);
            if(currency<0||currency>3)return false;
            var ids=new HashSet<int>();var items=new object[count];var prices=new int[count];
            for(int i=0;i<count;i++)
            {
                object unit=units[i];if(unit==null)return false;
                object item=action==0?created[i]:_cargo.GetValue(unit);
                if(item==null)return false;
                int id=identity(item);if(id<=0||!ids.Add(id))return false;
                int price=(int)_price.GetValue(unit);if(price<0)return false;
                items[i]=item;prices[i]=price;
            }
            for(int i=0;i<count;i++)settle(items[i],prices[i],currency,action==0);
            return true;
        }
    }
}
