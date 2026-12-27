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
    // Private disposable game server and two actual UDP sockets; no live Sailwind scene or user saves.
    private static void TestAdminBodyFlightLabUdp(string root,bool allowNoclip)
    {
        string parent=Path.Combine(root,allowNoclip?"body-lab-noclip":"body-lab-solid");Directory.CreateDirectory(parent);
        int port;using(var chooser=new UdpClient(new IPEndPoint(IPAddress.Loopback,0)))port=((IPEndPoint)chooser.Client.LocalEndPoint).Port;
        using var pilot=NewReturningClient();using var leader=NewReturningClient();
        var clients=new[]{leader,pilot};
        var proof=AdminLabProvision.CreateFresh(parent,pilot.Identity.PlayerId,port,new[]{leader.Identity.PlayerId},allowNoclip);
        var opt=new ServerCliOptions{WorldArg=proof.Directory,BaseDir=parent,LabProvision=proof};
        DedicatedServerApp.ResolveStartupConfig(opt,out var config,out var cdir,out var wdir,out _);
        var startup=PlayableWorldStartup.PrepareDedicated(config,cdir,wdir,true,null);
        using var tx=new LiteNetLibWorldTransport(10,10000);Assert(tx.StartAdminLabLoopback(port,2),"LAB loopback bind");
        using var host=startup.Open(tx,proof);var shore=new Vector3(50,0,25000);
        void Wait(Func<bool> done,string reason)
        {
            try{PumpUntilAll(done,5200,host,clients);}
            catch(Exception e){throw new Exception(reason+" | online="+host.PlayingCount+" pilot disconnect="+pilot.WasDisconnected+
                " leader disconnect="+leader.WasDisconnected+" last="+string.Join(",",clients.SelectMany(c=>c.ReceivedAll).OfType<RejectMsg>().Select(m=>m.Reason.ToString())),e);}
        }
        foreach(var c in clients)
        {
            // This final integrated LAB negotiates the combined CAP1/28 witness;
            // it must enable the existing AWB1 route as well as quarantine.
            c.PendingAdminWorkbench=c.PendingAdminQuarantine=true;
            var p=host.Database.GetOrCreatePlayer(c.Identity.PlayerId,"Shore","npc:auto|scoped");p.SupportKind=SupportAnchorKind.Shore;p.SupportPos=shore;p.HasCompletedInitialSpawn=true;
            c.Connect(port,proof.WorldId,"Shore");Wait(()=>c.Peer?.ConnectionState==ConnectionState.Connected,"connected");
            c.SendHello(proof.WorldId,"Shore",host.Checkpoints.TemplateSha256);
            BubbleControlEnvelopeMsg Event(ScopedAuthorityOp op)=>c.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().LastOrDefault(e=>e.SubType==(ushort)op);
            Wait(()=>c.BootstrapEnds==1&&Event(ScopedAuthorityOp.JoinBegin)!=null,"join begin");
            Assert(ScopedAuthorityWire.TryKey(Event(ScopedAuthorityOp.JoinBegin),out var key),"scoped join key");
            c.Send(new ClientBootstrapReadyMsg{SessionId=key.Session,SceneLoadOk=true,AppliedBaselineTick=key.Tick});
            Wait(()=>c.CatchUpBarriers>=3&&Event(ScopedAuthorityOp.JoinFence)!=null,"join fence");
            Assert(ScopedAuthorityWire.TryFence(Event(ScopedAuthorityOp.JoinFence),out var fence),"read fence");
            c.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,fence));
            Wait(()=>Event(ScopedAuthorityOp.LiveGranted)!=null,"live accepted");
            c.Send(AdminBodyFlightWire.PeerHello());var s=host.Sessions.ByNetId[c.AssignedNetId];
            Wait(()=>s.AdminBodyFlightReceiver,"typed presentation registered");
            Assert(s.SupportsAdminWorkbenchV1&&s.SupportsAdminQuarantine,"CAP1/28 implies common AWB1 in real LAB");
            var standing=new PlayerStateMsg{NetId=s.NetId,Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=shore,Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseEpoch=s.PlayerPoseEpoch,PoseSequence=15};
            Assert(host.UpdatePlayerPoseFromStateExternal(s,standing)==WorldServerHost.PoseResult.Accepted,"stationary synthetic shore sample");
        }
        var s1=host.Sessions.ByNetId[pilot.AssignedNetId];var s2=host.Sessions.ByNetId[leader.AssignedNetId];
        Wait(()=>s1.Routing.BubbleId==s2.Routing.BubbleId&&s2.Routing.IsBubbleLeader,"other sailor retained real physics leadership");
        AdminWorkbenchReply Request(AdminWorkbenchRequest req)
        {
            req.RequestId=Guid.NewGuid();pilot.Send(AdminWorkbenchWire.PackRequest(req));AdminWorkbenchReply result=null;
            Wait(()=>pilot.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>AdminWorkbenchWire.TryReadReply(m,out result)&&result.RequestId==req.RequestId),"typed "+req.Phase+" "+req.ActionId);
            return result;
        }
        var grant=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
        Assert(grant.IsLab&&grant.Role==AdminWorkbenchRole.Operator&&grant.Actions.Contains(AdminBodyFlightWire.Fly)&&
            grant.Actions.Contains(AdminBodyFlightWire.Noclip)==allowNoclip,"explicit LAB-only noclip flag");
        string action=allowNoclip?AdminBodyFlightWire.Noclip:AdminBodyFlightWire.Fly;
        Guid op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        var preview=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,OperationId=op,RunId=grant.RunId,ActionId=action,Payload=AdminBodyFlightWire.Point(shore)});
        Assert(preview.Code==AdminWorkbenchCode.Prepared,"server previews physical flight: "+preview.Message);
        var premature=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,OperationId=op,PreviewId=preview.PreviewId,RunId=grant.RunId,ActionId=action});
        Assert(premature.Code==AdminWorkbenchCode.Conflict&&s1.AdminBodyFlight==null,"a queued market commit cannot be overtaken by Apply");
        op=AdminWorkbenchWire.NewOperationId(grant.RunId);
        preview=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Prepare,OperationId=op,RunId=grant.RunId,ActionId=action,Payload=AdminBodyFlightWire.Point(shore)});
        var wallet=host.Database.Players[s1.PlayerId].Currencies;wallet[0]=100;
        var charge=new WalletDeltaMsg{Seq=1,Delta=new[]{-7,0,0,0}};
        pilot.Peer.Send(Protocol.WriteShared(charge),PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered);
        var marketFence=new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.MarketFence,Payload=op.ToByteArray()};
        pilot.Peer.Send(Protocol.WriteShared(marketFence),PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered);
        Wait(()=>pilot.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>m.SubType==AdminBodyFlightWire.MarketFence&&new Guid(m.Payload)==op),"actual ordered market receipt fence before Apply");
        Assert(wallet[0]==93&&s1.LastWalletDeltaSeq==1,"earlier actual Market debit settled once before flight");
        var applied=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Apply,OperationId=op,PreviewId=preview.PreviewId,RunId=grant.RunId,ActionId=action});
        Assert(applied.Code==AdminWorkbenchCode.Applied&&AdminBodyFlightWire.TryGrant(applied.Payload,out _,out _,out _,out var n)&&n==allowNoclip,"operator obtained requested body mode over authenticated UDP");
        var f=s1.AdminBodyFlight;Assert(f!=null,"session owns flight");
        var pose=new PlayerStateMsg{NetId=s1.NetId,Frame=CoordFrame.World,BoatIndex=AdminBodyFlightWire.ProjectionMarker,Pos=shore+Vector3.up,
            Rot=Quaternion.identity,HeadRot=Quaternion.identity,PoseSequence=16,PoseEpoch=f.Serial};
        // Use the same negotiated player pose lane as the real client (native rescue may wrap it).
        Guid netBefore=s1.MirrorSessionStamp;
        if(s1.NativeRescue==null)PeerExt.Send(pilot.Peer,pose,DeliveryMethod.Unreliable);
        else PeerExt.Send(pilot.Peer,NativeRescueWire.Sample(host.Database.WorldEpoch,s1.NativeRescue.AppliedOperation,16,pose),DeliveryMethod.Unreliable);
        Wait(()=>leader.ReceivedAll.OfType<PlayerStateMsg>().Any(m=>m.NetId==s1.NetId&&AdminBodyFlightWire.Projected(m)&&m.Pos==pose.Pos),
            "other actual UDP peer received the airborne character pose");
        Assert(host.Database.Players[s1.PlayerId].SupportPos==shore&&s1.Routing.RealPos==shore,"LAB does not save flight coordinates");
        pilot.Send(AdminBodyFlightWire.End(op,s1.SessionId,s1.PlayerPoseEpoch));Wait(()=>s1.AdminBodyFlight==null,"exact return confirmed by server");
        Wait(()=>pilot.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>m.SubType==AdminBodyFlightWire.Released&&AdminBodyFlightWire.IsRelease(m.Payload,op,s1.SessionId,s1.PlayerPoseEpoch)),"exact return ACK arrived before allowing controls");
        pilot.Peer.Send(Protocol.WriteShared(new WalletDeltaMsg{Seq=2,Delta=new[]{-3,0,0,0}}),PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered);
        Wait(()=>wallet[0]==90&&s1.LastWalletDeltaSeq==2,"first real Market debit after release acknowledgment is not swallowed");
        Assert(s1.MirrorSessionStamp==netBefore&&s1.Routing.RealPos==shore&&!s1.Routing.IsBubbleLeader,"same grounded session after return");
    }
}
