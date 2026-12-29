using System;
using System.Collections.Generic;
using System.Linq;
namespace SailwindCoop.Net
{
    internal static partial class VirtualCrewPayrollWire
    {
        internal sealed class Good
        {
            internal int Id,Day,Price,BoughtIn,Prefab,Currency,Paid;
            internal Guid Purchase;
            internal bool Sold;
            internal string Native;
            internal bool SamePurchase(Good x)=>x!=null&&Purchase==x.Purchase&&Id==x.Id&&Day==x.Day&&Price==x.Price&&BoughtIn==x.BoughtIn&&Prefab==x.Prefab;
        }
        internal sealed class Image
        {
            internal List<KeyValuePair<string,string>> Members=new List<KeyValuePair<string,string>>();
            internal string Extra="{}";
            internal int[] Shares=new int[4];
            internal List<Good> Goods=new List<Good>();
        }
        internal static byte[] EncodeImage(Image image)
        {
            byte[] data=Write(w=>{
                var ids=new HashSet<string>(StringComparer.Ordinal);if(image.Members.Count>4096)throw Bad();
                w.Write((ushort)image.Members.Count);foreach(var c in image.Members){if(string.IsNullOrEmpty(c.Key)||c.Key.Length>128||!ids.Add(c.Key)||string.IsNullOrEmpty(c.Value))throw Bad();Text(w,c.Key);Text(w,c.Value);}
                Text(w,image.Extra);foreach(int n in image.Shares){if(n<0)throw Bad();w.Write(n);}
                if(image.Goods.Count>8192)throw Bad();w.Write((ushort)image.Goods.Count);
                var seen=new HashSet<int>();foreach(var g in image.Goods.OrderBy(g=>g.Id)){if(g.Purchase==Guid.Empty||g.Id<=0||!seen.Add(g.Id)||g.Paid<0||g.Paid>0&&(!g.Sold||g.Currency<0||g.Currency>3))throw Bad();
                    w.Write(g.Id);w.Write(g.Purchase.ToByteArray());w.Write(g.Day);w.Write(g.Price);w.Write(g.BoughtIn);w.Write(g.Prefab);w.Write(g.Currency);w.Write(g.Paid);w.Write(g.Sold);Text(w,g.Native);}
            });if(data.Length>MaxBody-64)throw Bad();return data;
        }
        // Native RecordPurchase can replace a sold record with a new purchase on the same instance.
        // Do not coalesce away the only not-yet-submitted copy of the preceding commission.
        internal static bool WouldLoseSale(byte[] previous,byte[] latest)
        {
            var next=DecodeImage(latest).Goods.ToDictionary(g=>g.Id);
            return DecodeImage(previous).Goods.Any(g=>g.Sold&&g.Paid>0&&(!next.TryGetValue(g.Id,out var n)||!n.SamePurchase(g)||!n.Sold));
        }
        internal static Image DecodeImage(byte[] b)
        {
            return Read(b,r=>{var p=new Image();int n=r.ReadUInt16();if(n>4096)throw Bad();var names=new HashSet<string>(StringComparer.Ordinal);
                for(int i=0;i<n;i++){string key=Text(r),value=Text(r);if(key.Length==0||key.Length>128||!names.Add(key)||value.Length==0)throw Bad();p.Members.Add(new KeyValuePair<string,string>(key,value));}
                p.Extra=Text(r);if(p.Extra.Length==0)throw Bad();for(int i=0;i<4;i++){p.Shares[i]=r.ReadInt32();if(p.Shares[i]<0)throw Bad();}
                n=r.ReadUInt16();if(n>8192)throw Bad();int prior=0;
                for(int i=0;i<n;i++){var g=new Good{Id=r.ReadInt32(),Purchase=new Guid(Exact(r,16)),Day=r.ReadInt32(),Price=r.ReadInt32(),BoughtIn=r.ReadInt32(),Prefab=r.ReadInt32(),Currency=r.ReadInt32(),Paid=r.ReadInt32(),Sold=r.ReadBoolean(),Native=Text(r)};
                    if(g.Purchase==Guid.Empty||g.Id<=prior||g.Paid<0||g.Native.Length==0||g.Paid>0&&(!g.Sold||g.Currency<0||g.Currency>3))throw Bad();prior=g.Id;p.Goods.Add(g);}
                return p;});
        }
    }
}
