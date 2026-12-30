using System;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestLegacyRadPortableBoundary(string root)
    {
        var world=new M5OwnedPackFixture(root,pending:false);
        var cfg=ServerConfig.ReadRequiredPrimaryConfig(Path.Combine(world.Source,"server.config.json"),true,out _);
        string regular=Path.Combine(world.Root,"before-rkw1.json"),blocked=Path.Combine(world.Root,"after-rkw1.json");
        SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world.Source,regular,cfg);
        var bytes=File.ReadAllBytes(regular);
        var control=PortableTransferReader.Parse(bytes);
        Assert(control.RequiredFeatures==DedicatedWorldProfile.RequiredFeatures,"unmarked world exports and reopens with its original signed schema");
        using(var host=M5OrdinaryStartup(world.Source).Open(new NullTransport()))
        {
            host.Checkpoints.FenceOptionalFeature(host.Database,RadKnifeWoodCut.Features);
            host.SimulateCrashDispose(); // marker newer than checkpoint, no cut to replay
        }
        bool refused=false;
        try { SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(world.Source,blocked,cfg); }
        catch(InvalidDataException e) { refused=e.Message==RadKnifeWoodCut.PortableRefusal; }
        Assert(refused && !File.Exists(blocked) && File.ReadAllBytes(regular).SequenceEqual(bytes),"physical high bit blocks before partial JSON serialization and never modifies a previous export");
    }

    private static void TestCombinedLegacyItemGenesis(string root,bool soup=false)
    {
        var key=IdentityCrypto.GenerateIdentity();
        var db=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.WorldEpoch=1; db.IsNewWorld=false;
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        db.Players.Clear();
        var owner=new PlayerRecord{PlayerId=key.PlayerId};
        VanillaOwnerImport.Capture(db,owner,Array.Empty<MissionEntry>(),privateWallet:true);
        EmbeddedWorldOrigin.RecordNew(db,key.PlayerId,IdentityCrypto.ToHex(key.PublicKey));
        var native=new Dictionary<string,string>{{"StirFry.vittles","19008=rice:4.5"}};
        var scoped=new Dictionary<uint,int>{{19008,156}};
        if(soup)
        {
            db.Items[19008]=new ItemRecord{ItemId=19008,ItemRevision=1,PrefabIndex=156,IsSold=true,Health=3,
                Placement=ItemPlacementKind.WorldShore};
            VittlesNativeSave.Seed(db,native,scoped); // actual private conversion order: VIT then Home then rods
        }
        var seeds=new[]{"tavern@32220_-5702", "camp@2_1"};
        PlayerHomeDeeds.SeedVerifiedSolo(db,key.PlayerId,seeds);
        db.Items[19009]=new ItemRecord{ItemId=19009,ItemRevision=1,PrefabIndex=95,IsSold=true,Health=1,
            Placement=ItemPlacementKind.WorldShore,ExtraValues=new float[]{2,0,0,0,0}};
        db.Items[19010]=new ItemRecord{ItemId=19010,ItemRevision=1,PrefabIndex=95,IsSold=true,Health=1,
            Placement=ItemPlacementKind.WorldShore,ExtraValues=new float[5]};
        db.NextItemId=19011;
        SwapLureWal.SeedNativeHostedSlots(db,true,new[]{19010u});
        var features=DedicatedWorldProfile.RequiredFeatures|PlayerHomeDeeds.Features|DurableWorldFeatures.SwapLureV1;
        if(soup) features|=DurableWorldFeatures.VittlesScopedItemsV1;
        Assert(db.RequiredDurableFeatures==features && PlayerHomeDeeds.ValidSoloGenesis(db,key.PlayerId) &&
            !PlayerHomeDeeds.ValidSoloGenesis(db,Guid.NewGuid()),"exact owner and combined optional requirements");
        void RejectHidden(DurableWorldFeatures removed)
        {
            var hidden=db.CloneSnapshot();
            hidden.Sidecars[DurableWorldLayout.FeatureSidecar]=DurableWorldLayout.Encode(features&~removed);
            Assert(!PlayerHomeDeeds.ValidSoloGenesis(hidden,key.PlayerId),"unmarked rows must not pass the remaining valid domains: "+removed);
        }
        RejectHidden(PlayerHomeDeeds.Features);
        RejectHidden(DurableWorldFeatures.SwapLureV1);
        if(soup) RejectHidden(DurableWorldFeatures.VittlesScopedItemsV1);
        var corrupt=db.CloneSnapshot();
        string tagged=corrupt.Sidecars.Keys.Single(k=>SwapLureWal.IsReserved(k)&&
            SwapLureWire.TryRead(corrupt.Sidecars[k],out SwapLureWire.Projection p)&&p.Rod==19009);
        corrupt.Sidecars[tagged]=new byte[]{0};
        Assert(!PlayerHomeDeeds.ValidSoloGenesis(corrupt,key.PlayerId),"other valid optional state cannot make a damaged slot acceptable");

        string stage=Path.Combine(root,CheckpointWriter.WorldPackStagePrefix+db.WorldId);
        Directory.CreateDirectory(stage);
        File.WriteAllBytes(Path.Combine(stage,CheckpointWriter.WorldPackStageMarker),StoppedWorldPackCopy.NewStageFenceBytes());
        var cfg=new ServerConfig{WorldId=db.WorldId,WorldDirectory=".",ImportOwnerPlayerId=key.PlayerId};
        var written=CheckpointWriter.WriteFreshSoloImportGenesis(stage,db,cfg,new byte[]{1,2,3},out _);
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(stage,out var read,out var receipts,out var current) &&
            current.Generation==written.Generation && receipts.Count==0 && read.RequiredDurableFeatures==features &&
            PlayerHomeDeeds.ValidSoloGenesis(read,key.PlayerId) && PlayerHomeDeeds.MatchesSoloTitles(read,key.PlayerId,seeds) &&
            SwapLureWire.TryRead(read.Sidecars[tagged],out SwapLureWire.Projection slot) &&
            slot.Rod==19009 && slot.LurePrefab==804 && slot.Amount==12 && slot.Health==0&&
            SwapLureWal.HasLiveDormantStockSlots(read),
            "stopped physical checkpoint reopened with same two deeds, native lure and no invented receipts");
        DedicatedWorldProfile.RequirePlayableCheckpoint(read,current);
        if(soup)
        {
            var exported=new Dictionary<string,string>();
            var ids=VittlesNativeSave.Project(read,exported,scoped);
            // StirFry has no native water/heat component overlay; its item-scoped text still must survive.
            Assert(ids.Count==0 && exported.TryGetValue("StirFry.vittles",out var restored) &&
                restored==native["StirFry.vittles"],"same tagged dish and exact native amount survive the joint stopped checkpoint");
        }
    }
}
