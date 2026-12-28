using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row=System.Collections.Generic.Dictionary<string,object>;

internal static partial class Program
{
    private static void TestPanelWorkbenchV2Inspect(string root)
    {
        Guid world=Guid.NewGuid();
        var cfg=new ServerConfig{WorldId=world.ToString("N"),Port=0,UseRealStarterWorld=false,ShareMods=false};
        var a=IdentityCrypto.GenerateIdentity();
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        var pos=EconomyEngine.MerchantAnchor(0);
        var player=host.Database.GetOrCreatePlayer(a.PlayerId,"Live admin target","");
        player.SupportKind=SupportAnchorKind.Shore;player.SupportPos=pos;
        var offline=host.Database.GetOrCreatePlayer(Guid.NewGuid(),"Offline player","");
        host.Database.AddStarterVessel(10,pos+new Vector3(3,0,0));
        var boat=host.Database.Vessels.Values.First();
        var item=new ItemRecord{ItemId=9001,PrefabIndex=166,Placement=ItemPlacementKind.VesselDeck,
            VesselId=boat.VesselId,LocalPos=new Vector3(1,2,3),LifecycleRevision=2,ItemRevision=8,OwnerPlayerId=a.PlayerId};
        host.Database.Items.Add(item.ItemId,item);
        uint net=AuthenticateModClient(host,tx,91,a,"Live admin target",Array.Empty<ModRegistrationRecord>(),out bool reject,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!reject&&net>1,"real signed playing target");
        ulong before=host.Database.LastOperationId;uint domain=host.Database.DomainRevision;
        long calls=0;
        Row Call(string mode,params (string key,object value)[] fields)
        {
            if(calls++>0 && calls%10==0)System.Threading.Thread.Sleep(1050);
            var req=new Row{["version"]=1,["entity"]="workbench",["mode"]=mode};
            foreach(var f in fields)req[f.key]=f.value;
            return host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(req)));
        }
        var status=host.BuildPanelStatusObject("running",0,0,"");
        Assert(((List<string>)status["worldAdminCapabilities"]).Contains("workbench.inspect.v2"),"live inspector capability");
        var scope=Call("status");
        string run=(string)scope["runId"];
        Row Inspect(Row target,string id=null)=>Call("inspect",("runId",id??run),("target",target));
        Row Select(string entity,string id)
        {
            var result=host.RunPanelRpc(new Row{["version"]=1,["entity"]=entity,["mode"]="list",["q"]=id,["offset"]=0,["limit"]=50});
            return ((List<Row>)result["rows"]).Single(x=>Convert.ToString(x["id"])==id);
        }
        Row playerTarget=(Row)Select("player",a.PlayerId.ToString("N"))["target"];
        var peer=host.Sessions.ByNetId[net];
        string Motion()=>SimpleJson.GetString(Inspect(playerTarget),"adminMovement","");
        Assert(Motion()=="none","online character has no admin movement in progress");
        peer.AdminFreeBodyFlight=new AdminFreeBodyFlightLease(Guid.NewGuid(),peer,host.Database.WorldEpoch,false,default);
        Assert(Motion()=="flightOrLanding","qualified current player still owns flight or landing");
        peer.AdminFreeBodyFlight=null;peer.AdminDirectTeleportPending=true;
        Assert(Motion()=="teleporting","only confirmed movement phases are reported");
        peer.AdminDirectTeleportPending=false;
        peer.AwaitingPanelLanding=true;
        Assert(Motion()=="teleporting","committed panel landing is still in progress");
        peer.AwaitingPanelLanding=false;peer.AwaitingAdminDirectLanding=true;peer.AdminDirectLandingUntil=long.MaxValue;
        Assert(Motion()=="teleporting","native ACK retains the short first-pose fence");
        peer.AdminDirectLandingUntil=0;
        Assert(Motion()=="none","direct-landing timeout matches ordinary pose acceptance");
        peer.AwaitingAdminDirectLanding=false;
        Assert(!Select("player",offline.PlayerId.ToString("N")).ContainsKey("target"),"offline player does not get fake live identity");
        Row vesselTarget=(Row)Select("vessel",boat.VesselId.ToString("N"))["target"];
        Row itemTarget=(Row)Select("item",item.ItemId.ToString())["target"];
        var detail=host.RunPanelRpc(new Row{["version"]=1,["entity"]="item",["mode"]="detail",["id"]=item.ItemId.ToString()});
        Assert(detail.TryGetValue("item",out var detailRaw)&&((Row)detailRaw).ContainsKey("target"),"item detail preserves typed target");
        var bubbleMap=Call("list",("action","map"),("kind","bubble"),("offset",0),("limit",50));
        var bubbleTarget=(Row)((List<Row>)bubbleMap["rows"]).First()["target"];
        var reply=Inspect(itemTarget);
        Assert(!reply.ContainsKey("adminMovement"),"items have no player movement state");
        Assert(SimpleJson.GetString(reply,"code","")=="ok"&&SimpleJson.GetString(reply,"frame","")=="vesselBody"&&
            Convert.ToSingle(reply["x"])==1&&Convert.ToSingle(reply["y"])==2&&Convert.ToSingle(reply["z"])==3&&
            Convert.ToInt64(reply["ageMs"])==-1&&SimpleJson.GetString(reply,"ageBasis","")=="unknown","asset body-local pose and honest unknown age");
        Assert((string)((Row)reply["target"])["worldEpoch"]==host.Database.WorldEpoch.ToString()&&
            Convert.ToUInt32(((Row)reply["target"])["revision"])==8,"exact epoch and current revision");
        Assert(SimpleJson.GetString(Inspect(playerTarget),"code","")=="ok"&&SimpleJson.GetString(Inspect(vesselTarget),"code","")=="ok","player/vessel shared resolver");
        Assert(SimpleJson.GetString(Inspect(bubbleTarget),"ageBasis","")=="metadata","bubble metadata not a pretend receipt");
        var wrong=new Row(itemTarget){["worldEpoch"]="1"};
        if(host.Database.WorldEpoch==1)wrong["worldEpoch"]="2";
        Assert(Inspect(wrong).ContainsKey("error"),"foreign world epoch refused");
        wrong=new Row(itemTarget){["lifecycleRevision"]=1};
        Assert(Inspect(wrong).ContainsKey("error"),"stale item incarnation refused");
        wrong=new Row(itemTarget){["actor"]=a.PlayerId.ToString("N")};
        Assert(Inspect(wrong).ContainsKey("error"),"nested actor spoof refused");
        Assert(Inspect(itemTarget,Guid.NewGuid().ToString("N")).ContainsKey("error"),"old run refused");
        Assert(host.Database.LastOperationId==before&&host.Database.DomainRevision==domain&&item.ItemRevision==8,"all inspection reads leave gameplay untouched");
    }

    private static void TestPanelWorkbenchV2Notice(string root)
    {
        Guid world=Guid.NewGuid();
        var cfg=new ServerConfig{WorldId=world.ToString("N"),Port=0,UseRealStarterWorld=false,ShareMods=false};
        var a=IdentityCrypto.GenerateIdentity();var b=IdentityCrypto.GenerateIdentity();
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        uint an=AuthenticateModClient(host,tx,91,a,"Alice",Array.Empty<ModRegistrationRecord>(),out bool reject,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!reject&&an>1,"signed Alice");
        uint bn=AuthenticateModClient(host,tx,92,b,"Bob",Array.Empty<ModRegistrationRecord>(),out reject,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!reject&&bn>1,"signed Bob");
        foreach(uint sid in new uint[]{91,92})SendModWireMsg(host,sid,AdminSupportWire.Hello());
        var logs=new List<string>();host.LogSink=logs.Add;
        ulong before=host.Database.LastOperationId;uint domain=host.Database.DomainRevision;
        int calls=0;
        Row Call(Row req)
        {
            if(calls++>0&&calls%10==0)System.Threading.Thread.Sleep(1050);
            tx.Sent.Clear();
            return host.RunPanelRpc(SimpleJson.ParseObject(SimpleJson.SerializeObject(req)));
        }
        var caps=(List<string>)host.BuildPanelStatusObject("running",0,0,"")["worldAdminCapabilities"];
        Assert(caps.Contains("workbench.notice.v2"),"live notice capability");
        var status=Call(new Row{["version"]=1,["entity"]="workbench",["mode"]="status"});
        string run=(string)status["runId"];
        Row Request(bool all,bool warning,string text,Guid? target=null)
        {
            var req=new Row{["version"]=1,["entity"]="workbench",["mode"]="preview",["action"]="notice",
                ["runId"]=run,["operationId"]=Guid.NewGuid().ToString("N"),["all"]=all,["warning"]=warning,["text"]=text};
            if(target.HasValue)req["targetId"]=target.Value.ToString("N");
            return req;
        }
        Row Confirm(Row intent,Row preview)
        {
            var req=new Row(intent){["mode"]="apply",["fingerprint"]=preview["fingerprint"],["confirm"]=preview["confirmText"]};
            return req;
        }
        AdminSupportWire.Frame[] Frames(uint sid)=>tx.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Select(m=>AdminSupportWire.TryRead(m,out var f)?f:null).Where(f=>f!=null).ToArray();
        int AuditCount()=>((List<Row>)Call(new Row{["version"]=1,["entity"]="workbench",["mode"]="list",["action"]="audit"})["rows"]).Count;
        int oldAudit=AuditCount();
        foreach(var bad in new[]{Request(false,false,"x"),Request(true,true,"x"),Request(true,false,"x",a.PlayerId),
            Request(false,false,"<b>bad</b>",b.PlayerId),Request(false,false,"\n",b.PlayerId),
            Request(false,false,new string('X',65),b.PlayerId)})
            Assert(Call(bad).ContainsKey("error")&&Frames(91).Length==0&&Frames(92).Length==0,"invalid notice neither prepares nor sends");
        const string message="PRIVATE SUPPORT BODY";
        var intent=Request(false,true,message,b.PlayerId);
        var preview=Call(intent);
        Assert(preview.ContainsKey("fingerprint")&&Convert.ToInt32(preview["recipientCount"])==1&&
            (string)preview["targetName"]=="Bob #"+bn&&(string)preview["text"]==message&&
            (string)preview["confirmText"]=="SEND"&&Frames(91).Length==0&&Frames(92).Length==0,"private preview exact recipient and message, no send");
        var apply=Confirm(intent,preview);
        var tampered=new Row(apply){["text"]="tampered"};
        Assert(Call(tampered).ContainsKey("error")&&Frames(92).Length==0,"changed text rejected");
        tampered=new Row(apply){["targetId"]=a.PlayerId.ToString("N")};
        Assert(Call(tampered).ContainsKey("error")&&Frames(91).Length==0,"changed recipient rejected");
        var result=Call(apply);
        Assert(SimpleJson.GetBool(result,"applied",false)&&Frames(92).Single().Type==AdminSupportWire.Kind.Warning&&
            Frames(92).Single().Text=="Server: "+message&&Frames(91).Length==0,"exact private server warning only");
        Assert(SimpleJson.GetBool(Call(apply),"applied",false)&&Frames(92).Length==0,"duplicate receipt no re-send");
        var receipt=Call(new Row{["version"]=1,["entity"]="workbench",["mode"]="operation",["runId"]=run,["operationId"]=intent["operationId"]});
        Assert(SimpleJson.GetBool(receipt,"applied",false)&&!SimpleJson.SerializeObject(receipt).Contains(message),"receipt does not archive text or claim reading");
        // Inspect only the existing technical receipt ledger: submission
        // discarded the prepared body and response text, retaining a hash.
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var ledger=(System.Collections.IDictionary)typeof(WorldServerHost).GetField("_panelWorkbenchOperations",flags).GetValue(host);
        object retained=ledger[Guid.ParseExact((string)intent["operationId"],"N")];
        Assert(retained!=null&&((byte[])retained.GetType().GetField("Payload",flags).GetValue(retained)).Length==32&&
            retained.GetType().GetField("Preview",flags).GetValue(retained)==null&&retained.GetType().GetField("PreparedState",flags).GetValue(retained)==null,
            "after submission only the hashed notice intent and technical result remain");
        var broadcast=Request(true,false,"Announcements");
        preview=Call(broadcast);
        Assert(Convert.ToInt32(preview["recipientCount"])==2,"explicit current broadcast audience");
        host.Sessions.ByNetId[an].AdminSupportReady=false;
        Assert(Call(Confirm(broadcast,preview)).ContainsKey("error")&&Frames(91).Length==0&&Frames(92).Length==0,
            "changed readiness rejects without partial or fallback broadcast");
        host.Sessions.ByNetId[an].AdminSupportReady=true;
        broadcast=Request(true,false,"Announcements");
        preview=Call(broadcast);
        Assert(SimpleJson.GetBool(Call(Confirm(broadcast,preview)),"applied",false)&&Frames(91).Length==1&&Frames(92).Length==1,
            "explicit audience delivered once each");
        Assert(AuditCount()==oldAudit&&!logs.Any(l=>l.Contains(message)||l.Contains("PanelWorkbench"))&&
            host.Database.LastOperationId==before&&host.Database.DomainRevision==domain,
            "notice records only technical in-run receipt, no audit/history, log or gameplay WAL");
    }

    private static void TestPanelWorkbenchV2ExpiredNoticeTick(string root)
    {
        Guid world=Guid.NewGuid();
        var cfg=new ServerConfig{WorldId=world.ToString("N"),Port=0,UseRealStarterWorld=false,ShareMods=false};
        var a=IdentityCrypto.GenerateIdentity();
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        Assert(AuthenticateModClient(host,tx,91,a,"Alice",Array.Empty<ModRegistrationRecord>(),out bool reject,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1)>1&&!reject,
            "signed recipient");
        SendModWireMsg(host,91,AdminSupportWire.Hello());
        host.ExecuteAdminCommand("pause on");
        var status=host.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="status"});
        Guid op=Guid.NewGuid();
        var preview=host.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="preview",["action"]="notice",
            ["runId"]=status["runId"],["operationId"]=op.ToString("N"),["all"]=false,["warning"]=false,["text"]="Expired unsent body",
            ["targetId"]=a.PlayerId.ToString("N")});
        Assert(preview.ContainsKey("fingerprint"),"technical preview exists");
        var flags=System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic;
        var ledger=(System.Collections.IDictionary)typeof(WorldServerHost).GetField("_panelWorkbenchOperations",flags).GetValue(host);
        object retained=ledger[op];var fields=retained.GetType();
        var body=fields.GetField("Preview",flags); var state=fields.GetField("PreparedState",flags);
        Assert(body.GetValue(retained)!=null&&state.GetValue(retained)!=null,"notice body and audience temporarily needed for confirmation");
        // Advancing adjustable logical clock cannot expire a real-time preview.
        // No subsequent local panel RPC is made until the expired memory is checked.
        host.Tick(host.ClockMs+62000);
        Assert(body.GetValue(retained)!=null&&state.GetValue(retained)!=null,"logical time is not preview expiry");
        // Use the real monotonic expiry boundary without a 60-second wall-clock
        // test: place the deadline just behind ClockMs, wait one cleanup interval
        // and run the actual server tick, not Status or a private cleanup helper.
        fields.GetField("ExpiresAt",flags).SetValue(retained,host.ClockMs-1);
        ulong before=host.Database.LastOperationId;
        tx.Sent.Clear();
        System.Threading.Thread.Sleep(1050);
        host.Tick(host.ClockMs+63000);
        Assert(body.GetValue(retained)==null&&state.GetValue(retained)==null,"expired preview body and peer references released by Tick alone");
        Assert(((byte[])fields.GetField("Payload",flags).GetValue(retained)).Length==32&&
            host.Database.LastOperationId==before&&!tx.Sent.Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Any(m=>AdminSupportWire.TryRead(m,out var f)&&(f.Type==AdminSupportWire.Kind.Notice||f.Type==AdminSupportWire.Kind.Warning)),
            "expiry retains only technical digest and never sends or changes WAL");
        var receipt=host.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="operation",["runId"]=status["runId"],["operationId"]=op.ToString("N")});
        Assert(SimpleJson.GetString(receipt,"error","")=="expired","expired operation remains a technical status, never a message archive");
    }

    private static void TestPanelWorkbenchV2MapFreshness(string root)
    {
        Guid world=Guid.NewGuid();
        var cfg=new ServerConfig{WorldId=world.ToString("N"),Port=0,UseRealStarterWorld=true,ShareMods=false};
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        uint first=AuthenticateModClient(host,tx,91,IdentityCrypto.GenerateIdentity(),"First",null,out bool reject);
        Assert(!reject,"first signed local target");
        uint second=AuthenticateModClient(host,tx,92,IdentityCrypto.GenerateIdentity(),"Second",null,out reject);
        Assert(!reject,"second signed local target");
        var shore=host.Database.DefaultSpawnPos;
        SendModWireMsg(host,91,new PlayerStateMsg{NetId=first,Frame=CoordFrame.World,Pos=shore,Rot=Quaternion.identity});
        SendModWireMsg(host,92,new PlayerStateMsg{NetId=second,Frame=CoordFrame.World,Pos=shore,Rot=Quaternion.identity});
        host.Tick(host.ClockMs+8000);
        var bubble=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(first)&&x.MemberNetIds.Contains(second));
        var vessel=host.Database.Vessels.Values.First(v=>bubble.SimulatedBoatIndices.Contains(v.BoatIndex));
        uint leaderSession=host.Sessions.ByNetId[bubble.LeaderNetId].SessionId;
        uint other=bubble.LeaderNetId==first?second:first;
        Row MapVessel()
        {
            var res=host.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="list",["action"]="map",["kind"]="vessel",["offset"]=0,["limit"]=50});
            return ((List<Row>)res["rows"]).Single(x=>(string)x["id"]==vessel.VesselId.ToString("N"));
        }
        Assert(SimpleJson.GetString(MapVessel(),"source","")=="lastKnown","simulated membership without a motion sample is not live");
        // Current direct shore receipt may remain live, but a hull-relative or
        // derived world projection must not inherit that receipt's freshness.
        SendModWireMsg(host,91,new PlayerStateMsg{NetId=first,Frame=CoordFrame.World,Pos=shore,Rot=Quaternion.identity,Tick=host.CurrentLogicMsExternal()});
        var peer=host.Sessions.ByNetId[first];
        Row MapPlayer()
        {
            var res=host.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="list",["action"]="map",["kind"]="player"});
            return ((List<Row>)res["rows"]).Single(x=>Convert.ToUInt32(x["netId"])==first);
        }
        Assert(peer.HasMirrorPose&&peer.MirrorPoseVessel==Guid.Empty&&
            SimpleJson.GetString(MapPlayer(),"source","")=="live","exact recent uncomposed shore pose is live");
        peer.MirrorPoseVessel=vessel.VesselId; // the same receipt is now hull-relative
        Assert(SimpleJson.GetString(MapPlayer(),"source","")=="lastKnown","composed real projection does not inherit local pose freshness");
        peer.MirrorPoseVessel=Guid.Empty;
        var support=host.Database.Players[peer.PlayerId];
        var oldSupport=support.SupportKind; support.SupportKind=SupportAnchorKind.Vessel;
        Assert(SimpleJson.GetString(MapPlayer(),"source","")=="lastKnown","durable vessel support independently prevents false direct receipt");
        support.SupportKind=oldSupport;
        void Far(long tick,float offset)
        {
            var msg=new FarBoatStateMsg{BoatIndex=vessel.BoatIndex,Generation=vessel.Generation,Tick=tick,
                RealPos=vessel.RealPos+new Vector3(offset,0,0),Rot=Quaternion.identity,RealVel=Vector3.zero};
            var writer=new LiteNetLib.Utils.NetDataWriter();msg.Serialize(writer);
            var expected=msg.RealPos;
            host.OnPacketReceived(leaderSession,PeerExt.ChannelFor(msg.Type),LiteNetLib.DeliveryMethod.Unreliable,msg.Type,
                new ArraySegment<byte>(writer.CopyData()));
            Assert(vessel.RealPos==expected,"actual accepted motion witness");
        }
        Far(1,1);
        Assert(SimpleJson.GetString(MapVessel(),"source","")=="lastKnown","stale accepted source tick is not live");
        Far(host.CurrentLogicMsExternal(),1);
        host.Handovers.BeginHandover(vessel.BoatIndex,vessel.VesselId,bubble.BubbleId,bubble.BubbleEpoch,bubble.LeaderNetId,other,host.ClockMs);
        Assert(host.Handovers.HasActiveHandover(vessel.BoatIndex),"handover fixture active");
        Assert(SimpleJson.GetString(MapVessel(),"source","")=="lastKnown","fresh sample during handover cannot be called live");
        var bubbles=host.RunPanelRpc(new Row{["version"]=1,["entity"]="workbench",["mode"]="list",["action"]="map",["kind"]="bubble"});
        var centroid=((List<Row>)bubbles["rows"]).Single(r=>Convert.ToUInt32(r["bubbleId"])==bubble.BubbleId);
        Assert(SimpleJson.GetString(centroid,"source","")=="metadata"&&SimpleJson.GetString(centroid,"ageBasis","")=="metadata",
            "centroid is current grouping metadata, never a sample of physical motion");
    }
}
