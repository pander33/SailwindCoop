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
            internal bool All, Warning;
            internal string Text;
        }
        private sealed class SupportMove
        {
            internal string Action, MoverFence, PeerFence;
            internal Guid Operation, Token;
            internal WorldClientSession Admin, Mover, Peer;
            internal int Port, ReturnPort = -1;
            internal long Until;
            internal ulong WorldEpoch;
            internal ulong Acl;
        }
        private readonly Dictionary<WorldClientSession,SupportMove> _supportInvites=new Dictionary<WorldClientSession,SupportMove>();
        // One ephemeral return anchor per visiting actor, only for this exact connection/run.
        private readonly Dictionary<WorldClientSession,Tuple<int,uint,ulong>> _supportReturn=new Dictionary<WorldClientSession,Tuple<int,uint,ulong>>();

        private bool SupportLive(WorldClientSession s) =>
            s!=null && !_disposed && !IsDraining && !PreparingStop && !_offlineMaintenanceMode &&
            !RequiresStorageRecovery && (!AdminLabFence.IsLab(Database)||WorkbenchLabActive()) &&
            s.SupportsAdminWorkbenchV1 && s.Stage==PeerJoinStage.Playing && s.Routing.IsPlaying &&
            s.PlayerId!=Guid.Empty && s.IdentityPubKeyHex?.Length==64 && ReferenceEquals(RosterPlayingPeer(s.PlayerId),s) &&
            (!RequiresScopedAuthorityV1||s.ScopedGrantSent&&!s.ScopedResnapshotSent&&VerifyScopedJoinScope(s)) &&
            !Identity.IsBanned(s.PlayerId,s.IdentityPubKeyHex);

        private bool SupportPeer(WorldClientSession s) => SupportLive(s)&&s.AdminSupportReady;
        private bool SupportOperator(WorldClientSession s) => SupportPeer(s)&&ResolveWorkbenchRole(s)>=AdminWorkbenchRole.Operator;
        private static string SupportText(string text,int limit=AdminSupportWire.MaxText) =>
            RosterText(text,limit).Replace("<","").Replace(">","");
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
                SupportSend(s,K.Ready);
            }
            return true;
        }

        internal void HandleAdminSupportPeer(WorldClientSession s,WorldAdminEnvelopeMsg packet)
        {
            if(!SupportPeer(s)||s.AdminBodyFlight!=null||!AdminSupportWire.TryRead(packet,out var frame)||
                frame.Text.Length!=0 || ClockMs<s.NextAdminSupportAt)return;
            s.NextAdminSupportAt=ClockMs+350;
            if(frame.Type==K.Help&&frame.Token==Guid.Empty){
                bool opened=!s.AdminSupportHelp;
                s.AdminSupportHelp=true;SupportSend(s,K.HelpOpen,"Help requested.");
                if(opened)foreach(var op in _sessionsById.Values.Where(SupportOperator))
                    SupportSend(op,K.Result,SupportText(s.PlayerName,32)+" requests admin help.");
            } else if(frame.Type==K.CancelHelp&&frame.Token==Guid.Empty){
                s.AdminSupportHelp=false;SupportSend(s,K.HelpClosed,"Help request closed.");
            } else if(frame.Type==K.Accept||frame.Type==K.Decline) {
                SupportPrune();
                if(!_supportInvites.TryGetValue(s,out var move)||move.Token!=frame.Token)return;
                _supportInvites.Remove(s); // consume exactly once, also when the final checks fail
                if(frame.Type==K.Decline){
                    SupportSend(s,K.Result,"Invitation declined.");SupportSend(move.Admin,K.Result,"Player declined the invitation.");return;
                }
                var answer=SupportRelocate(move);
                SupportSend(s,K.Result,answer.Message);SupportSend(move.Admin,K.Result,answer.Message);
            }
        }

        private void SupportPrune()
        {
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
            registry.AddRead("support.players",(s,r)=>SupportList(r,false),AdminWorkbenchRole.Operator);
            registry.AddRead("support.help",(s,r)=>SupportList(r,true),AdminWorkbenchRole.Operator);
            registry.AddWrite("support.notice",false,PrepareSupportNotice,ApplySupportNotice);
            foreach(string action in new[]{"support.visit","support.bring","support.return"})
                registry.AddWrite(action,false,PrepareSupportMove,ApplySupportMove);
        }

        private AdminWorkbenchReply SupportList(AdminWorkbenchRequest r,bool helpOnly)
        {
            try {
                var q=AdminRosterWire.ReadQuery(r.Payload);
                var list=_sessionsById.Values.Where(s=>SupportPeer(s)&&(!helpOnly||s.AdminSupportHelp))
                    .Select(s=>Database.Players.TryGetValue(s.PlayerId,out var p)?p:null).Where(p=>p!=null)
                    .Where(p=>RosterMatches(q.Query,p.Name,p.PlayerId.ToString("N")))
                    .OrderBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).ThenBy(p=>p.PlayerId).ToArray();
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,helpOnly?"Open help requests":"Connected players",
                    AdminRosterWire.WritePlayers(new AdminRosterPage<AdminPlayerCard>{Rows=list.Skip(q.Offset).Take(q.Limit).Select(RosterCard).ToArray(),Total=list.Length,Offset=q.Offset}));
            }catch(InvalidDataException){return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Invalid player query.");}
        }

        private static AdminWorkbenchPrepared SupportBlock(string text) => new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,text));
        private AdminWorkbenchPrepared PrepareSupportNotice(WorldClientSession s,AdminWorkbenchRequest r)
        {
            if(!SupportOperator(s)||!AdminSupportWire.ReadNotice(r.Payload,out var id,out var text,out bool all,out bool warning))return SupportBlock("Invalid support notice.");
            WorldClientSession target=all?null:RosterPlayingPeer(id);
            if(!all&&!SupportPeer(target))return SupportBlock("Recipient unavailable.");
            if(all&&!SupportAllReady())return SupportBlock("Some players are not ready for support notices.");
            var notice=new SupportNotice{Recipient=target,Text=text,All=all,Warning=warning};
            string caption=all?"Announce to all connected players":(warning?"Warn ":"Message ")+SupportText(target.PlayerName,30);
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,caption+":\n"+text),notice);
        }

        private bool SupportAllReady()=>_sessionsById.Values.Where(p=>p.Stage==PeerJoinStage.Playing).All(SupportPeer);
        private AdminWorkbenchReply ApplySupportNotice(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            var n=state as SupportNotice;
            if(!SupportOperator(s)||n==null||(!n.All&&!SupportPeer(n.Recipient))||(n.All&&!SupportAllReady()))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Recipient changed.");
            string name=SupportText(s.PlayerName,18);
            string message=SupportText(name+": "+n.Text);
            // An empty recipient has never selected a broadcast. Only explicit All can do so.
            if(n.All)foreach(var peer in _sessionsById.Values.Where(SupportPeer))SupportSend(peer,K.Notice,message);
            else SupportSend(n.Recipient,n.Warning?K.Warning:K.Notice,message);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Sent by server; reading not confirmed.");
        }

        private bool SupportShore(WorldClientSession s)
        {
            long now=ClockMs;
            return SupportPeer(s)&&s.AdminBodyFlight==null&&!s.IsRelocating&&s.NativeRescue==null&&s.AboardBoatIndex==0&&
                s.HasMirrorPose&&s.MirrorPoseAt<=now&&now-s.MirrorPoseAt<=5000&&
                s.MirrorPoseBubble==s.Routing.BubbleId&&s.MirrorPoseEpoch==s.Routing.BubbleEpoch&&
                IsReasonablePos(s.Routing.RealPos)&&Database.Players.TryGetValue(s.PlayerId,out var p)&&
                p.SupportKind==SupportAnchorKind.Shore&&p.HasCompletedInitialSpawn&&!p.IsSleeping&&!PendingTradeTouchesPlayer(s.PlayerId);
        }

        // Initial release is surveyed-pier only. Never infer a collider or deck landing from an arbitrary pose.
        private bool SupportPort(WorldClientSession s,out int result)
        {
            result=-1;if(!SupportShore(s)||Ports==null)return false;
            float best=25f*25f;
            foreach(var port in Ports.GetAllPorts()){
                if(!Ports.HasSurveyedAnchorage(port.PortIndex))continue;
                var berths=Ports.GetBerthsForPort(port.PortIndex);
                if(berths==null||berths.Count==0)continue;
                Vector3 dock=berths[0].ToBerth().PlayerDockPos;
                if(!IsFinite(dock)||dock==Vector3.zero)continue;
                Vector3 safe=dock+new Vector3(0,0.5f,0);
                float distance=(s.Routing.RealPos-safe).sqrMagnitude;
                if(distance<=best){best=distance;result=port.PortIndex;}
            }
            return result>=0;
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
            p.MoverFence=SupportFence(p.Mover);p.PeerFence=SupportFence(p.Peer);
            if(!Ports.TryGetPort(p.Port,out var port))return SupportBlock("Port unavailable.");
            return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                (r.ActionId=="support.bring"?"Invite "+SupportText(p.Mover.PlayerName,30)+" to pier ":r.ActionId=="support.return"?"Return to pier ":"Visit player at pier ")+port.Name+
                (r.ActionId=="support.bring"?". Requires their consent.":p.ReturnPort<0&&r.ActionId=="support.visit"?". No return anchor.":".")+
                "\nOnly one player moves; no vessel relocation."),p);
        }

        private bool SupportMoveCurrent(SupportMove p)
        {
            if(p==null||p.WorldEpoch!=Database.WorldEpoch||p.Acl!=Identity.WorkbenchAclRevision||p.Until<=ClockMs||
                !SupportOperator(p.Admin)||!SupportShore(p.Mover)||!SupportShore(p.Peer)||
                p.MoverFence!=SupportFence(p.Mover)||p.PeerFence!=SupportFence(p.Peer))return false;
            if(p.Action=="support.return")return _supportReturn.TryGetValue(p.Admin,out var anchor)&&anchor.Item1==p.Port&&
                anchor.Item2==p.Admin.PlayerPoseEpoch&&anchor.Item3==Database.WorldEpoch;
            return SupportPort(p.Action=="support.bring"?p.Admin:p.Peer,out int port)&&port==p.Port;
        }

        private AdminWorkbenchReply ApplySupportMove(WorldClientSession s,AdminWorkbenchRequest r,object state)
        {
            var p=state as SupportMove;SupportPrune();
            if(p==null||p.Admin!=s||p.Operation!=RosterOperation(s,r)||!SupportMoveCurrent(p))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player or pier changed; refresh.");
            if(p.Action!="support.bring")return SupportRelocate(p);
            if(_supportInvites.ContainsKey(p.Mover))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Invitation already pending.");
            p.Token=Guid.NewGuid(); _supportInvites.Add(p.Mover,p);
            if(!Ports.TryGetPort(p.Port,out var port))return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Port unavailable.");
            SupportSend(p.Mover,K.Invite,SupportText(s.PlayerName,24)+" invites you to "+SupportText(port.Name,30)+" pier.",p.Token);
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
                if(p.ReturnPort>=0)_supportReturn[p.Admin]=Tuple.Create(p.ReturnPort,p.Admin.PlayerPoseEpoch,Database.WorldEpoch);
            }else if(p.Action=="support.return")_supportReturn.Remove(p.Admin);
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Player relocation committed; arrival not yet confirmed.");
        }
    }


}

