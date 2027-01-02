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

    private static void TestAnchorGrantBeforeFirstHullPose(string root)
    {
        var cfg = new ServerConfig
        {
            WorldId = "anchor-grant-before-pose",
            Port = 0,
            RequireScopedAuthorityV1 = true,
            UseRealStarterWorld = false,
            ShareMods = false,
        };
        var wire = new CapturingTransport { CaptureEnvelopePayload = true };
        using (var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg))
        {
            var pos = new Vector3(1500, 8, 1500);
            var boat = host.Database.AddStarterVessel(101, pos);
            boat.PrefabIndex = 90;
            boat.Generation = 2;
            uint deckItemId = host.Database.AllocateItemId();
            host.Database.Items[deckItemId] = new ItemRecord
            {
                ItemId = deckItemId,
                PrefabIndex = 12,
                Placement = ItemPlacementKind.VesselDeck,
                VesselId = boat.VesselId,
                LocalPos = new Vector3(0f, 1f, 0f),
                LocalRot = Quaternion.identity,
            };

            WorldClientSession Join(uint sid)
            {
                var key = ScopedBegin(host, cfg, wire, sid, Vector3.zero, boat);
                ScopedSceneReady(host, key);
                ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, key)));
                return host.Sessions.ById[sid];
            }

            var leader = Join(90);
            var follower = Join(91);

            // Notification form 1 (BubbleAssignMsg) before lease grant: AnchorTransfers[boat] == 0, FencedBoatIndices has boat.
            var preAssign = wire.Sent.Where(p => p.SessionId == 91).Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();
            int preIdx = Array.IndexOf(preAssign.SlavedBoatIndices, boat.BoatIndex);
            Assert(preIdx >= 0 && preAssign.AnchorTransfers != null && preAssign.AnchorTransfers[preIdx] == 0u &&
                preAssign.FencedBoatIndices != null && preAssign.FencedBoatIndices.Contains(boat.BoatIndex),
                "before scoped lease grant, follower BubbleAssign carries AnchorTransfer == 0 and fenced hull");

            // While transfer == 0, outgoing anchor requests MUST be dropped (not routed to leader) and deck items fenced.
            wire.Sent.Clear();
            ScopedSend(host, 91, new AnchorRequestMsg
            {
                BoatIndex = boat.BoatIndex,
                Generation = boat.Generation,
                Frame = CoordFrame.World,
                Rot = Quaternion.identity,
                RequestId = 10,
                Held = true,
            });
            Assert(!wire.Sent.Any(p => p.SessionId == 90 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorRequest),
                "anchor request must be dropped while transfer == 0");

            ScopedSend(host, 91, new ItemRequestMsg
            {
                IsInteraction = true,
                InstanceId = (int)deckItemId,
                PrefabIndex = 12,
                Action = ItemAction.Pickup,
                Frame = CoordFrame.Boat,
                BoatIndex = boat.BoatIndex,
                RequestId = 101,
            });
            Assert(!wire.Sent.Any(p => p.SessionId == 90 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.ItemRequest),
                "deck item request must be blocked while transfer == 0");
            Assert(wire.Sent.Any(p => p.SessionId == 91 && p.Msg is BubbleControlEnvelopeMsg env &&
                DeckFenceWire.TryReadItemRequestRejected(env, out var rej) &&
                rej.RequestId == 101 && rej.Reason == ItemRejectReason.HandoverFence),
                "deck item request receives HandoverFence rejection before grant");

            // Grant lease T (still BEFORE first stamped hull pose).
            wire.Sent.Clear();
            var lease = AcquireScopedLease(host, wire, 90, boat.BoatIndex);
            Assert(lease.Transfer != 0u, "acquired scoped lease must carry non-zero transfer T");

            // Notification form 2 (DeckFenceStateFrame): Fenced == true, AuthorityTransfer == T.
            Assert(wire.Sent.Any(p => p.SessionId == 91 && p.Msg is BubbleControlEnvelopeMsg env &&
                DeckFenceWire.TryReadFenceState(env, out var frame) &&
                frame.BoatIndex == boat.BoatIndex && frame.Generation == boat.Generation &&
                frame.Fenced && frame.AuthorityTransfer == lease.Transfer &&
                p.Method == DeliveryMethod.ReliableOrdered),
                "DeckFenceStateFrame delivers transfer T while keeping item deck fenced");

            // Notification form 1 (BubbleAssignMsg) while still awaiting first stamped pose:
            // joining a third member triggers BubbleAssign with AnchorTransfer == T and FencedBoatIndices still containing boat.
            wire.Sent.Clear();
            var follower2 = Join(92);
            var grantedAssign = wire.Sent.Where(p => p.SessionId == 91).Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();
            int grantedIdx = Array.IndexOf(grantedAssign.SlavedBoatIndices, boat.BoatIndex);
            Assert(grantedIdx >= 0 && grantedAssign.AnchorTransfers != null &&
                grantedAssign.AnchorTransfers[grantedIdx] == lease.Transfer &&
                grantedAssign.FencedBoatIndices != null && grantedAssign.FencedBoatIndices.Contains(boat.BoatIndex),
                "BubbleAssign notification form also delivers transfer T while hull remains fenced awaiting first pose");

            // Anchor control IS routed before first stamped hull pose.
            wire.Sent.Clear();
            ScopedSend(host, 91, new AnchorRequestMsg
            {
                BoatIndex = boat.BoatIndex,
                Generation = boat.Generation,
                Frame = CoordFrame.World,
                Rot = Quaternion.identity,
                RequestId = 11,
                Held = true,
            });
            Assert(wire.Sent.Count(p => p.SessionId == 90 && p.Msg is RelayStampedEnvelopeMsg e &&
                e.InnerMsgType == MsgType.AnchorRequest && e.TrueSenderNetId == follower.NetId) == 1,
                "after grant T, valid anchor control request routes before first stamped hull pose");

            // Stale generation requests are rejected even after grant T.
            wire.Sent.Clear();
            foreach (uint staleGen in new[] { boat.Generation - 1, boat.Generation + 1 })
            {
                ScopedSend(host, 91, new AnchorRequestMsg
                {
                    BoatIndex = boat.BoatIndex,
                    Generation = staleGen,
                    Frame = CoordFrame.World,
                    Rot = Quaternion.identity,
                    RequestId = 12,
                    Held = true,
                });
            }
            Assert(!wire.Sent.Any(p => p.SessionId == 90 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorRequest),
                "stale generation anchor requests must be rejected");

            // Stale writer / stale generation AnchorStateMsg rejected; valid writer T relayed before first pose.
            void SendAnchorState(uint sid, uint bubble, uint epoch, uint senderNetId, uint generation, uint transfer)
            {
                var state = new AnchorStateMsg
                {
                    BoatIndex = boat.BoatIndex,
                    Generation = generation,
                    AuthorityTransfer = transfer,
                    Frame = CoordFrame.World,
                    Rot = Quaternion.identity,
                    Revision = 1,
                    RequesterNetId = follower.NetId,
                    RequestId = 11,
                };
                var bw = new NetDataWriter();
                state.Serialize(bw);
                var env = new RelayStampedEnvelopeMsg
                {
                    BubbleId = bubble,
                    BubbleEpoch = epoch,
                    TrueSenderNetId = senderNetId,
                    InnerMsgType = MsgType.AnchorState,
                    InnerPayload = bw.CopyData(),
                };
                var w = new NetDataWriter();
                env.Serialize(w);
                host.OnPacketReceived(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    MsgType.RelayStampedEnvelope, new ArraySegment<byte>(w.CopyData()));
            }

            wire.Sent.Clear();
            SendAnchorState(90, lease.Bubble, lease.Epoch, leader.NetId, boat.Generation, 0u);
            SendAnchorState(90, lease.Bubble, lease.Epoch, leader.NetId, boat.Generation, lease.Transfer + 1u);
            SendAnchorState(90, lease.Bubble, lease.Epoch, leader.NetId, boat.Generation - 1u, lease.Transfer);
            SendAnchorState(90, lease.Bubble, lease.Epoch + 1u, leader.NetId, boat.Generation, lease.Transfer);
            SendAnchorState(91, lease.Bubble, lease.Epoch, follower.NetId, boat.Generation, lease.Transfer);
            Assert(!wire.Sent.Any(p => p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorState),
                "stale transfer, zero transfer, stale generation, stale epoch and wrong writer must be rejected");

            SendAnchorState(90, lease.Bubble, lease.Epoch, leader.NetId, boat.Generation, lease.Transfer);
            Assert(wire.Sent.Count(p => p.SessionId == 91 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorState) == 1 &&
                wire.Sent.Count(p => p.SessionId == 92 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorState) == 1,
                "current writer T anchor state reaches followers before first stamped hull pose");

            // Deck item custody MUST stay gated before first stamped hull pose.
            wire.Sent.Clear();
            ScopedSend(host, 91, new ItemRequestMsg
            {
                IsInteraction = true,
                InstanceId = (int)deckItemId,
                PrefabIndex = 12,
                Action = ItemAction.Pickup,
                Frame = CoordFrame.Boat,
                BoatIndex = boat.BoatIndex,
                RequestId = 102,
            });
            Assert(!wire.Sent.Any(p => p.SessionId == 90 && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.ItemRequest),
                "deck custody must remain gated until first stamped hull pose");
            Assert(wire.Sent.Any(p => p.SessionId == 91 && p.Msg is BubbleControlEnvelopeMsg env &&
                DeckFenceWire.TryReadItemRequestRejected(env, out var rej) &&
                rej.RequestId == 102 && rej.Reason == ItemRejectReason.HandoverFence),
                "deck item request still rejected with HandoverFence before first stamped hull pose");

            // First stamped hull pose opens the deck fence while keeping the same transfer T.
            wire.Sent.Clear();
            ScopedSend(host, 90, new BoatStateMsg
            {
                BoatIndex = boat.BoatIndex,
                Tick = 1500,
                RealPos = pos,
                Rot = Quaternion.identity,
            }, stamps: new[] { new ScopedPoseStamp(lease) });
            Assert(wire.Sent.Any(p => p.SessionId == 91 && p.Msg is BubbleControlEnvelopeMsg env &&
                DeckFenceWire.TryReadFenceState(env, out var frame) &&
                frame.BoatIndex == boat.BoatIndex && frame.Generation == boat.Generation &&
                !frame.Fenced && frame.AuthorityTransfer == lease.Transfer),
                "first stamped pose clears deck fence with same transfer T");

            wire.Sent.Clear();
            ScopedSend(host, 91, new ItemRequestMsg
            {
                IsInteraction = true,
                InstanceId = (int)deckItemId,
                PrefabIndex = 12,
                Action = ItemAction.Pickup,
                Frame = CoordFrame.Boat,
                BoatIndex = boat.BoatIndex,
                RequestId = 103,
            });
            Assert(wire.Sent.Count(p => p.SessionId == 90 && p.Msg is RelayStampedEnvelopeMsg e &&
                e.InnerMsgType == MsgType.ItemRequest && e.TrueSenderNetId == follower.NetId) == 1,
                "deck custody opens once first stamped hull pose arrives");
        }

        // Normal non-scoped mode: AnchorGrant returns bubble.BoatSetRevision and routes anchor control normally.
        var legacyCfg = new ServerConfig
        {
            WorldId = "anchor-grant-legacy-rev",
            Port = 0,
            ShareMods = false,
            UseRealStarterWorld = false,
            RequireScopedAuthorityV1 = false,
        };
        var legacyTx = new ModApiSmokeTransport();
        using (var legacyHost = new WorldServerHost(Path.Combine(root, legacyCfg.WorldId), legacyTx, legacyCfg))
        {
            var pos = legacyHost.Database.DefaultSpawnPos;
            var vessel = legacyHost.Database.AddStarterVessel(101, pos);
            vessel.PrefabIndex = 90;
            uint JoinLegacy(uint sid)
            {
                uint id = AuthenticateModClient(legacyHost, legacyTx, sid, IdentityCrypto.GenerateIdentity(), "Legacy " + sid, null, out bool denied);
                Assert(!denied && id != 0, "legacy join");
                SendModWireMsg(legacyHost, sid, new PlayerStateMsg { NetId = id, Frame = CoordFrame.World, Pos = pos, Rot = Quaternion.identity });
                return id;
            }
            uint first = JoinLegacy(82), second = JoinLegacy(83);
            legacyHost.StepClustering(legacyHost.ClockMs + 500, true);
            var bubble = legacyHost.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first));
            uint leaderNet = bubble.LeaderNetId;
            uint leaderSid = legacyHost.Sessions.ByNetId[leaderNet].SessionId;
            uint followerNet = leaderNet == first ? second : first;
            uint followerSid = legacyHost.Sessions.ByNetId[followerNet].SessionId;

            var assign = legacyTx.Sent.Where(p => p.SessionId == followerSid).Select(p => p.Msg).OfType<BubbleAssignMsg>().Last();
            var decoded = (BubbleAssignMsg)DecodeScoped(assign);
            int idx = Array.IndexOf(decoded.SlavedBoatIndices, vessel.BoatIndex);
            Assert(idx >= 0 && decoded.AnchorTransfers[idx] == bubble.BoatSetRevision && bubble.BoatSetRevision != 0u,
                "non-scoped BubbleAssign carries normal BoatSetRevision");

            legacyTx.Sent.Clear();
            SendModWireMsg(legacyHost, followerSid, new AnchorRequestMsg
            {
                BoatIndex = vessel.BoatIndex,
                Generation = vessel.Generation,
                Frame = CoordFrame.World,
                Rot = Quaternion.identity,
                RequestId = 21,
                Held = true,
            });
            Assert(legacyTx.Sent.Count(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg e &&
                e.InnerMsgType == MsgType.AnchorRequest && e.TrueSenderNetId == followerNet) == 1,
                "non-scoped anchor request routes immediately without scoped lease");

            void EmitLegacy(uint transfer)
            {
                var st = new AnchorStateMsg
                {
                    BoatIndex = vessel.BoatIndex,
                    Generation = vessel.Generation,
                    AuthorityTransfer = transfer,
                    Frame = CoordFrame.World,
                    Rot = Quaternion.identity,
                    Revision = 4,
                };
                var w = new NetDataWriter();
                Assert(ScopedItemStreams.TryWrite(w, bubble.BubbleId, bubble.BubbleEpoch, leaderNet, st), "legacy anchor envelope");
                legacyHost.OnPacketReceived(leaderSid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                    MsgType.RelayStampedEnvelope, new ArraySegment<byte>(w.Data, 1, w.Length - 1));
            }
            legacyTx.Sent.Clear();
            EmitLegacy(0u);
            EmitLegacy(bubble.BoatSetRevision + 1u);
            Assert(!legacyTx.Sent.Any(p => p.SessionId == followerSid && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorState),
                "non-scoped zero and stale BoatSetRevision anchor states rejected");
            EmitLegacy(bubble.BoatSetRevision);
            Assert(legacyTx.Sent.Count(p => p.SessionId == followerSid && p.Msg is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.AnchorState) == 1,
                "non-scoped current BoatSetRevision anchor state relayed");
        }
    }
}
