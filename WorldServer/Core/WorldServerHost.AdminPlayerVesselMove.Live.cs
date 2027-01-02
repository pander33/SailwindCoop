using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class PlayerMovePeer
        {
            internal WorldClientSession Session;
            internal AdminPlayerMoveControl.Directive Directive;
            internal bool Interactive,Market,Ready,Arrived;
            internal Vector3 Local;internal Quaternion Rotation;
        }
        private sealed class LivePlayerMove
        {
            internal AdminPlayerMovePrepared Plan;
            internal Guid Token;
            internal long Until;
            internal ulong Acl;
            internal AdminWorkbenchRole Role;
            internal bool Lab,Committed,VesselArrived;
            internal VesselHandoverSnapshotMsg Final;
            internal AdminPlayerMoveControl.BoundChart[] BoundCharts=Array.Empty<AdminPlayerMoveControl.BoundChart>();
            internal Dictionary<WorldClientSession,PlayerMovePeer> Peers=new Dictionary<WorldClientSession,PlayerMovePeer>();
        }
        private readonly Dictionary<Guid,LivePlayerMove> _livePlayerMoves=new Dictionary<Guid,LivePlayerMove>();
        private readonly HashSet<WorldClientSession> _moveDecisionPeers=new HashSet<WorldClientSession>();

        private bool ConsumePlayerMoveHello(WorldClientSession s,AdminWorkbenchRequest r)
        {
            if(r.RunId!=AdminPlayerMoveControl.Family||r.Phase!=AdminWorkbenchPhase.Query||r.ActionId!=AdminPlayerMoveControl.Peer)return false;
            if(r.Payload.Length==0&&SupportTargetLive(s)&&s.SupportsAdminWorkbenchV1)s.AdminPlayerMoveReady=true;
            return true;
        }

        private AdminRosterResult StartAdminPlayerMove(AdminPlayerMovePrepared original,AdminPlayerMovePrepared current)
        {
            var f=current.Facts;
            if(_livePlayerMoves.Values.Any(x=>x.Plan.Facts.Vessel==f.Vessel||x.Plan.Operation==original.Operation)||
                current.Participants.Any(x=>x.Key.AdminPlayerMoveToken!=Guid.Empty))
                return new AdminRosterResult{Error="Another relocation is pending."};
            var p=new LivePlayerMove{Plan=original,Token=Guid.NewGuid(),Until=ClockMs+8000,
                Acl=Identity.WorkbenchAclRevision,Role=original.Actor==null?AdminWorkbenchRole.Operator:ResolveWorkbenchRole(original.Actor),
                Lab=WorkbenchLabActive()};
            original.LiveToken=p.Token;
            foreach(var pair in current.Participants)
            {
                var s=pair.Key;byte roles=pair.Value;
                var profile=Database.Players[s.PlayerId];
                var d=new AdminPlayerMoveControl.Directive{Token=p.Token,Vessel=f.Vessel,World=Database.WorldEpoch,
                    Generation=f.Generation,PoseEpoch=s.PlayerPoseEpoch,Boat=f.Boat,Roles=roles,
                    Local=(roles&AdminPlayerMoveControl.Rider)!=0?profile.SupportPos:
                        (roles&AdminPlayerMoveControl.Ashore)!=0?s.Routing.RealPos:Vector3.zero,
                    Rotation=(roles&AdminPlayerMoveControl.Rider)!=0?NormalizePlayerSupportRot(profile.SupportRot):Quaternion.identity};
                p.Peers.Add(s,new PlayerMovePeer{Session=s,Directive=d});
            }
            _livePlayerMoves.Add(p.Token,p);
            foreach(var peer in p.Peers.Values)peer.Session.AdminPlayerMoveToken=p.Token;
            foreach(var peer in p.Peers.Values)SendMoveControl(peer.Session,AdminPlayerMoveControl.Start(peer.Directive));
            return new AdminRosterResult{Pending=true,Message="Waiting for exact native ship and passengers."};
        }
        private void SendMoveControl(WorldClientSession s,WorldAdminEnvelopeMsg message)
        {
            if(_sessionsById.TryGetValue(s.SessionId,out var current)&&ReferenceEquals(s,current))
                _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,message);
        }

        private bool LiveMoveCurrent(LivePlayerMove p)
        {
            if(_disposed||IsDraining||PreparingStop||RequiresStorageRecovery||IsPaused||
                p.Acl!=Identity.WorkbenchAclRevision||p.Lab!=WorkbenchLabActive())return false;
            if(p.Plan.Actor!=null&&(!SupportTargetLive(p.Plan.Actor)||ResolveWorkbenchRole(p.Plan.Actor)!=p.Role||
                _adminWorkbench?.IsCurrentWorkbenchRun(p.Plan.Run)!=true))return false;
            var current=PrepareAdminPlayerMove(p.Plan.Target,p.Plan.Operation);
            return current.Facts?.Fingerprint==p.Plan.Facts.Fingerprint&&p.Peers.Count==current.Participants.Count&&
                p.Peers.All(e=>current.Participants.TryGetValue(e.Key,out var roles)&&roles==e.Value.Directive.Roles&&
                    e.Key.AdminPlayerMoveToken==p.Token&&e.Key.PlayerPoseEpoch==e.Value.Directive.PoseEpoch);
        }

        internal void HandleAdminPlayerMoveControl(WorldClientSession s,WorldAdminEnvelopeMsg msg,byte channel)
        {
            if(s!=null&&channel==PeerExt.InteractiveChannel&&AdminPlayerMoveControl.ReadProbe(msg,out var probe)&&
                probe==s.AdminPlayerMoveDecisionToken&&ClockMs<=s.AdminPlayerMoveDecisionUntil)
            {try{SendStoredMoveProjection(s);}catch(Exception e){EmitLog("[Admin move] decision replay: "+e.Message);}return;}
            if(s==null||s.AdminPlayerMoveToken==Guid.Empty||!_livePlayerMoves.TryGetValue(s.AdminPlayerMoveToken,out var p)||
                !p.Peers.TryGetValue(s,out var peer)||!ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))return;
            if(msg.SubType==AdminPlayerMoveControl.Drain&&!p.Committed&&AdminPlayerMoveControl.ReadDrain(msg,out var token)&&token==p.Token)
            {
                if(channel==PeerExt.InteractiveChannel)peer.Interactive=true;
                if(channel==PeerExt.MarketChannel)peer.Market=true;
            }
            else if(msg.SubType==AdminPlayerMoveControl.Ready&&!p.Committed&&channel==PeerExt.InteractiveChannel&&
                AdminPlayerMoveControl.ReadReady(msg,out var ready,out var ok,out var pos,out var rot,out var final,out var charts)&&ready==p.Token)
            {
                if(!ok){FinishMove(p,AdminWorkbenchCode.Conflict,"Native source not ready; nothing moved.");return;}
                if(peer.Ready||!peer.Interactive)return;
                byte roles=peer.Directive.Roles;
                if(((roles&AdminPlayerMoveControl.Producer)!=0)!=(final!=null)||
                    ((roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))!=0&&
                    (pos-peer.Directive.Local).sqrMagnitude>2.25f))
                {FinishMove(p,AdminWorkbenchCode.Conflict,"Native source changed; nothing moved.");return;}
                if(final!=null){
                    if(final.BoatIndex!=peer.Directive.Boat||final.Generation!=peer.Directive.Generation||
                        final.HandoverId!=0||!CanPublishScopedVesselOrLegacy(s,peer.Directive.Boat))
                    {FinishMove(p,AdminWorkbenchCode.Conflict,"Current ship producer changed.");return;}
                    p.Final=final;p.BoundCharts=charts;
                }
                peer.Ready=true;peer.Local=pos;peer.Rotation=rot;
            }
            else if(msg.SubType==AdminPlayerMoveControl.Arrived&&p.Committed&&channel==PeerExt.InteractiveChannel&&
                AdminPlayerMoveControl.ReadArrival(msg,out var arrival,out var epoch,out var arrived,out var local)&&arrival==p.Token)
            {
                if(epoch!=s.PlayerPoseEpoch)return;
                if(!arrived){try{SendStoredMoveProjection(s);}catch(Exception e){EmitLog("[Admin move] arrival reproof: "+e.Message);}return;}
                var f=p.Plan.Facts;
                if((peer.Directive.Roles&AdminPlayerMoveControl.Rider)!=0&&
                    (!arrived||(local-Database.Players[s.PlayerId].SupportPos).sqrMagnitude>.25f))
                    return; // the authoritative destination remains persisted
                if((peer.Directive.Roles&AdminPlayerMoveControl.Ashore)!=0&&
                    (!arrived||(local-f.Shore).sqrMagnitude>4f))return;
                peer.Arrived=true;s.AdminPlayerMoveLanding=false;ClearMoveDecision(s);
            }
        }

        private bool CanPublishScopedVesselOrLegacy(WorldClientSession s,ushort boat)
        {
            if(!Database.TryGetVesselByBoatIndex(boat,out var v)||v.AssignedBubbleId!=s.Routing.BubbleId||
                !StableDeckLeader(s,v.AssignedBubbleId))return false;
            return !RequiresScopedAuthorityV1||CanPublishScopedVessel(s,boat);
        }

        private bool ApplyMoveSourceCut(LivePlayerMove p)
        {
            var f=p.Plan.Facts;
            if(p.Final!=null)
            {
                var producer=p.Peers.Values.SingleOrDefault(x=>(x.Directive.Roles&AdminPlayerMoveControl.Producer)!=0)?.Session;
                if(producer==null||!CanPublishScopedVesselOrLegacy(producer,f.Boat)||
                    !Database.Vessels.TryGetValue(f.Vessel,out var vessel)||!CanUseFinalVesselPose(vessel,producer.NetId,p.Final))return false;
                var expected=new HashSet<uint>(Database.Items.Values.Where(i=>HandoverCoordinator.IsLooseDeckItem(i,vessel)).Select(i=>i.ItemId));
                var actual=p.Final.LiveItems??Array.Empty<DeckItemPoseDto>();
                // Native bound charts retain their stationary attachment. The
                // source cut must still attest every exact canonical deck root,
                // and the disjoint witness can never enter the dynamic overlay.
                var covered=new HashSet<uint>();
                foreach(var item in actual)if(item==null||!covered.Add(item.ItemId))return false;
                foreach(var chart in p.BoundCharts)
                {
                    if(chart==null||!covered.Add(chart.ItemId)||!DeckChartWire.Native(chart.PrefabIndex)||
                        !Database.Items.TryGetValue(chart.ItemId,out var row)||!HandoverCoordinator.IsLooseDeckItem(row,vessel)||
                        OtherSubsystemOwnsEmbeddedPlacement(row)||
                        !MatchesRetainedEmbeddedWall(row,new EmbeddedWallDeckRetention(chart.ItemId,chart.PrefabIndex,
                            vessel.VesselId,chart.Revision,chart.LocalPos,chart.LocalRot,chart.Health,chart.Amount))||
                        row.LastLoosePose.Matches(producer.Routing.BubbleId,producer.Routing.BubbleEpoch,producer.NetId,chart.Revision)&&
                            row.LastLoosePose.SampleTick>p.Final.Tick)return false;
                }
                if(!expected.SetEquals(covered))return false;
                foreach(var item in actual)
                    if(!Database.Items.TryGetValue(item.ItemId,out var record)||item.PrefabIndex!=record.PrefabIndex||
                        item.ItemRevision<record.ItemRevision||!IsFinite(item.LocalPos)||!IsFinite(item.LocalRot)||
                        !IsFinite(item.LinearVel)||!IsFinite(item.AngularVel))return false;
                if(!ApplyHandoverSnapshotToDb(p.Final,producer.NetId,true))return false;
            }
            // Source sample remains in the same frame and same accepted support.
            foreach(var peer in p.Peers.Values)
            {
                if((peer.Directive.Roles&AdminPlayerMoveControl.Rider)==0)continue;
                var profile=Database.Players[peer.Session.PlayerId];
                if((profile.SupportPos-peer.Local).sqrMagnitude>2.25f)return false;
                profile.SupportPos=peer.Local;profile.SupportRot=peer.Rotation;
                peer.Session.MirrorPose=peer.Local;
            }
            return true;
        }

        private void TickAdminPlayerMoves(long now)
        {
            if(_moveDecisionPeers.Count!=0)foreach(var s in _moveDecisionPeers.Where(x=>now>x.AdminPlayerMoveDecisionUntil).ToArray())ClearMoveDecision(s);
            if(_livePlayerMoves.Count==0)return;
            foreach(var p in _livePlayerMoves.Values.ToArray())
            {
                if(!p.Committed)
                {
                    if(now>=p.Until){FinishMove(p,AdminWorkbenchCode.Conflict,"Native preparation expired; nothing moved.");continue;}
                    if(p.Peers.Keys.Any(s=>!ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))){FinishMove(p,AdminWorkbenchCode.Conflict,"A passenger disconnected; nothing moved.");continue;}
                    if(!p.Peers.Values.All(x=>x.Ready&&x.Interactive&&x.Market))continue;
                    if(!LiveMoveCurrent(p)){FinishMove(p,AdminWorkbenchCode.Conflict,"Ship or passengers changed; nothing moved.");continue;}
                    if(!ApplyMoveSourceCut(p)||!LiveMoveCurrent(p))
                    {FinishMove(p,AdminWorkbenchCode.Conflict,"Final ship/cargo source changed; nothing moved.");continue;}
                    AdminRosterResult result;
                    try{result=ApplyAdminPlayerMove(p.Plan,staged:true);}
                    catch(Exception){
                        if(EconomyEngine.FindAdminReceipt(Database,p.Plan.Operation.ToString("N"))==null)
                        {FinishMove(p,AdminWorkbenchCode.Unknown,"Relocation outcome needs verification.");continue;}
                        result=new AdminRosterResult{Applied=true};
                    }
                    if(!result.Applied){FinishMove(p,AdminWorkbenchCode.Conflict,result.Error);continue;}
                    p.Committed=true;p.Until=Math.Max(p.Until,now+80000);
                }
                if(p.Committed)
                {
                    bool riders=p.Peers.Values.All(x=>x.Arrived);
                    bool vesselReady=false;
                    if(Database.Vessels.TryGetValue(p.Plan.Facts.Vessel,out var v))
                    {
                        if(v.SimState==VesselSimState.Parked&&!p.Plan.Facts.Riders.Any(id=>RosterPlayingPeer(id)!=null))vesselReady=true;
                        else if(Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId,out var bubble)&&
                            _sessionsByNetId.TryGetValue(bubble.LeaderNetId,out var leader)&&CanPublishScopedVesselOrLegacy(leader,v.BoatIndex)&&FreshDeckMotion(v,leader)&&(v.RealPos-p.Plan.Facts.Berth).sqrMagnitude<625f)vesselReady=true;
                    }
                    p.VesselArrived|=vesselReady;
                    if(riders&&p.VesselArrived)FinishMove(p,AdminWorkbenchCode.Applied,"Committed and native arrivals confirmed.");
                                        else if(now>=p.Until)
                    {
                        // Allow the native 40s arrival proof plus its one
                        // bounded 30s exact re-projection. After that, no
                        // affected body may remain live behind a permanent
                        // landing fence. Persisted destination is authoritative.
                        var unsettled=p.Peers.Values.Where(x=>!x.Arrived&&x.Session.AdminPlayerMoveLanding).Select(x=>x.Session).ToArray();
                        FinishMove(p,AdminWorkbenchCode.Applied,"Committed; some native arrivals require verification.");
                        foreach(var s in unsettled)
                        {
                            if(!ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))continue;
                            try{DisconnectJoinPeer(s.SessionId,RejectReason.SessionLocked,"Reconnect to load your authoritative relocated support.");}
                            finally{OnAdminPeerDisconnected(s.SessionId,"admin-player-move-arrival");}
                        }
                    }
                }
            }
        }
        private VesselLifecycleStateMsg MoveVesselProjection(AdminPlayerVesselMoveFacts f,VesselRecord vessel,uint epoch,bool rider,bool includeManifest=true)=>
            new VesselLifecycleStateMsg{Kind=VesselLifecycleStateMsg.KindRecoveredVesselTeleport,Succeeded=true,
                PoseEpoch=epoch,
                RecoveryFlags=(byte)((rider?VesselLifecycleStateMsg.RecoveryFlagStayAboard:0)|
                    (vessel.NeedsInitialDockMooring?VesselLifecycleStateMsg.RecoveryFlagUsedPierBerth:0)),
                DestinationPortIndex=f.Port,BoatIndex=vessel.BoatIndex,VesselId=vessel.VesselId,RealPos=f.Berth,
                Rot=f.Rotation,OwnerCrewId=vessel.OwnerCrewId,Manifest=includeManifest?BuildVesselManifest(vessel):null};
        private static VesselLifecycleStateMsg MoveShoreProjection(AdminPlayerVesselMoveFacts f,uint epoch)=>
            new VesselLifecycleStateMsg{Kind=VesselLifecycleStateMsg.KindRecoveredVesselTeleport,Succeeded=true,
                PoseEpoch=epoch,DestinationPortIndex=f.Port,RealPos=f.Shore};

        private void InstallMoveCommittedDecision(AdminPlayerMovePrepared p,WorldClientSession s,AdminPlayerVesselMoveFacts f)
        {
            if(p.LiveToken==Guid.Empty||!_livePlayerMoves.TryGetValue(p.LiveToken,out var stage)||!stage.Peers.TryGetValue(s,out var peer))return;
            bool rider=(peer.Directive.Roles&AdminPlayerMoveControl.Rider)!=0,shore=(peer.Directive.Roles&AdminPlayerMoveControl.Ashore)!=0;
            s.AdminPlayerMoveLanding=rider||shore;
            s.AdminPlayerMoveLandingBoat=rider?f.Boat:(ushort)0;
            s.AdminPlayerMoveLandingGeneration=f.Generation+1;
            s.AdminPlayerMoveLandingPos=rider?Database.Players[s.PlayerId].SupportPos:f.Shore;
            s.AdminPlayerMoveDecisionToken=stage.Token;s.AdminPlayerMoveDecisionUntil=ClockMs+90000;_moveDecisionPeers.Add(s);
            s.AdminPlayerMoveDecision=AdminPlayerMoveControl.Decision(stage.Token,true,f.Generation+1,s.PlayerPoseEpoch,s.AdminPlayerMoveLandingPos,f.Berth);
            // Capture the complete per-peer projection identity before network
            // writes. The manifest may be rebuilt only from this exact new hull.
            s.AdminPlayerMoveProjection=MoveVesselProjection(f,Database.Vessels[f.Vessel],rider?s.PlayerPoseEpoch:0,rider,includeManifest:false);
            s.AdminPlayerMoveShoreProjection=shore?MoveShoreProjection(f,s.PlayerPoseEpoch):null;
        }
        private void SendStoredMoveProjection(WorldClientSession s)
        {
            if(s.AdminPlayerMoveDecision==null)return;
            var reply=s.AdminPlayerMoveDecision;
            if(!AdminPlayerMoveControl.ReadDecision(reply,out _,out bool committed,out _,out uint epoch,out _,out _))return;
            if(committed&&s.PlayerPoseEpoch!=epoch){ClearMoveDecision(s);return;}
            var msg=s.AdminPlayerMoveProjection;
            bool current=msg==null||Database.Vessels.TryGetValue(msg.VesselId,out var v)&&
                v.Generation==s.AdminPlayerMoveLandingGeneration&&v.RealPos.Equals(msg.RealPos)&&v.Rot.Equals(msg.Rot)&&
                (!_vesselPoseHeads.TryGetValue(v.BoatIndex,out var head)||head.Generation!=v.Generation||!head.HasMotion);
            if(!current&&s.AdminPlayerMoveLanding&&s.AdminPlayerMoveLandingBoat!=0)
            {
                // Initial commit has been projected or the hull has since resumed
                // ordinary motion. Never replay a stale berth to a rider.
                if(ReferenceEquals(RosterPlayingPeer(s.PlayerId),s))
                {
                    ClearMoveDecision(s);
                    try{DisconnectJoinPeer(s.SessionId,RejectReason.SessionLocked,"Reconnect to load your current authoritative vessel support.");}
                    finally{OnAdminPeerDisconnected(s.SessionId,"admin-player-move-stale-projection");}
                }
                return;
            }
            SendMoveControl(s,reply);
            if(s.AdminPlayerMoveShoreProjection!=null)
                _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,s.AdminPlayerMoveShoreProjection);
            if(msg==null||!current)return;
            if(msg.Manifest==null)
            {
                if(!Database.Vessels.TryGetValue(msg.VesselId,out var manifestVessel)||manifestVessel.Generation!=s.AdminPlayerMoveLandingGeneration)return;
                msg.Manifest=BuildVesselManifest(manifestVessel);
            }
            SendManifestItemOwnerships(s,enqueueIfLoading:false,msg.Manifest);
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,msg);
        }

        // Only a participant's own physical relocation is fenced. A precommit
        // late personal action cancels staging and continues at the true source;
        // it must never be replayed against a committed destination. Producer
        // traffic for unrelated hulls remains on its ordinary scoped path.
        private bool BlocksAdminPlayerMoveIngress(WorldClientSession s,byte channel,DeliveryMethod method,MsgType type,ArraySegment<byte> payload)
        {
            if(s.AdminPlayerMoveToken==Guid.Empty&&!s.AdminPlayerMoveLanding)return false;
            LivePlayerMove p=null;PlayerMovePeer peer=null;
            if(s.AdminPlayerMoveToken!=Guid.Empty&&_livePlayerMoves.TryGetValue(s.AdminPlayerMoveToken,out p))
                p.Peers.TryGetValue(s,out peer);
            bool body=s.AdminPlayerMoveLanding||peer!=null&&(peer.Directive.Roles&(AdminPlayerMoveControl.Rider|AdminPlayerMoveControl.Ashore))!=0;
            if(!body||method!=DeliveryMethod.ReliableOrdered||
                (channel!=PeerExt.InteractiveChannel&&channel!=PeerExt.MarketChannel))return false;
            if(!s.AdminPlayerMoveLanding&&(peer==null||(channel==PeerExt.InteractiveChannel?!peer.Interactive:!peer.Market)))return false;
            bool control=false;
            if(payload.Array!=null&&payload.Count>=2)
            {
                ushort id=(ushort)(payload.Array[payload.Offset]|payload.Array[payload.Offset+1]<<8);
                if(type==MsgType.WorldAdminEnvelope)control=AdminPlayerMoveControl.IsSubtype(id)||id==AdminWorkbenchWire.RequestSubtype;
                else if(type==MsgType.BubbleControlEnvelope)control=id==(ushort)ScopedAuthorityOp.LeaseReady;
            }
            if(control||type==MsgType.TimeSync||type==MsgType.Disconnect||type==MsgType.PlayerState||
                type==MsgType.PlayerCharacterState||type==MsgType.BeltState||type==MsgType.VoiceData)return false;
            if(s.Routing.IsBubbleLeader)
            {
                switch(type)
                {
                    case MsgType.BoatState:case MsgType.FarBoatState:case MsgType.BubbleCheckpoint:case MsgType.VesselHandoverSnapshot:
                    case MsgType.EnvState:case MsgType.ControlState:case MsgType.AnchorState:case MsgType.MooringState:
                    case MsgType.BoatDamageState:case MsgType.ItemState:case MsgType.ItemExtra:case MsgType.SpawnObject:
                    case MsgType.DespawnObject:case MsgType.NpcBoatState:case MsgType.StormState:case MsgType.WavePhases:
                    case MsgType.LightState:case MsgType.SailDamage:case MsgType.OrbState:case MsgType.ChartState:
                    case MsgType.InstrumentState:case MsgType.MooringCarryState:case MsgType.RefitState:
                        return false;
                    case MsgType.RelayStampedEnvelope:
                        // Match producer states irrespective of their transport representation.
                        // The normal envelope path still validates the current route and writer.
                        if(ScopedItemStreams.TryUnwrap(payload,out _,out _,out _,out var inner,out _)&&ScopedItemStreams.IsOriginState(inner))return false;
                        break;
                }
            }
            if(p!=null&&!p.Committed&&!s.AdminPlayerMoveLanding)
            {
                FinishMove(p,AdminWorkbenchCode.Conflict,"A participant resumed personal work; nothing moved.");
                return false;
            }
            return true;
        }

        private void ClearMoveDecision(WorldClientSession s)
        {
            _moveDecisionPeers.Remove(s);s.AdminPlayerMoveDecisionToken=Guid.Empty;s.AdminPlayerMoveDecisionUntil=0;
            s.AdminPlayerMoveDecision=null;s.AdminPlayerMoveProjection=s.AdminPlayerMoveShoreProjection=null;
        }

        private void RetireAdminPlayerMove(WorldClientSession s)
        {
            ClearMoveDecision(s);
            foreach(var p in _livePlayerMoves.Values.ToArray())
            {
                if(p.Committed)continue;
                if(p.Peers.ContainsKey(s)||ReferenceEquals(p.Plan.Actor,s))
                    FinishMove(p,AdminWorkbenchCode.Conflict,"Participant disconnected before commit; nothing moved.");
            }
        }
        private void FinishMove(LivePlayerMove p,AdminWorkbenchCode code,string text)
        {
            if(!_livePlayerMoves.Remove(p.Token))return;
            foreach(var peer in p.Peers.Values)
            {
                if(!p.Committed&&code!=AdminWorkbenchCode.Unknown&&ReferenceEquals(RosterPlayingPeer(peer.Session.PlayerId),peer.Session))
                {
                    var s=peer.Session;s.AdminPlayerMoveDecisionToken=p.Token;s.AdminPlayerMoveDecisionUntil=ClockMs+90000;_moveDecisionPeers.Add(s);
                    s.AdminPlayerMoveDecision=AdminPlayerMoveControl.Decision(p.Token,false,0);
                    s.AdminPlayerMoveProjection=s.AdminPlayerMoveShoreProjection=null;
                    try{SendStoredMoveProjection(s);}catch(Exception e){EmitLog("[Admin move] refusal projection: "+e.Message);}
                }
                if(peer.Session.AdminPlayerMoveToken==p.Token)
                {peer.Session.AdminPlayerMoveToken=Guid.Empty;if(!p.Committed)peer.Session.AdminPlayerMoveLanding=false;}
                if(p.Committed&&peer.Arrived)ClearMoveDecision(peer.Session);
            }
            if(p.Plan.Actor!=null)
                _adminWorkbench?.TryResolvePending(p.Plan.Run,p.Plan.RequestOperation,p.Plan.Actor,AdminPlayerMoveWire.Action,ClockMs,
                    ResolveWorkbenchRole(p.Plan.Actor),WorkbenchLabActive(),Identity.WorkbenchAclRevision,new AdminWorkbenchReply(code,text));
        }
    }
}
