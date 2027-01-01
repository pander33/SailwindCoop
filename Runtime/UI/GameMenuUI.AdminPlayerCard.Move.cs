using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        private sealed class DetachedRosterMove
        {
            internal DedicatedClientSession Session;
            internal string Scope;
            internal long JoinTicket;
            internal AdminWorkbenchRequest Request;
            internal AdminSupportSubmission Receipt;
            internal float Until, NextStatus;
        }
        private DetachedRosterMove _rosterDetachedMove;

        private void DispatchRosterMoveAfterClose(DedicatedClientSession session,long join,string scope,AdminWorkbenchRequest request)
        {
            var client=session?.AdminWorkbench;
            bool boarding=request.ActionId==AdminRosterWire.TeleportToVessel;
            string action=boarding?AdminRosterWire.TeleportToVessel:AdminPlayerMoveWire.Action;
            bool ready=ReferenceEquals(_coop.Dedicated,session)&&session!=null&&session.JoinTicket==join&&
                !string.IsNullOrEmpty(scope)&&scope==session.AdminReceiptScopeKey&&client?.Grant?.RunId==request.RunId&&
                client.HasAction(action)&&_rosterDetachedMove==null&&!_rosterSubmitted.ContainsKey(scope)&&_rosterSubmitted.Count<16&&
                !GameState.inCursorMenu&&!_coop.ModalOverlayOpen&&!_coop.MenuTypingText&&!CoopKeybinds.SuppressGameplayInput;
            if(ready&&boarding&&(session.AdminTeleportInFlight||!session.DeckTravelReady()))
            {
                _coop.NotifyAdminObservation("Cannot board yet. Stand up, stop flight and finish any current action.");
                return;
            }
            AdminSupportSubmission submitted=null;
            var result=AdminRosterMoveHandoff.Dispatch(request,action,ready,
                receipt=>{_rosterSubmitted.Add(scope,receipt);submitted=receipt;},r=>client.Send(r));
            switch(result)
            {
                case AdminRosterMoveDispatchResult.Sent:
                    _rosterDetachedMove=new DetachedRosterMove{Session=session,Scope=scope,JoinTicket=join,Request=request,Receipt=submitted,Until=Time.unscaledTime+(boarding?30f:15f)};
                    _coop.NotifyAdminObservation(boarding?"Boarding selected vessel...":"Player + vessel relocation requested. Waiting for native staging.");break;
                case AdminRosterMoveDispatchResult.Uncertain:
                    _coop.NotifyAdminObservation("Relocation outcome unknown. Check the original operation status before retrying.");break;
                default:
                    _coop.NotifyAdminObservation("Relocation not sent. Admin access or menu context changed.");break;
            }
        }
        private void TickDetachedRosterMove()
        {
            var pending=_rosterDetachedMove;if(pending==null)return;
            var session=pending.Session;
            if(!ReferenceEquals(_coop.Dedicated,session)||session.JoinTicket!=pending.JoinTicket||session.AdminReceiptScopeKey!=pending.Scope)
            { _rosterDetachedMove=null;return; }
            var request=pending.Request;var client=session.AdminWorkbench;
            if(request.ActionId==AdminRosterWire.TeleportToVessel)client.RefreshCapabilities();
            if(pending.NextStatus>0f&&Time.unscaledTime<pending.Until)
            {
                if(Time.unscaledTime<pending.NextStatus)return;
                if(!_rosterSubmitted.TryGetValue(pending.Scope,out var current)||!ReferenceEquals(current,pending.Receipt)||
                    client.Grant?.RunId!=request.RunId){_rosterDetachedMove=null;return;}
                // Poll only the original receipt. Never send Apply a second time.
                pending.NextStatus=0f;
                pending.Request=new AdminWorkbenchRequest{ActionId=request.ActionId,RequestId=Guid.NewGuid(),RunId=request.RunId,
                    OperationId=request.OperationId,Phase=AdminWorkbenchPhase.Status,Payload=Array.Empty<byte>()};
                if(!client.Send(pending.Request))pending.Until=0f;
                return;
            }
            if(client.TryTake(request.RequestId,out var reply,out bool fromServer))
            {
                _rosterDetachedMove=null;
                bool correlated=_rosterSubmitted.TryGetValue(pending.Scope,out var submission)&&ReferenceEquals(submission,pending.Receipt)&&
                    AdminRosterReceiptReply.Correlates(submission,request.Phase,request.RequestId,request.RunId,
                        client.Grant?.RunId??Guid.Empty,pending.Scope,session.AdminReceiptScopeKey,reply,fromServer);
                if(correlated&&request.ActionId==AdminRosterWire.TeleportToVessel&&reply.Code==AdminWorkbenchCode.Pending&&Time.unscaledTime<pending.Until)
                {
                    pending.NextStatus=Time.unscaledTime+1f;
                    _rosterDetachedMove=pending;
                    return;
                }
                bool resolved=correlated&&submission.Observe(request.Phase,reply.Code,fromServer,reply.PreviewId);
                if(resolved)_rosterSubmitted.Remove(pending.Scope);
                string notice=correlated?"Relocation: "+reply.Code+". "+reply.Message:
                    "Relocation outcome unknown. Check the original operation status before retrying.";
                if(_rosterOperation==request.OperationId&&RosterReceiptKey==pending.Scope)
                {
                    _rosterNotice=notice;
                    if(resolved)
                    {
                        _rosterOperation=Guid.Empty;_rosterAction="";
                        if(_adminWindowOpen&&(_adminPage?.RequiredActionId=="players.list"||_adminPage?.RequiredActionId=="vessels.list"))RosterQuery();
                    }
                    if(_adminWindowOpen)Refresh();
                }
                _coop.NotifyAdminObservation(notice);
            }
            else if(Time.unscaledTime>=pending.Until)
            {
                _rosterDetachedMove=null;
                _coop.NotifyAdminObservation("Relocation outcome unknown. Check the original operation status before retrying.");
                if(_adminWindowOpen)Refresh();
            }
        }

        private bool _cardMoveWithVessel,_cardChoosingMoveVessel,_cardChoosingNear,_cardLegacyCurrentVessel;
        private int _cardFleetOffset,_cardNearOffset;
        private string _cardNearSearch="";
        private AdminRosterPage<AdminVesselCard> _cardFleet;
        private AdminVesselCard _cardSelectedVessel;
        private AdminRosterPage<AdminPlayerCard> _cardNearPlayers;
        private AdminPlayerCard _cardNearPlayer;

        private void ResetCardMoveAndFleet()
        {
            _cardMoveWithVessel=_cardChoosingMoveVessel=_cardChoosingNear=_cardLegacyCurrentVessel=false;
            _cardFleetOffset=_cardNearOffset=0;_cardNearSearch="";
            _cardFleet=null;_cardSelectedVessel=null;_cardNearPlayers=null;_cardNearPlayer=null;
        }
        private bool HasCombinedMove=>CardGranted(AdminPlayerMoveWire.Action)&&CardGranted(AdminPlayerMoveWire.VesselsAction);
        private bool CardMoveNeedsSurveyedPort()=>_cardForm==PlayerCardForm.Move&&_cardMoveWithVessel;
        private bool CardVesselCurrent(AdminPlayerCard p,AdminVesselCard v)=>v!=null&&
            (p.SupportVesselId!=Guid.Empty?p.SupportVesselId==v.Id:p.AboardBoatIndex!=0&&p.AboardBoatIndex==v.BoatIndex);
        private bool CardVesselOwned(AdminPlayerCard p,AdminVesselCard v)=>v!=null&&
            (v.OwnerId==p.Id||p.CrewId!=Guid.Empty&&v.CrewId==p.CrewId);
        private string CardVesselLabel(AdminVesselCard v)=>(string.IsNullOrEmpty(v.Label)?v.Hull:v.Label)+" #"+v.BoatIndex;
        private string CardVesselSubtitle(AdminPlayerCard p,AdminVesselCard v)=>(CardVesselCurrent(p,v)?"Current vessel | ":CardVesselOwned(p,v)?"Crew/owned | ":"")+
            v.Hull+" | "+v.CrewName+" | "+v.SimState+" | "+v.Aboard+" aboard";
        private void AddCardMoveEntry(AdminPlayerCard p,List<Entry> rows)
        {
            if(!CardGranted("vessels.ports"))return;
            if(HasCombinedMove)rows.Add(AdminWindowGroup(AdminEntry("Move player...",AdminPlayerMoveWire.Action,()=>OpenPlayerHelpForm(PlayerCardForm.Move)),"Travel"));
            else if(CardGranted("players.evacuate"))rows.Add(AdminWindowGroup(AdminEntry("Move selected player to pier","players.evacuate",()=>OpenPlayerHelpForm(PlayerCardForm.MoveLegacy)),"Travel"));
        }
        private void BeginCardMove()
        {
            _cardMoveWithVessel=!CardGranted("players.evacuate")&&HasCombinedMove;
            if(_cardMoveWithVessel){_cardChoosingMoveVessel=true;QueryCardFleet();}
        }
        private void ChooseCardMoveMode(bool withVessel)
        {
            if(withVessel?!HasCombinedMove:!CardGranted("players.evacuate"))return;
            _cardMoveWithVessel=withVessel;_cardSelectedVessel=null;_cardNearPlayer=null;_rosterPort=-1;_rosterPortName="";
            _cardChoosingNear=false;_cardChoosingMoveVessel=withVessel;_cardFleetOffset=0;
            if(withVessel)QueryCardFleet();Refresh();
        }
        private void QueryCardFleet()
        {
            if(_rosterPlayer==null||!CardGranted(AdminPlayerMoveWire.VesselsAction))return;
            _cardFleet=null;
            RosterSend(AdminPlayerMoveWire.VesselsAction,AdminWorkbenchPhase.Query,AdminPlayerMoveWire.EncodeVessels(_rosterPlayer.Id,_cardFleetOffset));
        }
        private void QueryCardNearPlayers()
        {
            _cardChoosingNear=true;_cardNearPlayers=null;
            RosterSend("players.list",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeQuery(_cardNearOffset,AdminRosterWire.MaxRows,_cardNearSearch));
        }
        private bool ConsumeCardMoveFleetQuery(AdminWorkbenchReply reply)
        {
            if(reply.ActionId==AdminPlayerMoveWire.VesselsAction)
            {
                _cardFleet=AdminRosterWire.ReadVessels(reply.Payload);
                if(_cardFleet.Offset!=_cardFleetOffset)throw new InvalidOperationException("Wrong vessel page.");
                return true;
            }
            if(reply.ActionId=="players.list"&&_cardForm==PlayerCardForm.Move&&_cardChoosingNear)
            {
                _cardNearPlayers=AdminRosterWire.ReadPlayers(reply.Payload);
                if(_cardNearPlayers.Offset!=_cardNearOffset)throw new InvalidOperationException("Wrong destination player page.");
                return true;
            }
            if(reply.ActionId=="vessels.detail"&&_cardForm==PlayerCardForm.Vessel)
            {
                var v=AdminRosterWire.ReadVessels(reply.Payload).Rows.SingleOrDefault();
                Guid expected=_cardSelectedVessel?.Id??(_cardLegacyCurrentVessel?_rosterPlayer.SupportVesselId:Guid.Empty);
                if(v==null||v.Id!=expected||(_cardSelectedVessel!=null&&v.Generation!=_cardSelectedVessel.Generation))
                { _cardSelectedVessel=null;_rosterNotice="Selected vessel changed. Return to the player card and refresh.";return true; }
                _cardSelectedVessel=v;return true;
            }
            return false;
        }
        private void AddCardFleetEntry(AdminPlayerCard p,List<Entry> rows)
        {
            if(CardGranted(AdminPlayerMoveWire.VesselsAction)&&CardGranted("vessels.detail"))
                rows.Add(AdminWindowGroup(AdminEntry("Manage player's vessels",AdminPlayerMoveWire.VesselsAction,()=>OpenPlayerHelpForm(PlayerCardForm.Fleet)),"Vessels"));
            else if(p.SupportVesselId!=Guid.Empty&&CardGranted("vessels.detail"))
                rows.Add(AdminWindowGroup(AdminEntry("Manage current vessel","vessels.detail",()=>{
                    ResetPlayerHelpForm(false);_cardForm=PlayerCardForm.Vessel;_cardLegacyCurrentVessel=true;
                    RosterSend("vessels.detail",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeTarget(p.SupportVesselId));Refresh();}),"Vessels"));
        }
        private void SelectCardFleetVessel(AdminVesselCard v)
        {
            if(v==null||v.Id==Guid.Empty||v.Generation==0)return;
            _cardSelectedVessel=v;_rosterPort=-1;_rosterPortName="";ResetAdminWindowScroll();
            if(_cardForm==PlayerCardForm.Move)
            {_cardChoosingMoveVessel=false;Refresh();return;}
            _cardForm=PlayerCardForm.Vessel;
            RosterSend("vessels.detail",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeTarget(v.Id,v.Generation));Refresh();
        }
        private void AddCardFleetRows(AdminPlayerCard p,List<Entry> rows,bool moving)
        {
            if(_cardFleet!=null)
            {
                foreach(var v in _cardFleet.Rows)
                {
                    bool enabled=!moving||v.StorageKind==0&&(!p.Online||p.AboardBoatIndex==0||CardVesselCurrent(p,v));
                    rows.Add(AdminWindowRecord(AdminEntry(CardVesselLabel(v),AdminPlayerMoveWire.VesselsAction,()=>SelectCardFleetVessel(v),enabled),
                        CardVesselSubtitle(p,v)+(enabled?"":" | current support or active vessel required")));
                }
                if(_cardFleetOffset>0)rows.Add(new Entry("Previous vessels",()=>{_cardFleetOffset=Math.Max(0,_cardFleetOffset-AdminRosterWire.MaxRows);QueryCardFleet();}));
                if(_cardFleetOffset+AdminRosterWire.MaxRows<_cardFleet.Total)rows.Add(new Entry("More vessels",()=>{_cardFleetOffset+=AdminRosterWire.MaxRows;QueryCardFleet();}));
            }
            rows.Add(AdminEntry("Refresh vessels",AdminPlayerMoveWire.VesselsAction,QueryCardFleet));
        }
        private string BuildCardMove(AdminPlayerCard p,List<Entry> rows,out Entry primary)
        {
            primary=default;
            if(CardGranted("players.evacuate"))rows.Add(AdminEntry((_cardMoveWithVessel?"":"Selected: ")+"Player only", "players.evacuate",()=>ChooseCardMoveMode(false)));
            if(HasCombinedMove)rows.Add(AdminEntry((_cardMoveWithVessel?"Selected: ":"")+"Player + vessel",AdminPlayerMoveWire.Action,()=>ChooseCardMoveMode(true)));
            if(_cardMoveWithVessel&&_cardChoosingMoveVessel)
            {
                AddCardFleetRows(p,rows,true);
                return CardRecipientTitle(p)+"\nChoose the exact vessel to move with this player. No ship is selected automatically.\n"+_rosterNotice;
            }
            if(_cardMoveWithVessel&&_cardChoosingNear)
            {
                rows.Add(new Entry("Search destination player: "+(string.IsNullOrEmpty(_cardNearSearch)?"all":_cardNearSearch),()=>BeginAdminTyping(_cardNearSearch,v=>{_cardNearSearch=v;_cardNearOffset=0;QueryCardNearPlayers();},32)));
                if(_cardNearPlayers!=null)
                {
                    foreach(var other in _cardNearPlayers.Rows.Where(o=>o.Id!=p.Id&&CardPlaying(o)))
                        rows.Add(AdminWindowRecord(new Entry(other.Name,()=>{_cardNearPlayer=other;_cardChoosingNear=false;_rosterPort=-1;_rosterPortName="";Refresh();}),other.Stage+" | "+other.CrewName));
                    if(_cardNearOffset>0)rows.Add(new Entry("Previous players",()=>{_cardNearOffset=Math.Max(0,_cardNearOffset-AdminRosterWire.MaxRows);QueryCardNearPlayers();}));
                    if(_cardNearOffset+AdminRosterWire.MaxRows<_cardNearPlayers.Total)rows.Add(new Entry("More players",()=>{_cardNearOffset+=AdminRosterWire.MaxRows;QueryCardNearPlayers();}));
                }
                rows.Add(new Entry("Refresh destination players",QueryCardNearPlayers));
                return CardRecipientTitle(p)+"\nChoose another player. The server resolves a nearby surveyed port, not their exact position.\n"+_rosterNotice;
            }
            if(_cardMoveWithVessel)
            {
                rows.Add(AdminEntry("Vessel: "+(_cardSelectedVessel==null?"Choose vessel":CardVesselLabel(_cardSelectedVessel)),AdminPlayerMoveWire.VesselsAction,()=>{
                    _cardChoosingMoveVessel=true;_cardFleetOffset=0;QueryCardFleet();}));
                if(CardGranted("players.list"))rows.Add(AdminEntry("Near player: "+(_cardNearPlayer==null?"Choose player":_cardNearPlayer.Name),AdminPlayerMoveWire.Action,()=>{
                    _cardNearOffset=0;QueryCardNearPlayers();}));
                rows.Add(AdminEntry("Port: "+(_rosterPort<0?"Choose surveyed port":_rosterPortName),"vessels.ports",()=>{_cardNearPlayer=null;RosterOpenPorts(0);}));
                var vessel=_cardSelectedVessel;var near=_cardNearPlayer;
                primary=AdminEntry("Preview player + vessel move",AdminPlayerMoveWire.Action,()=>PreparePlayerCardAction(AdminPlayerMoveWire.Action,
                    AdminPlayerMoveWire.Encode(new AdminPlayerMoveTarget{PlayerId=p.Id,VesselId=vessel.Id,Generation=vessel.Generation,Port=near==null?_rosterPort:-1,NearPlayerId=near?.Id??Guid.Empty})),
                    vessel!=null&&vessel.StorageKind==0&&(_rosterPort>=0||near!=null));
                return CardRecipientTitle(p)+"\nVessel: "+(vessel==null?"Not selected":CardVesselLabel(vessel))+"\nDestination: "+(near!=null?"Surveyed port near "+near.Name:_rosterPort<0?"Not selected":_rosterPortName)+
                    "\nServer preview lists the actual effects and blockers before confirmation.\n"+_rosterNotice;
            }
            AddCardPort(rows,false);
            rows.Add(new Entry("Reason (optional): "+(string.IsNullOrEmpty(_rosterReason)?"none":_rosterReason),()=>BeginAdminTyping(_rosterReason,v=>{_rosterReason=v;Refresh();},64)));
            primary=AdminEntry("Preview player move","players.evacuate",()=>RosterPrepare("players.evacuate"),_rosterPort>=0);
            return CardRecipientTitle(p)+"\nMove only the selected character. The vessel stays in place.\n"+_rosterNotice;
        }
        private void AddBoardVesselEntry(List<Entry> rows,AdminVesselCard v)
        {
            const string action=AdminRosterWire.TeleportToVessel;
            if(v.StorageKind!=0||!CardGranted(action))return;
            rows.Add(AdminWindowGroup(AdminEntry("Teleport me to vessel",action,()=>{
                if(!CheckAdminScope()||!CardGranted(action))return;
                if(ReferenceEquals(v,_rosterVessel))RosterPrepare(action);
                else if(ReferenceEquals(v,_cardSelectedVessel))PreparePlayerCardAction(action,AdminRosterWire.EncodeTarget(v.Id,v.Generation));
            },v.HasPose&&!v.ActiveYardVisit),"Travel"));
        }

        private string BuildCardFleet(AdminPlayerCard p,List<Entry> rows,out Entry primary)
        {
            primary=default;
            if(_cardForm==PlayerCardForm.Fleet)
            {
                AddCardFleetRows(p,rows,false);
                return CardRecipientTitle(p)+"\nChoose a current or owned vessel explicitly.\n"+_rosterNotice;
            }
            var v=_cardSelectedVessel;
            if(v==null)return CardRecipientTitle(p)+"\nVessel unavailable. Return and refresh.\n"+_rosterNotice;
            AddBoardVesselEntry(rows,v);
            if(CardGranted(AdminPlayerMoveWire.VesselsAction))rows.Add(AdminEntry("Choose another vessel",AdminPlayerMoveWire.VesselsAction,()=>{_cardForm=PlayerCardForm.Fleet;_cardSelectedVessel=null;QueryCardFleet();}));
            void Add(string label,string action,bool enabled=true)
            {if(CardGranted(action))rows.Add(AdminWindowGroup(AdminEntry(label,action,()=>PreparePlayerCardAction(action,AdminRosterWire.EncodeTarget(v.Id,v.Generation,_rosterPort)),enabled),"Maintenance"));}
            if(v.StorageKind==0){Add("Repair hull","vessels.repair");Add("Drain water","vessels.drain");Add("Level hull","vessels.level");}
            if(CardGranted(v.StorageKind==0?"vessels.recover":"vessels.restore")&&CardGranted("vessels.ports"))
            {
                AddCardPort(rows,true);
                Add(v.StorageKind==0?"Recover at selected port":"Restore at selected port",v.StorageKind==0?"vessels.recover":"vessels.restore",_rosterPort>=0);
            }
            if(CardGranted("inspect.target"))rows.Add(AdminEntry("Inspect current vessel","inspect.target",()=>InspectCardVessel(v)));
            rows.Add(new Entry("Copy vessel ID",()=>GUIUtility.systemCopyBuffer=v.Id.ToString("N")));
            rows.Add(new Entry("Refresh vessel",()=>RosterSend("vessels.detail",AdminWorkbenchPhase.Query,AdminRosterWire.EncodeTarget(v.Id,v.Generation))));
            return CardRecipientTitle(p)+"\n\n"+CardVesselLabel(v)+"\n"+CardVesselSubtitle(p,v)+"\nVessel ID: "+v.Id.ToString("N")+" | Generation: "+v.Generation+
                "\nOwner: "+v.OwnerId.ToString("N")+" | Crew: "+v.CrewId.ToString("N")+"\n"+(v.HasConditions?"Hull damage: "+v.HullDamage.ToString("0.00")+" | Water: "+v.WaterLevel.ToString("0.00"):"Condition unavailable")+"\n"+_rosterNotice;
        }
    }
}
