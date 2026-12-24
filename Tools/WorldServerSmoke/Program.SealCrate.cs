using System;
using System.IO;
using System.Linq;
using UnityEngine;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using Wire = SailwindCoop.Net.SealCrateWire;

internal static partial class Program
{
    private static int RunSealCrateOnly()
    {
        string root=Path.Combine(Path.GetTempPath(),"seal-crate-"+Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Test("SealCrate exact BetterFishing mapping and bounded wire", TestSealCrateWire);
            Test("SealCrate exact closure, zero nails, terminal replay",()=>TestSealCrateAtomic(root));
            Test("SealCrate negotiated route and compatibility",()=>TestSealCrateRoute(root));
            Test("SealCrate flush-before-apply recovery",()=>TestSealCrateCrash(root));
            Test("SealCrate full WorldPack retains receipts and portable refuses",()=>TestSealCratePack(root));
            Console.WriteLine("SealCrate: "+_passed+" passed, "+_failed+" failed");
            return _failed==0?0:1;
        }
        finally { Directory.Delete(root,true); }
    }
    private static void TestSealCrateWire()
    {
        int[] fish={32,46,33,34,36,37}, crates={9,6,1,19,18,14}, counts={16,16,12,9,16,16};
        for(int i=0;i<fish.Length;i++) Assert(Wire.TryRecipe(fish[i],out int p,out int n)&&p==crates[i]&&n==counts[i],"vendor recipe "+fish[i]);
        Assert(!Wire.TryRecipe(31,out _,out _),"nonsealable fish");
        var q = new Wire.Request(Guid.NewGuid(),1,new Wire.Ref(2,1),new Wire.Ref(3,1),new Wire.Ref(4,1),new[]{new Wire.Ref(5,1)});
        Assert(Wire.TryRead(q.Encode(),out Wire.Request same)&&same.Encode().SequenceEqual(q.Encode()),"exact wire roundtrip");
        Assert(!Wire.TryRead(q.Encode().Concat(new byte[]{1}).ToArray(),out Wire.Request _),"trailing byte rejected");
        Assert(!new Wire.Request(q.Id,1,q.Crate,q.Nails,q.Hammer,new[]{new Wire.Ref(5,1),new Wire.Ref(5,1)}).Valid,"duplicate IDs rejected");
        Assert(Wire.TryProjectNewerNailDebit(Wire.NailsPrefab,false,2,1,1f,0f,out float debit)&&debit==0f,"canonical nail debit survives newer speculative movement");
        Assert(!Wire.TryProjectNewerNailDebit(Wire.NailsPrefab,false,2,3,0f,1f,out _),"older nail debit never overwrites newer committed scalars");
        Assert(Wire.TryProjectNewerNailDebit(Wire.NailsPrefab,false,2,1,0f,1f,out float retained)&&retained==0f,"delayed debit never restores unavailable nails");
        Assert(!Wire.TryProjectNewerNailDebit(99,false,2,1,1f,0f,out _)&&!Wire.TryProjectNewerNailDebit(Wire.NailsPrefab,true,2,1,1f,0f,out _),"nails-only scalar path cannot revive or alter unrelated prefabs");
        Assert(Wire.UseAtomicSealing(true,true)&&!Wire.UseAtomicSealing(true,false)&&!Wire.UseAtomicSealing(false,true),"legacy sessions preserve their existing path; negotiated sessions use atomic sealing");
        Assert(Wire.NativeProjectionQualified,"explicitly enabled pending live acceptance");
        Assert(Wire.BlockNativeDuringTransition(true,true,true)&&!Wire.BlockNativeDuringTransition(true,true,false)&&!Wire.BlockNativeDuringTransition(false,true,true)&&!Wire.BlockNativeDuringTransition(true,false,true),"qualified borrowed bootstrap/teardown vetoes vendor mutation while Solo, legacy and mod-owned paths remain unchanged");
    }
    private static void TestSealCrateAtomic(string root)
    {
        var cfg=NativeConsumeConfig("seal-crate-v1"); var world=Path.Combine(root,cfg.WorldId);
        var actor=Guid.NewGuid(); uint output=0; Wire.Request accepted=default;
        const uint crate=20001,nails=20002,hammer=20003,first=20004;
        using(var host=new WorldServerHost(world,new NullTransport(),cfg))
        {
            host.Database.GetOrCreatePlayer(actor,"Sealer","");
            host.Database.Items[crate]=new ItemRecord{ItemId=crate,PrefabIndex=800,Amount=0};
            host.Database.Items[nails]=new ItemRecord{ItemId=nails,PrefabIndex=802,Amount=1};
            host.Database.Items[hammer]=HeldConsume(hammer,159,actor,1,1);
            for(uint i=0;i<16;i++) host.Database.Items[first+i]=new ItemRecord{ItemId=first+i,PrefabIndex=32,ParentItemId=crate,Placement=ItemPlacementKind.Container};
            host.Database.NextItemId=first+16;
            var wal=new SealCrateWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
            Wire.Request Request() => new Wire.Request(Guid.NewGuid(),host.Database.WorldEpoch,new Wire.Ref(crate,1),new Wire.Ref(nails,1),new Wire.Ref(hammer,1),Enumerable.Range(0,16).Select(i=>new Wire.Ref(first+(uint)i,1)).ToArray());
            // No mutation is possible with a different custody / member revision or an omitted child.
            var stale=Request(); host.Database.Items[first].ItemRevision=2;
            Assert(!wal.Commit(actor,stale,10,_=>true).Applied,"stale member refused"); host.Database.Items[first].ItemRevision=1;
            host.Database.Items[hammer].HolderPlayerId=Guid.NewGuid(); Assert(!wal.Commit(actor,Request(),11,_=>true).Applied,"foreign hammer refused");host.Database.Items[hammer].HolderPlayerId=actor;
            var wrong=Request(); wrong=new Wire.Request(Guid.NewGuid(),wrong.Epoch,wrong.Crate,wrong.Nails,wrong.Hammer,wrong.Fish.Take(15).ToArray());
            Assert(!wal.Commit(actor,wrong,12,_=>true).Applied&&host.Database.Items[nails].Amount==1&&host.Database.Items[crate].Placement!=ItemPlacementKind.Tombstone,"omitted child refused without effects");
            accepted=Request();var result=wal.Commit(actor,accepted,13,_=>true);output=result.Output;
            Assert(result.Applied&&output>first+15&&host.Database.Items[crate].Placement==ItemPlacementKind.Tombstone&&host.Database.Items[nails].Placement!=ItemPlacementKind.Tombstone&&host.Database.Items[nails].Amount==0,"one atomic commit, zero nails retained");
            var sealedCrate=host.Database.Items[output]; Assert(sealedCrate.PrefabIndex==9&&sealedCrate.Amount==16&&sealedCrate.Health==0&&sealedCrate.MissionIndex==-1,"canonical output");
            Assert(accepted.Fish.All(f=>host.Database.Items[f.Id].Placement==ItemPlacementKind.Tombstone),"all fish consumed");
            Assert(wal.Commit(actor,accepted,14,_=>false).Output==output,"identical retry returns exact receipt before checking authority");
            Assert(!wal.Commit(actor,Request(),15,_=>true).Applied,"new request cannot repeat consumed inputs");
        }
        using(var host=new WorldServerHost(world,new NullTransport(),cfg))
        {
            var wal=new SealCrateWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
            Assert(wal.Commit(actor,accepted,16,_=>false).Output==output&&host.Database.Items[output].PrefabIndex==9&&host.Database.Items[nails].Amount==0,"durable receipt and effects survive reopen");
        }
    }
    private static Wire.Request SeedSealFixture(WorldServerHost host,Guid actor,uint first,Vector3 position)
    {
        var crate=first;var nails=first+1;var hammer=first+2;var fish=first+3;
        host.Database.Items[crate]=new ItemRecord{ItemId=crate,PrefabIndex=800,Amount=0,LocalPos=position,LastConfirmedPos=position};
        host.Database.Items[nails]=new ItemRecord{ItemId=nails,PrefabIndex=802,Amount=1,LocalPos=position,LastConfirmedPos=position};
        host.Database.Items[hammer]=HeldConsume(hammer,159,actor,1,1);
        for(uint i=0;i<16;i++)host.Database.Items[fish+i]=new ItemRecord{ItemId=fish+i,PrefabIndex=32,ParentItemId=crate,Placement=ItemPlacementKind.Container};
        host.Database.NextItemId=fish+16;
        return new Wire.Request(Guid.NewGuid(),host.Database.WorldEpoch,new Wire.Ref(crate,1),new Wire.Ref(nails,1),new Wire.Ref(hammer,1),Enumerable.Range(0,16).Select(i=>new Wire.Ref(fish+(uint)i,1)).ToArray());
    }
    private static void TestSealCrateRoute(string root)
    {
        var cfg=NativeConsumeConfig("seal-route");var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
        Assert(host.ModCompat.SealCrateNativeReady,"enabled for live acceptance");
        var mod=MakeModRec(Wire.ModGuid,ModRequirementPolicy.ClientOptional,Wire.Schema,0x21D1A590u,"1.7.2");mod.Flags|=Wire.Flag;
        var caps=new[]{new ModCapabilityEntry{Guid="com.raddude.betterfishing",Version="1.7.2",FeatureFlags=(ulong)ModFeatures.BetterFishing}};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();var pos=EconomyEngine.MerchantAnchor(0);
        host.Database.GetOrCreatePlayer(a.PlayerId,"A","").SupportPos=pos;host.Database.GetOrCreatePlayer(b.PlayerId,"B","").SupportPos=pos;
        var na=AuthenticateModClient(host,transport,70,a,"A",new[]{mod},out bool denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!denied,"qualified actor joins");
        var nb=AuthenticateModClient(host,transport,71,b,"B",new[]{mod},out denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(!denied,"qualified observer joins");
        SendModWireMsg(host,70,new PlayerStateMsg{NetId=na,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});
        SendModWireMsg(host,71,new PlayerStateMsg{NetId=nb,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});host.Tick(host.ClockMs+500L);
        var q=SeedSealFixture(host,a.PlayerId,23000,pos);
        var route=host.SessionsByNetIdInternal[na].Routing; q=new Wire.Request(q.Id,q.Epoch,q.Crate,q.Nails,q.Hammer,q.Fish,route.BubbleId,route.BubbleEpoch);
        void Send(uint sid,ushort op,byte[] payload,ModRoutingTarget target=ModRoutingTarget.ToWorldServer)=>SendModWireMsg(host,sid,new ModPacketReliableMsg{ModId=Wire.ModId,MessageId=op,RoutingTarget=target,Payload=payload,PeerNetId=sid==70?na:nb,BubbleEpoch=route.BubbleEpoch,Flags=ModPacketReliableMsg.FlagRequireSchemaMatch});
        transport.Sent.Clear();Send(71,Wire.ResponseId,new Wire.Reply{Id=q.Id,Output=99}.Encode(),ModRoutingTarget.ToSpecificPlayer);
        Assert(!transport.Sent.Any(s=>s.Msg is ModPacketReliableMsg m&&m.ModId==Wire.ModId),"cannot forge result");
        Send(70,Wire.RequestId,q.Encode());var reply=transport.Sent.Where(s=>s.SessionId==70).Select(s=>s.Msg).OfType<ModPacketReliableMsg>().Single(m=>m.MessageId==Wire.ResponseId);
        Assert(Wire.TryRead(reply.Payload,out Wire.Reply result)&&result.Applied,"actual server route committed");
        Assert(transport.Sent.Any(s=>s.SessionId==71&&s.Msg is SpawnObjectMsg m&&m.InstanceId==(int)result.Output&&m.PrefabIndex==9&&m.IsSnapshot&&m.IsBaselineItem),"observer sees canonical output");
        Assert(transport.Sent.Count(s=>s.SessionId==71&&s.Msg is DespawnObjectMsg m&&(m.InstanceId==(int)q.Crate.Id||q.Fish.Any(f=>f.Id==m.InstanceId)))==17,"all tombstones reach observer");
        uint leader = host.SessionsByNetIdInternal[na].Routing.IsBubbleLeader ? 70u : 71u;
        SendModWireMsg(host,leader,new ItemStateMsg{InstanceId=(int)q.Nails.Id,PrefabIndex=Wire.NailsPrefab,Revision=3,Amount=1,Health=100,Sold=true,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity,InventorySlot=-1,CargoPort=-1});
        Assert(host.Database.Items[q.Nails.Id].Amount==0,"a newer delayed ordinary pose cannot restore spent nails");
        transport.Sent.Clear();Send(70,Wire.RequestId,q.Encode());
        Assert(transport.Sent.Any(s=>s.SessionId==70&&s.Msg is ModPacketReliableMsg m&&m.MessageId==Wire.ResponseId)&&!transport.Sent.Any(s=>s.Msg is SpawnObjectMsg||s.Msg is DespawnObjectMsg),"retry is private receipt only");
        var old=IdentityCrypto.GenerateIdentity();host.Database.GetOrCreatePlayer(old.PlayerId,"Legacy","").SupportPos=pos;
        AuthenticateModClient(host,transport,72,old,"Legacy",Array.Empty<ModRegistrationRecord>(),out denied,capabilities:caps,gameVersion:"1.0.4",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1);
        Assert(denied,"promoted world does not admit a mutating legacy BetterFishing simulator");
    }
    private static void TestSealCrateCrash(string root)
    {
        var cfg=NativeConsumeConfig("seal-crash");var world=Path.Combine(root,cfg.WorldId);var actor=Guid.NewGuid();Wire.Request q=default;
        using(var host=new WorldServerHost(world,new NullTransport(),cfg))
        {
            host.Database.GetOrCreatePlayer(actor,"Sealer","");Assert(host.WriteEmbeddedCheckpoint()!=null,"checkpoint before inputs appear");
            q=SeedSealFixture(host,actor,24000,EconomyEngine.MerchantAnchor(0));
            host.Wal.AfterFrameFlushForTest=()=>throw new IOException("injected termination after seal flush");
            var wal=new SealCrateWal(host.WalTx,host.Checkpoints.FenceOptionalFeature);
            bool threw=false;try{wal.Commit(actor,q,30,_=>true);}catch(IOException){threw=true;}
            Assert(threw&&host.Database.Items[q.Nails.Id].Amount==1&&host.Database.Items[q.Crate.Id].Placement!=ItemPlacementKind.Tombstone,"flush failed before either local effect");host.SimulateCrashDispose();
        }
        using(var host=new WorldServerHost(world,new NullTransport(),cfg))
        {
            var result=new SealCrateWal(host.WalTx,host.Checkpoints.FenceOptionalFeature).Commit(actor,q,31,_=>false);
            Assert(host.ReplayedWalRecords>0&&result.Applied&&host.Database.Items[q.Crate.Id].Placement==ItemPlacementKind.Tombstone&&host.Database.Items[q.Nails.Id].Amount==0&&host.Database.Items[result.Output].PrefabIndex==9,"replay restores exact postimages and receipt when inputs were newer than checkpoint");
        }
    }
    private static void TestSealCratePack(string root)
    {
        var actor=Guid.NewGuid();Wire.Request q=default;uint output=0;
        var f=new M5OwnedPackFixture(root,pending:false,beforeStop:host=>
        {
            host.Database.GetOrCreatePlayer(actor,"Sealer","");q=SeedSealFixture(host,actor,25000,EconomyEngine.MerchantAnchor(0));
            output=new SealCrateWal(host.WalTx,host.Checkpoints.FenceOptionalFeature).Commit(actor,q,32,_=>true).Output;Assert(output!=0,"durable seal before export");
        });
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(f.Source,out var original,out _,out _),"original checkpoint loads");
        var receipt=original.Sidecars.Single(x=>SealCrateWal.IsReserved(x.Key));
        string stage=M5EmptyPackStage(f.Root,"seal-dedicated");string target=Path.Combine(Path.GetDirectoryName(stage),"seal-target");
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(f.Source,stage,target,StoppedWorldPackPreparation.TargetShell.Dedicated,f.Fingerprint,f.OwnerKey))transfer.ConfirmPreparation(transfer.Preview);
        string returned=M5EmptyPackStage(f.Root,"seal-embedded");string returnTarget=Path.Combine(Path.GetDirectoryName(returned),f.WorldId.ToString("N"));
        using(var transfer=StoppedWorldPackPreparation.CreateVerifiedStage(stage,returned,returnTarget,StoppedWorldPackPreparation.TargetShell.Embedded,f.Fingerprint,f.OwnerKey))transfer.ConfirmPreparation(transfer.Preview);
        foreach(string copy in new[]{stage,returned})
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(copy,out var db,out _,out _)&&(db.RequiredDurableFeatures&DurableWorldFeatures.SealCrateV1)!=0&&db.Sidecars.TryGetValue(receipt.Key,out var value)&&value.SequenceEqual(receipt.Value)&&db.Items[output].PrefabIndex==9&&db.Items[q.Nails.Id].Amount==0,"full pack preserves exact receipt and result in both directions");
        string json=Path.Combine(f.Root,"seal-lossy.json");Refused(()=>SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(f.Source,json,ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(f.Source,"server.config.json"),true,out _)),"lossy export refuses");Assert(!File.Exists(json),"no partial JSON published");
    }
}