using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;
using K=SailwindCoop.Net.AdminSupportWire.Kind;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        // Ordinary players have only their current help request and one incoming invitation.
        // Capture the session so an old button can't send to a replacement connection.
        private void AddPlayerSupportEntries(List<Entry> rows)
        {
            var s=AdminWorldSession();
            if(s==null||!s.SupportAvailable)return;
            long join=s.JoinTicket;
            bool Same()=>ReferenceEquals(s,AdminWorldSession())&&join==s.JoinTicket;
            void Send(K kind,Guid token=default){if(Same())s.SendSupport(kind,token);Refresh();}
            K help=s.SupportHelpOpen?K.CancelHelp:K.Help;
            rows.Add(new Entry(help==K.CancelHelp?"Cancel admin help":"Request admin help",()=>Send(help)));
            Guid invite=s.SupportInvite;
            if(invite!=Guid.Empty){
                rows.Add(new Entry("Accept admin teleport",()=>Send(K.Accept,invite)));
                rows.Add(new Entry("Decline admin teleport",()=>Send(K.Decline,invite)));
            }
        }
        private string PlayerSupportMessage()
        {
            var s=AdminWorldSession();
            return s!=null&&s.SupportAvailable&&!string.IsNullOrEmpty(s.SupportMessage)?"\n"+s.SupportMessage:"";
        }

        private sealed class SupportSubmission { internal Guid Operation,Run; internal string Action; }
        private readonly Dictionary<string,SupportSubmission> _supportSubmitted=new Dictionary<string,SupportSubmission>();
        private string SupportScope=>_coop.Dedicated?.AdminReceiptScopeKey??"";
        private Guid _supportRequest,_supportOp,_supportPreview;
        private AdminWorkbenchPhase _supportPhase;
        private string _supportAction="",_supportStatus="";
        private float _supportTimeout;
        private bool _supportHelpOnly;
        private int _supportOffset,_supportMenuIndex;
        private AdminRosterPage<AdminPlayerCard> _supportPlayers;
        private AdminPlayerCard _supportPlayer;
        private AdminRosterPreviewReview _supportReview;

        partial void RegisterAdminPlayerSupportPages(List<AdminPage> pages) =>
            pages.Add(new AdminPage("Player support","support.players",BuildAdminSupport,ResetAdminSupportPage,BeginAdminSupportPage,BackAdminSupport));

        private void ResetAdminSupportPage(){
            _supportRequest=_supportOp=_supportPreview=Guid.Empty;_supportAction=_supportStatus="";
            _supportPlayer=null;_supportPlayers=null;_supportReview=null;
            _supportHelpOnly=false;_supportOffset=_supportMenuIndex=0;
        }
        private void BeginAdminSupportPage(){
            if(_supportSubmitted.TryGetValue(SupportScope,out var sub)){_supportAction=sub.Action;_supportOp=sub.Operation;_supportStatus="Previous outcome unknown. Check status.";}
            else SupportQuery();
        }
        private void SupportQuery(){
            _supportReview=null;_supportPlayer=null;_supportPlayers=null;_supportMenuIndex=0;
            SupportRequest(_supportHelpOnly?"support.help":"support.players",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeQuery(_supportOffset,4));
        }
        private void SupportRequest(string action,AdminWorkbenchPhase phase,byte[] payload=null)
        {
            if(_supportRequest!=Guid.Empty)return;
            var c=_coop.Dedicated?.AdminWorkbench;var grant=c?.Grant;
            if(grant==null||!c.HasAction(action)){_supportStatus="Action unavailable.";return;}
            string scope=SupportScope; _supportSubmitted.TryGetValue(scope,out var sub);
            if(phase!=AdminWorkbenchPhase.Query&&(scope.Length==0||phase!=AdminWorkbenchPhase.Status&&sub!=null)){
                _supportStatus="Resolve the previous operation first.";return;
            }
            if(phase==AdminWorkbenchPhase.Apply&&_supportSubmitted.Count>=16){_supportStatus="Receipt capacity reached.";return;}
            var req=new AdminWorkbenchRequest{ActionId=action,Phase=phase,Payload=payload??Array.Empty<byte>(),
                RequestId=Guid.NewGuid(),RunId=phase==AdminWorkbenchPhase.Status&&sub!=null?sub.Run:grant.RunId,
                OperationId=phase==AdminWorkbenchPhase.Query?Guid.Empty:_supportOp,
                PreviewId=phase==AdminWorkbenchPhase.Apply?_supportPreview:Guid.Empty};
            if(!c.Send(req)){_supportStatus="Request not sent.";return;}
            if(phase==AdminWorkbenchPhase.Apply)_supportSubmitted[scope]=new SupportSubmission{Action=action,Operation=req.OperationId,Run=req.RunId};
            _supportRequest=req.RequestId;_supportPhase=phase;_supportTimeout=Time.unscaledTime+15f;_supportStatus="Waiting for server...";
        }
        private void SupportPoll(){
            if(_supportRequest==Guid.Empty)return;
            if(_coop.Dedicated.AdminWorkbench.TryTake(_supportRequest,out var answer)){
                _supportRequest=Guid.Empty;_supportStatus=answer.Message;
                try{
                    if(_supportPhase==AdminWorkbenchPhase.Query&&answer.Code==AdminWorkbenchCode.Ok)_supportPlayers=AdminRosterWire.ReadPlayers(answer.Payload);
                    if(_supportPhase==AdminWorkbenchPhase.Prepare){
                        _supportPreview=answer.Code==AdminWorkbenchCode.Prepared?answer.PreviewId:Guid.Empty;
                        _supportReview=new AdminRosterPreviewReview(answer.Message);
                    }
                    if(_supportPhase==AdminWorkbenchPhase.Apply||_supportPhase==AdminWorkbenchPhase.Status){
                        _supportReview=null;_supportPreview=Guid.Empty;
                        if(answer.Code!=AdminWorkbenchCode.Unknown&&answer.Code!=AdminWorkbenchCode.Pending){
                            _supportSubmitted.Remove(SupportScope);_supportOp=Guid.Empty;
                        }
                    }
                }catch(Exception){_supportStatus="Invalid server response.";_supportPreview=Guid.Empty;_supportReview=null;}
            }else if(Time.unscaledTime>=_supportTimeout){
                _supportRequest=Guid.Empty;_supportPreview=Guid.Empty;_supportReview=null;
                _supportStatus=_supportPhase==AdminWorkbenchPhase.Apply?"Outcome unknown. Check status.":"Request timed out.";
            }
        }
        private void PrepareSupport(string action,byte[] data){
            if(_supportSubmitted.ContainsKey(SupportScope))return;
            var grant=_coop.Dedicated?.AdminWorkbench.Grant;if(grant==null)return;
            _supportAction=action;_supportOp=AdminWorkbenchWire.NewOperationId(grant.RunId);_supportPreview=Guid.Empty;
            SupportRequest(action,AdminWorkbenchPhase.Prepare,data);
        }
        private void TypeSupportNotice(Guid target,bool all,bool warning){
            BeginAdminTyping("",text=>{
                if(!AdminSupportWire.ValidText(text)||string.IsNullOrWhiteSpace(text)){_supportStatus="Enter plain text, without markup.";Refresh();return;}
                PrepareSupport("support.notice",AdminSupportWire.Notice(target,text,all,warning));
            },64);
        }
        private bool BackAdminSupport(){
            if(_supportRequest!=Guid.Empty&&_supportPhase==AdminWorkbenchPhase.Apply)return true;
            if(_supportSubmitted.ContainsKey(SupportScope))return false;
            if(_supportReview!=null){_supportReview=null;_supportPreview=Guid.Empty;return true;}
            if(_supportPlayer!=null){_supportPlayer=null;_supportMenuIndex=0;return true;}
            return false;
        }
        private string BuildAdminSupport(List<Entry> rows,out Entry primary)
        {
            primary=default;SupportPoll();
            if(AdminTypedText!=null)return "Enter notice:\n"+AdminTypedText;
            if(_supportRequest!=Guid.Empty)return _supportStatus;
            if(_supportSubmitted.ContainsKey(SupportScope)){
                rows.Add(AdminEntry("Check status",_supportAction,()=>SupportRequest(_supportAction,AdminWorkbenchPhase.Status)));
                return _supportStatus;
            }
            if(_supportReview!=null){
                var review=_supportReview;int page=review.PageIndex;Guid preview=_supportPreview,op=_supportOp;string action=_supportAction;
                string caption=review.RenderPage();
                SetPager(page,review.PageCount,delta=>{if(_supportReview==review)review.Move(page,delta);Refresh();});
                if(preview!=Guid.Empty&&review.CanConfirm(page))
                    rows.Add(AdminEntry("Confirm",action,()=>{
                        if(_supportReview==review&&review.CanConfirm(page)&&preview==_supportPreview&&op==_supportOp&&action==_supportAction)
                            SupportRequest(action,AdminWorkbenchPhase.Apply);
                    }));
                return caption;
            }
            var entries=new List<Entry>();
            if(_supportPlayer!=null){
                var p=_supportPlayer;
                entries.Add(AdminEntry("Send message","support.notice",()=>TypeSupportNotice(p.Id,false,false)));
                entries.Add(AdminEntry("Warn player","support.notice",()=>TypeSupportNotice(p.Id,false,true)));
                entries.Add(AdminEntry("Visit at nearby pier","support.visit",()=>PrepareSupport("support.visit",p.Id.ToByteArray())));
                entries.Add(AdminEntry("Invite to my pier","support.bring",()=>PrepareSupport("support.bring",p.Id.ToByteArray())));
                PaginateEntries(entries,rows,ref _supportMenuIndex,delta=>{_supportMenuIndex+=delta;Refresh();});
                return p.Name+"\n"+(p.HasPose?"Position "+p.RealPos.ToString():"Position unavailable")+"\n"+_supportStatus;
            }
            entries.Add(new Entry(_supportHelpOnly?"Show all players":"Open help requests",()=>{_supportHelpOnly=!_supportHelpOnly;_supportOffset=0;SupportQuery();}));
            entries.Add(new Entry("Refresh",SupportQuery));
            entries.Add(AdminEntry("Announce to everyone","support.notice",()=>TypeSupportNotice(Guid.Empty,true,false)));
            entries.Add(AdminEntry("Return to previous pier","support.return",()=>PrepareSupport("support.return",Guid.Empty.ToByteArray())));
            if(_supportPlayers!=null){
                foreach(var p in _supportPlayers.Rows){var target=p;entries.Add(new Entry(target.Name,()=>{_supportPlayer=target;_supportMenuIndex=0;_supportStatus="";Refresh();}));}
                if(_supportOffset>0)entries.Add(new Entry("Previous players",()=>{_supportOffset=Math.Max(0,_supportOffset-4);SupportQuery();}));
                if(_supportOffset+_supportPlayers.Rows.Length<_supportPlayers.Total)entries.Add(new Entry("Next players",()=>{_supportOffset+=4;SupportQuery();}));
            }
            PaginateEntries(entries,rows,ref _supportMenuIndex,delta=>{_supportMenuIndex+=delta;Refresh();});
            return (_supportHelpOnly?"Open help requests":"Connected players")+"\n"+_supportStatus;
        }
    }
}
