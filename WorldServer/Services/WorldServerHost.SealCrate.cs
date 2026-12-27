using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using Wire=SailwindCoop.Net.SealCrateWire;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // Internal managed smoke may exercise this path. Production has no config override.
        internal bool SealCrateNativeReady=Wire.NativeProjectionQualified;
        internal static bool HasBetterFishing(ModCapabilityEntry[] capabilities)=>Array.Exists(capabilities??Array.Empty<ModCapabilityEntry>(),
            c=>c!=null&&string.Equals(c.Guid,"com.raddude.betterfishing",StringComparison.OrdinalIgnoreCase));
        internal static bool ExactBetterFishing(ModCapabilityEntry[] capabilities)=>Array.Exists(capabilities??Array.Empty<ModCapabilityEntry>(),
            c=>c!=null&&string.Equals(c.Guid,"com.raddude.betterfishing",StringComparison.OrdinalIgnoreCase)&&c.Version=="1.7.2"&&
                (c.FeatureFlags&(ulong)ModFeatures.BetterFishing)!=0);
    }
    public sealed partial class WorldServerHost
    {
        private bool BlocksLegacySealCrate =>
            (Database.RequiredDurableFeatures&DurableWorldFeatures.SealCrateV1)!=0;
        private bool SupportsSealCrate(WorldClientSession s)=>ModCompat?.SealCrateNativeReady==true&&s?.Stage==PeerJoinStage.Playing&&s.SupportsNativeConsumption&&
            Array.Exists(s.EffectiveModApis??Array.Empty<NegotiatedModApiEntry>(),e=>e!=null&&e.ModId==Wire.ModId&&(e.NegotiatedFlags&Wire.Flag)!=0);
        private void HandleSealCrate(WorldClientSession actor,Wire.Request q)
        {
            if(!SupportsSealCrate(actor)||!Clusterer.CurrentBubbles.TryGetValue(actor.Routing.BubbleId,out var bubble))return;
            var wal=new SealCrateWal(WalTx,Checkpoints.FenceOptionalFeature);
            var prior=wal.RecallCommitted(actor.PlayerId,q);
            if(prior!=null)
            {
                _transport.SendToPeer(actor.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                    new ModPacketReliableMsg{RoutingTarget=ModRoutingTarget.ToSpecificPlayer,PeerNetId=1,ModId=Wire.ModId,MessageId=Wire.ResponseId,Payload=prior.Encode()});
                return;
            }
            bool Authorize(ItemRecord item)
            {
                if(IsPaused||IsDraining||actor.PendingTeleportVesselId!=Guid.Empty||actor.PendingTeleportGuardUntilMs>CurrentLogicMs()||
                    q.Bubble!=bubble.BubbleId||q.BubbleEpoch!=bubble.BubbleEpoch||actor.Routing.BubbleEpoch!=bubble.BubbleEpoch||!bubble.MemberNetIds.Contains(actor.NetId)||
                    !_sessionsById.TryGetValue(actor.SessionId,out var live)||!ReferenceEquals(live,actor)||item.UnpaidPurchase||
                    !IsItemInBubbleScope(item,bubble)||Economy.IsBoundFreightItem(item)||IsManagedCarrierItem((int)item.ItemId)||
                    Handovers.ActiveCount!=0&&IsDeckAuthorityPending(itemId:item.ItemId)||BlocksNativeLampPlacement(item.ItemId)||HasNonWorldSceneMetadata(item.SceneKey))return false;
                if(item.VesselId!=Guid.Empty&&(!Database.Vessels.TryGetValue(item.VesselId,out var vessel)||Handovers.HasActiveHandover(vessel.BoatIndex)))return false;
                // No legacy BetterFishing simulator may mutate the same world after promotion.
                // A not-yet-authenticated join will re-check the promoted feature before admission.
                if(_sessionsById.Values.Any(s=>ServerModCompatCoordinator.HasBetterFishing(s.Capabilities)&&!SupportsSealCrate(s)))return false;
                return true;
            }
            // Do not promote the storage format on an incompatible peer's behalf, including
            // durable no-effect receipts. Existing unpromoted worlds keep their previous behavior.
            if(_sessionsById.Values.Any(s=>ServerModCompatCoordinator.HasBetterFishing(s.Capabilities)&&!SupportsSealCrate(s)))
            {
                _transport.SendToPeer(actor.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                    new ModPacketReliableMsg{RoutingTarget=ModRoutingTarget.ToSpecificPlayer,PeerNetId=1,ModId=Wire.ModId,MessageId=Wire.ResponseId,Payload=new Wire.Reply{Id=q.Id}.Encode()});
                return;
            }
            ulong before=Database.LastOperationId;
            var result=wal.Commit(actor.PlayerId,q,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),Authorize);
            _transport.SendToPeer(actor.SessionId,PeerExt.InteractiveChannel,DeliveryMethod.ReliableOrdered,
                new ModPacketReliableMsg{RoutingTarget=ModRoutingTarget.ToSpecificPlayer,PeerNetId=1,ModId=Wire.ModId,MessageId=Wire.ResponseId,Payload=result.Encode()});
            if(!result.Applied||before==Database.LastOperationId)return;
            // Publish only the database postimage. Send ordinary canonical despawns and spawn;
            // observers do not invoke HammerCrateSealer or create a predicted object.
            foreach(var input in q.Fish.Select(f=>f.Id).Concat(new[]{q.Crate.Id}))
                PublishItemUpdate(new DespawnObjectMsg{Kind=(byte)NetObjKind.Item,InstanceId=(int)input});
            var nails=Database.Items[q.Nails.Id];
            var projection=NativeConsumptionWire.EncodeItem(NativeConsumptionWal.Project(Database.WorldEpoch,Database.LastOperationId,nails));
            foreach(var target in new List<WorldClientSession>(_sessionsById.Values))
                if(target.SupportsNativeConsumption&&(target==actor||Clusterer.CurrentBubbles.TryGetValue(target.Routing.BubbleId,out var scope)&&IsItemInBubbleScope(nails,scope)||target.ScopedJoinItems?.Contains(nails.ItemId)==true))
                    SendItemMessageToPeer(target,projection,null);
            var output=Database.Items[result.Output];Database.Vessels.TryGetValue(output.VesselId,out var v);
            PublishScopedPluginItemSpawn(output,v,BuildDirectItemSpawnMsg(output,v));
        }
    }
}
