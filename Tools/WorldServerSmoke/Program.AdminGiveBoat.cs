using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Program
{
    private static void TestAdminGiveBoat(string root)
    {
        string world=Path.Combine(root,"admin-give-boat");
        var cfg=new ServerConfig{WorldId=Guid.NewGuid().ToString("N"),Port=0,CrewMode="solo_teams",RequireScopedAuthorityV1=true};
        var admin=IdentityCrypto.GenerateIdentity();var compatible=IdentityCrypto.GenerateIdentity();var recipient=IdentityCrypto.GenerateIdentity();var mismatched=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(admin.PlayerId.ToString("N"));
        var wire=new ModApiSmokeTransport();
        Guid given=Guid.Empty, panelGiven=Guid.Empty, panelRun=Guid.Empty,panelOp=Guid.Empty,gameRun=Guid.Empty,gameOp=Guid.Empty;
        int expectedCount=0;
        var logs=new List<string>();
        var host=new WorldServerHost(world,wire,cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true);
        host.LogSink=logs.Add;
        WorldClientSession Join(uint sid,ClientIdentity who,string gameBuild="1.0.7")
        {
            var db=host.Database;
            if(!db.Players.TryGetValue(who.PlayerId,out var p))p=host.Economy.EnsurePlayerCreated(who.PlayerId,"Sailor","",1000L);
            p.HasCompletedInitialSpawn=true;p.SupportKind=SupportAnchorKind.Shore;
            if(p.PlayerId!=recipient.PlayerId)p.SupportPos=new Vector3(15,9,6);
            void Finish()
            {
                BubbleControlEnvelopeMsg Received(ScopedAuthorityOp op)=>wire.Sent.Where(x=>x.SessionId==sid).Select(x=>x.Msg)
                    .OfType<BubbleControlEnvelopeMsg>().Last(e=>e.SubType==(ushort)op);
                Assert(ScopedAuthorityWire.TryKey(Received(ScopedAuthorityOp.JoinBegin),out var join),"signed gift join baseline");
                ScopedSceneReady(host,join);
                Assert(ScopedAuthorityWire.TryFence(Received(ScopedAuthorityOp.JoinFence),out var fence),"signed gift join fence");
                ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,fence));
            }
            AuthenticateModClient(host,wire,sid,who,"Sailor",Array.Empty<ModRegistrationRecord>(),out var denied,
                gameVersion:gameBuild,coreFeatures:ScopedTestFeatures|HelloExtClientFeatures.DedicatedCaulkV1|
                HelloExtClientFeatures.NativeConsumptionV1|HelloExtClientFeatures.AtomicNativeWaterV1|
                HelloExtClientFeatures.ExactMoneyOffers|HelloExtClientFeatures.HandTransfersV1|HelloExtClientFeatures.ScopedItemStreamsV1,
                nativeCaulkCatalog:NativeCaulkCatalog.ContractDigest,nativeDomains:NativeDomainContract.All,
                configureSignedHello:(h,o)=>{h.AdminWorkbenchV1=o.AdminWorkbenchV1;h.SupportsInteractiveSpawn=true;
                    h.CompleteNativeConsumption=o.CompleteNativeConsumption;h.DeckCharts=o.DeckCharts;h.NativeWaterReceiptV3=o.NativeWaterReceiptV3;h.StampedBoatState=o.StampedBoatState;},
                finishScopedBootstrap:Finish);
            Assert(!denied,"signed gift fixture accepted "+sid+" / "+string.Join(";",wire.Disconnects.Where(d=>d.SessionId==sid).Select(d=>d.Reason+": "+d.Detail)));
            var s=host.SessionsByIdInternal[sid];
            Assert(s.Stage==PeerJoinStage.Playing&&s.ScopedGrantSent,"signed gift peer live");
            return s;
        }
        AdminWorkbenchReply Request(WorldClientSession s,AdminWorkbenchRequest req)
        {
            req.RequestId=Guid.NewGuid();wire.Sent.Clear();s.AdminWorkbenchBudgetCount=0;
            SendModWireMsg(host,s.SessionId,AdminWorkbenchWire.PackRequest(req));
            foreach(var m in wire.Sent.Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>())
                if(AdminWorkbenchWire.TryReadReply(m,out var r)&&r.RequestId==req.RequestId)return r;
            throw new Exception("No reply: "+req.Phase+" "+req.ActionId);
        }

        try
        {
            var db=host.Database;
            var target=host.Economy.EnsurePlayerCreated(recipient.PlayerId,"Offline target","",1000L);
            target.HasCompletedInitialSpawn=true;target.SupportKind=SupportAnchorKind.Shore;target.SupportPos=new Vector3(15,9,6);
            target.Currencies=new[]{101,202,303,404};
            var crew=db.Crews[target.CrewId];var balance=(int[])target.Currencies.Clone();var treasury=(int[])crew.Treasury.Clone();
            var oldBoats=db.Vessels.Values.Select(v=>(v.VesselId,v.BoatIndex,v.PrefabIndex,v.RealPos,v.Generation,v.OwnerCrewId,v.OriginalOwnerPlayerId)).ToArray();
            int port=host.Ports.GetAllPorts().First(p=>host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
            var owner=Join(51,admin);var witness=Join(52,compatible);
            var grant=Request(owner,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
            Assert(grant.Role==AdminWorkbenchRole.Operator&&!grant.IsLab&&grant.Actions.Contains(AdminGiveVesselWire.GiveAction)
                &&!grant.Actions.Contains("vessels.spawn"),"normal authenticated operator gift, LAB spawn fenced");
            var guestGrant=Request(witness,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
            Assert(guestGrant.Role==AdminWorkbenchRole.None&&!guestGrant.Actions.Contains(AdminGiveVesselWire.GiveAction),"witness guest gets no authority");
            AdminGiveVesselEntry[] Catalog()=>AdminGiveVesselWire.ReadCatalog(Request(owner,new AdminWorkbenchRequest
                {RunId=grant.RunId,Phase=AdminWorkbenchPhase.Query,ActionId=AdminGiveVesselWire.CatalogAction}).Payload);
            Assert(Catalog().All(x=>!x.CanGive),"without observed templates all stock blocked");
            var wrongBuild=Join(55,mismatched,"1.0.6");
            SendModWireMsg(host,wrongBuild.SessionId,AdminGiveVesselWire.Witness(SailwindBuildProfile.Assembly107,AdminGiveVesselWire.HullMask(10)));
            Assert(Catalog().All(x=>!x.CanGive),"native hull witness may not contradict the admitted Hello game build");
            host.OnPeerDisconnected(wrongBuild.SessionId,"test mismatch left");
            SendModWireMsg(host,witness.SessionId,AdminGiveVesselWire.Witness("not-the-exact-game",255));
            Assert(Catalog().All(x=>!x.CanGive),"invalid module witness cannot admit stock");
            byte giftMask=AdminGiveVesselWire.HullMask(10);
            var retry=new AdminGiveVesselWitnessRetry();
            Assert(retry.TakeAttempt(100,0),"witness starts once on the current joined connection");
            retry.Observe(SailwindBuildProfile.Assembly107,giftMask);
            var cached=retry.Packet;
            Assert(AdminWorkbenchWire.TryReadRequest(cached,out var sentWitness),"exact cached witness request");
            void SendWitness()
            {
                wire.Sent.Clear();SendModWireMsg(host,witness.SessionId,retry.Packet);
            }
            AdminWorkbenchReply WitnessAck()
            {
                foreach(var m in wire.Sent.Where(x=>x.SessionId==witness.SessionId).Select(x=>x.Msg).OfType<WorldAdminEnvelopeMsg>())
                    if(AdminWorkbenchWire.TryReadReply(m,out var r)&&AdminGiveVesselWire.IsWitnessAck(r))return r;
                return null;
            }
            Assert(host.TryPrepareMenuStop(),"reversible menu stop fixture");SendWitness();
            Assert(WitnessAck()==null&&witness.AdminGiveHullMask==0,"first witness dropped during stop preparation without ACK");
            host.CancelMenuStop();
            Assert(!retry.TakeAttempt(100,0.5f)&&retry.TakeAttempt(100,1)&&ReferenceEquals(cached,retry.Packet),"same cached observation backs off without another scan");
            witness.AdminWorkbenchBudgetAtMs=host.ClockMs;witness.AdminWorkbenchBudgetCount=12;SendWitness();
            Assert(WitnessAck()==null&&witness.AdminGiveHullMask==0,"rate-limited witness also remains unacknowledged");
            Assert(AdminWorkbenchWire.TryReadReply(AdminGiveVesselWire.WitnessAck(Guid.NewGuid(),true,giftMask),out var wrongAck)&&retry.Receive(100,wrongAck),"known family but foreign request ACK discarded");
            Assert(AdminWorkbenchWire.TryReadReply(AdminGiveVesselWire.WitnessAck(sentWitness.RequestId,true,0),out var wrongMask)&&retry.Receive(100,wrongMask),"mismatched accepted mask discarded");
            Assert(retry.TakeAttempt(100,3)&&ReferenceEquals(cached,retry.Packet),"unacknowledged witness remains retryable on same link");
            witness.AdminWorkbenchBudgetCount=0;SendWitness();var ack=WitnessAck();
            Assert(ack!=null&&AdminGiveVesselWire.MatchesWitnessAck(ack,sentWitness.RequestId,giftMask)&&witness.AdminGiveHullMask==giftMask&&retry.Receive(100,ack),"same joined link resumes, returns exact witness ACK");
            Assert(retry.Packet==null&&!retry.TakeAttempt(100,60),"exact ACK ends all witness traffic until next join");
            Assert(retry.TakeAttempt(101,60)&&retry.Packet==null,"new link cannot reuse old native observation or ACK");
            var exhausted=new AdminGiveVesselWitnessRetry();int attempts=0;
            for(int t=0;t<1000;t++)if(exhausted.TakeAttempt(102,t))attempts++;
            Assert(attempts==8,"old servers without witness ACK receive bounded attempts only");
            var cat=Catalog();
            Assert(cat.Single(x=>x.PrefabIndex==10).CanGive&&cat.Where(x=>x.PrefabIndex!=10).All(x=>!x.CanGive),"only actually witnessed hull qualified");
            Assert(!target.IsOnline,"selected recipient is offline");
            bool malformed=false;try{AdminGiveVesselWire.ReadCatalog(AdminGiveVesselWire.WriteCatalog(cat).Concat(new byte[]{1}).ToArray());}
            catch(InvalidDataException){malformed=true;}
            Assert(malformed,"catalog rejects trailing data");
            AdminWorkbenchReply Prepare(Guid op,Guid who,Guid team,int hull,int where)=>Request(owner,new AdminWorkbenchRequest
                {RunId=grant.RunId,OperationId=op,ActionId=AdminGiveVesselWire.GiveAction,Phase=AdminWorkbenchPhase.Prepare,
                 Payload=AdminGiveVesselWire.EncodeTarget(who,team,hull,where)});
            AdminWorkbenchReply Apply(AdminWorkbenchReply p)=>Request(owner,new AdminWorkbenchRequest
                {RunId=grant.RunId,OperationId=p.OperationId,PreviewId=p.PreviewId,ActionId=AdminGiveVesselWire.GiveAction,Phase=AdminWorkbenchPhase.Apply});
            Guid NewOp()=>AdminWorkbenchWire.NewOperationId(grant.RunId);
            Assert(Prepare(NewOp(),target.PlayerId,Guid.NewGuid(),10,port).Code==AdminWorkbenchCode.Conflict,"stale crew refused");
            Assert(Prepare(NewOp(),Guid.NewGuid(),crew.CrewId,10,port).Code==AdminWorkbenchCode.Conflict,"absent player refused");
            Assert(Prepare(NewOp(),target.PlayerId,crew.CrewId,20,port).Code==AdminWorkbenchCode.Conflict,"unwitnessed native hull refused");
            Assert(Prepare(NewOp(),target.PlayerId,crew.CrewId,123,port).Code==AdminWorkbenchCode.Conflict,"unqualified modded hull refused");
            Assert(Prepare(NewOp(),target.PlayerId,crew.CrewId,10,999999).Code==AdminWorkbenchCode.Conflict,"unsurveyed port refused");
            VesselCatalogService.Default.TryGetVessel(10,out var stock);
            host.VesselCatalog.RegisterOrOverride(new VesselCatalogEntry(stock.SceneIndex,stock.Name,stock.Region,stock.IsStarter,
                stock.IsPurchasable,stock.IsHouse,stock.PriceGold+1,stock.MinPriceGold,stock.SellRefundRatio,stock.AnchorageClearanceMeters));
            Assert(!Catalog().Single(x=>x.PrefabIndex==10).CanGive,"changed stock pin refused");
            host.VesselCatalog.RegisterOrOverride(stock);
            int before=db.Vessels.Count;ulong last=db.LastOperationId;
            string Audit()=>Request(owner,new AdminWorkbenchRequest{RunId=grant.RunId,Phase=AdminWorkbenchPhase.Query,ActionId="workbench.audit"}).Message;
            string auditBefore=Audit();var auditLogsBefore=logs.Where(l=>l.Contains("Workbench ")).ToArray();
            var preview=Prepare(NewOp(),target.PlayerId,crew.CrewId,10,port);
            var concurrent=Prepare(NewOp(),target.PlayerId,crew.CrewId,10,port);
            gameRun=grant.RunId;gameOp=preview.OperationId;
            Assert(preview.Code==AdminWorkbenchCode.Prepared&&concurrent.Code==AdminWorkbenchCode.Prepared&&db.Vessels.Count==before&&db.LastOperationId==last,
                "selected recipient and port preview has no side effects");
            Assert(Apply(preview).Code==AdminWorkbenchCode.Applied&&db.Vessels.Count==before+1,"gift commits one new hull");
            Assert(Apply(preview).Code==AdminWorkbenchCode.Applied&&db.Vessels.Count==before+1,"duplicate Apply returns same receipt");
            Assert(Apply(concurrent).Code==AdminWorkbenchCode.Conflict&&db.Vessels.Count==before+1,"another preview cannot steal now occupied berth");
            Assert(Audit()==auditBefore&&logs.Where(l=>l.Contains("Workbench ")).SequenceEqual(auditLogsBefore),"gift must not append workbench operation history or duplicate it into normal logs");
            Assert(Request(owner,new AdminWorkbenchRequest{RunId=gameRun,OperationId=gameOp,ActionId=AdminGiveVesselWire.GiveAction,Phase=AdminWorkbenchPhase.Status}).Code==AdminWorkbenchCode.Applied,"native gift operation status retains technical receipt");
            var newBoat=db.Vessels.Values.Single(v=>!oldBoats.Any(old=>old.VesselId==v.VesselId));given=newBoat.VesselId;
            Assert(newBoat.OriginalOwnerPlayerId==target.PlayerId&&newBoat.OwnerCrewId==crew.CrewId&&newBoat.PrefabIndex==10&&
                newBoat.BoatIndex>=WorldDatabase.FirstClonedBoatIndex&&newBoat.AnchorSet,"exact new anchored gift assigned to selected crew");
            Assert(target.Currencies.SequenceEqual(balance)&&crew.Treasury.SequenceEqual(treasury)&&target.SupportPos.Equals(new Vector3(15,9,6))&&
                target.SupportKind==SupportAnchorKind.Shore&&oldBoats.All(old=>db.Vessels.TryGetValue(old.VesselId,out var v)&&
                (v.VesselId,v.BoatIndex,v.PrefabIndex,v.RealPos,v.Generation,v.OwnerCrewId,v.OriginalOwnerPlayerId)==old),
                "gift preserves wallets, support, all existing boats");
            var boot=JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(target.PlayerId,db.ServerTick));
            Assert(boot.Vessels.Any(v=>v.VesselId==given&&v.OriginalOwnerPlayerId==target.PlayerId),"late join contains new gifted hull");

            // Web panel uses the same server-qualified catalog and exact preview,
            // not a fabricated client hash or crew supplied by browser.
            int calls=0;
            Row Panel(string mode,params (string key,object value)[] fields)
            {
                if(++calls%10==0)System.Threading.Thread.Sleep(1050);
                var r=new Row{["version"]=1,["entity"]="workbench",["mode"]=mode};
                foreach(var f in fields)r[f.key]=f.value;
                return host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(r)));
            }
            panelRun=Guid.Parse((string)Panel("status")["runId"]);panelOp=Guid.NewGuid();
            var list=Panel("list",("action","give-boat-catalog"),("runId",panelRun.ToString("N")));
            Assert(list.ContainsKey("ports")&&((List<Row>)list["rows"]).Count==8,"panel stock catalog and surveyed ports");
            Row Gift(string mode,int where,params (string key,object value)[] extra)=>
                Panel(mode,new[]{("action",(object)"give-boat"),("runId",panelRun.ToString("N")),("operationId",panelOp.ToString("N")),
                    ("playerId",target.PlayerId.ToString("N")),("prefabIndex",10),("portIndex",where)}.Concat(extra).ToArray());
            int panelPort=host.Ports.GetAllPorts().First(p=>p.PortIndex!=port&&host.Ports.HasSurveyedAnchorage(p.PortIndex)).PortIndex;
            var panelPreview=Gift("preview",panelPort);
            Assert((string)panelPreview["code"]=="prepared"&&(string)panelPreview["crewId"]==crew.CrewId.ToString("N")&&
                (string)panelPreview["confirmText"]=="GIVE"&&(string)panelPreview["playerId"]==target.PlayerId.ToString("N"),"panel binds recipient/crew/port");
            string fp=(string)panelPreview["fingerprint"];
            Assert((string)Gift("apply",panelPort,("confirm","NO"),("fingerprint",fp))["error"]=="conflict","panel wrong confirmation refused");
            Assert((string)Gift("apply",panelPort,("confirm","GIVE"),("fingerprint",fp))["code"]=="applied","panel gift commits via shared kernel");
            Assert((string)Gift("apply",panelPort,("confirm","GIVE"),("fingerprint",fp))["code"]=="applied"&&db.Vessels.Count==before+2,"panel duplicate no effect");
            panelGiven=db.Vessels.Values.Single(v=>v.VesselId!=given&&!oldBoats.Any(old=>old.VesselId==v.VesselId)).VesselId;
            // A real signed late join receives the new boats in its initial baseline.
            wire.Sent.Clear();
            Join(53,recipient);
            var begin=wire.Sent.Where(x=>x.SessionId==53).Select(x=>x.Msg).OfType<JoinBootstrapBeginMsg>().Last();
            var chunks=wire.Sent.Where(x=>x.SessionId==53).Select(x=>x.Msg).OfType<JoinBootstrapChunkMsg>()
                .Where(x=>x.SessionId==begin.SessionId).OrderBy(x=>x.ChunkIndex).ToArray();
            var late=JoinBootstrapCodec.Decode(SailwindCoop.Sync.SaveCompression.Unpack(chunks.SelectMany(x=>x.Data).ToArray(),begin.RawBytes));
            Assert(late.Vessels.Any(v=>v.VesselId==given&&v.OriginalOwnerPlayerId==target.PlayerId)&&
                late.Vessels.Any(v=>v.VesselId==panelGiven&&v.OwnerCrewId==crew.CrewId),"real signed late join receives both exact gifts");
            // Last evidence disappears: a valid earlier preview may not be applied.
            int free=host.Ports.GetAllPorts().Where(p=>p.PortIndex!=port&&p.PortIndex!=panelPort&&host.Ports.HasSurveyedAnchorage(p.PortIndex))
                .Select(p=>p.PortIndex).First(p=>host.AdminRosterPrepareGive(target.PlayerId,crew.CrewId,10,p,Guid.NewGuid()).Preview.Blocked.Length==0);
            var lost=Prepare(NewOp(),target.PlayerId,crew.CrewId,10,free);
            Assert(lost.Code==AdminWorkbenchCode.Prepared,"last witness loss exercises valid outstanding preview");
            host.OnPeerDisconnected(witness.SessionId,"test witness left");
            Assert(Catalog().All(c=>!c.CanGive),"witness never survives connection loss");
            Assert(Apply(lost).Code==AdminWorkbenchCode.Conflict&&db.Vessels.Count==before+2,"Apply rechecks actual live template witness");
            expectedCount=db.Vessels.Count;
        }
        finally{host.SimulateCrashDispose();}
        wire=new ModApiSmokeTransport();
        using(var reopened=new WorldServerHost(world,wire,cfg,prelockedCheckpoints:null,standardStandaloneWorlds:true))
        {
            Assert(reopened.Database.Vessels.Count==expectedCount&&reopened.Database.Vessels[given].OriginalOwnerPlayerId==recipient.PlayerId&&
                reopened.Database.Vessels[panelGiven].OriginalOwnerPlayerId==recipient.PlayerId,"restart retains exactly both gifted hulls");
            host=reopened;var rejoined=Join(54,admin);
            var newGrant=Request(rejoined,new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
            var gameStatus=Request(rejoined,new AdminWorkbenchRequest{RunId=gameRun,OperationId=gameOp,ActionId=AdminGiveVesselWire.GiveAction,Phase=AdminWorkbenchPhase.Status});
            Assert(newGrant.RunId!=gameRun&&gameStatus.RunId==newGrant.RunId&&gameStatus.Code==AdminWorkbenchCode.Applied,"signed game lost ACK status resolves exact durable prior-run gift after restart");
            var status=reopened.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="operation",
                ["runId"]=panelRun.ToString("N"),["operationId"]=panelOp.ToString("N")});
            Assert((string)status["code"]=="applied"&&(string)status["runId"]==panelRun.ToString("N")&&
                (string)status["receiptDurability"]=="durable","panel lost ACK status resolves exact durable prior-run gift");
        }
    }
}
