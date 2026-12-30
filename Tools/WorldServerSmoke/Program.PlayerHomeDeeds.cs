using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void PlayerHomeAndVittlesVerifiedSoloSeed()
    {
        var c=CreateCarryWorld();
        var fresh=NextCarryGenesis(c.OwnerKey,c.Old);
        var owner=c.Owner.PlayerId;
        // The general T11 fixture deliberately uses a non-genesis epoch.
        fresh.WorldEpoch=1;
        fresh.Sidecars.Remove(EmbeddedWorldOrigin.SidecarKey);
        EmbeddedWorldOrigin.RecordNew(fresh,owner,IdentityCrypto.ToHex(c.OwnerKey.PublicKey));
        var titles=new[]{"tavern@32220_-5702","A / B"};
        c.Old.Items[4].PrefabIndex=156;c.Old.Items[4].Health=3;
        c.Old.LastOperationId=0;
        VittlesNativeSave.Seed(c.Old,new System.Collections.Generic.Dictionary<string,string>{{"StirFry.vittles","4=fish:1.75"}},
            new System.Collections.Generic.Dictionary<uint,int>{{4,156}});
        PlayerHomeDeeds.SeedVerifiedSolo(c.Old,owner,titles);
        c.Old.LastOperationId=77;
        var ownItem=System.Linq.Enumerable.First(fresh.Items.Values);
        VittlesNativeSave.Seed(fresh,new System.Collections.Generic.Dictionary<string,string>{{"StirFry.vittles",ownItem.ItemId+"=rice:4.5"}},
            new System.Collections.Generic.Dictionary<uint,int>{{ownItem.ItemId,ownItem.PrefabIndex}});
        PlayerHomeDeeds.SeedVerifiedSolo(fresh,owner,titles);
        Assert(PlayerHomeDeeds.ValidSoloGenesis(fresh,owner),"both independent features validate");
        Assert(!PlayerHomeDeeds.ValidSoloGenesis(fresh,Guid.NewGuid()),"another buyer not accepted");
        void MissingFeature(uint mod)
        {
            var damaged=fresh.CloneSnapshot();var s=new ModStateStore(damaged);
            foreach(var k in s.EnumerateKeys(mod))
                Assert(s.TryWriteState(mod,k.Scope,k.KeyId,k.EntityGuid,k.EntityUInt,k.SceneKey,Array.Empty<byte>(),k.Visibility,k.WritePolicy,true,true,out _),"remove one proof");
            s.SaveToSidecar(damaged);
            Assert(!PlayerHomeDeeds.ValidSoloGenesis(damaged,owner),"a marker without its real native proof is not accepted");
        }
        MissingFeature(PlayerHomeDeed.Mod);MissingFeature(GalleyScopedItem.ModId);
        string root=System.IO.Path.Combine(System.IO.Path.GetTempPath(),"vh-"+Guid.NewGuid().ToString("N").Substring(0,8));
        string stage=System.IO.Path.Combine(root,CheckpointWriter.WorldPackStagePrefix+fresh.WorldId);
        System.IO.Directory.CreateDirectory(stage);
        try
        {
            System.IO.File.WriteAllBytes(System.IO.Path.Combine(stage,CheckpointWriter.WorldPackStageMarker),StoppedWorldPackCopy.NewStageFenceBytes());
            var cfg=new ServerConfig{WorldId=fresh.WorldId,WorldDirectory=".",ImportOwnerPlayerId=owner,PauseWhenEmpty=true};
            DedicatedGameplayPolicy.Apply(cfg);
            Assert(fresh.IsDurableCommandWorld && PlayerHomeDeeds.ValidSoloGenesis(fresh,owner),"joint feature proof before actual stage");
            Assert(fresh.WorldEpoch==1&&fresh.LastOperationId==0&&!fresh.IsNewWorld,"actual genesis state: epoch="+fresh.WorldEpoch+" op="+fresh.LastOperationId+" new="+fresh.IsNewWorld);
            Assert(VanillaOwnerImport.IsFreshBoundPrivateTransfer(fresh,owner),"exact native owner profile awaiting first join");
            Assert(cfg.WorldDirectory=="."&&cfg.AdminIds.Count==0&&cfg.WhitelistIds.Count==0&&!cfg.EnableServerPlugins,"private genesis config");
            Assert(fresh.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey,out var rawOrigin)&&EmbeddedWorldOrigin.TryDecode(rawOrigin,out var origin)&&
                origin.WorldId.ToString("N")==fresh.WorldId&&origin.Epoch==fresh.WorldEpoch&&origin.OwnerPlayerId==owner,"exact native origin");
            // Storage-level fixture: a non-empty immutable template; the real native slot is tested by RuntimeSmoke.
            var manifest=CheckpointWriter.WriteFreshSoloImportGenesis(stage,fresh,cfg,new byte[]{1,2,3},out _);
            Assert(manifest.Generation==1&&CheckpointWriter.TryLoadLatestValidReadOnly(stage,out var reopened,out _,out _)&&
                reopened.RequiredDurableFeatures==fresh.RequiredDurableFeatures&&PlayerHomeDeeds.ValidSoloGenesis(reopened,owner),
                "published generation-one feature marker and independent proofs survive a reopen");
        }
        finally{System.IO.Directory.Delete(root,true);}
        HostedGuestCarryover.Apply(fresh,c.Old,1,owner);
        Assert(fresh.RequiredDurableFeatures.HasFlag(DurableWorldFeatures.PlayerHomeDeedsV1)&&
            fresh.RequiredDurableFeatures.HasFlag(DurableWorldFeatures.VittlesScopedItemsV1)&&
            PlayerHomeDeeds.MatchesSoloTitles(fresh,owner,titles),"both markers and exact house buyer survive");
        var store=new ModStateStore(fresh);
        var guest=System.Linq.Enumerable.Single(fresh.Items.Values,i=>i.PrefabIndex==156);
        Assert(store.TryGetItem(guest.ItemId,GalleyScopedItem.ModId,GalleyScopedItem.Key,out _,out _)&&
            store.TryGetItem(ownItem.ItemId,GalleyScopedItem.ModId,GalleyScopedItem.Key,out _,out _),"guest and owner recipes remain distinct after carryover");
    }

    private static void PlayerHomeVerifiedSoloSeed()
    {
        Guid buyer=Guid.NewGuid(), other=Guid.NewGuid();
        var db=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        var p=db.GetOrCreatePlayer(buyer,"Owner","",false);p.Currencies[3]=37;
        var ids=new[]{"tavern@32220_-5702","A / B"};
        PlayerHomeDeeds.SeedVerifiedSolo(db,buyer,ids);
        Assert(db.LastOperationId==0 && p.Currencies[3]==37 && PlayerHomeDeeds.ValidSoloGenesis(db,buyer) &&
            PlayerHomeDeeds.MatchesSoloTitles(db,buyer,ids) && !PlayerHomeDeeds.MatchesSoloTitles(db,other,ids) &&
            !PlayerHomeDeeds.MatchesSoloTitles(db,buyer,new[]{ids[0]}), "fresh genesis adopts all and only this owner's previously paid houses");
        bool denied=false;
        try {OwnerExportView.Create(db,buyer);}
        catch(System.IO.InvalidDataException ex){denied=ex.Message.Contains("Player Home");}
        Assert(denied, "plain .save export may not claim the host's external file");
        var next=WorldDatabase.CreateDefault(Guid.NewGuid().ToString("N"));
        next.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        PlayerHomeDeeds.SeedVerifiedSolo(next,buyer,ids);
        OwnerExportView.RequireCarryoverExportable(db,next,buyer);
        Assert(!PlayerHomeDeeds.SameSeededSoloTitles(db,next,other), "guest carryover needs both native titles on the same host");
        var qualified=OwnerExportView.CreateForUnchangedHomeFile(db,buyer,ids);
        qualified.RequireHostedExportable();
        Assert(qualified.Database!=db && db.RequiredDurableFeatures.HasFlag(DurableWorldFeatures.PlayerHomeDeedsV1) &&
            !PlayerHomeDeeds.ValidSoloGenesis(db,other), "a detached projection cannot downgrade the continuing world or change buyer");
    }

    private static void PlayerHomeRejectsUnpaidOwnership()
    {
        var db = new WorldDatabase();
        var compat = new ServerModCompatCoordinator(db, new ServerConfig());
        var buyer = new ModCompatSenderContext { IsPlaying = true, NetId = 2, PlayerId = Guid.NewGuid(), SessionId = 10,
            BubbleId = 1, IsBubbleLeader = true, ModFeatures = ModFeatures.PlayerHome };
        Assert(!compat.HandleModMessage(new PlayerHomeStateMsg { OwnedIds = new[] { "tavern@10_20" } },
            buyer, new CapturingTransport(), new[]{ buyer }), "A post-purchase client list is not a paid, owned deed.");
        Assert(!db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarPlayerHome), "Legacy claims are read-only.");
    }
}
