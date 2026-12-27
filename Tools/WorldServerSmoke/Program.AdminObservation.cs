using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminObservationReadOnly(string tempRoot)
    {
        var config=new ServerConfig{WorldId="admin-observe-map",Port=0,UseRealStarterWorld=false,ShareMods=false};
        var adminIdentity=IdentityCrypto.GenerateIdentity();var guestIdentity=IdentityCrypto.GenerateIdentity();
        config.AdminIds.Add(adminIdentity.PlayerId.ToString("N"));
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(tempRoot,config.WorldId),transport,config);
        var pos=EconomyEngine.MerchantAnchor(0);
        var admin=host.Database.GetOrCreatePlayer(adminIdentity.PlayerId,"Observer","");admin.SupportKind=SupportAnchorKind.Shore;admin.SupportPos=pos;
        var guest=host.Database.GetOrCreatePlayer(guestIdentity.PlayerId,"Guest","");guest.SupportKind=SupportAnchorKind.Shore;guest.SupportPos=pos;
        for(int i=0;i<30;i++)host.Database.AddStarterVessel(10,pos+new Vector3(i*3,0,0));
        var hidden=host.Database.Vessels.Values.Last();hidden.StorageKind=2;
        uint adminNet=AuthenticateModClient(host,transport,91,adminIdentity,"Observer",Array.Empty<ModRegistrationRecord>(),out bool rejected,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!rejected&&adminNet>1,"admin connected");
        uint guestNet=AuthenticateModClient(host,transport,92,guestIdentity,"Guest",Array.Empty<ModRegistrationRecord>(),out rejected,
            coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(!rejected&&guestNet>1,"guest connected");
        var adminSession=host.Sessions.ByNetId[adminNet];var guestSession=host.Sessions.ByNetId[guestNet];
        Assert(adminSession.SupportsAdminWorkbenchV1&&guestSession.SupportsAdminWorkbenchV1,"both peers negotiated workbench, only operator is privileged");
        long op=unchecked((long)host.Database.LastOperationId);uint rev=host.Database.DomainRevision;
        uint bubble=adminSession.Routing.BubbleId,epoch=adminSession.Routing.BubbleEpoch;
        var original=admin.SupportPos;
        var sceneBefore=host.Clusterer.CurrentBubbles.ToDictionary(p=>p.Key,p=> (p.Value.BubbleEpoch,p.Value.LeaderNetId,p.Value.SimulatedBoatIndices.ToArray()));
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="",Guid run=default,byte[] payload=null)
        {
            transport.Sent.Clear();
            var req=new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=run,Payload=payload??Array.Empty<byte>()};
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(req));
            var packet=transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>().Single(m=>m.SubType==AdminWorkbenchWire.ReplySubtype);
            Assert(AdminWorkbenchWire.TryReadReply(packet,out var reply)&&reply.RequestId==req.RequestId,"typed correlated response");
            Assert(!transport.Sent.Any(p=>p.SessionId!=sid),"private observation reply never broadcast to others");
            return reply;
        }
        var denied=Request(92,AdminWorkbenchPhase.Discover);
        Assert(denied.Code==AdminWorkbenchCode.Denied&&denied.Actions.Length==0,"ordinary peer receives no grant");
        var grant=Request(91,AdminWorkbenchPhase.Discover);
        Assert(grant.Code==AdminWorkbenchCode.Ok&&grant.Actions.Contains("observe.map")&&grant.Actions.Contains("observe.inspect")&&grant.Actions.Contains("observe.camera"),"registered real observation capabilities");
        Assert(grant.Actions.Contains("inspect.target"),"current-state inspector capability is advertised");
        Assert(Request(92,AdminWorkbenchPhase.Query,"observe.map",grant.RunId,AdminObservationWire.EncodeQuery(new AdminObservationQuery{Kind=AdminObservationKind.Player})).Code==AdminWorkbenchCode.Denied,"guessed run and action don't authorize guest");
        AdminObservationMap Page(AdminObservationKind kind,ushort page=0)
        {
            var reply=Request(91,AdminWorkbenchPhase.Query,"observe.map",grant.RunId,AdminObservationWire.EncodeQuery(new AdminObservationQuery{Kind=kind,Page=page}));
            Assert(reply.Code==AdminWorkbenchCode.Ok,"page reply: "+reply.Code+" "+reply.Message);
            Assert(AdminObservationWire.TryReadMap(reply.Payload,out var result),"bounded typed map");return result;
        }
        var players=Page(AdminObservationKind.Player);
        Assert(players.Entries.Any(e=>e.Id==adminIdentity.PlayerId&&e.NetId==adminNet)&&players.Entries.Any(e=>e.Id==guestIdentity.PlayerId&&e.NetId==guestNet),"players derive from authenticated live session registry");
        var vessels=Page(AdminObservationKind.Vessel);
        Assert(vessels.More&&vessels.Entries.Length==AdminObservationWire.MaxEntries,"map page bounded");
        var next=Page(AdminObservationKind.Vessel,1);
        Assert(next.Entries.Length>0&&!vessels.Entries.Select(e=>e.Id).Intersect(next.Entries.Select(e=>e.Id)).Any(),"stable distinct vessel pages");
        Assert(!vessels.Entries.Concat(next.Entries).Any(e=>e.Id==hidden.VesselId),"stored vessels are not active observation targets");
        var target=vessels.Entries[0];
        var inspected=Request(91,AdminWorkbenchPhase.Query,"observe.inspect",grant.RunId,AdminObservationWire.EncodeTarget(target));
        Assert(inspected.Code==AdminWorkbenchCode.Ok&&AdminObservationWire.TryReadMap(inspected.Payload,out var detail)&&detail.Entries.Single().Id==target.Id,"exact vessel identity inspected");
        target.Generation++;
        Assert(Request(91,AdminWorkbenchPhase.Query,"observe.inspect",grant.RunId,AdminObservationWire.EncodeTarget(target)).Code==AdminWorkbenchCode.Conflict,"stale vessel generation rejected");
        var person=players.Entries.First(e=>e.NetId==guestNet);person.Id=Guid.NewGuid();
        Assert(Request(91,AdminWorkbenchPhase.Query,"observe.inspect",grant.RunId,AdminObservationWire.EncodeTarget(person)).Code==AdminWorkbenchCode.Conflict,"reused net ID cannot select another identity");
        Assert(Request(91,AdminWorkbenchPhase.Query,"observe.camera",grant.RunId,new byte[]{1}).Code==AdminWorkbenchCode.Invalid,"camera capability rejects action payload");
        Assert(Request(91,AdminWorkbenchPhase.Query,"observe.camera",grant.RunId).Code==AdminWorkbenchCode.Ok,"camera capability is read-only");
        var bubbles=Page(AdminObservationKind.Bubble);
        Assert(bubbles.Entries.All(e=>e.Kind==AdminObservationKind.Bubble&&e.BubbleId!=0),"snapshot only descriptions, not an assignment");
        Assert(op==unchecked((long)host.Database.LastOperationId)&&rev==host.Database.DomainRevision&&admin.SupportPos==original,"observation never updates persistent player/world or operation ledger");
        Assert(adminSession.Routing.BubbleId==bubble&&adminSession.Routing.BubbleEpoch==epoch&&host.Clusterer.CurrentBubbles.Count==sceneBefore.Count&&
            host.Clusterer.CurrentBubbles.All(p=>sceneBefore.TryGetValue(p.Key,out var before)&&p.Value.BubbleEpoch==before.BubbleEpoch&&p.Value.LeaderNetId==before.LeaderNetId&&p.Value.SimulatedBoatIndices.SequenceEqual(before.Item3)),"no bubble, leader or simulation changes");
    }
}
