using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Server;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Real authenticated loopback transport and synthetic native acknowledgements.
    // This verifies the server boundary, not visual weather or Unity physics.
    private static void TestAdminWeatherAckUdp(string root)
    {
        string parent=Path.Combine(root,"weather-v2-lab"); Directory.CreateDirectory(parent);
        int port; using(var chooser=new UdpClient(new IPEndPoint(IPAddress.Loopback,0)))port=((IPEndPoint)chooser.Client.LocalEndPoint).Port;
        using var pilot=NewReturningClient(); using var leader=NewReturningClient();
        var clients=new[]{leader,pilot};
        var proof=AdminLabProvision.CreateFresh(parent,pilot.Identity.PlayerId,port,new[]{leader.Identity.PlayerId});
        var opt=new ServerCliOptions{WorldArg=proof.Directory,BaseDir=parent,LabProvision=proof};
        DedicatedServerApp.ResolveStartupConfig(opt,out var config,out var cdir,out var wdir,out _);
        var startup=PlayableWorldStartup.PrepareDedicated(config,cdir,wdir,true,null);
        using var tx=new LiteNetLibWorldTransport(10,10000);
        Assert(tx.StartAdminLabLoopback(port,2),"weather LAB loopback bind");
        using var host=startup.Open(tx,proof); var shore=new Vector3(50,0,25000);
        void Wait(Func<bool> done,string reason)
        {
            try { PumpUntilAll(done,5200,host,clients); }
            catch(Exception e) { throw new Exception(reason+" | online="+host.PlayingCount,e); }
        }
        foreach(var c in clients)
        {
            c.PendingAdminWorkbench=c.PendingAdminQuarantine=true;
            var p=host.Database.GetOrCreatePlayer(c.Identity.PlayerId,"Shore","npc:auto|scoped");
            p.SupportKind=SupportAnchorKind.Shore; p.SupportPos=shore; p.HasCompletedInitialSpawn=true;
            c.Connect(port,proof.WorldId,"Shore"); Wait(()=>c.Peer?.ConnectionState==ConnectionState.Connected,"connected");
            c.SendHello(proof.WorldId,"Shore",host.Checkpoints.TemplateSha256);
            BubbleControlEnvelopeMsg Event(ScopedAuthorityOp op)=>c.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().LastOrDefault(e=>e.SubType==(ushort)op);
            Wait(()=>c.BootstrapEnds==1&&Event(ScopedAuthorityOp.JoinBegin)!=null,"join begin");
            Assert(ScopedAuthorityWire.TryKey(Event(ScopedAuthorityOp.JoinBegin),out var key),"scoped join key");
            c.Send(new ClientBootstrapReadyMsg{SessionId=key.Session,SceneLoadOk=true,AppliedBaselineTick=key.Tick});
            Wait(()=>c.CatchUpBarriers>=3&&Event(ScopedAuthorityOp.JoinFence)!=null,"join fence");
            Assert(ScopedAuthorityWire.TryFence(Event(ScopedAuthorityOp.JoinFence),out var fence),"read fence");
            c.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,fence));
            Wait(()=>Event(ScopedAuthorityOp.LiveGranted)!=null,"live accepted");
            var s=host.Sessions.ByNetId[c.AssignedNetId];
            var standing=new PlayerStateMsg {NetId=s.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,
                Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseEpoch=s.PlayerPoseEpoch,PoseSequence=15};
            Assert(host.UpdatePlayerPoseFromStateExternal(s,standing)==WorldServerHost.PoseResult.Accepted,"stationary synthetic shore sample");
        }
        var a=host.Sessions.ByNetId[pilot.AssignedNetId]; var b=host.Sessions.ByNetId[leader.AssignedNetId];
        Wait(()=>a.Routing.BubbleId==b.Routing.BubbleId&&b.Routing.IsBubbleLeader,"other sailor retained leadership");
        AdminWorkbenchReply Request(AdminWorkbenchRequest req)
        {
            req.RequestId=Guid.NewGuid();pilot.Send(AdminWorkbenchWire.PackRequest(req));AdminWorkbenchReply result=null;
            Wait(()=>pilot.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>AdminWorkbenchWire.TryReadReply(m,out result)&&result.RequestId==req.RequestId),"typed "+req.Phase+" "+req.ActionId);
            return result;
        }
        var grant=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        Assert(grant.IsLab&&grant.Actions.Contains(AdminWeatherWire.VerifiedStorm),"verified storm only discovered in LAB");
        var currentScope=new AdminWeatherScope(a.Routing.BubbleId,a.Routing.BubbleEpoch,b.NetId);
        AdminWorkbenchRequest Intent(AdminWorkbenchPhase phase,Guid op,Guid preview=default,AdminWeatherScope expected=default)=>
            new AdminWorkbenchRequest{Phase=phase,RunId=grant.RunId,OperationId=op,PreviewId=preview,ActionId=AdminWeatherWire.VerifiedStorm,
                Payload=phase==AdminWorkbenchPhase.Prepare?AdminWeatherWire.Intent(expected.Valid?expected:currentScope):Array.Empty<byte>()};
        Guid denied=AdminWorkbenchWire.NewOperationId(grant.RunId);
        Assert(Request(Intent(AdminWorkbenchPhase.Prepare,denied)).Code!=AdminWorkbenchCode.Prepared,"old leader cannot get a new directive");
        leader.Send(AdminWeatherWire.Hello()); pilot.Send(AdminWeatherWire.Hello());
        Wait(()=>a.AdminWeatherReceiver&&b.AdminWeatherReceiver,"both authenticated peer offers");
        // Known incompatible weather mod is explicitly fenced.
        var old=b.ModFeatures;b.ModFeatures |= ModFeatures.Climate;
        Assert(Request(Intent(AdminWorkbenchPhase.Prepare,AdminWorkbenchWire.NewOperationId(grant.RunId))).Code!=AdminWorkbenchCode.Prepared,
            "known climate writer cannot receive vanilla test storm");
        b.ModFeatures=old & ~(ModFeatures.BetterStorm|ModFeatures.RandomEncounters|ModFeatures.Climate);
        var oldScope=new AdminWeatherScope(currentScope.Bubble,currentScope.Epoch+1,currentScope.Leader);
        Assert(Request(Intent(AdminWorkbenchPhase.Prepare,AdminWorkbenchWire.NewOperationId(grant.RunId),expected:oldScope)).Code==AdminWorkbenchCode.Conflict,
            "a stale displayed scope cannot silently prepare a storm in the current bubble");
        Assert(!leader.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>m.SubType==AdminWeatherWire.DirectiveSubtype),
            "stale scope prepare caused no native request");
        Guid op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var pr=Request(Intent(AdminWorkbenchPhase.Prepare,op));
        Assert(pr.Code==AdminWorkbenchCode.Prepared,"qualified leader preview: "+pr.Message);
        var apply=Intent(AdminWorkbenchPhase.Apply,op,pr.PreviewId);
        Assert(Request(apply).Code==AdminWorkbenchCode.Pending,"server records only request until later native acknowledgement");
        WorldAdminEnvelopeMsg Native()=>leader.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().LastOrDefault(m=>m.SubType==AdminWeatherWire.DirectiveSubtype);
        Wait(()=>Native()!=null,"actual UDP directive arrived");
        Assert(AdminWeatherWire.TryDirective(Native().Payload,out Guid nonce,out uint bubble,out uint epoch,out _,out var pos)&&
            bubble==b.Routing.BubbleId&&epoch==b.Routing.BubbleEpoch&&pos==shore,"directive current scope and position");
        Assert(!pilot.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>m.SubType==AdminWeatherWire.DirectiveSubtype),
            "directive only sent to current leader");
        pilot.Send(AdminWeatherWire.Acknowledge(nonce,AdminWeatherWire.Observed));
        leader.Send(AdminWeatherWire.Acknowledge(Guid.NewGuid(),AdminWeatherWire.Observed));
        Assert(Request(Intent(AdminWorkbenchPhase.Status,op)).Code==AdminWorkbenchCode.Pending,"wrong sender or nonce cannot finalize");
        leader.Send(AdminWeatherWire.Acknowledge(nonce,AdminWeatherWire.Observed));
        AdminWorkbenchReply status=null;
        Wait(()=>
        {
            // The ACK and subsequent status are on different peer links.
            // Avoid repeatedly querying the workbench rate limiter: wait for the
            // server's bounded in-flight collection to clear first.
            var f=typeof(WorldServerHost).GetField("_adminStormInFlight",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
            return ((System.Collections.IDictionary)f.GetValue(host)).Count==0;
        },"correct leader ACK retired pending native command");
        status=Request(Intent(AdminWorkbenchPhase.Status,op));
        Assert(status.Code==AdminWorkbenchCode.Applied&&status.Message.Contains("not independently confirmed"),
            "authoritative native ACK resolves AWB receipt, not guest rendering");
        Assert(Request(apply).Code==AdminWorkbenchCode.Applied &&
            leader.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Count(m=>m.SubType==AdminWeatherWire.DirectiveSubtype)==1,
            "duplicate Apply returns same receipt and does not issue another native effect");
        long window=host.ClockMs+1100; Wait(()=>host.ClockMs>=window,"fresh workbench budget window");
        Guid windOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        AdminWorkbenchRequest Wind(AdminWorkbenchPhase phase,Guid preview=default,byte[] payload=null) =>
            new AdminWorkbenchRequest{Phase=phase,RunId=grant.RunId,OperationId=windOp,PreviewId=preview,
                ActionId=AdminWeatherWire.WindSeed,Payload=phase==AdminWorkbenchPhase.Prepare?
                    AdminWeatherWire.Intent(currentScope,payload?[0]??0):Array.Empty<byte>()};
        Assert(Request(Wind(AdminWorkbenchPhase.Prepare,payload:new byte[]{3})).Code==AdminWorkbenchCode.Invalid,
            "arbitrary wind preset rejected before any native work");
        var windPreview=Request(Wind(AdminWorkbenchPhase.Prepare,payload:new byte[]{2}));
        Assert(windPreview.Code==AdminWorkbenchCode.Prepared,"fixed qualified wind seed is previewed");
        Assert(Request(Wind(AdminWorkbenchPhase.Apply,windPreview.PreviewId)).Code==AdminWorkbenchCode.Pending,
            "one-shot wind still requires native observation");
        Wait(()=>leader.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Count(m=>m.SubType==AdminWeatherWire.DirectiveSubtype)==2,"wind directive arrived");
        Assert(AdminWeatherWire.TryDirective(Native().Payload,out Guid windNonce,out _,out _,out _,out var seed,out byte kind) &&
            kind==AdminWeatherWire.WindDirective&&seed==new Vector3(12,0,0),"bounded seed and kind on wire");
        // Late old-operation ACK is never a receipt for the distinct wind seed.
        leader.Send(AdminWeatherWire.Acknowledge(nonce,AdminWeatherWire.Observed));
        Assert(Request(Wind(AdminWorkbenchPhase.Status)).Code==AdminWorkbenchCode.Pending,"old storm ACK cannot confirm wind");
        leader.Send(AdminWeatherWire.Acknowledge(windNonce,AdminWeatherWire.Uncertain));
        Wait(()=>
        {
            var f=typeof(WorldServerHost).GetField("_adminStormInFlight",System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance);
            return ((System.Collections.IDictionary)f.GetValue(host)).Count==0;
        },"wind native command retired");
        Assert(Request(Wind(AdminWorkbenchPhase.Status)).Code==AdminWorkbenchCode.Unknown,"unobserved wind never declared applied");
        windOp=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var timedPreview=Request(Wind(AdminWorkbenchPhase.Prepare,payload:new byte[]{1}));
        Assert(timedPreview.Code==AdminWorkbenchCode.Prepared,"first seed is available");
        Assert(Request(Wind(AdminWorkbenchPhase.Apply,timedPreview.PreviewId)).Code==AdminWorkbenchCode.Pending,"new seed sent, no auto retry");
        Wait(()=>leader.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Count(m=>m.SubType==AdminWeatherWire.DirectiveSubtype)==3,"third native directive arrived");
        Assert(AdminWeatherWire.TryDirective(Native().Payload,out Guid timedNonce,out _,out _,out _,out seed,out kind) &&
            seed==new Vector3(6,0,0)&&kind==AdminWeatherWire.WindDirective,"first seed exactly bounded");
        // Advance only the deadline check in this test, not the shared world clock.
        typeof(WorldServerHost).GetMethod("TickAdminStormDirectives",
            System.Reflection.BindingFlags.NonPublic|System.Reflection.BindingFlags.Instance)
            .Invoke(host,new object[]{host.ClockMs+AdminWeatherWire.TimeoutMs+1L});
        leader.Send(AdminWeatherWire.Acknowledge(timedNonce,AdminWeatherWire.Observed));
        Assert(Request(Wind(AdminWorkbenchPhase.Status)).Code==AdminWorkbenchCode.Unknown,
            "timeout resolves existing receipt and a later ACK cannot claim success");
    }
}