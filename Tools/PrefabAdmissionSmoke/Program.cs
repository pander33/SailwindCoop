using System;
using System.Collections;
using System.Linq;
using System.Reflection;
using SailwindCoop.Sync;
using SailwindCoop.Net;
using SailwindCoop.ModApi;
using SailwindCoop.Runtime;
using UnityEngine;

// Native boundary only. The actual registry and fingerprint implementation are linked unchanged.
namespace UnityEngine
{
    // Unity's destroyed wrappers compare equal to null while retaining CLR identity.
    internal class NativeObject
    {
        internal bool Destroyed;
        public static bool operator ==(NativeObject a, NativeObject b) =>
            ReferenceEquals(a,b) || (a is null && b.Destroyed) || (b is null && a.Destroyed);
        public static bool operator !=(NativeObject a, NativeObject b) => !(a==b);
        public override bool Equals(object obj) => ReferenceEquals(this,obj);
        public override int GetHashCode() => base.GetHashCode();
    }
    internal class MonoBehaviour : NativeObject { }
    internal sealed class GameObject : NativeObject
    {
        internal string name;
        internal ShipItem Item;
        internal MonoBehaviour Vendor;
        public MonoBehaviour GetComponent(Type t) => t != null && t.IsInstanceOfType(Vendor) ? Vendor : null;
        internal SaveablePrefab Save;
        public T GetComponent<T>() where T : class => Item as T ?? Save as T;
    }
}
internal class ShipItem : NativeObject { public float amount; }
namespace SailwindCoop.Net
{
    // This stub executable links the actual native binding algorithm. Wire constants/packets are exercised by WorldServerSmoke.
    internal static partial class KemyNavigationWire { internal const int FirstPrefab=830, LastPrefab=832; }
    internal static partial class ModConsumable { internal const int FirstBox=24560, FirstUnit=24564, Capacity=8; }
}
namespace KemyNavTools
{
    internal sealed class InclinometerPhysics : UnityEngine.MonoBehaviour { }
    internal sealed class CompassPhysics : UnityEngine.MonoBehaviour { }
    internal sealed class BinnaclePhysics : UnityEngine.MonoBehaviour { }
}
internal sealed class LightItem : ShipItem { }
internal sealed class SaveablePrefab : NativeObject { public int prefabIndex; }
internal sealed class PrefabsDirectory : NativeObject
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
        SharedPrefabRegistry.BeginPrefabsDirectoryStart(null);
        PrefabsDirectory.instance=new PrefabsDirectory();
        SharedPrefabRegistry.MarkDirectoryReady(PrefabsDirectory.instance);
        ModApiRuntime.ResetFixture();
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
    static object Patch(string method, params object[] args) =>
        typeof(PrefabsDirectoryPatches).GetMethod("OnDirectoryStart"+method, BindingFlags.NonPublic|BindingFlags.Static)
            .Invoke(null,args);
    static PrefabsDirectory Begin(PrefabsDirectory directory)
    {
        object[] args={directory,null};
        Patch("Prefix",args);
        return (PrefabsDirectory)args[1];
    }
    static void Complete(PrefabsDirectory directory, PrefabsDirectory previous, bool ran=true)
    {
        Patch("Postfix",directory,previous,ran);
        Patch("Finalizer",directory,previous,null);
    }
    static uint Proof() => ModApiRuntime.BuildHandshakeRecords().Single().PrefabFingerprint;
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
            SharedPrefabRegistry.MarkDirectoryReady(title);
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
        Check("early Awake registration fails closed until PrefabsDirectory.Start binds it cleanly",()=>{
            PrefabsDirectory.instance=null;
            var a=Item("EarlyCompass",920); var b=Item("EarlyClock",921,light:true);
            uint fp=Map(mod,a,b);
            if(fp==0||!SharedPrefabRegistry.LegacyCatalog(mod,out var before)||before!=0)return false;
            var started=new PrefabsDirectory();
            PrefabsDirectory.instance=started;
            SharedPrefabRegistry.MarkDirectoryReady(started);
            if(!SharedPrefabRegistry.TryBindLegacyCatalogToDirectory(mod,started,out var bound)||bound!=fp)return false;
            return started.directory.Length>921&&started.shipItems.Length>=started.directory.Length&&
                started.directory[920]==a&&started.shipItems[920]==a.Item&&
                started.directory[921]==b&&started.shipItems[921]==b.Item&&
                SharedPrefabRegistry.LegacyCatalog(mod,out var live)&&live==fp;
        });
        Check("PrefabsDirectory.Start prefix targets starting directory even before instance is assigned",()=>{
            var oldDir=PrefabsDirectory.instance;
            var starting=new PrefabsDirectory { directory=new GameObject[24568], shipItems=null };
            var previous=SharedPrefabRegistry.BeginPrefabsDirectoryStart(starting);
            var stock=Enumerable.Range(24560,8).Select(i=>Item("Supply-"+i,i)).ToArray();
            for(int i=0;i<8;i++) stock[i].Item.amount=i<4?8:1;
            if(!NativeContentBindings.FlaresTemplates(stock))return false;
            if(SharedPrefabRegistry.ActiveDirectory!=starting)return false;
            uint fp=Map("com.pander33.sailwind.signalflares",stock);
            if(fp==0||starting.shipItems!=null||starting.directory[24560]!=stock[0]||starting.directory[24567]!=stock[7]||
                (oldDir.directory.Length>24560&&oldDir.directory[24560]!=null))return false;
            // Simulate PrefabsDirectory.Start setting instance and running PopulateShipItems.
            PrefabsDirectory.instance=starting;
            starting.shipItems=starting.directory.Select(g=>g?.Item).ToArray();
            SharedPrefabRegistry.EndPrefabsDirectoryStart(starting,previous);
            return SharedPrefabRegistry.ActiveDirectory==starting&&NativeContentBindings.Flares(starting,stock);
        });
        Check("deferred Awake registration colliding with a native slot rolls back atomically on Start",()=>{
            PrefabsDirectory.instance=null;
            var ok=Item("DeferredOk",930); var clash=Item("DeferredClash",10);
            if(Map(mod,ok,clash)==0||SharedPrefabRegistry.ImportedLegacyMaps(new[]{930,10}).Length!=0)return false;
            var started=new PrefabsDirectory();
            var vanilla=Item("Vanilla",10); started.directory[10]=vanilla; started.shipItems[10]=vanilla.Item;
            var origDir=started.directory; var origItems=started.shipItems;
            PrefabsDirectory.instance=started;
            SharedPrefabRegistry.MarkDirectoryReady(started);
            if(SharedPrefabRegistry.TryBindLegacyCatalogToDirectory(mod,started,out var bound)||bound!=0)return false;
            return ReferenceEquals(started.directory,origDir)&&ReferenceEquals(started.shipItems,origItems)&&
                started.directory[10]==vanilla&&started.shipItems[10]==vanilla.Item&&
                !SharedPrefabRegistry.HasLegacyBindings(mod)&&SharedPrefabRegistry.ImportedLegacyMaps(new[]{930,10}).Length==0&&
                Map("fixture.reclaimed",Item("Reclaimed",930))!=0;
        });
        Check("scene reload rebinds alive templates into recreated PrefabsDirectory and refuses corrupted ones",()=>{
            var a=Item("KeepA",940); var b=Item("KeepB",941);
            uint fp=Map(mod,a,b); if(fp==0)return false;
            var reloaded=new PrefabsDirectory();
            PrefabsDirectory.instance=reloaded;
            SharedPrefabRegistry.MarkDirectoryReady(reloaded);
            if(!SharedPrefabRegistry.LegacyCatalog(mod,out var unbound)||unbound!=0)return false;
            if(!SharedPrefabRegistry.TryBindLegacyCatalogToDirectory(mod,reloaded,out var rebound)||rebound!=fp)return false;
            if(!SharedPrefabRegistry.LegacyCatalog(mod,out var live)||live!=fp)return false;
            var third=new PrefabsDirectory();
            PrefabsDirectory.instance=third;
            SharedPrefabRegistry.MarkDirectoryReady(third);
            b.Save.prefabIndex=999;
            bool failed=!SharedPrefabRegistry.TryBindLegacyCatalogToDirectory(mod,third,out var bad)&&bad==0;
            b.Save.prefabIndex=941;
            return failed&&(third.directory.Length<=940||third.directory[940]==null);
        });
        Check("pending ownership and duplicate key checks are atomic in both directions",()=>{
            PrefabsDirectory.instance=null;
            if(Map(mod,Item("Original",940))==0||Map(mod,Item("Original",941))!=0||
               Map("fixture.other",Item("Valid",942),Item("Conflict",940))!=0||
               SharedPrefabRegistry.ReserveWorldContent("fixture.other",new[]{940})||
               SharedPrefabRegistry.ReserveWorldContent(mod,new[]{943})) return false;
            if(!SharedPrefabRegistry.ReserveWorldContent("fixture.other",new[]{942})||
               Map("fixture.other",Item("Legacy",943))!=0||Map(mod,Item("Reserved",942))!=0) return false;
            var live=PrefabsDirectory.instance=new PrefabsDirectory();
            ModApiRuntime.OnPrefabsDirectoryReady(live);
            return Proof()!=0&&!SharedPrefabRegistry.ReserveWorldContent(mod,new[]{943});
        });
        Check("rejected Awake batch cannot claim vanilla imports or poison a corrected retry",()=>{
            PrefabsDirectory.instance=null;
            var owner=ModApiRuntime.Owner;
            if(!ModApiRuntime.TryRegisterLegacyPrefabs(owner,new[]{Item("Ok",930),Item("Clash",10)})||
                owner.Spec.PrefabFingerprint!=0||Proof()!=0) return false;
            var d=PrefabsDirectory.instance=new PrefabsDirectory();
            d.directory[10]=Item("Native",10);
            ModApiRuntime.OnPrefabsDirectoryReady(d);
            return Proof()==0&&ModApiRuntime.ImportedLegacyRequirements(new[]{10},true).Length==0&&
                Map("fixture.other",Item("Taken",930))!=0&&
                ModApiRuntime.TryRegisterLegacyPrefabs(owner,new[]{Item("Ok",931)})&&Proof()!=0;
        });
        Check("committed scene collision retries, explicit failures stay closed",()=>{
            var row=Item("Compass",840);
            if(!ModApiRuntime.TryRegisterLegacyPrefabs(ModApiRuntime.Owner,new[]{row}))return false;
            uint expected=Proof();
            var blocked=PrefabsDirectory.instance=new PrefabsDirectory();
            blocked.directory[840]=Item("Conflict",840);
            ModApiRuntime.OnPrefabsDirectoryReady(blocked);
            if(expected==0||Proof()!=0)return false;
            ModApiRuntime.OnPrefabsDirectoryReady(PrefabsDirectory.instance=new PrefabsDirectory());
            if(Proof()!=expected||ModApiRuntime.TryRegisterLegacyPrefabs(ModApiRuntime.Owner,new[]{Item("Fake",840)}))return false;
            ModApiRuntime.OnPrefabsDirectoryReady(PrefabsDirectory.instance=new PrefabsDirectory());
            return Proof()==0&&ModApiRuntime.Owner.Spec.PrefabFingerprint==0&&PrefabsDirectory.instance.directory[840]==null;
        });
        Check("nested Start restores the outer prefix and never allocates shipItems early",()=>{
            var outer=new PrefabsDirectory{shipItems=null};
            var inner=new PrefabsDirectory();
            var prior=Begin(outer);var nested=Begin(inner);
            PrefabsDirectory.instance=inner;
            Complete(inner,nested);
            var template=Item("Scroll",945);
            if(SharedPrefabRegistry.ActiveDirectory!=outer||!SharedPrefabRegistry.ReserveWorldContent(mod,new[]{945})||
                SharedPrefabRegistry.RegisterCustomModPrefabs(mod,new[]{template},true)==0||
                outer.directory[945]!=template||outer.shipItems!=null||inner.directory.Length>945)return false;
            outer.shipItems=outer.directory.Select(g=>g?.Item).ToArray();
            PrefabsDirectory.instance=outer;
            Complete(outer,prior);
            return SharedPrefabRegistry.IsReady(outer)&&outer.shipItems[945]==template.Item;
        });
        Check("skipped, exceptional, foreign and incomplete Start cannot publish proof",()=>{
            var d=PrefabsDirectory.instance;
            if(Map(mod,Item("Ship",850))==0||Proof()==0)return false;
            Complete(d,Begin(d),false);
            if(Proof()!=0)return false;
            Complete(d,Begin(d));
            if(Proof()==0)return false;
            var error=new InvalidOperationException();
            var previous=Begin(d);
            if(Patch("Finalizer",d,previous,error)!=error||Proof()!=0)return false;
            var foreign=new PrefabsDirectory();
            Complete(foreign,Begin(foreign));
            if(foreign.directory[850]!=null||Proof()!=0)return false;
            Complete(d,Begin(d));
            Patch("Finalizer",d,previous,error); // later postfix threw
            if(Proof()!=0)return false;
            d.shipItems=null;
            Complete(d,Begin(d));
            return Proof()==0&&d.shipItems==null;
        });
        Check("session and scoped host transition suppress automatic or explicit legacy mutation",()=>{
            var template=Item("Anchor",880);
            if(!ModApiRuntime.TryRegisterLegacyPrefabs(ModApiRuntime.Owner,new[]{template}))return false;
            uint expected=Proof();
            for(int i=0;i<3;i++){
                ModApiRuntime.IsInSession=i==0;
                ModApiRuntime._sessionActiveFlag=i==1;
                CoopBehaviour.Instance.RestoringHostThisGamePrefabs=i==2;
                var d=PrefabsDirectory.instance=new PrefabsDirectory();
                Complete(d,Begin(d));
                if(d.directory[880]!=null||Proof()!=0||ModApiRuntime.Owner.Spec.PrefabFingerprint!=expected||
                   ModApiRuntime.TryRegisterLegacyPrefabs(ModApiRuntime.Owner,new[]{Item("New",881)}))return false;
            }
            CoopBehaviour.Instance.RestoringHostThisGamePrefabs=false;
            ModApiRuntime.OnPrefabsDirectoryReady(PrefabsDirectory.instance);
            return expected!=0&&Proof()==expected;
        });
        Check("live World Content proofs reject stale templates, forged declarations and changed grants",()=>{
            const int id=840;
            var template=Item("Crate",id);template.Item.amount=8;
            var d=PrefabsDirectory.instance;d.directory[id]=template;d.shipItems[id]=template.Item;
            ModApiRuntime.FixturePackage(template,false);
            if(Proof()!=0||ModApiRuntime.TryRegisterLegacyPrefabs(ModApiRuntime.Owner,new[]{Item("Legacy",841)}))return false;
            ModApiRuntime.FixturePackage(template);
            var offered=ModApiRuntime.BuildHandshakeRecords();
            var grant=new NegotiatedModApiEntry {ModId=1,SchemaVersion=1,Requirement=2,NegotiatedFlags=0x180};
            bool Confirm()=>NativeContentAdmission.ConfirmGrant(offered,ModApiRuntime.BuildHandshakeRecords(),new[]{grant},out _);
            if(Proof()!=789||!Confirm())return false;
            template.Item.amount=7;
            if(Proof()!=0||Confirm()||ModApiRuntime.DepartureFingerprint()!=0)return false;
            template.Item.amount=8;template.name="Changed";
            if(Proof()!=0)return false;
            template.name="Crate";template.Save.prefabIndex++;
            if(Proof()!=0)return false;
            template.Save.prefabIndex--;var original=template.Item;
            d.shipItems[id]=template.Item=new LightItem{amount=8};
            if(Proof()!=0)return false;
            template.Item=original;d.shipItems[id]=null;d.directory[id]=null;
            if(Proof()!=0||Confirm()||ModApiRuntime.DepartureFingerprint()!=789)return false;
            d.shipItems[id]=new ShipItem();
            if(ModApiRuntime.DepartureFingerprint()!=0)return false;
            d.shipItems[id]=original;d.directory[id]=Item("Other",id);
            if(ModApiRuntime.DepartureFingerprint()!=0)return false;
            d.directory[id]=template;
            grant.NegotiatedFlags=0x100;
            return Proof()==789&&!Confirm();
        });
        Check("destroyed Unity wrappers invalidate proof and an explicit dead directory never falls back",()=>{
            var d=PrefabsDirectory.instance;
            var dead=new PrefabsDirectory{Destroyed=true};
            var go=Item("Wrapper",841);
            if(SharedPrefabRegistry.RegisterCustomModPrefabs(mod,new[]{go},directoryOverride:dead)!=0||
               d.directory[841]!=null||Map(mod,go)==0||Proof()==0)return false;
            go.Save.Destroyed=true;
            if(Proof()!=0)return false;
            go.Save.Destroyed=false;go.Item.Destroyed=true;
            if(Proof()!=0)return false;
            go.Item.Destroyed=false;go.Destroyed=true;
            return Proof()==0&&!ReferenceEquals(go,null);
        });
        Check("a repeated prefix cannot promote an Awake registration on a skipped Start",()=>{
            PrefabsDirectory.instance=null;
            var row=Item("Deferred",860);
            var d=new PrefabsDirectory{shipItems=null};
            if(Map(mod,row)==0)return false;
            var previous=Begin(d);
            if(Map(mod,row)==0||d.directory[860]!=row)return false;
            Complete(d,previous,false);
            if(SharedPrefabRegistry.ImportedLegacyMaps(new[]{860}).Length!=0||Proof()!=0)return false;
            var next=PrefabsDirectory.instance=new PrefabsDirectory();
            Complete(next,Begin(next));
            return next.directory[860]==row&&Proof()!=0;
        });
        Check("flare template validation rejects incomplete, misordered and corrupted batches",()=>{
            var stock=Enumerable.Range(24560,8).Select(i=>Item("Supply-"+i,i)).ToArray();
            for(int i=0;i<8;i++)stock[i].Item.amount=i<4?8:1;
            if(!NativeContentBindings.FlaresTemplates(stock)||NativeContentBindings.FlaresTemplates(null)||
                NativeContentBindings.FlaresTemplates(stock.Take(7).ToArray())||
                NativeContentBindings.FlaresTemplates(stock.Reverse().ToArray()))return false;
            stock[0].Item.amount=1;
            if(NativeContentBindings.FlaresTemplates(stock))return false;
            stock[0]=null;
            return !NativeContentBindings.FlaresTemplates(stock);
        });
        Check("departure World Content check tolerates null or unready title directory while still rejecting conflicts",()=>{
            const int id=845;
            var template=Item("Scroll",id);template.Item.amount=8;
            ModApiRuntime.FixturePackage(template);
            PrefabsDirectory.instance=null;
            if(Proof()!=0||ModApiRuntime.DepartureFingerprint()!=789)return false;
            var unready=PrefabsDirectory.instance=new PrefabsDirectory();
            if(Proof()!=0||ModApiRuntime.DepartureFingerprint()!=789)return false;
            unready.directory[id]=Item("Foreign",id);
            if(ModApiRuntime.DepartureFingerprint()!=0)return false;
            unready.directory[id]=null;unready.shipItems[id]=new ShipItem();
            if(ModApiRuntime.DepartureFingerprint()!=0)return false;
            unready.directory=null;unready.shipItems=null;
            if(Proof()!=0||ModApiRuntime.DepartureFingerprint()!=789)return false;
            template.Destroyed=true;
            return ModApiRuntime.DepartureFingerprint()==0;
        });
        Check("RebindReadyDirectoryIfIdle restores deferred templates after host transition without marking unready directories ready",()=>{
            var template=Item("DeferredAnchor",882);
            if(!ModApiRuntime.TryRegisterLegacyPrefabs(ModApiRuntime.Owner,new[]{template}))return false;
            uint expected=Proof();
            CoopBehaviour.Instance.RestoringHostThisGamePrefabs=true;
            var title=PrefabsDirectory.instance=new PrefabsDirectory();
            Complete(title,Begin(title));
            if(title.directory[882]!=null||Proof()!=0)return false;
            ModApiRuntime.RebindReadyDirectoryIfIdle();
            if(title.directory[882]!=null||Proof()!=0)return false;
            CoopBehaviour.Instance.RestoringHostThisGamePrefabs=false;
            ModApiRuntime.RebindReadyDirectoryIfIdle();
            if(title.directory[882]!=template||Proof()!=expected)return false;
            var unready=PrefabsDirectory.instance=new PrefabsDirectory();
            ModApiRuntime.RebindReadyDirectoryIfIdle();
            if(SharedPrefabRegistry.IsReady(unready)||unready.directory[882]!=null||Proof()!=0)return false;
            // A destroyed CoopBehaviour singleton must not appear to be restoring host prefabs.
            CoopBehaviour.Instance.RestoringHostThisGamePrefabs=true;
            CoopBehaviour.Instance.Destroyed=true;
            Complete(unready,Begin(unready));
            return SharedPrefabRegistry.IsReady(unready)&&unready.directory[882]==template&&Proof()==expected;
        });
        Check("live legacy registration atomically merges pending rows for the same owner",()=>{
            PrefabsDirectory.instance=null;
            var first=Item("PendingOne",890);var second=Item("LiveTwo",891);
            if(Map(mod,first)==0||!SharedPrefabRegistry.HasPendingLegacy(mod))return false;
            var d=PrefabsDirectory.instance=new PrefabsDirectory();
            SharedPrefabRegistry.MarkDirectoryReady(d);
            d.directory[890]=Item("Blocker",890);
            if(Map(mod,second)!=0||d.directory[891]!=null||!SharedPrefabRegistry.HasPendingLegacy(mod))return false;
            d.directory[890]=null;
            uint fp=Map(mod,second);
            return fp!=0&&!SharedPrefabRegistry.HasPendingLegacy(mod)&&d.directory[890]==first&&d.directory[891]==second&&
                SharedPrefabRegistry.LegacyCatalog(mod,out var live)&&live==fp;
        });
        Check("ConfirmGrant ignores null registration rows and enforces World Content negotiated flag",()=>{
            const int id=846;
            var template=Item("Lantern",id);template.Item.amount=8;
            var d=PrefabsDirectory.instance;d.directory[id]=template;d.shipItems[id]=template.Item;
            ModApiRuntime.FixturePackage(template);
            var row=ModApiRuntime.BuildHandshakeRecords().Single();
            var offered=new ModRegistrationRecord[]{null,row};
            var current=new ModRegistrationRecord[]{null,row};
            var grant=new NegotiatedModApiEntry {ModId=row.ModId,SchemaVersion=row.SchemaVersion,Requirement=row.Requirement,NegotiatedFlags=0x180};
            if(!NativeContentAdmission.ConfirmGrant(offered,current,new[]{grant},out _))return false;
            grant.NegotiatedFlags=0x100;
            return !NativeContentAdmission.ConfirmGrant(offered,current,new[]{grant},out _);
        });
        Check("finalizer unwinds starting directory even when an earlier finalizer swallows an exception and skips postfix",()=>{
            var live=PrefabsDirectory.instance;
            var aborted=new PrefabsDirectory();
            var previous=Begin(aborted);
            if(!ReferenceEquals(SharedPrefabRegistry.ActiveDirectory,aborted))return false;
            // Simulate an earlier Harmony finalizer swallowing an exception so Postfix was skipped and Finalizer sees null.
            if(Patch("Finalizer",aborted,previous,null)!=null)return false;
            return ReferenceEquals(SharedPrefabRegistry.ActiveDirectory,live)&&!SharedPrefabRegistry.IsReady(aborted);
        });
        Check("WorldContentSlot rejects non-positive prefab IDs without throwing",()=>{
            var d=PrefabsDirectory.instance;
            var zero=Item("Zero",0); zero.Item.amount=8;
            var neg=Item("Neg",-1); neg.Item.amount=8;
            return !NativeContentBindings.WorldContentSlot(d,0,zero,"Zero",typeof(ShipItem),8,true) &&
                !NativeContentBindings.WorldContentSlot(d,0,zero,"Zero",typeof(ShipItem),8,false) &&
                !NativeContentBindings.WorldContentSlot(d,-1,neg,"Neg",typeof(ShipItem),8,true) &&
                !NativeContentBindings.WorldContentSlot(d,-1,neg,"Neg",typeof(ShipItem),8,false);
        });
        Console.WriteLine($"Prefab admission: {passes} passed, {fails} failed"); return fails==0?0:1;
    }
}
