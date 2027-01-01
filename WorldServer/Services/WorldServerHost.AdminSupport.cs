using System;
using System.Linq;
using System.Collections.Generic;
using System.IO;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;
using K=SailwindCoop.Net.AdminSupportWire.Kind;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class SupportNotice
        {
            internal WorldClientSession Recipient;
            internal WorldClientSession[] Audience;
            internal bool All, Warning, IsPanel, Sent;
            internal string Text, TargetName;
        }
        private sealed class SupportMove
        {
            internal string Action, AdminFence, MoverFence, PeerFence;
            internal Guid Operation, Token;
            internal WorldClientSession Admin, Mover, Peer;
            internal int Port, ReturnPort = -1;
            internal Vector3 PierPosition, ReturnPosition;
            internal long Until;
            internal ulong WorldEpoch;
            internal ulong Acl;
        }
        private readonly Dictionary<WorldClientSession,SupportMove> _supportInvites=new Dictionary<WorldClientSession,SupportMove>();
        // One ephemeral return anchor per visiting actor, only for this exact connection/run.
        private readonly Dictionary<WorldClientSession,Tuple<int,uint,ulong,Vector3>> _supportReturn=new Dictionary<WorldClientSession,Tuple<int,uint,ulong,Vector3>>();

        // A temporary in-run rate fence keyed by identity, not connection. Cancel
        // remains immediate, consent has an independent limit, and no alert history is kept.
        private const long SupportControlWindowMs = 350;
        private readonly Dictionary<Guid,long> _nextSupportHelpByPlayer=new Dictionary<Guid,long>();
        private long _nextSupportAlertAt;
        // A passive exact teleport target needs only an authenticated current
        // playing session. Do not grant the old peer support messaging/control.
        private bool SupportLive(WorldClientSession s) => SupportTargetLive(s)&&s.SupportsAdminWorkbenchV1;
        private bool SupportTargetLive(WorldClientSession s) =>
            s!=null && !_disposed && !IsDraining && !PreparingStop && !_offlineMaintenanceMode &&
            !RequiresStorageRecovery && (!AdminLabFence.IsLab(Database)||WorkbenchLabActive()) &&
            s.Stage==PeerJoinStage.Playing && s.Routing.IsPlaying &&
            s.PlayerId!=Guid.Empty && s.IdentityPubKeyHex?.Length==64 && ReferenceEquals(RosterPlayingPeer(s.PlayerId),s) &&
            (!RequiresScopedAuthorityV1||s.ScopedGrantSent&&!s.ScopedResnapshotSent&&VerifyScopedJoinScope(s)) &&
            !Identity.IsBanned(s.PlayerId,s.IdentityPubKeyHex);

        private bool SupportPeer(WorldClientSession s) => SupportLive(s)&&s.AdminSupportReady;
        private bool SupportOperator(WorldClientSession s) => SupportPeer(s)&&ResolveWorkbenchRole(s)>=AdminWorkbenchRole.Operator;
        private static string SupportText(string text,int limit=AdminSupportWire.MaxText) =>
            RosterText(text,limit).Replace("<","").Replace(">","");
        private static string SupportLabel(WorldClientSession s)=>SupportText(s.PlayerName,24)+" #"+s.NetId;
        private string SupportIdentity(WorldClientSession s)
        {
            bool known=Database.Players.TryGetValue(s.PlayerId,out var p);
            string crew=known?SupportText(RosterCrewName(p.CrewId),32):"";
            return SupportLabel(s)+"\nID "+s.PlayerId.ToString("N")+"\nCrew: "+(crew.Length==0?"—":crew)+
                (known&&p.CrewId!=Guid.Empty?"\nCrew ID "+p.CrewId.ToString("N"):"");
        }
        private void SupportSend(WorldClientSession s,K kind,string text="",Guid token=default)
        {
            if(!SupportPeer(s))return;
            _transport.SendToPeer(s.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                AdminSupportWire.Pack(kind,token,SupportText(text)));
        }

        private bool ConsumeSupportHello(WorldClientSession s,AdminWorkbenchRequest req)
        {
            if(req.RunId!=AdminSupportWire.Family||req.Phase!=AdminWorkbenchPhase.Query||req.ActionId!=AdminSupportWire.Peer)return false;
            if(req.Payload.Length==0&&SupportLive(s)){
                s.AdminSupportReady=true;
                s.AdminSupportReadyAt=ClockMs;
                s.SupportRepliesChecked=false;
                SupportSend(s,K.Ready);
                SendSupportReportReady(s);
            }
            return true;
        }

        internal void HandleAdminSupportPeer(WorldClientSession s,WorldAdminEnvelopeMsg packet)
        {
            if(!SupportPeer(s)||s.AdminBodyFlight!=null||s.AdminDirectTeleportPending||!AdminSupportWire.TryRead(packet,out var frame)||frame.Text.Length!=0)return;
            long now=ClockMs;
            if(frame.Type==K.Help&&frame.Token==Guid.Empty){
                if(now<s.NextAdminSupportControlAt)return;
                s.NextAdminSupportControlAt=now+SupportControlWindowMs;
                if(s.AdminSupportHelp){SupportSend(s,K.HelpOpen,"Help already requested.");return;}
                foreach(var expired in _nextSupportHelpByPlayer.Where(p=>p.Value<=now).Select(p=>p.Key).ToArray())_nextSupportHelpByPlayer.Remove(expired);
                if(_nextSupportHelpByPlayer.ContainsKey(s.PlayerId)||_nextSupportHelpByPlayer.Count>=2048){
                    SupportSend(s,K.Result,"Wait before requesting admin help again.");return;
                }
                _nextSupportHelpByPlayer[s.PlayerId]=now+20000;
                s.ActiveSupportTicketId=null; // Basic help does not create a durable ticket.
                s.AdminSupportHelp=true;SupportSend(s,K.HelpOpen,"Help requested.");
                // Bound fan-out even when multiple identities request help at once.
                // All open requests remain visible through support.help.
                if(now>=_nextSupportAlertAt){
                    _nextSupportAlertAt=now+500;
                    foreach(var op in _sessionsById.Values.Where(SupportOperator))
                        SupportSend(op,K.Result,SupportText(s.PlayerName,24)+" #"+s.NetId+" requests admin help.");
                }
            } else if(frame.Type==K.CancelHelp&&frame.Token==Guid.Empty){
                if(!s.AdminSupportHelp)return;
                s.AdminSupportHelp=false;
                string ticketId=s.ActiveSupportTicketId;
                s.ActiveSupportTicketId=null;
                SupportTickets?.MarkPlayerCancelled(s.PlayerId,ticketId);
                SupportSend(s,K.HelpClosed,"Help request closed.");
            } else if((frame.Type==K.Accept||frame.Type==K.Decline)&&frame.Token!=Guid.Empty) {
                // A valid one-time invitation is already rate-bounded by the
                // operator's AWB issue path. Only invalid/no-match responses are
                // throttled; an old token cannot suppress the current choice.
                if(!_supportInvites.TryGetValue(s,out var move)||move.Token!=frame.Token){
                    if(now<s.NextAdminSupportConsentAt)return;
                    s.NextAdminSupportConsentAt=now+350;
                    SupportSend(s,K.Result,"Invitation expired or unavailable.",frame.Token);return;
                }
                _supportInvites.Remove(s); // consume exactly once, also when the final checks fail
                if(move.Until<=now||move.WorldEpoch!=Database.WorldEpoch||move.Acl!=Identity.WorkbenchAclRevision||!SupportOperator(move.Admin)){
                    SupportSend(s,K.Result,"Invitation expired or unavailable.",frame.Token);return;
                }
                if(frame.Type==K.Decline){
                    SupportSend(s,K.Result,"Invitation declined.",frame.Token);SupportSend(move.Admin,K.Result,"Player declined the invitation.");return;
                }
                AdminWorkbenchReply answer;
                try {answer=SupportRelocate(move);}
                catch(Exception){
                    // The receipt may already have committed before a projection failure.
                    // Never replay the consumed consent or report that nothing moved.
                    EmitLog("[Admin support] Consent relocation outcome uncertain.");
                    answer=new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"Teleport outcome uncertain. Check your current position.");
                }
                SupportSend(s,K.Result,answer.Message,frame.Token);SupportSend(move.Admin,K.Result,answer.Message);
            }
        }

        private void RetireSupportPeer(WorldClientSession s)
        {
            RetireAdminDirectTeleport(s);
            RetireAdminDeckTeleport(s);
            RetireAdminPlayerMove(s);
            RetireSupportReport(s);
            s.AdminSupportReady=s.AdminSupportHelp=false;
            s.AdminSupportReadyAt=0;
            s.SupportRepliesChecked=false;
            s.NextSupportHistoryAt=0;
            _supportReturn.Remove(s);
            _supportInvites.Remove(s);
            foreach(var pair in _supportInvites.Where(p=>p.Value.Admin==s).ToArray())_supportInvites.Remove(pair.Key);
        }

        private void SupportPrune()
        {
            PruneSupportReports();
            foreach(var pair in _supportInvites.ToArray())
                if(!SupportPeer(pair.Key)||!SupportOperator(pair.Value.Admin)||pair.Value.Until<=ClockMs||
                    pair.Value.WorldEpoch!=Database.WorldEpoch || pair.Value.Acl!=Identity.WorkbenchAclRevision)
                    _supportInvites.Remove(pair.Key);
            foreach(var pair in _supportReturn.ToArray())
                if(!SupportOperator(pair.Key)||pair.Value.Item3!=Database.WorldEpoch||pair.Value.Item2!=pair.Key.PlayerPoseEpoch)
                    _supportReturn.Remove(pair.Key);
        }

        partial void RegisterAdminPlayerSupport(AdminWorkbenchRegistry registry)
        {
            RegisterAdminDirectTeleport(registry);
            RegisterAdminDeckTeleport(registry);
            registry.AddRead("support.players",(s,r)=>SupportList(r,false),AdminWorkbenchRole.Operator);
            registry.AddRead("support.help",(s,r)=>SupportList(r,true),AdminWorkbenchRole.Operator);
            registry.AddWrite("support.notice",false,PrepareSupportNotice,ApplySupportNotice,receiptOnly:true);
            foreach(string action in new[]{"support.visit","support.bring","support.return"})
                registry.AddWrite(action,false,PrepareSupportMove,ApplySupportMove,(s,r)=>
                EconomyEngine.FindAdminReceipt(Database,RosterOperation(s,r).ToString("N"))==null
                    ?new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained relocation receipt.")
                    :new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Relocation committed; arrival not confirmed."),receiptOnly:true);
        }

        private AdminWorkbenchReply SupportList(AdminWorkbenchRequest r,bool helpOnly)
        {
            try {
                var q=AdminRosterWire.ReadQuery(r.Payload);
                var list=_sessionsById.Values.Where(s=>helpOnly?SupportPeer(s)&&s.AdminSupportHelp:SupportTargetLive(s))
                    .Select(s=>Database.Players.TryGetValue(s.PlayerId,out var p)?p:null).Where(p=>p!=null)
                    .Where(p=>RosterMatches(q.Query,p.Name,p.PlayerId.ToString("N")))
                    .OrderBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).ThenBy(p=>p.PlayerId).ToArray();
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,helpOnly?"Open help requests":"Connected players",
                    AdminRosterWire.WritePlayers(new AdminRosterPage<AdminPlayerCard>{Rows=list.Skip(q.Offset).Take(q.Limit).Select(SupportRosterCard).ToArray(),Total=list.Length,Offset=q.Offset}));
            }catch(InvalidDataException){return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Invalid player query.");}
        }

        private AdminPlayerCard SupportRosterCard(PlayerRecord p)
        {
            var card=RosterCard(p);
            if(!SupportFreshPose(RosterPlayingPeer(p.PlayerId))){card.HasPose=false;card.RealPos=Vector3.zero;}
            return card;
        }
        private bool SupportFreshPose(WorldClientSession s)
        {
            long now=CurrentLogicMs();
            return s!=null&&s.HasPlayerPoseSequence&&s.HasMirrorPose&&s.MirrorPoseAt<=now&&now-s.MirrorPoseAt<=5000&&
                s.MirrorPoseBubble==s.Routing.BubbleId&&s.MirrorPoseEpoch==s.Routing.BubbleEpoch&&
                IsReasonablePos(s.Routing.RealPos)&&SupportStableBubble(s);
        }
        private static AdminWorkbenchPrepared SupportBlock(string text) => new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,text));
        private AdminWorkbenchPrepared PrepareSupportNotice(WorldClientSession s,AdminWorkbenchRequest r)
        {
            if(!SupportOperator(s)||!AdminSupportWire.ReadNotice(r.Payload,out var id,out var text,out bool all,out bool warning))return SupportBlock("Invalid support notice.");
            return BuildSupportNotice(SupportText(s.PlayerName,16)+" #"+s.NetId,id,text,all,warning,false);
        }

#if HEADLESS_SERVER
        // Narrow domain seam for the already-authenticated local panel RPC. No game actor,
        // fake position, generic string command, or shared game-network authority.
        internal AdminWorkbenchReply SupportPanelPrepareNotice(Guid target,bool all,bool warning,string text,out object state)
        {
            state=null;
            if(!PanelWorkbenchAvailable||!AdminSupportWire.ValidText(text)||string.IsNullOrWhiteSpace(text)||text.Length>64||
                (all?(target!=Guid.Empty||warning):target==Guid.Empty))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Invalid or unavailable notice.");
            var prepared=BuildSupportNotice("Server",target,text,all,warning,true);
            state=prepared.State;return prepared.Reply;
        }
        internal bool SupportPanelNoticeDetails(object state,out int recipientCount,out string targetName)
        {
            recipientCount=0;targetName="";
            var n=state as SupportNotice;
            if(n==null||!n.IsPanel)return false;
            recipientCount=n.Audience.Length;targetName=n.TargetName;return true;
        }
        internal AdminWorkbenchReply SupportPanelApplyNotice(object state)
        {
            var n=state as SupportNotice;
            if(!PanelWorkbenchAvailable||n==null||!n.IsPanel)return new AdminWorkbenchReply(AdminWorkbenchCode.Denied,"Panel notice unavailable.");
            return PublishSupportNotice(n);
        }
#endif
        private AdminWorkbenchPrepared BuildSupportNotice(string sender,Guid id,string text,bool all,bool warning,bool isPanel)
        {
            if(text.Length>64)return SupportBlock("Maximum 64 message characters.");
            WorldClientSession target=all?null:RosterPlayingPeer(id);
            if(!all&&!SupportPeer(target))return SupportBlock("Recipient unavailable.");
            if(all&&!SupportAllReady())return SupportBlock("Some players are not ready for support notices.");
            var audience=all?_sessionsById.Values.Where(SupportPeer).OrderBy(p=>p.SessionId).ToArray():new[]{target};
            if(audience.Length==0)return SupportBlock("No connected recipients.");
            string message=sender+": "+text;
            if(!AdminSupportWire.ValidText(message))return SupportBlock("Notice too long. Maximum 64 message characters.");
            var notice=new SupportNotice{Recipient=target,Text=message,All=all,Warning=warning,Audience=audience,IsPanel=isPanel,
                TargetName=all?"":SupportLabel(target)};
            string caption=all?"Announce to "+audience.Length+" connected players":(warning?"Warn ":"Message ")+SupportIdentity(target);
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,caption+":\n"+message),notice);
        }

        private bool SupportAllReady()=>_sessionsById.Values.Where(p=>p.Stage==PeerJoinStage.Playing).All(SupportPeer);
        private AdminWorkbenchReply ApplySupportNotice(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            var n=state as SupportNotice;
            if(!SupportOperator(s)||n==null||n.IsPanel)return new AdminWorkbenchReply(AdminWorkbenchCode.Denied,"Player notice unavailable.");
            return PublishSupportNotice(n);
        }
        private AdminWorkbenchReply PublishSupportNotice(SupportNotice n)
        {
            if(n.Sent)return new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"Notice already submitted. Check receipt.");
            if((!n.All&&!SupportPeer(n.Recipient))||
                (n.All&&(!SupportAllReady()||!n.Audience.SequenceEqual(_sessionsById.Values.Where(SupportPeer).OrderBy(p=>p.SessionId)))))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Recipient or audience changed.");
            // An empty recipient has never selected a broadcast. Only explicit All can do so.
            n.Sent=true; // submission is one shot even if transport throws after first send
            foreach(var peer in n.Audience)SupportSend(peer,n.Warning?K.Warning:K.Notice,n.Text);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Sent by server; reading not confirmed.");
        }

        private bool SupportShore(WorldClientSession s,bool allowDirectPending=false,bool checkWork=true)
        {
            return SupportPeer(s)&&(allowDirectPending||!s.AdminDirectTeleportPending)&&s.AdminBodyFlight==null&&!FreeBodySupportHeld(s)&&!s.IsRelocating&&!IsPaused&&s.PendingTeleportGuardUntilMs<=CurrentLogicMs()&&
                s.NativeRescue?.HoldingWallet!=true&&s.NativeRescue?.WaitingForShore!=true&&s.AboardBoatIndex==0&&
                s.BeltWithdrawal==null&&s.PendingWalletDeltas.Count==0&&!s.DrainingWallet&&s.PendingCaulkOperation==0&&
                s.StagedLeaderFreightHand.Item==0&&(s.PreparedNativeShelfQuote==null||s.PreparedNativeShelfQuote.ExpiresAtLogicMs<CurrentLogicMs())&&
                (!checkWork||!HasUnsettledBodyHand(s.PlayerId))&&SupportFreshPose(s)&&s.MirrorPoseVessel==Guid.Empty&&
                Database.Players.TryGetValue(s.PlayerId,out var p)&&p.SupportKind==SupportAnchorKind.Shore&&p.HasCompletedInitialSpawn&&
                !p.IsSleeping&&IsReasonablePos(p.SupportPos)&&(p.SupportPos-s.Routing.RealPos).sqrMagnitude<=4f&&(!checkWork||!PendingTradeTouchesPlayer(s.PlayerId));
        }
        private bool SupportStableBubble(WorldClientSession s)
        {
            // A shore-only player relocation does not own or modify any vessel. An unrelated
            // vessel handover may remain open in this bubble; normal clustering owns it.
            // Compare the participant's current assignment; never transfer physics ownership here.
            return Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId,out var bubble)&&
                bubble.BubbleEpoch==s.Routing.BubbleEpoch&&bubble.MemberNetIds.Contains(s.NetId);
        }

        // Initial release is surveyed-pier only. Never infer a collider or deck landing from an arbitrary pose.
        private bool SupportPort(WorldClientSession s,out int result)
        {
            result=-1;if(!SupportShore(s)||Ports==null)return false;
            float best=25f*25f;
            foreach(var port in Ports.GetAllPorts()){
                if(!TrySupportPier(port.PortIndex,out Vector3 safe))continue;
                float distance=(s.Routing.RealPos-safe).sqrMagnitude;
                if(distance<=best){best=distance;result=port.PortIndex;}
            }
            return result>=0;
        }
        private bool TrySupportPier(int id,out Vector3 safe)
        {
            safe=default;
            if(Ports==null||!Ports.TryGetPort(id,out var port)||!Ports.HasSurveyedAnchorage(id))return false;
            var berths=Ports.GetBerthsForPort(id);
            if(berths==null||berths.Count==0)return false;
            Vector3 dock=berths[0].ToBerth().PlayerDockPos;
            if(!IsFinite(dock)||dock==Vector3.zero)return false;
            safe=ResolvePortPierDropPos(Ports,port);
            return IsReasonablePos(safe);
        }
        private string SupportFence(WorldClientSession s) => RosterSessionFence(s.PlayerId)+"/"+
            RosterPlayerFence(Database.Players[s.PlayerId]);

        private AdminWorkbenchPrepared PrepareSupportMove(WorldClientSession s,AdminWorkbenchRequest r)
        {
            SupportPrune();
            if(!SupportOperator(s)||!SupportShore(s)||r.Payload.Length!=16)return SupportBlock("Unsafe or unavailable player pose.");
            Guid targetId=new Guid(r.Payload);
            var p=new SupportMove{Action=r.ActionId,Admin=s,Mover=s,Peer=s,Operation=RosterOperation(s,r),WorldEpoch=Database.WorldEpoch,Acl=Identity.WorkbenchAclRevision,Until=ClockMs+60000};
            if(r.ActionId=="support.return"){
                if(targetId!=Guid.Empty||!_supportReturn.TryGetValue(s,out var anchor))return SupportBlock("No verified return anchor.");
                p.Port=anchor.Item1;
                if(!TrySupportPier(p.Port,out Vector3 current)||current!=anchor.Item4)return SupportBlock("Return pier changed.");
            }else{
                var target=RosterPlayingPeer(targetId);
                if(target==s||!SupportShore(target))return SupportBlock("Other player is not on verified shore.");
                p.Peer=target;
                if(r.ActionId=="support.bring"){
                    p.Mover=target;
                    if(_supportInvites.ContainsKey(target)||!SupportPort(s,out p.Port))return SupportBlock("Invitation pending or no surveyed pier near admin.");
                }else if(!SupportPort(target,out p.Port))return SupportBlock("No surveyed pier near player.");
                else if(SupportPort(s,out var returnPort))p.ReturnPort=returnPort;
            }
            p.AdminFence=SupportFence(p.Admin);p.MoverFence=SupportFence(p.Mover);p.PeerFence=SupportFence(p.Peer);
            if(!Ports.TryGetPort(p.Port,out var port)||!TrySupportPier(p.Port,out p.PierPosition))return SupportBlock("Port unavailable.");
            if(p.ReturnPort>=0&&!TrySupportPier(p.ReturnPort,out p.ReturnPosition))return SupportBlock("Return pier unavailable.");
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                (r.ActionId=="support.bring"?"Invite:\n"+SupportIdentity(p.Mover):r.ActionId=="support.return"?"Return:\n"+SupportIdentity(p.Admin):"Visit:\n"+SupportIdentity(p.Peer))+
                "\nDestination: "+SupportText(port.Name,40)+" pier #"+p.Port+
                (r.ActionId=="support.bring"?". Requires their consent.":p.ReturnPort<0&&r.ActionId=="support.visit"?". No return anchor.":".")+
                "\nOnly one player moves; no vessel relocation."),p);
        }

        private bool SupportMoveCurrent(SupportMove p)
        {
            if(p==null||p.WorldEpoch!=Database.WorldEpoch||p.Acl!=Identity.WorkbenchAclRevision||p.Until<=ClockMs||
                !SupportOperator(p.Admin)||!SupportShore(p.Admin)||!SupportShore(p.Mover)||!SupportShore(p.Peer)||
                p.AdminFence!=SupportFence(p.Admin)||p.MoverFence!=SupportFence(p.Mover)||p.PeerFence!=SupportFence(p.Peer))return false;
            if(!TrySupportPier(p.Port,out var current)||current!=p.PierPosition)return false;
            if(p.ReturnPort>=0&&(!SupportPort(p.Admin,out int from)||from!=p.ReturnPort||
                !TrySupportPier(from,out var source)||source!=p.ReturnPosition))return false;
            if(p.Action=="support.return")return _supportReturn.TryGetValue(p.Admin,out var anchor)&&anchor.Item1==p.Port&&
                anchor.Item2==p.Admin.PlayerPoseEpoch&&anchor.Item3==Database.WorldEpoch&&anchor.Item4==p.PierPosition;
            return SupportPort(p.Action=="support.bring"?p.Admin:p.Peer,out int port)&&port==p.Port;
        }

        private AdminWorkbenchReply ApplySupportMove(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            var p=state as SupportMove;SupportPrune();
            if(p==null||p.Admin!=s||p.Operation!=RosterOperation(s,r)||!SupportMoveCurrent(p))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player or pier changed; refresh.");
            if(p.Action!="support.bring")return SupportRelocate(p);
            if(_supportInvites.ContainsKey(p.Mover))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Invitation already pending.");
            if(!Ports.TryGetPort(p.Port,out var port))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Port unavailable.");
            p.Token=Guid.NewGuid();p.Until=ClockMs+60000;_supportInvites.Add(p.Mover,p);
            SupportSend(p.Mover,K.Invite,SupportLabel(s)+" invites you to "+SupportText(port.Name,25)+" pier #"+p.Port+".",p.Token);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Invitation sent. Waiting for player's consent.");
        }

        private AdminWorkbenchReply SupportRelocate(SupportMove p)
        {
            if(!SupportMoveCurrent(p))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player or pier changed. No teleport.");
            var target=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(p.Mover.PlayerId,port:p.Port,reason:"Admin support pier relocation"));
            var prepared=AdminRosterPrepare("players.evacuate",target,p.Operation);
            if(prepared.Preview.Blocked.Length!=0)return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Relocation blocked.");
            var moved=AdminRosterApply(prepared);
            if(!moved.Applied)return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Relocation not applied.");
            if(p.Action=="support.visit") {
                _supportReturn.Remove(p.Admin);
                if(p.ReturnPort>=0)_supportReturn[p.Admin]=Tuple.Create(p.ReturnPort,p.Admin.PlayerPoseEpoch,Database.WorldEpoch,p.ReturnPosition);
            }else if(p.Action=="support.return")_supportReturn.Remove(p.Admin);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Player relocation committed; arrival not yet confirmed.");
        }
    }


}

