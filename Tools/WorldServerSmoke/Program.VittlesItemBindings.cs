using System;
using System.Linq;
using System.IO;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal partial class Program
{
    private static void TestGalleyDirectHandOwner(string root)
    {
        const uint pot = 71059, a = 10, b = 11;
        var owner = IdentityCrypto.GenerateIdentity();
        var guest = IdentityCrypto.GenerateIdentity();
        var mod = MakeModRec(GalleyScopedItem.Guid, ModRequirementPolicy.ClientOptional);
        mod.ModVersion = "1.0.80"; mod.Flags |= ModScopeWire.ScopeAwareRegistration;
        using var w = new V5World(root, "galley-leader-direct-hand", GalleyScopedItem.Guid);
        var shore = new Vector3(150,0,0);
        w.Join(a, owner, shore, mod); w.Step(12);
        Assert(w.Leader(a) == a, "lone host actually simulates this bubble");
        w.Host.Database.Items[pot] = HeldConsume(pot, 157, owner.PlayerId, 2, 4);
        byte[] Recipe(byte tag)
        {
            var raw = GalleyScopedItem.Pack(157, 4f, 0, new byte[] { tag, 1, 0, 0, 5, 23, 7 });
            var value = new byte[9 + raw.Length]; value[0] = 1;
            BitConverter.GetBytes(35d).CopyTo(value,1); raw.CopyTo(value,9); return value;
        }
        OperationReceiptStatus Put(uint actor, uint expected, byte tag) =>
            w.Write(actor, ModStateScope.Item, 0, item:pot, key:GalleyScopedItem.Key, expected:expected, raw:Recipe(tag));
        uint Check(byte tag)
        {
            Assert(w.Host.ModApi.TryGetItem(pot, w.ModId, GalleyScopedItem.Key, out var saved, out uint rev) &&
                saved.SequenceEqual(Recipe(tag)), "durable recipe bytes belong to the hand owner");
            return rev;
        }
        Assert(Put(a,0,1) == OperationReceiptStatus.Applied, "lone leader persists the recipe for its own hand: " + w.LastError);
        uint first = Check(1);
        w.Join(b, guest, shore + Vector3.right * 5, mod); w.Step(12);
        Assert(w.Group(a).MemberNetIds.Contains(w.Net(b)), "guest and first player share the same bubble");
        Assert(Put(b,first,2) == OperationReceiptStatus.Rejected && Check(1) == first, "peer cannot overwrite leader's held recipe");
        Assert(Put(a,first,3) == OperationReceiptStatus.Applied, "joining a guest did not revoke the actual holder");
        uint second = Check(3);
        Assert(second > first && Put(a,first,4) == OperationReceiptStatus.Conflict && Check(3) == second,
            "even the actual holder cannot overwrite a later recipe revision");
    }

    private static void TestGalleyOldBinary(string root, string old)
    {
        string control=NewPlayableWorld(root,"vittles-old-control");
        Assert(RunOldServer(old,out string controlOutput,SmokeBoot(control))==0,"unchanged world opens in the old binary: "+controlOutput);
        foreach(bool checkpoint in new[]{false,true})
        {
            string world=NewPlayableWorld(root,checkpoint?"vittles-old-checkpoint":"vittles-old-wal");
            using(var h=M5OrdinaryStartup(world).Open(new NullTransport()))
            {
                const uint item=71256; h.Database.Items[item]=new ItemRecord{ItemId=item,PrefabIndex=156};h.Database.NextItemId=item+1;
                Assert(h.WriteEmbeddedCheckpoint()!=null,"pre-commit checkpoint has physical pot but no recipe");
                Assert(h.ModApi.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,item,"",GalleyScopedItem.Pack(156,4f,0,new byte[]{1,2,3}),
                    ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out _),"VIT1 before the first recipe append");
                Assert((h.Database.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1)==0,"no galley drinking happened");
                if(checkpoint) Assert(h.WriteEmbeddedCheckpoint()!=null,"publish recipe checkpoint");
                h.SimulateCrashDispose();
            }
            var before=M4FileSnapshot(world);string json=Path.Combine(root,Guid.NewGuid().ToString("N")+".json");
            Assert(RunOldServer(old,out var boot,SmokeBoot(world))!=0 && ChangedFiles(world,before)=="","old actual server does not modify the recipe world: "+boot);
            Assert(RunOldServer(old,out var export,"--export-transfer",json,"--world-only","--world",world,"--no-pause")!=0 && !File.Exists(json) && ChangedFiles(world,before)=="",
                "old actual exporter cannot bypass the VIT1 stamp: "+export);
            using var restored=M5OrdinaryStartup(world).Open(new NullTransport());
            Assert((restored.Database.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1)!=0 && restored.ModApi.TryGetItem(71256,GalleyScopedItem.ModId,GalleyScopedItem.Key,out _,out _),"current server can still open and retain the same recipe");
        }
    }

    private static void TestGalleyAdmission(string root)
    {
        var cfg = new ServerConfig { WorldId = "vittles-admission-" + Guid.NewGuid().ToString("N"), PinFirstClientMods = false, DurableCommandWorld = true };
        ModRegistrationRecord Bound()
        {
            var r=MakeModRec(GalleyScopedItem.Guid,ModRequirementPolicy.ClientOptional);
            r.ModVersion="1.0.80"; r.Flags=ModScopeWire.ScopeAwareRegistration; return r;
        }
        var caps = new[] { V5Cap("com.dixiecapt.sailwind.vittles","1.0.80",(ulong)ModFeatures.VittlesSoup) };
        var legacy=IdentityCrypto.GenerateIdentity(); var owner=IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        uint Join(WorldServerHost h,ModApiSmokeTransport t,uint sid,ClientIdentity who,bool bound, bool native,out string why) => V5Join(h,t,sid,who,bound ? new[]{Bound()} : Array.Empty<ModRegistrationRecord>(),native ? caps : null,out why);
        using(var host = V5Host(root,tx,null,cfg))
        {
            Assert(Join(host,tx,11,legacy,false,true,out var why)==0 && why.Contains("Vittles"), "old Vittles peer cannot take authority even before a binding has been written");
            Assert(Join(host,tx,12,owner,true,true,out why)!=0,"new scope-aware owner enters: "+why);
            Assert(Join(host,tx,13,legacy,false,false,out why)==0 && why.Contains("Vittles"),"unscoped client cannot subsequently become leader in a mixed mod world");
            uint pot=71256; host.Database.Items[pot]=HeldConsume(pot,156,owner.PlayerId,2,4);
            Assert(host.ModApi.TryWriteState(GalleyScopedItem.ModId,ModStateScope.Item,GalleyScopedItem.Key,Guid.Empty,pot,"",GalleyScopedItem.Pack(156,4,0,new byte[]{1,2,3}),
                ModVisibility.Public,ModWritePolicy.ScopeAuthorityOnly,true,false,out _),"recipe-only checkpoint");
            Assert(host.WriteEmbeddedCheckpoint()!=null,"checkpoint");
        }
        var tx2=new ModApiSmokeTransport();
        using(var host=V5Host(root,tx2,null,cfg))
        {
            Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.GalleyPotV1)==0 && (host.Database.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1)!=0,"no serving marker: only recipe exists and VIT1 is fenced");
            Assert(Join(host,tx2,14,legacy,false,true,out var why)==0 && why.Contains("Vittles"),"legacy mod peer refused at restart");
            Assert(Join(host,tx2,15,legacy,false,false,out why)==0 && why.Contains("Vittles"),"plain client cannot replace preserved recipe after restart");
            Assert(Join(host,tx2,16,owner,true,true,out why)!=0,"matched registration succeeds: "+why);
        }
        var plainCfg = new ServerConfig { WorldId="plain-"+Guid.NewGuid().ToString("N"), PinFirstClientMods=false };
        var tx3=new ModApiSmokeTransport(); using(var host=V5Host(root,tx3,null,plainCfg))
        {
            Assert(Join(host,tx3,17,legacy,false,false,out var why)!=0,"plain unmodded worlds are unaffected: "+why);
            Assert(Join(host,tx3,18,owner,true,true,out why)==0 && why.Contains("Vittles"),"do not admit the first Vittles actor alongside an already unqualified simulator");
        }
    }

    private static void TestGalleyItemGroups(string root)
    {
        const string name = "galley-two-groups";
        string directory = System.IO.Path.Combine(root, name);
        System.IO.Directory.CreateDirectory(directory);
        System.IO.File.WriteAllText(System.IO.Path.Combine(directory, ItemCatalogService.OverrideFileName),
            @"{""items"":[{""prefabIndex"":655,""name"":""Vittles jar""}]}"); const uint pot = 71056, jar = 71057;
        ModRegistrationRecord Mod()
        {
            var mod = MakeModRec(GalleyScopedItem.Guid, ModRequirementPolicy.ClientOptional);
            mod.Flags |= ModScopeWire.ScopeAwareRegistration; return mod;
        }
        byte[] Capture(int prefab, byte tag)
        {
            byte[] data = GalleyScopedItem.Pack(prefab, prefab == 156 ? 4f : 0f, 0, new byte[] { tag, 1, 0, 0, 5, 23, 7 });
            var value = new byte[9+data.Length]; value[0]=1; BitConverter.GetBytes(35d).CopyTo(value,1);data.CopyTo(value,9);return value;
        }
        var a = new Vector3(150,0,0); var b = new Vector3(100000,0,0);
        using (var seed = new V5World(root,name,GalleyScopedItem.Guid))
        {
            seed.Host.Database.Items[pot] = new ItemRecord { ItemId=pot,PrefabIndex=156,LocalPos=a };
            seed.Host.Database.Items[jar] = new ItemRecord { ItemId=jar,PrefabIndex=655,LocalPos=b };
        }
        var id = Enumerable.Range(0,5).Select(_ => IdentityCrypto.GenerateIdentity()).ToArray();
        byte[] p0=Capture(156,1),p1=Capture(156,5),j0=Capture(655,2),j1=Capture(655,3);
        var prefabs = new[] { new ClientPrefabGroup { OwnerGuid = GalleyScopedItem.Guid, PrefabIndices = new ushort[] { 655 } } };
        using (var world = new V5World(root,name,GalleyScopedItem.Guid) { Prefabs = prefabs })
        {
            void Join(uint sid,int i,Vector3 where) => world.Join(sid,id[i],where,Mod());
            Join(10,0,a);Join(11,1,a+Vector3.right*12);Join(12,2,b);Join(13,3,b+Vector3.right*12);world.Step(12);
            uint left=world.Leader(10,11),right=world.Leader(12,13);
            bool Put(uint sid,uint item,byte[] raw) { world.Host.ModApi.TryGetItem(item,world.ModId,GalleyScopedItem.Key,out _,out uint v); return world.Write(sid,ModStateScope.Item,0,item:item,expected:v,raw:raw)==OperationReceiptStatus.Applied; }
            const uint carried=71058; uint buddy=left==10?11u:10u;
            world.Host.Database.Items[carried]=HeldConsume(carried,156,id[(int)buddy-10].PlayerId,2,4);
            Assert(Put(buddy,carried,p0) && !Put(left,carried,p1), "a non-leader may persist the pot in their own hand; another player's simulator cannot overwrite it");
            Assert(Put(left,pot,p0)&&Put(right,jar,j0),"both elected simulator scopes accept persistent values");
            Assert((world.Host.Database.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1) != 0 &&
                (DurableWorldLayout.Decode(CheckpointWriter.ReadVerifiedDurableCommandMarker(System.IO.Path.Combine(root,name))) & DurableWorldFeatures.VittlesScopedItemsV1) != 0,
                "the physical VIT1 stamp predates checkpoint and survives before any serving");
            Assert(!Put(left,jar,j1)&&!Put(right,pot,p1),"neither distant group can overwrite the other");
            world.Leave(left);world.Step(12);
            Assert(Put(world.Leader(left==10?11u:10u),pot,p1),"successor continues the exact pot: "+world.LastError);
            Assert(Put(world.Leader(12,13),jar,j1),"distant jar does not rewind: "+world.LastError);
            world.Host.SimulateCrashDispose();
        }
        using (var restored = new V5World(root,name,GalleyScopedItem.Guid) { Prefabs = prefabs })
        {
            Assert(restored.Host.ReplayedWalRecords>0 && (restored.Host.Database.RequiredDurableFeatures & DurableWorldFeatures.VittlesScopedItemsV1) != 0,
                "restart through VIT1 WAL, not a clean save");
            restored.Join(14,id[4],a,Mod());
            var entries=restored.T.Sent.Where(s=>s.SessionId==14).Select(s=>s.Msg).OfType<ModStateBaselineMsg>()
                .SelectMany(m=>m.Entries).Where(e=>e.ModId==restored.ModId&&e.KeyId==GalleyScopedItem.Key).ToArray();
            Assert(entries.Single(e=>e.EntityUInt==pot).Value.SequenceEqual(p1)&&entries.Single(e=>e.EntityUInt==jar).Value.SequenceEqual(j1),
                "late join gets exact bytes, identity and timers for both independently updated items");
        }
    }
}
