using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    // Native units have a price and CLR object identity at the click; the server
    // ID may be assigned later. Never substitute a prefab, aggregate price or
    // transient local instance ID for that settled identity.
    internal sealed class VirtualCrewBookCut : ITradeBookCut<ShipItem>
    {
        internal struct Unit { internal ShipItem Item; internal int Price,Prefab,Currency; }
        private readonly Unit[] _units;
        private readonly bool _buy;
        private readonly Func<bool> _current;
        private readonly Action<Unit,int> _settle;

        internal VirtualCrewBookCut(Unit[] units,bool buy,Func<bool> current,Action<Unit,int> settle)
        {_units=units;_buy=buy;_current=current;_settle=settle;}

        internal bool Matches(ShipItem[] items,bool buy)=>buy==_buy && Map(items)!=null;
        private int[] Map(ShipItem[] items)
        {
            if(items==null||items.Length!=_units.Length||items.Length<1||items.Length>20)return null;
            var map=new int[items.Length];var used=new bool[items.Length];
            for(int i=0;i<items.Length;i++)
            {
                int j=Array.FindIndex(items,o=>ReferenceEquals(o,_units[i].Item));
                if(j<0||used[j])return null;
                used[j]=true;map[i]=j;
            }
            return map;
        }

        public ITradeBookPayment Bind(Guid id,ShipItem[] items,uint[] resolved)
        {
            var map=Map(items);
            if(id==Guid.Empty||map==null||resolved==null||resolved.Length!=map.Length)return null;
            var ids=new int[map.Length];var unique=new HashSet<uint>();
            for(int i=0;i<map.Length;i++)
            {
                uint value=resolved[map[i]];
                if(value==0||value>int.MaxValue||!unique.Add(value))return null;
                ids[i]=(int)value;
            }
            return new VirtualCrewBookPayment(id,_current,()=>{
                // Each unit belongs to the confirmed payment. A vendor exception can occur
                // after recording its accounting (for example publishing an event); never
                // replay that unit, but make an independent attempt for every remaining one.
                for(int i=0;i<_units.Length;i++)
                {
                    int index=i;
                    VirtualCrewCompat.VcSafe(()=>_settle(_units[index],ids[index]));
                }
            });
        }
    }
}
