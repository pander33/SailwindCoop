using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static void ExerciseWorldOperation(string root)
    {
        Guid run=Guid.NewGuid(), rejectedId=Guid.NewGuid();
        var cfg = new ServerConfig {WorldId="v5-world-operation",WorldName="Transactions",Port=0,UseRealStarterWorld=false,
            ShareMods=false,DurableCommandWorld=true,DurableNativeConsumptionV1=true,RequireModWorldRecipes=true,
            CrewMode=ServerConfig.CrewModeSoloTeams,CheckpointIntervalSeconds=600};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();
        var registration=MakeModRec(V5Guid,ModRequirementPolicy.ClientOptional);
        registration.Flags |= Wire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration;
        uint mod=registration.ModId;
        var secondRegistration=MakeModRec("org.sailwind.tests.receipts.other",ModRequirementPolicy.ClientOptional);
        secondRegistration.Flags |= Wire.RegistrationFlag; uint otherMod=secondRegistration.ModId;
        var t=new ModApiSmokeTransport();
        var host=V5Host(root,t,null,cfg);
        ushort boat=host.Database.Vessels.Values.First().BoatIndex;
        uint first=0,second=0; var routes=new System.Collections.Generic.Dictionary<uint,uint>();
        // Fixture author provides an exact price, prefab, placement and state recipe. It is not
        // handed the proposed price/value, so it cannot accidentally approve arbitrary client terms.
        Wire.Request Expected(ModWorldRecipeContext c)
        {
            var id=c.RequestId;
            Wire.State priceState() => new Wire.State{Write=new ModStateWriteOp{Scope=ModStateScope.Global,KeyId=21,
                WritePolicy=ModWritePolicy.TransactionalCasOnly,OpFlags=ModStateOpFlags.Persistent|ModStateOpFlags.CheckExpectedRevision,Value=new byte[]{8}}};
            if(c.ToConsume.Length==0 && c.ToUpdate.Length==1 && c.ToUpdate[0]?.ItemId==782)
                return new Wire.Request { Id=id, Updated=new[]{new Wire.Item { Id=782, Health=.75f }} };
            if(c.ToConsume.Length==1 && c.ToConsume[0]?.PrefabIndex==89 && c.ToUpdate.Length==1 && c.ToUpdate[0]?.PrefabIndex==93)
                return new Wire.Request{Id=id,ChargeRegion=0,ChargeAmount=500,
                    Consumed=new[]{new Wire.Item{Id=c.ToConsume[0].ItemId}},Updated=new[]{new Wire.Item{Id=c.ToUpdate[0].ItemId,Amount=3,Health=60}},
                    Created=new[]{new Wire.Spawn{PrefabIndex=82,Pos=Vector3.zero,Rot=Quaternion.identity,Amount=1},
                        new Wire.Spawn{PrefabIndex=80,BoatIndex=boat,Rot=Quaternion.identity,Amount=2}},
                    States=new[]{priceState(),new Wire.State{CreatedIndex=1,Write=new ModStateWriteOp{Scope=ModStateScope.Item,KeyId=22,
                        WritePolicy=ModWritePolicy.ScopeAuthorityOnly,Value=new byte[]{7}}}}};
            if(c.ToConsume.Length==1 && c.ToUpdate.Length==0 && c.ToConsume[0]?.PrefabIndex==89)
                return new Wire.Request{Id=id,ChargeRegion=0,ChargeAmount=1,Consumed=new[]{new Wire.Item{Id=c.ToConsume[0].ItemId}}};
            if(c.ToConsume.Length!=0 || c.ToUpdate.Length!=0) return null;
            if(c.Player.PlayerId==a.PlayerId) return new Wire.Request{Id=id,ChargeRegion=0,ChargeAmount=2000};
            if(c.Player.PlayerId==b.PlayerId && c.SelectedBoats.Length==1 && c.SelectedBoats[0]?.Index==boat)
                return new Wire.Request{Id=id,Created=new[]{new Wire.Spawn{PrefabIndex=80,BoatIndex=boat,Rot=Quaternion.identity,Amount=1}}};
            if(c.Player.PlayerId==b.PlayerId) return new Wire.Request{Id=id,ChargeRegion=0,ChargeAmount=100,States=new[]{priceState()}};
            return null;
        }
        Wire.Request OtherRule(ModWorldRecipeContext c) => new Wire.Request{Id=c.RequestId, States=new[]{new Wire.State{Write=new ModStateWriteOp{
            Scope=ModStateScope.Global,KeyId=57,WritePolicy=ModWritePolicy.TransactionalCasOnly,OpFlags=ModStateOpFlags.Persistent|ModStateOpFlags.CheckExpectedRevision,Value=new byte[]{4}}}}};
        uint Join(uint sid,ClientIdentity who,bool expectGrant=true)
        {
            var net=AuthenticateModClient(host,t,sid,who,"Sailor"+sid,new[]{registration,secondRegistration},out var rejected,null,
                gameVersion:"1.0.5",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.Meals);
            Assert(net!=0 && !rejected,"V5 client admitted: "+string.Join(";",t.Disconnects.Select(x=>x.Detail)));
            Assert(((V5Ack(t,sid).EffectiveModApis.Single(x=>x.ModId==mod).NegotiatedFlags&Wire.NegotiatedFlag)!=0)==expectGrant,"V5 feature negotiated.");
            routes[sid]=net; return net;
        }
        Wire.Reply Send(uint sid,Wire.Request q,uint? domain=null)
        {
            int before=t.Sent.Count; q.Attempt=Guid.NewGuid();
            SendModWireMsg(host,sid,new ModPacketReliableMsg {RoutingTarget=ModRoutingTarget.ToWorldServer,
                PeerNetId=routes[sid],BubbleEpoch=q.BubbleEpoch,ModId=domain??mod,MessageId=Wire.RequestId,Payload=Wire.Encode(q)});
            var packet=t.Sent.Skip(before).Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<ModPacketReliableMsg>().LastOrDefault(p=>p.MessageId==Wire.ResponseId && p.ModId==(domain??mod));
            Assert(packet!=null && packet.PeerNetId==1,"Expected a WorldServer reply.");
            if(!Wire.TryRead(packet.Payload,out Wire.Reply response) || response.Attempt!=q.Attempt)throw new Exception("Invalid v5 reply.");return response;
        }
        try
        {
            Join(9,IdentityCrypto.GenerateIdentity(),false);
            host.OnPeerDisconnected(9,"end no-provider scenario");
            using var provider=host.Economy.RegisterModWorldRecipe(mod,registration.SchemaVersion,Expected);
            using var provider2=host.Economy.RegisterModWorldRecipe(otherMod,secondRegistration.SchemaVersion,OtherRule);
            uint netA=Join(10,a),netB=Join(11,b);
            var pA=host.Database.Players[a.PlayerId]; pA.Currencies[0]=1000;
            var pB=host.Database.Players[b.PlayerId]; pB.Currencies[0]=1000;
            pA.SupportKind=pB.SupportKind=SupportAnchorKind.Shore;
            pA.SupportPos=pB.SupportPos=Vector3.zero;
            host.StepClustering(500000L,forceRun:true);
            uint epoch=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(netA)).BubbleEpoch;
            const uint remove=780,update=781;
            host.Database.Items[remove]=new ItemRecord {ItemId=remove,PrefabIndex=89,SlotKey=1,Placement=ItemPlacementKind.PlayerBelt,HolderPlayerId=a.PlayerId};
            pA.BeltItemIds[1]=remove;
            host.Database.Items[update]=new ItemRecord {ItemId=update,PrefabIndex=93,Placement=ItemPlacementKind.PlayerBelt,SlotKey=2,HolderPlayerId=b.PlayerId};
            pB.BeltItemIds[2]=update;
            pA.BeltItemIds[3]=782;
            pA.BeltItemIds[4]=783;
            host.Database.Items[782]=new ItemRecord {ItemId=782,PrefabIndex=93,Placement=ItemPlacementKind.PlayerBelt,
                SlotKey=3,HolderPlayerId=a.PlayerId};
            host.Database.Items[783]=new ItemRecord {ItemId=783,PrefabIndex=93,Placement=ItemPlacementKind.PlayerBelt,
                SlotKey=4,HolderPlayerId=a.PlayerId,LastConfirmedPos=new Vector3(9,8,7)};
            host.Receipts.Add(new OperationReceiptRecord {PlayerId=a.PlayerId,ClientRequestGuid=run,OperationId=host.Database.LastOperationId,
                OpKind=(ushort)WalOpKind.ShopBuy, Status=(byte)OperationReceiptStatus.Applied,UtcMs=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),ResultPayload=new byte[]{6}});
            host.WriteEmbeddedCheckpoint(); // persist native preimages; the next restart must recover only the compound WAL frame.
            Assert((host.Database.RequiredDurableFeatures & DurableWorldFeatures.ModWorldOperationsV1)==0,"No marker before first operation.");
            pB.BeltItemIds[2]=0;
            host.Database.Items[update].HolderPlayerId=a.PlayerId;
            host.Database.Items[update].Placement=ItemPlacementKind.PlayerHand;
            host.Database.Items[update].SlotKey=0;
            host.Database.Items[update].ItemRevision=8; // arrived from the current leader after the checkpoint
            host.Database.Items[update].LocalPos=new Vector3(2,3,4);
            host.Database.Items[update].LastConfirmedPos=new Vector3(20,30,40); // normal offline hand release returns to this exact support pose.
            var q=new Wire.Request {Id=run,BubbleEpoch=epoch,Consumed=new[]{new Wire.Item {Id=remove,Revision=1}},
                Updated=new[]{new Wire.Item {Id=update,Revision=8,Amount=3,Health=60}},ChargeRegion=0,ChargeAmount=500,
                Created=new[]{new Wire.Spawn{PrefabIndex=82,Pos=Vector3.zero,Rot=Quaternion.identity,Amount=1},
                    new Wire.Spawn{PrefabIndex=80,BoatIndex=boat,Rot=Quaternion.identity,Amount=2}},
                States=new[]{new Wire.State { Write=new ModStateWriteOp {Scope=ModStateScope.Global,KeyId=21,WritePolicy=ModWritePolicy.TransactionalCasOnly,
                    OpFlags=ModStateOpFlags.Persistent|ModStateOpFlags.CheckExpectedRevision,Value=new byte[]{8}}},new Wire.State{CreatedIndex=1,
                    Write=new ModStateWriteOp {Scope=ModStateScope.Item,KeyId=22,WritePolicy=ModWritePolicy.ScopeAuthorityOnly,Value=new byte[]{7}}}}
            };
            var cheap=new Wire.Request{Id=rejectedId,BubbleEpoch=epoch,ChargeRegion=0,ChargeAmount=2000};
            var beforeRule=host.Database.LastOperationId;
            var wrongTerms=new Wire.Request{Id=Guid.NewGuid(),BubbleEpoch=epoch,ChargeRegion=0,ChargeAmount=3};
            var notApproved=Send(10,wrongTerms);
            Assert(notApproved.Durable && notApproved.Status==OperationReceiptStatus.Rejected &&
                notApproved.Intent.SequenceEqual(Wire.IntentHash(wrongTerms)) && beforeRule+1==host.Database.LastOperationId &&
                pA.Currencies[0]==1000,"An admitted request with unauthorized terms records only the refusal.");
            var tooExpensive=Send(10,cheap); Assert(tooExpensive.Durable && tooExpensive.Intent.SequenceEqual(Wire.IntentHash(cheap)) && tooExpensive.Status==OperationReceiptStatus.Rejected && pA.Currencies[0]==1000,
                "Insufficient funds change nothing: "+tooExpensive.Error);
            pA.Currencies[0]=3000;
            Assert(Send(10,cheap).Status==OperationReceiptStatus.Rejected && pA.Currencies[0]==3000,
                "A previously rejected purchase cannot execute later after funds arrive.");
            pA.Currencies[0]=1000;
            q.Id=Guid.NewGuid();q.Updated[0].Revision=999; Assert(Send(10,q).Status==OperationReceiptStatus.Conflict && host.Database.Items[remove].Placement==ItemPlacementKind.PlayerBelt &&
                pA.Currencies[0]==1000,"Stale source cannot partially charge or consume."); q.Updated[0].Revision=8; q.Id=run;
            var applied=Send(10,q);Assert(applied.Status==OperationReceiptStatus.Applied,"Compound request applied: "+applied.Error);
            Assert(applied.Created.Length==2 && (host.Database.RequiredDurableFeatures&DurableWorldFeatures.ModWorldOperationsV1)!=0,"World elected durable mod operations.");
            first=applied.Created[0];second=applied.Created[1];
            Assert(host.Database.Items[first].PrefabIndex==82 && host.Database.Items[second].PrefabIndex==80 &&
                host.Database.Items[second].Placement==ItemPlacementKind.VesselDeck && host.Database.Items[update].Amount==3 &&
                host.Database.Items[update].Health==60 && host.Database.Items[update].Placement==ItemPlacementKind.PlayerHand &&
                pA.Currencies[0]==500 && pA.BeltItemIds[1]==0 && host.Database.Items[remove].Placement==ItemPlacementKind.Tombstone,"Item, custody, wallet and belt changed once.");
            Assert(host.ModApi.TryGetGlobal(mod,21,out var global,out _) && global.Single()==8 &&
                host.ModApi.TryGetItem(second,mod,22,out var state,out _) && state.Single()==7,"New-ID and global mod state changed together.");
            var messages=t.Sent.Where(x=>x.SessionId==11).Select(x=>x.Msg).ToArray();
            Assert(messages.OfType<DespawnObjectMsg>().Any(x=>x.InstanceId==(int)remove) &&
                messages.OfType<BubbleControlEnvelopeMsg>().Any(x=>x.SubType==NativeConsumptionWire.PublicItem &&
                    NativeConsumptionWire.TryItem(x.Payload,out var u) && u.Item==update && u.Amount==3) &&
                messages.OfType<SpawnObjectMsg>().Any(x=>x.InstanceId==(int)second && x.Frame==CoordFrame.Boat && x.BoatIndex==boat) &&
                messages.OfType<ModStateDeltaMsg>().Any(x=>x.Entries.Any(e=>e.KeyId==21)),
                "Second client saw the removal, non-positional hand update, boat-framed spawn and state change.");
            // Same-bubble leader cannot consume another player's held/belt item.
            const uint sameBubblePeerHeld = 789;
            host.Database.Items[sameBubblePeerHeld] = new ItemRecord { ItemId=sameBubblePeerHeld, PrefabIndex=89, Placement=ItemPlacementKind.PlayerHand, HolderPlayerId=b.PlayerId };
            var sameBubbleSteal = Send(10, new Wire.Request { Id=Guid.NewGuid(), BubbleEpoch=epoch, Consumed=new[]{new Wire.Item{Id=sameBubblePeerHeld,Revision=1}}, ChargeRegion=0, ChargeAmount=1 });
            Assert(sameBubbleSteal.Status==OperationReceiptStatus.Rejected && host.Database.Items[sameBubblePeerHeld].Placement==ItemPlacementKind.PlayerHand && pA.Currencies[0]==500,
                "Bubble leader cannot consume another player's held item in the same bubble.");
            q.Updated[0].Revision=2;q.BubbleEpoch++;Assert(Send(10,q).Created.SequenceEqual(applied.Created) && pA.Currencies[0]==500,"Retry returns old IDs, no new debit.");
            q.ChargeAmount++; var reused=Send(10,q); Assert(reused.Status==OperationReceiptStatus.Conflict && !reused.Durable,"Different terms, same ID: no receipt for the distinct intent.");
            var compete=new Wire.Request{Id=Guid.NewGuid(),BubbleEpoch=epoch,ChargeRegion=0,ChargeAmount=100,States=new[]{q.States[0]}};
            Assert(Send(11,compete).Status==OperationReceiptStatus.Conflict && pB.Currencies[0]==1000,"Losing a state CAS does not spend the second player's money.");
            var sameId=new Wire.Request{Id=run,BubbleEpoch=epoch,States=new[]{new Wire.State{Write=new ModStateWriteOp{Scope=ModStateScope.Global,
                KeyId=57,WritePolicy=ModWritePolicy.TransactionalCasOnly,OpFlags=ModStateOpFlags.Persistent|ModStateOpFlags.CheckExpectedRevision,Value=new byte[]{4}}}}};
            var independent=Send(10,sameId,otherMod);
            Assert(independent.Durable && independent.Status==OperationReceiptStatus.Applied && independent.Created.Length==0 &&
                host.Receipts.TryGet(a.PlayerId,run,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),out var original) && original.ResultPayload.SequenceEqual(new byte[]{6}),
                "Identical IDs across two mods and the legacy economy keep three distinct results.");
            // The checkpoint still reports an old occupant. Its release and the tool's
            // subsequent slot change have no separate WAL record.
            host.Database.RestoreHandPlacement(host.Database.Items[783]);
            pA.BeltItemIds[3]=0;
            pA.BeltItemIds[4]=782;
            host.Database.Items[782].SlotKey=4;
            var moved = Send(10,new Wire.Request {Id=Guid.NewGuid(),BubbleEpoch=epoch,
                Updated=new[]{new Wire.Item {Id=782,Revision=1,Health=.75f}}});
            Assert(moved.Status==OperationReceiptStatus.Applied,"Update after a slot move: "+moved.Error);
            var other=new Vector3(12000f,0f,12000f);
            SendModWireMsg(host,11,new PlayerStateMsg{NetId=netB,Frame=CoordFrame.World,Pos=other,Rot=Quaternion.identity});
            pB.SupportPos=other;
            for(int i=1;i<=80;i++)host.StepClustering(500000L+i*250L,forceRun:true);
            var own=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(netA));
            var away=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(netB));
            Assert(own.BubbleId!=away.BubbleId,"Two independent gameplay bubbles.");
            const uint cart=797;
            var stored=new ItemRecord{ItemId=cart,PrefabIndex=89,SceneKey=VanillaSaveImporter.EncodeItemMetadataKey(0,100),
                LocalPos=new Vector3(3,0,2),LastConfirmedPos=new Vector3(3,0,2),DaysInStorage=7,CargoStorageLastCountedDay=15,CargoStorageStayRevision=3};
            host.Database.Items[cart]=stored;
            host.OnPacketReceived(10,ModScopeWire.WriteExecutorReady(mod,true));
            host.StepClustering(521000L,forceRun:true);
            Assert(WorldServerHost.CargoCarrierIndex(stored)==0 && host.ModAuthorityFor(new ModStateKey{Scope=ModStateScope.Item,ModId=mod,EntityUInt=cart})==netA,
                "This is the nearby player's ordinary cart, independent of the fee/managed-carrier service.");
            var cartReq=new Wire.Request{Id=Guid.NewGuid(),BubbleEpoch=own.BubbleEpoch,Consumed=new[]{new Wire.Item{Id=cart,Revision=1}},ChargeRegion=0,ChargeAmount=1};
            var cartReply=Send(10,cartReq);
            Assert(cartReply.Status==OperationReceiptStatus.Rejected && cartReply.Error.Contains("reserved") && pA.Currencies[0]==500 &&
                stored.Placement==ItemPlacementKind.WorldShore && stored.DaysInStorage==7 && stored.CargoStorageLastCountedDay==15 &&
                stored.CargoStorageStayRevision==3,"Neither using nor retiring cart cargo may disturb its authoritative storage calendar.");
            const uint foreign=798;
            host.Database.Items[foreign]=new ItemRecord{ItemId=foreign,PrefabIndex=89,Placement=ItemPlacementKind.PlayerHand,HolderPlayerId=b.PlayerId};
            var foreignReq=new Wire.Request{Id=Guid.NewGuid(),BubbleEpoch=own.BubbleEpoch,Consumed=new[]{new Wire.Item{Id=foreign,Revision=1}},ChargeRegion=0,ChargeAmount=1};
            Assert(Send(10,foreignReq).Status==OperationReceiptStatus.Rejected && host.Database.Items[foreign].Placement==ItemPlacementKind.PlayerHand &&
                pA.Currencies[0]==500,"No debit or item change for another group's property.");
            // Remote player cannot create an item on a vessel outside their bubble.
            var remoteBoatSpawn = new Wire.Request { Id=Guid.NewGuid(), BubbleEpoch=away.BubbleEpoch,
                Created=new[]{new Wire.Spawn{PrefabIndex=80,BoatIndex=boat,Rot=Quaternion.identity,Amount=1}} };
            var remoteBoatReply = Send(11, remoteBoatSpawn);
            Assert(remoteBoatReply.Status==OperationReceiptStatus.Rejected && remoteBoatReply.Error.Contains("vessel"),
                "Cannot create an item on a vessel outside the actor's bubble: " + remoteBoatReply.Error);
            // Null config to BuildWorldStatuses must not throw NRE.
            var nullCfgStatuses = host.ModCompat.BuildWorldStatuses(new[]{new ModCapabilityEntry{Guid=V5Guid,Version="1.0"}}, null, null, null);
            Assert(nullCfgStatuses != null, "BuildWorldStatuses handles null ServerConfig cleanly.");
        }
        finally {host.SimulateCrashDispose();}
        string dir=Path.Combine(root,cfg.WorldId), mark=Path.Combine(dir,CheckpointWriter.DurableCommandArchiveMarker);
        var realMarker=File.ReadAllBytes(mark);
        try
        {
            File.WriteAllBytes(mark,DurableWorldLayout.Encode(DurableWorldLayout.Decode(realMarker)&~DurableWorldFeatures.ModWorldOperationsV1));
            bool refused=false;try {WalJournal.ScanReadOnlyForTransfer(dir,0);}catch(InvalidDataException){refused=true;}
            Assert(refused,"Refuse offline replay with a journal but no physical downgrade fence.");
        }
        finally {File.WriteAllBytes(mark,realMarker);}
        t=new ModApiSmokeTransport();host=V5Host(root,t,null,cfg);
        try
        {
            var restored = host.Database.Players[a.PlayerId].BeltItemIds;
            Assert(restored[3]==0 && restored[4]==782 && host.Database.Items[782].SlotKey==4 &&
                host.Database.Items[782].Health==.75f && host.Database.Items[783].Placement==ItemPlacementKind.WorldShore &&
                host.Database.Items[783].LocalPos==new Vector3(9,8,7) && host.Database.Items[783].HolderPlayerId==Guid.Empty,
                "A recovered move leaves exactly one item in the slot and the former occupant on its support.");
            Assert(host.Database.Players[b.PlayerId].BeltItemIds[2]==0 &&
                !host.Database.Players.Values.Any(p=>p.BeltItemIds.Contains(781u) || p.BeltItemIds.Contains(780u)),
                "After a handoff and crash neither the released tool nor the consumed item remains on any belt.");
            Assert(host.ReplayedWalRecords>0 && host.Database.Players[a.PlayerId].Currencies[0]==500 &&
                host.Database.Items[781].Health==60 && host.Database.Items[781].Placement==ItemPlacementKind.WorldShore && host.Database.Items[781].LocalPos==new Vector3(20,30,40) && host.ModApi.TryGetItem(second,mod,22,out var value,out _) && value.Single()==7,
                "Crash replay: WAL="+host.ReplayedWalRecords+", balance="+host.Database.Players[a.PlayerId].Currencies[0]+", health="+host.Database.Items[781].Health+", pose="+host.Database.Items[781].LocalPos.x+","+host.Database.Items[781].LocalPos.y+","+host.Database.Items[781].LocalPos.z+", placement="+host.Database.Items[781].Placement+", state="+host.ModApi.TryGetItem(second,mod,22,out _,out _));
            Assert(host.Receipts.TryGet(a.PlayerId,run,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),out var original) && original.ResultPayload.SequenceEqual(new byte[]{6}),"Typed results never replace the generic economy receipt after restart.");
            using var provider=host.Economy.RegisterModWorldRecipe(mod,registration.SchemaVersion,Expected);
            using var provider2=host.Economy.RegisterModWorldRecipe(otherMod,secondRegistration.SchemaVersion,OtherRule);
            Join(12,a);
            var q=new Wire.Request{Id=run,StatusOnly=true};
            ulong cut=host.Database.LastOperationId;
            var refused=Send(12,new Wire.Request{Id=rejectedId,StatusOnly=true});
            Assert(refused.Durable && refused.Status==OperationReceiptStatus.Rejected && cut==host.Database.LastOperationId,"Restart preserves a final refusal without a new WAL record.");
            var otherResult=Send(12,q,otherMod);
            Assert(otherResult.Durable && otherResult.Status==OperationReceiptStatus.Applied && otherResult.Created.Length==0,"Each mod recovers only its own result for the same GUID.");
            var result=Send(12,q);
            Assert(result.Status==OperationReceiptStatus.Applied && result.Created.SequenceEqual(new[]{first,second}) &&
                cut==host.Database.LastOperationId,"Read-only status after reconnect needs no new frame.");
        }
        finally {host.Dispose();}
    }

    private static void TestUnpaidModWorldOperationFence(string root)
    {
        var cfg = new ServerConfig { WorldId = "v5-trade-pending-fence", Port = 0, UseRealStarterWorld = false,
            ShareMods = false, DurableCommandWorld = true, DurableNativeConsumptionV1 = true,
            CrewMode = ServerConfig.CrewModeSoloTeams, CheckpointIntervalSeconds = 600 };
        var player = IdentityCrypto.GenerateIdentity();
        var mod = MakeModRec("examples.sailwind.openworld", ModRequirementPolicy.ClientOptional);
        mod.Flags |= Wire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration;
        var transport = new ModApiSmokeTransport();
        using var host = V5Host(root, transport, null, cfg);
        uint net = AuthenticateModClient(host, transport, 20, player, "OpenSailor", new[] { mod },
            out var rejected, gameVersion: "1.0.5", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1,
            nativeDomains: NativeDomainContract.Meals);
        Assert(net != 0 && !rejected, "signed mod client admitted");
        var actor = host.Database.Players[player.PlayerId];
        actor.Currencies[0] = 1000;
        actor.SupportKind = SupportAnchorKind.Shore;
        actor.SupportPos = Vector3.zero;
        host.StepClustering(600000L, forceRun: true);
        uint epoch = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(net)).BubbleEpoch;
        const uint source = 910;
        host.Database.Items[source] = new ItemRecord { ItemId = source, PrefabIndex = 89,
            Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = player.PlayerId, UnpaidPurchase = true };
        Wire.Request Intent(bool update) => new Wire.Request
        {
            Id = Guid.NewGuid(), BubbleEpoch = epoch,
            Consumed = update ? Array.Empty<Wire.Item>() : new[] { new Wire.Item { Id = source, Revision = 1 } },
            Updated = update ? new[] { new Wire.Item { Id = source, Revision = 1, Amount = 0.5f } } : Array.Empty<Wire.Item>(),
            Created = new[] { new Wire.Spawn { PrefabIndex = 82, Pos = Vector3.zero, Rot = Quaternion.identity, Amount = 1 } },
        };
        foreach (bool update in new[] { false, true })
        {
            var before = host.Database.Items[source];
            uint next = host.Database.NextItemId;
            var count = host.Database.Items.Count;
            var denied = ExchangeWorldOperation(host, transport, 20, net, mod.ModId, Intent(update));
            Assert(denied.Status == OperationReceiptStatus.Rejected && denied.Created.Length == 0 &&
                ReferenceEquals(before, host.Database.Items[source]) && before.UnpaidPurchase &&
                before.Placement == ItemPlacementKind.PlayerHand && before.Amount == 1 &&
                host.Database.Items.Count == count && host.Database.NextItemId == next && actor.Currencies[0] == 1000,
                "the provisional purchase cannot be transformed, charged or spawn an output");
        }
        // A terminal rejection is tied to its ID; payment permits a fresh request.
        host.Database.Items[source].UnpaidPurchase = false;
        var heldSource = host.Database.Items[source];
        heldSource.BeforeSale = heldSource.Clone();
        var saleDenied = ExchangeWorldOperation(host, transport, 20, net, mod.ModId, Intent(false));
        Assert(saleDenied.Status == OperationReceiptStatus.Rejected && saleDenied.Created.Length == 0 &&
            ReferenceEquals(heldSource, host.Database.Items[source]),
            "the unresolved sale preimage also prevents compound transformations");
        heldSource.BeforeSale = null;
        var applied = ExchangeWorldOperation(host, transport, 20, net, mod.ModId, Intent(false));
        Assert(applied.Durable && applied.Status == OperationReceiptStatus.Applied && applied.Created.Length == 1 &&
            host.Database.Items[source].Placement == ItemPlacementKind.Tombstone,
            "the identical paid source supports an ordinary compound operation");
    }

    private static void ExerciseOpenWorldClientOperations(string root)
    {
        var cfg = new ServerConfig { WorldId="v5-open-world-ops", WorldName="OpenWorldOps", Port=0, UseRealStarterWorld=false,
            ShareMods=false, DurableCommandWorld=true, DurableNativeConsumptionV1=true,
            CrewMode=ServerConfig.CrewModeSoloTeams, CheckpointIntervalSeconds=600 };
        Assert(!cfg.RequireModWorldRecipes, "Default ServerConfig enables client-driven world operations without server recipes.");
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var reg = MakeModRec("examples.sailwind.openworld", ModRequirementPolicy.ClientOptional);
        reg.Flags |= Wire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration;
        uint mod = reg.ModId;
        var t = new ModApiSmokeTransport();
        var host = V5Host(root, t, null, cfg);
        ushort boat = host.Database.Vessels.Values.First().BoatIndex;
        var routes = new System.Collections.Generic.Dictionary<uint, uint>();
        uint Join(uint sid, ClientIdentity who)
        {
            var net = AuthenticateModClient(host, t, sid, who, "OpenSailor" + sid, new[] { reg }, out var rejected, null,
                gameVersion: "1.0.5", coreFeatures: HelloExtClientFeatures.NativeConsumptionV1, nativeDomains: NativeDomainContract.Meals);
            Assert(net != 0 && !rejected, "Open-world client admitted.");
            Assert((V5Ack(t, sid).EffectiveModApis.Single(x => x.ModId == mod).NegotiatedFlags & Wire.NegotiatedFlag) != 0,
                "Active mod negotiates ModWorldOperation without a server plugin recipe by default.");
            routes[sid] = net;
            return net;
        }
        Wire.Reply Send(uint sid, Wire.Request q)
        {
            int before = t.Sent.Count;
            q.Attempt = Guid.NewGuid();
            SendModWireMsg(host, sid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToWorldServer,
                PeerNetId = routes[sid], BubbleEpoch = q.BubbleEpoch, ModId = mod, MessageId = Wire.RequestId, Payload = Wire.Encode(q) });
            var packet = t.Sent.Skip(before).Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<ModPacketReliableMsg>()
                .LastOrDefault(p => p.MessageId == Wire.ResponseId && p.ModId == mod);
            Assert(packet != null && packet.PeerNetId == 1, "Expected open-world WorldServer reply.");
            if (!Wire.TryRead(packet.Payload, out Wire.Reply reply) || reply.Attempt != q.Attempt)
                throw new Exception("Invalid open-world reply.");
            return reply;
        }
        static byte[] Envelope(double hours, byte[] payload)
        {
            var buf = new byte[9 + payload.Length];
            buf[0] = 1;
            BitConverter.GetBytes(hours).CopyTo(buf, 1);
            payload.CopyTo(buf, 9);
            return buf;
        }
        Guid exchangeId = Guid.NewGuid();
        uint[] createdIds;
        try
        {
            uint netA = Join(20, a), netB = Join(21, b);
            var pA = host.Database.Players[a.PlayerId]; pA.Currencies[0] = 1000; pA.SupportKind = SupportAnchorKind.Shore; pA.SupportPos = Vector3.zero;
            var pB = host.Database.Players[b.PlayerId]; pB.Currencies[0] = 1000; pB.SupportKind = SupportAnchorKind.Shore; pB.SupportPos = Vector3.zero;
            host.StepClustering(600000L, forceRun: true);
            uint epoch = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(netA)).BubbleEpoch;

            // 1. Two-player house purchase race using CAS + bound-state envelope (no server plugin recipe).
            var houseA = new Wire.Request
            {
                Id = Guid.NewGuid(), BubbleEpoch = epoch, ChargeRegion = 0, ChargeAmount = 500,
                States = new[] { new Wire.State { Write = new ModStateWriteOp {
                    Scope = ModStateScope.Scene, EntitySceneKey = "gold_rock_cottage", KeyId = 4,
                    WritePolicy = ModWritePolicy.TransactionalCasOnly,
                    OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision,
                    ExpectedRevision = 0, Value = Envelope(24.0, a.PlayerId.ToByteArray()) } } }
            };
            var houseB = new Wire.Request
            {
                Id = Guid.NewGuid(), BubbleEpoch = epoch, ChargeRegion = 0, ChargeAmount = 500,
                States = new[] { new Wire.State { Write = new ModStateWriteOp {
                    Scope = ModStateScope.Scene, EntitySceneKey = "gold_rock_cottage", KeyId = 4,
                    WritePolicy = ModWritePolicy.TransactionalCasOnly,
                    OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision,
                    ExpectedRevision = 0, Value = Envelope(24.0, b.PlayerId.ToByteArray()) } } }
            };
            var winReply = Send(20, houseA);
            var loseReply = Send(21, houseB);
            Assert(winReply.Durable && winReply.Status == OperationReceiptStatus.Applied && pA.Currencies[0] == 500,
                "First buyer acquires house atomically without a server recipe.");
            Assert(loseReply.Durable && loseReply.Status == OperationReceiptStatus.Conflict && pB.Currencies[0] == 1000,
                "Second buyer loses CAS race without spending money.");
            Assert(host.ModApi.TryGetScene("gold_rock_cottage", mod, 4, out var houseVal, out _) &&
                houseVal.Length == 25 && houseVal[0] == 1 && BitConverter.ToDouble(houseVal, 1) == 24.0 &&
                new Guid(houseVal.Skip(9).ToArray()) == a.PlayerId,
                "Bound-state envelope stored intact for house ownership.");

            // 2. Atomic 1->2 item exchange (consume held item, create one on boat + one on shore, initialize bound timers).
            const uint srcItem = 910;
            host.Database.Items[srcItem] = new ItemRecord { ItemId = srcItem, PrefabIndex = 89, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = a.PlayerId };
            byte[] timerEnvelope = Envelope(24.5, BitConverter.GetBytes(6.0));
            var exchange = new Wire.Request
            {
                Id = exchangeId, BubbleEpoch = epoch,
                Consumed = new[] { new Wire.Item { Id = srcItem, Revision = 1 } },
                Created = new[] {
                    new Wire.Spawn { PrefabIndex = 80, BoatIndex = boat, Pos = new Vector3(1, 0, 1), Rot = Quaternion.identity, Amount = 1f },
                    new Wire.Spawn { PrefabIndex = 82, Pos = new Vector3(2, 0, 2), Rot = Quaternion.identity, Amount = 1f }
                },
                States = new[] {
                    new Wire.State { CreatedIndex = 0, Write = new ModStateWriteOp { Scope = ModStateScope.Item, KeyId = 1, WritePolicy = ModWritePolicy.ScopeAuthorityOnly, OpFlags = ModStateOpFlags.Persistent, Value = timerEnvelope } },
                    new Wire.State { CreatedIndex = 1, Write = new ModStateWriteOp { Scope = ModStateScope.Item, KeyId = 1, WritePolicy = ModWritePolicy.ScopeAuthorityOnly, OpFlags = ModStateOpFlags.Persistent, Value = timerEnvelope } }
                }
            };
            var exReply = Send(20, exchange);
            Assert(exReply.Durable && exReply.Status == OperationReceiptStatus.Applied && exReply.Created.Length == 2,
                "1->2 item exchange applies cleanly: " + exReply.Error);
            createdIds = exReply.Created;
            Assert(host.Database.Items[srcItem].Placement == ItemPlacementKind.Tombstone &&
                host.Database.Items[createdIds[0]].Placement == ItemPlacementKind.VesselDeck &&
                host.Database.Items[createdIds[1]].Placement == ItemPlacementKind.WorldShore,
                "Source tombstoned and both outputs placed in their respective frames.");
            Assert(host.ModApi.TryGetItem(createdIds[0], mod, 1, out var t0, out _) && t0.SequenceEqual(timerEnvelope) &&
                host.ModApi.TryGetItem(createdIds[1], mod, 1, out var t1, out _) && t1.SequenceEqual(timerEnvelope),
                "Both created items carry their bound-state timer envelopes.");

            // 3. Foreign ScopePlayer write under TransactionalCasOnly must be rejected; own ScopePlayer write succeeds.
            var foreignPlayerOp = new Wire.Request
            {
                Id = Guid.NewGuid(), BubbleEpoch = epoch,
                States = new[] { new Wire.State { Write = new ModStateWriteOp {
                    Scope = ModStateScope.Player, EntityGuid = b.PlayerId, KeyId = 9,
                    WritePolicy = ModWritePolicy.TransactionalCasOnly,
                    OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision,
                    ExpectedRevision = 0, Value = Envelope(25.0, new byte[] { 1 }) } } }
            };
            var foreignPlayerReply = Send(20, foreignPlayerOp);
            Assert(foreignPlayerReply.Durable && foreignPlayerReply.Status == OperationReceiptStatus.Rejected &&
                !host.ModApi.TryGetPlayer(b.PlayerId, mod, 9, out _, out _),
                "Open WorldOperation cannot write another player's ScopePlayer state.");
            var ownPlayerOp = new Wire.Request
            {
                Id = Guid.NewGuid(), BubbleEpoch = epoch,
                States = new[] { new Wire.State { Write = new ModStateWriteOp {
                    Scope = ModStateScope.Player, EntityGuid = a.PlayerId, KeyId = 9,
                    WritePolicy = ModWritePolicy.TransactionalCasOnly,
                    OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision,
                    ExpectedRevision = 0, Value = Envelope(25.0, new byte[] { 2 }) } } }
            };
            var ownPlayerReply = Send(20, ownPlayerOp);
            Assert(ownPlayerReply.Durable && ownPlayerReply.Status == OperationReceiptStatus.Applied &&
                host.ModApi.TryGetPlayer(a.PlayerId, mod, 9, out var ownVal, out _) && ownVal.Length == 10 && ownVal[9] == 2,
                "Player can write their own ScopePlayer bound state in an open WorldOperation.");

            // 4. Subsequent BindState (ScopeAuthorityOnly + CAS) write on a CreatedItemBoundState key
            // succeeds for the item's scope authority and is rejected for a non-authority peer.
            Assert(host.ModApi.TryGetItem(createdIds[0], mod, 1, out _, out uint itemRevBefore), "Created item timer exists.");
            uint itemAuthorityNet = host.ModAuthorityFor(new ModStateKey { Scope = ModStateScope.Item, ModId = mod, EntityUInt = createdIds[0] });
            Assert(itemAuthorityNet == netA || itemAuthorityNet == netB, "Created boat item has a live scope authority.");
            uint authSid = itemAuthorityNet == netA ? 20u : 21u;
            uint nonAuthSid = itemAuthorityNet == netA ? 21u : 20u;
            OperationReceiptStatus SendBindUpdate(uint sid)
            {
                Guid reqId = Guid.NewGuid();
                SendModWireMsg(host, sid, new ModStateWriteMsg
                {
                    ClientRequestGuid = reqId, ModId = mod, WriteMode = ModStateWriteMode.DurableWalTransaction, BubbleEpoch = epoch,
                    Ops = new[] { new ModStateWriteOp {
                        Scope = ModStateScope.Item, EntityUInt = createdIds[0], KeyId = 1,
                        WritePolicy = ModWritePolicy.ScopeAuthorityOnly,
                        OpFlags = ModStateOpFlags.Persistent | ModStateOpFlags.CheckExpectedRevision,
                        ExpectedRevision = itemRevBefore, Value = Envelope(26.0, BitConverter.GetBytes(4.5)) } }
                });
                return (OperationReceiptStatus)t.Sent.Select(p => p.Msg).OfType<OperationReceiptMsg>().Last(r => r.ClientRequestGuid == reqId).Status;
            }
            Assert(SendBindUpdate(nonAuthSid) == OperationReceiptStatus.Rejected,
                "Non-authority peer cannot update a CreatedItemBoundState key.");
            Assert(SendBindUpdate(authSid) == OperationReceiptStatus.Applied &&
                host.ModApi.TryGetItem(createdIds[0], mod, 1, out var updatedTimer, out _) && BitConverter.ToDouble(updatedTimer, 9) == 4.5,
                "Scope authority can update a CreatedItemBoundState key through BindState.");

            // 5. EvaluateClientModApis with null per-call ServerConfig falls back to host config without NRE.
            Assert(host.ModCompat.EvaluateClientModApis(Guid.NewGuid(), new[] { reg }, null, null, false, out _, out _, out var nullCfgEff) &&
                (nullCfgEff.Single().NegotiatedFlags & Wire.NegotiatedFlag) != 0,
                "EvaluateClientModApis handles null per-call ServerConfig without NRE.");

            // 6. When a server recipe IS registered for this mod, it is still strictly enforced even when RequireModWorldRecipes=false.
            using (host.Economy.RegisterModWorldRecipe(mod, reg.SchemaVersion, c => null))
            {
                var blocked = Send(20, new Wire.Request { Id = Guid.NewGuid(), BubbleEpoch = epoch, ChargeRegion = 0, ChargeAmount = 10 });
                Assert(blocked.Durable && blocked.Status == OperationReceiptStatus.Rejected && pA.Currencies[0] == 500,
                    "Registered server recipe still strictly overrides trusted client execution.");
            }
        }
        finally { host.SimulateCrashDispose(); }

        // 7. Crash + restart + QueryStatus recovers created IDs and persisted bound state.
        t = new ModApiSmokeTransport();
        host = V5Host(root, t, null, cfg);
        try
        {
            Join(22, a);
            var recovered = Send(22, new Wire.Request { Id = exchangeId, StatusOnly = true });
            Assert(recovered.Durable && recovered.Status == OperationReceiptStatus.Applied &&
                recovered.Created.SequenceEqual(createdIds),
                "Crash replay recovers exact created IDs for open-world 1->2 exchange.");
            Assert(host.ModApi.TryGetScene("gold_rock_cottage", mod, 4, out var houseVal, out _) &&
                new Guid(houseVal.Skip(9).ToArray()) == a.PlayerId &&
                host.ModApi.TryGetItem(createdIds[0], mod, 1, out var t0, out _) && t0[0] == 1 && BitConverter.ToDouble(t0, 9) == 4.5,
                "Bound state written by open-world operations and updated via BindState survives crash replay.");
        }
        finally { host.Dispose(); }
    }
}
