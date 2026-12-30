using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;

namespace SailwindCoop.Sync
{
    // Release 0.4.3's RecordCargoSale requires a live Unity object, although a
    // sold crate is already destroyed by the time the authoritative receipt arrives.
    // Use the very same vendor payroll/events as that method, with immutable click
    // terms and the server-bound ID. Do not copy its rounding, FX or purse logic.
    internal sealed class VirtualCrewDeferredRecorder
    {
        private readonly PropertyInfo _payroll,_sharers,_role,_records;
        private readonly FieldInfo _percent;
        private readonly MethodInfo _purchase,_sale,_port,_purchased,_publish;
        private readonly Type _event;
        private readonly FieldInfo _eventId,_eventProfit,_eventCurrency,_eventShare,_eventFrom,_eventTo;
        private readonly FieldInfo _sold,_day,_price,_profit,_from;

        private static PropertyInfo Prop(Type t,string n)=>AccessTools.Property(t,n)??throw new MissingMemberException(t.FullName,n);
        private static FieldInfo Field(Type t,string n)=>AccessTools.Field(t,n)??throw new MissingMemberException(t.FullName,n);
        private static MethodInfo Method(Type t,string n,params Type[] args)=>AccessTools.DeclaredMethod(t,n,args)??throw new MissingMemberException(t.FullName,n);

        internal VirtualCrewDeferredRecorder(Type manager)
        {
            _payroll=Prop(manager,"Payroll");var pay=_payroll.PropertyType;_records=Prop(pay,"Records");
            _sharers=Prop(manager,"ProfitSharers");_role=Prop(_sharers.PropertyType.GetGenericArguments().Single(),"RoleInfo");
            _percent=Field(_role.PropertyType,"ProfitSharePercent");
            _purchase=Method(pay,"RecordPurchase",typeof(int),typeof(int),typeof(int),typeof(int),typeof(int),typeof(string));
            _sale=Method(pay,"RecordSale",typeof(int),typeof(int),typeof(int),typeof(int),typeof(IEnumerable<int>));
            _port=Method(manager,"CurrentTradePort");var a=manager.Assembly;
            _purchased=Method(a.GetType("SailwindVirtualCrew.TradeErrand",true),"Purchased",typeof(ShipItem));
            _event=pay.Assembly.GetType("SailwindVirtualCrew.Core.CargoSold",true);
            _publish=AccessTools.DeclaredMethod(a.GetType("SailwindVirtualCrew.CrewRuntime",true),"Publish").MakeGenericMethod(_event);
            _eventId=Field(_event,"InstanceId");_eventProfit=Field(_event,"Profit");_eventCurrency=Field(_event,"Currency");
            _eventShare=Field(_event,"SharePaid");_eventFrom=Field(_event,"BoughtAt");_eventTo=Field(_event,"SoldAt");
            var record=_records.PropertyType.GetGenericArguments()[1];
            _sold=Field(record,"Sold");_day=Field(record,"SaleDay");_price=Field(record,"SalePrice");
            _profit=Field(record,"Profit");_from=Field(record,"PurchasePort");
        }

        internal VirtualCrewBookCut Capture(object manager,VirtualCrewBookCut.Unit[] units,bool buy,Func<bool> current)
        {
            int day=GameState.day;
            string port=(string)_port.Invoke(null,null);
            int[] shares=buy?Array.Empty<int>():((IEnumerable)_sharers.GetValue(manager)).Cast<object>()
                .Select(c=>(int)_percent.GetValue(_role.GetValue(c))).ToArray();
            return new VirtualCrewBookCut(units,buy,current,(u,id)=>
                Apply(_payroll.GetValue(manager),u,id,buy,day,port,shares));
        }
        internal void Apply(object pay,VirtualCrewBookCut.Unit unit,int id,bool buy,int day,string port,int[] shares)
        {
            if(buy)
            {
                _purchase.Invoke(pay,new object[]{id,unit.Prefab,unit.Price,unit.Currency,day,port});
                // The optional native errand needs an actual still-present crate.
                if(!ReferenceEquals(unit.Item,null) && unit.Item!=null && unit.Item.GetComponent<SaveablePrefab>()?.instanceId==id)
                    _purchased.Invoke(null,new object[]{unit.Item});
                return;
            }
            var records=(IDictionary)_records.GetValue(pay);
            object record=records[id];if(record==null||(bool)_sold.GetValue(record))return;
            int paid=(int)_sale.Invoke(pay,new object[]{id,unit.Price,unit.Currency,day,shares});
            if(!(bool)_sold.GetValue(record)||(int)_day.GetValue(record)!=day||(int)_price.GetValue(record)!=unit.Price)return;
            object evt=Activator.CreateInstance(_event);
            _eventId.SetValue(evt,id);_eventProfit.SetValue(evt,_profit.GetValue(record));_eventCurrency.SetValue(evt,unit.Currency);
            _eventShare.SetValue(evt,paid);_eventFrom.SetValue(evt,_from.GetValue(record));_eventTo.SetValue(evt,port);
            _publish.Invoke(null,new object[]{evt});
        }
    }
}
