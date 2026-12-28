using System;
using System.Collections.Generic;
using System.Linq;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private sealed class AdminPreparedItemSpawn
        {
            internal AdminSpawnPlan Plan;
            internal AdminSpawnInput Input;
            internal Vector3 Anchor;
            internal uint Bubble, Epoch;
        }

        partial void RegisterAdminCatalog(AdminWorkbenchRegistry registry)
        {
            registry.AddRead(AdminSpawnWire.List, QueryAdminSpawnCatalog);
            // The first spawn lifecycle is an explicitly provisioned LAB action.
            // LIVE catalog inspection is always read-only.
            registry.AddWrite(AdminSpawnWire.Spawn,true,PrepareAdminItemSpawn,ApplyAdminItemSpawn,StatusAdminItemSpawn,
                AdminWorkbenchRole.Tester);
        }

        internal AdminSpawnCatalogEntry[] CurrentAdminSpawnCatalog(WorldClientSession actor)
        {
            bool vanillaSource=CatalogOverrides==null||!CatalogOverrides.HasAnyOverride;
            // Do not infer native admission from a client-supplied prefab index or claim in the spawn request.
            // These are the existing independently negotiated native gameplay adapters.
            bool caulk=vanillaSource&&actor.SupportsDedicatedCaulk&&
                _sessionsByNetId.Values.All(p=>p.SupportsDedicatedCaulk);
            bool charts=vanillaSource&&DeckChartsEnabled;
            bool meals=vanillaSource&&Database.RequiresNativeConsumption&&actor.SupportsNativeConsumption&&
                _sessionsByNetId.Values.All(p=>p.SupportsNativeConsumption);
            var flarePin=ModCompat.GetPinnedModApisSnapshot().FirstOrDefault(ModConsumable.IsCompatible);
            bool LiveFlares(WorldClientSession p)=>flarePin!=null&&Array.Exists(p.ModApis??Array.Empty<ModRegistrationRecord>(),
                row=>NativeContentAdmission.LiveFlares(row));
            bool flaresLive=LiveFlares(actor)&&_sessionsByNetId.Values.All(LiveFlares);
            bool flaresInstalled=Array.Exists(actor.ModApis??Array.Empty<ModRegistrationRecord>(),r=>r?.ModId==ModConsumable.ModId);
            bool kemyInstalled=Array.Exists(actor.ModApis??Array.Empty<ModRegistrationRecord>(),KemyNavigationWire.Matches);
            var rows=AdminSpawnCatalog.Build(ItemCatalog,Database,_worldContent,caulk,charts,
                id=>UsesWorldContentCatalog(actor,id)&&_sessionsByNetId.Values.All(p=>UsesWorldContentCatalog(p,id)),meals,flarePin,flaresLive,flaresInstalled,kemyInstalled,VanillaItemCatalog.Items,SharedModItems());
            // Server plugins may declare another projection source. Never authorize creation of
            // an ID whose ownership collides with that source, even if its display label matches.
            var installed=CapturePluginAtomicRegistry();
            foreach(var e in rows)
            {
                if(!e.CanSpawn)continue;
                if(installed.Compiled?.DeclaresNativePrefab(e.NativeId)==true||
                    installed.Submitted.Any(pack=>pack==null||pack.Items.Any(item=>item==null||item.NativePrefab==e.NativeId)))
                    e.BlockedReason="A plugin claims the native prefab slot.";
            }
            return rows;
        }

        private AdminWorkbenchReply QueryAdminSpawnCatalog(WorldClientSession actor,AdminWorkbenchRequest request)
        {
            if(!AdminSpawnWire.TryReadList(request.Payload,out string search,out int page,out bool only))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Invalid catalog query.");
            lock(WalTx.SyncRoot)
            {
                var rows=CurrentAdminSpawnCatalog(actor).Where(e=>
                    (!only||e.CanSpawn)&&(string.IsNullOrEmpty(search)||e.Key.IndexOf(search,StringComparison.OrdinalIgnoreCase)>=0||
                    (e.Label??"").IndexOf(search,StringComparison.OrdinalIgnoreCase)>=0||
                    (e.Category??"").IndexOf(search,StringComparison.OrdinalIgnoreCase)>=0||
                    e.NativeId.ToString(System.Globalization.CultureInfo.InvariantCulture)==search||
                    (e.Provider??"").IndexOf(search,StringComparison.OrdinalIgnoreCase)>=0)).ToArray();
                return new AdminWorkbenchReply(AdminWorkbenchCode.Ok,"",AdminSpawnWire.EncodeListReply(rows.Length,
                    rows.Skip(page*AdminSpawnWire.PageSize).Take(AdminSpawnWire.PageSize).ToArray()));
            }
        }

        internal AdminWorkbenchPrepared PrepareAdminItemSpawn(WorldClientSession actor,AdminWorkbenchRequest request)
        {
            if(!AdminSpawnWire.TryReadSpawn(request.Payload,out var input))
                return RejectSpawn(AdminWorkbenchCode.Invalid,"Invalid spawn request.");
            lock(WalTx.SyncRoot)
            {
                if(!Database.IsDurableCommandWorld||(Database.RequiredDurableFeatures&DurableWorldFeatures.AtomicIntentV1)!=0)
                    return RejectSpawn(AdminWorkbenchCode.Unsupported,"This LAB world cannot fence durable admin operations.");
                if(AdminSpawnLedger.TryGet(Database,request.OperationId,out _))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,"Operation already used; check status.");
                if(!AdminSpawnLedger.HasRoom(Database,AdminSpawnLedger.Read(Database)))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,"Spawn history is full. Create a fresh LAB world.");
                var entry=CurrentAdminSpawnCatalog(actor).SingleOrDefault(e=>e.Key==input.Key);
                if(entry==null||!entry.CanSpawn)
                    return RejectSpawn(AdminWorkbenchCode.Unsupported,entry?.BlockedReason??"Unknown qualified catalog key.");
                if(input.Count>1&&entry.Footprint>1f)
                    return RejectSpawn(AdminWorkbenchCode.Unsupported,"Create an item of this size one at a time.");
                if(!TryAdminSpawnAnchor(actor,out var player,out var vessel,out var anchor,out string reason))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,reason);
                if(!TryAdminSpawnOwnership(player,input.Owner,out var owner,out var crew,out var mode))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,"Crew is not available.");
                // A compact bounded grid at the actor's current accepted support. The
                // server can check canonical occupancy, not Unity collider/terrain geometry.
                // No network object or save mutation happens during this preview.
                var positions=new Vector3[input.Count];
                for(int i=0;i<positions.Length;i++)
                {
                    float x=(i%5-(Math.Min((int)input.Count,5)-1)*.5f)*1.25f;
                    positions[i]=anchor+new Vector3(x,.3f,1.3f+(i/5)*1.25f);
                }
                var plan=new AdminSpawnPlan(entry,vessel==null?ItemPlacementKind.WorldShore:ItemPlacementKind.VesselDeck,
                    vessel?.VesselId??Guid.Empty,vessel?.Generation??0,owner,crew,mode,positions);
                if(!AdminSpawnSpaceClear(plan))
                    return RejectSpawn(AdminWorkbenchCode.Conflict,"A canonical item occupies the proposed area. Move to a clear space.");
                return new AdminWorkbenchPrepared(new AdminWorkbenchReply(AdminWorkbenchCode.Prepared,
                    "Preview only; physics and terrain are not certified.",AdminSpawnWire.EncodePreview(new AdminSpawnPreview {
                        Key=input.Key, VesselId=plan.Vessel, Generation=plan.Generation, Positions=positions, Owner=input.Owner
                    })),new AdminPreparedItemSpawn{Input=input,Plan=plan,Anchor=anchor,Bubble=actor.Routing.BubbleId,Epoch=actor.Routing.BubbleEpoch});
            }
        }

        private static AdminWorkbenchPrepared RejectSpawn(AdminWorkbenchCode code,string reason)
            =>new AdminWorkbenchPrepared(new AdminWorkbenchReply(code,reason));

        internal AdminWorkbenchReply ApplyAdminItemSpawn(WorldClientSession actor,AdminWorkbenchRequest request,object state)
        {
            if(!(state is AdminPreparedItemSpawn prepared))
                return new AdminWorkbenchReply(AdminWorkbenchCode.Invalid,"Missing spawn preview.");
            Scheduler.AssertServerThread(nameof(ApplyAdminItemSpawn));
            lock(WalTx.SyncRoot)
            {
                // Receipt recovery is separate from application: an already committed operation
                // never republishes an object or allocates another ID if the ACK was lost.
                if(AdminSpawnLedger.TryGet(Database,request.OperationId,out var previous))
                    return SpawnReceiptReply(actor,request,previous);
                var entry=CurrentAdminSpawnCatalog(actor).SingleOrDefault(e=>e.Key==prepared.Input.Key);
                if(entry==null||!entry.CanSpawn||actor.Routing.BubbleId!=prepared.Bubble||actor.Routing.BubbleEpoch!=prepared.Epoch)
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Catalog or simulation scope changed. Preview again.");
                if(!TryAdminSpawnAnchor(actor,out var player,out var vessel,out var anchor,out string reason))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,reason);
                if((anchor-prepared.Anchor).sqrMagnitude>1f||!TryAdminSpawnOwnership(player,prepared.Input.Owner,out var owner,out var crew,out var mode))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Actor position or ownership changed. Preview again.");
                var live=new AdminSpawnPlan(entry,vessel==null?ItemPlacementKind.WorldShore:ItemPlacementKind.VesselDeck,
                    vessel?.VesselId??Guid.Empty,vessel?.Generation??0,owner,crew,mode,prepared.Plan.Positions);
                if(!live.Fingerprint().SequenceEqual(prepared.Plan.Fingerprint())||!AdminSpawnSpaceClear(live))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Spawn target, ownership or occupancy changed. Preview again.");
                if(!Wal.CanWriteDurableFeature(DurableWorldFeatures.AdminWorkbenchV1))
                    Checkpoints.FenceOptionalFeature(Database,DurableWorldFeatures.AdminWorkbenchV1);
                if(!Economy.CommitAdminSpawnBatch(actor.PlayerId,request.RunId,request.OperationId,live,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),out var receipt,out bool created,out string error))
                    return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,error);
                if(created)
                {
                    // After WAL success, the existing projection queues deliver item IDs to the
                    // proper bubble and joining peers. A receipt means committed, not materialized.
                    PublishSpawnedItems(receipt.Ids,vessel);
                }
                return SpawnReceiptReply(actor,request,receipt);
            }
        }

        private AdminWorkbenchReply StatusAdminItemSpawn(WorldClientSession actor,AdminWorkbenchRequest request)
        {
            lock(WalTx.SyncRoot)
                return AdminSpawnLedger.TryGet(Database,request.OperationId,out var receipt)
                    ?SpawnReceiptReply(actor,request,receipt,factoryStatus:true)
                    :new AdminWorkbenchReply(AdminWorkbenchCode.Unknown,"No durable spawn receipt. Do not retry blindly.");
        }

        private static AdminWorkbenchReply SpawnReceiptReply(WorldClientSession actor,AdminWorkbenchRequest request,
            AdminSpawnLedger.Receipt receipt,bool factoryStatus=false)
        {
            if(receipt.Actor!=actor.PlayerId||receipt.RunId!=request.RunId)
                return new AdminWorkbenchReply(AdminWorkbenchCode.Conflict,"Operation identity conflict.");
            return new AdminWorkbenchReply(AdminWorkbenchCode.Applied,factoryStatus?"Factory creation receipt retained. Initiating action is not recorded; inspect the returned IDs.":"Committed. Projection/terrain still needs observation.",
                AdminSpawnWire.EncodeIds(receipt.Ids));
        }

        private const string ShoreSpawnReason="Shore spawn requires a supported pose near a known port. Terrain still needs observation.";

        private bool TryAdminSpawnAnchor(WorldClientSession actor,out PlayerRecord player,out VesselRecord vessel,
            out Vector3 anchor,out string reason)
        {
            player=null;vessel=null;anchor=default;reason="A current accepted playing pose is required.";
            if(IsPaused||actor==null||actor.Stage!=PeerJoinStage.Playing||!actor.HasMirrorPose||
                CurrentLogicMs()<actor.MirrorPoseAt||CurrentLogicMs()-actor.MirrorPoseAt>2500||
                actor.MirrorPoseBubble!=actor.Routing.BubbleId||actor.MirrorPoseEpoch!=actor.Routing.BubbleEpoch||
                !Database.Players.TryGetValue(actor.PlayerId,out player)||player==null||
                !player.HasCompletedInitialSpawn||actor.PendingTeleportVesselId!=Guid.Empty||
                actor.Routing.BubbleId==0||!Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var bubble)||
                bubble==null||bubble.LeaderNetId==0||bubble.BubbleEpoch!=actor.Routing.BubbleEpoch||!bubble.MemberNetIds.Contains(actor.NetId)) return false;
            anchor=actor.MirrorPose;
            if(!EconomyEngine.ValidSpawnPosition(anchor)||!EconomyEngine.ValidSpawnPosition(player.SupportPos)||
                (anchor-player.SupportPos).sqrMagnitude>0.001f)return false;
            if(player.SupportKind==SupportAnchorKind.Vessel)
            {
                reason="The current vessel is not in stable deck authority.";
                if(!Database.Vessels.TryGetValue(player.SupportVesselId,out vessel)||vessel==null||
                    vessel.IsStored||vessel.ActiveYardVisitId!=Guid.Empty||vessel.Generation==0||
                    vessel.BoatIndex!=actor.AboardBoatIndex||actor.MirrorPoseVessel!=vessel.VesselId||
                    actor.MirrorPoseGeneration!=vessel.Generation||vessel.AssignedBubbleId!=actor.Routing.BubbleId||
                    vessel.SimState!=VesselSimState.Simulated||Handovers.HasActiveHandover(vessel.BoatIndex)||
                    IsDeckAuthorityPending(vessel.BoatIndex))return false;
                // MirrorPose and player.SupportPos above are hull-local. Every item
                // position used by spawn, quarantine and restore is saveable-body-local.
                reason="The vessel's item coordinate frame is not known.";
                if(!WorldPortCatalog.ConvertHullLocalToBodyLocal(vessel.PrefabIndex,actor.MirrorPose,Quaternion.identity,
                    out anchor,out _)||!EconomyEngine.ValidSpawnPosition(anchor))return false;
            }
            else
            {
                reason=ShoreSpawnReason;
                if(player.SupportKind!=SupportAnchorKind.Shore||player.SupportVesselId!=Guid.Empty||
                    actor.MirrorPoseVessel!=Guid.Empty||actor.AboardBoatIndex!=0||
                    !WorldPortCatalog.FindNearestPort(anchor,out _,out float distance)||distance>300f||
                    Math.Abs(anchor.y)>150f)return false;
            }
            reason="";return true;
        }

        private bool TryAdminSpawnOwnership(PlayerRecord player,AdminSpawnOwner requested,out Guid owner,out Guid crew,out ItemAccessMode mode)
        {
            owner=crew=Guid.Empty;mode=ItemAccessMode.Public;
            if(requested==AdminSpawnOwner.Personal){owner=player.PlayerId;mode=ItemAccessMode.Personal;return true;}
            if(requested==AdminSpawnOwner.Public)return true;
            if(requested!=AdminSpawnOwner.Crew||player.CrewId==Guid.Empty||
                !Database.Crews.TryGetValue(player.CrewId,out var record)||record==null||
                !record.MemberPlayerIds.Contains(player.PlayerId))return false;
            crew=record.CrewId;mode=ItemAccessMode.Crew;return true;
        }

        private void PublishSpawnedItems(uint[] ids,VesselRecord vessel)
        {
            foreach(uint id in ids)
            {
                var item=Database.Items[id];
                var spawn=BuildDirectItemSpawnMsg(item,vessel);
                // The durable item placement is saveable-object BODY-local.
                // CoordFrame.Boat in the live item stream is the native HULL
                // (BoatEmbarkCollider parent). Never transmit the body frame as
                // hull coordinates; the rotary offset can put an item outside
                // the embark volume before native physics has even started.
                if(vessel!=null)
                {
                    if(!WorldPortCatalog.ConvertBodyLocalToHullLocal(vessel.PrefabIndex,item.LocalPos,item.LocalRot,
                        out var wirePos,out var wireRot))
                    {
                        // TryAdminSpawnAnchor already qualified this vessel's
                        // frame. On corruption, preserve the committed receipt
                        // and fail closed rather than projecting a wrong pose.
                        EmitLog("[AdminGift] Native hull frame unavailable for item "+id+".");
                        continue;
                    }
                    spawn.Pos=wirePos;spawn.Rot=wireRot;
                }
                spawn.Given=true;
                spawn.Tick=Database.ServerTick;
                PublishScopedPluginItemSpawn(item,vessel,spawn);
            }
        }

        private bool AdminSpawnSpaceClear(AdminSpawnPlan plan)
            =>plan.Positions.All(pos=>EconomyEngine.ValidSpawnPosition(pos)&&!SpawnSlotTaken(plan.Vessel,pos));

        private bool SpawnSlotTaken(Guid vessel,Vector3 pos)
        {
            // Both the live projection and a pending sale's recoverable preimage
            // occupy placement. A checkpoint may omit an unpaid purchase or restore
            // a sale; an admin must not create over either while trade is unsettled.
            bool Occupies(ItemRecord item)=>item!=null&&item.VesselId==vessel&&
                (item.Placement==ItemPlacementKind.WorldShore||item.Placement==ItemPlacementKind.VesselDeck||item.Placement==ItemPlacementKind.Fixture)&&
                (item.LocalPos-pos).sqrMagnitude<.64f;
            foreach(var item in Database.Items.Values)
                if(Occupies(item)||Occupies(item?.BeforeSale))return true;
            return false;
        }
    }
}
