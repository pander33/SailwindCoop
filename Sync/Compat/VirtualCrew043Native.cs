using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using Wire=SailwindCoop.Net.VirtualCrewPayrollWire;

namespace SailwindCoop.Sync
{
    // 0.4.3 moved Crewman into its Core assembly and ToSaveData into an extension. Use the vendor's
    // own JSON mapper: Unity JsonUtility silently drops dictionaries (e.g. officers and cargo records).
    internal sealed class VirtualCrew043Native
    {
        private readonly Type manager, crewData, vesselData, cargoData;
        private readonly MethodInfo serialize, deserialize, toSave, restoreCrew, restorePay, getCargo;
        private readonly PropertyInfo roster, all, vessels, payroll, salary, shares, unpaid, lastShare;
        private readonly MethodInfo nativeCapture,nativeToJson,nativeFromJson,nativeRestore;
        private readonly FieldInfo dataId;
        private readonly Func<string,IDisposable> takeTradeBook;
        private readonly Func<bool> tradeBookTaken;
        private readonly Action<ShipItem,int,int> bookPurchase,bookSale;
        private readonly FieldInfo pendingPurchase,pendingSale,bookTakers;
        private readonly Func<object> getManager;
        private readonly PropertyInfo memberId;
        private readonly FieldInfo[] postings;
        internal readonly MethodInfo SalaryHook, HireHook, CanHireHook, PostHook, FireHook, PurseRecord, SaveHook, LoadHook;
        private static Type Need(Assembly a,string name)=>a.GetType("SailwindVirtualCrew."+name,true);
        private static MethodInfo Method(Type t,string n,params Type[] args)=>AccessTools.DeclaredMethod(t,n,args)??throw new MissingMethodException(t.FullName,n);
        private static PropertyInfo Prop(Type t,string name)=>AccessTools.Property(t,name)??throw new MissingMemberException(t.FullName,name);
        private static FieldInfo Field(Type t,string name)=>AccessTools.Field(t,name)??throw new MissingFieldException(t.FullName,name);
        internal VirtualCrew043Native(Assembly a)
        {
            manager=Need(a,"VirtualCrewManager");crewData=Need(a,"CrewmanSaveData");vesselData=Need(a,"VesselSaveData");cargoData=Need(a,"CargoPaySaveData");
            getManager=(Func<object>)Delegate.CreateDelegate(typeof(Func<object>),Prop(manager,"Instance").GetGetMethod());roster=Prop(manager,"Roster");all=Prop(roster.PropertyType,"All");
            vessels=Prop(manager,"AllVesselsData");payroll=Prop(manager,"Payroll");Type pay=payroll.PropertyType,member=all.PropertyType.GetGenericArguments().Single();
            Type json=pay.Assembly.GetType("SailwindVirtualCrew.Core.Json.JsonData",true);
            serialize=Method(json,"Serialize",typeof(object),typeof(bool));deserialize=Method(json,"Deserialize",typeof(string),typeof(Type));
            dataId=Field(crewData,"id");toSave=Method(Need(a,"CrewmanSave"),"ToSaveData",member);
            restoreCrew=Method(manager,"RestoreShipCrew",typeof(List<>).MakeGenericType(crewData));
            Type cargoDict=typeof(Dictionary<,>).MakeGenericType(typeof(int),cargoData);
            getCargo=Method(manager,"GetCargoPayRecordsSnapshot");restorePay=Method(manager,"RestorePayData",typeof(int),typeof(int[]),typeof(int[]),cargoDict,typeof(int),typeof(int?));
            salary=Prop(pay,"TotalSalaryPaidByCurrency");shares=Prop(pay,"TotalSharePaidByCurrency");unpaid=Prop(pay,"UnpaidDays");lastShare=Prop(pay,"LastShareDay");
            postings=new[]{Field(vesselData,"postedCrewIds"),Field(vesselData,"inactiveCrewIds"),Field(vesselData,"crewRestLocations")};
            memberId=Prop(member,"Id");CanHireHook=Method(manager,"CanHireCrew",member,typeof(string).MakeByRefType(),typeof(string));
            PostHook=Method(manager,"PostCrew",member,typeof(string),typeof(string).MakeByRefType());
            HireHook=Method(manager,"HireCrew",member,typeof(string));FireHook=Method(manager,"FireCrew",member);
            SalaryHook=Method(pay,"PayDailySalaries",typeof(int));
            PurseRecord=Method(Need(a,"GameMoney"),"Record",typeof(int),typeof(int));
            Type io=Need(a,"ModSaveIO"),save=Need(a,"VirtualCrewSaveData");
            nativeCapture=Method(io,"Capture");nativeToJson=Method(io,"ToJson",save);
            nativeFromJson=Method(io,"FromJson",typeof(string));nativeRestore=Method(io,"Restore",save);
            var book=a.GetType("SailwindVirtualCrew.Api.CrewTrade",true);
            var marketLease=Method(book,"TakeOverTradeBook",typeof(string));
            takeTradeBook=(Func<string,IDisposable>)Delegate.CreateDelegate(typeof(Func<string,IDisposable>),marketLease);
            tradeBookTaken=(Func<bool>)Delegate.CreateDelegate(typeof(Func<bool>),Prop(book,"TradeBookTaken").GetGetMethod(true));
            bookPurchase=(Action<ShipItem,int,int>)Delegate.CreateDelegate(typeof(Action<ShipItem,int,int>),Method(book,"RecordPurchase",typeof(ShipItem),typeof(int),typeof(int)));
            bookSale=(Action<ShipItem,int,int>)Delegate.CreateDelegate(typeof(Action<ShipItem,int,int>),Method(book,"RecordSale",typeof(ShipItem),typeof(int),typeof(int)));
            bookTakers=Field(book,"Takers");
            if(!typeof(IList).IsAssignableFrom(bookTakers.FieldType))throw new MissingMemberException("VC trade-book ownership");
            var pending=Need(a,"CrewPayPatchState");
            pendingPurchase=Field(pending,"PendingEconomyPurchase");pendingSale=Field(pending,"PendingEconomySale");
            if(!pendingPurchase.IsStatic||!pendingSale.IsStatic||pendingPurchase.FieldType!=Need(a,"PendingCargoPurchase")||
                pendingSale.FieldType!=Need(a,"PendingCargoSale"))throw new MissingMemberException("0.4.3 pending warehouse receipts");
            Type hooks=Need(a,"SaveLoadPatches");SaveHook=Method(hooks,"DoSave");LoadHook=Method(hooks,"DoLoad");
            if(getCargo.ReturnType!=cargoDict||toSave.ReturnType!=crewData||SalaryHook.ReturnType!=typeof(int))throw new MissingMemberException("Virtual Crew 0.4.3 bindings");
        }
        internal object Manager=>getManager();
        internal IDisposable EnterServerTradeBook(bool serverOwned) => serverOwned ? takeTradeBook("SailwindCoop") : null;
        internal bool BookTaken=>tradeBookTaken();
        internal bool IsSoleBookLease(IDisposable lease)=>lease!=null&&bookTakers.GetValue(null) is IList takers&&
            takers.Count==1&&ReferenceEquals(takers[0],lease);
        internal void ClearNativeBookGuess(){pendingPurchase.SetValue(null,null);pendingSale.SetValue(null,null);}
        internal void RecordNativeBookUnit(ShipItem item,int price,int currency,bool buy)
        {if(buy)bookPurchase(item,price,currency);else bookSale(item,price,currency);}
        // The native void postfix is not invoked after an exception. In particular,
        // a pending buy would tag the next RegisterToSave with a guessed cost.
        // Do not touch the other direction, a solo call, or another book owner's state.
        internal void FinishWarehouseTrade(IDisposable lease,bool world,bool buy,Exception error)
        {
            try
            {
                if(world&&error!=null&&lease==null&&!tradeBookTaken())
                    (buy?pendingPurchase:pendingSale).SetValue(null,null);
            }
            finally{lease?.Dispose();}
        }
        private string Json(object v)=>(string)serialize.Invoke(null,new object[]{v,false});
        private object From(string s,Type t)=>deserialize.Invoke(null,new object[]{s,t});
        internal string LocalSections(string json)
        {
            var envelope=From(json,typeof(object)) as IDictionary;
            if(envelope==null||!Equals(envelope["format"],"SailwindVirtualCrew")||Convert.ToInt32(envelope["version"])!=2||!(envelope["data"] is IDictionary sections))throw Wire.Bad();
            // The mod also saves maps, settings, port pools, trade book and third-party sections.
            // These are normal local preferences/world data, not a second authority for hiring or pay.
            if(sections["payroll"] is IDictionary pay)
                foreach(var k in new[]{"totalSalaryPay","totalSalaryPayByCurrency","payUnpaidDays"})pay.Remove(k);
            // Cargo purchases, profit, sale receipts and last sale day belong to native trade settlement.
            if(sections["roster"] is IDictionary rosterSection)rosterSection.Remove("shipCrew");
            if(sections["vessels"] is IDictionary vesselSection && vesselSection["vessels"] is IDictionary ships)
                foreach(object ship in ships.Values)if(ship is IDictionary fields)foreach(var f in postings)fields.Remove(f.Name);
            return Json(envelope);
        }
        internal string CaptureLocalSettings()=>LocalSections((string)nativeToJson.Invoke(null,new[]{nativeCapture.Invoke(null,null)}));
        internal void RestoreLocalSettings(string json)=>nativeRestore.Invoke(null,new[]{nativeFromJson.Invoke(null,new object[]{json})});
        internal byte[] Capture(object m)
        {
            var members=new List<KeyValuePair<string,string>>();
            foreach(object crew in (IEnumerable)all.GetValue(roster.GetValue(m)))
            {var d=toSave.Invoke(null,new[]{crew});members.Add(new KeyValuePair<string,string>((string)dataId.GetValue(d),Json(d)));}
            var ship=new SortedDictionary<string,Dictionary<string,string>>(StringComparer.Ordinal);
            foreach(DictionaryEntry entry in (IDictionary)vessels.GetValue(m))
            {
                var fields=new Dictionary<string,string>();
                foreach(var f in postings){var value=f.GetValue(entry.Value);if(value is ICollection items && items.Count>0)fields[f.Name]=Json(value);}
                if(fields.Count>0)ship[(string)entry.Key]=fields;
            }
            return Wire.PackRoster(members,Json(new Dictionary<string,string>{{"v",Json(ship)}}));
        }
        internal Wire.Data CaptureOriginal(object m)
        {
            var p=payroll.GetValue(m);
            return new Wire.Data{Roster=Capture(m),Salaries=(int[])((int[])salary.GetValue(p)).Clone(),UnpaidDays=(int)unpaid.GetValue(p)};
        }
        internal void Restore(object m,Wire.Data data)
        {
            var members=new List<KeyValuePair<string,string>>();string extra="";
            if(data.Roster.Length>0)Wire.UnpackRoster(data.Roster,members,out extra);
            var e=extra.Length==0?new Dictionary<string,string>():(Dictionary<string,string>)From(extra,typeof(Dictionary<string,string>));
            var crewList=(IList)Activator.CreateInstance(restoreCrew.GetParameters()[0].ParameterType);
            foreach(var pair in members){var d=From(pair.Value,crewData);if((string)dataId.GetValue(d)!=pair.Key)throw Wire.Bad();crewList.Add(d);}
            var owned=e.TryGetValue("v",out var a)?(Dictionary<string,Dictionary<string,string>>)From(a,typeof(Dictionary<string,Dictionary<string,string>>)):new Dictionary<string,Dictionary<string,string>>();
            // Decode all values before mutating the manager; preserve noncrew settings on every vessel.
            var assignments=new Dictionary<string,object[]>();
            foreach(var entry in owned)assignments[entry.Key]=postings.Select(f=>entry.Value.TryGetValue(f.Name,out var text)?From(text,f.FieldType):null).ToArray();
            var dict=(IDictionary)vessels.GetValue(m);
            foreach(DictionaryEntry entry in dict)foreach(var f in postings)if(f.GetValue(entry.Value) is IList l)l.Clear();else if(f.GetValue(entry.Value) is IDictionary d)d.Clear();
            foreach(var entry in assignments){if(!dict.Contains(entry.Key))dict[entry.Key]=Activator.CreateInstance(vesselData);for(int i=0;i<postings.Length;i++)if(entry.Value[i]!=null)postings[i].SetValue(dict[entry.Key],entry.Value[i]);}
            restoreCrew.Invoke(m,new object[]{crewList});
            RestorePayOnly(m,data);
        }
        internal void NotifyPaid(Wire.Data before,Wire.Data after)
        {
            if(before==null||after==null)return;
            for(int i=0;i<4;i++){long n=(long)after.Salaries[i]-before.Salaries[i];
                if(n>0)PurseRecord.Invoke(Activator.CreateInstance(PurseRecord.DeclaringType,true),new object[]{-(int)Math.Min(int.MaxValue,n),i});}
        }
        internal bool IsHired(object m,object candidate)
        {
            if(m==null||candidate==null)return false;
            var id=(string)memberId.GetValue(candidate);
            return ((IEnumerable)all.GetValue(roster.GetValue(m))).Cast<object>().Any(c=>string.Equals(id,(string)memberId.GetValue(c),StringComparison.Ordinal));
        }
        internal void ResetLocalTrade(object m)
        {
            var p=payroll.GetValue(m);var s=(int[])((int[])salary.GetValue(p)).Clone();
            restorePay.Invoke(m,new object[]{s[0],s,new int[4],Activator.CreateInstance(getCargo.ReturnType),(int)unpaid.GetValue(p),(int?)-1});
        }
        internal void RestorePayOnly(object m,Wire.Data cut)
        {
            // Do not tear down jobs, models or local cargo/purchases for an unchanged roster on payday.
            var p=payroll.GetValue(m);
            restorePay.Invoke(m,new object[]{cut.Salaries[0],(int[])cut.Salaries.Clone(),((int[])shares.GetValue(p)).Clone(),
                getCargo.Invoke(m,null),cut.UnpaidDays,(int?)(int)lastShare.GetValue(p)});
        }
    }
}
