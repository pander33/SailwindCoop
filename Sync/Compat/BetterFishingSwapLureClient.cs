using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;
using Wire = SailwindCoop.Net.SwapLureWire;

namespace SailwindCoop.Sync
{
    // Native spawn/mesh/hand integration requires a real Better Fishing Unity acceptance.
    // Product capability is enabled for live acceptance; ordinary v144 message layouts remain unchanged.
    internal static class BetterFishingSwapLureClient
    {
        private static ICoopModHandle _handle;
        internal static bool RegistrationReady { get; private set; }
        internal static bool NativeSaveReturnQualified { get; private set; }
        private static FieldInfo _visuals;
        private static MethodInfo _attach;
        private static Type _items;
        private sealed class Pending { internal Wire.Request Request; internal float LastSent; internal uint Returned;
            internal ulong Session;internal long JoinTicket;internal uint Bubble, BubbleEpoch, Actor;internal Guid Player; }
        private readonly struct AppliedVisual
        {
            internal readonly ShipItemFishingRod Rod;
            internal readonly uint SlotRevision, RodRevision;
            internal AppliedVisual(ShipItemFishingRod rod, Wire.Projection p)
            { Rod = rod; SlotRevision = p.SlotRevision; RodRevision = p.RodRevision; }
        }
        private static readonly Dictionary<uint,Pending> PendingByRod=new Dictionary<uint,Pending>();
        private static readonly Dictionary<uint,Wire.Projection> Slots=new Dictionary<uint,Wire.Projection>();
        private static readonly Dictionary<uint,AppliedVisual> Applied=new Dictionary<uint,AppliedVisual>();
        private static readonly SwapLureSlotQueryTracker SlotQueries=new SwapLureSlotQueryTracker();
        private static readonly HashSet<uint> ExpectedGrants=new HashSet<uint>();
        private static readonly Dictionary<uint,SpawnObjectMsg> GrantSnapshots=new Dictionary<uint,SpawnObjectMsg>();
        private static double _nextQuery;
        private static ulong _seenSession;private static long _seenTicket;private static uint _seenBubble,_seenEpoch;
        private static readonly Dictionary<uint,float> AckSentAt=new Dictionary<uint,float>();
        private static float _nextAck;
        private static double MonotonicNowSeconds() => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;
        private static bool SendSlotQuery(DedicatedClientSession client, SwapLureQueryCut cut)
        {
            try
            {
                return client.TrySendSwapLureSlotQuery(in cut);
            }
            catch (Exception e)
            {
                PatchGuard.Fail(ex => Plugin.Logger.LogWarning("[SwapLureV1] " + ex), e);
                return false;
            }
        }
        private static bool TryCut(out DedicatedClientSession client,out uint bubble,out uint epoch)
        {
            var coop=CoopBehaviour.Instance;client=coop?.Dedicated;bubble=coop?.Authority?.ActiveBubbleId??0;epoch=coop?.Authority?.ActiveBubbleEpoch??0;
            return Active&&client!=null&&client.AssignedNetId!=0&&client.SessionId!=0&&coop.Authority?.HasBubbleAssignment==true&&bubble!=0&&epoch!=0;
        }
        private static bool ServerContext(ModPacketContext ctx) => ctx.SenderNetId==1&&ctx.Reliable&&TryCut(out _,out var bubble,out var epoch)&&ctx.BubbleId==bubble&&ctx.BubbleEpoch==epoch;
        private static bool TryServerPayload(ModPacketContext ctx,ModPayloadReader reader,out byte[] body)
        {
            body=null;if(!ServerContext(ctx))return false;
            var bytes=reader.ReadRemainingBytes();
            // ModPacketContext's BubbleId is receiver-local, so equal epochs in different bubbles
            // are NOT a scope proof. Require the exact server-authored witness in the payload.
            return bytes.Length>=8&&Wire.TryUnwrapIngress(bytes,ctx.BubbleId,ctx.BubbleEpoch,bytes.Length-8,out body);
        }
        private static void SendOnCut(DedicatedClientSession client,ushort op,uint bubble,uint epoch,byte[] payload) =>
            client.Send(new ModPacketReliableMsg{RoutingTarget=ModRoutingTarget.ToWorldServer,ModId=Wire.ModId,MessageId=op,PeerNetId=client.AssignedNetId,
                BubbleEpoch=epoch,Payload=Wire.WrapIngress(bubble,epoch,payload)},LiteNetLib.DeliveryMethod.ReliableOrdered);
        private static ulong Epoch => CoopBehaviour.Instance?.Dedicated?.WorldEpoch??0;
        private static bool Active => _handle!=null&&ModApiRuntime.IsSwapLureNegotiated()&&CoopBehaviour.Instance?.Dedicated?.HasPublishedWorldSession==true;
        internal static void Init(Assembly vendor, Version version)
        {
            if(!Wire.NativeProjectionQualified||_handle!=null||vendor==null||!BetterFishingShopMeshContract.IsReleasedBuild(version,vendor.ManifestModule.ModuleVersionId,vendor.Location))return;
            string folder=System.IO.Path.GetDirectoryName(vendor.Location);
            string bundle=System.IO.Path.Combine(folder,"Assets","tools_bundle");
            if(!System.IO.File.Exists(bundle))bundle=System.IO.Path.Combine(folder,"tools_bundle");
            if(!BetterFishingLureContract.IsQualifiedToolsBundle(bundle))return;
            _visuals=AccessTools.Field(typeof(ShipItemFishingRod),"hookVisuals");
            _attach=AccessTools.DeclaredMethod(vendor.GetType("BetterFishing.LurePatches"),"AttachLure",new[]{typeof(string),typeof(GameObject).MakeByRefType()});
            _items=vendor.GetType("BetterFishing.Items");
            if(_visuals?.FieldType!=typeof(GameObject)||_attach?.ReturnType!=typeof(void)||!_attach.IsStatic||_items==null)return;
            _handle=CoopModApi.RegisterMod(new ModRegistrationSpec{ModGuid=Wire.ModGuid,DisplayName="Better Fishing lure transaction",ModVersion="1.7.2",SchemaVersion=Wire.Schema,Requirement=ModRequirementPolicy.ClientOptional,Flags=Wire.Flag,PrefabFingerprint=0x21D1A590u});
            _handle.Net.RegisterReliableHandler(Wire.ResponseId,(ctx,r)=>{if(TryServerPayload(ctx,r,out var body)&&Wire.TryRead(body,out Wire.Reply a))Receive(a);});
            _handle.Net.RegisterReliableHandler(Wire.ProjectionId,(ctx,r)=>{if(TryServerPayload(ctx,r,out var body)&&Wire.TryRead(body,out Wire.Projection p))Receive(p);});
            _handle.ItemRegistered+=(id,prefab,obj)=>{if(prefab==Wire.RodPrefab){SlotQueries.OnItemRegistered(id);Applied.Remove(id);Slots.Remove(id);AckSentAt.Remove(id);}};
            _handle.ItemDespawned+=id=>{SlotQueries.OnItemDespawned(id);Slots.Remove(id);Applied.Remove(id);AckSentAt.Remove(id);ExpectedGrants.Remove(id);GrantSnapshots.Remove(id);var gone=PendingByRod.Values.FirstOrDefault(x=>x.Returned==id);if(gone!=null)PendingByRod.Remove(gone.Request.Rod);};
            _handle.SessionEnded+=_=>Clear();
            _handle.SessionStarted+=_=>{Clear();ScanRods();};
            _handle.NetworkTick+=Tick;
            RegistrationReady=true;
            // Do not tighten the ordinary structural adapter. Only importing absent legacy
            // scalar data needs the exact native return coroutine AND serialized prefabs.
            NativeSaveReturnQualified = vendor.ManifestModule.ModuleVersionId.ToString("D") == "1158c116-ff6f-4aeb-9ac4-af57afcecc8f" &&
                BetterFishingLureContract.ExactNativeReturn(vendor.Location, bundle);
        }
        // Host this game calls this after reading its exact native post-save bytes and
        // before unloading Solo. Do not repair unknown rods in an archived or live world.
        internal static uint[] CaptureNativeStockHooks(SaveContainer source)
        {
            try { return CaptureNativeStockHooksCore(source); }
            catch (Exception e) { PatchGuard.Fail(ex => Plugin.Logger.LogWarning("[SwapLureV1] " + ex), e); return Array.Empty<uint>(); }
        }
        private static uint[] CaptureNativeStockHooksCore(SaveContainer source)
        {
            if (!BetterFishingCompat.Ready || !NativeSaveReturnQualified || source?.savedPrefabs == null ||
                SaveLoadManager.instance == null || PrefabsDirectory.instance == null) return Array.Empty<uint>();
            var templates = PrefabsDirectory.instance.directory;
            var hook = templates != null && templates.Length > 99 && templates[99] != null
                ? templates[99].GetComponent<ShipItemFishingHook>() : null;
            var hookSaveable = hook != null ? hook.GetComponent<SaveablePrefab>() : null;
            // The released SwappingLures code returns this pristine prefab, not the held rod's wear.
            if (hookSaveable == null || hookSaveable.prefabIndex != 99 || hook.health != 0f || hook.amount != 12f)
                return Array.Empty<uint>();
            var live = SaveLoadManager.instance.GetCurrentPrefabs();
            if (live == null) return Array.Empty<uint>();
            var liveById = live.Where(p => p != null && p.instanceId > 0).ToLookup(p => p.instanceId);
            // The import otherwise tolerates duplicate/invalid IDs by allocating substitutes.
            // No stock proof may accidentally transfer to such a different canonical row.
            var rowsById = source.savedPrefabs.Where(p => p != null).ToLookup(p => p.instanceId);
            if (rowsById.Any(g => g.Key <= 0 || g.Count() != 1)) return Array.Empty<uint>();
            var proved = new List<uint>();
            foreach (var rows in rowsById)
            {
                if (rows.Count() != 1 || liveById[rows.Key].Count() != 1) continue;
                var row = rows.Single(); var identity = liveById[rows.Key].Single();
                if (row.prefabIndex != Wire.RodPrefab || identity.prefabIndex != Wire.RodPrefab ||
                    !Wire.ValidId((uint)row.instanceId)) continue;
                var rod = identity.GetComponent<ShipItemFishingRod>();
                if (rod == null) continue;
                var visual = (GameObject)_visuals.GetValue(rod);
                if (visual != null && BetterFishingLureContract.MatchesStockHook(row.extraValue0, row.itemHealth,
                    rod.health, row.itemAmount, rod.amount, visual.name, row.isSold, rod.sold)) proved.Add((uint)row.instanceId);
            }
            return proved.ToArray();
        }
        private static void ScanRods(){foreach(var rod in UnityEngine.Object.FindObjectsOfType<ShipItemFishingRod>())if(_handle.Entities.TryGetItemId(rod,out uint id))SlotQueries.Enqueue(id);}
        private static void Clear(){PendingByRod.Clear();Slots.Clear();Applied.Clear();SlotQueries.Clear();ExpectedGrants.Clear();GrantSnapshots.Clear();AckSentAt.Clear();_seenSession=0;_seenTicket=0;_seenBubble=_seenEpoch=0;_nextQuery=0;_nextAck=0;}
        internal static bool TryRequest(ShipItemFishingRod rod,PickupableItem input)
        {
            if(!TryCut(out var client,out var bubble,out var epoch)||rod==null||input==null||!_handle.Entities.TryGetItemId(rod,out uint rodId)||!_handle.Entities.TryGetItemId(input,out uint sourceId)||
                !Wire.ValidId(rodId)||!Wire.ValidId(sourceId)||ItemSync.Instance==null)return false;
            if(PendingByRod.ContainsKey(rodId))return true; // Repeated clicks cannot issue a second replacement.
            if(PendingByRod.Count>=1||PendingByRod.Values.Any(x=>x.Request.Incoming==sourceId))return false;
            var queryCut = new SwapLureQueryCut(client.SessionId, client.JoinTicket, client.WorldEpoch, bubble, epoch, rodId);
            var waitOutcome = SlotQueries.EvaluateClick(in queryCut, rod.health > 0f, Slots.ContainsKey(rodId),
                MonotonicNowSeconds(), id => id == queryCut.Rod && SendSlotQuery(client, queryCut));
            if (waitOutcome == SwapLureSlotWaitOutcome.Waiting) return true;
            if (waitOutcome == SwapLureSlotWaitOutcome.SendFailed) return false;
            if(!ItemSync.Instance.TryPrepareSwapLureInputs(rod,input,out uint preparedRodId,out uint rodRev,out uint preparedSourceId,out uint sourceRev)||
                preparedRodId!=rodId||preparedSourceId!=sourceId)return false;
            Slots.TryGetValue(rodId,out var p);
            var q=new Wire.Request(Guid.NewGuid(),Epoch,rodId,rodRev,sourceId,sourceRev,p.SlotRevision);
            if(!q.Valid)return false;
            var pending=new Pending{Request=q,Session=client.SessionId,JoinTicket=client.JoinTicket,Bubble=bubble,BubbleEpoch=epoch,Actor=client.AssignedNetId,Player=client.PlayerId};PendingByRod.Add(rodId,pending);Send(pending);return true;
        }
                private static void Send(Pending p)
        {
            p.LastSent=Time.realtimeSinceStartup;
                        try
            {
                if(!TryCut(out var client,out var bubble,out var epoch))return;
                if(client.WorldEpoch!=p.Request.Epoch||client.PlayerId!=p.Player){PendingByRod.Remove(p.Request.Rod);ExpectedGrants.Remove(p.Returned);GrantSnapshots.Remove(p.Returned);return;}
                bool sameCut=client.SessionId==p.Session&&client.JoinTicket==p.JoinTicket&&client.AssignedNetId==p.Actor&&bubble==p.Bubble&&epoch==p.BubbleEpoch;
                SendOnCut(client,sameCut?Wire.RequestId:Wire.StatusId,bubble,epoch,p.Request.Encode());
            }
            catch(Exception e) { PatchGuard.Fail(ex=>Plugin.Logger.LogWarning("[SwapLureV1] "+ex),e); }
            // A send may already have reached the server before throwing. Keep the exact GUID
            // until a terminal reply or session end; do not make a new operation after a timer.
        }
        private static void Tick(float _)
        {
            if(!TryCut(out var currentClient,out var currentBubble,out var currentEpoch))return;
            if(_seenSession!=currentClient.SessionId||_seenTicket!=currentClient.JoinTicket||_seenBubble!=currentBubble||_seenEpoch!=currentEpoch)
            {
                _seenSession=currentClient.SessionId;_seenTicket=currentClient.JoinTicket;_seenBubble=currentBubble;_seenEpoch=currentEpoch;
                Slots.Clear();Applied.Clear();AckSentAt.Clear();SlotQueries.Clear();ScanRods();
            }
            foreach(var p in PendingByRod.Values.ToArray())
            {
                if(Time.realtimeSinceStartup-p.LastSent>=1f)Send(p);
            }
            // Flush in bounded batches; registration of every remote rod can arrive during join.
            double nowMonotonic = MonotonicNowSeconds();
            if(SlotQueries.QueuedCount>0 && nowMonotonic>=_nextQuery && TryCut(out var client,out var bubble,out var epoch))
            {
                _nextQuery=nowMonotonic+0.1;
                ulong session = client.SessionId, worldEpoch = client.WorldEpoch;
                long ticket = client.JoinTicket;
                SlotQueries.TryPumpNext(session,ticket,worldEpoch,bubble,epoch,nowMonotonic,
                    id=>SendSlotQuery(client,new SwapLureQueryCut(session,ticket,worldEpoch,bubble,epoch,id)));
            }
            foreach(var p in Slots.Values.ToArray())TryApply(p);
            PumpProjectionAck();
            foreach(var pair in GrantSnapshots.ToArray()) if(ItemSync.Instance?.TryApplySwapLureGrant(pair.Value)==true){GrantSnapshots.Remove(pair.Key);ExpectedGrants.Remove(pair.Key);var done=PendingByRod.Values.FirstOrDefault(x=>x.Returned==pair.Key);if(done!=null)PendingByRod.Remove(done.Request.Rod);}
        }
        private static void Receive(Wire.Reply a)
        {
            if(!Active)return;
            var match=PendingByRod.Values.FirstOrDefault(x=>x.Request.Id==a.Id);
            if(match==null||match.Request.Epoch!=Epoch)return;
            if(!a.Applied||!a.GrantAvailable)
            {
                PendingByRod.Remove(match.Request.Rod);ExpectedGrants.Remove(a.Returned);GrantSnapshots.Remove(a.Returned);
                if(a.Applied)SlotQueries.Enqueue(match.Request.Rod);
            }
            if(!a.Applied){CoopBehaviour.Instance?.ShowToast("The server could not replace this lure. Your items were not changed.");return;}
            // The server's absolute projection never replays the native consumption coroutine.
            if(a.GrantAvailable&&ExpectedGrants.Count<32){match.Returned=a.Returned;ExpectedGrants.Add(a.Returned);}
            // A historical operation outcome is not a current slot projection. The server
            // separately sends the current scoped slot; a query repairs a lost projection.
            SlotQueries.Enqueue(match.Request.Rod);
        }
        private static void Receive(Wire.Projection p)
        {
            if(!Active||!p.Valid||p.Epoch!=Epoch)return;
            SlotQueries.OnProjectionReceived(p.Rod);
            Slots.TryGetValue(p.Rod,out var old); if(!Wire.IsNewProjection(Epoch,old,p))return;
            if(Slots.Count>=4096&&!Slots.ContainsKey(p.Rod))return;
            Slots[p.Rod]=p;if(!old.Valid||old.SlotRevision!=p.SlotRevision)AckSentAt.Remove(p.Rod);TryApply(p);
        }
        internal static bool IsReservedPrivateGrant(SpawnObjectMsg msg,uint local) => msg!=null&&
            Wire.ValidId((uint)msg.InstanceId)&&SwapLureGrantFence.IsPrivateHandGrant(ModApiRuntime.IsSwapLureNegotiated(),
                msg.IsSnapshot,msg.IsBaselineItem,local,msg.HolderNetId,msg.AuthorRequester,msg.AuthorRequestId,Wire.IsLure(msg.PrefabIndex),msg.Sold);
        internal static bool StageReturnedGrant(SpawnObjectMsg msg)
        {
            if(!IsReservedPrivateGrant(msg,SessionGateway.LocalNetId()))return false;
            // This reserved grant shape must never fall back to loose restore, even if its
            // ACK has not yet been consumed, is delayed, or is an already completed retry.
            if(!ExpectedGrants.Contains((uint)msg.InstanceId))return true;
            if(GrantSnapshots.TryGetValue((uint)msg.InstanceId,out var previous)&&previous.Revision>msg.Revision)return true;
            GrantSnapshots[(uint)msg.InstanceId]=msg;
            return true; // do not flatten a canonical hand grant to a loose item while local hand teardown is in flight
        }
        private static void PumpProjectionAck()
        {
            if(CoopBehaviour.Instance?.Authority?.IsBubbleLeader!=true||!TryCut(out var client,out var bubble,out var epoch))return;
            float now=Time.realtimeSinceStartup;if(now<_nextAck||ItemSync.Instance==null)return;
            // Prefer unsent rods, then the least recent retry. The stable dictionary order must
            // never starve the 31st rod just because the first 30 become retry-eligible again.
            uint id=BetterFishingLureContract.NextProjectionAck(Slots.Where(x=>Applied.TryGetValue(x.Key,out var visual)&&
                visual.Rod!=null&&visual.SlotRevision==x.Value.SlotRevision&&visual.RodRevision>=x.Value.RodRevision&&ItemSync.Instance.GetTrackedRevision((int)x.Key)>=x.Value.RodRevision).Select(x=>x.Key),AckSentAt,now,3f);
            if(id==0)return;
            var p=Slots[id];
            if (!ItemSync.Instance.TryGetLureRodRevisions(id, Applied[id].Rod, out uint observed, out _) ||
                observed < p.RodRevision) { Applied.Remove(id); return; }
            SendOnCut(client,Wire.ProjectionAckId,bubble,epoch,Wire.EncodeProjectionAck(p.Rod,p.SlotRevision,observed));
            // A send is not a confirmation: retry fairly, while the server ignores already accepted floors.
            AckSentAt[id]=now;_nextAck=now+0.1f;
        }
        private static void TryApply(Wire.Projection p)
        {
            if(!_handle.Entities.TryGetItem(p.Rod,out var obj)||obj==null||obj.GetComponent<ShipItemFishingRod>() is not ShipItemFishingRod rod||ItemSync.Instance==null)return;
            Applied.TryGetValue(p.Rod, out var old);
            if (!ReferenceEquals(old.Rod, rod)) old = default;
            if (old.SlotRevision == p.SlotRevision && old.RodRevision >= p.RodRevision) return;
            if (!ItemSync.Instance.TryGetLureRodRevisions(p.Rod, rod, out uint tracked, out uint wear) ||
                !BetterFishingLureContract.PlanRodProjection(p.SlotRevision, p.RodRevision,
                    old.SlotRevision, old.RodRevision, tracked, wear, out bool attach, out bool setHealth)) return;
            try
            {
                var visual=(GameObject)_visuals.GetValue(rod);if(visual==null)return;
                using(InteractionContext.Begin(InteractionSource.RemoteApply))
                {
                    if (attach)
                    {
                        string key=p.LurePrefab==803?"SpoonLure":p.LurePrefab==804?"SwimbaitLure":p.LurePrefab==805?"TopwaterLure":null;
                        string nativeName="99 fishing hook(Clone)";
                        if(key!=null){var prefab=AccessTools.Property(_items,key)?.GetValue(null,null) as GameObject;if(prefab==null)return;nativeName=prefab.name+"(Clone)";}
                        object[] args={nativeName,visual};
                        _attach.Invoke(null,args);
                        visual = (GameObject)args[1];
                        if (visual == null) return;
                        _visuals.SetValue(rod,visual);
                    }
                    if (setHealth)
                    {
                        rod.health = p.RodHealth;
                        ItemSync.Instance.ObserveLureProjectionWear(p.Rod, rod, p.RodRevision, p.RodHealth);
                    }
                    visual.SetActive(rod.health > 0f);
                }
                Applied[p.Rod]=new AppliedVisual(rod,p);
            }
            catch(Exception e){PatchGuard.Fail(ex=>Plugin.Logger.LogWarning("[SwapLureV1] "+ex),e);}
        }
    }
}
