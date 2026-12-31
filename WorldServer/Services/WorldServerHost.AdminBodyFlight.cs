using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Explicit privilege for this disposable run only. Never inferred from friendship, address or an old save.
        partial void ResolveBodyLabNoclipOwner(ref Guid owner);
        private Guid AdminLabNoclipOwner {get{Guid o=Guid.Empty;ResolveBodyLabNoclipOwner(ref o);return o;}}
        private readonly HashSet<WorldClientSession> _flyingAdminBodies=new HashSet<WorldClientSession>();
        private sealed class BodyPreview
        {
            internal Guid Player; internal uint Session,Bubble,Epoch,Pose;
            internal Vector3 Anchor; internal string Action;
        }
        partial void RegisterAdminBodyFlight(AdminWorkbenchRegistry registry)
        {
            if(!AdminLabFence.IsLab(Database))
            {
                registry.AddWrite(AdminFreeBodyFlightWire.Fly,false,PrepareFreeBodyFlight,ApplyFreeBodyFlight,minRole:AdminWorkbenchRole.Operator,receiptOnly:true);
                registry.AddWrite(AdminFreeBodyFlightWire.Noclip,false,PrepareFreeBodyFlight,ApplyFreeBodyFlight,minRole:AdminWorkbenchRole.Operator,receiptOnly:true);
            }
            registry.AddWrite(AdminBodyFlightWire.Fly,true,PrepareBodyFlight,ApplyBodyFlight,minRole:AdminWorkbenchRole.Tester);
            registry.AddWrite(AdminBodyFlightWire.Yield,true,PrepareBodyFlight,ApplyBodyFlight,minRole:AdminWorkbenchRole.Operator);
            if(AdminLabNoclipOwner!=Guid.Empty)
                registry.AddWrite(AdminBodyFlightWire.Noclip,true,PrepareBodyFlight,ApplyBodyFlight,minRole:AdminWorkbenchRole.Operator);
        }

        // Two narrow transport controls. A guest may advertise its OWN renderer and a revoked actor
        // may release only its own exact lease. Neither route can start, renew or mutate a flight.
        private bool ConsumeBodyControl(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(req.RunId!=AdminBodyFlightWire.Family||req.Phase!=AdminWorkbenchPhase.Query)return false;
            if(req.ActionId==AdminBodyFlightWire.Peer)
            { if(req.Payload.Length==0)s.AdminBodyFlightReceiver=true;return true; }
            return false;
        }

        // Small, separately bounded exact cleanup route, independent of workbench discovery/mutation budgets.
        // May acknowledge a retransmit even after the active lease was cleared. A newer active lease always wins.
        internal void AuthorizeBodyControl(WorldClientSession s,WorldAdminEnvelopeMsg msg)
        {
            if(s==null||!s.SupportsAdminWorkbenchV1||!s.AdminBodyFlightReceiver||s.Stage!=PeerJoinStage.Playing||
                !_sessionsById.TryGetValue(s.SessionId,out var current)||!ReferenceEquals(current,s))return;
            long now=ClockMs;
            if(msg.SubType==AdminBodyFlightWire.MarketFence)
            {
                if(s.AdminBodyFlight!=null||s.AdminBodyPreviewOp==Guid.Empty||now>s.AdminBodyPreviewUntil||
                    msg.Payload?.Length!=16||new Guid(msg.Payload)!=s.AdminBodyPreviewOp||now<s.AdminBodyControlNext)return;
                s.AdminBodyDrainedMarketOp=s.AdminBodyPreviewOp;s.AdminBodyControlNext=now+120;
                _transport.SendToPeer(s.SessionId,PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered,msg);return;
            }
            if(msg.SubType!=AdminBodyFlightWire.ReleaseRequest||msg.Payload?.Length!=24)return;
            var f=s.AdminBodyFlight;
            Guid expected=f!=null?f.Token:s.AdminBodyReleasedOp; uint epoch=f!=null?f.NormalEpoch:s.AdminBodyReleasedEpoch;
            if(!AdminBodyFlightWire.IsRelease(msg.Payload,expected,s.SessionId,epoch))
            {
                if(f!=null||now>s.AdminBodyPreviewUntil||!AdminBodyFlightWire.IsRelease(msg.Payload,s.AdminBodyPreviewOp,s.SessionId,s.PlayerPoseEpoch))return;
                expected=s.AdminBodyPreviewOp;epoch=s.PlayerPoseEpoch; // Apply did not install a lease.
            }
            if(f!=null){s.AdminBodyFlight=null;s.AdminBodyYieldUntil=0;_flyingAdminBodies.Remove(s);}
            else if(now<s.AdminBodyControlNext)return;
            s.AdminBodyReleasedOp=expected;s.AdminBodyReleasedEpoch=epoch;s.AdminBodyControlNext=now+120;
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.Released,Payload=msg.Payload});
        }

        private bool HasUnsettledBodyHand(Guid actor)
        {
            // Canonical records, not the native pointer, peer's PlayerState or a late local
            // Drop receipt. Only admission and slow lease validation enumerate them.
            foreach(var item in Database.Items.Values)
                if(item!=null&&item.Placement==ItemPlacementKind.PlayerHand&&item.HolderPlayerId==actor)return true;
            return false;
        }
        private string BodyScope(WorldClientSession s,bool yield,bool noclip,out Vector3 anchor,bool checkCustody=true)
        {
            anchor=default;
            if(_disposed||PreparingStop||IsDraining||IsPaused||RequiresStorageRecovery||s==null||s.Stage!=PeerJoinStage.Playing||
                !s.Routing.IsPlaying||s.AdminDirectTeleportPending||s.IsRelocating||s.PendingTeleportGuardUntilMs>CurrentLogicMs()||s.BeltWithdrawal!=null||
                s.NativeRescue?.HoldingWallet==true||s.NativeRescue?.WaitingForShore==true)
                return "World, player or relocation not ready.";
            if(s.PendingWalletDeltas.Count!=0||s.DrainingWallet||s.PendingCaulkOperation!=0||s.StagedLeaderFreightHand.Item!=0||
                s.PreparedNativeShelfQuote!=null&&s.PreparedNativeShelfQuote.ExpiresAtLogicMs>=CurrentLogicMs())
                return "Wait for the pending purchase, wallet update, placement or repair to finish.";
            if(checkCustody&&HasUnsettledBodyHand(s.PlayerId))
                return "Wait for the leader to confirm that your hand is free.";
            if(!s.AdminBodyFlightReceiver||!s.SupportsAdminWorkbenchV1||!Database.Players.TryGetValue(s.PlayerId,out var p)||
                p.SupportKind!=SupportAnchorKind.Shore ||s.AboardBoatIndex!=0||!s.HasPlayerPoseSequence||
                !IsReasonablePos(p.SupportPos)||(p.SupportPos-s.Routing.RealPos).sqrMagnitude>4f)
                return "Start on clear, solid shore. Boat, water and moving supports are not supported.";
            if(noclip&&(AdminLabNoclipOwner==Guid.Empty||AdminLabNoclipOwner!=s.PlayerId))
                return "Noclip was not granted to this identity for this LAB.";
            anchor=p.SupportPos;
            if(!Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out var b)||b.BubbleId==0||b.BubbleEpoch!=s.Routing.BubbleEpoch||
                !b.MemberNetIds.Contains(s.NetId)||b.LeaderNetId==0)return "No stable bubble leader.";
            foreach(var boat in b.SimulatedBoatIndices)if(Handovers.HasActiveHandover(boat))return "Wait for the current physics handover.";
            bool replacement=false;
            foreach(uint n in b.MemberNetIds)
            {
                if(!_sessionsByNetId.TryGetValue(n,out var member)||member.Stage!=PeerJoinStage.Playing||!member.AdminBodyFlightReceiver)
                    return "Everyone in this bubble needs the body-flight renderer.";
                if(n!=s.NetId&&member.AdminBodyFlight==null&&member.AdminBodyYieldUntil<=ClockMs&&!member.IsRelocating&&!member.DegradedHost&&
                    (!RequiresScopedAuthorityV1||member.ScopedGrantSent&&!member.ScopedResnapshotSent&&member.ScopedLeaseBackoffUntilMs<=CurrentLogicMs()))
                    replacement=true;
            }
            if(yield)
            {
                if(b.LeaderNetId!=s.NetId)return "You do not own this bubble's physics.";
                if(!replacement)return "No eligible replacement for the physics leader. Invite a second player.";
            }
            else if(b.LeaderNetId==s.NetId||s.Routing.IsBubbleLeader)
                return "Transfer physics leadership first. A solo bubble cannot fly.";
            return null;
        }
        private AdminWorkbenchPrepared PrepareBodyFlight(WorldClientSession s,AdminWorkbenchRequest req)
        {
            bool yield=req.ActionId==AdminBodyFlightWire.Yield, noclip=req.ActionId==AdminBodyFlightWire.Noclip;
            string why=BodyScope(s,yield,noclip,out var anchor);
            if(why==null&&s.AdminBodyFlight!=null)why="Return from the current flight first.";
            if(why==null&&(!AdminBodyFlightWire.TryPoint(req.Payload,out var proposed)||(proposed-anchor).sqrMagnitude>2.25f))
                why="Your shore anchor changed. Stand still, then retry.";
            if(why!=null)return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,why));
            s.AdminBodyPreviewOp=req.OperationId;s.AdminBodyDrainedMarketOp=Guid.Empty;s.AdminBodyPreviewUntil=ClockMs+30000;
            var state=new BodyPreview{Player=s.PlayerId,Session=s.SessionId,Bubble=s.Routing.BubbleId,Epoch=s.Routing.BubbleEpoch,
                Pose=s.PlayerPoseEpoch,Anchor=anchor,Action=req.ActionId};
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,yield?"Transfer physics leadership for 25s? Fly only after handover.":noclip?
                "Fly without body collisions for up to 60s? Return is to this shore point.":
                "Fly with collisions for up to 60s? Return is to this shore point."),state);
        }
        private AdminWorkbenchReply ApplyBodyFlight(WorldClientSession s,AdminWorkbenchRequest req,object saved)
        {
            bool yield=req.ActionId==AdminBodyFlightWire.Yield,noclip=req.ActionId==AdminBodyFlightWire.Noclip;
            var why=BodyScope(s,yield,noclip,out var anchor);
            if(!(saved is BodyPreview p)||p.Player!=s.PlayerId||p.Session!=s.SessionId||p.Action!=req.ActionId||p.Bubble!=s.Routing.BubbleId||
                p.Epoch!=s.Routing.BubbleEpoch||p.Pose!=s.PlayerPoseEpoch||(p.Anchor-anchor).sqrMagnitude>0.25f||s.AdminBodyFlight!=null||why!=null)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,why??"The preview or shore anchor changed.");
            if(yield)
            {
                s.AdminBodyYieldUntil=ClockMs+25000;
                return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Transfer requested; wait until the new leader is active, then choose flight.");
            }
            if(req.OperationId==Guid.Empty||s.AdminBodyDrainedMarketOp!=req.OperationId||s.AdminBodyPreviewOp!=req.OperationId||ClockMs>s.AdminBodyPreviewUntil)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Earlier market operations must settle before flight. Reopen the preview.");
            s.AdminBodyDrainedMarketOp=Guid.Empty;
            uint serial=++s.AdminBodyFlightSerial;if(serial==0)serial=++s.AdminBodyFlightSerial;
            var f=s.AdminBodyFlight=new AdminBodyFlightLease(s.SessionId,s.NetId,Database.WorldEpoch,s.PlayerId,
                s.Routing.BubbleId,s.Routing.BubbleEpoch,s.PlayerPoseEpoch,serial,anchor,noclip,ClockMs);
            _flyingAdminBodies.Add(s);
            f.WorkbenchRun=req.RunId;f.Join=s.ScopedJoin;f.Subscription=s.SubscriptionId;f.Acl=Identity.WorkbenchAclRevision;
            f.Token=req.OperationId; // reliable cancellation is possible even if the apply reply was lost.
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"LAB flight authorized.",AdminBodyFlightWire.Grant(f.Token,serial,anchor,noclip));
        }
        private bool BodyStillScoped(WorldClientSession s,AdminBodyFlightLease f,bool checkCustody=true)
        {
            return AdminWorkbenchController().IsCurrentWorkbenchRun(f.WorkbenchRun)&&f.Join.Equals(s.ScopedJoin)&&f.Subscription==s.SubscriptionId&&f.Acl==Identity.WorkbenchAclRevision&&f.SameScope(s.SessionId,s.NetId,Database.WorldEpoch,s.PlayerId,s.Routing.BubbleId,s.Routing.BubbleEpoch,s.PlayerPoseEpoch,f.Serial)
                && BodyScope(s,false,f.NoClip,out var anchor,checkCustody)==null&&(anchor-f.Anchor).sqrMagnitude<0.25f;
        }
        private void ReturnAdminBodyFlight(WorldClientSession s,AdminBodyFlightLease f,long now)
        {
            if(f.ReturnAt>=0)return;
            f.ReturnAt=now;
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new WorldAdminEnvelopeMsg{SubType=AdminBodyFlightWire.ReturnNotice,Payload=f.Token.ToByteArray()});
        }
        private void TickAdminBodyFlights(long now)
        {
            TickFreeBodyFlights();
            if(_flyingAdminBodies.Count==0)return;
            _flyingAdminBodies.RemoveWhere(s=>s.AdminBodyFlight==null||!_sessionsById.TryGetValue(s.SessionId,out var live)||!ReferenceEquals(s,live));
            List<uint> expired=null;
            foreach(var s in _flyingAdminBodies)
            {
                var f=s.AdminBodyFlight;if(f==null)continue;
                if(f.ReturnAt>=0)
                {
                    if(now-f.ReturnAt>=10000)(expired??(expired=new List<uint>())).Add(s.SessionId);
                    continue;
                }
                if(now<f.NextCheck)continue;
                f.NextCheck=now+400;
                if(now>=f.ExpiresAt||!BodyStillScoped(s,f)||!WorkbenchLabActive()||
                    ResolveWorkbenchRole(s)<(f.NoClip?AdminWorkbenchRole.Operator:AdminWorkbenchRole.Tester))
                    ReturnAdminBodyFlight(s,f,now);
            }
            if(expired!=null)foreach(uint id in expired)
            {
                DisconnectJoinPeer(id,RejectReason.SessionLocked,"Flight restoration was not acknowledged; reconnect from your shore anchor.");
                OnAdminPeerDisconnected(id,"body-flight-restore");
            }
        }
        private PoseResult BodyProjection(WorldClientSession s,PlayerStateMsg msg)
        {
            var f=s.AdminBodyFlight;
            if(f==null||!AdminBodyFlightWire.Projected(msg)||!BodyStillScoped(s,f,checkCustody:false)||msg.Hands!=0||msg.UnsoldHeldPrefab!=0||
                !f.AcceptProjection(ClockMs,msg.PoseEpoch,msg.PoseSequence,msg.Pos))return PoseResult.Rejected;
            // Do not call TryObserveNativeRescuePose / BoatAuthority / lamp / mirror / normal support reducer.
            if(s.NativeRescue!=null)s.NativeRescue.PoseSequence=msg.PoseSequence;
            return PoseResult.Projected;
        }
    }
}
