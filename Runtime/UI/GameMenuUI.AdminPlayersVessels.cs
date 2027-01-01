using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        // Submitted receipts survive closing/revoking this page. Only the same world and player
        // may recover one. A new preview never silently erases an uncertain Apply.
        private readonly Dictionary<string,AdminSupportSubmission> _rosterSubmitted=new Dictionary<string,AdminSupportSubmission>();
        private bool _rosterDismissReview;
        private string RosterReceiptKey => _coop.Dedicated?.AdminReceiptScopeKey ?? "";
        private bool _rosterBoats;
        private int _rosterOffset, _rosterMenuIndex, _rosterPort = -1;
        private string _rosterSearch = "", _rosterNotice = "", _rosterReason = "";
        private AdminRosterPage<AdminRosterPort> _rosterPorts;
        private bool _rosterChoosingPort;
        private int _rosterPortOffset;
        private string _rosterPortName="",_rosterPortSearch="";
        private AdminRosterPage<AdminPlayerCard> _rosterPlayers;
        private AdminRosterPage<AdminVesselCard> _rosterVessels;
        private AdminPlayerCard _rosterPlayer;
        private AdminVesselCard _rosterVessel;
        private Guid _rosterPendingId, _rosterOperation, _rosterPreviewId, _rosterTransferCrew, _rosterTransferOwner;
        private AdminWorkbenchPhase _rosterPendingPhase;
        private Guid _rosterPendingGrantRun;
        private string _rosterPendingReceiptScope="";
        private AdminSupportSubmission _rosterPendingSubmission;
        private float _rosterPendingUntil;
        private string _rosterAction = "";
        private AdminRosterPreview _rosterPreview, _rosterReviewOwner;
        private AdminRosterPreviewReview _rosterReview;
        private bool _rosterConfirmLast, _rosterTransferCrewInvalid, _rosterTransferOwnerInvalid;
        private int _rosterSpawnHullIndex;

        partial void RegisterAdminPlayerVesselPages(List<AdminPage> pages)
        {
            pages.Add(new AdminPage("Players","players.list",BuildAdminPlayersVessels,ResetAdminPlayersVessels,
                ()=>BeginAdminPlayersVessels(false),BackAdminPlayersVessels,AdminWindowSection.Players));
            pages.Add(new AdminPage("Vessels","vessels.list",BuildAdminPlayersVessels,ResetAdminPlayersVessels,
                ()=>BeginAdminPlayersVessels(true),BackAdminPlayersVessels,AdminWindowSection.Vessels));
        }

        private void ResetAdminPlayersVessels()
        {
            ResetPlayerHelpForm(true);_rosterDismissReview=false;
            _rosterPendingGrantRun=Guid.Empty;_rosterPendingReceiptScope="";_rosterPendingSubmission=null;
            _rosterBoats=false; _rosterOffset=_rosterMenuIndex=0;
            _rosterSearch=_rosterNotice=_rosterReason=_rosterAction="";
            _rosterPlayers=null; _rosterVessels=null; _rosterPlayer=null; _rosterVessel=null;
            _rosterPendingId=_rosterOperation=_rosterPreviewId=_rosterTransferCrew=_rosterTransferOwner=Guid.Empty;
            _rosterPreview=_rosterReviewOwner=null; _rosterReview=null; _rosterConfirmLast=_rosterTransferCrewInvalid=_rosterTransferOwnerInvalid=false; _rosterPort=-1; _rosterSpawnHullIndex=0; _rosterChoosingPort=false; _rosterPorts=null; _rosterPortOffset=0; _rosterPortName="";
        }
        private void BeginAdminPlayersVessels(bool boats)
        {
            _rosterBoats=boats;
            if(_rosterSubmitted.TryGetValue(RosterReceiptKey,out var submitted))
            {
                _rosterOperation=submitted.Operation; _rosterAction=submitted.Action;
                _rosterNotice="Previous outcome unknown. Check status before any new operation.";
            }
            else RosterQuery();
        }
        private string RosterListAction => _rosterBoats?"vessels.list":"players.list";
        private void RosterQuery()
        {
            if(_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            ResetPlayerHelpForm(true);
            _rosterPreview=null; _rosterPlayer=null; _rosterVessel=null; _rosterMenuIndex=0; _rosterConfirmLast=false;
            RosterSend(RosterListAction,AdminWorkbenchPhase.Query,AdminRosterWire.EncodeQuery(_rosterOffset,AdminRosterWire.MaxRows,_rosterSearch));
        }
        private void RosterSend(string action,AdminWorkbenchPhase phase,byte[] payload)
        {
            if (_rosterPendingId!=Guid.Empty) return;
            var client=_coop.Dedicated?.AdminWorkbench;
            var grant=client?.Grant;
            if(grant==null || !client.HasAction(action)) { _rosterNotice="Action unavailable."; return; }
            string receiptKey=RosterReceiptKey;
            if(phase!=AdminWorkbenchPhase.Query && receiptKey.Length==0)
            { _rosterNotice="Authenticated receipt scope unavailable.";return; }
            _rosterSubmitted.TryGetValue(receiptKey,out var submitted);
            if(phase==AdminWorkbenchPhase.Status&&(submitted==null||submitted.Operation!=_rosterOperation||submitted.Action!=action))
            { _rosterNotice="No matching original submitted operation.";return; }
            if(phase==AdminWorkbenchPhase.Apply&&(_rosterPreviewId==Guid.Empty||_rosterAction!=action||
                !AdminWorkbenchWire.IsOperationForRun(_rosterOperation,grant.RunId)))
            { _rosterNotice="Preview changed. Review again.";return; }
            if(phase==AdminWorkbenchPhase.Apply && (submitted!=null || _rosterSubmitted.Count>=16))
            { _rosterNotice="Resolve a submitted operation before applying another.";return; }
            var req=new AdminWorkbenchRequest{ActionId=action,Phase=phase,Payload=payload,RequestId=Guid.NewGuid(),
                RunId=phase==AdminWorkbenchPhase.Status?submitted.Run:grant.RunId,
                OperationId=phase==AdminWorkbenchPhase.Query?Guid.Empty:phase==AdminWorkbenchPhase.Status?submitted.Operation:_rosterOperation,
                PreviewId=phase==AdminWorkbenchPhase.Apply?_rosterPreviewId:Guid.Empty};
            if(phase==AdminWorkbenchPhase.Apply&&(action==AdminPlayerMoveWire.Action||action==AdminRosterWire.TeleportToVessel))
            {
                // Boarding and moving a vessel can both move the operator.
                // Close only our native modal before participant staging, with the
                // reviewed request captured before its form is reset. Player-only
                // evacuation and all other roster actions retain normal UI behavior.
                var session=_coop.Dedicated;long join=session.JoinTicket;
                CloseAdminMenuToGame(()=>DispatchRosterMoveAfterClose(session,join,receiptKey,req));
                return;
            }
            if(phase==AdminWorkbenchPhase.Apply)
            {
                submitted=new AdminSupportSubmission(req.OperationId,req.RunId,req.PreviewId,req.ActionId);
                _rosterSubmitted.Add(receiptKey,submitted);
            }
            if(phase==AdminWorkbenchPhase.Status&&submitted!=null){submitted.BeginStatus();_rosterDismissReview=false;}
            if(!client.Send(req))
            {
                _rosterPreview=null;_rosterPreviewId=Guid.Empty;
                if(phase==AdminWorkbenchPhase.Apply)_rosterNotice="Outcome unknown. Check the original operation status before retrying.";
                else
                {
                    _rosterNotice="Request not sent.";
                    if(phase==AdminWorkbenchPhase.Prepare){_rosterOperation=Guid.Empty;_rosterAction="";}
                }
                return;
            }
            _rosterPendingId=req.RequestId; _rosterPendingPhase=phase; _rosterPendingUntil=Time.unscaledTime+15f;
            _rosterPendingGrantRun=grant.RunId;_rosterPendingReceiptScope=receiptKey;_rosterPendingSubmission=submitted;
            _rosterNotice="Waiting for server...";
        }
        private void RosterPoll()
        {
            if(_rosterPendingId==Guid.Empty) return;
            var requestId=_rosterPendingId;
            if(_coop.Dedicated.AdminWorkbench.TryTake(requestId,out var response,out bool receivedFromServer))
            {
                _rosterPendingId=Guid.Empty; _rosterNotice=response.Message;
                try
                {
                    if(_rosterPendingPhase==AdminWorkbenchPhase.Query && response.Code==AdminWorkbenchCode.Ok)
                    {
                        if(ConsumePlayerCardQuery(response)) { }
                        else if(response.ActionId=="players.list") _rosterPlayers=AdminRosterWire.ReadPlayers(response.Payload);
                        else if(response.ActionId=="vessels.list") _rosterVessels=AdminRosterWire.ReadVessels(response.Payload);
                        else if(response.ActionId=="vessels.ports") _rosterPorts=AdminRosterWire.ReadPorts(response.Payload);
                        else if(response.ActionId=="players.detail")
                        {
                            var selected=_rosterPlayer;
                            var detail=AdminRosterWire.ReadPlayers(response.Payload).Rows.SingleOrDefault();
                            _rosterPlayer=detail!=null&&selected!=null&&detail.Id==selected.Id?detail:null;
                            if(_rosterPlayer==null)_rosterNotice="Player unavailable. Refresh list.";
                            else if(CardGranted(AdminPlayerGiftWire.WalletRead))QueryCardWallet();
                        }
                        else if(response.ActionId=="vessels.detail") _rosterVessel=AdminRosterWire.ReadVessels(response.Payload).Rows.FirstOrDefault();
                    }
                    else if(_rosterPendingPhase==AdminWorkbenchPhase.Query)
                    {
                        if(response.ActionId=="players.detail")_rosterPlayer=null;
                    }
                    else if(_rosterPendingPhase==AdminWorkbenchPhase.Prepare)
                    {
                        _rosterPreview=response.Payload.Length>0?AdminRosterWire.ReadPreview(response.Payload):null;
                        _rosterPreviewId=response.Code==AdminWorkbenchCode.Prepared?response.PreviewId:Guid.Empty;
                        if(_rosterPreview==null){_rosterOperation=Guid.Empty;_rosterAction="";}
                    }
                    else if(_rosterPendingPhase==AdminWorkbenchPhase.Apply || _rosterPendingPhase==AdminWorkbenchPhase.Status)
                    {
                        _rosterPreview=null; _rosterPreviewId=Guid.Empty;
                        _rosterNotice=response.Code+": "+response.Message;
                        _rosterDismissReview=false;
                        string currentScope=RosterReceiptKey;
                        Guid currentGrantRun=_coop.Dedicated.AdminWorkbench.Grant?.RunId??Guid.Empty;
                        if(_rosterSubmitted.TryGetValue(currentScope,out var submission)&&ReferenceEquals(submission,_rosterPendingSubmission)&&
                            AdminRosterReceiptReply.Correlates(submission,_rosterPendingPhase,requestId,_rosterPendingGrantRun,currentGrantRun,
                                _rosterPendingReceiptScope,currentScope,response,receivedFromServer)&&
                            submission.Observe(_rosterPendingPhase,response.Code,receivedFromServer,response.PreviewId))
                        {
                            string message=_rosterNotice;bool wasPlayer=_rosterPlayer!=null;
                            _rosterSubmitted.Remove(RosterReceiptKey);_rosterOperation=Guid.Empty;_rosterAction="";_rosterConfirmLast=false;
                            if(wasPlayer)
                            {
                                Guid selected=_rosterPlayer.Id;
                                ResetPlayerHelpForm(false);_cardLastResult=message;_cardResultItemIds=null;
                                if(response.Code==AdminWorkbenchCode.Applied&&response.ActionId==AdminPlayerGiftWire.Item&&
                                    AdminSpawnWire.TryReadIds(response.Payload,out var ids))_cardResultItemIds=ids;
                                ResetAdminWindowScroll();
                                RosterSend("players.detail",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeTarget(selected));
                            }
                            else{_rosterPlayer=null;_rosterVessel=null;}
                        }
                    }
                }
                catch(Exception){_rosterNotice="Invalid server response. Refresh before any further operation.";_rosterPreview=null;_rosterPreviewId=Guid.Empty;
                    if(_rosterPendingPhase==AdminWorkbenchPhase.Prepare){_rosterOperation=Guid.Empty;_rosterAction="";}}
                return;
            }
            if(Time.unscaledTime<_rosterPendingUntil)return;
            _rosterPendingId=Guid.Empty; _rosterPreview=null; _rosterPreviewId=Guid.Empty;
            if(_rosterPendingPhase==AdminWorkbenchPhase.Prepare){_rosterOperation=Guid.Empty;_rosterAction="";}
            _rosterNotice=_rosterPendingPhase==AdminWorkbenchPhase.Apply?
                "Outcome unknown. Check status, do not repeat.":"Request timed out. Refresh.";
        }
        private void RosterSelect(AdminPlayerCard card)
        {
            if(_rosterPendingId!=Guid.Empty||_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            ResetPlayerHelpForm(true);
            _rosterConfirmLast=false; _rosterPlayer=card; _rosterVessel=null; _rosterMenuIndex=0; _rosterOperation=Guid.Empty;
            _rosterPreview=null; _rosterPreviewId=Guid.Empty;
            RosterSend("players.detail",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeTarget(card.Id));
        }
        private void RosterSelect(AdminVesselCard card)
        {
            if(_rosterPendingId!=Guid.Empty||_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            ResetPlayerHelpForm(true);
            _rosterConfirmLast=_rosterTransferCrewInvalid=_rosterTransferOwnerInvalid=false;
            _rosterTransferCrew=_rosterTransferOwner=Guid.Empty;
            _rosterVessel=card; _rosterPlayer=null; _rosterMenuIndex=0; _rosterOperation=Guid.Empty;
            _rosterPreview=null; _rosterPreviewId=Guid.Empty;
            RosterSend("vessels.detail",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeTarget(card.Id,card.Generation));
        }
        private void RosterPrepare(string action)
        {
            if(_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            Guid id=_rosterVessel?.Id??_rosterPlayer?.Id??Guid.Empty;
            if(id==Guid.Empty)return;
            if(action=="vessels.transfer" && (_rosterTransferCrewInvalid || _rosterTransferOwnerInvalid || _rosterTransferCrew==Guid.Empty))return;
            var grant=_coop.Dedicated?.AdminWorkbench.Grant;
            if(grant==null || grant.RunId==Guid.Empty)return;
            _rosterOperation=AdminWorkbenchWire.NewOperationId(grant.RunId); _rosterAction=action; _rosterPreviewId=Guid.Empty;
            bool confirmLast=_rosterConfirmLast; _rosterConfirmLast=false;
            RosterSend(action,AdminWorkbenchPhase.Prepare,AdminRosterWire.EncodeTarget(id,_rosterVessel?.Generation??0,_rosterPort,
                _rosterTransferCrew,_rosterTransferOwner,_rosterReason,confirmLast));
        }
        private int RosterSelectedNativeHull=>AdminNativeVesselSpawnWire.NativeHullIds[_rosterSpawnHullIndex];
        private void RosterPrepareSpawn(AdminPlayerCard p)
        {
            if(_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            int prefab=RosterSelectedNativeHull;
            var profile=NativeSailwindBuild.ObservedExactProfile;
            // Do not create a clone or change a scene merely to discover its template.
            var registry=SaveLoadManager.instance?.GetCurrentObjects();
            var source=registry!=null && prefab<registry.Length?registry[prefab]:null;
            if(profile==null || profile.GameVersion!="1.0.7" || source==null || source.sceneIndex!=prefab ||
                source.customization==null || source.GetComponentInChildren<BoatRefs>(true)==null)
            { _rosterNotice="Exact native hull template unavailable.";Refresh();return; }
            if(_rosterPort<0 || p.CrewId==Guid.Empty){_rosterNotice="Select a surveyed port and crew member.";Refresh();return;}
            var grant=_coop.Dedicated?.AdminWorkbench.Grant;
            if(grant==null || grant.RunId==Guid.Empty)return;
            _rosterOperation=AdminWorkbenchWire.NewOperationId(grant.RunId); _rosterAction="vessels.spawn"; _rosterPreviewId=Guid.Empty;
            RosterSend(_rosterAction,AdminWorkbenchPhase.Prepare,AdminNativeVesselSpawnWire.Encode(new AdminNativeVesselSpawn
            {PrefabIndex=prefab,TemplateSceneIndex=source.sceneIndex,GameBuild=profile.GameVersion,AssemblyHash=profile.AssemblySha256,
             CrewId=p.CrewId,OwnerId=p.Id,PortIndex=_rosterPort}));
        }
        private void RosterOpenPorts(int offset)
        {
            if(_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            _rosterChoosingPort=true; _rosterPortOffset=Math.Max(0,offset); _rosterMenuIndex=0;
            _rosterPorts=null;
            RosterSend("vessels.ports",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeQuery(_rosterPortOffset,AdminRosterWire.MaxRows,_rosterPortSearch));
        }
        private bool BackAdminPlayersVessels()
        {
            if(_rosterChoosingPort)
            { _rosterChoosingPort=false; _rosterPendingId=Guid.Empty; _rosterMenuIndex=0; return true; }
            if(_rosterPendingId!=Guid.Empty && _rosterPendingPhase==AdminWorkbenchPhase.Apply)
            { _rosterNotice="Waiting for the operation outcome."; return true; }
            if(_rosterDismissReview){_rosterDismissReview=false;return true;}
            if(_rosterSubmitted.ContainsKey(RosterReceiptKey)){ _rosterPreview=null; _rosterPreviewId=Guid.Empty; return false; }
            if(_rosterPreview!=null)
            { _rosterPreview=null; _rosterPreviewId=Guid.Empty; _rosterOperation=Guid.Empty; _rosterConfirmLast=false; return true; }
            if(BackPlayerHelpForm())return true;
            if(_rosterPlayer!=null || _rosterVessel!=null)
            { _rosterPendingId=Guid.Empty; _rosterOperation=Guid.Empty; _rosterConfirmLast=false; RosterQuery();return true; }
            return false;
        }
        private string BuildAdminPlayersVessels(List<Entry> rows,out Entry primary)
        {
            primary=default; RosterPoll();
            if(AdminTypedText!=null)return (_rosterPlayer!=null?"Enter value for "+_rosterPlayer.Name:"Enter value")+":\n"+AdminTypedText;
            if(_rosterPendingId!=Guid.Empty)return (_rosterPlayer!=null?CardRecipientTitle(_rosterPlayer)+"\n":"")+_rosterNotice;
            if(_rosterPreview!=null)
            {
                var shown=_rosterPreview;
                var shownPreviewId=_rosterPreviewId;
                var shownOperation=_rosterOperation;
                string shownAction=_rosterAction;
                if(!ReferenceEquals(_rosterReviewOwner,shown))
                {
                    string detail=shown.Impact;
                    if(shown.Confirmation.Length!=0)
                        detail+="\nLast active vessel #"+shown.Confirmation+
                            (shownPreviewId==Guid.Empty?" requires consent.":" consent set.");
                    if(shown.Blocked.Length!=0)detail+="\nBlocked: "+string.Join(", ",shown.Blocked);
                    _rosterReview=new AdminRosterPreviewReview(detail);
                    _rosterReviewOwner=shown;
                }
                var review=_rosterReview;
                int shownPage=review.PageIndex;
                bool SameShown()=>ReferenceEquals(shown,_rosterPreview) && ReferenceEquals(review,_rosterReview) &&
                    shownPreviewId==_rosterPreviewId && shownOperation==_rosterOperation && shownAction==_rosterAction &&
                    shownPage==review.PageIndex;
                string caption=review.RenderPage();
                SetPager(shownPage,review.PageCount,delta=>
                {
                    if(SameShown() && review.Move(shownPage,delta))Refresh();
                });
                if(shownPreviewId!=Guid.Empty && shown.Blocked.Length==0 && review.CanConfirm(shownPage))
                    primary=AdminEntry("Confirm & apply",shownAction,()=>
                    {
                        if(!SameShown() || !review.CanConfirm(shownPage))return;
                        RosterSend(shownAction,AdminWorkbenchPhase.Apply,Array.Empty<byte>());
                    });
                rows.Add(new Entry("Cancel preview",()=>
                {
                    if(!SameShown())return;
                    _rosterPreview=_rosterReviewOwner=null;_rosterReview=null;_rosterPreviewId=Guid.Empty;
                    _rosterOperation=Guid.Empty;_rosterConfirmLast=false;Refresh();
                }));
                rows.Add(new Entry("Copy preview details",()=>
                {if(SameShown())GUIUtility.systemCopyBuffer=review.FullText;}));
                return (_rosterPlayer!=null?CardRecipientTitle(_rosterPlayer)+"\n\n":"")+caption+(shownPage<review.PageCount-1?"\nNext: review remaining effects.":"");
            }
            if(_rosterOperation!=Guid.Empty)
            {
                Guid shownOperation=_rosterOperation; string shownAction=_rosterAction, shownKey=RosterReceiptKey;
                bool SameOutcome()=>shownOperation==_rosterOperation && shownAction==_rosterAction && shownKey==RosterReceiptKey;
                if(_rosterDetachedMove?.Scope==shownKey&&_rosterDetachedMove.Request.OperationId==shownOperation)
                    return "Waiting for the existing combined relocation. No second command was sent.";
                rows.Add(AdminEntry("Check operation status",shownAction,()=>
                {if(SameOutcome())RosterSend(shownAction,AdminWorkbenchPhase.Status,Array.Empty<byte>());}));
                if(_rosterSubmitted.TryGetValue(shownKey,out var submitted)&&submitted.MayDismiss)
                {
                    if(_rosterDismissReview)
                    {
                        rows.Add(new Entry("Keep unresolved",()=>{_rosterDismissReview=false;Refresh();}));
                        rows.Add(AdminEntry("Discard inspected receipt",shownAction,()=>{
                            if(!SameOutcome()||!_rosterDismissReview||!submitted.MayDismiss)return;
                            _rosterSubmitted.Remove(shownKey);_rosterOperation=Guid.Empty;_rosterAction="";_rosterDismissReview=false;_rosterConfirmLast=false;RosterQuery();}));
                        return "Inspect the actual world first. Discarding does not undo or repeat the operation.";
                    }
                    rows.Add(AdminEntry("Review unknown receipt",shownAction,()=>{if(SameOutcome()){_rosterDismissReview=true;Refresh();}}));
                }
                return _rosterNotice+"\nCheck the exact original operation before retrying.";
            }
            var actions=new List<Entry>();
            if(_rosterChoosingPort)
            {
                bool surveyed=CardRequiresSurveyedPort()||_rosterVessel!=null;
                actions.Add(new Entry("Back",()=>{_rosterChoosingPort=false;Refresh();}));
                actions.Add(new Entry("Search ports: "+(string.IsNullOrEmpty(_rosterPortSearch)?"all":_rosterPortSearch),()=>BeginAdminTyping(_rosterPortSearch,v=>{_rosterPortSearch=v;RosterOpenPorts(0);},32)));
                if(_rosterPorts!=null)
                {
                    foreach(var port in _rosterPorts.Rows)
                        actions.Add(AdminWindowRecord(AdminEntry(port.Name,"vessels.ports",()=>
                        { _rosterPort=port.Id; _rosterPortName=port.Name; _rosterChoosingPort=false; _rosterMenuIndex=0; Refresh(); },!surveyed||port.Surveyed),port.Surveyed?"Surveyed port":"Shore only"));
                    if(_rosterPortOffset>0)actions.Add(new Entry("Previous ports",()=>RosterOpenPorts(_rosterPortOffset-AdminRosterWire.MaxRows)));
                    if(_rosterPortOffset+AdminRosterWire.MaxRows<_rosterPorts.Total)actions.Add(new Entry("More ports",()=>RosterOpenPorts(_rosterPortOffset+AdminRosterWire.MaxRows)));
                }
                actions.Add(new Entry("Refresh ports",()=>RosterOpenPorts(_rosterPortOffset)));
                PaginateEntries(actions,rows,ref _rosterMenuIndex,delta=>{_rosterMenuIndex+=delta;Refresh();});
                return (_rosterPlayer!=null?CardRecipientTitle(_rosterPlayer)+"\n":"")+"Select a port. "+(surveyed?"This operation requires surveyed anchorage.":"Shore-only ports do not support vessel recovery/spawn.")+"\n"+_rosterNotice;
            }
            if(_rosterPlayer!=null)return BuildPlayerHelpCard(rows,out primary);
            if(_rosterVessel!=null)
            {
                void Add(string title,string action,string group="Maintenance") => actions.Add(AdminWindowGroup(AdminEntry(title,action,()=>RosterPrepare(action)),group));
                AddBoardVesselEntry(actions,_rosterVessel);
                actions.Add(AdminWindowGroup(AdminEntry("Port: "+(_rosterPort<0?"Select a port":_rosterPortName),"vessels.ports",()=>RosterOpenPorts(0)),"Destination"));
                actions.Add(AdminWindowGroup(new Entry("Reason (optional): "+(string.IsNullOrEmpty(_rosterReason)?"none":_rosterReason),()=>BeginAdminTyping(_rosterReason,v=>{_rosterReason=v;Refresh();},64)),"Destination"));
                var v=_rosterVessel;
                actions.Add(new Entry("Copy vessel ID",()=>GUIUtility.systemCopyBuffer=v.Id.ToString("N")));
                actions.Add(new Entry("Copy owner ID",()=>GUIUtility.systemCopyBuffer=v.OwnerId.ToString("N")));
                actions.Add(new Entry("Copy crew ID",()=>GUIUtility.systemCopyBuffer=v.CrewId.ToString("N")));
                if(v.StorageKind==0)
                { Add("Repair hull","vessels.repair");Add("Drain water","vessels.drain");Add("Level hull","vessels.level");Add("Recover at selected port","vessels.recover"); }
                else Add("Restore at selected port","vessels.restore");
                if(v.StorageKind<=1)Add("Quarantine vessel","vessels.quarantine","Storage & ownership");
                if(v.StorageKind!=3)Add("Move vessel to trash","vessels.trash","Storage & ownership");
                actions.Add(new Entry("Last vessel consent: "+(_rosterConfirmLast?"yes":"no"),()=>{_rosterConfirmLast=!_rosterConfirmLast;Refresh();}));
                if(v.StorageKind==0)
                {
                    actions.Add(new Entry(_rosterTransferCrewInvalid?"Invalid crew ID (edit)":_rosterTransferCrew==Guid.Empty?"Transfer crew ID...":"Crew "+_rosterTransferCrew.ToString("N").Substring(0,8)+" (edit)",()=>
                        BeginAdminTyping(_rosterTransferCrew==Guid.Empty?"":_rosterTransferCrew.ToString("N"),value=>
                        {_rosterTransferCrewInvalid=!Guid.TryParse(value,out _rosterTransferCrew)||_rosterTransferCrew==Guid.Empty;Refresh();},36)));
                    actions.Add(new Entry(_rosterTransferOwnerInvalid?"Invalid owner ID (edit)":_rosterTransferOwner==Guid.Empty?"Transfer owner (optional)":"Owner "+_rosterTransferOwner.ToString("N").Substring(0,8)+" (edit)",()=>
                        BeginAdminTyping(_rosterTransferOwner==Guid.Empty?"":_rosterTransferOwner.ToString("N"),value=>
                        {
                            _rosterTransferOwner=Guid.Empty;
                            _rosterTransferOwnerInvalid=!string.IsNullOrWhiteSpace(value)&&(!Guid.TryParse(value,out _rosterTransferOwner)||_rosterTransferOwner==Guid.Empty);
                            Refresh();
                        },36)));
                    actions.Add(AdminEntry("Preview ownership transfer","vessels.transfer",()=>RosterPrepare("vessels.transfer"),
                        _rosterTransferCrew!=Guid.Empty&&!_rosterTransferCrewInvalid&&!_rosterTransferOwnerInvalid));
                }
                actions.Add(new Entry("Refresh vessel",()=>RosterSelect(v)));
                PaginateEntries(actions,rows,ref _rosterMenuIndex,delta=>{_rosterMenuIndex+=delta;Refresh();});
                return (string.IsNullOrEmpty(v.Label)?v.Hull:v.Label)+"\n"+v.Hull+" #"+v.BoatIndex+"  |  "+v.SimState+"\nCrew: "+v.CrewName+
                    "\nVessel ID: "+v.Id.ToString("N")+"  |  Generation: "+v.Generation+"\nOwner ID: "+v.OwnerId.ToString("N")+
                    "\nCrew ID: "+v.CrewId.ToString("N")+"\nAboard: "+v.Aboard+"  |  Moorings: "+v.Moorings+
                    "\nStorage: "+(v.StorageKind==0?"Active":v.StorageKind==1?"Stored":v.StorageKind==2?"Quarantine":v.StorageKind==3?"Trash":v.StorageKind.ToString())+
                    "\nBubble: "+v.BubbleId+"  |  Leader: "+v.LeaderNetId+(v.ActiveYardVisit?"  |  In shipyard":"")+
                    "\n"+(v.HasConditions?"Damage: "+v.HullDamage.ToString("0.00")+"  |  Water: "+v.WaterLevel.ToString("0.00"):"Condition unavailable")+
                    "\n"+(v.HasPose?"Position snapshot: "+v.RealPos:"Position unavailable")+"\n\n"+_rosterNotice;
            }

            actions.Add(new Entry("Search: "+(string.IsNullOrEmpty(_rosterSearch)?"all":_rosterSearch),()=>BeginAdminTyping(_rosterSearch,v=>{_rosterSearch=v;_rosterOffset=0;RosterQuery();},64)));
            actions.Add(new Entry("Refresh list",RosterQuery));
            int total=0;
            if(_rosterBoats && _rosterVessels!=null)
            {
                total=_rosterVessels.Total;
                foreach(var v in _rosterVessels.Rows)actions.Add(AdminWindowRecord(AdminEntry((string.IsNullOrWhiteSpace(v.Label)?v.Hull:v.Label)+" #"+v.BoatIndex,"vessels.detail",()=>RosterSelect(v)),
                    v.Hull+" | "+v.CrewName+" | "+v.SimState+" | "+v.Aboard+" aboard"));
            }
            else if(!_rosterBoats && _rosterPlayers!=null)
            {
                total=_rosterPlayers.Total;
                foreach(var p in _rosterPlayers.Rows)actions.Add(AdminWindowRecord(AdminEntry(p.Name,"players.detail",()=>RosterSelect(p)),
                    p.Stage+" | "+p.CrewName+(p.Online?" | "+p.PingMs+" ms":" | Offline")+(p.Banned?" | Banned":"")));
            }
            if(_rosterOffset>0)actions.Add(new Entry("Previous records",()=>{_rosterOffset=Math.Max(0,_rosterOffset-AdminRosterWire.MaxRows);RosterQuery();}));
            if(_rosterOffset+AdminRosterWire.MaxRows<total)actions.Add(new Entry("More records",()=>{_rosterOffset+=AdminRosterWire.MaxRows;RosterQuery();}));
            PaginateEntries(actions,rows,ref _rosterMenuIndex,delta=>{_rosterMenuIndex+=delta;Refresh();});
            return (_rosterBoats?"Vessels":"Players")+": "+total+" | offset "+_rosterOffset+"\n"+_rosterNotice;
        }
    }
}
