using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Formatters.Binary;

internal static partial class Program
{
    private static void RunOwnerPersonalOverlayTests()
    {
        void Case(string name, Action<OverlayFixture> check) =>
            Test("HostThisGame T06: " + name, () => WithRuntimeAssembly(a => check(new OverlayFixture(a))));
        Case("owner copies only personal fields and charts of the exact item", f =>
        {
            var slot = f.Save(); var output = f.Save();
            f.Fill(slot, 3); f.Prefabs(slot, 2, 9); f.Prefabs(output, 2, 8);
            f.Set(slot, "playerGold", 75); f.Set(output, "playerGold", 11);
            var active = f.Rows("SaveMissionData", null, 0); f.Set(output, "savedMissions", active);
            var mods = new Dictionary<string,string>{{"a","b"}}; f.Set(output, "modData", mods);
            var originalPrefab = f.Prefab(output,0); f.Set(originalPrefab,"itemParentObject",65);
            f.Apply(output,slot); f.Check(output,3,3);
            Assert(f.Num(output,"playerGold")==11 && ReferenceEquals(active,f.Get(output,"savedMissions")) &&
                   ReferenceEquals(mods,f.Get(output,"modData")) && f.Num(originalPrefab,"itemParentObject")==65,"non-personal fields unchanged");
            var marked=f.Chart(output,0);
            Assert(marked!=null && ((IList)f.Get(marked,"lines")).Count==1 && f.Chart(output,1)==null,"both id and prefab required");
            Assert(!ReferenceEquals(f.Chart(slot,0),marked) &&
                !ReferenceEquals(((IList)f.Get(f.Chart(slot,0),"lines"))[0], ((IList)f.Get(marked,"lines"))[0]),"chart line independently copied");
            // Mutating every source collection after import cannot alter the load candidate.
            f.FillExisting(slot,19); f.Check(output,3,3);
        });
        Case("T08 cold host refuses marked charts omitted from the native load, not ordinary nested items", f =>
        {
            var slot=f.Save(); f.Prefabs(slot,2,9);
            var first=f.Prefab(slot,0); var ordinary=f.Prefab(slot,1);
            f.Set(first,"inventorySlot",-1); f.Set(ordinary,"inventorySlot",-1);
            f.Set(ordinary,"chartData",null);
            var require=f.Asm.GetType("SailwindCoop.Sync.OwnerPersonalOverlay",true)
                .GetMethod("RequireColdHostChartConservation",OverlayFixture.All);
            Assert(require!=null,"missing marked chart preflight");
            void Check(bool allowed)
            {
                var before=f.Bytes(slot); bool accepted=true;
                try { require.Invoke(null,new[]{slot}); }
                catch(TargetInvocationException ex) when(ex.InnerException is InvalidDataException)
                {
                    accepted=false;
                    Assert(ex.InnerException.Message.Contains("chart"),"no useful chart refusal");
                }
                Assert(accepted==allowed && before.SequenceEqual(f.Bytes(slot)),"marked chart gate or input changed");
            }
            f.Set(ordinary,"crateId",4); Check(true); // ordinary nested item stays supported
            f.Set(first,"crateId",4); Check(false); // marked chart would actually be deferred
            f.Set(first,"chartData",f.MakeChart(false)); Check(true); // empty chart is safe
            f.Set(first,"chartData",f.MakeChart(true));
            f.Set(first,"crateId",0); f.Set(first,"inventorySlot",104); Check(false); // cart
            f.Set(first,"inventorySlot",1); Check(true); // belt
            f.Set(first,"inventorySlot",-1); Check(true); // deck or shore
            f.Set(first,"instanceId",0); Check(false); // importer would remap its ID
            f.Set(first,"instanceId",111); Check(false); // collision would remap one item
            f.Set(first,"instanceId",110); Check(true);
        });
        Case("empty live cannot erase slot, filled live wins without replacing legacy log", f =>
        {
            var slot=f.Save(); f.Fill(slot,4); var output=f.Save();
            var empty=f.Save(); f.Fill(empty,0); var live=f.Live(empty);
            f.Merge(output,live,slot); f.Check(output,4,4);
            var filled=f.Save(); f.Fill(filled,6); live=f.Live(filled);
            f.Merge(output,live,slot); f.Check(output,6,4);
            f.FillExisting(filled,13); f.FillExisting(slot,17); f.Check(output,6,4);
        });
        Case("erased live chart stays erased, unread chart keeps disk marks", f =>
        {
            var src=f.Save(); var dst=f.Save(); f.Prefabs(src,2,9); f.Prefabs(dst,2,9);
            var scene=f.Live(f.Save());
            var recorder=scene.GetType().GetMethod("RecordChartRead",OverlayFixture.All);
            Assert(recorder!=null,"missing exact successful-read registration");
            recorder.Invoke(scene,new[]{(object)110,2,f.MakeChart(false)});
            recorder.Invoke(scene,new[]{(object)111,8,f.MakeChart(false)}); // not our prefab
            f.Merge(dst,scene,src);
            Assert(f.Chart(dst,0)!=null && ((IList)f.Get(f.Chart(dst,0),"lines")).Count==0,"read empty chart does not resurrect marks");
            Assert(((IList)f.Get(f.Chart(dst,1),"lines")).Count==1,"missing exact live read retains disk");
        });
        Case("short and sparse arrays can be loaded by 1.0.6", f =>
        {
            var slot=f.Save(); var dst=f.Save(); f.Fill(slot,7);
            var sourcePrice=((Array)f.Get(slot,"playerKnownPrices")).GetValue(0);
            f.Set(sourcePrice,"sellPrices",new[]{7}); f.Set(sourcePrice,"buyPrices",null);
            f.Apply(dst,slot);
            var prices=(Array)f.Get(dst,"playerKnownPrices");
            var firstPrice=prices.GetValue(0);
            Assert(prices.Length>=34 && prices.Cast<object>().Skip(1).All(p=>p==null),"unknown ports stay null and native port array is load-safe");
            Assert(((int[])f.Get(firstPrice,"sellPrices")).Length>=65 && ((int[])f.Get(firstPrice,"sellPrices"))[0]==7 &&
                ((int[])f.Get(firstPrice,"sellPrices")).Skip(1).All(n=>n==0) && ((int[])f.Get(firstPrice,"buyPrices")).All(n=>n==0),"known prices kept; absent goods stay native zero sentinel");
            var logs=(Array)f.Get(dst,"loggedMissions"); var receipts=(Array)f.Get(dst,"tradeReceipts");
            var days=(Array)f.Get(dst,"currencyDayLogs");
            Assert(logs.Length>=10 && logs.Cast<object>().All(x=>x!=null) && receipts.Length>=12,"mission and receipt sizes");
            Assert(days.Length==4 && days.Cast<Array>().All(x=>x!=null && x.Length>=21 && x.GetValue(0)!=null && x.GetValue(20)!=null),"all four currency logs safe for load and next transaction");
            Assert(((int[])f.Get(((Array)days.GetValue(0)).GetValue(0),"profits")).Length>=13,"native ledger category count preserved");
        });
        Case("mismatched receipt arrays keep each native ShowReceipt index valid", f =>
        {
            var slot=f.Save(); f.Fill(slot,7);
            var receipt=((Array)f.Get(slot,"tradeReceipts")).GetValue(0);
            var goods=new int[15]; goods[14]=7;
            var amounts=new int[13]; amounts[12]=3;
            var totals=new int[16]; totals[15]=11;
            f.Set(receipt,"goods",goods); f.Set(receipt,"tradeAmounts",amounts);
            f.Set(receipt,"tradeTotals",totals); f.Set(receipt,"tradeCurrencies",new[]{2});
            void Check(object dst)
            {
                var copy=((Array)f.Get(dst,"tradeReceipts")).GetValue(0);
                var g=(int[])f.Get(copy,"goods"); var a=(int[])f.Get(copy,"tradeAmounts");
                var t=(int[])f.Get(copy,"tradeTotals"); var c=(int[])f.Get(copy,"tradeCurrencies");
                // Native ShowReceipt iterates goods.Length and dereferences the other three arrays at i.
                Assert(g.Length==15 && a.Length==15 && t.Length==16 && c.Length==15,
                    "parallel receipt arrays cannot be shorter than the native iteration");
                Assert(g[14]==7 && a[12]==3 && t[15]==11 && c[0]==2 &&
                    a[14]==0 && t[14]==0 && c[14]==0,"preserve known cells and use native zero for absent ones");
            }
            var owner=f.Save(); f.Apply(owner,slot); Check(owner);
            var exported=f.Save(); f.Merge(exported,f.Live(slot),null); Check(exported);
            Assert(goods.Length==15 && amounts.Length==13 && totals.Length==16,"source shape unchanged");
        });
        Case("short quests use the observed native shape and empty quests preserve defaults", f =>
        {
            var src=f.Save(); var dst=f.Save(); f.Set(dst,"quests",new int[5]);
            f.Set(src,"quests",new int[0]); f.Apply(dst,src);
            Assert(((int[])f.Get(dst,"quests")).Length==5,"empty source cannot erase initialized native shape");
            f.Set(src,"quests",new[]{-5}); f.Apply(dst,src);
            Assert(((int[])f.Get(dst,"quests")).SequenceEqual(new[]{-5,0,0,0,0}),"short source preserves observed required shape");
            var empty=f.Save(); f.Set(src,"quests",new int[0]); f.Apply(empty,src);
            Assert(f.Get(empty,"quests")==null,"empty source leaves native initialization intact");
            var shortLive=f.Save(); f.Set(shortLive,"quests",new[]{-1}); f.Merge(dst,f.Live(shortLive),null);
            Assert(((int[])f.Get(dst,"quests")).SequenceEqual(new[]{-1,0,0,0,0}),"short live does not truncate native shape");
            var disk=f.Save(); f.Set(disk,"quests",new[]{-5}); var blankLive=f.Save(); f.Set(blankLive,"quests",new int[5]);
            var rebuilt=f.Save(); f.Merge(rebuilt,f.Live(blankLive),disk);
            Assert(((int[])f.Get(rebuilt,"quests")).SequenceEqual(new[]{-5,0,0,0,0}),"empty live keeps filled disk and supplies native shape");
        });
        Case("canonical owner arm is exact and one-shot through bootstrap reset", f =>
        {
            var synth=f.Asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer",true);
            var instance=Activator.CreateInstance(synth); var source=f.Save(); f.Fill(source,8);
            var arm=synth.GetMethod("BindCanonicalOwnerPersonalSource",OverlayFixture.All);
            var consume=synth.GetMethod("TakeCanonicalOwnerPersonalSource",OverlayFixture.All);
            Assert(arm!=null && consume!=null,"canonical production source handoff missing");
            bool route=true; Func<bool> current=()=>route;
            void Arm()=>arm.Invoke(instance,new object[]{source,"world",7UL,5,current});
            object Take(string world="world",ulong epoch=7)=>consume.Invoke(instance,new object[]{world,epoch});
            Arm(); var copied=Take(); Assert(copied!=null && Take()==null,"exact owner consumes once");
            Arm(); Assert(Take("other")==null && Take()==null,"wrong world consumed/denied");
            Arm(); Assert(Take("world",8)==null && Take()==null,"wrong epoch consumed/denied");
            Arm(); route=false; Assert(Take()==null,"retired link/ticket cannot use source"); route=true;
            Arm(); synth.GetMethod("ClearOwnerPersonalSource",OverlayFixture.All).Invoke(instance,null); Assert(Take()==null,"reset forgets scoped source");
            using var plugin=Mono.Cecil.AssemblyDefinition.ReadAssembly(ItemReliabilityTests.PluginPath());
            var coop=plugin.MainModule.GetType("SailwindCoop.Runtime.CoopBehaviour");
            var boot=plugin.MainModule.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer");
            bool Ordered(Mono.Cecil.TypeDefinition type, string name, params string[] calls)
            {
                foreach(var m in type.Methods.Where(m=>m.Name==name && m.HasBody))
                {
                    int at=0;
                    foreach(var i in m.Body.Instructions)
                        if(at<calls.Length && i.Operand is Mono.Cecil.MethodReference r && r.Name==calls[at]) at++;
                    if(at==calls.Length) return true;
                }
                return false;
            }
            Assert(Ordered(coop,"TryStartContinueStandardEmbeddedOwnerWithAudience","TryPrepareStandardEmbeddedOwner","TryStartPreparedOwner") &&
                Ordered(coop,"TryStartPreparedOwner","TryOwnStagedOwnerLink","TryConnectEmbeddedOwner") &&
                Ordered(coop,"TryConnectEmbeddedOwner","StartDedicatedClientSessionCore","HasOwnerConnectStarted","TryArmLocalGuestAdmission","BindCanonicalOwnerPersonalSource") &&
                Ordered(boot,"OnJoinBootstrapEnd","TakeCanonicalOwnerPersonalSource","CompleteJoinSaveBytes") &&
                Ordered(boot,"Reset","ClearOwnerPersonalSource","ClearStagedLoadFile"),"real canonical route and reset call tested handoff");
        });
        Case("source is one-shot and an ordinary guest writes identical bytes", f =>
        {
            var slot=f.Save(); f.Fill(slot,7); var dst=f.Save();
            var synth=f.Asm.GetType("SailwindCoop.Sync.ClientBootstrapSynthesizer",true);
            var property=synth.GetProperty("OwnerPersonalSource",OverlayFixture.All);
            var consume=synth.GetMethod("TakeCanonicalOwnerPersonalSource",OverlayFixture.All);
            Assert(property!=null && consume!=null,"missing owner-only source lifecycle");
            var guest=Activator.CreateInstance(synth);
            var before=f.Bytes(dst); property.SetValue(guest,slot);
            f.CheckBootstrapBytes(synth, guest, slot);
            property.SetValue(guest,slot);
            f.Apply(dst,consume.Invoke(guest,new object[]{"world",7UL})); Assert(before.SequenceEqual(f.Bytes(dst)) && property.GetValue(guest)==null,"guest byte result unchanged");
            var owner=Activator.CreateInstance(synth);
            synth.GetMethod("BindCanonicalOwnerPersonalSource",OverlayFixture.All).Invoke(owner,
                new object[]{slot,"world",7UL,5,(Func<bool>)(()=>true)});
            var bound=consume.Invoke(owner,new object[]{"world",7UL});
            f.Apply(dst,bound.GetType().GetField("Save",OverlayFixture.All).GetValue(bound)); f.Check(dst,7,7);
            Assert(consume.Invoke(owner,new object[]{"world",7UL})==null,"cannot reuse previous source");
        });
    }

    private sealed class OverlayFixture
    {
        internal readonly Assembly Asm;
        private readonly Assembly game;
        internal const BindingFlags All=BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;
        internal OverlayFixture(Assembly a){Asm=a; game=Assembly.Load("Assembly-CSharp");}
        internal object Save()=>FormatterServices.GetUninitializedObject(game.GetType("SaveContainer",true));
        internal object New(string name)=>Activator.CreateInstance(game.GetType(name,true));
        internal object Get(object obj,string field)=>obj.GetType().GetField(field).GetValue(obj);
        internal int Num(object obj,string field)=>(int)Get(obj,field);
        internal void Set(object obj,string field,object value)=>obj.GetType().GetField(field).SetValue(obj,value);
        internal Array Rows(string name,object first,int length=1){var a=Array.CreateInstance(game.GetType(name,true),length); if(length>0)a.SetValue(first,0);return a;}
        private object Row(object save,string key)=>((Array)Get(save,key)).GetValue(0);
        internal void Fill(object save,int n)
        {
            foreach(var pair in new[]{Tuple.Create("loggedMissions","LoggedMission"),Tuple.Create("tradeReceipts","TradeReceipt"),Tuple.Create("playerKnownPrices","PriceReport"),Tuple.Create("dayLogs","DaySheet")})
                Set(save,pair.Item1,Rows(pair.Item2,New(pair.Item2)));
            Set(save,"quests",new int[1]);
            var row=Rows("DaySheet",New("DaySheet")); var grid=Array.CreateInstance(row.GetType(),2); grid.SetValue(row,0); Set(save,"currencyDayLogs",grid);
            FillExisting(save,n);
        }
        internal void FillExisting(object save,int n)
        {
            Set(Row(save,"loggedMissions"),"goodIndex",n); var tr=Row(save,"tradeReceipts");
            Set(tr,"day",n==0?-1:n); ((int[])Get(tr,"goods"))[0]=n;
            ((int[])Get(save,"quests"))[0]=n; ((int[])Get(Row(save,"playerKnownPrices"),"sellPrices"))[0]=n;
            Set(Row(save,"dayLogs"),"day",n);
            var cur=((Array)Row(save,"currencyDayLogs")).GetValue(0); Set(cur,"expenses",new[]{n}); Set(cur,"profits",new[]{n});
        }
        internal void Check(object save,int n,int legacy)
        {
            Assert(Num(Row(save,"loggedMissions"),"goodIndex")==n && Num(Row(save,"tradeReceipts"),"day")==n &&
                ((int[])Get(Row(save,"tradeReceipts"),"goods"))[0]==n && ((int[])Get(save,"quests"))[0]==n &&
                ((int[])Get(Row(save,"playerKnownPrices"),"sellPrices"))[0]==n && Num(Row(save,"dayLogs"),"day")==legacy &&
                ((int[])Get(((Array)Row(save,"currencyDayLogs")).GetValue(0),"expenses"))[0]==n,"journals/receipts/quests/known prices/legacy and currency days");
        }
        internal object MakeChart(bool marked)
        {
            var chart=New("ChartData"); var lines=(IList)Activator.CreateInstance(chart.GetType().GetField("lines").FieldType);
            if(marked)lines.Add(New("ChartLine")); Set(chart,"lines",lines); return chart;
        }
        internal object Prefab(object sc,int i)=>((IList)Get(sc,"savedPrefabs"))[i];
        internal object Chart(object sc,int i)=>Get(Prefab(sc,i),"chartData");
        internal void Prefabs(object sc,params int[] indices)
        {
            var list=(IList)Activator.CreateInstance(sc.GetType().GetField("savedPrefabs").FieldType);
            for(int i=0;i<indices.Length;i++){var p=FormatterServices.GetUninitializedObject(game.GetType("SavePrefabData"));Set(p,"prefabIndex",indices[i]);Set(p,"instanceId",110+i);list.Add(p);}
            Set(sc,"savedPrefabs",list);
            if(Get(sc,"loggedMissions")!=null || indices[1]==9)foreach(var p in list)Set(p,"chartData",MakeChart(true));
        }
        internal void Apply(object dst,object src)=>Asm.GetType("SailwindCoop.Sync.OwnerPersonalOverlay",true).GetMethod("Apply",All).Invoke(null,new[]{dst,src});
        internal object Live(object sc)
        {
            var live=Activator.CreateInstance(Asm.GetType("SailwindCoop.Sync.LiveSceneExportOverlay",true));
            foreach(string k in new[]{"LoggedMissions","TradeReceipts","Quests","PlayerKnownPrices","CurrencyDayLogs"})Set(live,k,Get(sc,char.ToLowerInvariant(k[0])+k.Substring(1)));
            return live;
        }
        internal void Merge(object dst,object live,object src)=>Asm.GetType("SailwindCoop.Sync.LiveSceneSaveMerger",true).GetMethod("ApplyOverlay").Invoke(null,new[]{dst,live,src});
        internal void CheckBootstrapBytes(Type synth, object guest, object slot)
        {
            var dbType=Asm.GetType("SailwindCoop.WorldServer.WorldDatabase",true);
            var db=dbType.GetMethod("CreateStarterWorld").Invoke(null,new object[]{"T06-guest",0});
            Guid id=Guid.NewGuid();
            dbType.GetMethod("GetOrCreatePlayer").Invoke(db,new object[]{id,"Guest","",false});
            byte[] raw=(byte[])dbType.GetMethod("BuildJoinBootstrapRaw").Invoke(db,new object[]{id,1L,false});
            object decoded=Asm.GetType("SailwindCoop.WorldServer.JoinBootstrapCodec",true).GetMethod("Decode").Invoke(null,new object[]{raw});
            byte[] template=Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n");
            byte[] expected=(byte[])synth.GetMethod("SynthesizeSaveBytes").Invoke(null,new[]{(object)template,decoded});
            synth.GetProperty("OwnerPersonalSource",All).SetValue(guest,slot);
            var consume=synth.GetMethod("TakeCanonicalOwnerPersonalSource",All);
            object source=consume.Invoke(guest,new object[]{"world",7UL});
            var deferred=Activator.CreateInstance(typeof(List<>).MakeGenericType(Asm.GetType("SailwindCoop.WorldServer.ItemRecord",true)));
            var build=synth.GetMethods(All).Single(m=>m.Name=="SynthesizeSaveContainer" && m.GetParameters().Length==3);
            object container=build.Invoke(null,new[]{template,decoded,deferred});
            var complete=synth.GetMethod("CompleteJoinSaveBytes",All);
            var actual=(byte[])complete.Invoke(null,new[]{container,deferred,source,null});
            Assert(expected.SequenceEqual(actual),"actual staged guest bootstrap preserves baseline bytes");
        }
        internal byte[] Bytes(object sc){using var stream=new MemoryStream();new BinaryFormatter().Serialize(stream,sc);return stream.ToArray();}
    }
}