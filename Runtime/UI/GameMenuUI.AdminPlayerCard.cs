using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed partial class GameMenuUI
    {
        // All mutations share the roster's existing preview, confirmation and technical receipt.
        // Changing a card, leaving the page or changing the grant discards only unsubmitted forms.
        private enum PlayerCardForm : byte { None, Wallet, Item, Boat, MoveLegacy, LabBoat, Move, Fleet, Vessel }
        private PlayerCardForm _cardForm;
        private AdminPlayerWalletView _cardWallet;
        private int _cardCurrency, _cardMoneyAmount=100;
        private bool _cardRemoveMoney;
        private AdminPlayerGiftCatalogPage _cardItemPageData;
        private AdminPlayerGiftRow _cardItem;
        private int _cardItemPage,_cardItemCount=1;
        private string _cardItemSearch="",_cardBoatSearch="",_cardLastResult="";
        private uint[] _cardResultItemIds;
        private bool _cardOnlyGiveable=true;
        private AdminSpawnOwner _cardItemOwner=AdminSpawnOwner.Personal;
        private AdminGiveVesselEntry[] _cardBoats;
        private AdminGiveVesselEntry _cardBoat;

        private bool CardFormActive=>_rosterPlayer!=null&&(_cardForm!=PlayerCardForm.None||_rosterChoosingPort)&&_adminPage?.RequiredActionId=="players.list";
        private bool CardGranted(string action)=>_coop.Dedicated?.AdminWorkbench.HasAction(action)==true;
        private bool CardPlaying(AdminPlayerCard player)=>player!=null&&player.Online&&player.Stage=="Playing";
        private void ResetPlayerHelpForm(bool rosterChanged)
        {
            _cardForm=PlayerCardForm.None;_cardItemPageData=null;_cardItem=null;_cardItemPage=0;_cardItemCount=1;_cardItemSearch="";
            _cardOnlyGiveable=true;_cardItemOwner=AdminSpawnOwner.Personal;_cardBoats=null;_cardBoat=null;_cardBoatSearch="";
            _cardCurrency=0;_cardMoneyAmount=100;_cardRemoveMoney=false;_rosterPort=-1;_rosterPortName="";_rosterPortSearch="";
            _rosterChoosingPort=false;_rosterPorts=null;_rosterReason="";
            ResetCardMoveAndFleet();
            if(rosterChanged){_cardWallet=null;_cardLastResult="";_cardResultItemIds=null;}
        }
        private bool BackPlayerHelpForm()
        {
            if(_cardForm==PlayerCardForm.None)return false;
            if(_rosterPendingPhase==AdminWorkbenchPhase.Apply&&_rosterPendingId!=Guid.Empty)return false;
            if(_cardForm==PlayerCardForm.Vessel&&_cardFleet!=null)
            { _rosterPendingId=Guid.Empty;_cardForm=PlayerCardForm.Fleet;_cardSelectedVessel=null;_rosterPort=-1;_rosterPortName="";Refresh();return true; }
            // Old query/prepare replies cannot become a new target's confirmation.
            _rosterPendingId=Guid.Empty;_rosterOperation=Guid.Empty;_rosterAction="";_rosterPreviewId=Guid.Empty;
            ResetPlayerHelpForm(false);_rosterNotice="";ResetAdminWindowScroll();Refresh();return true;
        }
        private void OpenPlayerHelpForm(PlayerCardForm form)
        {
            if(_rosterPlayer==null||_rosterPendingId!=Guid.Empty||_rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            ResetPlayerHelpForm(false);_cardForm=form;_cardLastResult="";_cardResultItemIds=null;_rosterNotice="";ResetAdminWindowScroll();
            switch(form)
            {
                case PlayerCardForm.Wallet:QueryCardWallet();break;
                case PlayerCardForm.Item:QueryCardItems();break;
                case PlayerCardForm.Boat:QueryCardBoats();break;
                case PlayerCardForm.Move:BeginCardMove();break;
                case PlayerCardForm.Fleet:QueryCardFleet();break;
            }
            Refresh();
        }
        private void QueryCardWallet()
        {
            if(_rosterPlayer==null||!CardGranted(AdminPlayerGiftWire.WalletRead))return;
            _cardWallet=null;
            RosterSend(AdminPlayerGiftWire.WalletRead,AdminWorkbenchPhase.Query,AdminPlayerGiftWire.EncodeWalletRead(_rosterPlayer.Id));
        }
        private void QueryCardItems()
        {
            if(_rosterPlayer==null)return;
            _cardItemPageData=null;_cardItem=null;
            RosterSend(AdminPlayerGiftWire.Catalog,AdminWorkbenchPhase.Query,
                AdminPlayerGiftWire.EncodeCatalog(_rosterPlayer.Id,_cardItemSearch,_cardItemPage,_cardOnlyGiveable));
        }
        private void QueryCardBoats()
        {
            _cardBoats=null;_cardBoat=null;
            RosterSend(AdminGiveVesselWire.CatalogAction,AdminWorkbenchPhase.Query,Array.Empty<byte>());
        }
        private bool ConsumePlayerCardQuery(AdminWorkbenchReply reply)
        {
            if(_rosterPlayer==null)return false;
            if(reply.ActionId==AdminPlayerGiftWire.WalletRead)
            {
                if(!AdminPlayerGiftWire.TryReadWalletReply(reply.Payload,out var wallet)||wallet.PlayerId!=_rosterPlayer.Id)
                    throw new InvalidOperationException("Wallet reply has a different recipient.");
                _cardWallet=wallet;return true;
            }
            if(reply.ActionId==AdminPlayerGiftWire.Catalog)
            {
                if(!AdminPlayerGiftWire.TryReadCatalogReply(reply.Payload,out var page)||page.PlayerId!=_rosterPlayer.Id)
                    throw new InvalidOperationException("Catalog reply has a different recipient.");
                _cardItemPageData=page;return true;
            }
            if(reply.ActionId==AdminGiveVesselWire.CatalogAction)
            { _cardBoats=AdminGiveVesselWire.ReadCatalog(reply.Payload);return true; }
            return ConsumeCardMoveFleetQuery(reply);
        }
        private void PreparePlayerCardAction(string action,byte[] payload)
        {
            if(_rosterPlayer==null||!CheckAdminScope()||!CardGranted(action)||_rosterPendingId!=Guid.Empty||
                _rosterSubmitted.ContainsKey(RosterReceiptKey))return;
            var grant=_coop.Dedicated.AdminWorkbench.Grant;if(grant==null||grant.RunId==Guid.Empty)return;
            _rosterOperation=AdminWorkbenchWire.NewOperationId(grant.RunId);_rosterAction=action;
            _rosterPreviewId=Guid.Empty;_rosterPreview=null;_rosterReviewOwner=null;_rosterReview=null;
            RosterSend(action,AdminWorkbenchPhase.Prepare,payload);Refresh();
        }
        private string CardRecipientTitle(AdminPlayerCard p)=>p.Name+"  |  "+(p.Online?p.Stage:"Offline")+
            "\nRecipient: "+p.Id.ToString("N")+"\nCrew: "+(string.IsNullOrEmpty(p.CrewName)?"none":p.CrewName);
        private string CardWalletSummary()
        {
            if(_cardWallet==null||_cardWallet.PlayerId!=_rosterPlayer?.Id)return "";
            return "\n"+(_cardWallet.Shared?"Team treasury: "+_cardWallet.CrewName:"Personal wallet")+":\n"+
                string.Join("   ",Enumerable.Range(0,4).Select(i=>FormatCompactCurrencyLabel(i)+" "+_cardWallet.Balances[i].ToString("N0",CultureInfo.InvariantCulture)).ToArray());
        }
        private List<Entry> BuildPlayerCardNavigation()
        {
            var rows=new List<Entry>();
            if(_adminPage?.RequiredActionId!="players.list"||_rosterPlayer==null||_rosterBoats||_cardForm!=PlayerCardForm.None||
                _rosterPendingId!=Guid.Empty||_rosterPreview!=null||_rosterOperation!=Guid.Empty||_rosterChoosingPort)return rows;
            rows.Add(new Entry("Search: "+(string.IsNullOrEmpty(_rosterSearch)?"all":_rosterSearch),()=>BeginAdminTyping(_rosterSearch,v=>{_rosterSearch=v;_rosterOffset=0;RosterQuery();},64)));
            rows.Add(new Entry("Refresh list",RosterQuery));
            if(CardGranted("support.help")&&CardGranted("support.players"))rows.Add(AdminEntry("Open help requests","support.help",()=>{
                var page=AdminPages.Find(x=>x.RequiredActionId=="support.players");
                if(page!=null)OpenAdminLeaf(page,()=>{_supportHelpOnly=true;BeginAdminSupportPage();});}));
            if(_rosterPlayers!=null)
            {
                foreach(var p in _rosterPlayers.Rows)
                    rows.Add(AdminWindowRecord(AdminEntry((p.Id==_rosterPlayer.Id?"Selected: ":"")+p.Name,"players.detail",()=>RosterSelect(p)),
                        p.Stage+" | "+p.CrewName+(p.Online?" | "+p.PingMs+" ms":" | Offline")+(p.Banned?" | Banned":"")));
                if(_rosterOffset>0)rows.Add(new Entry("Previous players",()=>{_rosterOffset=Math.Max(0,_rosterOffset-AdminRosterWire.MaxRows);RosterQuery();}));
                if(_rosterOffset+AdminRosterWire.MaxRows<_rosterPlayers.Total)rows.Add(new Entry("More players",()=>{_rosterOffset+=AdminRosterWire.MaxRows;RosterQuery();}));
            }
            return rows;
        }
        private string BuildPlayerHelpCard(List<Entry> rows,out Entry primary)
        {
            primary=default;var p=_rosterPlayer;
            if(p==null)return "Select a player.";
            if(_cardForm!=PlayerCardForm.None)
            {
                rows.Add(new Entry("Back to player card",()=>BackPlayerHelpForm()));
                switch(_cardForm)
                {
                    case PlayerCardForm.Wallet:return BuildCardWallet(p,rows,out primary);
                    case PlayerCardForm.Item:return BuildCardItems(p,rows,out primary);
                    case PlayerCardForm.Boat:return BuildCardBoats(p,rows,out primary);
                    case PlayerCardForm.Move:return BuildCardMove(p,rows,out primary);
                    case PlayerCardForm.Fleet:case PlayerCardForm.Vessel:return BuildCardFleet(p,rows,out primary);
                    case PlayerCardForm.MoveLegacy:
                        AddCardPort(rows,false);
                        rows.Add(new Entry("Reason (optional): "+(string.IsNullOrEmpty(_rosterReason)?"none":_rosterReason),()=>BeginAdminTyping(_rosterReason,v=>{_rosterReason=v;Refresh();},64)));
                        primary=AdminEntry("Preview move", "players.evacuate",()=>RosterPrepare("players.evacuate"),_rosterPort>=0);
                        return CardRecipientTitle(p)+"\nMove only this character to a pier. Their boat stays in place.\n"+_rosterNotice;
                    case PlayerCardForm.LabBoat:
                        AddCardPort(rows,true);
                        rows.Add(AdminEntry("Native hull #"+RosterSelectedNativeHull+" (change)","vessels.spawn",()=>{_rosterSpawnHullIndex=(_rosterSpawnHullIndex+1)%AdminNativeVesselSpawnWire.NativeHullIds.Length;Refresh();}));
                        primary=AdminEntry("Preview LAB vessel", "vessels.spawn",()=>RosterPrepareSpawn(p),_rosterPort>=0&&p.CrewId!=Guid.Empty);
                        return CardRecipientTitle(p)+"\nExisting LAB test-only spawn.\n"+_rosterNotice;
                }
            }
            void Add(string label,string action,Action run,string group,bool enabled=true)
            {if(CardGranted(action))rows.Add(AdminWindowGroup(AdminEntry(label,action,run,enabled),group));}
            void Support(string title,string action,Action<AdminPlayerCard> open,string group)
            {if(CardPlaying(p)&&CardGranted("support.players"))Add(title,action,()=>OpenRosterPlayerSupport(p,open),group);}
            if(CardGranted(AdminPlayerGiftWire.Catalog))Add(CardPlaying(p)?"Give item":p.Online?"Give item (player not ready)":"Give item (player offline)",AdminPlayerGiftWire.Item,()=>OpenPlayerHelpForm(PlayerCardForm.Item),"Quick help",CardPlaying(p));
            if(CardGranted(AdminGiveVesselWire.CatalogAction)&&CardGranted("vessels.ports"))Add(p.CrewId==Guid.Empty?"Give boat (no crew)":"Give boat",AdminGiveVesselWire.GiveAction,()=>OpenPlayerHelpForm(PlayerCardForm.Boat),"Quick help",p.CrewId!=Guid.Empty);
            if(CardGranted(AdminPlayerGiftWire.WalletRead))Add("Change money",AdminPlayerGiftWire.Wallet,()=>OpenPlayerHelpForm(PlayerCardForm.Wallet),"Quick help");
            Support("Send message","support.notice",target=>TypeSupportNotice(target.Id,false,false),"Quick help");
            AddCardMoveEntry(p,rows);
            Support("Teleport me to player",AdminPlayerTeleportWire.Action,target=>PrepareSupport(AdminPlayerTeleportWire.Action,target.Id.ToByteArray()),"Travel");
            Support("Teleport me onto player deck",AdminDeckTeleportWire.Action,target=>PrepareSupport(AdminDeckTeleportWire.Action,target.Id.ToByteArray()),"Travel");
            Support("Visit at nearby pier","support.visit",target=>PrepareSupport("support.visit",target.Id.ToByteArray()),"Travel");
            Support("Invite to my pier","support.bring",target=>PrepareSupport("support.bring",target.Id.ToByteArray()),"Travel");
            AddCardFleetEntry(p,rows);
            if(p.NetId>1&&p.Online)Add("Inspect current player", "inspect.target",()=>InspectCardPlayer(p),"Details");
            if(_cardResultItemIds!=null&&_cardResultItemIds.Length!=0)
            {
                var ids=_cardResultItemIds;rows.Add(AdminWindowGroup(new Entry("Copy granted item IDs",()=>GUIUtility.systemCopyBuffer=string.Join(", ",ids.Select(x=>x.ToString()).ToArray())),"Details"));
            }
            rows.Add(AdminWindowGroup(new Entry("Copy player ID",()=>GUIUtility.systemCopyBuffer=p.Id.ToString("N")),"Details"));
            rows.Add(AdminWindowGroup(new Entry("Copy crew ID",()=>GUIUtility.systemCopyBuffer=p.CrewId.ToString("N")),"Details"));
            rows.Add(AdminWindowGroup(new Entry("Refresh player",()=>RosterSelect(p)),"Details"));
            Support("Warn player","support.notice",target=>TypeSupportNotice(target.Id,false,true),"Moderation");
            if(!p.IsProtected)
            {
                if(p.Online)Add("Kick player","players.kick",()=>RosterPrepare("players.kick"),"Moderation");
                if(_coop.Dedicated.AdminWorkbench.Grant?.IsLab!=true)
                    Add(p.Banned?"Unban player":"Ban player",p.Banned?"players.unban":"players.ban",()=>RosterPrepare(p.Banned?"players.unban":"players.ban"),"Moderation");
            }
            if(CardGranted("vessels.ports"))Add("Spawn native hull in LAB","vessels.spawn",()=>OpenPlayerHelpForm(PlayerCardForm.LabBoat),"Testing");
            if(CardGranted(AdminPlayerGiftWire.WalletRead)&&_cardWallet==null)Add("Refresh wallet",AdminPlayerGiftWire.WalletRead,QueryCardWallet,"Details");
            return CardRecipientTitle(p)+(p.Banned?"  |  Banned":"")+(p.IsProtected?"  |  Protected":"")+CardWalletSummary()+
                (string.IsNullOrEmpty(_cardLastResult)?"":"\n\n"+_cardLastResult)+
                "\nNet ID: "+p.NetId+"  |  Crew ID: "+p.CrewId.ToString("N")+
                "\nVessel: "+p.AboardBoatIndex+"  |  Bubble: "+p.BubbleId+(p.BubbleLeader?" (leader)":"")+
                "\nPing: "+p.PingMs+" ms  |  Last port ID: "+p.LastPort+
                "\n"+(p.HasPose?"Position snapshot: "+p.RealPos:"Position unavailable")+"\n\n"+_rosterNotice;
        }
        private void InspectCardPlayer(AdminPlayerCard p)
        {
            if(p==null||p.NetId<=1||!p.Online)return;
            OpenInspectMapTarget(new AdminObservationEntry{Kind=AdminObservationKind.Player,Id=p.Id,NetId=p.NetId});
        }
        private void InspectCardVessel(AdminVesselCard v)
        {if(v!=null)OpenInspectMapTarget(new AdminObservationEntry{Kind=AdminObservationKind.Vessel,Id=v.Id,BoatIndex=v.BoatIndex,Generation=v.Generation});}
        private void AddCardPort(List<Entry> rows,bool surveyedOnly)
        {
            if(CardGranted("vessels.ports"))rows.Add(AdminEntry("Destination: "+(_rosterPort>=0?_rosterPortName:surveyedOnly?"Choose surveyed port":"Choose port"),"vessels.ports",()=>RosterOpenPorts(0)));
        }
        private string BuildCardWallet(AdminPlayerCard p,List<Entry> rows,out Entry primary)
        {
            primary=default;
            rows.Add(AdminEntry("Refresh wallet",AdminPlayerGiftWire.WalletRead,QueryCardWallet));
            if(_cardWallet==null||_cardWallet.PlayerId!=p.Id)return CardRecipientTitle(p)+"\nWallet unavailable. Refresh to continue.\n"+_rosterNotice;
            for(int i=0;i<4;i++)
            {
                int c=i;rows.Add(AdminEntry((_cardCurrency==i?"Selected: ":"")+FormatCompactCurrencyLabel(i)+" "+_cardWallet.Balances[i].ToString("N0",CultureInfo.InvariantCulture),AdminPlayerGiftWire.WalletRead,()=>{_cardCurrency=c;Refresh();}));
            }
            rows.Add(AdminEntry(_cardRemoveMoney?"Mode: remove (change)":"Mode: give (change)",AdminPlayerGiftWire.Wallet,()=>{_cardRemoveMoney=!_cardRemoveMoney;Refresh();}));
            rows.Add(AdminEntry("Amount: "+_cardMoneyAmount+" (edit)",AdminPlayerGiftWire.Wallet,()=>BeginAdminTyping(_cardMoneyAmount.ToString(CultureInfo.InvariantCulture),text=>{
                if(int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out int n)&&n>0)_cardMoneyAmount=n;
                else _rosterNotice="Enter a whole positive amount.";Refresh();},10)));
            int delta=_cardRemoveMoney?-_cardMoneyAmount:_cardMoneyAmount;
            long after=(long)_cardWallet.Balances[_cardCurrency]+delta;
            primary=AdminEntry("Preview money change",AdminPlayerGiftWire.Wallet,()=>PreparePlayerCardAction(AdminPlayerGiftWire.Wallet,
                AdminPlayerGiftWire.EncodeWallet(p.Id,_cardCurrency,delta)),after>=0&&after<=int.MaxValue);
            return CardRecipientTitle(p)+CardWalletSummary()+"\n\n"+FormatCompactCurrencyLabel(_cardCurrency)+": "+_cardWallet.Balances[_cardCurrency]+" -> "+after+
                (after<0||after>int.MaxValue?" (invalid balance)":"")+"\n"+(_cardWallet.Shared?"Changes the whole team's shared treasury.":"Changes only this player's wallet.")+"\n"+_rosterNotice;
        }
        private string BuildCardItems(AdminPlayerCard p,List<Entry> rows,out Entry primary)
        {
            primary=default;
            if(_cardItem==null)
            {
                rows.Add(AdminEntry("Search: "+(string.IsNullOrEmpty(_cardItemSearch)?"all":_cardItemSearch),AdminPlayerGiftWire.Catalog,()=>BeginAdminTyping(_cardItemSearch,v=>{_cardItemSearch=v;_cardItemPage=0;QueryCardItems();},32)));
                rows.Add(AdminEntry(_cardOnlyGiveable?"Show unavailable items":"Show giveable only",AdminPlayerGiftWire.Catalog,()=>{_cardOnlyGiveable=!_cardOnlyGiveable;_cardItemPage=0;QueryCardItems();}));
                rows.Add(AdminEntry("Refresh catalog",AdminPlayerGiftWire.Catalog,QueryCardItems));
                if(_cardItemPageData!=null)
                {
                    foreach(var item in _cardItemPageData.Rows)
                        rows.Add(AdminWindowRecord(AdminEntry(item.Label+" #"+item.NativeId,AdminPlayerGiftWire.Catalog,()=>{_cardItem=item;_cardItemCount=1;_cardItemOwner=AdminSpawnOwner.Personal;Refresh();},item.CanGive),
                            item.Category+" | "+item.Provider+" | "+(item.CanGive?"Max "+item.MaxCount:item.Reason)));
                    if(_cardItemPage>0)rows.Add(AdminEntry("Previous catalog page",AdminPlayerGiftWire.Catalog,()=>{_cardItemPage--;QueryCardItems();}));
                    if((_cardItemPage+1)*AdminPlayerGiftWire.PageSize<_cardItemPageData.Total)rows.Add(AdminEntry("Next catalog page",AdminPlayerGiftWire.Catalog,()=>{_cardItemPage++;QueryCardItems();}));
                }
                return CardRecipientTitle(p)+"\nChoose a qualified item from this player's catalog.\n"+(_cardItemPageData?.Total??0)+" results\n"+_rosterNotice;
            }
            var selected=_cardItem;
            rows.Add(AdminEntry("Back to item catalog",AdminPlayerGiftWire.Catalog,()=>{_cardItem=null;Refresh();}));
            rows.Add(AdminEntry("Quantity: "+_cardItemCount+" / "+selected.MaxCount+" (edit)",AdminPlayerGiftWire.Item,()=>BeginAdminTyping(_cardItemCount.ToString(CultureInfo.InvariantCulture),text=>{
                if(int.TryParse(text,NumberStyles.None,CultureInfo.InvariantCulture,out int n)&&n>=1&&n<=selected.MaxCount)_cardItemCount=n;
                else _rosterNotice="Quantity must be 1 to "+selected.MaxCount+".";Refresh();},2)));
            rows.Add(AdminEntry("Quantity -1",AdminPlayerGiftWire.Item,()=>{_cardItemCount--;Refresh();},_cardItemCount>1));
            rows.Add(AdminEntry("Quantity +1",AdminPlayerGiftWire.Item,()=>{_cardItemCount++;Refresh();},_cardItemCount<selected.MaxCount));
            foreach(var owner in new[]{AdminSpawnOwner.Personal,AdminSpawnOwner.Crew,AdminSpawnOwner.Public})
            {
                var captured=owner;rows.Add(AdminEntry((_cardItemOwner==owner?"Selected: ":"")+owner,AdminPlayerGiftWire.Item,()=>{_cardItemOwner=captured;Refresh();},owner!=AdminSpawnOwner.Crew||p.CrewId!=Guid.Empty));
            }
            primary=AdminEntry("Preview gift",AdminPlayerGiftWire.Item,()=>PreparePlayerCardAction(AdminPlayerGiftWire.Item,AdminPlayerGiftWire.EncodeItem(p.Id,selected.Key,_cardItemCount,_cardItemOwner)),
                selected.CanGive&&_cardItemCount>=1&&_cardItemCount<=selected.MaxCount&&CardPlaying(p)&&(_cardItemOwner!=AdminSpawnOwner.Crew||p.CrewId!=Guid.Empty));
            return CardRecipientTitle(p)+"\n\n"+selected.Label+" #"+selected.NativeId+" | "+selected.Provider+"\n"+_cardItemCount+" item(s), "+_cardItemOwner+
                "\nDelivered near this player on their accepted deck or near a known port. Not added to a hand or belt.\n"+_rosterNotice;
        }
        private string BuildCardBoats(AdminPlayerCard p,List<Entry> rows,out Entry primary)
        {
            primary=default;
            if(_cardBoat==null)
            {
                rows.Add(AdminEntry("Search hulls: "+(string.IsNullOrEmpty(_cardBoatSearch)?"all":_cardBoatSearch),AdminGiveVesselWire.CatalogAction,()=>BeginAdminTyping(_cardBoatSearch,v=>{_cardBoatSearch=v;Refresh();},32)));
                rows.Add(AdminEntry("Refresh hull catalog",AdminGiveVesselWire.CatalogAction,QueryCardBoats));
                foreach(var boat in _cardBoats??Array.Empty<AdminGiveVesselEntry>())
                {
                    if(!string.IsNullOrEmpty(_cardBoatSearch)&&boat.Label.IndexOf(_cardBoatSearch,StringComparison.OrdinalIgnoreCase)<0&&boat.Provider.IndexOf(_cardBoatSearch,StringComparison.OrdinalIgnoreCase)<0&&boat.PrefabIndex.ToString()!=_cardBoatSearch)continue;
                    rows.Add(AdminWindowRecord(AdminEntry(boat.Label,AdminGiveVesselWire.CatalogAction,()=>{_cardBoat=boat;Refresh();},boat.CanGive),boat.Provider+" | "+(boat.CanGive?"Qualified":boat.BlockedReason)));
                }
                return CardRecipientTitle(p)+"\nChoose a qualified new vessel.\n"+_rosterNotice;
            }
            var selected=_cardBoat;
            rows.Add(AdminEntry("Back to hull catalog",AdminGiveVesselWire.CatalogAction,()=>{_cardBoat=null;Refresh();}));
            AddCardPort(rows,true);
            primary=AdminEntry("Preview giving boat",AdminGiveVesselWire.GiveAction,()=>PreparePlayerCardAction(AdminGiveVesselWire.GiveAction,
                AdminGiveVesselWire.EncodeTarget(p.Id,p.CrewId,selected.PrefabIndex,_rosterPort)),selected.CanGive&&p.CrewId!=Guid.Empty&&_rosterPort>=0);
            return CardRecipientTitle(p)+"\n\nNew "+selected.Label+" ("+selected.Provider+")\nDestination: "+(_rosterPort<0?"Choose a surveyed port":_rosterPortName)+
                "\nFree gift; existing vessels and money are unchanged.\n"+_rosterNotice;
        }
        private bool CardRequiresSurveyedPort()=>_cardForm==PlayerCardForm.Boat||_cardForm==PlayerCardForm.LabBoat||CardMoveNeedsSurveyedPort()||_cardForm==PlayerCardForm.Vessel;
    }
}
