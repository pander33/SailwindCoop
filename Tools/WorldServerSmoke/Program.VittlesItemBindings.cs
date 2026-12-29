using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal partial class Program
{
    private static void TestGalleyItemGroups(string root)
    {
        const string name = "galley-two-groups"; const uint pot = 71056, jar = 71057;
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
        using (var world = new V5World(root,name,GalleyScopedItem.Guid))
        {
            void Join(uint sid,int i,Vector3 where) => world.Join(sid,id[i],where,Mod());
            Join(10,0,a);Join(11,1,a+Vector3.right*12);Join(12,2,b);Join(13,3,b+Vector3.right*12);world.Step(12);
            uint left=world.Leader(10,11),right=world.Leader(12,13);
            bool Put(uint sid,uint item,byte[] raw) { world.Host.ModApi.TryGetItem(item,world.ModId,GalleyScopedItem.Key,out _,out uint v); return world.Write(sid,ModStateScope.Item,0,item:item,expected:v,raw:raw)==OperationReceiptStatus.Applied; }
            const uint carried=71058; uint buddy=left==10?11u:10u;
            world.Host.Database.Items[carried]=HeldConsume(carried,156,id[(int)buddy-10].PlayerId,2,4);
            Assert(Put(buddy,carried,p0) && !Put(left,carried,p1), "a non-leader may persist the pot in their own hand; another player's simulator cannot overwrite it");
            Assert(Put(left,pot,p0)&&Put(right,jar,j0),"both elected simulator scopes accept persistent values");
            Assert(!Put(left,jar,j1)&&!Put(right,pot,p1),"neither distant group can overwrite the other");
            world.Leave(left);world.Step(12);
            Assert(Put(world.Leader(left==10?11u:10u),pot,p1),"successor continues the exact pot: "+world.LastError);
            Assert(Put(world.Leader(12,13),jar,j1),"distant jar does not rewind: "+world.LastError);
            world.Host.SimulateCrashDispose();
        }
        using (var restored = new V5World(root,name,GalleyScopedItem.Guid))
        {
            Assert(restored.Host.ReplayedWalRecords>0,"restart through the WAL, not a clean save");
            restored.Join(14,id[4],a,Mod());
            var entries=restored.T.Sent.Where(s=>s.SessionId==14).Select(s=>s.Msg).OfType<ModStateBaselineMsg>()
                .SelectMany(m=>m.Entries).Where(e=>e.ModId==restored.ModId&&e.KeyId==GalleyScopedItem.Key).ToArray();
            Assert(entries.Single(e=>e.EntityUInt==pot).Value.SequenceEqual(p1)&&entries.Single(e=>e.EntityUInt==jar).Value.SequenceEqual(j1),
                "late join gets exact bytes, identity and timers for both independently updated items");
        }
    }
}
