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
        Assert(!Select("player",offline.PlayerId.ToString("N")).ContainsKey("target"),"offline player does not get fake live identity");
        Row vesselTarget=(Row)Select("vessel",boat.VesselId.ToString("N"))["target"];
        Row itemTarget=(Row)Select("item",item.ItemId.ToString())["target"];
        var detail=host.RunPanelRpc(new Row{["version"]=1,["entity"]="item",["mode"]="detail",["id"]=item.ItemId.ToString()});
        Assert(detail.TryGetValue("item",out var detailRaw)&&((Row)detailRaw).ContainsKey("target"),"item detail preserves typed target");
        var bubbleMap=Call("list",("action","map"),("kind","bubble"),("offset",0),("limit",50));
        var bubbleTarget=(Row)((List<Row>)bubbleMap["rows"]).First()["target"];
        var reply=Inspect(itemTarget);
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
}
