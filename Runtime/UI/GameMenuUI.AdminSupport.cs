using System;
using System.Collections.Generic;
using SailwindCoop.Net;
using UnityEngine;
using K=SailwindCoop.Net.AdminSupportWire.Kind;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private bool _helpRequestOpen;
        private string _helpRequestDraft = "";
        private string _helpRequestError = "";
        private DedicatedClientSession _helpRequestSession;
        private long _helpRequestJoinTicket = long.MinValue;
        private int _helpRequestSeq = -1;

        private bool HelpRequestTypingActive => _helpRequestOpen && _helpRequestSession != null && !_helpRequestSession.SupportReportBusy;

        private void ResetHelpRequestComposer()
        {
            _helpRequestOpen = false;
            _helpRequestDraft = "";
            _helpRequestError = "";
            _helpRequestSession = null;
            _helpRequestJoinTicket = long.MinValue;
            _helpRequestSeq = -1;
        }

        private void SyncHelpRequestSubPage()
        {
            if (!_helpRequestOpen) return;
            var s = AdminWorldSession();
            if (s == null || !ReferenceEquals(s, _helpRequestSession) || s.JoinTicket != _helpRequestJoinTicket ||
                (s.SupportHelpOpen && !s.SupportReportBusy))
            {
                ResetHelpRequestComposer();
            }
        }

        private void OpenHelpRequestComposer(DedicatedClientSession session)
        {
            if (session == null || !session.SupportAvailable || session.SupportReportBusy) return;
#if EMBEDDED_HOST
            _window?.CloseHostSetup();
            _hostControlsOpen = false;
#endif
            PlayUiSound(UISounds.buttonClick);
            _typing = false;
            _helpOpen = false;
            _crew.Close();
            _steamInvites = null;
            _helpRequestOpen = true;
            _helpRequestDraft = "";
            _helpRequestError = "";
            _helpRequestSession = session;
            _helpRequestJoinTicket = session.JoinTicket;
            _helpRequestSeq = session.SupportReportSeq;
            Refresh();
        }

        private void CloseHelpRequestComposer()
        {
            PlayUiSound(UISounds.buttonBack);
            ResetHelpRequestComposer();
            Refresh();
        }

        private void SubmitHelpRequestComposer()
        {
            var s = AdminWorldSession();
            if (s == null || !ReferenceEquals(s, _helpRequestSession) || s.JoinTicket != _helpRequestJoinTicket)
            {
                ResetHelpRequestComposer();
                Refresh();
                return;
            }
            if (s.SupportReportBusy) return;
            if (!s.BeginSupportReport(_coop, _helpRequestDraft, out string error))
            {
                _helpRequestError = error;
                Refresh();
                return;
            }
            _helpRequestError = "";
            _helpRequestSeq = s.SupportReportSeq;
            PlayUiSound(UISounds.buttonClick);
            Refresh();
        }

        private void ReadHelpRequestTyping()
        {
            if (!_helpRequestOpen) return;
            var s = AdminWorldSession();
            if (s == null || !ReferenceEquals(s, _helpRequestSession) || s.JoinTicket != _helpRequestJoinTicket)
            {
                ResetHelpRequestComposer();
                _refreshAt = 0f;
                return;
            }
            if (s.SupportReportBusy) return;
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                PlayUiSound(UISounds.buttonBack);
                ResetHelpRequestComposer();
                _typingEndedFrame = Time.frameCount;
                _refreshAt = 0f;
                return;
            }
            bool control = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            string before = _helpRequestDraft;
            if (control && Input.GetKeyDown(KeyCode.V))
            {
                int space = Math.Max(0, SupportReportWire.MaxDescriptionChars - _helpRequestDraft.Length);
                if (space > 0)
                    _helpRequestDraft += CleanHelpInput(GUIUtility.systemCopyBuffer, space);
            }
            foreach (char c in Input.inputString)
            {
                if (c == '\b')
                {
                    int length = _helpRequestDraft.Length;
                    if (length > 0)
                    {
                        bool pair = length > 1 && char.IsSurrogatePair(_helpRequestDraft[length - 2], _helpRequestDraft[length - 1]);
                        _helpRequestDraft = _helpRequestDraft.Substring(0, length - (pair ? 2 : 1));
                    }
                }
                else if (c == '\r' || c == '\n')
                {
                    if (shift)
                    {
                        if (_helpRequestDraft.Length < SupportReportWire.MaxDescriptionChars)
                            _helpRequestDraft += '\n';
                    }
                    else
                    {
                        SubmitHelpRequestComposer();
                        return;
                    }
                }
                else if (c != '<' && c != '>' && !char.IsControl(c) &&
                         _helpRequestDraft.Length < SupportReportWire.MaxDescriptionChars)
                {
                    _helpRequestDraft += c;
                }
            }
            if (_helpRequestDraft != before)
            {
                _helpRequestError = "";
                _refreshAt = 0f;
            }
        }

        private static string CleanHelpInput(string value, int limit)
        {
            if (limit <= 0 || string.IsNullOrEmpty(value)) return "";
            var sb = new System.Text.StringBuilder(Math.Min(value.Length, limit));
            for (int i = 0; i < value.Length && sb.Length < limit; i++)
            {
                char c = value[i];
                if (c == '\r')
                {
                    if (i + 1 < value.Length && value[i + 1] == '\n') i++;
                    sb.Append('\n');
                    continue;
                }
                if (c == '<' || c == '>') continue;
                if (c == '\n') { sb.Append('\n'); continue; }
                if (c == '\t') { sb.Append(' '); continue; }
                if (!char.IsControl(c)) sb.Append(c);
            }
            return sb.ToString();
        }

        private string BuildHelpRequestSubPage(List<Entry> rows, out Entry primary)
        {
            var s = AdminWorldSession();
            if (s == null || !ReferenceEquals(s, _helpRequestSession) || s.JoinTicket != _helpRequestJoinTicket)
            {
                ResetHelpRequestComposer();
                primary = default;
                return "Session changed.";
            }
            if (s.SupportHelpOpen && !s.SupportReportBusy)
            {
                ResetHelpRequestComposer();
                _refreshAt = 0f;
                primary = default;
                return s.SupportReportStatus.Length > 0 ? s.SupportReportStatus : "Help request sent.";
            }
            if (!s.SupportReportBusy && s.SupportReportSeq != _helpRequestSeq && !string.IsNullOrEmpty(s.SupportReportStatus))
            {
                _helpRequestSeq = s.SupportReportSeq;
                _helpRequestError = s.SupportReportStatus;
            }

            _heading = "Request admin help";
            _helpLayout = true;
            _rowsFromTop = false;

            bool busy = s.SupportReportBusy;
            string caret = !busy && ((int)(Time.unscaledTime * 2f) % 2 == 0) ? "_" : "";
            string shown = _helpRequestDraft;
            // Keep the end of long drafts visible so the caret stays on the parchment.
            const int MaxVisibleChars = 220;
            const int MaxVisibleLines = 5;
            bool clipped = false;
            if (shown.Length > MaxVisibleChars)
            {
                shown = shown.Substring(shown.Length - MaxVisibleChars);
                clipped = true;
            }
            int lineCount = 1;
            int cutIndex = -1;
            for (int i = shown.Length - 1; i >= 0; i--)
            {
                if (shown[i] == '\n')
                {
                    lineCount++;
                    if (lineCount > MaxVisibleLines)
                    {
                        cutIndex = i + 1;
                        break;
                    }
                }
            }
            if (cutIndex >= 0)
            {
                shown = shown.Substring(cutIndex);
                clipped = true;
            }
            if (clipped) shown = "..." + shown;

            string note =
#if !THUNDERSTORE
                "Client logs and diagnostics attach automatically.";
#else
                "Message will be sent to the server admin.";
#endif

            string statusLine = busy
                ? s.SupportReportStatus
                : (!string.IsNullOrEmpty(_helpRequestError) ? _helpRequestError : note);

            if (!busy && _helpRequestDraft.Length > 0)
                rows.Add(new Entry("Clear text", () => { _helpRequestDraft = ""; _helpRequestError = ""; Refresh(); }));

            bool canSend = !busy && !string.IsNullOrWhiteSpace(_helpRequestDraft);
            primary = new Entry(busy ? "Sending..." : "Send help request", SubmitHelpRequestComposer, canSend);

            return "Describe your problem (" + _helpRequestDraft.Length + "/" + SupportReportWire.MaxDescriptionChars + "):\n" +
                   (shown.Length == 0 ? "(type or Ctrl+V)" + caret : shown + caret) + "\n\n" +
                   statusLine;
        }

        // Ordinary players have only their current help request and one incoming invitation.
        // Capture the session so an old button can't send to a replacement connection.
        private void AddPlayerSupportEntries(List<Entry> rows)
        {
            var s=AdminWorldSession();
            if(s==null||!s.SupportAvailable)return;
            long join=s.JoinTicket;
            bool Same()=>ReferenceEquals(s,AdminWorldSession())&&join==s.JoinTicket;
            void Send(K kind,Guid token=default){if(Same())s.SendSupport(kind,token);Refresh();}
            Guid invite=s.SupportInvite;
            if(invite!=Guid.Empty){
                if(s.SupportInviteWaiting)rows.Add(new Entry("Waiting for response",()=>{},false));
                else{
                    rows.Add(new Entry("Accept shown teleport",()=>Send(K.Accept,invite)));
                    rows.Add(new Entry("Decline shown teleport",()=>Send(K.Decline,invite)));
                }
                return;
            }
            if(s.SupportHelpOpen){
                rows.Add(new Entry("Cancel admin help",()=>Send(K.CancelHelp)));
                return;
            }
            if(s.SupportReportAvailable){
                rows.Add(new Entry(s.SupportReportBusy?"Sending admin help...":"Request admin help",
                    ()=>{if(Same()&&!s.SupportReportBusy)OpenHelpRequestComposer(s);},
                    !s.SupportReportBusy));
                return;
            }
            rows.Add(new Entry("Request admin help",()=>Send(K.Help)));
        }
        // While a consent is offered, the native caption belongs to that consent
        // alone. Connection text, unrelated notices and warnings never push it off.
        private string PlayerSupportCaption(string fallback)
        {
            var s=AdminWorldSession();
            if(s==null||!s.SupportAvailable)return fallback;
            if(s.SupportInvite!=Guid.Empty)return "Admin teleport invitation\n"+s.SupportInviteText+
                (s.SupportInviteWaiting?"\nResponse sent; waiting.":"");
            return fallback+(!string.IsNullOrEmpty(s.SupportMessage)?"\n"+s.SupportMessage:"");
        }

        private readonly Dictionary<string,AdminSupportSubmission> _supportSubmitted=new Dictionary<string,AdminSupportSubmission>();
        private bool _supportDismissReview;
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
        private sealed class DetachedSupportTeleport
        {
            internal DedicatedClientSession Session;
            internal string Scope;
            internal long JoinTicket;
            internal AdminWorkbenchRequest Request;
            internal float Until;
        }
        private DetachedSupportTeleport _supportTeleportPending;

        partial void RegisterAdminPlayerSupportPages(List<AdminPage> pages) =>
            pages.Add(new AdminPage("Player support","support.players",BuildAdminSupport,ResetAdminSupportPage,BeginAdminSupportPage,BackAdminSupport,AdminWindowSection.Players));

        private void ResetAdminSupportPage(){
            _supportRequest=_supportOp=_supportPreview=Guid.Empty;_supportAction=_supportStatus="";
            _supportPlayer=null;_supportPlayers=null;_supportReview=null;
            _supportHelpOnly=_supportDismissReview=false;_supportOffset=_supportMenuIndex=0;
        }
        private void BeginAdminSupportPage(){
            if(_supportSubmitted.TryGetValue(SupportScope,out var sub)){_supportAction=sub.Action;_supportOp=sub.Operation;_supportStatus="Previous outcome unknown. Check status.";}
            else SupportQuery();
        }
        private void OpenRosterPlayerSupport(AdminPlayerCard player, Action<AdminPlayerCard> action)
        {
            var page=AdminPages.Find(p=>p.RequiredActionId=="support.players");
            if(page==null||player==null||!player.Online||player.Stage!="Playing")return;
            OpenAdminLeaf(page,()=>{
                if(_supportSubmitted.ContainsKey(SupportScope)){BeginAdminSupportPage();return;}
                _supportPlayer=player;_supportStatus="";action?.Invoke(player);
            });
        }
        private void SupportQuery(){
            _supportReview=null;_supportPlayer=null;_supportPlayers=null;_supportMenuIndex=0;
            SupportRequest(_supportHelpOnly?"support.help":"support.players",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeQuery(_supportOffset,AdminRosterWire.MaxRows));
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
            bool deck=phase==AdminWorkbenchPhase.Apply&&action==AdminDeckTeleportWire.Action;
            bool direct=phase==AdminWorkbenchPhase.Apply&&action==AdminPlayerTeleportWire.Action;
            if(deck||direct)
            {
                // CloseAdminMenuToGame checks the original grant and native cursor close.
                // ResetAdminSupportPage clears fields, so capture the exact confirmed request now.
                var session=_coop.Dedicated;
                CloseAdminMenuToGame(()=>DispatchSupportTeleportAfterClose(session,scope,req,deck));
                return;
            }
            if(!c.Send(req)){_supportStatus="Request not sent.";return;}
            if(phase==AdminWorkbenchPhase.Apply)_supportSubmitted[scope]=new AdminSupportSubmission(req.OperationId,req.RunId,req.PreviewId,action);
            if(phase==AdminWorkbenchPhase.Status&&sub!=null){sub.BeginStatus();_supportDismissReview=false;}
            _supportRequest=req.RequestId;_supportPhase=phase;_supportTimeout=Time.unscaledTime+15f;_supportStatus="Waiting for server...";
        }
        private void DispatchSupportTeleportAfterClose(DedicatedClientSession session,string scope,AdminWorkbenchRequest req,bool deck)
        {
            var client=session?.AdminWorkbench;
            string action=deck?AdminDeckTeleportWire.Action:AdminPlayerTeleportWire.Action;
            bool ready=ReferenceEquals(_coop.Dedicated,session)&&session!=null&&scope.Length!=0&&scope==session.AdminReceiptScopeKey&&
                client?.Grant?.RunId==req.RunId&&client.HasAction(action)&&_supportTeleportPending==null&&
                !_supportSubmitted.ContainsKey(scope)&&_supportSubmitted.Count<16&&!GameState.inCursorMenu&&
                !_coop.ModalOverlayOpen&&!_coop.MenuTypingText&&!CoopKeybinds.SuppressGameplayInput;
            var outcome=AdminTeleportHandoff.Dispatch(req,action,ready,
                (op,run)=>deck?session.ExpectDeckTeleport(op,run):session.ExpectDirectTeleport(op,run),
                sub=>_supportSubmitted.Add(scope,sub),r=>client.Send(r),
                op=>{if(deck)session.ForgetExpectedDeckTeleport(op);else session.ForgetExpectedDirectTeleport(op);});
            switch(outcome)
            {
                case AdminTeleportHandoffResult.Sent:
                    _supportTeleportPending=new DetachedSupportTeleport{Session=session,Scope=scope,JoinTicket=session.JoinTicket,Request=req,Until=Time.unscaledTime+15f};
                    _coop.NotifyAdminObservation("Teleport requested. Waiting for the server."); break;
                case AdminTeleportHandoffResult.Uncertain:
                    _coop.NotifyAdminObservation("Teleport outcome unknown. Check status in Player support before retrying."); break;
                case AdminTeleportHandoffResult.NativeNotReady:
                    _coop.NotifyAdminObservation("Teleport not sent. Return to your settled character and reopen Admin tools."); break;
                default:
                    _coop.NotifyAdminObservation("Teleport not sent. Admin access or menu context changed."); break;
            }
        }
        private void TickDetachedSupportTeleport()
        {
            var pending=_supportTeleportPending;if(pending==null)return;
            var session=pending.Session;
            if(!ReferenceEquals(_coop.Dedicated,session)||session.JoinTicket!=pending.JoinTicket||session.AdminReceiptScopeKey!=pending.Scope)
            { _supportTeleportPending=null;return; }
            var request=pending.Request;
            if(session.AdminWorkbench.TryTake(request.RequestId,out var reply,out bool fromServer))
            {
                _supportTeleportPending=null;
                if(_supportSubmitted.TryGetValue(pending.Scope,out var sub)&&sub.Operation==request.OperationId&&sub.Run==request.RunId&&
                    sub.Preview==request.PreviewId&&sub.Action==request.ActionId&&sub.Observe(AdminWorkbenchPhase.Apply,reply.Code,fromServer,reply.PreviewId))
                {
                    session.ForgetExpectedDirectTeleport(sub.Operation);session.ForgetExpectedDeckTeleport(sub.Operation);
                    _supportSubmitted.Remove(pending.Scope);
                    if(_supportOp==sub.Operation)_supportOp=Guid.Empty;
                }
                _supportStatus=reply.Message;
                _coop.NotifyAdminObservation(string.IsNullOrEmpty(reply.Message)?"Teleport: "+reply.Code:reply.Message);
                if(_adminWindowOpen)Refresh();
            }
            else if(Time.unscaledTime>=pending.Until)
            {
                _supportTeleportPending=null;
                _coop.NotifyAdminObservation("Teleport outcome unknown. Check status in Player support before retrying.");
            }
        }
        private void SupportPoll(){
            if(_supportRequest==Guid.Empty)return;
            if(_coop.Dedicated.AdminWorkbench.TryTake(_supportRequest,out var answer,out bool receivedFromServer)){
                _supportRequest=Guid.Empty;_supportStatus=answer.Message;
                try{
                    if(_supportPhase==AdminWorkbenchPhase.Query&&answer.Code==AdminWorkbenchCode.Ok)_supportPlayers=AdminRosterWire.ReadPlayers(answer.Payload);
                    if(_supportPhase==AdminWorkbenchPhase.Prepare){
                        _supportPreview=answer.Code==AdminWorkbenchCode.Prepared?answer.PreviewId:Guid.Empty;
                        _supportReview=new AdminRosterPreviewReview(answer.Message);
                    }
                    if(_supportPhase==AdminWorkbenchPhase.Apply||_supportPhase==AdminWorkbenchPhase.Status){
                        _supportReview=null;_supportPreview=Guid.Empty;_supportDismissReview=false;
                        if(_supportSubmitted.TryGetValue(SupportScope,out var sub)&&
                            sub.Observe(_supportPhase,answer.Code,receivedFromServer,answer.PreviewId)){
                            // Known terminal receipt retires the unstarted expectation
                            // immediately; an already-projected native lease still owns
                            // motion up to its own Result, never this UI reply.
                            _coop.Dedicated.ForgetExpectedDirectTeleport(sub.Operation);
                            _coop.Dedicated.ForgetExpectedDeckTeleport(sub.Operation);
                            _supportSubmitted.Remove(SupportScope);_supportOp=Guid.Empty;
                        }else if(!receivedFromServer||answer.Code!=AdminWorkbenchCode.Unknown&&answer.Code!=AdminWorkbenchCode.Pending)
                            _supportStatus+="\nOriginal outcome unresolved. Check status again.";
                    }
                }catch(Exception){_supportStatus="Invalid server response.";_supportPreview=Guid.Empty;_supportReview=null;}
            }else if(Time.unscaledTime>=_supportTimeout){
                _supportRequest=Guid.Empty;_supportPreview=Guid.Empty;_supportReview=null;
                _supportStatus=_supportPhase==AdminWorkbenchPhase.Apply?"Outcome unknown. Check status.":"Request timed out.";
            }
        }
        private void PrepareSupport(string action,byte[] data){
            if((action==AdminPlayerTeleportWire.Action||action==AdminDeckTeleportWire.Action||action=="support.visit")&&_coop.AdminFreeBodyRelocationBlocked){
                _supportStatus="Stop Character flight, land at your chosen position and wait for confirmation before teleporting.";
                Refresh();return;
            }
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
            if(_supportDismissReview){_supportDismissReview=false;return true;}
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
            string scope=SupportScope;
            if(_supportSubmitted.TryGetValue(scope,out var submission)){
                bool SameSubmission()=>scope==SupportScope&&_supportSubmitted.TryGetValue(scope,out var current)&&ReferenceEquals(current,submission);
                if(_supportTeleportPending?.Scope==scope&&_supportTeleportPending.Request.OperationId==submission.Operation)
                    return "Waiting for the existing teleport request. No second command was sent.";
                if(_supportDismissReview&&submission.MayDismiss){
                    rows.Add(AdminEntry("Discard local receipt",submission.Action,()=>{
                        if(_supportDismissReview&&SameSubmission()&&submission.MayDismiss){
                            _supportSubmitted.Remove(scope);_supportDismissReview=false;
                            _supportOp=Guid.Empty;_supportPreview=Guid.Empty;_supportAction="";
                            _supportStatus="Previous outcome remains unknown. Nothing was repeated.";
                            Refresh();
                        }
                    }));
                    return "Check the actual player/world first.\nDiscard only this uncertain local receipt.\nThis does not undo or repeat the command.\nBack cancels.";
                }
                rows.Add(AdminEntry("Check status",submission.Action,()=>SupportRequest(submission.Action,AdminWorkbenchPhase.Status)));
                if(submission.MayDismiss)rows.Add(AdminEntry("Review unknown receipt",submission.Action,()=>{if(SameSubmission()){_supportDismissReview=true;Refresh();}}));
                return _supportStatus;
            }
            if(_supportReview!=null){
                var review=_supportReview;int page=review.PageIndex;Guid preview=_supportPreview,op=_supportOp;string action=_supportAction;
                string caption=review.RenderPage();
                SetPager(page,review.PageCount,delta=>{if(_supportReview==review)review.Move(page,delta);Refresh();});
                if(preview!=Guid.Empty&&review.CanConfirm(page))
                    primary=AdminEntry("Confirm & apply",action,()=>{
                        if(_supportReview==review&&review.CanConfirm(page)&&preview==_supportPreview&&op==_supportOp&&action==_supportAction)
                            SupportRequest(action,AdminWorkbenchPhase.Apply);
                    });
                rows.Add(new Entry("Cancel preview",()=>{if(_supportReview==review){_supportReview=null;_supportPreview=Guid.Empty;_supportOp=Guid.Empty;Refresh();}}));
                return caption;
            }
            var entries=new List<Entry>();
            if(_supportPlayer!=null){
                var p=_supportPlayer;
                entries.Add(AdminEntry("Send message","support.notice",()=>TypeSupportNotice(p.Id,false,false)));
                entries.Add(AdminEntry("Warn player","support.notice",()=>TypeSupportNotice(p.Id,false,true)));
                if(_coop.AdminFreeBodyDetached)
                    entries.Add(AdminEntry("Stop Character flight",AdminFreeBodyFlightWire.Fly,()=>{
                        _coop.FreeBodyAdmin.Stop("Character flight disabled.");
                        _supportStatus="Land at your chosen position before teleporting.";
                        Refresh();
                    }));
                entries.Add(AdminEntry("Teleport me to player",AdminPlayerTeleportWire.Action,()=>PrepareSupport(AdminPlayerTeleportWire.Action,p.Id.ToByteArray())));
                entries.Add(AdminEntry("Teleport me onto player deck",AdminDeckTeleportWire.Action,()=>PrepareSupport(AdminDeckTeleportWire.Action,p.Id.ToByteArray())));
                entries.Add(AdminEntry("Visit at nearby pier","support.visit",()=>PrepareSupport("support.visit",p.Id.ToByteArray())));
                entries.Add(AdminEntry("Invite to my pier","support.bring",()=>PrepareSupport("support.bring",p.Id.ToByteArray())));
                PaginateEntries(entries,rows,ref _supportMenuIndex,delta=>{_supportMenuIndex+=delta;Refresh();});
                return p.Name+" #"+p.NetId+"\nID "+p.Id.ToString("N")+"\nCrew: "+p.CrewName+
                    (p.CrewId!=Guid.Empty?"\nCrew ID "+p.CrewId.ToString("N"):"")+"\n"+(p.HasPose?"Position snapshot "+p.RealPos.ToString():"Position unavailable (no fresh pose)")+"\n"+_supportStatus;
            }
            entries.Add(new Entry(_supportHelpOnly?"Show all players":"Open help requests",()=>{_supportHelpOnly=!_supportHelpOnly;_supportOffset=0;SupportQuery();}));
            entries.Add(new Entry("Refresh",SupportQuery));
            entries.Add(AdminEntry("Announce to everyone","support.notice",()=>TypeSupportNotice(Guid.Empty,true,false)));
            entries.Add(AdminEntry("Return to previous pier","support.return",()=>PrepareSupport("support.return",Guid.Empty.ToByteArray())));
            if(_supportPlayers!=null){
                foreach(var p in _supportPlayers.Rows){var target=p;entries.Add(AdminWindowRecord(new Entry(target.Name+" #"+target.NetId,()=>{_supportPlayer=target;_supportMenuIndex=0;_supportStatus="";Refresh();}),target.Stage+" | "+target.CrewName));}
                if(_supportOffset>0)entries.Add(new Entry("Previous players",()=>{_supportOffset=Math.Max(0,_supportOffset-AdminRosterWire.MaxRows);SupportQuery();}));
                if(_supportOffset+_supportPlayers.Rows.Length<_supportPlayers.Total)entries.Add(new Entry("Next players",()=>{_supportOffset+=AdminRosterWire.MaxRows;SupportQuery();}));
            }
            PaginateEntries(entries,rows,ref _supportMenuIndex,delta=>{_supportMenuIndex+=delta;Refresh();});
            return (_supportHelpOnly?"Open help requests":"Connected players")+"\n"+_supportStatus;
        }
    }
}
