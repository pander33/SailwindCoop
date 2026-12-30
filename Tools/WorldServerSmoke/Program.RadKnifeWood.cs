using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using W = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static void TestRadKnifeCut(string root)
    {
        const string adapter = "com.pander33.sailwind.radknifewood";
        const uint flag = 0x2000000u, source=20200, knife=20201;
        var cfg = NativeConsumeConfig("legacy-knife-native-107");
        cfg.RequireModWorldRecipes=true; // the scoped built-in recipe needs no external mod rule
        var dir = Path.Combine(root,cfg.WorldId); var transport = new ModApiSmokeTransport();
        var identity = IdentityCrypto.GenerateIdentity(); Guid actor = identity.PlayerId;
        var registration = MakeModRec(adapter, ModRequirementPolicy.ClientOptional, 1, 0x14abd24e, "1.10.0");
        registration.Flags |= W.RegistrationFlag | flag;

        uint[] ids, deckIds;
        var crew=Guid.NewGuid();
        using(var host = new WorldServerHost(dir,transport,cfg))
        {
            var pos=EconomyEngine.MerchantAnchor(0);
            var vessel=host.Database.AddStarterVessel(10,pos);
            host.Database.GetOrCreatePlayer(actor,"sailor","").SupportPos = pos;
            var observer=IdentityCrypto.GenerateIdentity();
            host.Database.GetOrCreatePlayer(observer.PlayerId,"observer","").SupportPos=pos;
            var bystander=AuthenticateModClient(host,transport,81,observer,"observer",Array.Empty<ModRegistrationRecord>(),out var oldDenied,
                gameVersion:"1.0.7",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.All);
            Assert(!oldDenied,"ordinary clients need no Rad mod");
            uint n=AuthenticateModClient(host,transport,82,identity,"sailor",new[]{registration},out var denied,
                gameVersion:"1.0.7",coreFeatures:HelloExtClientFeatures.NativeConsumptionV1,nativeDomains:NativeDomainContract.All);
            Assert(!denied,"legacy player joins without a world-wide mod requirement: " + string.Join(";",transport.Sent.Select(x => x.Msg).OfType<RejectMsg>().Select(x=>x.Reason+":"+x.Detail)) + " " + string.Join(";",transport.Disconnects.Select(x=>x.Reason+":"+x.Detail)));
            SendModWireMsg(host,81,new PlayerStateMsg{NetId=bystander,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});
            SendModWireMsg(host,82,new PlayerStateMsg{NetId=n,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity});
            host.Tick(host.ClockMs+500L);
            var session=host.SessionsByNetIdInternal[n];
            Assert(host.Clusterer.CurrentBubbles[session.Routing.BubbleId].LeaderNetId==bystander,"actor is an ordinary non-leading guest");
            Assert(session.EffectiveModApis.Any(x=>x.ModId==registration.ModId && (x.NegotiatedFlags&flag)!=0),"exact released knife has no negotiated server cut");
            var crate=new ItemRecord{ItemId=source,PrefabIndex=104,ItemRevision=1,IsSold=true,Health=0,Amount=0,LocalPos=pos,LocalRot=Quaternion.identity,
                Placement=ItemPlacementKind.WorldShore,OwnerPlayerId=actor,AccessMode=ItemAccessMode.Personal};
            host.Database.Items[source]=crate;
            host.Database.Items[knife]=HeldConsume(knife,370,actor,0,0);
            const uint deckId=knife+16;
            host.Database.Players[actor].CrewId=crew;
            var deck=crate.Clone();deck.ItemId=deckId;deck.PrefabIndex=17;deck.OwnerPlayerId=Guid.Empty;
            deck.OwnerCrewId=crew;deck.AccessMode=ItemAccessMode.Crew;deck.Placement=ItemPlacementKind.VesselDeck;
            deck.VesselId=vessel.VesselId; deck.LocalPos=Vector3.zero;host.Database.Items[deckId]=deck;
            host.Database.NextItemId=deckId+1;
            W.Request Make(uint target=source,int count=4) => new W.Request {Id=Guid.NewGuid(),BubbleEpoch=session.Routing.BubbleEpoch,Consumed=new[]{new W.Item{Id=target,Revision=1}},
                Created=Enumerable.Range(0,count).Select(_=>new W.Spawn{PrefabIndex=71,Amount=0,Pos=pos,Rot=Quaternion.identity}).ToArray()};
            W.Reply Send(W.Request q)
            {
                transport.Sent.Clear();
                SendModWireMsg(host,82,new ModPacketReliableMsg{ModId=registration.ModId,MessageId=W.RequestId,PeerNetId=n,
                    RoutingTarget=ModRoutingTarget.ToWorldServer,BubbleEpoch=q.BubbleEpoch,Payload=W.Encode(q)});
                var reply=transport.Sent.Select(x=>x.Msg).OfType<ModPacketReliableMsg>().LastOrDefault(x=>x.ModId==registration.ModId && x.MessageId==W.ResponseId);
                Assert(reply!=null,"missing decision for exact cut");
                Assert(W.TryRead(reply.Payload,out W.Reply decoded),"invalid decision");
                return decoded;
            }
            var invalid = Make(); invalid.Created[0].PrefabIndex=99;
            Assert(Send(invalid).Status!=OperationReceiptStatus.Applied && crate.Placement!=ItemPlacementKind.Tombstone,"cannot substitute a valuable output");
            crate.Amount=2;
            Assert(Send(Make()).Status!=OperationReceiptStatus.Applied,"full crate cannot be cut"); crate.Amount=0;
            crate.OwnerPlayerId=Guid.NewGuid();
            Assert(Send(Make()).Status!=OperationReceiptStatus.Applied,"a private container cannot be cut by someone else"); crate.OwnerPlayerId=actor;
            crate.PrefabIndex=71;
            Assert(Send(Make()).Status!=OperationReceiptStatus.Applied,"firewood cannot be multiplied"); crate.PrefabIndex=104;
            host.Database.Items[knife].Placement=ItemPlacementKind.PlayerBelt;
            Assert(Send(Make()).Status!=OperationReceiptStatus.Applied,"a belt knife cannot cut"); host.Database.Items[knife].Placement=ItemPlacementKind.PlayerHand;
            crate.LocalPos=pos+new Vector3(100,0,0);
            Assert(Send(Make()).Status!=OperationReceiptStatus.Applied,"out-of-reach source cannot be cut"); crate.LocalPos=pos;
            var child=HeldConsume(knife+3,99,actor,0,0);
            child.ParentItemId=source; child.Placement=ItemPlacementKind.Container; host.Database.Items[child.ItemId]=child;
            Assert(Send(Make()).Status!=OperationReceiptStatus.Applied,"cut would orphan a nested item"); host.Database.Items.Remove(child.ItemId);
            Assert(host.WriteEmbeddedCheckpoint()!=null,"checkpoint before the valid cut");
            var request=Make(); var result=Send(request);
            Assert(result.Status==OperationReceiptStatus.Applied && result.Created.Length==4,"an empty crate becomes exactly four pieces: "+result.Error);
            ids=result.Created; Assert(Send(request).Created.SequenceEqual(ids),"a retry returns the original IDs");
            Assert(host.Database.Items[source].Placement==ItemPlacementKind.Tombstone && ids.All(id=>
                host.Database.Items[id].PrefabIndex==71 && host.Database.Items[id].Health==0 && host.Database.Items[id].Amount==0 &&
                host.Database.Items[id].IsSold && host.Database.Items[id].OwnerPlayerId==actor && host.Database.Items[id].AccessMode==ItemAccessMode.Personal),"native scalars and source ownership on every piece");
            Assert(Math.Abs(host.Database.Items[ids[0]].LocalPos.x-(pos.x-.04f))<.002f &&
                Math.Abs(host.Database.Items[ids[3]].LocalPos.x-(pos.x+.02f))<.002f,"server derives real native offsets");
            var onboard=Send(Make(deckId,8));
            Assert(onboard.Status==OperationReceiptStatus.Applied && onboard.Created.Length==8,"an empty large deck crate becomes eight pieces: "+onboard.Error);
            deckIds=onboard.Created;
            Assert(deckIds.All(id=>host.Database.Items[id].VesselId==vessel.VesselId && host.Database.Items[id].Placement==ItemPlacementKind.VesselDeck &&
                host.Database.Items[id].OwnerCrewId==crew && host.Database.Items[id].AccessMode==ItemAccessMode.Crew),"vessel-relative support and crew ownership preserved");
            host.SimulateCrashDispose();
        }
        var old = Environment.GetEnvironmentVariable("SAILWIND_RAD_KNIFE_BASELINE_DLL");
        if (!string.IsNullOrEmpty(old))
        {
            var plain=Path.Combine(root,"pre-rkw1-control");
            Assert(RunOldServer(old,out var control,SmokeBoot(plain))==0,"old binary boots its unmarked control: "+control);
            var before=M4FileSnapshot(dir);
            int exit=RunOldServer(old,out var reason,SmokeBoot(dir));
            Console.WriteLine("Pre-RKW1 binary: unmarked=0, marked="+exit+": "+reason.Trim().Split('\n').Last().Trim());
            Assert(exit!=0 && reason.Contains("Unsupported or damaged required durable world features") && ChangedFiles(dir,before)=="",
                "pre-RKW1 reader must refuse before replay without changing files: " + reason);
        }
        var portable=Path.Combine(root,"knife-portable.json");
        bool refused=false;
        try { SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(dir,portable,cfg); }
        catch(InvalidDataException e) { refused=e.Message.Contains("full World Pack"); }
        Assert(refused && !File.Exists(portable),"high-bit world is refused before writing portable JSON");
        using(var cold = new WorldServerHost(dir,new NullTransport(),cfg))
            Assert(cold.ReplayedWalRecords==2 && deckIds.All(id=>cold.Database.Items[id].OwnerCrewId==crew && cold.Database.Items[id].Placement==ItemPlacementKind.VesselDeck) && ids.All(id=>cold.Database.Items[id].OwnerPlayerId==actor && cold.Database.Items[id].Health==0) &&
                cold.Database.Items[source].Placement==ItemPlacementKind.Tombstone,"cold WAL restores exactly the same cut");
    }
}
