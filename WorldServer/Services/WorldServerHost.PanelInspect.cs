#if HEADLESS_SERVER
using System;
using System.Collections.Generic;
using System.Globalization;
using SailwindCoop.Net;
using Row=System.Collections.Generic.Dictionary<string,object>;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private bool PanelInspectWorld(out Guid world)
            => Guid.TryParse(Database.WorldId,out world)&&world!=Guid.Empty&&Database.WorldEpoch!=0;

        private static string PanelEnum<T>(T value)
        {
            string s=value.ToString();
            return char.ToLowerInvariant(s[0])+s.Substring(1);
        }

        private static Row PanelTargetRow(AdminTargetRef target)
        {
            var row=new Row
            {
                ["kind"]=PanelEnum(target.Kind),["worldId"]=target.WorldId.ToString("N"),
                ["worldEpoch"]=target.WorldEpoch.ToString(CultureInfo.InvariantCulture),
                ["numericId"]=target.NumericId,["prefabIndex"]=target.PrefabIndex,["boatIndex"]=target.BoatIndex,
                ["revision"]=target.Revision,["lifecycleRevision"]=target.LifecycleRevision,["generation"]=target.Generation,
                ["bubbleId"]=target.BubbleId,["bubbleEpoch"]=target.BubbleEpoch,["leaderNetId"]=target.LeaderNetId,
                ["poseEpoch"]=target.PoseEpoch
            };
            if(target.Id!=Guid.Empty)row["id"]=target.Id.ToString("N");
            if(target.VesselId!=Guid.Empty)row["vesselId"]=target.VesselId.ToString("N");
            return row;
        }

        private static bool PanelUInt(Row row,string key,out uint result,bool optional=false)
        {
            result=0;
            if(!row.TryGetValue(key,out object raw))return optional;
            if(raw is uint u){result=u;return true;}
            if(raw is int i&&i>=0){result=(uint)i;return true;}
            if(raw is long l&&l>=0&&l<=uint.MaxValue){result=(uint)l;return true;}
            if(raw is ushort s){result=s;return true;}
            return false;
        }

        private static bool PanelOptionalGuid(Row row,string key,out Guid result)
        {
            result=Guid.Empty;
            return !row.ContainsKey(key)||PanelGuid(row,key,out result);
        }

        private static bool TryPanelTarget(Row row,out AdminTargetRef target)
        {
            target=default;
            if(row==null||!PanelText(row,"kind",out string kind)||!PanelGuid(row,"worldId",out Guid world)||
                !PanelText(row,"worldEpoch",out string epochText)||!ulong.TryParse(epochText,NumberStyles.None,CultureInfo.InvariantCulture,out ulong epoch)||epoch==0||
                !PanelOptionalGuid(row,"id",out Guid id)||!PanelOptionalGuid(row,"vesselId",out Guid vessel)||
                !PanelUInt(row,"numericId",out uint numeric)||!PanelInt(row,"prefabIndex",-1,int.MaxValue,out int prefab)||
                !PanelUInt(row,"boatIndex",out uint boat)||boat>=ushort.MaxValue||
                !PanelUInt(row,"revision",out uint revision)||!PanelUInt(row,"lifecycleRevision",out uint life)||
                !PanelUInt(row,"generation",out uint generation)||!PanelUInt(row,"bubbleId",out uint bubble)||
                !PanelUInt(row,"bubbleEpoch",out uint bubbleEpoch)||!PanelUInt(row,"leaderNetId",out uint leader)||
                !PanelUInt(row,"poseEpoch",out uint pose))return false;
            foreach(string k in row.Keys)
                switch(k)
                {
                    case "kind":case "worldId":case "worldEpoch":case "id":case "vesselId":
                    case "numericId":case "prefabIndex":case "boatIndex":case "revision":case "lifecycleRevision":
                    case "generation":case "bubbleId":case "bubbleEpoch":case "leaderNetId":case "poseEpoch":break;
                    default:return false;
                }
            AdminTargetKind type;
            switch(kind)
            {
                case "item":type=AdminTargetKind.Item;break;
                case "vessel":type=AdminTargetKind.Vessel;break;
                case "player":type=AdminTargetKind.Player;break;
                case "bubble":type=AdminTargetKind.Bubble;break;
                default:return false;
            }
            // Transfer the exact identity returned by the live list. A client
            // cannot omit an epoch or promote an unqualified ID to another kind.
            target=new AdminTargetRef(type,world,epoch,id,numeric,prefab,(ushort)boat,revision,life,vessel,
                generation,bubble,bubbleEpoch,leader,pose);
            return target.IsValid;
        }

        private Row RunPanelInspect(Row request)
        {
            if(!PanelFields(request,"runId","target")||!PanelGuid(request,"runId",out Guid run)||
                !TryPanelTarget(SubObj(request,"target"),out var target))return PanelWorkbenchError("invalid");
            if(run!=_panelWorkbenchRun||!target.MatchesWorld(Database.WorldId,Database.WorldEpoch))return PanelWorkbenchError("conflict","World or workbench run changed.");
            lock(WalTx.SyncRoot)
            {
                if(!PanelWorkbenchAvailable)return PanelWorkbenchError("busy");
                // Unlike the in-game raycast's initial partial ID, the panel
                // already had a complete lifecycle from an authoritative row.
                // A zero supplied by a caller must not wildcard a replaced item.
                if(target.Kind==AdminTargetKind.Item&&(!Database.Items.TryGetValue(target.NumericId,out var item)||
                    item.LifecycleRevision!=target.LifecycleRevision))return PanelWorkbenchError("conflict","Item incarnation changed. Select again.");
                var reply=ReadInspectTarget(target,null);
                if(reply.Code!=AdminWorkbenchCode.Ok)return PanelWorkbenchError(PanelEnum(reply.Code),reply.Message);
                if(!AdminInspectWire.TryRead(reply.Payload,out var s)||!AdminInspectWire.SameTarget(target,s.Target))
                    return PanelWorkbenchError("conflict","Current inspection identity unavailable.");
                var row=PanelWorkbenchScope();
                row["code"]="ok";row["target"]=PanelTargetRow(s.Target);
                // Optional, current-only state. Older panels can ignore it; offline
                // records and stale targets must never look like an idle character.
                if (s.Target.Kind == AdminTargetKind.Player && Database.Players.TryGetValue(s.Target.Id, out var player) &&
                    PlayingSession(player) is WorldClientSession peer && peer.NetId == s.Target.NumericId && peer.PlayerPoseEpoch == s.Target.PoseEpoch)
                    row["adminMovement"] = PanelPlacementBlock(peer) switch
                    {
                        "waitForAdminTeleportFirst" => "teleporting",
                        "waitForAdminLandingFirst" => "flightOrLanding",
                        "returnFromAdminFlightFirst" => "projectedFlight",
                        _ => "none",
                    };
                row["name"]=s.Name;row["provider"]=s.Provider;row["source"]=PanelEnum(s.Source);
                row["frame"]=PanelEnum(s.Frame);row["ageMs"]=s.AgeMs;row["ageBasis"]=PanelEnum(s.AgeBasis);
                row["x"]=s.Frame==InspectFrame.None?null:(object)s.X;
                row["y"]=s.Frame==InspectFrame.None?null:(object)s.Y;
                row["z"]=s.Frame==InspectFrame.None?null:(object)s.Z;
                row["owner"]=s.Owner==Guid.Empty?"":s.Owner.ToString("N");
                row["holder"]=s.Holder==Guid.Empty?"":s.Holder.ToString("N");
                row["parent"]=s.Parent;row["writer"]=s.Writer;row["handover"]=s.Handover;row["placement"]=s.Placement;
                row["memberCount"]=s.MemberCount;row["simulatedCount"]=s.SimulatedCount;
                row["prewarmCount"]=s.PrewarmCount;row["horizonCount"]=s.HorizonCount;
                row["pingMs"]=s.PingMs;row["logicStampMs"]=s.LogicStampMs;row["producer"]=s.Producer;
                row["linkSamples"]=s.LinkSamples;row["jitterMs"]=s.JitterMs;row["members"]=s.Members;row["configuredTps"]=s.ConfiguredTps;
                return row;
            }
        }

        private AdminTargetRef PanelPlayerTarget(Guid world,WorldClientSession peer)
        {
            if(peer==null||peer.Stage!=PeerJoinStage.Playing||peer.NetId<=1||peer.PlayerId==Guid.Empty||
                !IsReasonablePos(peer.Routing.RealPos))return default;
            Clusterer.CurrentBubbles.TryGetValue(peer.Routing.BubbleId,out var bubble);
            return new AdminTargetRef(AdminTargetKind.Player,world,Database.WorldEpoch,id:peer.PlayerId,numericId:peer.NetId,
                bubbleId:peer.Routing.BubbleId,bubbleEpoch:peer.Routing.BubbleEpoch,leaderNetId:bubble?.LeaderNetId??0,
                poseEpoch:peer.PlayerPoseEpoch);
        }

        private AdminTargetRef PanelVesselTarget(Guid world,VesselRecord vessel)
        {
            if(!ValidObservationVessel(vessel))return default;
            Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId,out var bubble);
            return new AdminTargetRef(AdminTargetKind.Vessel,world,Database.WorldEpoch,id:vessel.VesselId,boatIndex:vessel.BoatIndex,
                prefabIndex:vessel.PrefabIndex,vesselId:vessel.VesselId,generation:vessel.Generation,
                bubbleId:vessel.AssignedBubbleId,bubbleEpoch:bubble?.BubbleEpoch??0,leaderNetId:bubble?.LeaderNetId??0);
        }

        private AdminTargetRef PanelBubbleTarget(Guid world,ActiveBubble bubble)
        {
            if(bubble==null||!IsReasonablePos(bubble.Centroid))return default;
            return new AdminTargetRef(AdminTargetKind.Bubble,world,Database.WorldEpoch,numericId:bubble.BubbleId,
                bubbleId:bubble.BubbleId,bubbleEpoch:bubble.BubbleEpoch,leaderNetId:bubble.LeaderNetId);
        }

        private AdminTargetRef PanelItemTarget(Guid world,ItemRecord item)
        {
            if(item==null||item.Placement==ItemPlacementKind.Tombstone||item.Placement==ItemPlacementKind.PlayerBelt)return default;
            VesselRecord vessel=null;
            ActiveBubble bubble=null;
            if(item.VesselId!=Guid.Empty&&Database.Vessels.TryGetValue(item.VesselId,out vessel)&&!vessel.IsStored)
                Clusterer.CurrentBubbles.TryGetValue(vessel.AssignedBubbleId,out bubble);
            else vessel=null;
            if(vessel==null&&item.LastLoosePose.BubbleId!=0&&
                Clusterer.CurrentBubbles.TryGetValue(item.LastLoosePose.BubbleId,out var shore)&&
                item.LastLoosePose.Matches(shore.BubbleId,shore.BubbleEpoch,shore.LeaderNetId,item.ItemRevision))bubble=shore;
            return new AdminTargetRef(AdminTargetKind.Item,world,Database.WorldEpoch,numericId:item.ItemId,prefabIndex:item.PrefabIndex,
                revision:item.ItemRevision,lifecycleRevision:item.LifecycleRevision,vesselId:vessel?.VesselId??Guid.Empty,
                boatIndex:vessel?.BoatIndex??0,generation:vessel?.Generation??0,bubbleId:bubble?.BubbleId??0,
                bubbleEpoch:bubble?.BubbleEpoch??0,leaderNetId:bubble?.LeaderNetId??0);
        }

        private static void AddPanelTarget(Row row,AdminTargetRef target)
        {
            if(target.IsValid)row["target"]=PanelTargetRow(target);
        }

        // Extend existing read response rows only. Offline and mutation replies
        // preserve their existing contract, and no new DB scan/history is needed.
        private Row AddPanelEntityTargets(Row result,string entity,string mode)
        {
            if(result==null||result.ContainsKey("error")||(mode!="list"&&mode!="detail")||
                !PanelWorkbenchAvailable||!PanelInspectWorld(out Guid world))return result;
            if(entity!="item"&&entity!="vessel"&&entity!="player")return result;
            void Add(Row row)
            {
                if(row==null)return;
                if(entity=="item")
                {
                    if(PanelUInt(row,"id",out uint id)&&Database.Items.TryGetValue(id,out var item))AddPanelTarget(row,PanelItemTarget(world,item));
                }
                else if(PanelGuid(row,"id",out Guid id))
                {
                    if(entity=="vessel"&&Database.Vessels.TryGetValue(id,out var v))AddPanelTarget(row,PanelVesselTarget(world,v));
                    if(entity=="player"&&_onlineSessionByPlayerId.TryGetValue(id,out uint session)&&
                        _sessionsById.TryGetValue(session,out var peer)&&peer.PlayerId==id)AddPanelTarget(row,PanelPlayerTarget(world,peer));
                }
            }
            if(mode=="list"&&result.TryGetValue("rows",out var raw)&&raw is IEnumerable<Row> rows)
                foreach(var row in rows)Add(row);
            else if(mode=="detail")Add(SubObj(result,entity));
            return result;
        }
    }
}
#endif
