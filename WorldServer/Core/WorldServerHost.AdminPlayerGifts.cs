using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using Row=System.Collections.Generic.Dictionary<string,object>;

namespace SailwindCoop.WorldServer
{
    // Both the local web operator and the authenticated in-game operator use
    // PlayerAdmin's exact wallet, item catalog, placement and receipt kernels.
    // The game adapter does not invent a panel session or accept command text.
    public sealed partial class WorldServerHost
    {
        private sealed class PlayerGiftPrepared
        {
            internal Guid Actor, Operation;
            internal Row Request;
            internal string Fingerprint;
        }

        private static string GiftDisplay(string text,int bytes)
        {
            string safe=RosterText(text,bytes);
            int length=0,used=0;
            while(length<safe.Length)
            {
                char c=safe[length];
                int n=c<0x80?1:c<0x800?2:char.IsHighSurrogate(c)?4:3;
                if(used+n>bytes)break;
                used+=n;length+=n==4?2:1;
            }
            return length==safe.Length?safe:safe.Substring(0,length);
        }

        private AdminWorkbenchReply ReadPlayerGiftWallet(AdminWorkbenchRequest request)
        {
            if(!AdminPlayerGiftWire.TryReadWalletRead(request.Payload,out Guid id))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Select a player.");
            lock(WalTx.SyncRoot)
            {
                if(!Database.Players.TryGetValue(id,out var player)||player==null)
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Player no longer exists.");
                var balances=Economy.ResolveActiveWallet(player,out var crew);
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,payload:AdminPlayerGiftWire.EncodeWalletReply(
                    new AdminPlayerWalletView{PlayerId=id,CrewId=crew?.CrewId??Guid.Empty,
                        CrewName=GiftDisplay(crew?.Name,256),Balances=(int[])balances.Clone(),
                        Shared=crew!=null,Online=PlayingSession(player)!=null}));
            }
        }

        private AdminWorkbenchReply ReadPlayerGiftCatalog(AdminWorkbenchRequest request)
        {
            if(!AdminPlayerGiftWire.TryReadCatalog(request.Payload,out Guid id,out string search,out int page,out bool only))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Invalid recipient catalog request.");
            lock(WalTx.SyncRoot)
            {
                var response=RunVesselAdmin(new Row{{"entity","player"},{"mode","list"},{"action","catalog"},
                    {"id",id.ToString("N")},{"q",search},{"offset",page*AdminPlayerGiftWire.PageSize},{"limit",AdminPlayerGiftWire.PageSize},{"all",!only}});
                if(response.ContainsKey("error"))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,Field(response,"error"));
                var blockers=RosterBlockers(response);
                if(blockers.Length!=0)return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Recipient catalog unavailable: "+string.Join(", ",blockers));
                var rows=(List<Row>)response["rows"];
                var result=new AdminPlayerGiftCatalogPage
                {
                    PlayerId=id,Total=SimpleJson.GetInt(response,"total",0),
                    Rows=rows.Select(e=>new AdminPlayerGiftRow
                    {
                        Key=Field(e,"key"),Label=GiftDisplay(Field(e,"label"),220),Category=GiftDisplay(Field(e,"category"),120),
                        Provider=GiftDisplay(Field(e,"provider"),180),Reason=GiftDisplay(Field(e,"reason"),300),
                        NativeId=SimpleJson.GetInt(e,"prefab",-1),MaxCount=SimpleJson.GetInt(e,"maxCount",0),
                        CanGive=SimpleJson.GetBool(e,"canGive",false)
                    }).ToArray()
                };
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,payload:AdminPlayerGiftWire.EncodeCatalogReply(result));
            }
        }

        private AdminWorkbenchPrepared PreparePlayerGift(WorldClientSession actor,AdminWorkbenchRequest request)
        {
            var preview=new AdminRosterPreview();
            AdminWorkbenchPrepared Refuse(AdminWorkbenchCode code,string reason)
            {
                preview.Blocked=new[]{RosterText(reason,80)};
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(code,reason,AdminRosterWire.WritePreview(preview)));
            }
            Guid recipient;Row target;string action;
            if(request.ActionId==AdminPlayerGiftWire.Wallet)
            {
                if(!AdminPlayerGiftWire.TryReadWallet(request.Payload,out recipient,out int currency,out int delta))
                    return Refuse(AdminWorkbenchCode.Invalid,"Invalid wallet request.");
                action="wallet";target=new Row{{"currency",currency},{"delta",delta}};
            }
            else if(request.ActionId==AdminPlayerGiftWire.Item)
            {
                if(!AdminPlayerGiftWire.TryReadItem(request.Payload,out recipient,out string key,out int count,out var ownership))
                    return Refuse(AdminWorkbenchCode.Invalid,"Invalid item request.");
                action="grant";target=new Row{{"key",key},{"count",count},{"owner",ownership==AdminSpawnOwner.Personal?"personal":ownership==AdminSpawnOwner.Crew?"crew":"public"}};
            }
            else return Refuse(AdminWorkbenchCode.Invalid,"Unknown player gift.");

            lock(WalTx.SyncRoot)
            {
                if(!Database.Players.TryGetValue(recipient,out var player)||player==null)
                    return Refuse(AdminWorkbenchCode.Conflict,"Player no longer exists.");
                if(Database.RequiresNativeLampSockets)
                    return Refuse(AdminWorkbenchCode.Conflict,"Native lamp layout: existing admin mutation unavailable.");
                if(action=="wallet"&&!RosterReceiptRoom())
                    return Refuse(AdminWorkbenchCode.Conflict,"Technical receipt capacity exhausted.");
                // Derive the durable operation from the authenticated OPERATOR.
                // The spawn ledger's historical Actor field denotes the beneficiary.
                // This preserves the existing replay schema and separates the two identities.
                Guid operation=RosterOperation(actor,request);
                if(EconomyEngine.FindAdminReceipt(Database,operation.ToString("N"))!=null||AdminSpawnLedger.TryGet(Database,operation,out _))
                    return Refuse(AdminWorkbenchCode.Conflict,"Operation already committed; check its receipt.");
                var input=new Row{{"entity","player"},{"mode","preview"},{"action",action},{"id",recipient.ToString("N")},
                    {"target",target},{"operationId",operation.ToString("N")},{"note",""}};
                var result=RunVesselAdmin(input);
                if(result.ContainsKey("error"))return Refuse(AdminWorkbenchCode.Conflict,Field(result,"error"));
                preview.Blocked=RosterBlockers(result);
                string targetName=RosterText(player.Name,32)+" / "+recipient.ToString("N");
                if(action=="wallet")
                {
                    string[] names={"Al'Ankh Lions","Emerald Dragons","Aestrin Crowns","Gold Lions"};
                    string wallet=SimpleJson.GetBool(result,"shared",false)? "Crew treasury: "+RosterText(Field(result,"crew"),48):"Personal wallet";
                    preview.Impact="Change money for "+targetName+"\n"+wallet+"\n"+names[(int)target["currency"]]+": "+
                        SimpleJson.GetInt(result,"before",0).ToString(CultureInfo.InvariantCulture)+" -> "+Convert.ToString(result.TryGetValue("after",out var after)?after:0,CultureInfo.InvariantCulture);
                }
                else
                {
                    string place=Field(result,"place");
                    preview.Impact="Give "+RosterText(Field(result,"label"),72)+" x"+target["count"]+" to "+targetName+
                        "\nOwner: "+Field(result,"owner")+"\n"+(place=="deck"?"Deck: "+RosterText(Field(result,"boat"),48):place=="shore"?"Beside player on shore":"Placement unavailable");
                    if(!string.IsNullOrEmpty(Field(result,"reason")))preview.Impact+="\n"+RosterText(Field(result,"reason"),100);
                }
                var code=preview.Blocked.Length==0?AdminWorkbenchCode.Prepared:AdminWorkbenchCode.Conflict;
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(code,preview.Impact,AdminRosterWire.WritePreview(preview)),
                    code==AdminWorkbenchCode.Prepared?new PlayerGiftPrepared{Actor=actor.PlayerId,Operation=operation,Request=input,
                        Fingerprint=Field(result,"fingerprint")}:null);
            }
        }

        private AdminWorkbenchReply ApplyPlayerGift(WorldClientSession actor,AdminWorkbenchRequest request,object state)
        {
            if(!(state is PlayerGiftPrepared p)||p.Actor!=actor.PlayerId||p.Operation!=RosterOperation(actor,request))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Gift preview changed.");
            lock(WalTx.SyncRoot)
            {
                var input=new Row(p.Request){["mode"]="apply",["fingerprint"]=p.Fingerprint};
                var reply=RunVesselAdmin(input);
                if(!SimpleJson.GetBool(reply,"applied",false))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Recipient, wallet or placement changed; refresh and preview again.");
                return PlayerGiftReceipt(request.ActionId,p.Operation);
            }
        }

        private AdminWorkbenchReply PlayerGiftReceipt(string action,Guid operation)
        {
            lock(WalTx.SyncRoot)
            {
                if(action==AdminPlayerGiftWire.Item&&AdminSpawnLedger.TryGet(Database,operation,out var receipt))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Gift committed for player "+receipt.Actor.ToString("N")+
                        "; "+receipt.Ids.Length+" item(s).",AdminSpawnWire.EncodeIds(receipt.Ids));
                if(action==AdminPlayerGiftWire.Wallet&&EconomyEngine.FindAdminReceipt(Database,operation.ToString("N"))!=null)
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Money change committed; refresh the player's balance.");
                return new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained technical receipt; inspect current state before retrying.");
            }
        }

        private void RegisterAdminPlayerGifts(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminPlayerGiftWire.WalletRead,(_,r)=>ReadPlayerGiftWallet(r),AdminWorkbenchRole.Operator);
            registry.AddRead(AdminPlayerGiftWire.Catalog,(_,r)=>ReadPlayerGiftCatalog(r),AdminWorkbenchRole.Operator);
            foreach(string action in new[]{AdminPlayerGiftWire.Wallet,AdminPlayerGiftWire.Item})
                registry.AddWrite(action,labOnly:false,PreparePlayerGift,ApplyPlayerGift,
                    status:(actor,r)=>PlayerGiftReceipt(r.ActionId,RosterOperation(actor,r)),receiptOnly:true);
        }
    }
}
