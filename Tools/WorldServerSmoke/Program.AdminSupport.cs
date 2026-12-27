using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestAdminSupportPeerAndNotice(string root)
    {
        var cfg = new ServerConfig { WorldId="admin-support", Port=0, ShareMods=false, UseRealStarterWorld=false };
        var ai=IdentityCrypto.GenerateIdentity(); var gi=IdentityCrypto.GenerateIdentity(); var ti=IdentityCrypto.GenerateIdentity();
        cfg.AdminIds.Add(ai.PlayerId.ToString("N"));
        var transport=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),transport,cfg);
        uint a=AuthenticateModClient(host,transport,91,ai,"Admin",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        uint g=AuthenticateModClient(host,transport,92,gi,"Guest",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        uint t=AuthenticateModClient(host,transport,93,ti,"Third",Array.Empty<ModRegistrationRecord>(),out _,coreFeatures:HelloExtClientFeatures.CargoStorageAge,configureSignedHello:(hello,ack)=>hello.AdminWorkbenchV1=ack.AdminWorkbenchV1);
        Assert(a>1 && g>1 && t>1,"support test peers authenticated");
        void Peer(uint sid, AdminSupportWire.Kind kind, Guid token=default)
        {
            var sess=host.Sessions.ByNetId.Values.Single(p=>p.SessionId==sid); sess.NextAdminSupportAt=0;
            transport.Sent.Clear();
            SendModWireMsg(host,sid,AdminSupportWire.Pack(kind,token,""));
        }
        AdminSupportWire.Frame[] Frames(uint sid) => transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Select(m=>AdminSupportWire.TryRead(m,out var f)?f:null).Where(f=>f!=null).ToArray();
        foreach(uint sid in new uint[]{91,92,93})
        {
            transport.Sent.Clear();
            SendModWireMsg(host,sid,AdminSupportWire.Hello());
            Assert(Frames(sid).Any(f=>f.Type==AdminSupportWire.Kind.Ready),"support hello acknowledged privately");
        }
        Peer(92,AdminSupportWire.Kind.Help);
        Assert(Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.HelpOpen)
            && Frames(91).Any(f=>f.Type==AdminSupportWire.Kind.Result)
            && Frames(93).Length==0,"help alert only to operator and requesting peer");
        Peer(92,AdminSupportWire.Kind.CancelHelp);
        Assert(Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.HelpClosed) && Frames(93).Length==0,"cancel own help only");
        AdminWorkbenchReply Request(uint sid,AdminWorkbenchPhase phase,string action="", Guid run=default,Guid op=default,Guid preview=default,byte[] payload=null)
        {
            transport.Sent.Clear();
            SendModWireMsg(host,sid,AdminWorkbenchWire.PackRequest(new AdminWorkbenchRequest{RequestId=Guid.NewGuid(),Phase=phase,ActionId=action,RunId=run,OperationId=op,PreviewId=preview,Payload=payload??Array.Empty<byte>()}));
            return transport.Sent.Where(p=>p.SessionId==sid).Select(p=>p.Msg).OfType<WorldAdminEnvelopeMsg>()
                .Where(m=>m.SubType==AdminWorkbenchWire.ReplySubtype).Select(m=>AdminWorkbenchWire.TryReadReply(m,out var r)?r:null).Single();
        }
        Assert(Request(92,AdminWorkbenchPhase.Discover).Code==AdminWorkbenchCode.Denied,"guest support negotiation is not admin permission");
        var grant=Request(91,AdminWorkbenchPhase.Discover);
        var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var intent=AdminSupportWire.Notice(gi.PlayerId,"Ready to help",false,false);
        var prepared=Request(91,AdminWorkbenchPhase.Prepare,"support.notice",grant.RunId,op,payload:intent);
        Assert(prepared.Code==AdminWorkbenchCode.Prepared && Frames(92).Length==0,"private notice preview no delivery");
        var applied=Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,op,prepared.PreviewId);
        Assert(applied.Code==AdminWorkbenchCode.Applied && Frames(92).Any(f=>f.Type==AdminSupportWire.Kind.Notice && f.Text.Contains("Ready to help"))
            && Frames(93).Length==0,"private notice delivered to exact recipient only");
        Assert(Request(91,AdminWorkbenchPhase.Apply,"support.notice",grant.RunId,op,prepared.PreviewId).Code==AdminWorkbenchCode.Applied && Frames(92).Length==0,"retry does not repeat notice");
        var malformed=AdminSupportWire.Pack(AdminSupportWire.Kind.Notice,Guid.Empty,"x"); malformed.Payload=malformed.Payload.Concat(new byte[]{1}).ToArray();
        Assert(!AdminSupportWire.TryRead(malformed,out _),"strict bounded codec");
    }
}

