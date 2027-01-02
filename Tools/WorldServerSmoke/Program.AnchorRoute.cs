using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void TestLegacyAnchorRoute(string root)
    {
        var cfg=new ServerConfig { WorldId="anchor-route-legacy",Port=0,ShareMods=false,UseRealStarterWorld=false,
            RequireScopedAuthorityV1=false };
        var tx=new ModApiSmokeTransport();
        using var host=new WorldServerHost(Path.Combine(root,cfg.WorldId),tx,cfg);
        var pos=host.Database.DefaultSpawnPos;
        var vessel=host.Database.AddStarterVessel(101,pos); vessel.PrefabIndex=90;
        uint Join(uint sid)
        {
            uint id=AuthenticateModClient(host,tx,sid,IdentityCrypto.GenerateIdentity(),"Anchor "+sid,null,out bool denied);
            Assert(!denied && id!=0,"negotiated non-scoped join");
            SendModWireMsg(host,sid,new PlayerStateMsg { NetId=id,Frame=CoordFrame.World,Pos=pos,Rot=Quaternion.identity });
            return id;
        }
        uint first=Join(80),other=Join(81);
        host.StepClustering(host.ClockMs+500,true);
        var bubble=host.Clusterer.CurrentBubbles.Values.Single(x=>x.MemberNetIds.Contains(first));
        uint sender=bubble.LeaderNetId, sid=host.Sessions.ByNetId[sender].SessionId;
        uint receiver=host.Sessions.ByNetId[sender==first?other:first].SessionId;
        var assign=tx.Sent.Where(p=>p.SessionId==receiver).Select(p=>p.Msg).OfType<BubbleAssignMsg>().Last();
        var projected=(BubbleAssignMsg)DecodeScoped(assign);
        int index=Array.IndexOf(projected.SlavedBoatIndices,vessel.BoatIndex);
        Assert(index>=0 && projected.AnchorTransfers[index]==bubble.BoatSetRevision && bubble.BoatSetRevision!=0,
            "non-scoped follower gets an on-wire hull roster witness even without the optional instrument lane");
        void Emit(uint transfer)
        {
            var anchor=new AnchorStateMsg { BoatIndex=vessel.BoatIndex,Generation=vessel.Generation,AuthorityTransfer=transfer,
                Frame=CoordFrame.World,Rot=Quaternion.identity,Revision=8 };
            var w=new NetDataWriter();
            Assert(ScopedItemStreams.TryWrite(w,bubble.BubbleId,bubble.BubbleEpoch,sender,anchor),"anchor writer");
            host.OnPacketReceived(sid,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,MsgType.RelayStampedEnvelope,
                new ArraySegment<byte>(w.Data,1,w.Length-1));
        }
        int Count() => tx.Sent.Count(p=>p.SessionId==receiver && p.Msg is RelayStampedEnvelopeMsg e &&
            e.InnerMsgType==MsgType.AnchorState && e.TrueSenderNetId==sender);
        tx.Sent.Clear();
        Emit(bubble.BoatSetRevision+1);
        Assert(Count()==0,"stale roster witness rejected");
        Emit(bubble.BoatSetRevision);
        Assert(Count()==1,"current non-scoped producer relayed, not gated on unrelated instrument support");
    }

    private static void TestAnchorRoute(string root)
    {
        var cfg = new ServerConfig { WorldId="anchor-route", Port=0, RequireScopedAuthorityV1=true,
            UseRealStarterWorld=false, ShareMods=false };
        var wire = new CapturingTransport { CaptureEnvelopePayload=true };
        using var host = new WorldServerHost(Path.Combine(root,cfg.WorldId),wire,cfg);
        var pos = new Vector3(1500,8,1500);
        var boat = host.Database.AddStarterVessel(101,pos); boat.PrefabIndex=90;
        boat.Generation=2; // Receiver below deliberately has the preceding manifest installed.
        WorldClientSession Join(uint sid)
        {
            var key=ScopedBegin(host,cfg,wire,sid,Vector3.zero,boat);
            ScopedSceneReady(host,key);
            ScopedSend(host,sid,ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied,ScopedFence(wire,key)));
            return host.Sessions.ById[sid];
        }
        var leader=Join(90);
        var follower=Join(91);
        var lease=AcquireScopedLease(host,wire,90,boat.BoatIndex);
        var grantPosition=wire.Sent.FindLastIndex(p=>p.SessionId==91 && p.Msg is BubbleControlEnvelopeMsg d &&
            DeckFenceWire.TryReadFenceState(d,out var f) && f.BoatIndex==boat.BoatIndex &&
            f.Fenced && f.AuthorityTransfer==lease.Transfer && p.Method==DeliveryMethod.ReliableOrdered);
        var writerGrantPosition=wire.Sent.FindLastIndex(p=>p.SessionId==90 && p.Msg is BubbleControlEnvelopeMsg d &&
            d.SubType==(ushort)ScopedAuthorityOp.LeaseGranted);
        Assert(grantPosition>=0 && writerGrantPosition>grantPosition,
            "anchor grant reaches the follower before writer activation while item deck remains fenced");
        ScopedSend(host,91,new AnchorRequestMsg { BoatIndex=boat.BoatIndex,Generation=boat.Generation,
            Frame=CoordFrame.World,Rot=Quaternion.identity,RequestId=42,Held=false });
        Assert(wire.Sent.Any(p=>p.SessionId==90 && p.Msg is RelayStampedEnvelopeMsg e &&
            e.InnerMsgType==MsgType.AnchorRequest && e.TrueSenderNetId==follower.NetId),
            "real drop request admitted before first stamped boat pose");
        var a = new AnchorStateMsg { BoatIndex=boat.BoatIndex,Generation=boat.Generation,
            Frame=CoordFrame.World,Rot=Quaternion.identity,Revision=8,RequesterNetId=follower.NetId,RequestId=42 };
        byte[] Body(uint transfer)
        {
            a.AuthorityTransfer=transfer;
            var writer=new NetDataWriter();a.Serialize(writer);return writer.CopyData();
        }
        void Send(uint sid,uint bubble,uint epoch,uint sender,uint transfer,DeliveryMethod method)
        {
            var envelope = new RelayStampedEnvelopeMsg { BubbleId=bubble,BubbleEpoch=epoch,TrueSenderNetId=sender,
                InnerMsgType=MsgType.AnchorState,InnerPayload=Body(transfer)};
            var w=new NetDataWriter(); envelope.Serialize(w);
            host.OnPacketReceived(sid,PeerExt.InteractiveChannel,method,MsgType.RelayStampedEnvelope,new ArraySegment<byte>(w.CopyData()));
        }
        bool IsAnchor(INetMessage m)=>m is AnchorStateMsg || m is RelayStampedEnvelopeMsg e && e.InnerMsgType==MsgType.AnchorState;
        wire.Sent.Clear();
        Send(90,lease.Bubble,lease.Epoch,leader.NetId,lease.Transfer,DeliveryMethod.ReliableOrdered);
        var accepted=wire.Sent.Where(p=>p.SessionId==91 && IsAnchor(p.Msg)).ToArray();
        Assert(accepted.Length==1 && accepted[0].Method==DeliveryMethod.ReliableOrdered &&
            accepted[0].Msg is RelayStampedEnvelopeMsg e && e.BubbleId==lease.Bubble && e.BubbleEpoch==lease.Epoch &&
            e.TrueSenderNetId==leader.NetId && e.InnerPayload.SequenceEqual(Body(lease.Transfer)),
            "current reliable pickup receipt reaches the follower once with the ORIGINAL producer and lease");
        // No pose was sent between the real drop and its reliable receipt.
        ScopedSend(host,90,new BoatStateMsg { BoatIndex=boat.BoatIndex, Tick=1200, RealPos=pos,
            Rot=Quaternion.identity }, stamps:new[]{new ScopedPoseStamp(lease)});
        var firstRelay=(RelayStampedEnvelopeMsg)accepted[0].Msg;
        var deferred=(AnchorStateMsg)Protocol.ReadBody(MsgType.AnchorState,new NetDataReader(firstRelay.InnerPayload));
        deferred.RememberOrigin(firstRelay);
        Assert(deferred.RequestId==42 && deferred.MatchesWriter(lease.Bubble,lease.Epoch,leader.NetId,boat.Generation,lease.Transfer) &&
            !deferred.MatchesWriter(lease.Bubble,lease.Epoch+1,leader.NetId,boat.Generation,lease.Transfer) &&
            !deferred.MatchesWriter(lease.Bubble,lease.Epoch,leader.NetId,boat.Generation,lease.Transfer+1),
            "deferred ACK keeps its original route and can apply only to that writer");
        // Exercise the same witness and the actual layout queue used by Shipyard.Defer:
        // future-generation ACK is retained until its manifest, not treated as an invalid route.
        var book=new BoatGenerationBook(); book.Set(boat.BoatIndex,boat.Generation-1);
        // Use the exact decoded ACK from the above actual server relay, not a crafted future state.
        var future=deferred;
        var pending=new BoatGenerationQueue<AnchorStateMsg>();
        Assert(future.MatchesWriterScope(lease.Bubble,lease.Epoch,leader.NetId,lease.Transfer) &&
            !future.MatchesWriter(lease.Bubble,lease.Epoch,leader.NetId,book.Get(boat.BoatIndex),lease.Transfer),
            "ACK before manifest passes writer check but cannot apply against installed old generation");
        pending.Add(boat.BoatIndex,future.Generation,future);
        Assert(pending.TakeReady(book,_=>false).Count==0 && pending.Count==1,"future receipt held for manifest");
        book.Set(boat.BoatIndex,future.Generation);
        Assert(pending.TakeReady(book,_=>true).Count==0 && pending.Count==1,"current manifest still waits for thaw");
        var thaw=pending.TakeReady(book,_=>false).Single();
        Assert(thaw.RequestId==42 && thaw.MatchesWriter(lease.Bubble,lease.Epoch,leader.NetId,book.Get(boat.BoatIndex),lease.Transfer) &&
            !thaw.MatchesWriter(lease.Bubble,lease.Epoch,leader.NetId,book.Get(boat.BoatIndex),lease.Transfer+1),
            "exact queued receipt becomes applicable on thaw, but cannot apply if the writer changed meanwhile");
        wire.Sent.Clear();
        ScopedSend(host,90,a);
        Send(91,lease.Bubble,lease.Epoch,leader.NetId,lease.Transfer,DeliveryMethod.Unreliable);
        Send(90,lease.Bubble,lease.Epoch+1,leader.NetId,lease.Transfer,DeliveryMethod.Unreliable);
        Send(90,lease.Bubble,lease.Epoch,leader.NetId,lease.Transfer+1,DeliveryMethod.Unreliable);
        Assert(!wire.Sent.Any(p=>IsAnchor(p.Msg)), "bare, wrong producer, stale route or same-epoch stale lease cannot be restamped");
        Send(90,lease.Bubble,lease.Epoch,leader.NetId,lease.Transfer,DeliveryMethod.Unreliable);
        Assert(wire.Sent.Count(p=>p.SessionId==91 && p.Method==DeliveryMethod.Unreliable && IsAnchor(p.Msg))==1,
            "current transient sample keeps original delivery");

        // A real hull leaves and returns to the same leader/epoch/generation, but not the same grant.
        var guestBoat=host.Database.AddStarterVessel(102,pos+Vector3.right*35f);
        guestBoat.PrefabIndex=90;
        host.StepClustering(host.ClockMs+500L,true);
        var visit=AcquireScopedLease(host,wire,90,guestBoat.BoatIndex);
        a.BoatIndex=guestBoat.BoatIndex; a.Generation=guestBoat.Generation;
        guestBoat.RealPos=pos+Vector3.right*9000f;
        host.StepClustering(host.ClockMs+20000L,true); host.StepClustering(host.ClockMs+40000L,true);
        Assert(!host.CanPublishScopedVessel(leader,guestBoat.BoatIndex),"visitor hull actually left the bubble");
        guestBoat.RealPos=pos+Vector3.right*35f;
        wire.Sent.Clear();
        host.StepClustering(host.ClockMs+41000L,true);
        var returned=AcquireScopedLease(host,wire,90,guestBoat.BoatIndex);
        Assert(visit.Bubble==returned.Bubble && visit.Epoch==returned.Epoch && visit.Generation==returned.Generation &&
            visit.Transfer!=returned.Transfer,"reacquisition exercised with unchanged producer and hull generation");
        wire.Sent.Clear();
        Send(90,visit.Bubble,visit.Epoch,leader.NetId,visit.Transfer,DeliveryMethod.ReliableOrdered);
        Assert(!wire.Sent.Any(p=>IsAnchor(p.Msg)),"even a previously valid reliable ACK cannot be restamped after A-B-A");
        ScopedSend(host,90,new BoatStateMsg { BoatIndex=guestBoat.BoatIndex,Tick=42100,RealPos=guestBoat.RealPos,
            Rot=Quaternion.identity },stamps:new[]{new ScopedPoseStamp(returned)});
        Assert(wire.Sent.Any(p=>p.SessionId==91 && p.Msg is BubbleControlEnvelopeMsg d &&
            DeckFenceWire.TryReadFenceState(d,out var f) && f.BoatIndex==guestBoat.BoatIndex && !f.Fenced &&
            f.AuthorityTransfer==returned.Transfer),"follower learns its current writer from the reliable deck cut");
        Send(90,returned.Bubble,returned.Epoch,leader.NetId,returned.Transfer,DeliveryMethod.ReliableOrdered);
        Assert(wire.Sent.Count(p=>p.SessionId==91 && IsAnchor(p.Msg))==1,"new reliable baseline admitted for the returned hull");
        wire.Sent.Clear();
        ScopedSend(host,90,ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady,returned));
        Assert(ScopedSent(wire,90,ScopedAuthorityOp.LeaseGranted).Length==1 &&
            !wire.Sent.Any(p=>p.Msg is BubbleControlEnvelopeMsg d && DeckFenceWire.TryReadFenceState(d,out var f) &&
                f.BoatIndex==guestBoat.BoatIndex),
            "repeated Ready acknowledges the exact active lease without another deck transition");
        wire.Sent.Clear();
        var late=Join(92);
        Assert(late.Stage==PeerJoinStage.Playing && wire.Sent.Any(p=>p.SessionId==92 && p.Msg is BubbleControlEnvelopeMsg d &&
            DeckFenceWire.TryReadFenceState(d,out var f) && f.BoatIndex==guestBoat.BoatIndex &&
            !f.Fenced && f.AuthorityTransfer==returned.Transfer),
            "late follower receives the current open cut, without needing a grant retransmission");
        Send(90,returned.Bubble,returned.Epoch,leader.NetId,returned.Transfer,DeliveryMethod.ReliableOrdered);
        Assert(wire.Sent.Count(p=>p.SessionId==92 && IsAnchor(p.Msg))==1,
            "late follower receives the current reliable anchor baseline");

    }
}
