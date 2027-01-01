using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

namespace SailwindCoop.WorldServer
{
    internal sealed class AdminRosterPrepared
    {
        internal AdminRosterPreview Preview = new AdminRosterPreview();
        internal Guid Operation;
        internal string Action, Fingerprint;
        internal AdminRosterTarget Target;
        internal string SessionFence, PlayerFence, Confirmation;
    }

    internal sealed class AdminRosterResult
    {
        internal bool Applied,Pending;
        internal string Error, Message;
    }

    public sealed partial class WorldServerHost
    {
        private static string RosterText(string input, int limit = 96)
        {
            if (string.IsNullOrEmpty(input)) return "";
            // Don't cut through surrogate pairs, or send unpaired UTF-16 from a damaged record.
            var result = new StringBuilder(Math.Min(input.Length, limit));
            for (int i=0; i<input.Length && result.Length<limit; i++)
            {
                char c = input[i];
                if (char.IsHighSurrogate(c) && i+1<input.Length && char.IsLowSurrogate(input[i+1]))
                {
                    if (result.Length+2>limit) break;
                    result.Append(c).Append(input[++i]);
                }
                else if (!char.IsSurrogate(c) && !char.IsControl(c)) result.Append(c);
            }
            return result.ToString();
        }

        private WorldClientSession RosterPlayingPeer(Guid id) =>
            _onlineSessionByPlayerId.TryGetValue(id, out uint sid) &&
            _sessionsById.TryGetValue(sid, out WorldClientSession s) &&
            s.PlayerId == id && s.Stage == PeerJoinStage.Playing ? s : null;

        private WorldClientSession[] RosterSessions(Guid id) => _sessionsById.Values
            .Where(s => s.Stage != PeerJoinStage.Connected && s.EffectivePlayerId == id)
            .OrderBy(s => s.SessionId).ToArray();

        private bool RosterProtectedPlayer(Guid id)
        {
            if (Identity.IsAdmin(id) || EmbeddedOwnerPlayerId == id || HostCrewRecord.Read(Database)?.OwnerPlayerId == id) return true;
            if (Database.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] marker) &&
                EmbeddedWorldOrigin.TryDecode(marker, out EmbeddedWorldOrigin origin) &&
                origin.OwnerPlayerId == id) return true;
            return RosterSessions(id).Any(s => (s.Endpoint ?? "").StartsWith("inproc:", StringComparison.OrdinalIgnoreCase));
        }

        private string RosterCrewName(Guid id) => Database.Crews.TryGetValue(id, out CrewRecord c) ?
            RosterText(c.Name) : "";

        private AdminPlayerCard RosterCard(PlayerRecord p)
        {
            var s = RosterPlayingPeer(p.PlayerId);
            var connection = s ?? RosterSessions(p.PlayerId).FirstOrDefault();
            var pos = s != null ? s.Routing.RealPos : p.SupportPos;
            // Offline ship anchors are hull-local, never present these as real coordinates.
            bool hasPose = IsFinite(pos) && (s != null || p.SupportKind == SupportAnchorKind.Shore);
            return new AdminPlayerCard
            {
                Id=p.PlayerId, CrewId=p.CrewId, Name=RosterText(p.Name), CrewName=RosterCrewName(p.CrewId),
                Stage=connection?.Stage.ToString() ?? "Offline", Online=connection != null,
                SupportVesselId=p.SupportVesselId, AboardBoatIndex=s?.AboardBoatIndex ?? p.SupportBoatIndex,
                HasPose=hasPose, RealPos=hasPose ? pos : Vector3.zero,
                NetId=s?.NetId ?? 0, BubbleId=s?.Routing.BubbleId ?? 0, BubbleEpoch=s?.Routing.BubbleEpoch ?? 0,
                PoseEpoch=s?.PlayerPoseEpoch ?? 0, BubbleLeader=s?.Routing.IsBubbleLeader ?? false,
                LastPort=p.LastVisitedPort, PingMs=s?.PingMs ?? -1, LastSeenUtcMs=p.LastSeenUtcMs,
                IsProtected=RosterProtectedPlayer(p.PlayerId), Banned=Identity.IsBanned(p.PlayerId)
            };
        }

        private AdminVesselCard RosterCard(VesselRecord v)
        {
            bool hasPose = !v.IsStored && IsFinite(v.RealPos);
            bool conditions = IsFinite(v.HullDamage) && IsFinite(v.WaterLevel);
            uint leader = Clusterer.CurrentBubbles.TryGetValue(v.AssignedBubbleId,out var bubble) ? bubble.LeaderNetId : 0;
            return new AdminVesselCard
            {
                Id=v.VesselId, OwnerId=v.OriginalOwnerPlayerId, CrewId=v.OwnerCrewId,
                Generation=v.Generation, BubbleId=v.AssignedBubbleId, LeaderNetId=leader, BoatIndex=v.BoatIndex,
                PrefabIndex=v.PrefabIndex, Moorings=v.Moorings.Count,
                Aboard=_sessionsById.Values.Count(s=>s.Stage==PeerJoinStage.Playing && s.AboardBoatIndex==v.BoatIndex),
                StorageKind=v.StorageKind, Label=RosterText(v.CustomName), Hull=RosterText(VesselCatalog.DescribeHull(v.PrefabIndex)),
                CrewName=RosterCrewName(v.OwnerCrewId), SimState=v.SimState.ToString(), HasPose=hasPose,
                HasConditions=conditions, ActiveYardVisit=v.ActiveYardVisitId!=Guid.Empty, RealPos=hasPose?v.RealPos:Vector3.zero,
                HullDamage=conditions?v.HullDamage:0, WaterLevel=conditions?v.WaterLevel:0
            };
        }

        private static bool RosterMatches(string query, params string[] fields) =>
            string.IsNullOrWhiteSpace(query) || fields.Any(field => (field ?? "").IndexOf(query.Trim(), StringComparison.OrdinalIgnoreCase)>=0);

        internal AdminRosterPage<AdminPlayerCard> AdminRosterPlayers(AdminRosterQuery q)
        {
            var list = Database.Players.Values.Where(p=>p!=null &&
                RosterMatches(q.Query,p.PlayerId.ToString("N"),p.Name,RosterCrewName(p.CrewId)))
                .OrderBy(p=>p.Name,StringComparer.OrdinalIgnoreCase).ThenBy(p=>p.PlayerId).ToArray();
            return new AdminRosterPage<AdminPlayerCard> { Total=list.Length, Offset=q.Offset,
                Rows=list.Skip(q.Offset).Take(q.Limit).Select(RosterCard).ToArray() };
        }

        internal AdminRosterPage<AdminVesselCard> AdminRosterVessels(AdminRosterQuery q)
        {
            var list=Database.Vessels.Values.Where(v=>v!=null &&
                RosterMatches(q.Query,v.VesselId.ToString("N"),v.BoatIndex.ToString(),v.CustomName,
                    VesselCatalog.DescribeHull(v.PrefabIndex),RosterCrewName(v.OwnerCrewId)))
                .OrderBy(v=>v.BoatIndex).ThenBy(v=>v.VesselId).ToArray();
            return new AdminRosterPage<AdminVesselCard>{ Total=list.Length,Offset=q.Offset,
                Rows=list.Skip(q.Offset).Take(q.Limit).Select(RosterCard).ToArray()};
        }

        private static AdminRosterPage<T> RosterDetail<T>(T row) where T:class =>
            new AdminRosterPage<T>{ Total=row==null?0:1, Offset=0, Rows=row==null?Array.Empty<T>():new[]{row} };

        private bool RosterReceiptRoom() => Database.Sidecars.ContainsKey("world_admin_receipts") ||
            (Database.Sidecars.Count<WorldDatabase.MaxInlineSidecarEntries && CheckpointWriter.HasSidecarRoom(Database,1));

        private static readonly HashSet<string> RosterVesselActions = new HashSet<string>(StringComparer.Ordinal)
        {
            "vessels.repair","vessels.drain","vessels.level","vessels.recover","vessels.restore","vessels.quarantine","vessels.trash","vessels.transfer"
        };
        private static readonly HashSet<string> RosterModerationActions = new HashSet<string>(StringComparer.Ordinal)
        { "players.kick","players.ban","players.unban" };

        // A certified LAB has a fixed signed admission set. Kick is session-only;
        // its roster must not offer a persistent ban/unban that can never commit.
        private const string RosterLabAdmissionRefusal = "LAB admission is immutable. Create a fresh LAB with the desired identities.";
        private bool RosterLabBanUnavailable(string action) =>
            (action=="players.ban" || action=="players.unban") && AdminLabFence.IsLab(Database);

        private string RosterSessionFence(Guid id) =>
            string.Join(";", RosterSessions(id).Select(s => s.MirrorSessionStamp + "/" + s.Stage + "/" +
                s.PlayerPoseEpoch + "/" + s.AboardBoatIndex + "/" + s.Routing.BubbleId + "/" + s.Routing.BubbleEpoch));

        private string RosterPlayerFence(PlayerRecord p) =>
            p.CrewId + "/" + p.SupportKind + "/" + p.SupportVesselId + "/" + p.SupportBoatIndex + "/" +
            p.SupportSceneKey + "/" + p.LastVisitedPort;

        private static AdminRosterPrepared RosterBlock(AdminRosterPrepared p, string reason)
        {
            p.Preview.Blocked = new[]{reason};
            return p;
        }

        private static string[] RosterBlockers(Row response)
        {
            if (response.TryGetValue("error",out object error)) return new[]{RosterText(Convert.ToString(error),80)};
            return response.TryGetValue("blocked",out object raw) && raw is IEnumerable<string> values
                ? values.Select(v=>RosterText(v,80)).Distinct().Take(32).ToArray() : new[]{"invalid preview"};
        }

        private static Row RosterLegacyRequest(AdminRosterPrepared prepared,string mode)
        {
            var t=prepared.Target;
            int separator=prepared.Action.IndexOf('.');
            string action=prepared.Action.Substring(separator+1);
            var row=new Row
            {
                ["mode"]=mode, ["entity"]=prepared.Action.Substring(0,separator)=="players"?"player":"vessel",
                ["action"]=action, ["id"]=t.Id.ToString("N"),
                ["port"]=t.Port,["targetCrewId"]=t.CrewId.ToString("N"),
                ["targetOwnerPlayerId"]=t.OwnerId==Guid.Empty?"":t.OwnerId.ToString("N"),
                ["note"]=t.Reason,["operationId"]=prepared.Operation.ToString("N"),
                ["fingerprint"]=prepared.Fingerprint ?? "",["confirm"]=prepared.Confirmation ?? ""
            };
            if (prepared.Action=="vessels.recover" || prepared.Action=="vessels.restore")
                row["target"]=new Row { ["placement"]="pier" };
            return row;
        }

        private bool PendingTradeTouchesPlayer(Guid playerId)
        {
            if(!Database.Players.TryGetValue(playerId,out var p))return false;
            return Database.Items.Values.Any(i=>i!=null && (i.UnpaidPurchase || i.BeforeSale!=null) &&
                (i.HolderPlayerId==playerId || i.BeforeSale?.HolderPlayerId==playerId ||
                 (p.BeltItemIds?.Contains(i.ItemId)??false)));
        }

        internal AdminRosterPrepared AdminRosterPrepare(string action, AdminRosterTarget input, Guid operation)
        {
            var p=new AdminRosterPrepared{ Action=action, Operation=operation };
            if (input==null || input.Id==Guid.Empty || operation==Guid.Empty) return RosterBlock(p,"invalid target");
            // Prepare holds its own immutable-by-convention DTO; caller edits are irrelevant to Apply.
            p.Target=AdminRosterWire.ReadTarget(AdminRosterWire.EncodeTarget(input.Id,input.Generation,input.Port,
                input.CrewId,input.OwnerId,input.Reason,input.ConfirmLast));
            var t=p.Target;
            if (RequiresStorageRecovery || IsDraining) return RosterBlock(p,"world unavailable");
            if (RosterLabBanUnavailable(action)) return RosterBlock(p,RosterLabAdmissionRefusal);
            if (RosterVesselActions.Contains(action))
            {
                if (!Database.Vessels.TryGetValue(t.Id,out var v) || t.Generation==0 || t.Generation!=v.Generation)
                    return RosterBlock(p,"vessel changed or missing");
                if ((action=="vessels.recover" || action=="vessels.restore") && t.Port<0)
                    return RosterBlock(p,"select a surveyed port");
                if (action=="vessels.transfer" && t.CrewId==Guid.Empty) return RosterBlock(p,"select a crew");
            }
            else if (action=="players.evacuate" || RosterModerationActions.Contains(action))
            {
                if (!Database.Players.TryGetValue(t.Id,out PlayerRecord player)) return RosterBlock(p,"player missing");
                p.SessionFence=RosterSessionFence(t.Id);
                p.PlayerFence=RosterPlayerFence(player);
                if (RosterModerationActions.Contains(action))
                {
                    if (RosterProtectedPlayer(t.Id)) return RosterBlock(p,"protected world owner/operator");
                    if (action=="players.kick" && p.SessionFence.Length==0) return RosterBlock(p,"player offline");
                    if (action=="players.ban" && Identity.IsBanned(t.Id)) return RosterBlock(p,"already banned");
                    if (action=="players.unban" && !Identity.IsBanned(t.Id)) return RosterBlock(p,"not banned");
                    // A pubkey-only legacy ban is not silently removed by a different identifier.
                    if (action=="players.unban" && !(Config.BlacklistIds ?? new List<string>()).Any(
                        s=>Guid.TryParse(s,out Guid id) && id==t.Id))
                        return RosterBlock(p,"use console to remove legacy public-key ban");
                    p.Preview.Impact = action.Substring(8)+" player "+RosterText(player.Name,32)+
                        "\nID "+t.Id.ToString("N")+"\nNo character data is deleted.";
                    return p;
                }
                if (t.Port<0) return RosterBlock(p,"select a port");
                if (RosterSessions(t.Id).Length!=0 && RosterPlayingPeer(t.Id)==null)
                    return RosterBlock(p,"player joining");
            }
            else return RosterBlock(p,"unsupported online operation");

            if(Database.RequiresNativeLampSockets)return RosterBlock(p,"native lamp socket layout: legacy admin mutation unavailable");
            if(p.Action=="players.evacuate" && PendingTradeTouchesPlayer(t.Id)) return RosterBlock(p,"pending_trade");
            if(!RosterReceiptRoom())return RosterBlock(p,"checkpoint receipt capacity exhausted");
            Row reply=RunVesselAdmin(RosterLegacyRequest(p,"preview"));
            p.Fingerprint=Field(reply,"fingerprint");
            p.Preview.Blocked=RosterBlockers(reply);
            p.Preview.Confirmation=Field(reply,"confirmText");
            if (p.Preview.Confirmation.Length!=0 && !t.ConfirmLast)
                p.Preview.Blocked=p.Preview.Blocked.Concat(new[]{"last vessel: explicit confirmation required"}).ToArray();
            p.Confirmation=t.ConfirmLast?p.Preview.Confirmation:"";
            if (RosterVesselActions.Contains(action))
            {
                p.Preview.Impact=action.Substring(8)+" vessel #"+Database.Vessels[t.Id].BoatIndex+
                    "\nID "+t.Id.ToString("N");
                if(p.Preview.Confirmation.Length!=0)p.Preview.Impact+="\nWARNING: last active vessel";
                if(action=="vessels.transfer")
                {
                    string resolvedOwner=Field(reply,"targetOwnerPlayerId");
                    p.Preview.Impact+="\nCrew "+t.CrewId.ToString("N")+
                        "\nOwner "+(Guid.TryParse(resolvedOwner,out var resolved)&&resolved!=Guid.Empty?resolved.ToString("N"):"crew-owned (no personal owner)");
                }
                else if(action=="vessels.recover" || action=="vessels.restore")
                    p.Preview.Impact+="\nPort "+t.Port+" "+RosterText(Field(reply,"portName"),30);
                int displaced=SimpleJson.GetInt(reply,"displacedOffline",0);
                if(displaced>0)
                {
                    p.Preview.Impact+="\nDisplaced offline: "+displaced;
                    string fallback=Field(reply,"fallbackVesselId");
                    if(Guid.TryParse(fallback,out Guid fallbackId) && fallbackId!=Guid.Empty)
                        p.Preview.Impact+="\nFallback hull "+fallbackId.ToString("N")+"\nBoat #"+SimpleJson.GetInt(reply,"fallbackBoat",0)+" deck anchor (0, 1.8, 0)";
                    else
                    {
                        string N(string k)=>reply.TryGetValue(k,out var value)?Convert.ToString(value,System.Globalization.CultureInfo.InvariantCulture):"?";
                        p.Preview.Impact+="\nShore fallback "+N("fallbackShoreX")+", "+N("fallbackShoreY")+", "+N("fallbackShoreZ");
                    }
                }
                p.Preview.Impact+="\nItems: "+SimpleJson.GetInt(reply,"items",0)+
                    ", foreign: "+SimpleJson.GetInt(reply,"foreign",0)+
                    ", mission: "+SimpleJson.GetInt(reply,"missions",0)+
                    "\nMoorings in/out: "+SimpleJson.GetInt(reply,"incomingMoorings",0)+"/"+SimpleJson.GetInt(reply,"outgoingMoorings",0);
                if (reply.TryGetValue("offline",out object offline) && offline is IEnumerable<string> anchors)
                    p.Preview.Impact+="\nOffline anchors: "+anchors.Count();
            }
            else p.Preview.Impact="Evacuate "+RosterText(Database.Players[t.Id].Name,32)+
                "\nID "+t.Id.ToString("N")+"\nPort "+t.Port+" "+RosterText(Field(reply,"portName"),26)+
                "\nVessel and inventory unchanged.";
            return p;
        }

        internal AdminRosterResult AdminRosterApply(AdminRosterPrepared p)
        {
            AdminRosterResult Fail(string reason)=>new AdminRosterResult{Error=reason};
            if (p==null) return Fail("blocked preview");
            if (RosterLabBanUnavailable(p.Action)) return Fail(RosterLabAdmissionRefusal);
            if (p.Preview.Blocked.Length!=0) return Fail("blocked preview");
            if (RequiresStorageRecovery || IsDraining) return Fail("world unavailable");
            var t=p.Target;
            if (t==null) return Fail("invalid target");
            if (RosterVesselActions.Contains(p.Action))
            {
                if (!Database.Vessels.TryGetValue(t.Id,out var v) || t.Generation!=v.Generation)
                    return Fail("vessel changed or missing");
                string quarantineBlock=AdminQuarantineVault.HullMutationBlock(Database,v,p.Action.Substring(8));
                if(quarantineBlock.Length!=0)return Fail(quarantineBlock);
            }
            else if (p.Action=="players.evacuate" || RosterModerationActions.Contains(p.Action))
            {
                if (!Database.Players.TryGetValue(t.Id,out var player) ||
                    p.SessionFence!=RosterSessionFence(t.Id) || p.PlayerFence!=RosterPlayerFence(player))
                    return Fail("player changed or reconnected");
                if (RosterModerationActions.Contains(p.Action))
                {
                    if (RosterProtectedPlayer(t.Id)) return Fail("protected world owner/operator");
                    bool ban=p.Action=="players.ban", unban=p.Action=="players.unban";
                    string note="";
                    if ((ban || unban) && (Identity.IsBanned(t.Id)!=unban ||
                        !TryCommitAccessChange(nameof(ServerConfig.BlacklistIds),t.Id.ToString("N"),ban,out bool changed,out note)))
                        return Fail(string.IsNullOrEmpty(note)?"ban state changed":note);
                    if (unban && Identity.IsBanned(t.Id)) return new AdminRosterResult{Applied=true,Message="GUID ban removed; another ban still applies."};
                    if (!unban)
                    {
                        foreach (var s in RosterSessions(t.Id))
                        {
                            _transport.DisconnectPeer(s.SessionId,RejectReason.SessionLocked,ban?"Banned by operator.":"Kicked by operator.");
                            OnAdminPeerDisconnected(s.SessionId,ban?"admin-ban":"admin-kick");
                        }
                    }
                    return new AdminRosterResult{Applied=true,Message="Moderation applied."+note};
                }
            }
            else return Fail("unsupported online operation");
            if(Database.RequiresNativeLampSockets) return Fail("native lamp socket layout: legacy admin mutation unavailable");
            if(p.Action=="players.evacuate" && PendingTradeTouchesPlayer(t.Id)) return Fail("pending_trade");
            if(!RosterReceiptRoom())return Fail("checkpoint receipt capacity exhausted");
            Row current=RunVesselAdmin(RosterLegacyRequest(p,"preview"));
            if (RosterBlockers(current).Length!=0 || p.Fingerprint!=Field(current,"fingerprint"))
                return Fail("target or dependencies changed");
            // The preexisting admin RPC writes a baseline before its WAL op. Require an actual
            // published checkpoint; do not continue a transaction referring to unsaved records.
            if (WriteAndPruneCheckpoint(adminBaseline:true)==null) return Fail("checkpoint failed");
            if (RequiresStorageRecovery || IsDraining) return Fail("world unavailable");
            if(Database.RequiresNativeLampSockets) return Fail("native lamp socket layout: legacy admin mutation unavailable");
            if(p.Action=="players.evacuate" && PendingTradeTouchesPlayer(t.Id)) return Fail("pending_trade");
            if(!RosterReceiptRoom())return Fail("checkpoint receipt capacity exhausted");
            Row result=DispatchBuiltInAdminRpc(Database,this,Config,RosterLegacyRequest(p,"apply"),skipAdminBaseline:true);
            return result.ContainsKey("applied") ? new AdminRosterResult{Applied=true,Message="Committed."} :
                Fail(Field(result,"error"));
        }

        private Guid RosterOperation(WorldClientSession session,AdminWorkbenchRequest request)
        {
            // Existing WAL receipt key is a GUID, but workbench operations are scoped by actor and action.
            using (var hash=SHA256.Create())
            {
                byte[] key=hash.ComputeHash(Encoding.UTF8.GetBytes("admin-roster-v1/"+Database.WorldId+"/"+Database.WorldEpoch.ToString(System.Globalization.CultureInfo.InvariantCulture)+"/"+session.PlayerId.ToString("N")+
                    "/"+request.ActionId+"/"+request.OperationId.ToString("N")));
                byte[] id=new byte[16]; Array.Copy(key,id,16); return new Guid(id);
            }
        }

        partial void RegisterAdminPlayersVessels(AdminWorkbenchRegistry registry)
        {
            RegisterAdminVesselJoin(registry);
            RegisterNativeRosterSpawn(registry);
            RegisterAdminPlayerVesselMove(registry);
            registry.AddRead("vessels.ports",(_,r)=>RosterRead(()=>
            {
                var q=AdminRosterWire.ReadQuery(r.Payload);
                var ports=Ports.GetAllPorts().Where(p=>RosterMatches(q.Query,p.Name,p.PortIndex.ToString())).OrderBy(p=>p.PortIndex).ToArray();
                return AdminRosterWire.WritePorts(new AdminRosterPage<AdminRosterPort>
                {
                    Total=ports.Length,Offset=q.Offset,Rows=ports.Skip(q.Offset).Take(q.Limit).Select(p=>
                        new AdminRosterPort{Id=p.PortIndex,Name=RosterText(p.Name),Surveyed=Ports.HasSurveyedAnchorage(p.PortIndex)}).ToArray()
                });
            }));
            registry.AddRead("players.list",(_,r)=>RosterRead(()=>AdminRosterWire.WritePlayers(AdminRosterPlayers(AdminRosterWire.ReadQuery(r.Payload)))));
            registry.AddRead("vessels.list",(_,r)=>RosterRead(()=>AdminRosterWire.WriteVessels(AdminRosterVessels(AdminRosterWire.ReadQuery(r.Payload)))));
            registry.AddRead("players.detail",(_,r)=>RosterRead(()=>
            {
                Database.Players.TryGetValue(AdminRosterWire.ReadTarget(r.Payload).Id,out var player);
                return AdminRosterWire.WritePlayers(RosterDetail(player==null?null:RosterCard(player)));
            }));
            registry.AddRead("vessels.detail",(_,r)=>RosterRead(()=>
            {
                Database.Vessels.TryGetValue(AdminRosterWire.ReadTarget(r.Payload).Id,out var vessel);
                return AdminRosterWire.WriteVessels(RosterDetail(vessel==null?null:RosterCard(vessel)));
            }));
            foreach(string action in RosterVesselActions.Concat(RosterModerationActions).Concat(new[]{"players.evacuate"}))
            {
                // LAB is genesis-only; registration is scoped to the current world and epoch.
                if (RosterLabBanUnavailable(action)) continue;
                bool moderation=RosterModerationActions.Contains(action);
                registry.AddWrite(action,labOnly:false,(s,r)=>
                {
                    try
                    {
                        var target=AdminRosterWire.ReadTarget(r.Payload);
                        var prepared=AdminRosterPrepare(action,target,RosterOperation(s,r));
                        return new AdminWorkbenchPrepared(new AdminWorkbenchReply(
                            prepared.Preview.Blocked.Length==0?AdminWorkbenchCode.Prepared:AdminWorkbenchCode.Conflict,
                            prepared.Preview.Impact,AdminRosterWire.WritePreview(prepared.Preview)),prepared);
                    }
                    catch(InvalidDataException ex){return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,ex.Message));}
                },(s,r,state)=>
                {
                    var p=state as AdminRosterPrepared;
                    if(p==null || p.Operation!=RosterOperation(s,r)) return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Operation changed.");
                    var result=AdminRosterApply(p);
                    return result.Applied?new AdminWorkbenchReply(AdminWorkbenchCode.Applied,result.Message):
                        new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,result.Error);
                },
                status: moderation?null:(Func<WorldClientSession,AdminWorkbenchRequest,AdminWorkbenchReply>)((s,r)=>
                {
                    string receipt=EconomyEngine.FindAdminReceipt(Database,RosterOperation(s,r).ToString("N"));
                    return receipt==null?new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No retained receipt. Do not retry blindly."):
                        new AdminWorkbenchReply(AdminWorkbenchCode.Applied,"Committed; runtime projection may need verification.");
                }));
            }
        }

        private static AdminWorkbenchReply RosterRead(Func<byte[]> read)
        {
            try { return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,payload:read()); }
            catch(InvalidDataException ex){ return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,ex.Message); }
        }
    }
}
