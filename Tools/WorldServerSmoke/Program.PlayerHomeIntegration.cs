using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static byte[] PlayerHomeLegacyBlob(params string[] ids)
    {
        using var s = new MemoryStream(); using var w = new BinaryWriter(s, Encoding.UTF8);
        w.Write(0x534D4331u); w.Write(true); w.Write(ids.Length);
        foreach (var id in ids) w.Write(id);
        return s.ToArray();
    }

    private static Wire.Request DeedRequest(string id, Guid buyer, int price, bool adopt = false) => new Wire.Request {
        Id = Guid.NewGuid(), ChargeRegion = price > 0 ? 3 : -1, ChargeAmount = price,
        States = new[] { new Wire.State { Write = new ModStateWriteOp {
            Scope = ModStateScope.Scene, EntitySceneKey = PlayerHomeDeed.Scene(id), KeyId = PlayerHomeDeed.Key,
            OpFlags = ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent,
            WritePolicy = ModWritePolicy.TransactionalCasOnly, Value = PlayerHomeDeed.Encode(id, buyer, price, adopt) } } } };

    private static void PlayerHomeHandshakeCapability(string root)
    {
        const string world="player-home-legacy-capability-pin";
        const uint previouslyCollidingBit=NativeContentAdmission.CatalogAware;
        var old=MakeModRec(PlayerHomeDeed.Adapter,ModRequirementPolicy.ClientOptional, schema:PlayerHomeDeed.Schema);
        old.Flags=ModScopeWire.ScopeAwareRegistration|Wire.RegistrationFlag|previouslyCollidingBit;
        var caps=new[]{V5Cap(PlayerHomeDeed.Vendor,"1.0.0",(ulong)ModFeatures.PlayerHome)};
        var pin=V5LegacyPins(old);
        var cfg=new ServerConfig {WorldId=world,WorldName=world,Port=0,UseRealStarterWorld=false,ShareMods=false,DurableCommandWorld=true,DurableNativeConsumptionV1=false};
        var t=new ModApiSmokeTransport();
        using(var host=V5Host(root,t,null,cfg))
        {
            host.Database.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps]=pin;
            host.DrainAndSave();
        }
        t=new ModApiSmokeTransport();
        using(var host=V5Host(root,t,null,cfg))
        {
            Assert(host.ModCompat.GetPinnedModApisSnapshot().Single().Flags==old.Flags,
                "A historical registration pin is preserved physically, without inventing a native catalog.");
            var legacy=IdentityCrypto.GenerateIdentity();
            Assert(AuthenticateModClient(host,t,10,legacy,"Old deed adapter",new[]{old},out bool denied,caps,gameVersion:"1.0.7",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals)==0 &&
                denied&&t.Disconnects.Any(d=>d.Detail.Contains("stores Player Home deeds")),"The colliding legacy bit alone proves no deed authority.");
            var modern=old.Clone();modern.Flags=(modern.Flags&~previouslyCollidingBit)|PlayerHomeDeed.Flag;
            Assert((modern.Flags&NativeContentAdmission.OwnedFlags)==0,"A modern deed offer claims no native catalog.");
            var buyer=IdentityCrypto.GenerateIdentity();
            Assert(AuthenticateModClient(host,t,11,buyer,"New deed adapter",new[]{modern},out bool failed,caps,gameVersion:"1.0.7",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals)!=0 && !failed,"Current adapter joins with the old pin.");
            var grant=V5Ack(t,11).EffectiveModApis.Single(x=>x.ModId==PlayerHomeDeed.Mod);
            Assert((grant.NegotiatedFlags&PlayerHomeDeed.Flag)!=0&&(grant.NegotiatedFlags&Wire.NegotiatedFlag)!=0&&
                (grant.NegotiatedFlags&previouslyCollidingBit)==0,"Deeds negotiated with their disjoint bit, not a catalog.");
            Assert(host.Database.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps].SequenceEqual(pin),
                "No migration or rewrite of the existing SMC3 pin is needed.");
        }
    }

    private static void PlayerHomeLegacyProof()
    {
        var db = new WorldDatabase(); Guid a = Guid.NewGuid(); const string id = "room";
        var adopt = DeedRequest(id, a, 0, true); var buy = DeedRequest(id, a, 75);
        Assert(PlayerHomeDeeds.Check(db, a, 1, adopt) != null && PlayerHomeDeeds.Check(db, a, 1, buy) == null,
            "No spontaneous adoption on empty property.");
        var key = ServerModCompatCoordinator.SidecarPlayerHome;
        byte[] intact = PlayerHomeLegacyBlob(id, "shop"); db.Sidecars[key] = intact;
        Assert(PlayerHomeDeeds.Check(db, a, 1, buy) != null && PlayerHomeDeeds.Check(db, a, 1, adopt) == null &&
            PlayerHomeDeeds.Check(db, Guid.NewGuid(), 1, adopt) != null, "Old deeds require a distinct adoption by the actor.");
        foreach (var bytes in new[] {intact.Take(intact.Length-1).ToArray(), intact.Concat(new byte[]{1}).ToArray(),
            PlayerHomeLegacyBlob(id,id), new byte[]{1,2,3}})
        {
            db.Sidecars[key] = bytes;
            Assert(!PlayerHomeDeeds.ReadLegacy(db, out var rows) && rows.Count == 0 &&
                PlayerHomeDeeds.Check(db, a, 1, adopt) != null && PlayerHomeDeeds.Check(db, a, 1, buy) != null &&
                ReferenceEquals(db.Sidecars[key], bytes), "No partial import, purchase or modification of corrupt evidence.");
        }
    }

    private static void PlayerHomeCrewAccess()
    {
        Guid owner = Guid.NewGuid(), oldMate = Guid.NewGuid(), newMate = Guid.NewGuid();
        CrewRosterStateMsg R(Guid viewer, bool withOwner) => new CrewRosterStateMsg {LocalPlayerId=viewer,CrewId=Guid.NewGuid(),
            Members=withOwner ? new[]{ new CrewMemberDto {PlayerId=owner, Online=false} } : Array.Empty<CrewMemberDto>()};
        Assert(PlayerHomeDeed.CanUse(owner, owner, null) && PlayerHomeDeed.CanUse(owner,oldMate,R(oldMate,true)) &&
            !PlayerHomeDeed.CanUse(owner,newMate,R(newMate,false)), "Access belongs to the buyer and their current crew.");
        Assert(!PlayerHomeDeed.CanUse(owner,oldMate,R(oldMate,false)) && PlayerHomeDeed.CanUse(owner,newMate,R(newMate,true)) &&
            !PlayerHomeDeed.CanUse(owner,oldMate,R(newMate,true)), "Old crew loses access and no stale different-player roster grants it.");
    }

    private static void PlayerHomeServerRoundTrip(string root, bool nativeConsumption = true)
    {
        const string home="tavern@32220_-5702", legacy="player cabin / Δ", other="east room";
        const uint item=7012;
        var cfg = new ServerConfig {WorldId=nativeConsumption ? "player-home-deeds" : "player-home-deeds-state-only",WorldName="Deeds",Port=0,UseRealStarterWorld=false,ShareMods=false,
            DurableCommandWorld=true,DurableNativeConsumptionV1=nativeConsumption,CrewMode=ServerConfig.CrewModeSoloTeams,CheckpointIntervalSeconds=600};
        var a=IdentityCrypto.GenerateIdentity(); var b=IdentityCrypto.GenerateIdentity();
        var reg=MakeModRec(PlayerHomeDeed.Adapter,ModRequirementPolicy.ClientOptional); reg.SchemaVersion=1;
        reg.Flags|=Wire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration | PlayerHomeDeed.Flag;
        var t=new ModApiSmokeTransport(); var host=V5Host(root,t,null,cfg);
        var original=PlayerHomeLegacyBlob(legacy);
        string world=Path.Combine(root,cfg.WorldId), marker=Path.Combine(world,CheckpointWriter.DurableCommandArchiveMarker);
        var oldDll=Environment.GetEnvironmentVariable("SAILWIND_PLAYERHOME_BASELINE_DLL");
        void CheckPriorReader(bool shouldOpen)
        {
            if (string.IsNullOrEmpty(oldDll)) return; // Real baseline is optional; the ordinary marker tests below always run.
            // The live host owns its exclusive world.lock. Give the previous binary a stopped
            // byte-for-byte checkpoint/WAL copy; verify it never modifies any file in that copy.
            var stopped=Path.Combine(root,"deeds-reader-"+Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stopped);
            foreach(var file in Directory.EnumerateFiles(world,"*",SearchOption.AllDirectories))
            {
                var rel=Path.GetRelativePath(world,file);
                if(rel=="world.lock") continue;
                var dst=Path.Combine(stopped,rel); Directory.CreateDirectory(Path.GetDirectoryName(dst)); File.Copy(file,dst);
            }
            File.WriteAllBytes(Path.Combine(stopped,"world.lock"),Array.Empty<byte>());
            var before=M4FileSnapshot(stopped);
            var context=new OldServerContext(Path.GetFullPath(oldDll));
            try
            {
                var old=context.LoadFromAssemblyPath(Path.GetFullPath(oldDll));
                var read=old.GetType("SailwindCoop.WorldServer.CheckpointWriter",true).GetMethod("TryLoadLatestValidReadOnly");
                object[] args={stopped,null,null,null};
                Assert((bool)read.Invoke(null,args)==shouldOpen && (args[1]!=null)==shouldOpen,
                    "Unmodified previous server reader must "+(shouldOpen?"open the prior":"refuse the deed")+" layout.");
            }
            finally { context.Unload(); }
            Assert(M4SameFiles(stopped,before), "The old read never modifies a world file.");
        }
        var pos=new Vector3(32220,4,-5702);
        uint Join(uint sid,ClientIdentity who, Vector3 at)
        {
            var player=host.Economy.EnsurePlayerCreated(who.PlayerId,"Sailor"+sid,"",1000L);
            player.SupportKind=SupportAnchorKind.Shore; player.SupportPos=at;
            var net=AuthenticateModClient(host,t,sid,who,"Sailor"+sid,new[]{reg},out var denied,
                new[]{V5Cap(PlayerHomeDeed.Vendor, "1.0.0",(ulong)ModFeatures.PlayerHome)},gameVersion:"1.0.7",
                coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals);
            Assert(net!=0 && !denied,"Player Home login: "+string.Join(";",t.Disconnects.Select(x=>x.Detail)));
            var flags=V5Ack(t,sid).EffectiveModApis.Single(x=>x.ModId==PlayerHomeDeed.Mod).NegotiatedFlags;
            Assert((flags&PlayerHomeDeed.Flag)!=0 && (flags&Wire.NegotiatedFlag)!=0, "Server elected the deed writer and durable operations.");
            SendModWireMsg(host,sid,new PlayerStateMsg{NetId=net,Frame=CoordFrame.World,Pos=at,Rot=Quaternion.identity});
            return net;
        }
        Wire.Reply Send(uint sid,uint net,Wire.Request q)
        {
            q.Attempt=Guid.NewGuid();
            if (!q.StatusOnly) q.BubbleEpoch=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(net)).BubbleEpoch;
            int start=t.Sent.Count;
            SendModWireMsg(host,sid,new ModPacketReliableMsg {PeerNetId=net,RoutingTarget=ModRoutingTarget.ToWorldServer,
                ModId=PlayerHomeDeed.Mod,MessageId=Wire.RequestId,BubbleEpoch=q.BubbleEpoch,Payload=Wire.Encode(q)});
            var packet=t.Sent.Skip(start).Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<ModPacketReliableMsg>()
                .LastOrDefault(x=>x.ModId==PlayerHomeDeed.Mod&&x.MessageId==Wire.ResponseId);
            if(packet==null || !Wire.TryRead(packet.Payload,out Wire.Reply result)) throw new Exception("No deed receipt.");
            return result;
        }
        void CheckLegacyBuyer(uint sid)
        {
            var legacyClient=IdentityCrypto.GenerateIdentity();
            AuthenticateModClient(host,t,sid,legacyClient,"Old deed reader",Array.Empty<ModRegistrationRecord>(),out bool oldDenied,
                new[]{V5Cap(PlayerHomeDeed.Vendor,"1.0.0",(ulong)ModFeatures.PlayerHome)},gameVersion:"1.0.7",
                coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals);
            Assert(oldDenied && !host.Sessions.ById.Values.Any(p=>p.Stage==PeerJoinStage.Playing && p.PlayerId==legacyClient.PlayerId)
                && t.Disconnects.Any(d=>d.Detail.Contains("stores Player Home deeds")),
                "Even on a fresh world an older local-only buyer must be stopped before it can charge.");
        }
        void HasTitle(string id,Guid owner)
        {
            Assert(host.ModApi.TryGetScene(PlayerHomeDeed.Scene(id),PlayerHomeDeed.Mod,PlayerHomeDeed.Key,out byte[] value,out var rev) &&
                rev>0 && PlayerHomeDeed.Read(value,out var key,out Guid buyer,out _,out _) && key==id && buyer==owner,"Persistent buyer of "+id);
        }
        try
        {
            host.Database.Sidecars[ServerModCompatCoordinator.SidecarPlayerHome]=original;
            host.ModCompat.BindDatabase(host.Database,cfg);
            CheckLegacyBuyer(9);
            Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.PlayerHomeDeedsV1)==0,
                "Preflight alone neither mutates wallets nor promotes a layout.");
            uint x=Join(10,a,pos), y=Join(11,b,pos+new Vector3(20000,0,0));
            for(int i=0;i<16;++i)host.StepClustering(500000L+i*250L,true);
            Assert(host.Clusterer.CurrentBubbles.Count>=2,"Two independent spatial groups.");
            var pa=host.Database.Players[a.PlayerId];var pb=host.Database.Players[b.PlayerId];pa.Currencies[3]=pb.Currencies[3]=200;
            host.Database.Items[item]=new ItemRecord{ItemId=item,PrefabIndex=89,Placement=ItemPlacementKind.PlayerHand,
                HolderPlayerId=a.PlayerId, LastConfirmedPos=pos,Amount=3,Health=.625f};
            // Drive the pickup/drop protocol used on deck or ashore. Player Home stores neither a second id
            // nor a private serialized inventory when the crew leaves this building.
            uint revision=host.Database.Items[item].ItemRevision;
            ScopedSend(host,10,new ItemRequestMsg{Action=ItemAction.Drop,RequestId=81,InstanceId=(int)item,PrefabIndex=89,
                Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity,Sold=true});
            ScopedSend(host,10,new ItemStateMsg{InstanceId=(int)item,PrefabIndex=89,Frame=CoordFrame.World,Pos=pos,
                Rot=Quaternion.identity,Sold=true,Amount=3,Health=.625f,Revision=revision+1,Requester=x,RequestId=81,HolderNetId=0});
            Assert(host.Database.Items[item].Placement==ItemPlacementKind.WorldShore &&
                host.Database.Items[item].HolderPlayerId==Guid.Empty,"The owner's real item was dropped on the house floor.");
            host.WriteEmbeddedCheckpoint();
            var qa=DeedRequest(home,a.PlayerId,150);var qb=DeedRequest(home,b.PlayerId,150);
            var uncharged=DeedRequest(other,b.PlayerId,75);
            SendModWireMsg(host,11,new ModStateWriteMsg{ClientRequestGuid=uncharged.Id,ModId=PlayerHomeDeed.Mod,
                WriteMode=ModStateWriteMode.DurableWalTransaction,Ops=new[]{uncharged.States[0].Write},
                BubbleEpoch=host.Clusterer.CurrentBubbles.Values.Single(v=>v.MemberNetIds.Contains(y)).BubbleEpoch});
            Assert(!host.ModApi.TryGetScene(PlayerHomeDeed.Scene(other),PlayerHomeDeed.Mod,1,out _,out _),
                "A standalone mod-state write cannot install a deed outside its wallet transaction.");
            Assert(Send(10,x,DeedRequest(other,a.PlayerId,2000)).Status==OperationReceiptStatus.Rejected &&
                (DurableWorldLayout.Decode(File.ReadAllBytes(marker)) & DurableWorldFeatures.PlayerHomeDeedsV1) == 0,
                "A declined request without effects must not fence an old Player Home world.");
            CheckPriorReader(true);
            int before=t.Sent.Count;
            var answer=Send(10,x,qa);
            Assert(answer.Status==OperationReceiptStatus.Applied,"Buy Tavern button terms applied: "+answer.Error);
            Assert(t.Sent.Skip(before).Where(p=>p.SessionId==11).Select(p=>p.Msg).OfType<ModStateDeltaMsg>()
                .Any(m=>m.Entries.Any(e=>e.EntitySceneKey==PlayerHomeDeed.Scene(home))),"Distant group received the deed, not its stored items.");
            Assert((DurableWorldLayout.Decode(File.ReadAllBytes(marker)) & PlayerHomeDeeds.Features)==PlayerHomeDeeds.Features,
                "A successful deed requires a physical downgrade fence, even before checkpoint.");
            CheckPriorReader(false);
            var loser=Send(11,y,qb); Assert(loser.Status==OperationReceiptStatus.Conflict || loser.Status==OperationReceiptStatus.Rejected,"Only one competing deed.");
            Send(10,x,qa); HasTitle(home,a.PlayerId);
            Assert(pa.Currencies[3]==50 && pb.Currencies[3]==200,"Exactly one wallet charge across duplicate and racing requests.");
            Assert(Send(10,x,DeedRequest(other,a.PlayerId,200)).Status==OperationReceiptStatus.Rejected &&
                !host.ModApi.TryGetScene(PlayerHomeDeed.Scene(other),PlayerHomeDeed.Mod,1,out _,out _),"Insufficient funds create no title.");
            Assert(Send(11,y,DeedRequest(legacy,b.PlayerId,75)).Status==OperationReceiptStatus.Rejected,"Legacy cannot be sold again.");
            Assert(Send(11,y,DeedRequest(legacy,b.PlayerId,0,true)).Status==OperationReceiptStatus.Applied && pb.Currencies[3]==200,
                "Explicit legacy adoption with no charge.");
            Assert(host.Database.Sidecars[ServerModCompatCoordinator.SidecarPlayerHome].SequenceEqual(original),"Legacy input unchanged.");
            HasTitle(legacy,b.PlayerId);
            // The previous checkpoint contains no purchase. Recovery must validate the WAL's
            // deed-specific fence; a plain generic-operation marker no longer suffices.
            host.SimulateCrashDispose();
            var stamp=File.ReadAllBytes(marker);
            File.WriteAllBytes(marker,DurableWorldLayout.Encode(DurableWorldLayout.Decode(stamp) & ~DurableWorldFeatures.PlayerHomeDeedsV1));
            try { AssertLayoutRefused(()=>{using var bad=V5Host(root,new ModApiSmokeTransport(),null,cfg);}); }
            finally { File.WriteAllBytes(marker,stamp); }
            t=new ModApiSmokeTransport(); host=V5Host(root,t,null,cfg);
            Assert(host.ReplayedWalRecords>0,"A real unapplied deed frame was replayed.");
            host.WriteEmbeddedCheckpoint(); host.Dispose(); CheckPriorReader(false);
            t=new ModApiSmokeTransport(); host=V5Host(root,t,null,cfg);
            x=Join(20,a,pos); HasTitle(home,a.PlayerId); HasTitle(legacy,b.PlayerId);
            Assert(Send(20,x,new Wire.Request{Id=qa.Id,StatusOnly=true}).Status==OperationReceiptStatus.Applied &&
                host.Database.Players[a.PlayerId].Currencies[3]==50,"Cold reconnect: authoritative title and receipt, no second debit.");
            Assert(t.Sent.Where(p=>p.SessionId==20).Select(p=>p.Msg).OfType<ModStateBaselineMsg>()
                .SelectMany(m=>m.Entries).Any(e=>e.ModId==PlayerHomeDeed.Mod&&e.EntitySceneKey==PlayerHomeDeed.Scene(home)&&
                    PlayerHomeDeed.Read(e.Value,out _,out var buyer,out _,out _)&&buyer==a.PlayerId),
                "Cold reconnect delivered the purchased title on the joining client's actual state baseline.");
            CheckLegacyBuyer(22);
            var unmodded=IdentityCrypto.GenerateIdentity();
            var plainNet=AuthenticateModClient(host,t,23,unmodded,"No house mod",Array.Empty<ModRegistrationRecord>(),out var plainDenied,
                Array.Empty<ModCapabilityEntry>(),gameVersion:"1.0.7",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals);
            Assert(!plainDenied && plainNet!=0,"A player without the mod is not required to install it.");
            var storage=host.Database.Items[item];
            Assert(storage.Placement==ItemPlacementKind.WorldShore&&storage.LastConfirmedPos==pos&&storage.Amount==3&&
                storage.Health==.625f&&host.Database.Items.Values.Count(it=>it.ItemId==item)==1,
                "House storage remains one canonical item with original id, pose and values after restart.");
        }
        finally { host.Dispose(); }
    }
}
