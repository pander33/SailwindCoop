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
        private readonly PropertyInfo instance, roster, all, vessels, payroll, salary, shares, unpaid, lastShare;
        private readonly MethodInfo nativeCapture,nativeToJson,nativeFromJson,nativeRestore;
        private readonly Dictionary<int,Guid> purchases=new Dictionary<int,Guid>();
        internal void NewPurchase(int id)=>purchases[id]=Guid.NewGuid();
        private Guid PurchaseKey(int id){if(!purchases.TryGetValue(id,out var key))purchases[id]=key=Guid.NewGuid();return key;}
        private readonly FieldInfo dataId;
        private readonly PropertyInfo memberId;
        private readonly FieldInfo[] postings;
        internal readonly MethodInfo SalaryHook, HireHook, CanHireHook, PostHook, PurchaseHook, FireHook, SaleHook, PurseTake, PurseBalance, PurseRecord, SaveHook, LoadHook;
        private static Type Need(Assembly a,string name)=>a.GetType("SailwindVirtualCrew."+name,true);
        private static MethodInfo Method(Type t,string n,params Type[] args)=>AccessTools.DeclaredMethod(t,n,args)??throw new MissingMethodException(t.FullName,n);
        private static PropertyInfo Prop(Type t,string name)=>AccessTools.Property(t,name)??throw new MissingMemberException(t.FullName,name);
        private static FieldInfo Field(Type t,string name)=>AccessTools.Field(t,name)??throw new MissingFieldException(t.FullName,name);
        internal VirtualCrew043Native(Assembly a)
        {
            manager=Need(a,"VirtualCrewManager");crewData=Need(a,"CrewmanSaveData");vesselData=Need(a,"VesselSaveData");cargoData=Need(a,"CargoPaySaveData");
            instance=Prop(manager,"Instance");roster=Prop(manager,"Roster");all=Prop(roster.PropertyType,"All");
            vessels=Prop(manager,"AllVesselsData");payroll=Prop(manager,"Payroll");Type pay=payroll.PropertyType,member=all.PropertyType.GetGenericArguments().Single();
            Type json=pay.Assembly.GetType("SailwindVirtualCrew.Core.Json.JsonData",true);
            serialize=Method(json,"Serialize",typeof(object),typeof(bool));deserialize=Method(json,"Deserialize",typeof(string),typeof(Type));
            dataId=Field(crewData,"id");toSave=Method(Need(a,"CrewmanSave"),"ToSaveData",member);
            restoreCrew=Method(manager,"RestoreShipCrew",typeof(List<>).MakeGenericType(crewData));
            Type cargoDict=typeof(Dictionary<,>).MakeGenericType(typeof(int),cargoData);
            getCargo=Method(manager,"GetCargoPayRecordsSnapshot");restorePay=Method(manager,"RestorePayData",typeof(int),typeof(int[]),typeof(int[]),cargoDict,typeof(int),typeof(int?));
            salary=Prop(pay,"TotalSalaryPaidByCurrency");shares=Prop(pay,"TotalSharePaidByCurrency");unpaid=Prop(pay,"UnpaidDays");lastShare=Prop(pay,"LastShareDay");
            postings=new[]{Field(vesselData,"postedCrewIds"),Field(vesselData,"inactiveCrewIds"),Field(vesselData,"crewRestLocations")};
            PurchaseHook=Method(pay,"RecordPurchase",typeof(int),typeof(int),typeof(int),typeof(int),typeof(int),typeof(string));
            memberId=Prop(member,"Id");CanHireHook=Method(manager,"CanHireCrew",member,typeof(string).MakeByRefType(),typeof(string));
            PostHook=Method(manager,"PostCrew",member,typeof(string),typeof(string).MakeByRefType());
            HireHook=Method(manager,"HireCrew",member,typeof(string));FireHook=Method(manager,"FireCrew",member);
            SalaryHook=Method(pay,"PayDailySalaries",typeof(int));SaleHook=Method(pay,"RecordSale",typeof(int),typeof(int),typeof(int),typeof(int),typeof(IEnumerable<int>));
            PurseTake=Method(Need(a,"GameMoney"),"Take",typeof(int),typeof(int));PurseBalance=Method(Need(a,"GameMoney"),"Balance",typeof(int));PurseRecord=Method(Need(a,"GameMoney"),"Record",typeof(int),typeof(int));
            Type io=Need(a,"ModSaveIO"),save=Need(a,"VirtualCrewSaveData");
            nativeCapture=Method(io,"Capture");nativeToJson=Method(io,"ToJson",save);
            nativeFromJson=Method(io,"FromJson",typeof(string));nativeRestore=Method(io,"Restore",save);
            Type hooks=Need(a,"SaveLoadPatches");SaveHook=Method(hooks,"DoSave");LoadHook=Method(hooks,"DoLoad");
            if(getCargo.ReturnType!=cargoDict||toSave.ReturnType!=crewData||SalaryHook.ReturnType!=typeof(int)||instance.GetGetMethod()==null)throw new MissingMemberException("Virtual Crew 0.4.3 bindings");
        }
        internal object Manager=>instance.GetValue(null);
        private string Json(object v)=>(string)serialize.Invoke(null,new object[]{v,false});
        private object From(string s,Type t)=>deserialize.Invoke(null,new object[]{s,t});
        internal string LocalSections(string json)
        {
            var envelope=From(json,typeof(object)) as IDictionary;
            if(envelope==null||!Equals(envelope["format"],"SailwindVirtualCrew")||Convert.ToInt32(envelope["version"])!=2||!(envelope["data"] is IDictionary sections))throw Wire.Bad();
            // The mod also saves maps, settings, port pools, trade book and third-party sections.
            // These are normal local preferences/world data, not a second authority for hiring or pay.
            sections.Remove("payroll");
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
            var p=payroll.GetValue(m);
            var img=new Wire.Image {Members=members,Shares=(int[])((int[])shares.GetValue(p)).Clone(),
                Extra=Json(new Dictionary<string,string>{{"v",Json(ship)}})};
            foreach(DictionaryEntry entry in (IDictionary)getCargo.Invoke(m,null))
            {
                object raw=entry.Value;
                int I(string name)=>(int)Field(cargoData,name).GetValue(raw);
                var good=new Wire.Good{Id=I("instanceId"),Day=I("purchaseDay"),Price=I("purchasePrice"),BoughtIn=I("purchaseCurrency"),Prefab=I("prefabIndex"),
                    Currency=I("saleCurrency"),Paid=I("sharePaid"),Sold=(bool)Field(cargoData,"sold").GetValue(raw)};
                good.Purchase=PurchaseKey(good.Id);
                // GetCargoPayRecordsSnapshot returns detached save records; put the server-correctable scalar in one field only.
                Field(cargoData,"sharePaid").SetValue(raw,0);good.Native=Json(raw);img.Goods.Add(good);
            }
            var live=new HashSet<int>(img.Goods.Select(g=>g.Id));foreach(var id in purchases.Keys.Where(id=>!live.Contains(id)).ToArray())purchases.Remove(id);
            return Wire.EncodeImage(img);
        }
        internal Wire.Data CaptureOriginal(object m)
        {
            var p=payroll.GetValue(m);
            return new Wire.Data{Roster=Capture(m),Salaries=(int[])((int[])salary.GetValue(p)).Clone(),UnpaidDays=(int)unpaid.GetValue(p),LastShareDay=(int)lastShare.GetValue(p)};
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
            var image=data.Roster.Length>0?Wire.DecodeImage(data.Roster):new Wire.Image();
            var cr=(IDictionary)Activator.CreateInstance(getCargo.ReturnType);
            foreach(var good in image.Goods){var raw=From(good.Native,cargoData);if((int)Field(cargoData,"instanceId").GetValue(raw)!=good.Id)throw Wire.Bad();
                Field(cargoData,"sharePaid").SetValue(raw,good.Paid);cr[good.Id]=raw;}
            var dict=(IDictionary)vessels.GetValue(m);
            foreach(DictionaryEntry entry in dict)foreach(var f in postings)if(f.GetValue(entry.Value) is IList l)l.Clear();else if(f.GetValue(entry.Value) is IDictionary d)d.Clear();
            foreach(var entry in assignments){if(!dict.Contains(entry.Key))dict[entry.Key]=Activator.CreateInstance(vesselData);for(int i=0;i<postings.Length;i++)if(entry.Value[i]!=null)postings[i].SetValue(dict[entry.Key],entry.Value[i]);}
            restoreCrew.Invoke(m,new object[]{crewList});
            purchases.Clear();foreach(var good in image.Goods)purchases[good.Id]=good.Purchase;
            restorePay.Invoke(m,new object[]{data.Salaries[0],(int[])data.Salaries.Clone(),image.Shares,cr,data.UnpaidDays,(int?)data.LastShareDay});
        }
        internal void NotifyPaid(Wire.Data before,Wire.Data after)
        {
            if(before==null||after==null)return;
            var old=before.Roster.Length>0?Wire.DecodeImage(before.Roster).Shares:new int[4];
            var current=after.Roster.Length>0?Wire.DecodeImage(after.Roster).Shares:old;
            for(int i=0;i<4;i++){long n=(long)current[i]-old[i]+after.Salaries[i]-before.Salaries[i];
                if(n>0)PurseRecord.Invoke(Activator.CreateInstance(PurseRecord.DeclaringType,true),new object[]{-(int)Math.Min(int.MaxValue,n),i});}
        }
        internal bool IsHired(object m,object candidate)
        {
            if(m==null||candidate==null)return false;
            var id=(string)memberId.GetValue(candidate);
            return ((IEnumerable)all.GetValue(roster.GetValue(m))).Cast<object>().Any(c=>string.Equals(id,(string)memberId.GetValue(c),StringComparison.Ordinal));
        }
        internal int[] ApplySaleReceipt(object m,Wire.Data cut)
        {
            var known=Wire.DecodeImage(cut.Roster);
            var received=known.Goods.ToDictionary(x=>x.Id);
            var cargo=(IDictionary)getCargo.Invoke(m,null);int[] reserved=new int[4];
            foreach(DictionaryEntry e in cargo)
            {
                object raw=e.Value;int I(string name)=>(int)Field(cargoData,name).GetValue(raw);
                if(!(bool)Field(cargoData,"sold").GetValue(raw))continue;
                int id=I("instanceId"),cc=I("saleCurrency"),local=I("sharePaid");
                if(received.TryGetValue(id,out var g)&&g.Sold&&g.Purchase==PurchaseKey(id)&&g.Day==I("purchaseDay")&&g.Price==I("purchasePrice")&&g.BoughtIn==I("purchaseCurrency")&&g.Prefab==I("prefabIndex"))
                    Field(cargoData,"sharePaid").SetValue(raw,g.Paid);
                else if(local>0&&cc>=0&&cc<4)reserved[cc]=checked(reserved[cc]+local);
            }
            var sh=(int[])known.Shares.Clone();for(int i=0;i<4;i++)sh[i]=checked(sh[i]+reserved[i]);
            var p=payroll.GetValue(m);
            restorePay.Invoke(m,new object[]{cut.Salaries[0],(int[])cut.Salaries.Clone(),sh,cargo,cut.UnpaidDays,(int?)cut.LastShareDay});
            return reserved;
        }
        internal void RestorePayOnly(object m,Wire.Data cut)
        {
            // Do not tear down jobs, models or local cargo/purchases for an unchanged roster on payday.
            var p=payroll.GetValue(m);
            restorePay.Invoke(m,new object[]{cut.Salaries[0],(int[])cut.Salaries.Clone(),((int[])shares.GetValue(p)).Clone(),
                getCargo.Invoke(m,null),cut.UnpaidDays,(int?)cut.LastShareDay});
        }
    }
}
