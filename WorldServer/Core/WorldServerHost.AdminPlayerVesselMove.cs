using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Net;
using LiteNetLib;
using UnityEngine;
using Row=System.Collections.Generic.Dictionary<string,object>;

namespace SailwindCoop.WorldServer
{
    internal sealed class AdminPlayerMovePrepared
    {
        internal AdminRosterPreview Preview=new AdminRosterPreview();
        internal WorldClientSession Actor,Producer;
        internal Guid Run,RequestOperation,LiveToken;
        internal Dictionary<WorldClientSession,byte> Participants=new Dictionary<WorldClientSession,byte>();
        internal AdminPlayerMoveTarget Target;
        internal AdminPlayerVesselMoveFacts Facts;
        internal Row Reply;
        internal Guid Operation;
    }

    public sealed partial class WorldServerHost
    {
        private bool MoveCandidate(PlayerRecord p,VesselRecord v) =>
            v!=null&&!v.IsStored&&(EconomyEngine.SupportsVessel(Database,p,v,out _)||
                v.OriginalOwnerPlayerId==p.PlayerId||v.OwnerCrewId!=Guid.Empty&&v.OwnerCrewId==p.CrewId);

        private AdminRosterPage<AdminVesselCard> AdminPlayerMoveVessels(Guid player,int offset,int limit)
        {
            if(!Database.Players.TryGetValue(player,out var p))return new AdminRosterPage<AdminVesselCard>{Offset=offset,Total=0,Rows=Array.Empty<AdminVesselCard>()};
            var list=Database.Vessels.Values.Where(v=>MoveCandidate(p,v)).OrderBy(v=>v.BoatIndex).ToArray();
            return new AdminRosterPage<AdminVesselCard>{Offset=offset,Total=list.Length,Rows=list.Skip(offset).Take(limit).Select(RosterCard).ToArray()};
        }

        private bool MoveParticipantReady(WorldClientSession s,VesselRecord ship)
        {
            // These are current transport/physical integrity checks for the selected participant,
            // not permission/eligibility restrictions on ordinary movement.
            if(!SupportTargetLive(s)||!SupportFreshPose(s)||PanelPlacementBlock(s,includePlayerMove:false)!=null||
                s.PendingTeleportGuardUntilMs>CurrentLogicMs()||s.NativeRescue?.HoldingWallet==true||
                s.NativeRescue?.WaitingForShore==true||s.BeltWithdrawal!=null||s.PendingWalletDeltas.Count!=0||
                s.DrainingWallet||s.PendingCaulkOperation!=0||s.StagedLeaderFreightHand.Item!=0||
                (s.PreparedNativeShelfQuote!=null&&s.PreparedNativeShelfQuote.ExpiresAtLogicMs>=CurrentLogicMs())||
                HasUnsettledBodyHand(s.PlayerId)||PendingTradeTouchesPlayer(s.PlayerId)||
                _handOffers.Values.Any(o=>(o.Payer==s||o.Payee==s)&&!o.Used&&!o.Withdrawn)||
                _nativeSocketTickets.Values.Any(t=>t.Player==s.PlayerId)||_nativeWallTickets.Values.Any(t=>t.Player==s.PlayerId)||
                _nativeRescueIntents.HasActive(s.PlayerId,Database.WorldEpoch,CurrentLogicMs())||
                _durableRescueTickets.HasActive(s.PlayerId,Database.WorldEpoch,CurrentLogicMs())||
                _shipyardQuotes.HasActive(s.PlayerId,Database.WorldEpoch,CurrentLogicMs()))return false;
            if(ship!=null)return TryDeckAnchor(s,out var v,out _)&&v.VesselId==ship.VesselId;
            return s.AboardBoatIndex==0&&s.MirrorPoseVessel==Guid.Empty;
        }

        internal AdminPlayerMovePrepared PrepareAdminPlayerMove(AdminPlayerMoveTarget input,Guid op)
        {
            var p=new AdminPlayerMovePrepared{Operation=op};
            AdminPlayerMovePrepared Block(string why){p.Preview.Blocked=new[]{RosterText(why,80)};return p;}
            if(op==Guid.Empty||input==null)return Block("Invalid operation.");
            try{p.Target=AdminPlayerMoveWire.Decode(AdminPlayerMoveWire.Encode(input));}
            catch(InvalidDataException e){return Block(e.Message);}
            var t=p.Target;
            if(IsDraining||PreparingStop||RequiresStorageRecovery||IsPaused||!Database.IsDurableCommandWorld||
                (Database.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0||
                Database.RequiresNativeLampSockets||!RosterReceiptRoom())
                return Block("World or durable storage unavailable.");
            if(!Database.Players.TryGetValue(t.PlayerId,out var selected)||!selected.HasCompletedInitialSpawn||
                selected.IsSleeping||!Database.Vessels.TryGetValue(t.VesselId,out var v)||v.Generation!=t.Generation||
                !MoveCandidate(selected,v)||v.IsStored||v.Generation==uint.MaxValue||!IsFinite(v.WaterLevel)||v.WaterLevel>=.99f)
                return Block("Player or current hull unavailable, changed, or requires recovery.");
            bool stays=EconomyEngine.SupportsVessel(Database,selected,v,out bool conflicting);
            if(conflicting||(!stays&&(selected.SupportKind!=SupportAnchorKind.Shore||
                selected.SupportVesselId!=Guid.Empty||selected.SupportBoatIndex!=0)))
                return Block("Select the player's exact current ship.");
            if(PendingTradeTouchesPlayer(selected.PlayerId))return Block("Player trade is pending.");

            PortCatalogEntry port;
            int portId=t.Port;
            Vector3 PlayerDock(int id) => Ports.GetAllBerthsForPort(id).Select(x=>x.ToBerth().PlayerDockPos)
                .FirstOrDefault(x=>x!=Vector3.zero&&IsReasonablePos(x));
            if(t.NearPlayerId!=Guid.Empty)
            {
                if(!Database.Players.TryGetValue(t.NearPlayerId,out var near)||!TryPlayerRealPos(Database,this,near,out var nearPos))
                    return Block("Destination player position unavailable.");
                var nearSessions=RosterSessions(near.PlayerId);
                if(nearSessions.Length>0&&(nearSessions.Length!=1||!SupportFreshPose(nearSessions[0])||PanelPlacementBlock(nearSessions[0])!=null))
                    return Block("Destination player is not settled.");
                float clearance=VesselCatalog.GetHullAnchorageClearance(v.PrefabIndex);
                bool CanLand(int id)
                {
                    if(id<0||id>short.MaxValue||(!stays&&PlayerDock(id)==Vector3.zero))return false;
                    if(Ports.HasAnySurveyedAnchorage(id))return true;
                    // A pier-only port must have a berth for this hull right now.
                    return Ports.HasAnySurveyedBerth(id)&&VesselSpawnService.TryFindFreePierBerth(Database,id,out _,
                        portCatalog:Ports,excludeVesselId:v.VesselId,clearanceMeters:clearance,vesselCatalog:VesselCatalog);
                }
                portId=Ports.GetAllPorts().OrderBy(x=>(new Vector3(x.X,0,x.Z)-new Vector3(nearPos.x,0,nearPos.z)).sqrMagnitude)
                    .ThenBy(x=>x.PortIndex).Select(x=>x.PortIndex).Where(CanLand).DefaultIfEmpty(-1).First();
                if(portId<0)return Block("No suitable surveyed harbour.");
            }
            if(portId<0||portId>short.MaxValue||!Ports.TryGetPort(portId,out port)||!(Ports.HasAnySurveyedBerth(portId)||Ports.HasAnySurveyedAnchorage(portId)))
                return Block("Select a surveyed harbour.");
            var shore=ResolvePortPierDropPos(Ports,port);
            if(!stays)
            {
                var dock=PlayerDock(portId);
                if(dock==Vector3.zero)return Block("This harbour has no verified player dock.");
                shore=dock+Vector3.up*.5f;
            }
            if(!IsFinite(shore))return Block("Shore position unavailable.");
            var preview=VesselAdmin(Database,this,new Row{["mode"]="preview",["action"]="recover",["id"]=v.VesselId.ToString("N"),["port"]=portId,
                ["target"]=new Row{["placement"]="pier"}},previewRidersMayTravel:true);
            var blocked=RosterBlockers(preview);if(blocked.Length!=0)return Block(string.Join(", ",blocked));
            float Number(string k)=>Convert.ToSingle(preview[k],System.Globalization.CultureInfo.InvariantCulture);
            var berth=new Vector3(Number("berthX"),Number("berthY"),Number("berthZ"));
            Quaternion targetRot=Quaternion.identity;
            if(preview.TryGetValue("targetRot",out object rotRaw)&&rotRaw is float[] rotArr&&rotArr.Length==4)
                targetRot=WorldPortCatalog.NormalizeOrIdentity(new Quaternion(rotArr[0],rotArr[1],rotArr[2],rotArr[3]));
            bool mooredAtPier=string.Equals(Field(preview,"resolvedPlacement"),"pier",StringComparison.Ordinal);
            var riders=new List<PlayerRecord>();
            foreach(var q in Database.Players.Values)
            {
                if(EconomyEngine.SupportsVessel(Database,q,v,out bool conflict))
                {
                    if(q.SupportVesselId!=v.VesselId||q.SupportBoatIndex!=v.BoatIndex||!q.HasCompletedInitialSpawn||
                        q.IsSleeping||!IsFinite(q.SupportPos)||!IsFinite(q.SupportRot)||q.SupportPos.sqrMagnitude>=10000f)
                        return Block("Invalid passenger support.");
                    riders.Add(q);
                }
                else if(conflict)return Block("Conflicting passenger support.");
            }
            riders.Sort((a,b)=>a.PlayerId.CompareTo(b.PlayerId));
            var involved=riders.Concat(stays?Array.Empty<PlayerRecord>():new[]{selected}).ToArray();
            foreach(var q in involved)
            {
                if(PendingTradeTouchesPlayer(q.PlayerId))return Block("Passenger trade is pending.");
                var sessions=RosterSessions(q.PlayerId);
                if(sessions.Length>0&&(sessions.Length!=1||!sessions[0].AdminPlayerMoveReady||!MoveParticipantReady(sessions[0],riders.Contains(q)?v:null)))
                    return Block("Player or passenger is not yet settled or needs the current client; refresh.");
                if(sessions.Length==1)p.Participants.Add(sessions[0],riders.Contains(q)?AdminPlayerMoveControl.Rider:AdminPlayerMoveControl.Ashore);
            }
            // Runtime aboard and canonical passengers must describe the same set, including
            // any preplaying session. Never move a connected player accidentally.
            if(!_offlineMaintenanceMode&&_sessionsById.Values.Any(s=>s.AboardBoatIndex==v.BoatIndex&&!riders.Any(q=>q.PlayerId==s.PlayerId)))
                return Block("Passenger membership changed.");
            if(v.SimState==VesselSimState.Simulated)
            {
                if(!Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId,out var bubble)||
                    !_sessionsByNetId.TryGetValue(bubble.LeaderNetId,out var leader)||
                    !StableDeckLeader(leader,bubble.BubbleId)||!FreshDeckMotion(v,leader)||!leader.AdminPlayerMoveReady)
                    return Block("Current ship authority is not settled.");
                p.Producer=leader;p.Participants.TryGetValue(leader,out var roles);p.Participants[leader]=(byte)(roles|AdminPlayerMoveControl.Producer);
            }
            else if(riders.Any(q=>RosterSessions(q.PlayerId).Length!=0))
                return Block("Current deck authority unavailable.");
            // The common recovery preview has already checked berth, cargo graph,
            // pending trade, handover, dice, native fixtures and every mooring dependency.
            var f=new AdminPlayerVesselMoveFacts{Operation=op,Selected=t.PlayerId,Vessel=v.VesselId,Boat=v.BoatIndex,Generation=v.Generation,
                Port=(short)portId,Scene=port.Region==1?"Emerald":port.Region==2?"Aestrin":"AlAnkh",
                Shore=shore,Berth=berth,Rotation=targetRot,Riders=riders.Select(q=>q.PlayerId).ToArray(),UsedPierBerth=mooredAtPier};
            f.Fingerprint=ComputeSha256Fingerprint(new Row{["world"]=Database.WorldId,["epoch"]=Database.WorldEpoch,["action"]=AdminPlayerMoveWire.Action,
                ["selected"]=t.PlayerId.ToString("N"),["ship"]=v.VesselId.ToString("N"),["near"]=t.NearPlayerId.ToString("N"),["vesselPlan"]=Field(preview,"fingerprint"),
                ["shore"]=new[]{shore.x,shore.y,shore.z},["producer"]=p.Producer==null?"":RosterSessionFence(p.Producer.PlayerId),["participants"]=involved.Select(q=>q.PlayerId.ToString("N")+"/"+RosterPlayerFence(q)+"/"+RosterSessionFence(q.PlayerId)).ToArray()});
            p.Facts=f;
            var names=riders.Select(q=>RosterText(q.Name,40)+(RosterSessions(q.PlayerId).Length==0?" (offline)":"")).ToArray();
            p.Preview.Impact="Move "+RosterText(selected.Name,40)+" and vessel #"+v.BoatIndex+" "+RosterText(v.CustomName,40)+
                "\nOwner "+RosterText(Database.Players.TryGetValue(v.OriginalOwnerPlayerId,out var owner)?owner.Name:"",40)+
                "\nPort "+portId+" "+RosterText(port.Name,40)+"\n"+(stays?"Selected player stays aboard.":"Selected player lands ashore.")+
                "\nPassengers "+names.Length+": "+string.Join(", ",names.Take(2))+(names.Length>2?" (and others)":"")+
                "\nCargo "+SimpleJson.GetInt(preview,"items",0)+", foreign "+SimpleJson.GetInt(preview,"foreign",0)+", missions "+SimpleJson.GetInt(preview,"missions",0)+
                "\nMoorings in/out "+SimpleJson.GetInt(preview,"incomingMoorings",0)+"/"+SimpleJson.GetInt(preview,"outgoingMoorings",0)+" will detach. "+
                (mooredAtPier?"Ship moored at pier.":"Ship anchored at destination.")+
                "\nOwner, crew, damage, water and cargo unchanged.";
            p.Preview.Impact=RosterText(p.Preview.Impact,512);
            p.Reply=new Row{["world"]=Database.WorldId,["worldEpoch"]=Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),["action"]="move.with.vessel",["player"]=PlayerRow(Database,this,selected,RosterSessions(selected.PlayerId).Length!=0),["vessel"]=preview["vessel"],
                ["vesselId"]=v.VesselId.ToString("N"),["generation"]=v.Generation,["portId"]=portId,["portName"]=port.Name,
                ["resolvedPlacement"]=Field(preview,"resolvedPlacement"),
                ["passengers"]=names,["items"]=preview["items"],["foreign"]=preview["foreign"],["missions"]=preview["missions"],
                ["incomingMoorings"]=preview["incomingMoorings"],["outgoingMoorings"]=preview["outgoingMoorings"],["stayAboard"]=stays,
                ["online"]=RosterSessions(selected.PlayerId).Length!=0,["blocked"]=Array.Empty<string>(),["fingerprint"]=f.Fingerprint,["impact"]=p.Preview.Impact};
            return p;
        }

        internal AdminRosterResult ApplyAdminPlayerMove(AdminPlayerMovePrepared p,bool staged=false)
            => WithoutAdminHistory(() => ApplyAdminPlayerMoveCore(p,staged));

        private AdminRosterResult ApplyAdminPlayerMoveCore(AdminPlayerMovePrepared p,bool staged)
        {
            AdminRosterResult Fail(string why)=>new AdminRosterResult{Error=why};
            if(p?.Facts==null||p.Preview.Blocked.Length!=0)return Fail("blocked preview");
            string key=p.Operation.ToString("N"),prior=EconomyEngine.FindAdminReceipt(Database,key);
            if(prior!=null)return prior==p.Facts.Fingerprint?new AdminRosterResult{Applied=true,Message="Committed."}:Fail("Operation conflict.");
            var current=PrepareAdminPlayerMove(p.Target,p.Operation);
            if(current.Facts?.Fingerprint!=p.Facts.Fingerprint)return Fail("Player, passengers or vessel changed.");
            if(current.Participants.Count!=0&&!staged)return StartAdminPlayerMove(p,current);
            Guid[] linked=Database.Vessels.Values.Where(v=>v.VesselId!=p.Facts.Vessel&&v.Moorings.Any(m=>VesselRecoveryPlanner.IsIncomingMooring(m,p.Facts.Boat))).Select(v=>v.VesselId).ToArray();
            lock(Economy.TxSyncRoot)
            {
                if(WriteAndPruneCheckpoint(adminBaseline:true)==null)return Fail("checkpoint failed");
                current=PrepareAdminPlayerMove(p.Target,p.Operation);
                if(current.Facts?.Fingerprint!=p.Facts.Fingerprint)return Fail("Dependencies changed.");
                Checkpoints.FenceOptionalFeature(Database,AdminPlayerVesselMoveFacts.Features);
                if(!Wal.CanWriteDurableFeature(AdminPlayerVesselMoveFacts.Features)||
                    !Economy.CommitAdminPlayerVesselMove(current.Facts,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                    return Fail("Durable relocation unavailable.");
            }
            var f=current.Facts;var vessel=Database.Vessels[f.Vessel];
            // Install ALL committed runtime epochs and actor landing fences before
            // any transport fanout. A failed observer send cannot skip a rider.
            var peers=_sessionsById.Values.ToArray();
            if(p.LiveToken!=Guid.Empty&&_livePlayerMoves.TryGetValue(p.LiveToken,out var stage))
            {stage.Committed=true;stage.Until=ClockMs+80000;}
            long now=CurrentLogicMs();
            var placement=new RecoveryShorePlacement(f.Port,f.Scene,f.Shore);
            foreach(var s in peers)
            {
                if(s.Stage!=PeerJoinStage.Playing&&s.Stage!=PeerJoinStage.WaitingCatchUpAck)continue;
                bool rider=f.Riders.Contains(s.PlayerId),shore=!rider&&s.PlayerId==f.Selected;
                if(rider)ApplyPlayerAboardVesselTeleport(Database.Players[s.PlayerId],s,vessel,placement,vessel.RealPos,now);
                else if(shore)
                {
                    ApplyPlayerShoreRecovery(Database.Players[s.PlayerId],s,placement,now);s.AwaitingPanelLanding=true;
                }
                InstallMoveCommittedDecision(p,s,f);
            }
            // All affected actors now reject an old pose even if a manifest
            // or send below fails. Each recipient is independent.
            try{InvalidateRecoveredVesselRuntime(vessel,now);}
            catch(Exception e){EmitLog("[Admin move] lease invalidation: "+e.Message);}
            foreach(var s in peers)
            {
                try
                {
                    if(s.Stage==PeerJoinStage.LoadingBootstrap)
                    {
                        var loadingProj=MoveVesselProjection(f,vessel,0,false);
                        SendManifestItemOwnerships(s,enqueueIfLoading:true,loadingProj.Manifest);
                        EnqueueCatchUp(s,PeerExt.InteractiveChannel,loadingProj);
                        continue;
                    }
                    if(s.Stage!=PeerJoinStage.Playing&&s.Stage!=PeerJoinStage.WaitingCatchUpAck)continue;
                    bool rider=f.Riders.Contains(s.PlayerId),shore=!rider&&s.PlayerId==f.Selected;
                    if(s.AdminPlayerMoveDecisionToken==p.LiveToken&&p.LiveToken!=Guid.Empty)
                    {

                        SendStoredMoveProjection(s);
                    }
                    else
                    {
                        if(shore)_transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,MoveShoreProjection(f,s.PlayerPoseEpoch));
                        var observerProj=MoveVesselProjection(f,vessel,rider?s.PlayerPoseEpoch:0,rider);
                        SendManifestItemOwnerships(s,enqueueIfLoading:false,observerProj.Manifest);
                        _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,observerProj);
                    }
                }
                catch(Exception e){EmitLog("[Admin move] committed peer projection requires verification: "+e.Message);}
            }
            foreach(var id in linked)try
            {
                if(Database.Vessels.TryGetValue(id,out var other)&&!other.IsStored)
                    PublishItemUpdate(new VesselLifecycleStateMsg{Kind=VesselLifecycleStateMsg.KindSpawnedPurchasedClone,Succeeded=true,
                        ErrorReason="admin-moorings",BoatIndex=other.BoatIndex,VesselId=other.VesselId,OwnerCrewId=other.OwnerCrewId,Manifest=BuildVesselManifest(other)});
            }
            catch(Exception e){EmitLog("[Admin move] linked hull projection: "+e.Message);}
            try{StepClustering(now,true);BroadcastCrewRosterToAllPlaying();PublishVesselLifecycleEvent("recovered",vessel);}
            catch(Exception e){EmitLog("[Admin move] committed route projection requires verification: "+e.Message);}
            return new AdminRosterResult{Applied=true,Message="Committed; runtime arrival follows."};
        }


        private Row PlayerMoveRpc(Row req,string mode)
        {
            if(!Guid.TryParse(Field(req,"id"),out var player)||player==Guid.Empty||
                !Database.Players.TryGetValue(player,out var profile))return AdminError("invalid");
            if(mode=="move.vessels")
            {
                var rows=Database.Vessels.Values.Where(v=>MoveCandidate(profile,v)).OrderBy(v=>v.BoatIndex).Select(v=>new Row
                {
                    ["id"]=v.VesselId.ToString("N"),["boat"]=v.BoatIndex,["generation"]=v.Generation,
                    ["name"]=v.CustomName??"",["hull"]=VesselCatalog.DescribeHull(v.PrefabIndex),
                    ["owner"]=Database.Players.TryGetValue(v.OriginalOwnerPlayerId,out var owner)?owner.Name:"",
                    ["ownerId"]=v.OriginalOwnerPlayerId.ToString("N"),["crew"]=RosterCrewName(v.OwnerCrewId),
                    ["crewId"]=v.OwnerCrewId.ToString("N"),
                    ["current"]=EconomyEngine.SupportsVessel(Database,profile,v,out _),
                    ["blocked"]=Array.Empty<string>(),
                }).ToArray();
                return new Row{["world"]=Database.WorldId,["worldEpoch"]=Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),["rows"]=rows,["total"]=rows.Length};
            }
            if(mode!="preview"&&mode!="apply")return AdminError("invalid");
            if(mode=="apply"&&(Field(req,"world")!=Database.WorldId||Field(req,"worldEpoch")!=Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)))return AdminError("conflict");
            if(mode=="apply"&&Guid.TryParseExact(Field(req,"operationId"),"N",out var priorOp)&&(EconomyEngine.FindAdminReceipt(Database,priorOp.ToString("N"))!=null||_livePlayerMoves.Values.Any(x=>x.Plan.Operation==priorOp)))
                return PlayerMoveOperationStatus(Database,this,req);
            var target=SubObj(req,"target");
            if(target==null||!Guid.TryParse(Field(target,"vesselId"),out var vessel)||
                !target.TryGetValue("generation",out var raw)||raw==null||raw is bool||raw is string)return AdminError("invalid");
            double n;
            try{n=Convert.ToDouble(raw,System.Globalization.CultureInfo.InvariantCulture);}
            catch(Exception e)when(e is InvalidCastException||e is FormatException||e is OverflowException){return AdminError("invalid");}
            if(double.IsNaN(n)||n!=Math.Floor(n)||n<=0||n>uint.MaxValue)return AdminError("invalid");
            int port=-1;
            if(target.ContainsKey("portId")&&!WholeNumber(target,"portId",out port))return AdminError("invalid");
            Guid near=Guid.Empty;
            if(Field(target,"nearPlayerId").Length!=0&&!Guid.TryParse(Field(target,"nearPlayerId"),out near))return AdminError("invalid");
            Guid op=Guid.NewGuid();
            if(mode=="apply"&&!Guid.TryParseExact(Field(req,"operationId"),"N",out op))return AdminError("operation");
            var p=PrepareAdminPlayerMove(new AdminPlayerMoveTarget{PlayerId=player,VesselId=vessel,Generation=(uint)n,Port=port,NearPlayerId=near},op);
            if(mode=="preview")return p.Reply??new Row{["world"]=Database.WorldId,["worldEpoch"]=Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),["action"]="move.with.vessel",["blocked"]=p.Preview.Blocked};
            if(p.Facts==null||p.Facts.Fingerprint!=Field(req,"fingerprint"))return AdminError("conflict");
            var result=ApplyAdminPlayerMove(p);
            if(result.Pending)return new Row{["pending"]=true,["world"]=Database.WorldId,["worldEpoch"]=Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),["action"]="move.with.vessel",["fingerprint"]=p.Facts.Fingerprint,["operationId"]=op.ToString("N"),["playerId"]=player.ToString("N"),["vesselId"]=vessel.ToString("N")};
            return result.Applied?new Row{["applied"]=true,["world"]=Database.WorldId,["worldEpoch"]=Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture),["action"]="move.with.vessel",["fingerprint"]=p.Facts.Fingerprint,["operationId"]=op.ToString("N"),
                ["playerId"]=player.ToString("N"),["vesselId"]=vessel.ToString("N"),["portId"]=p.Facts.Port,
                ["message"]=result.Message}:AdminError(result.Error);
        }

        private static Row PlayerMoveOperationStatus(WorldDatabase db,WorldServerHost host,Row req)
        {
            if(!Guid.TryParseExact(Field(req,"operationId"),"N",out var op)||op==Guid.Empty)return AdminError("operation");
            string fingerprint=Field(req,"fingerprint"),epoch=db.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if(fingerprint.Length!=44||Field(req,"worldEpoch")!=epoch||Field(req,"world")!=db.WorldId)return AdminError("conflict");
            string receipt=EconomyEngine.FindAdminReceipt(db,op.ToString("N"));
            var reply=new Row{["operationId"]=op.ToString("N"),["world"]=db.WorldId,["worldEpoch"]=epoch,["action"]="move.with.vessel",["fingerprint"]=fingerprint};
            if(receipt!=null)
            {
                if(receipt!=fingerprint)return AdminError("conflict");
                reply["applied"]=true;return reply;
            }
            var p=host?._livePlayerMoves.Values.FirstOrDefault(x=>x.Plan.Operation==op);
            if(p==null)return AdminError("unknown");
            if(p.Plan.Facts.Fingerprint!=fingerprint)return AdminError("conflict");
            reply["pending"]=true;return reply;
        }
        private void RegisterAdminPlayerVesselMove(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminPlayerMoveWire.VesselsAction,(_,r)=>RosterRead(()=>
            {
                var q=AdminRosterWire.ReadQuery(r.Payload);
                if(!Guid.TryParseExact(q.Query,"N",out var id)||id==Guid.Empty)throw new InvalidDataException("Invalid selected player.");
                return AdminRosterWire.WriteVessels(AdminPlayerMoveVessels(id,q.Offset,q.Limit));
            }));
            registry.AddWrite(AdminPlayerMoveWire.Action,false,(s,r)=>
            {
                try
                {
                    var p=PrepareAdminPlayerMove(AdminPlayerMoveWire.Decode(r.Payload),RosterOperation(s,r));
                    return new AdminWorkbenchPrepared(new AdminWorkbenchReply(p.Preview.Blocked.Length==0?AdminWorkbenchCode.Prepared:AdminWorkbenchCode.Conflict,
                        p.Preview.Impact,AdminRosterWire.WritePreview(p.Preview)),p);
                }
                catch(InvalidDataException e){return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,e.Message));}
            },(s,r,state)=>
            {
                var p=state as AdminPlayerMovePrepared;
                if(p==null||p.Operation!=RosterOperation(s,r))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Operation changed.");
                p.Actor=s;p.Run=r.RunId;p.RequestOperation=r.OperationId;var reply=ApplyAdminPlayerMove(p);
                return reply.Pending?new AdminWorkbenchReply(AdminWorkbenchCode.Pending,"Waiting for exact native ship and passengers."):reply.Applied?new AdminWorkbenchReply(AdminWorkbenchCode.Applied,reply.Message):new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,reply.Error);
            },waitForNativeAck:true,receiptOnly:true,status:(s,r)=>EconomyEngine.FindAdminReceipt(Database,RosterOperation(s,r).ToString("N"))==null?
                new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained receipt. Do not retry blindly."):
                new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Committed; runtime arrival follows."),nativeAckLifetimeMs:90_000);
        }
    }
}
