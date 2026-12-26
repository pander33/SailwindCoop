using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using SailwindCoop.Sync;
using UnityEngine;

// Native boundary only. The actual registry and fingerprint implementation are linked unchanged.
namespace UnityEngine
{
    internal class MonoBehaviour { }
    internal sealed class GameObject
    {
        internal string name;
        internal ShipItem Item;
        internal MonoBehaviour Vendor;
        public MonoBehaviour GetComponent(Type t) => t != null && t.IsInstanceOfType(Vendor) ? Vendor : null;
        internal SaveablePrefab Save;
        public T GetComponent<T>() where T : class => Item as T ?? Save as T;
    }
}
internal class ShipItem { public float amount; }
namespace SailwindCoop.Net
{
    // This stub executable links the actual native binding algorithm. Wire constants/packets are exercised by WorldServerSmoke.
    internal static class KemyNavigationWire { internal const int FirstPrefab=830, LastPrefab=832; }
    internal static class ModConsumable { internal const int FirstBox=24560, FirstUnit=24564, Capacity=8; }
}
namespace KemyNavTools
{
    internal sealed class InclinometerPhysics : UnityEngine.MonoBehaviour { }
    internal sealed class CompassPhysics : UnityEngine.MonoBehaviour { }
    internal sealed class BinnaclePhysics : UnityEngine.MonoBehaviour { }
}
internal sealed class LightItem : ShipItem { }
internal sealed class SaveablePrefab { public int prefabIndex; }
internal sealed class PrefabsDirectory
{
    internal static PrefabsDirectory instance;
    internal GameObject[] directory = new GameObject[900];
    internal ShipItem[] shipItems = new ShipItem[900];
}
internal static class Program
{
    static GameObject Item(string key, int index, bool light = false) => new GameObject {
        name=key, Save=new SaveablePrefab {prefabIndex=index}, Item=light ? new LightItem() : new ShipItem() };
    static int fails, passes;
    static void Clear()
    {
        PrefabsDirectory.instance=new PrefabsDirectory();
        foreach(var field in typeof(SharedPrefabRegistry).GetFields(BindingFlags.Static | BindingFlags.NonPublic))
            if (field.GetValue(null) is IDictionary entries) entries.Clear();
    }
    static void Check(string name, Func<bool> test)
    {
        Clear();
        try { if (!test()) throw new Exception("invariant failed"); ++passes; Console.WriteLine("PASS "+name); }
        catch (Exception e) { ++fails; Console.WriteLine("FAIL "+name+": "+e.Message); }
    }
    static uint Map(string owner, params GameObject[] rows) => SharedPrefabRegistry.RegisterCustomModPrefabs(owner,rows);
    static int Main()
    {
        const string mod="fixture.tools";
        uint Catalog(bool flip, bool reverse, bool changedType) {
            Clear(); var rows=new[] {Item("Compass",flip?831:830,changedType), Item("Sextant",flip?830:831)};
            return Map(mod,reverse?rows.Reverse().ToArray():rows);
        }
        Check("ID swap changes fingerprint",()=>Catalog(false,false,false)!=Catalog(true,false,false));
        Check("component type is part of catalog",()=>Catalog(false,false,false)!=Catalog(false,false,true));
        Check("order does not change catalog",()=>Catalog(false,false,false)!=0 && Catalog(false,false,false)==Catalog(false,true,false));
        Check("fresh fingerprint cannot equal old names-only table",()=>Catalog(false,false,false)!=0x998F260Cu);
        Check("ambiguous duplicate stable key across numeric slots is rejected atomically",()=>{
            var first=Item("Same key",810); if(Map(mod,first)==0)return false;
            return Map(mod,Item("Valid new key",812),Item("Same key",811))==0 &&
                PrefabsDirectory.instance.directory[812]==null && PrefabsDirectory.instance.directory[811]==null;
        });
        Check("an imported optional owner is derived only from actual declared slot intersections",()=>{
            if(Map(mod,Item("Compass",840),Item("Clock",841))==0||Map("fixture.unused",Item("Anchor",842))==0)return false;
            var rows=SharedPrefabRegistry.ImportedLegacyMaps(new[]{1,830,841,841});
            return rows.Length==1&&rows[0].Key==mod&&SharedPrefabRegistry.LegacyCatalog(mod,out var fp)&&fp==rows[0].Value&&
                SharedPrefabRegistry.ImportedLegacyMaps(new[]{1,830}).Length==0;
        });
        Check("host departure restores all siblings only for a used legacy owner, atomically",()=>{
            var a=Item("Compass",840);var b=Item("Clock",841);var unrelated=Item("Other mod",842);
            if(Map(mod,a,b)==0||Map("fixture.unused",unrelated)==0)return false;
            var approval=SharedPrefabRegistry.CaptureHostThisGamePrefabApproval(PrefabsDirectory.instance,new[]{840},
                new System.Collections.Generic.Dictionary<int,string>());
            if(!approval.Bindings.Select(x=>x.Id).SequenceEqual(new[]{840,841}))return false;
            var title=PrefabsDirectory.instance=new PrefabsDirectory();
            var blocker=Item("Foreign",841);title.directory[841]=blocker;
            bool Refuses(){try{SharedPrefabRegistry.ReapplyHostThisGamePrefabApproval(approval,title);return false;}
                catch(System.IO.InvalidDataException){return true;}}
            if(!Refuses()||title.directory[840]!=null||title.directory[841]!=blocker)return false;
            title.directory[841]=null;var saved=b.Save;b.Save=null;
            if(!Refuses()||title.directory[840]!=null)return false;b.Save=saved;
            SharedPrefabRegistry.ReapplyHostThisGamePrefabApproval(approval,title);
            return title.directory[840]==a&&title.directory[841]==b&&title.directory[842]==null&&
                SharedPrefabRegistry.LegacyCatalog(mod,out var fp)&&fp!=0;
        });
        Check("idempotent exact registration",()=>{var row=Item("Known",835); uint fp=Map(mod,row);return fp!=0&&Map(mod,row)==fp;});
        Check("cross-owner conflict rolls back valid first row",()=>{
            var orig=Item("Old",835); if (Map(mod,orig)==0) return false;
            var dir=PrefabsDirectory.instance.directory;
            return Map("fixture.other",Item("Valid",849),Item("New",835))==0 && ReferenceEquals(dir,PrefabsDirectory.instance.directory)
                && dir[835]==orig&&dir[849]==null&&Map("fixture.third",Item("Valid",849))!=0;
        });
        Check("native conflict rolls back both arrays and high new slot",()=>{
            var d=PrefabsDirectory.instance;var occupant=Item("Native",835); d.directory[835]=occupant;
            var original=d.directory;var cached=d.shipItems;
            return Map(mod,Item("First",1200),Item("Interloper",835))==0&&original==d.directory&&d.shipItems==cached
                &&d.directory[835]==occupant&&Map("fixture.other",Item("First",1200))!=0;
        });
        Check("auxiliary lookup cannot be hijacked",()=>{var d=PrefabsDirectory.instance;d.shipItems[835]=new ShipItem();
            return Map(mod,Item("Wrong",835))==0&&d.directory[835]==null;});
        Check("duplicate ID or invalid template never binds first row",()=>{
            return Map(mod,Item("A",833),Item("B",833))==0&&Map(mod,Item("C",834),null)==0&&
                PrefabsDirectory.instance.directory[833]==null&&PrefabsDirectory.instance.directory[834]==null;
        });
        Check("real directory, all eight flare bindings and live scene replacement", () => {
            var d = new PrefabsDirectory { directory=new GameObject[24568], shipItems=new ShipItem[24568] };
            var stock = Enumerable.Range(24560,8).Select(i=>Item("Supply",i)).ToArray();
            for(int i=0;i<8;i++){var go=stock[i];go.Item.amount=i<4?8:1;d.directory[24560+i]=go;d.shipItems[24560+i]=go.Item;}
            bool Ready()=>NativeContentBindings.Flares(d,stock);
            if(!Ready())return false;
            for(int i=0;i<8;i++){
                int id=24560+i;var go=stock[i];
                d.directory[id]=null;if(Ready())return false;
                d.directory[id]=Item("Supply",id);if(Ready())return false; d.directory[id]=go;
                d.shipItems[id]=new ShipItem();if(Ready())return false;d.shipItems[id]=go.Item;
                int index=go.Save.prefabIndex;go.Save.prefabIndex++;if(Ready())return false;go.Save.prefabIndex=index;
                go.Item.amount++;if(Ready())return false;go.Item.amount--; if(!Ready())return false;
            }
            return !NativeContentBindings.Flares(new PrefabsDirectory(),stock);
        });
        Check("Kemy each vendor reference, native id, component, optional auxiliary and loaded assembly must match", () => {
            var d=PrefabsDirectory.instance;var rows=Enumerable.Range(830,3).Select(i=>Item("Tool",i)).ToArray();
            rows[0].Vendor=new KemyNavTools.InclinometerPhysics();rows[1].Vendor=new KemyNavTools.CompassPhysics();rows[2].Vendor=new KemyNavTools.BinnaclePhysics();
            rows[1].Item=new LightItem(); // component provided by the game in addition to the vendor MonoBehaviour
            for(int i=0;i<3;i++)d.directory[830+i]=rows[i];
            bool Ready()=>NativeContentBindings.Navigation(d,rows,typeof(Program).Assembly);
            if(!Ready()||NativeContentBindings.Navigation(d,rows,typeof(string).Assembly))return false;
            for(int i=0;i<3;i++){
                int id=830+i;var go=rows[i];d.directory[id]=Item("Tool",id);if(Ready())return false;d.directory[id]=go;
                go.Save.prefabIndex++;if(Ready())return false;go.Save.prefabIndex=id;
                var type=go.Vendor;go.Vendor=new UnityEngine.MonoBehaviour();if(Ready())return false;go.Vendor=type;
                var native=go.Item;go.Item=null;if(Ready())return false;go.Item=native;
                d.shipItems[id]=new ShipItem();if(Ready())return false; d.shipItems[id]=native;
            }
            return Ready()&&!NativeContentBindings.Navigation(new PrefabsDirectory(),rows,typeof(Program).Assembly);
        });
        Check("live legacy proof drops when native slot or auxiliary changes; no stale map on reconnect",()=>{
            var row=Item("Known",835); uint fp=Map(mod,row);var d=PrefabsDirectory.instance;
            if(!SharedPrefabRegistry.LegacyCatalog(mod,out var first)||first!=fp||first==0)return false;
            d.directory[835]=Item("Known",835);
            if(!SharedPrefabRegistry.LegacyCatalog(mod,out var stale)||stale!=0)return false;
            d.directory[835]=row;d.shipItems[835]=new ShipItem();return SharedPrefabRegistry.LegacyCatalog(mod,out stale)&&stale==0;
        });
        Console.WriteLine($"Prefab admission: {passes} passed, {fails} failed"); return fails==0?0:1;
    }
}
