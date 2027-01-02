using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Program
{
    private static void TestAdminSelectedPlayerGiftsEmbedded(string root)
    {
        using var f=new M4EmbeddedGuestHarness(root,"player-gifts-embedded",maximum:3){OfferAdminWorkbench=true};
        var owner=f.PublishFirstOwner(out _);
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(WorldClientSession s,AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            s.AdminWorkbenchBudgetCount=0;
            var req=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,
                OperationId=op,PreviewId=preview,ActionId=action,Payload=payload??Array.Empty<byte>()};
            f.Send(s,AdminWorkbenchWire.PackRequest(req));
            foreach(var msg in f.Sent<WorldAdminEnvelopeMsg>(s.SessionId))
                if(AdminWorkbenchWire.TryReadReply(msg,out var reply)&&reply.RequestId==req.RequestId)return reply;
            throw new Exception("No Embedded gift reply");
        }
        var grant=Request(owner,AdminWorkbenchPhase.Discover);run=grant.RunId;
        Assert(grant.Role==AdminWorkbenchRole.Owner&&grant.Actions.Contains(AdminPlayerGiftWire.Item)&&
            grant.Actions.Contains(AdminPlayerGiftWire.Wallet),"ordinary Embedded owner receives same gift capabilities");
        var db=f.Host.Database;
        var shore=EconomyEngine.MerchantAnchor(0);
        void Pose(WorldClientSession s)
        {
            var profile=db.Players[s.PlayerId];profile.HasCompletedInitialSpawn=true;
            var pose=new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,
                Rot=Quaternion.identity,PoseEpoch=s.PlayerPoseEpoch,PoseSequence=s.LastPlayerPoseSequence+1,
                Tick=s.MirrorPoseTick==long.MinValue?1:s.MirrorPoseTick+1};
            Assert(f.Host.UpdatePlayerPoseFromStateExternal(s,pose)==WorldServerHost.PoseResult.Accepted,"ordinary accepted Embedded pose");
        }
        Pose(owner);f.Host.StepClustering(f.Host.ClockMs+500,true);Pose(owner);
        uint Give(WorldClientSession recipient)
        {
            string action=AdminPlayerGiftWire.Item;Guid op=AdminWorkbenchWire.NewOperationId(run);
            var prep=Request(owner,AdminWorkbenchPhase.Prepare,action,op,payload:AdminPlayerGiftWire.EncodeItem(recipient.PlayerId,HammerKey,1,AdminSpawnOwner.Personal));
            Assert(prep.Code==AdminWorkbenchCode.Prepared,"ordinary Embedded item preview "+prep.Message);
            var result=Request(owner,AdminWorkbenchPhase.Apply,action,op,prep.PreviewId);
            Assert(result.Code==AdminWorkbenchCode.Applied&&AdminSpawnWire.TryReadIds(result.Payload,out _),"ordinary Embedded gift committed "+result.Message);
            AdminSpawnWire.TryReadIds(result.Payload,out var ids);return ids.Single();
        }
        uint first=Give(owner);
        Assert(db.Items[first].OwnerPlayerId==owner.PlayerId,"solo Embedded owner can give themselves item without guests");
        var guest=f.Hello(2,f.B);f.Apply(guest,f.ReachFence(guest));
        Assert(guest.Stage==PeerJoinStage.Playing&&Request(guest,AdminWorkbenchPhase.Discover).Role!=AdminWorkbenchRole.Owner,
            "ordinary guest connects normally without acquiring owner permissions");
        Pose(guest);f.Host.StepClustering(f.Host.ClockMs+600,true);Pose(guest);
        uint gift=Give(guest);
        Assert(gift!=first&&db.Items[gift].OwnerPlayerId==guest.PlayerId&&db.Items[first].OwnerPlayerId==owner.PlayerId,
            "same operation path gives exact selected guest, not host");
        var opMoney=AdminWorkbenchWire.NewOperationId(run);
        var profileMoney=db.Players[guest.PlayerId];
        int before=f.Host.Economy.ResolveActiveWallet(profileMoney,out _)[1];
        var previewMoney=Request(owner,AdminWorkbenchPhase.Prepare,AdminPlayerGiftWire.Wallet,opMoney,
            payload:AdminPlayerGiftWire.EncodeWallet(guest.PlayerId,1,9));
        Assert(previewMoney.Code==AdminWorkbenchCode.Prepared&&
            Request(owner,AdminWorkbenchPhase.Apply,AdminPlayerGiftWire.Wallet,opMoney,previewMoney.PreviewId).Code==AdminWorkbenchCode.Applied&&
            f.Host.Economy.ResolveActiveWallet(profileMoney,out _)[1]==before+9,"owner can change selected guest active wallet");
    }

    private static void TestAdminSelectedPlayerGifts(string root)
    {
        var owner=IdentityCrypto.GenerateIdentity();
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),Port=0,DurableCommandWorld=true,UseRealStarterWorld=false};
        var otherOperator=IdentityCrypto.GenerateIdentity();
        cfg.RequiredModGuids.Add("fixture.lamp");
        cfg.AdminIds.Add(owner.PlayerId.ToString("N"));
        cfg.AdminIds.Add(otherOperator.PlayerId.ToString("N"));
        var wire=new ModApiSmokeTransport();
        string dir=Path.Combine(root,cfg.WorldId);
        using var original=new WorldServerHost(dir,wire,cfg);
        var host=original;
        var target=IdentityCrypto.GenerateIdentity();
        uint Join(uint sid,ClientIdentity who,string label) => AuthenticateModClient(host,wire,sid,who,label,
            Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,
            configureSignedHello:(h,o)=>{ h.AdminWorkbenchV1=o.AdminWorkbenchV1; IncludeLamp(h); });
        uint net=Join(91,owner,"Operator"),mate=Join(92,target,"Recipient");
        uint second=Join(93,otherOperator,"Other operator");
        Assert(net>1&&mate>1,"real signed playing parties");
        Guid run=Guid.Empty;
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="",Guid op=default,Guid preview=default,byte[] payload=null)
        {
            wire.Sent.Clear();host.Sessions.ById[sid].AdminWorkbenchBudgetCount=0;
            var req=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,RunId=phase==AdminWorkbenchPhase.Discover?Guid.Empty:run,
                OperationId=op,PreviewId=preview,ActionId=action,Payload=payload??Array.Empty<byte>()};
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(req));
            foreach(var msg in wire.Sent.Where(x=>x.SessionId==sid).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>())
                if(AdminWorkbenchWire.TryReadReply(msg,out var r)&&r.RequestId==req.RequestId)return r;
            throw new Exception("No signed gift reply");
        }
        var grant=Request(91,AdminWorkbenchPhase.Discover);run=grant.RunId;
        Assert(grant.Actions.Contains("players.wallet")&&grant.Actions.Contains("players.wallet.read")&&
            grant.Actions.Contains("players.gift.catalog")&&grant.Actions.Contains("players.gift.item"),"operator discovers selected-recipient gifts");
        var guest=Request(92,AdminWorkbenchPhase.Discover);
        Assert(!guest.Actions.Contains("players.gift.item")&&!guest.Actions.Contains("players.wallet"),"guest cannot give gifts");
        string wallet=AdminPlayerGiftWire.Wallet, walletRead=AdminPlayerGiftWire.WalletRead;
        string item=AdminPlayerGiftWire.Item, catalog=AdminPlayerGiftWire.Catalog;
        Guid Op()=>AdminWorkbenchWire.NewOperationId(run);
        var recipient=host.Database.Players[target.PlayerId];var admin=host.Database.Players[owner.PlayerId];
        recipient.Currencies[1]=100;admin.Currencies[1]=222;
        recipient.HasCompletedInitialSpawn=true;admin.HasCompletedInitialSpawn=true;
        var peer=host.Sessions.ByNetId[mate];
        var shore=EconomyEngine.MerchantAnchor(0);
        void Pose(WorldClientSession player,Vector3 pos)
        {
            SendModWireMsg(host,player.SessionId,new PlayerStateMsg{NetId=player.NetId,Frame=CoordFrame.World,
                BoatIndex=ushort.MaxValue,Pos=pos,Rot=Quaternion.identity,PoseEpoch=player.PlayerPoseEpoch,
                PoseSequence=player.LastPlayerPoseSequence+1,Tick=player.MirrorPoseTick==long.MinValue?1:player.MirrorPoseTick+1});
        }
        Pose(peer,shore);host.StepClustering(host.ClockMs+500,true);Pose(peer,shore);
        byte[] MoneyPayload(int delta)=>AdminPlayerGiftWire.EncodeWallet(target.PlayerId,1,delta);
        byte[] ItemPayload(string key,AdminSpawnOwner mode=AdminSpawnOwner.Personal,int n=1)=>AdminPlayerGiftWire.EncodeItem(target.PlayerId,key,n,mode);
        AdminWorkbenchReply Prepare(string action,Guid op,byte[] payload)=>Request(91,AdminWorkbenchPhase.Prepare,action,op,payload:payload);
        AdminWorkbenchReply Apply(string action,Guid op,AdminWorkbenchReply prep)=>Request(91,AdminWorkbenchPhase.Apply,action,op,prep.PreviewId);
        AdminWorkbenchReply Status(string action,Guid op,uint sid=91)=>Request(sid,AdminWorkbenchPhase.Status,action,op);
        AdminPlayerWalletView WalletView()
        {
            var r=Request(91,AdminWorkbenchPhase.Query,walletRead,payload:AdminPlayerGiftWire.EncodeWalletRead(target.PlayerId));
            Assert(r.Code==AdminWorkbenchCode.Ok&&AdminPlayerGiftWire.TryReadWalletReply(r.Payload,out _),"real target wallet");
            AdminPlayerGiftWire.TryReadWalletReply(r.Payload,out var v);return v;
        }
        Assert(Request(92,AdminWorkbenchPhase.Query,walletRead,payload:AdminPlayerGiftWire.EncodeWalletRead(owner.PlayerId)).Code==AdminWorkbenchCode.Denied&&
            Request(92,AdminWorkbenchPhase.Prepare,item,Op(),payload:ItemPayload(HammerKey)).Code==AdminWorkbenchCode.Denied,"guest cannot view others' wallet or give a physical item");
        Assert(WalletView().PlayerId==target.PlayerId&&WalletView().Balances[1]==100,"recipient differs from operator");
        Assert(host.WriteEmbeddedCheckpoint()!=null,"checkpoint before durable gifts");
        var walletOp=Op();var first=Prepare(wallet,walletOp,MoneyPayload(15));
        Assert(first.Code==AdminWorkbenchCode.Prepared&&AdminRosterWire.ReadPreview(first.Payload).Impact.Contains("100 -> 115")&&recipient.Currencies[1]==100,
            "preview exact beneficiary and money without mutation");
        Assert(Apply(wallet,walletOp,first).Code==AdminWorkbenchCode.Applied&&recipient.Currencies[1]==115&&admin.Currencies[1]==222,
            "selected real player, not the operator, gets money");
        Assert(wire.Sent.Any(s=>s.SessionId==92&&s.Msg is CrewRosterStateMsg roster&&roster.LocalPlayerId==target.PlayerId&&roster.PersonalCurrencies[1]==115)&&
            !wire.Sent.Any(s=>s.SessionId==91&&s.Msg is CrewRosterStateMsg),
            "ordinary Crew UI receives updated recipient personal-wallet roster without broadcasting other personal balances");
        Assert(Apply(wallet,walletOp,first).Code==AdminWorkbenchCode.Applied&&Status(wallet,walletOp).Code==AdminWorkbenchCode.Applied&&
            recipient.Currencies[1]==115,"duplicate apply and lost receipt never grant twice");
        Assert(Status(wallet,walletOp,93).Code!=AdminWorkbenchCode.Applied,"same wire operation ID from another authenticated operator cannot recover beneficiary receipt");
        var staleOp=Op();var stale=Prepare(wallet,staleOp,MoneyPayload(7));
        var panel=PanelCall(host,"preview","wallet",target.PlayerId,Money(1,3));
        Assert(Applied(PanelCall(host,"apply","wallet",target.PlayerId,Money(1,3),NewOp(),(string)panel["fingerprint"])),
            "existing panel still changes the same canonical wallet");
        Assert(Apply(wallet,staleOp,stale).Code==AdminWorkbenchCode.Conflict&&WalletView().Balances[1]==118,"stale game preview cannot overwrite panel balance");
        var tooMuch=Prepare(wallet,Op(),MoneyPayload(-1000));
        Assert(tooMuch.Code==AdminWorkbenchCode.Conflict&&AdminRosterWire.ReadPreview(tooMuch.Payload).Blocked.Contains("insufficient"),
            "insufficient funds refuses preview");

        var catalogReq=AdminPlayerGiftWire.EncodeCatalog(target.PlayerId,"hammer",0,true);
        var listing=Request(91,AdminWorkbenchPhase.Query,catalog,payload:catalogReq);
        Assert(listing.Code==AdminWorkbenchCode.Ok&&AdminPlayerGiftWire.TryReadCatalogReply(listing.Payload,out var page)&&page.PlayerId==target.PlayerId&&
            page.Rows.Any(r=>r.Key==HammerKey&&r.CanGive&&r.MaxCount>=1),"recipient catalog uses qualified server entries");
        for(int i=0;i<catalogReq.Length;i++)Assert(!AdminPlayerGiftWire.TryReadCatalog(catalogReq.Take(i).ToArray(),out _,out _,out _,out _),"truncated catalog request "+i);
        for(int i=0;i<listing.Payload.Length;i++)Assert(!AdminPlayerGiftWire.TryReadCatalogReply(listing.Payload.Take(i).ToArray(),out _),"truncated catalog reply "+i);
        byte[] walletInput=MoneyPayload(15);
        for(int i=0;i<walletInput.Length;i++)Assert(!AdminPlayerGiftWire.TryReadWallet(walletInput.Take(i).ToArray(),out _,out _,out _),"truncated wallet "+i);
        byte[] walletBytes=AdminPlayerGiftWire.EncodeWalletReply(WalletView());
        for(int i=0;i<walletBytes.Length;i++)Assert(!AdminPlayerGiftWire.TryReadWalletReply(walletBytes.Take(i).ToArray(),out _),"truncated wallet reply "+i);
        // Both every truncation and a trailing byte must fail closed rather than
        // being treated as an empty player, count, or default owner.
        var valid=ItemPayload(HammerKey);
        for(int i=0;i<valid.Length;i++)Assert(!AdminPlayerGiftWire.TryReadItem(valid.Take(i).ToArray(),out _,out _,out _,out _),"truncated item "+i);
        Assert(!AdminPlayerGiftWire.TryReadItem(valid.Concat(new byte[]{0}).ToArray(),out _,out _,out _,out _),"trailing item input");
        var bad=valid.ToArray();bad[bad.Length-1]=255;
        Assert(!AdminPlayerGiftWire.TryReadItem(bad,out _,out _,out _,out _)&&Prepare(item,Op(),bad).Code==AdminWorkbenchCode.Invalid,
            "bad ownership is never replaced with public");

        int baseline=host.Database.Items.Count;
        var itemOp=Op();var itemPreview=Prepare(item,itemOp,ItemPayload(HammerKey));
        Assert(itemPreview.Code==AdminWorkbenchCode.Prepared&&host.Database.Items.Count==baseline&&
            AdminRosterWire.ReadPreview(itemPreview.Payload).Impact.Contains(recipient.PlayerId.ToString("N")),
            "real shared item preview: "+itemPreview.Message);
        // Natural walking is allowed without changing recipient/support incarnation.
        Pose(peer,shore+Vector3.right*3);
        var gift=Apply(item,itemOp,itemPreview);
        Assert(gift.Code==AdminWorkbenchCode.Applied&&AdminSpawnWire.TryReadIds(gift.Payload,out _),"gift commits exact IDs: "+gift.Message);
        AdminSpawnWire.TryReadIds(gift.Payload,out var ids);
        var granted=host.Database.Items[ids[0]];
        Assert(host.Database.Items.Count==baseline+1&&granted.OwnerPlayerId==target.PlayerId&&granted.AccessMode==ItemAccessMode.Personal&&
            granted.Placement==ItemPlacementKind.WorldShore&&(granted.LocalPos-shore).magnitude<6f,"gift belongs to recipient on current land, not in operator belt");
        Assert(Apply(item,itemOp,itemPreview).Code==AdminWorkbenchCode.Applied&&Status(item,itemOp).Code==AdminWorkbenchCode.Applied&&
            host.Database.Items.Count==baseline+1,"duplicate item receipt returns same IDs");
        Assert(Status(item,itemOp,93).Code!=AdminWorkbenchCode.Applied,"different operator cannot recover game gift receipt");
        var wrongItemOp=Op();var wrongItem=Prepare(item,wrongItemOp,ItemPayload(HammerKey));
        Assert(wrongItem.Code==AdminWorkbenchCode.Prepared,"pre-move gift preview");
        peer.AdvancePlayerPoseEpoch();Pose(peer,shore);
        Assert(Apply(item,wrongItemOp,wrongItem).Code==AdminWorkbenchCode.Conflict&&host.Database.Items.Count==baseline+1,
            "same player, new relocation epoch invalidates prior physical placement");

        // Crew ownership and wallet refer to the current exact crew rather than
        // the administrator. The preexisting panel receipt reducer is shared.
        var crew=host.Database.Crews[recipient.CrewId];crew.IsExplicitTeam=true;crew.UseSharedTreasury=true;crew.Name="Gift crew";crew.Treasury[1]=40;
        var share=WalletView();
        Assert(share.Shared&&share.CrewId==crew.CrewId&&share.Balances[1]==40&&share.CrewName=="Gift crew","current active treasury explicitly named");
        var sharedOp=Op();var shared=Prepare(wallet,sharedOp,MoneyPayload(4));
        Assert(shared.Code==AdminWorkbenchCode.Prepared&&AdminRosterWire.ReadPreview(shared.Payload).Impact.Contains("Gift crew"),"shared treasury preview");
        crew.UseSharedTreasury=false;
        Assert(Apply(wallet,sharedOp,shared).Code==AdminWorkbenchCode.Conflict&&crew.Treasury[1]==40&&recipient.Currencies[1]==118,
            "shared-to-personal change cannot redirect confirmed money");
        var crewOp=Op();var crewPreview=Prepare(item,crewOp,ItemPayload(HammerKey,AdminSpawnOwner.Crew));
        Assert(crewPreview.Code==AdminWorkbenchCode.Prepared,"crew-owned gift preview");
        var oldCrew=recipient.CrewId;recipient.CrewId=Guid.Empty;
        Assert(Apply(item,crewOp,crewPreview).Code==AdminWorkbenchCode.Conflict&&host.Database.Items.Count==baseline+1,
            "missing or changed crew cannot receive crew gift");
        recipient.CrewId=oldCrew;

        uint Given(string key,AdminSpawnOwner ownership)
        {
            var op=Op();var prep=Prepare(item,op,ItemPayload(key,ownership));
            Assert(prep.Code==AdminWorkbenchCode.Prepared,"qualified give preview: "+prep.Message);
            var apply=Apply(item,op,prep);
            Assert(apply.Code==AdminWorkbenchCode.Applied&&AdminSpawnWire.TryReadIds(apply.Payload,out _),"qualified give apply: "+apply.Message);
            AdminSpawnWire.TryReadIds(apply.Payload,out var batch);return batch.Single();
        }
        uint crewId=Given(HammerKey,AdminSpawnOwner.Crew),publicId=Given(HammerKey,AdminSpawnOwner.Public);
        Assert(host.Database.Items[crewId].OwnerCrewId==recipient.CrewId&&host.Database.Items[crewId].AccessMode==ItemAccessMode.Crew&&
            host.Database.Items[publicId].OwnerPlayerId==Guid.Empty&&host.Database.Items[publicId].OwnerCrewId==Guid.Empty&&
            host.Database.Items[publicId].AccessMode==ItemAccessMode.Public,"selected recipient crew and public ownership are distinct");
        void Report(uint sid,float health)
        { foreach(byte[] part in ItemTemplateWire.Encode(new[]{ModItem(25000,health,7f)}))SendItemPart(host,sid,part); }
        foreach(uint sid in new uint[]{91,92,93})Report(sid,0.5f);
        var modQuery=Request(91,AdminWorkbenchPhase.Query,catalog,payload:AdminPlayerGiftWire.EncodeCatalog(target.PlayerId,"25000",0,true));
        Assert(modQuery.Code==AdminWorkbenchCode.Ok&&AdminPlayerGiftWire.TryReadCatalogReply(modQuery.Payload,out var modPage)&&
            modPage.Rows.Any(r=>r.Key=="mod:item-25000"&&r.CanGive),"same catalog includes agreed mod item");
        var modOp=Op();var modPre=Prepare(item,modOp,ItemPayload("mod:item-25000"));
        Assert(modPre.Code==AdminWorkbenchCode.Prepared,"agreed mod item preview");
        Report(93,1f);
        Assert(Apply(item,modOp,modPre).Code==AdminWorkbenchCode.Conflict&&host.Database.Items.Count==baseline+3,
            "a changed template on another online peer invalidates the gift without allocation");
        Report(93,0.5f);
        uint modId=Given("mod:item-25000",AdminSpawnOwner.Personal);
        Assert(host.Database.Items[modId].PrefabIndex==25000&&host.Database.Items[modId].Health==0.5f&&
            host.Database.Items[modId].Amount==7f,"mod item uses agreed default state rather than arbitrary client input");

        host.OnPeerDisconnected(92,"fixture");
        Assert(!WalletView().Online&&Prepare(item,Op(),ItemPayload(HammerKey)).Code==AdminWorkbenchCode.Conflict,
            "physical item needs an online qualified actor");
        var offlineOp=Op();var offline=Prepare(wallet,offlineOp,MoneyPayload(2));
        Assert(offline.Code==AdminWorkbenchCode.Prepared&&Apply(wallet,offlineOp,offline).Code==AdminWorkbenchCode.Applied&&
            recipient.Currencies[1]==120,"offline recipient may receive money");
        Assert(Status(item,itemOp).Code==AdminWorkbenchCode.Applied,"gift receipt can be read after recipient disconnect");

        // Crash before a new checkpoint. The pre-existing wallet and spawn
        // reducers must preserve the state and resolve the same durable receipts.
        Guid oldRun=run;host.SimulateCrashDispose();
        using var restarted=new WorldServerHost(dir,wire,cfg);host=restarted;
        net=Join(91,owner,"Operator");
        second=Join(93,otherOperator,"Other operator");
        var again=Request(91,AdminWorkbenchPhase.Discover);run=again.RunId;
        Assert(run!=oldRun&&host.Database.Players[target.PlayerId].Currencies[1]==120&&host.Database.Items.ContainsKey(ids[0])&&
            host.Database.Items[ids[0]].OwnerPlayerId==target.PlayerId&&
            new uint[]{crewId,publicId,modId}.All(host.Database.Items.ContainsKey)&&host.Database.Items.Count==baseline+4,
            "crash replay preserves selected-player money and all exact native/mod item gifts");
        run=oldRun;
        Assert(Status(wallet,walletOp).Code==AdminWorkbenchCode.Applied&&Status(wallet,offlineOp).Code==AdminWorkbenchCode.Applied,
            "operator resolves old-run wallet receipts");
        var recovered=Status(item,itemOp);
        Assert(recovered.Code==AdminWorkbenchCode.Applied&&AdminSpawnWire.TryReadIds(recovered.Payload,out var restoredIds)&&restoredIds.SequenceEqual(ids),
            "old-run item receipt resolves exact same IDs");
        Assert(Status(wallet,walletOp,93).Code!=AdminWorkbenchCode.Applied&&Status(item,itemOp,93).Code!=AdminWorkbenchCode.Applied,
            "after restart the durable receipt remains scoped to the original operator, not every admin");

    }
}
