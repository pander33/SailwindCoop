using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        public void OnPacketReceived(uint sessionId, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        {
            if (RequiresStorageRecovery || _finalDrainPhase != FinalDrainPhase.NotStarted) return;
#if HEADLESS_SERVER
            if (_adminLabProofLost) return;
#endif
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;

            if(BlocksAdminPlayerMoveIngress(session,channel,method,type,payload))return;
            if(session.AdminDeckTravelFence)
            {
                // Non-producer remote admin only. No ordinary personal operation
                // can enter under a temporary destination subscription.
                bool control=false;
                if(type==MsgType.WorldAdminEnvelope&&payload.Array!=null&&payload.Count>=2)
                {
                    int id=payload.Array[payload.Offset]|(payload.Array[payload.Offset+1]<<8);
                    control=id==AdminDeckTeleportWire.AckSubtype||id==AdminWorkbenchWire.RequestSubtype;
                }
                if(!control&&type==MsgType.BubbleControlEnvelope&&NativeLampSocketWire.IsEnvelope(payload)&&
                    channel==PeerExt.InteractiveChannel&&method==DeliveryMethod.ReliableOrdered&&payload.Count>=8&&payload.Count<=256)
                {
                    var r=new NetDataReader(payload.Array,payload.Offset,payload.Offset+payload.Count);
                    control=Protocol.ReadBody(type,r) is BubbleControlEnvelopeMsg baseline&&r.EndOfData&&
                        NativeLampSocketWire.TryBaselineApplied(baseline,session.ScopedJoin,out _,out _,out _);
                }
                if(!control&&type!=MsgType.TimeSync&&type!=MsgType.Disconnect)return;
            }
            if(session.AdminBodyFlight!=null)
            {
                bool control=false;
                if((type==MsgType.WorldAdminEnvelope||type==MsgType.BubbleControlEnvelope)&&payload.Array!=null&&payload.Count>=2)
                {
                    int id=payload.Array[payload.Offset]|(payload.Array[payload.Offset+1]<<8);
                    control=type==MsgType.WorldAdminEnvelope ? (id==AdminWorkbenchWire.RequestSubtype||id==AdminBodyFlightWire.ReleaseRequest) : id==NativeRescueWire.RequestSubtype;
                }
                if(!control&&type!=MsgType.PlayerState&&type!=MsgType.TimeSync&&type!=MsgType.Disconnect)return;
            }
            AtomicLeaderMissionProofWire.Stamp ownFreightProof = default;
            if (type == MsgType.WorldAdminEnvelope && AtomicLeaderMissionProofWire.Claims(payload))
            {
                if (method != DeliveryMethod.ReliableOrdered || channel != PeerExt.InteractiveChannel ||
                    !session.Routing.IsBubbleLeader || !TryGetAtomicMissionBinding(session, out var bound) ||
                    !AtomicLeaderMissionProofWire.TryUnwrap(payload, out ownFreightProof, out type, out payload) ||
                    ownFreightProof.Route != bound.Route) return;
                // Continue through the regular direction/admission, custody
                // validation and public projection of the native inner message.
            }

            // Accept only the negotiated instrument family or current anchor state in the client-to-server
            // form of this envelope. The actual connection, never a claimed
            // sender or stale bubble lease, supplies its authority.
            if (type == MsgType.RelayStampedEnvelope && ScopedItemStreams.ClaimsStream(payload))
            {
                if (session.Stage != PeerJoinStage.Playing ||
                    (method != DeliveryMethod.ReliableOrdered && method != DeliveryMethod.Unreliable) ||
                    (channel != PeerExt.InteractiveChannel && !(channel == PeerExt.BulkStateChannel && method == DeliveryMethod.ReliableOrdered)) ||
                    !ScopedItemStreams.TryUnwrap(payload, out uint itemScopeBubble, out uint itemScopeEpoch, out uint itemScopeSender,
                        out MsgType itemStreamKind, out var itemStreamBody) ||
                    (itemStreamKind != MsgType.AnchorState && !session.Routing.SupportsScopedItemStreams) ||
                    itemScopeBubble != session.Routing.BubbleId || itemScopeEpoch != session.Routing.BubbleEpoch ||
                    itemScopeSender != session.NetId || !Clusterer.CurrentBubbles.TryGetValue(itemScopeBubble, out var itemStreamBubble) ||
                    itemStreamBubble.BubbleEpoch != itemScopeEpoch || !itemStreamBubble.MemberNetIds.Contains(itemScopeSender) ||
                    ScopedItemStreams.IsOriginState(itemStreamKind) != (itemStreamBubble.LeaderNetId == itemScopeSender) ||
                    (itemStreamKind == MsgType.AnchorState && !IsCurrentAnchorOrigin(session, itemStreamBubble, itemStreamBody)))
                    return;
                type = itemStreamKind;
                payload = itemStreamBody;
            }
            else if (type == MsgType.AnchorState || (session.Routing.SupportsScopedItemStreams && ScopedItemStreams.IsStream(type)))
                return; // Do not fall back to unstamped traffic after negotiation.

            if (DeckChartsEnabled && (type == MsgType.ChartRequest || type == MsgType.ChartState)) return;
            if (type == MsgType.Hello)
            {
                RejectedByDirectionGateCount++;
                DisconnectJoinPeer(sessionId, RejectReason.ProtocolMismatch, "Dedicated server requires HelloExt.");
                OnPeerDisconnected(sessionId, "legacy-hello");
                return;
            }

            if (session.Stage == PeerJoinStage.CheckingMods)
            {
                if (type != MsgType.ModSyncResult &&
#if !THUNDERSTORE
                    type != MsgType.ModFileRequest &&
#endif
                    type != MsgType.TimeSync &&
                    type != MsgType.Disconnect)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
            }

            if (type == MsgType.BubbleControlEnvelope)
            {
                if (NativeLampSocketWire.IsEnvelope(payload))
                {
                    HandleNativeLampSocketPacket(session, channel, method, payload);
                    return;
                }
                if (TryHandleNativeConsumptionEnvelope(session, channel, method, payload)) return;
                if (TryHandleHandTransferEnvelope(session, channel, method, payload)) return;
                if (TryHandleNativeRescueEnvelope(session, channel, method, payload)) return;
                if (TryHandleStagedPaidVesselPacket(session, channel, method, payload)) return;
                if (TryHandleShipyardPreviewEnvelope(session, channel, method, payload)) return;
                if (TryHandleScopedAuthorityPacket(session, channel, method, payload)) return;
            }
            if (session.NativeRescue != null &&
                (type == MsgType.PlayerState || type == MsgType.PlayerCharacterState ||
                 type == MsgType.WalletDelta && (session.NativeRescue.HoldingWallet ||
                    channel != PeerExt.MarketChannel || method != DeliveryMethod.ReliableOrdered)))
                return;

            if (RequiresScopedAuthorityV1 && !session.ScopedGrantSent &&
                !ScopedAuthorityWire.AllowedBeforeLive(type))
                return;

            if (RequiresScopedAuthorityV1 && ScopedPoseStamp.IsPose(type) &&
                !TryVerifyScopedPose(session, type, ref payload))
                return;

            bool handshaked = session.Stage != PeerJoinStage.Connected;
            ItemRequestMsg directItem = null;
            if (type == MsgType.ItemRequest)
            {
                if (session.Stage != PeerJoinStage.Playing || payload.Array == null) return;
                var r = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                directItem = Protocol.ReadBody(type, r) as ItemRequestMsg;
                if (directItem == null) return;
                if (directItem.Action == ItemAction.ScrollPresentation)
                {
                    HandleGroundScrollIntent(session, channel, method, directItem);
                    return; // consumed even when rejected: never enter the legacy peer-physics relay
                }
            }
            if (type == MsgType.SpawnObject && TryReceiveFormerLeaderSpawn(session, payload)) return;
            if ((_formerLeaderSpawns.Count != 0 || _pendingFreightSpawns.Count != 0) &&
                (type == MsgType.ItemRequest || type == MsgType.DespawnObject) &&
                ForgetRemovedFormerLeaderSpawn(session, type, payload)) return;
            if (TryReceiveFormerLeaderMutation(session, channel, method, type, payload)) return;
            bool operatorDebugSpawn = handshaked && type == MsgType.SpawnObject &&
                session.Stage == PeerJoinStage.Playing && !session.Routing.IsBubbleLeader &&
                IsOperatorDebugSession(session);
            // A negotiated NPC producer uses the existing envelope in the
            // reverse direction only for this branch. Other incoming stamp
            // types remain forbidden, not a general client routing API.
            bool npcProducerEnvelope = type == MsgType.RelayStampedEnvelope && session.SupportsStampedNpcBoats &&
                session.Stage == PeerJoinStage.Playing && session.Routing.IsBubbleLeader;
            if (!npcProducerEnvelope && !MessageDirection.AcceptOnWorldServer(type, handshaked,
                    session.Routing.IsBubbleLeader || operatorDebugSpawn))
            {
                RejectedByDirectionGateCount++;
                return;
            }

            if (session.BeltWithdrawal != null && (!session.BeltWithdrawal.IsCurrent(session, ClockMs) ||
                type == MsgType.ItemOperationRequest || type == MsgType.CarrierCommit ||
                type == MsgType.CargoTradeCommit || type == MsgType.TradePurchase ||
                type == MsgType.TradeSale || type == MsgType.MissionDeliver))
                session.BeltWithdrawal = null;

            if (npcProducerEnvelope || type == MsgType.NpcBoatState)
            {
                RouteNpcBoats(session, method, type, payload, CurrentLogicMs());
                return;
            }

            if (HasCanonicalCargoCredit && session.Stage == PeerJoinStage.Playing &&
                (type == MsgType.MissionAccept || type == MsgType.MissionDeliver))
            {
                SendNativeCreditMissionUnavailable(session);
                return; // Refuse before the bubble leader can spawn/consume native cargo.
            }

            if ((CargoTradeActive || _warehouseProfile != null) && (type == MsgType.TradePurchase || type == MsgType.TradeSale))
                return; // Old packets carry post-mutation effects, never an authoritative intent.

            if (type == MsgType.CrestPrewarmVisual)
            {
                ObserveCrestVisual(session, payload);
                return;
            }

            // Voice fast-path without decoding full envelope on control path
            if (type == MsgType.VoiceData)
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble voiceBubble))
                {
                    Router.RelayVoice(session.Routing, voiceBubble, _routingByNetId, payload);
                }
                return;
            }

            if (handshaked)
            {
                ModFeatures reqFeature = RequiredModFeatureForPacket(type);
                if (reqFeature != ModFeatures.None && (session.ModFeatures & reqFeature) == 0)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
            }

            if (Dispatcher != null && Dispatcher.HasRawHandlers)
            {
                var rawCtx = new PacketDispatchContext(
                    session,
                    channel,
                    method,
                    type,
                    message: null,
                    payload,
                    CurrentLogicMs(),
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                if (Dispatcher.TryDispatchRaw(in rawCtx))
                    return;
            }

            if (type == MsgType.RadioAudio)
            {
                if (handshaked &&
                    session.Stage == PeerJoinStage.Playing &&
                    session.Routing.IsBubbleLeader &&
                    payload.Array != null &&
                    payload.Count >= 9 &&
                    payload.Count <= RadioAudioMsg.MaxPayloadBytes + 9 &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble radioBubble))
                {
                    var radio = new WorldFanout(_transport, MsgType.RadioAudio, payload);
                    for (int i = 0; i < radioBubble.MemberNetIds.Count; i++)
                    {
                        uint targetNetId = radioBubble.MemberNetIds[i];
                        if (targetNetId == session.NetId) continue;
                        if (!_sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession member) ||
                            member.Stage != PeerJoinStage.Playing ||
                            member.Routing.BubbleId != radioBubble.BubbleId ||
                            (member.ModFeatures & ModFeatures.SailwindRadio) == 0)
                            continue;
                        radio.Send(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable);
                    }
                }
                return;
            }

            // Dual-role bubble messages: BubbleLeader broadcasts state, non-leader forwards stamped request to BubbleLeader
            if (handshaked && (type == MsgType.ControlEvent || type == MsgType.PumpStroke || type == MsgType.ItemRequest))
            {
                if (type == MsgType.PumpStroke)
                {
                    var pumpReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                    if (!(Protocol.ReadBody(type, pumpReader) is PumpStrokeMsg pumpMsg))
                        return;
                    if (pumpMsg.IsPortable && (session.ModFeatures & ModFeatures.KemyFurnitureInteractions) == 0)
                        return;
                }
                // Direct ItemRequest is checked below so a frozen exact belt sequence
                // can be retained before the mandatory deck fence drops the packet.
                if (RequiresScopedAuthorityV1 && type != MsgType.ItemRequest &&
                    !ScopedMayRouteDecodedBoatMessage(session, type, payload))
                    return;
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble dualBubble))
                {
                    ItemRequestMsg waterCustodyRequest = null;
                    // Ownership applies to market/contract settlement below, not physical use.
                    // Keep scope and live custody checks separate from the item's economic owner.
                    if (type == MsgType.ItemRequest && (!session.Routing.IsBubbleLeader || directItem.IsPhysicalConsumption ||
                        _cargoTradeCatalog?.Credit != null || Handovers.ActiveCount != 0 || RequiresScopedAuthorityV1))
                    {
                        var action = directItem; // already decoded with strict payload boundary
                        if (!Database.Players.ContainsKey(session.PlayerId)) return;
                        SupersedeLeaderlessShoreRelease(session, action);
                        bool frozen = DeckRequestFrozen(action);
                        if (frozen || session.BeltWithdrawal != null)
                            ObserveFrozenBeltRequest(session, dualBubble, action, payload, channel, method,
                                frozen);
                        // The member already used the item locally. Without a simulator
                        // to forward to, ask the member to retry after election.
                        if (frozen || (dualBubble.LeaderNetId == 0 && action.IsPhysicalConsumption))
                        {
                            // Preserve exclusive belt-withdrawal buffering; for ordinary requests hit by a
                            // handover fence, emit a correlated NACK instead of silently stranding client gates.
                            if ((session.BeltWithdrawal == null || action.IsPhysicalConsumption) && action.IsInteraction && action.RequestId != 0u &&
                                action.Action != ItemAction.Pose && action.Action != ItemAction.AltHeld &&
                                session.SupportsDeckHandoverFence)
                            {
                                ushort fencedBoat = action.Frame == CoordFrame.Boat ? action.BoatIndex : (ushort)0;
                                var nack = DeckFenceWire.EncodeItemRequestRejected(new ItemRequestRejectedFrame(
                                    action.RequestId,
                                    action.InstanceId,
                                    action.Action,
                                    fencedBoat,
                                    dualBubble.BubbleId,
                                    dualBubble.BubbleEpoch,
                                    ItemRejectReason.HandoverFence));
                                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, nack);
                            }
                            return;
                        }
                        if (IsLegacyNativeLampRequest(action) || IsManagedCarrierItem(action.InstanceId) ||
                            (action.Action == ItemAction.Cargo && BlocksLegacyManagedCarrier(null, action.CargoPort))) return;
                        if (action.InstanceId > 0 && Database.Items.TryGetValue((uint)action.InstanceId, out var item))
                        {
                            if (!IsItemInBubbleScope(item, dualBubble) || item.PrefabIndex != action.PrefabIndex ||
                                (item.HolderPlayerId != Guid.Empty && item.HolderPlayerId != session.PlayerId &&
                                 (item.Placement == ItemPlacementKind.PlayerHand || item.Placement == ItemPlacementKind.PlayerBelt)))
                                return;
                            if (_cargoTradeCatalog?.Credit != null && Economy.IsCargoCreditCollateral((uint)action.InstanceId) &&
                                (action.Action == ItemAction.Consume || action.Action == ItemAction.Unseal)) return;
                            // A holder-generated use is distinct from the legacy one-way removal
                            // used by fallback sales and belt claims. The simulator checks its actual type.
                            if (action.Action == ItemAction.Consume && !MayRemove(action, Database.Players[session.PlayerId], item)) return;
                            if (action.IsPhysicalConsumption && item.Placement == ItemPlacementKind.PlayerHand &&
                                item.HolderPlayerId == session.PlayerId)
                            {
                                if (session.Routing.IsBubbleLeader && dualBubble.LeaderNetId == session.NetId)
                                {
                                    // The promoted holder destroyed its only copy before election.
                                    // Apply the usual leader despawn only while it still owns this hand.
                                    var removal = new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = action.InstanceId };
                                    if (HandleBubbleLeaderDespawnObject(dualBubble, removal, cause: "consumed"))
                                    {
                                        MarkFormerLeaderItemChanged(item.ItemId);
                                        PublishItemUpdate(removal);
                                    }
                                    return;
                                }
                                // The holder no longer streams poses after consumption. Seed the
                                // new simulator's hand before the request on the same ordered channel.
                                if (_sessionsByNetId.TryGetValue(dualBubble.LeaderNetId, out var simulator) &&
                                    IsPlayingHandScope(simulator, dualBubble))
                                    SendMissionCargoIdentity(simulator, dualBubble, item);
                            }
                            if (action.Action == ItemAction.Inventory && action.InventorySlot == -1 &&
                                item.Placement == ItemPlacementKind.PlayerBelt && item.HolderPlayerId == session.PlayerId)
                                RestoreBeltReplicaForWithdrawal(dualBubble, session, item);
                            ItemRecord cartRoot = CargoCarrierOwnership.ResolveCartRoot(Database, item);
                            if (cartRoot != null && !CargoCarrierOwnership.CanWithdraw(cartRoot, session.PlayerId))
                            {
                                if (action.IsInteraction || action.Action == ItemAction.Cargo || action.Action == ItemAction.Pickup)
                                    SendPersonalCartRejection(dualBubble, session, item, action,
                                        "This item is stored in another player's cart.");
                                return;
                            }
                            if (action.Action == ItemAction.Cargo)
                            {
                                if (action.CargoPort >= 0)
                                {
                                    if (!CargoCarrierOwnership.CanStore(Database, Economy.OwnershipPolicy, Database.Players[session.PlayerId], item))
                                    {
                                        SendPersonalCartRejection(dualBubble, session, item, action,
                                            "Cannot store another player's protected item in your personal cart.");
                                        return;
                                    }
                                }
                                else if (cartRoot != null)
                                {
                                    RestoreCartReplicaForWithdrawal(dualBubble, session, cartRoot);
                                }
                            }
                            else if (action.Action == ItemAction.Pickup && cartRoot != null)
                            {
                                RestoreCartReplicaForWithdrawal(dualBubble, session, cartRoot);
                            }
                            if (dualBubble.LeaderNetId == 0 && (action.Action == ItemAction.Inventory ||
                                action.Action == ItemAction.Pickup || action.Action == ItemAction.Drop))
                                ObserveLeaderlessShoreRelease(session, dualBubble, item, action, payload, channel, method);
                            if (action.Action == ItemAction.Drop && item.MissionIndex >= 0)
                                ObserveMissionRelease(session, dualBubble, item, action);
                            if (action.Action == ItemAction.Inventory || action.Action == ItemAction.Drop || action.Action == ItemAction.Pickup)
                                waterCustodyRequest = action;
                        }
                    }
                    if (session.Routing.IsBubbleLeader && directItem?.IsPhysicalConsumption == true) return;
                    if (session.Routing.IsBubbleLeader)
                        Router.RelayBubbleBroadcast(session.Routing, dualBubble, _routingByNetId, type, payload, method);
                    else if (Router.ForwardToBubbleLeader(session.Routing, dualBubble, _routingByNetId, type, payload, method) &&
                        waterCustodyRequest != null)
                        ObserveNativeWaterCustodyIntent(session, dualBubble, waterCustodyRequest, channel, method);
                }
                return;
            }

            // The old accept shape has neither an explicit foreign slot nor a request identity.
            // Never route it into another crew's journal, even from a legacy client.
            if (handshaked && type == MsgType.MissionAccept && session.Stage == PeerJoinStage.Playing &&
                !HasSameMissionLeaderCrew(session))
            {
                RefuseLegacyForeignMissionAccept(session);
                return;
            }

            // BubbleLeader physical requests stamped via RelayStampedEnvelope
            if (handshaked && MessageDirection.IsBubbleLeaderRequest(type))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble reqBubble))
                {
                    if (type == MsgType.MooringCarryCancel)
                    {
                        var cancelReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (method != DeliveryMethod.ReliableOrdered || channel != PeerExt.InteractiveChannel ||
                            !(Protocol.ReadBody(type, cancelReader) is MooringCarryCancelMsg cancel) ||
                            cancelReader.AvailableBytes != 0 || cancel.PickupRequestId == 0 || cancel.LayoutHash == 0 ||
                            cancel.Generation == 0 || cancel.PreviousLeader != reqBubble.LeaderNetId ||
                            cancel.Bubble != reqBubble.BubbleId || cancel.Epoch != reqBubble.BubbleEpoch ||
                            session.Routing.BubbleEpoch != cancel.Epoch ||
                            cancel.PreviousLeader == session.NetId || !reqBubble.MemberNetIds.Contains(session.NetId) ||
                            !reqBubble.SimulatedBoatIndices.Contains(cancel.BoatIndex) ||
                            !Database.TryGetVesselByBoatIndex(cancel.BoatIndex, out var vessel) ||
                            vessel.IsStored || vessel.Generation != cancel.Generation ||
                            !_sessionsByNetId.TryGetValue(reqBubble.LeaderNetId, out var controller) ||
                            controller.Stage != PeerJoinStage.Playing || !controller.Routing.IsBubbleLeader ||
                            controller.Routing.BubbleId != cancel.Bubble || controller.Routing.BubbleEpoch != cancel.Epoch ||
                            !CanPublishScopedVessel(controller, cancel.BoatIndex)) return;
                        Router.ForwardToBubbleLeader(session.Routing, reqBubble, _routingByNetId, type, payload, method);
                        return;
                    }
                    // Requests are a separate route from leader broadcasts. Do
                    // not queue steering or forces against a staged/replaced hull.
                    if (type == MsgType.OarStroke)
                    {
                        if (!CanRouteOarStroke(session, reqBubble, payload)) return;
                    }
                    else if (RequiresScopedAuthorityV1 && !ScopedMayRouteDecodedBoatMessage(session, type, payload))
                        return;
                    if (type == MsgType.ResyncRequest)
                    {
                        var resyncReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (Protocol.ReadBody(type, resyncReader) is ResyncRequestMsg resync && resync.Domain == ResyncDomain.World)
                        {
                            if ((session.ModFeatures & ModFeatures.EconomicEvents) != 0)
                                ModCompat?.SendBaselineSidecars(_transport, session.SessionId, ModFeatures.EconomicEvents);
                            if (!session.Routing.IsBubbleLeader)
                                SendCachedWaveBaseToFollower(session, CurrentLogicMs());
                        }
                    }
                    if (type == MsgType.RefitRequest)
                    {
                        RouteRefitRequest(session, reqBubble, payload, method);
                        return;
                    }
                    else if (type == MsgType.PostalBoardRequest)
                    {
                        var pbReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.PostalBoardRequest, pbReader) is PostalBoardRequestMsg pbReq))
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        ModCompat?.RecordPostalBoardRequester(session.Routing.BubbleId, pbReq.Request, session.SessionId, session.NetId);
                    }
                    else if (type == MsgType.PetRequest)
                    {
                        var petReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.PetRequest, petReader) is PetRequestMsg petReq) ||
                            petReq.Data == null || petReq.Data.Length == 0 || petReq.Data.Length > PetMessage.MaxBytes)
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        if (petReq.Data[0] == 15 || petReq.Data[0] == 18)
                        {
                            if (ModCompat == null || !_sessionsByNetId.TryGetValue(reqBubble.LeaderNetId, out var petLeader) ||
                                !ModCompat.AdmitPetPurchaseRequest(petReq, BuildModCompatSender(session, reqBubble),
                                    BuildModCompatSender(petLeader, reqBubble), _transport, method)) return;
                        }
                    }
                    if (type == MsgType.DamageRequest)
                    {
                        var damageReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(type, damageReader) is DamageRequestMsg damage) ||
                            damage.Action == DamageAction.AddOakum) return;
                    }
                    if (type == MsgType.ItemOperationRequest)
                    {
                        var opReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(type, opReader) is ItemOperationRequestMsg op)) return;
                        if ((op.WorldEffects & ItemOperationBody.SealCrate) != 0 && BlocksLegacySealCrate) return;
                        if (op.HasCaulk) { AdmitCaulkRequest(session, reqBubble, op, payload, method); return; }
                        if ((op.WorldEffects & ItemOperationRequestMsg.KemySinkPair) != 0)
                        {
                            if ((session.ModFeatures & ModFeatures.KemyFurnitureInteractions) == 0 ||
                                op.WorldEffects != ItemOperationRequestMsg.KemySinkPair ||
                                op.Changes.Length != 0 || op.Created.Length != 0 || op.Consumed.Length != 0 ||
                                op.Damage.Length != 0 || !op.Sink.WellFormed)
                                return;
                            if (Handovers.ActiveCount != 0 &&
                                (IsDeckAuthorityPending(itemId: (uint)op.Sink.SinkId) ||
                                 IsDeckAuthorityPending(itemId: (uint)op.Sink.HeldId)))
                                return;
                        }
                        if (Array.Exists(op.Damage, damage => damage.Action == DamageAction.AddOakum)) return;
                        if (BlocksPersonalCartOperation(op, session.PlayerId)) return;
                        if ((_carrierFeeCatalog != null || Handovers.ActiveCount != 0 || RequiresScopedAuthorityV1) &&
                            (BlocksLegacyManagedOperation(op) || BlocksNativeLampOperation(op))) return;
                        if (Handovers.ActiveCount != 0)
                        {
                            foreach (var change in op.Changes)
                                if (IsHandoverItemState(change.Values) ||
                                    IsDeckAuthorityPending(itemId: (uint)Math.Max(0, change.IngredientId)) ||
                                    IsDeckAuthorityPending(itemId: (uint)Math.Max(0, change.OilSourceId)) ||
                                    IsDeckAuthorityPending(itemId: (uint)Math.Max(0, change.SaltTargetId))) return;
                            foreach (var created in op.Created)
                                if (IsHandoverItemState(created.State)) return;
                            foreach (int id in op.Consumed)
                                if (IsDeckAuthorityPending(itemId: (uint)Math.Max(0, id))) return;
                        }
                    }
                    if (type == MsgType.MissionDeliver || type == MsgType.TradeSale || type == MsgType.TradePurchase)
                    {
                        var accessReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        var request = Protocol.ReadBody(type, accessReader);
                        if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord sender)) return;
                        if (request is MissionDeliverMsg witness)
                        {
                            if (ownFreightProof.Valid)
                            {
                                if (!accessReader.EndOfData || witness.InstanceId <= 0 || witness.PrefabIndex <= 0 ||
                                    !witness.PrepareOnly || witness.PostalDropOff || witness.StagedCargo || witness.RequestId == 0 ||
                                    witness.PortIndex != AtomicBoundMissionDelivery.DestinationPort ||
                                    witness.ReleaseActor != 0 || witness.ReleaseRevision != 0 ||
                                    HasReleasedMissionObserverReceipt(session, witness.RequestId)) return;
                                if (!OnReleasedCargoWitness(session, reqBubble, witness, explicitWitness: false, ownProof: ownFreightProof))
                                    SendMissionDeliveryResult(session, witness.RequestId, false, "Pick up and drop the cargo again to confirm this hand-in.");
                                return;
                            }
                            if (witness.ReleaseActor != 0 || witness.ReleaseRevision != 0)
                            {
                                if (method == DeliveryMethod.ReliableOrdered)
                                    OnReleasedCargoWitness(session, reqBubble, witness);
                                return;
                            }
                            // An exact replay belongs to the original observer check even after
                            // the proof is retired or a new leader has taken over.
                            if (witness.PrepareOnly && HasReleasedMissionObserverReceipt(session, witness.RequestId)) return;
                            // The physical simulator is only an observer of a member's
                            // Drop. Check that recorded actor before the ordinary
                            // sender/owner gate (the crate may be privately owned).
                            if (witness.PrepareOnly && session.NetId == reqBubble.LeaderNetId)
                            {
                                if (method != DeliveryMethod.ReliableOrdered ||
                                    OnReleasedCargoWitness(session, reqBubble, witness, explicitWitness: false)) return;
                            }
                        }
                        if (request is MissionDeliverMsg delivery && !delivery.PostalDropOff && (!delivery.StagedCargo || delivery.PrepareOnly))
                        {
                            if (!Database.Items.TryGetValue((uint)delivery.InstanceId, out var cargo) ||
                                !Economy.CanDeliverCargo(sender, cargo, delivery.PrefabIndex, delivery.PortIndex))
                            {
                                if (session.SupportsCrewPreparedMissionDelivery && delivery.RequestId != 0)
                                    SendMissionDeliveryResult(session, delivery.RequestId, false,
                                        "Cargo has no active delivery record at this port.");
                                return;
                            }
                        }
                        else if (request is MissionDeliverMsg other && Database.Items.TryGetValue((uint)other.InstanceId, out var special) &&
                            !Economy.CanUse(sender, special)) return;
                        if (request is MissionDeliverMsg missionRequest)
                        {
                            ForwardMissionDelivery(session, sender, reqBubble, missionRequest);
                            return;
                        }
                        if (request is TradePurchaseMsg batch)
                        {
                            if (!TradeWorldIdentity.MatchesDedicated(Config.WorldId, Database.WorldEpoch, batch.World)) return;
                            foreach (var line in batch.Purchases)
                                if (BlocksLegacyManagedCarrier(null, line.CargoPort)) return;
                            List<ItemRecord> memberCartSales = null;
                            foreach (var line in batch.Sales)
                            {
                                if (IsManagedCarrierItem(line.Instance) || ModCompat?.IsLoanLocked((uint)line.Instance) == true)
                                {
                                    if (batch.WalletBackedSale) RejectGuestSale(session, batch);
                                    return;
                                }
                                if (Database.Items.TryGetValue((uint)line.Instance, out ItemRecord entry))
                                {
                                    if (!Economy.CanSellCargo(sender, entry) ||
                                        !CargoCarrierOwnership.CanWithdraw(Database, entry, sender.PlayerId))
                                    {
                                        if (batch.WalletBackedSale) RejectGuestSale(session, batch);
                                        return;
                                    }
                                    if (CargoCarrierOwnership.ResolveCartRoot(Database, entry) != null)
                                        (memberCartSales ?? (memberCartSales = new List<ItemRecord>())).Add(entry);
                                }
                            }
                            if (memberCartSales != null)
                            {
                                long cartSaleNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                for (int s = 0; s < memberCartSales.Count; s++)
                                {
                                    RestoreCartReplicaForWithdrawal(reqBubble, session, memberCartSales[s]);
                                    AuthorizeMemberCartSaleDespawn(memberCartSales[s].ItemId, reqBubble.LeaderNetId, cartSaleNowMs);
                                }
                            }
                            if (batch.WalletBackedSale)
                            {
                                if (!TryArmGuestSale(session, reqBubble, batch))
                                {
                                    RejectGuestSale(session, batch);
                                    return;
                                }
                                // No old simulator sees the optional tag. The server
                                // has bound the same sale rows before their normal despawns.
                                batch.WalletBackedSale = false;
                                var ordinary = new NetDataWriter();
                                batch.Serialize(ordinary);
                                if (!Router.ForwardToBubbleLeader(session.Routing, reqBubble, _routingByNetId,
                                        type, new ArraySegment<byte>(ordinary.CopyData()), method))
                                {
                                    RetireGuestSale(reqBubble, batch.Trade);
                                    RejectGuestSale(session, batch);
                                }
                                return;
                            }
                        }
                        if (request is TradeSaleMsg sale)
                        {
                            if (IsManagedCarrierItem(sale.Instance) || ModCompat?.IsLoanLocked((uint)sale.Instance) == true ||
                                !TradeWorldIdentity.MatchesDedicated(Config.WorldId, Database.WorldEpoch, sale.World))
                                return;
                            if (Database.Items.TryGetValue((uint)sale.Instance, out ItemRecord sold))
                            {
                                if (!Economy.CanSellCargo(sender, sold) ||
                                    !CargoCarrierOwnership.CanWithdraw(Database, sold, sender.PlayerId))
                                    return;
                                if (CargoCarrierOwnership.ResolveCartRoot(Database, sold) != null)
                                {
                                    RestoreCartReplicaForWithdrawal(reqBubble, session, sold);
                                    AuthorizeMemberCartSaleDespawn(sold.ItemId, reqBubble.LeaderNetId,
                                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                                }
                            }
                        }
                    }
                    Router.ForwardToBubbleLeader(session.Routing, reqBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            if (handshaked && (ServerModCompatCoordinator.IsHandledMsgType(type) || (ModCompat != null && ModCompat.HandlesCustomMsgType(type))))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    (type != MsgType.EoTraderFleet || method == DeliveryMethod.ReliableOrdered && channel == PeerExt.MarketChannel))
                {
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble compatBubble);
                    var compatSender = BuildModCompatSender(session, compatBubble);
                    if (type == MsgType.LeopardState)
                    {
                        var leopardReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(type, leopardReader) is LeopardStateMsg leopard) ||
                            !MayRouteLeopardVessel(session, compatBubble, leopard)) return;
                        ushort boat = leopard.BoatIndex == 0 ? (ushort)207 : leopard.BoatIndex;
                        compatSender.LeopardServerTick = CurrentLogicMs();
                        if (RequiresScopedAuthorityV1 && _scopedLeases.TryGetValue(boat, out var leopardLease))
                            compatSender.LeopardLeaseTransfer = leopardLease.Transfer;
                    }
                    ModCompat?.HandleDeliveredModMessage(type, payload, compatSender,
                        _transport, BuildActiveModCompatPeers(), channel, method);
                }
                return;
            }

            if (handshaked && type == MsgType.BubbleControlEnvelope)
            {
                var envReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                var env = Protocol.ReadBody(MsgType.BubbleControlEnvelope, envReader) as BubbleControlEnvelopeMsg;
                if (env != null && TryHandleModScopeEnvelope(session, env)) return;
                if (env != null &&
                    (env.SubType == (ushort)ModBubbleControlSubType.VesselLinkLease ||
                     env.SubType == (ushort)ModBubbleControlSubType.VesselLinkRelease))
                {
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble leaseBubble);
                        ModRouter?.HandleBubbleLeaseEnvelope(session, session.ModApis, leaseBubble, (ModBubbleControlSubType)env.SubType, env.Payload, CurrentLogicMs());
                    }
                    return;
                }
            }

            // Delivery replies are request-scoped, never bubble-wide state.
            if (type == MsgType.MissionDeliverResult)
            {
                if (session.Stage == PeerJoinStage.Playing && session.Routing.IsBubbleLeader &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble current) &&
                    current.LeaderNetId == session.NetId)
                {
                    var deliveryReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                    if (Protocol.ReadBody(type, deliveryReader) is MissionDeliverResultMsg result)
                        ReturnMissionDelivery(session, current, result);
                }
                return;
            }

            bool isPersonalBroadcast =
                type == MsgType.PlayerState ||
                type == MsgType.BeltState ||
                type == MsgType.PlayerSound ||
                type == MsgType.ChartCursor ||
                type == MsgType.CrewNote;

            // BubbleLeader -> BubbleMembers state frames (isolated per BubbleId)
            if (handshaked && MessageDirection.IsBubbleBroadcastState(type) &&
                !isPersonalBroadcast && type != MsgType.MissionReward)
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble stateBubble))
                {
                    if (type == MsgType.BubbleControlEnvelope && session.Routing.IsBubbleLeader)
                    {
                        if (payload.Array == null)
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        var envReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.BubbleControlEnvelope, envReader) is BubbleControlEnvelopeMsg env))
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        if (env.SubType == BubbleRelayExcludeSenderSubType)
                        {
                            if (env.Payload == null || env.Payload.Length < 6)
                            {
                                RejectedByDirectionGateCount++;
                                return;
                            }
                            var innerReader = new NetDataReader(env.Payload, 0, env.Payload.Length);
                            uint excludeNetId = innerReader.GetUInt();
                            MsgType innerType = (MsgType)innerReader.GetByte();
                            if (innerType != MsgType.ControlEvent &&
                                innerType != MsgType.PumpStroke &&
                                innerType != MsgType.ItemRequest)
                            {
                                RejectedByDirectionGateCount++;
                                return;
                            }
                            var innerMessage = Protocol.ReadBody(innerType, innerReader);
                            if (innerMessage == null || innerMessage is ItemRequestMsg reserved && reserved.Action == ItemAction.ScrollPresentation ||
                                (RequiresScopedAuthorityV1 && !ScopedMayRouteBoatMessage(session, innerType, innerMessage)))
                            {
                                RejectedByDirectionGateCount++;
                                return;
                            }
                            Router.RelayBubbleBroadcast(
                                session.Routing,
                                stateBubble,
                                _routingByNetId,
                                innerType,
                                new ArraySegment<byte>(env.Payload, 5, env.Payload.Length - 5),
                                method,
                                excludeNetId);
                            return;
                        }
                        RejectedByDirectionGateCount++;
                        return;
                    }

                    bool nonLeaderOperatorSpawn = !session.Routing.IsBubbleLeader &&
                        stateBubble.LeaderNetId != session.NetId &&
                        type == MsgType.SpawnObject &&
                        IsOperatorDebugSession(session);
                    if (nonLeaderOperatorSpawn)
                    {
                        var operatorReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.SpawnObject, operatorReader) is SpawnObjectMsg operatorSpawn) ||
                            !HandleBubbleLeaderSpawnObject(stateBubble, session, operatorSpawn,
                                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), operatorDebugOnly: true))
                            return;
                        BroadcastOperatorDebugSpawn(stateBubble, operatorSpawn);
                        return;
                    }

                    if (session.Routing.IsBubbleLeader &&
                        stateBubble != null &&
                        stateBubble.LeaderNetId == session.NetId)
                    {
                        if (RequiresScopedAuthorityV1 && type != MsgType.AnchorState && !ScopedMayRouteDecodedBoatMessage(session, type, payload))
                            return;
                        if (type == MsgType.EnvState || type == MsgType.WavePhases)
                        {
                            if (session.Routing.BubbleEpoch != stateBubble.BubbleEpoch ||
                                !TryCacheLeaderWaveState(stateBubble, type, payload)) return;
                        }
                        else if (type == MsgType.StormState && session.Routing.BubbleEpoch == stateBubble.BubbleEpoch)
                        {
                            // Admin read-only observation. Invalid/stale samples do not alter normal gameplay relay.
                            CaptureAdminWeatherStorm(stateBubble, session, payload);
                        }
                        else if (type == MsgType.RefitState)
                        {
                            if (TryCommitRefitState(session, stateBubble, ref payload, out uint settledRequester))
                                Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload,
                                    DeliveryMethod.ReliableOrdered, excludeNetId: settledRequester);
                            return;
                        }
                        else if (type == MsgType.BoatDamageState && _caulkProjection.Count != 0)
                        {
                            var damageReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(type, damageReader) is BoatDamageStateMsg damage)) return;
                            if (FenceCaulkHullObservation(session, damage))
                            {
                                var corrected = new NetDataWriter();
                                damage.Serialize(corrected);
                                payload = new ArraySegment<byte>(corrected.CopyData());
                            }
                        }
                        else if (type == MsgType.ItemOperationResult)
                        {
                            var operationReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(type, operationReader) is ItemOperationResultMsg result)) return;
                            if ((result.WorldEffects & ItemOperationBody.SealCrate) != 0 && BlocksLegacySealCrate) return;
                            if (result.HasCaulk) { CommitCaulkResult(session, stateBubble, result, method); return; }
                            if (BlocksPersonalCartOperation(result, session.PlayerId)) return;
                            if (BlocksLegacyManagedOperation(result) || BlocksNativeLampOperation(result)) return;
                            if (Handovers.ActiveCount != 0)
                            {
                                foreach (var changed in result.Changed)
                                    if (IsHandoverItemState(changed)) return;
                                foreach (var created in result.Created)
                                    if (IsHandoverItemState(created.State)) return;
                                foreach (int id in result.Consumed)
                                    if (IsDeckAuthorityPending(itemId: (uint)Math.Max(0, id))) return;
                            }
                            if (_cargoTradeCatalog?.Credit != null)
                            {
                                foreach (int id in result.Consumed)
                                    if (Economy.IsCargoCreditCollateral((uint)id)) return;
                                foreach (var changed in result.Changed)
                                    if (Economy.IsCargoCreditCollateral((uint)changed.InstanceId) &&
                                        ((result.WorldEffects & ItemOperationBody.SealCrate) != 0 ||
                                         (Database.Items.TryGetValue((uint)changed.InstanceId, out var collateral) &&
                                          changed.Amount < collateral.Amount))) return;
                            }
                            if (channel == PeerExt.InteractiveChannel && method == DeliveryMethod.ReliableOrdered)
                            {
                                ObserveNativeFoodOperation(stateBubble, session, result);
                                NoteOperationConsumed(stateBubble, session, result);
                            }
                            payload = PrepareItemOperationRelay(stateBubble, session, result, payload);
                            foreach (var created in result.Created)
                                if (created.State.InstanceId > 0)
                                    NoteCartProjectionInBubble(stateBubble, session, (uint)created.State.InstanceId,
                                        ScopedItemStreams.IsState(MsgType.ItemOperationResult));
                            foreach (var changed in result.Changed)
                                if (changed.InstanceId > 0)
                                    NoteCartProjectionInBubble(stateBubble, session, (uint)changed.InstanceId,
                                        ScopedItemStreams.IsState(MsgType.ItemOperationResult));
                        }
                        else if (type == MsgType.SpawnObject)
                        {
                            var spReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.SpawnObject, spReader) is SpawnObjectMsg spMsg)) return;
                            bool fenced = FenceCaulkStackObservation(session, spMsg);
                            if (!HandleBubbleLeaderSpawnObject(stateBubble, session, spMsg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                                return;
                            if (!spMsg.IsSnapshot && spMsg.Kind == (byte)NetObjKind.Item && spMsg.InstanceId > 0)
                                MarkFormerLeaderItemChanged((uint)spMsg.InstanceId);
                            bool strippedGiven = spMsg.Given;
                            if (strippedGiven) spMsg.Given = false;
                            if (spMsg.Kind == (byte)NetObjKind.Item && spMsg.InstanceId > 0 &&
                                (spMsg.IsSnapshot && spMsg.IsBaselineItem || PublicHandSnapshot.IsSnapshot(spMsg)))
                            {
                                // Raw relays and direct restores arrive from the same server peer.
                                // Reserve the flag pair on egress for direct, body-local restores;
                                // keep the baseline identity and hull-local pose of this peer manifest.
                                // The public-hand snapshot shape is also reserved for server projection.
                                spMsg.IsSnapshot = false;
                                spMsg.FreightId = Guid.Empty;
                                var relayWriter = new NetDataWriter();
                                spMsg.Serialize(relayWriter);
                                payload = new ArraySegment<byte>(relayWriter.Data, 0, relayWriter.Length);
                            }
                            else if (strippedGiven || fenced || spMsg.Kind == (byte)NetObjKind.Item && NativeSoupSlice.IsPot(spMsg.PrefabIndex) &&
                                Database.Items.TryGetValue((uint)spMsg.InstanceId, out var soup) &&
                                soup.NativeConsumeRevision != 0 && spMsg.Revision <= soup.NativeConsumeRevision)
                            {
                                // Relay the validated pose, not the pre-receipt stack, recipe, or admin-grant flag.
                                spMsg.FreightId = Guid.Empty;
                                var writer = new NetDataWriter(); spMsg.Serialize(writer);
                                payload = new ArraySegment<byte>(writer.CopyData());
                            }
                            else if (spMsg.FreightId != Guid.Empty)
                                payload = new ArraySegment<byte>(payload.Array, payload.Offset, payload.Count - 16);
                            if (spMsg.Kind == (byte)NetObjKind.Item && spMsg.InstanceId > 0 &&
                                Database.Items.TryGetValue((uint)spMsg.InstanceId, out var spawnedCart))
                            {
                                ItemRecord spawnedCartRoot = CargoCarrierOwnership.ResolveCartRoot(Database, spawnedCart);
                                if (spawnedCartRoot != null && spawnedCartRoot.CargoCarrierOwnerPlayerId != Guid.Empty)
                                {
                                    RelayPersonalCartBubbleUpdate(stateBubble, session, spawnedCartRoot, MsgType.SpawnObject, payload, method);
                                    return;
                                }
                                NoteCartProjectionInBubble(stateBubble, session, spawnedCart.ItemId,
                                    ScopedItemStreams.IsState(MsgType.SpawnObject));
                            }
                        }
                        else if (type == MsgType.DespawnObject)
                        {
                            var dsoReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.DespawnObject, dsoReader) is DespawnObjectMsg dsoMsg) ||
                                !HandleBubbleLeaderDespawnObject(stateBubble, dsoMsg))
                                return;
                            if (dsoMsg.Kind == (byte)NetObjKind.Item && dsoMsg.InstanceId > 0)
                                MarkFormerLeaderItemChanged((uint)dsoMsg.InstanceId);
                        }
                        else if (type == MsgType.TradeSaleReceipt)
                        {
                            var receiptReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (Protocol.ReadBody(type, receiptReader) is TradeSaleReceiptMsg tradeReceipt &&
                                tradeReceipt.CargoStatus == CargoTradeReceipt.Rejected &&
                                tradeReceipt.World == TradeWorldIdentity.DeriveDedicated(Database.WorldId, Database.WorldEpoch))
                                RetireGuestSale(stateBubble, tradeReceipt.Sale);
                        }
                        else if (type == MsgType.ItemState)
                        {
                            var isReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.ItemState, isReader) is ItemStateMsg isMsg)) return;
                            if (ownFreightProof.Valid && (!isReader.EndOfData || ownFreightProof.Revision != isMsg.Revision ||
                                (ownFreightProof.Step == AtomicLeaderMissionProofWire.Phase.Hand
                                    ? isMsg.HolderNetId != session.NetId : isMsg.HolderNetId != 0))) return;
                            bool fenced = FenceCaulkStackObservation(session, isMsg);
                            if (!HandleBubbleLeaderItemState(stateBubble, session, isMsg, method, channel, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                                out bool correctedWaterPlacement, ownFreightProof)) return;
                            if (fenced || correctedWaterPlacement || NativeSoupSlice.IsPot(isMsg.PrefabIndex) &&
                                Database.Items.TryGetValue((uint)isMsg.InstanceId, out var soup) &&
                                soup.NativeConsumeRevision != 0 && isMsg.Revision <= soup.NativeConsumeRevision)
                            {
                                var corrected = new NetDataWriter();
                                isMsg.Serialize(corrected);
                                payload = new ArraySegment<byte>(corrected.CopyData());
                            }
                            if (isMsg.Sold) MarkFormerLeaderItemChanged((uint)isMsg.InstanceId);
                            ObserveHorizonLamp(stateBubble, session, isMsg);
                            if (isMsg.InstanceId > 0 && Database.Items.TryGetValue((uint)isMsg.InstanceId, out var cartStateRow))
                            {
                                ItemRecord cartStateRoot = CargoCarrierOwnership.ResolveCartRoot(Database, cartStateRow);
                                if (cartStateRoot != null && cartStateRoot.CargoCarrierOwnerPlayerId != Guid.Empty)
                                {
                                    RelayPersonalCartBubbleUpdate(stateBubble, session, cartStateRoot, MsgType.ItemState, payload, method);
                                    return;
                                }
                                if (method == DeliveryMethod.ReliableOrdered)
                                    NoteCartProjectionInBubble(stateBubble, session, cartStateRow.ItemId,
                                        ScopedItemStreams.IsState(MsgType.ItemState));
                            }
                        }
                        else if (type == MsgType.ItemExtra)
                        {
                            var ieReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.ItemExtra, ieReader) is ItemExtraStateMsg ieMsg) ||
                                !HandleBubbleLeaderItemExtra(stateBubble, ieMsg))
                                return;
                            MarkFormerLeaderItemChanged((uint)ieMsg.InstanceId);
                        }
                    }
                    if (CrestWaveRouting.IsLegacyStream(type))
                        Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload,
                            method, excludeNetId: 0u, stampFor: static _ => true);
                    else if (type == MsgType.BoatState)
                        Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload,
                            method, excludeNetId: 0u, stampFor: static peer => peer.SupportsStampedBoatState);
                    else if (type == MsgType.AnchorState)
                        Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload,
                            method, excludeNetId: 0u, stampFor: static _ => true);
                    else if (ScopedItemStreams.IsState(type))
                        Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload,
                            method, excludeNetId: 0u, stampFor: static peer => peer.SupportsScopedItemStreams);
                    else
                        Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            if (type == MsgType.FarBoatState)
            {
                var fbReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                if (Protocol.ReadBody(MsgType.FarBoatState, fbReader) is FarBoatStateMsg fb &&
                    session.Stage == PeerJoinStage.Playing &&
                    session.Routing.IsBubbleLeader &&
                    IsReasonablePos(fb.RealPos) &&
                    IsFinite(fb.Rot) &&
                    IsFinite(fb.RealVel) &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble fbBubble) &&
                    fbBubble.LeaderNetId == session.NetId &&
                    fbBubble.BubbleEpoch == session.Routing.BubbleEpoch &&
                    fbBubble.SimulatedBoatIndices.Contains(fb.BoatIndex) &&
                    !Handovers.HasActiveHandover(fb.BoatIndex) &&
                    CanPublishScopedVessel(session, fb.BoatIndex))
                {
                    if (Database.TryGetVesselByBoatIndex(fb.BoatIndex, out VesselRecord vr))
                    {
                        if (vr.IsStored || vr.AssignedBubbleId != fbBubble.BubbleId ||
                            CurrentLogicMs() < vr.SuppressPoseUpdatesUntilLogicMs ||
                            (fb.Generation != 0u && vr.Generation != 0u && fb.Generation != vr.Generation))
                            return;
                        if (ApplyVesselPoseSample(vr, session.NetId, fb.Tick, VesselPoseSource.Far,
                            fb.RealPos, fb.Rot, fb.RealVel, null) == VesselPosePart.None)
                            return;
                        ObserveIncident(vr);
                        RelayHorizonVisual(fbBubble, session, fb, vr);
                    }
                    var list = new List<ActiveBubble>(Clusterer.CurrentBubbles.Values);
                    Router.RelayFarBoatState(fb.BoatIndex, session.Routing, list, _routingByNetId, payload);
                }
                return;
            }

            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage msg = Protocol.ReadBody(type, reader);
            if (msg == null) return;

            HandleDecodedMessage(session, channel, msg, payload, method);
        }

        private void HandleDecodedMessage(WorldClientSession session, byte channel, INetMessage msg, ArraySegment<byte> rawPayload, DeliveryMethod method)
        {
            if (Dispatcher == null || !Dispatcher.HasDecodedHandlers)
                return;

            var decodedCtx = new PacketDispatchContext(
                session,
                channel,
                method,
                msg.Type,
                msg,
                rawPayload,
                CurrentLogicMs(),
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            uint deferred = _rostersDeferred;
            Dispatcher.TryDispatchDecoded(in decodedCtx);
            // The others may wait for the joined roster; the player who acted sees the result now.
            if (deferred != _rostersDeferred) SendCrewRosterToSession(session);
        }

        internal IWorldServerTransport TransportInternal => _transport;
        internal Dictionary<uint, WorldClientSession> SessionsByIdInternal => _sessionsById;
        internal Dictionary<uint, WorldClientSession> SessionsByNetIdInternal => _sessionsByNetId;
        internal Dictionary<ushort, bool> HouseDoorStatesInternal => _houseDoorStates;
        internal Dictionary<int, double> ForageRespawnHoursInternal => _forageRespawnHours;
        internal long SleepWarpCooldownUntilLogicMsInternal => _sleepWarpCooldownUntilLogicMs;

        internal static bool IsFiniteInternal(Vector3 v) => IsFinite(v);
        internal static bool IsFiniteInternal(Quaternion q) => IsFinite(q);
        internal static bool IsFiniteInternal(float v) => IsFinite(v);

        internal void BroadcastWithinBubbleInternal(WorldClientSession sender, byte channel, DeliveryMethod method, INetMessage msg)
            => BroadcastWithinBubble(sender, channel, method, msg);

        internal void HandleHelloExtExternal(WorldClientSession session, HelloExtMsg msg, long logicNowMs, long wallNowMs)
            => HandleHelloExt(session, msg, logicNowMs, wallNowMs);

        internal void HandleSpawnSelectExternal(WorldClientSession session, SpawnSelectMsg msg, long logicNowMs, long wallNowMs)
            => HandleSpawnSelect(session, msg, logicNowMs, wallNowMs);

        internal void HandleClientBootstrapReadyExternal(WorldClientSession session, ClientBootstrapReadyMsg msg, long logicNowMs)
            => HandleClientBootstrapReady(session, msg, logicNowMs);

        internal void HandleCrewActionRequestExternal(WorldClientSession session, CrewActionRequestMsg msg, long logicNowMs, long wallNowMs)
            => HandleCrewActionRequest(session, msg, logicNowMs, wallNowMs);

        internal void HandleCrewMissionRequestExternal(WorldClientSession session, CrewMissionRequestMsg msg, long wallNowMs)
            => HandleCrewMissionRequest(session, msg, wallNowMs);

        internal void HandleMissionRewardExternal(WorldClientSession session, MissionRewardMsg msg, long wallNowMs)
            => HandleMissionReward(session, msg, wallNowMs);

        internal void HandleVesselPurchaseOrHouseRequestExternal(WorldClientSession session, VesselPurchaseOrHouseRequestMsg msg, long logicNowMs, long wallNowMs)
            => HandleVesselPurchaseOrHouseRequest(session, msg, logicNowMs, wallNowMs);

        internal void HandlePlayerCharacterStateExternal(WorldClientSession session, PlayerCharacterStateMsg msg, long logicNowMs, long wallNowMs)
            => ApplyPlayerCharacterState(session, msg, logicNowMs, wallNowMs, ignoreThrottle: false);

        internal void HandleBubbleCheckpointExternal(WorldClientSession session, BubbleCheckpointMsg msg)
            => HandleBubbleCheckpoint(session, msg);

        internal void HandleDiceRequestExternal(WorldClientSession session, DiceRequestMsg diceReq, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            HandleDiceRequest(session, diceReq, wallNowMs);
        }

        internal void HandleAdminEnvelopeExternal(WorldClientSession session, WorldAdminEnvelopeMsg adminReq)
            => HandleAdminEnvelope(session, adminReq);

        internal void HandleModStateWriteExternal(WorldClientSession session, ModStateWriteMsg modWrite, long logicNowMs, long wallNowMs, int payloadBytes)
        {
            if (session.Stage == PeerJoinStage.Playing && modWrite.ModId != ScopedPageMirrorWire.ModId)
                HandleModStateWrite(session, modWrite, logicNowMs, wallNowMs, payloadBytes);
        }

        internal void HandleOnsenSleepRequestExternal(WorldClientSession session, SleepRequestMsg sleepReq)
            => HandleOnsenSleepRequest(session, sleepReq);

        internal void HandleRecoverVesselRequestExternal(WorldClientSession session, RecoverVesselRequestMsg recReq, long logicNowMs)
            => HandleRecoverVesselRequest(session, recReq, logicNowMs);

        internal void HandleModSyncResultExternal(WorldClientSession session, ModSyncResultMsg modSyncRes, long logicNowMs, long wallNowMs)
            => HandleModSyncResult(session, modSyncRes, logicNowMs, wallNowMs);

        internal void GateSpawnOrBeginBootstrapExternal(WorldClientSession session, long logicNowMs, long wallNowMs)
            => GateSpawnOrBeginBootstrap(session, logicNowMs, wallNowMs);

        internal void CompleteCatchUpPlayingJoinExternal(WorldClientSession session, long logicNowMs)
        {
            EmitLog("Player \"" + SanitizeForLog(session.PlayerName) + "\" joined the world (NetId=" + session.NetId +
                ", Bubble=" + session.Routing.BubbleId +
                ", Online=" + PlayingCount + "/" + Config.EmbeddedCapacity + ")");
            History?.Append("joined", Guid.Empty, 0, session.PlayerId, session.PlayerName, "");
            SendBubbleDiceBaselineToSession(session, session.Routing.BubbleId);
            if (!session.Routing.IsBubbleLeader)
                SendCachedWaveBaseToFollower(session, logicNowMs);
            SendNpcReadyBaseline(session, logicNowMs);
            if ((session.ModFeatures & ModFeatures.HooksHangMore) != 0)
                ModCompat?.SendHookBaseline(_transport, session.SessionId);
            var wildlife = session.ModFeatures & (ModFeatures.SeaLife | ModFeatures.RandomEncounters);
            if (wildlife != ModFeatures.None)
                ModCompat?.SendBubbleScopedSidecars(_transport, session.SessionId, wildlife, session.Routing.BubbleId);
            SendEconomyAuthorityToSession(session);
            SendPersonalWalletSnapshot(session);
            SendCrewRosterToSession(session);
            // The profile may have changed between bootstrap capture and Playing.
            // A port override may have changed while this client loaded.
            SendMissionPortPolicyAtJoin(session);
            SendCrewMissionsToSession(session, projectReputation: true);
            SendPreparedMissionHistory(session);
            ReplayCabinDoors(session);
            ReplayBubbleWorldState(session, logicNowMs);
            if (Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out var bubble))
            {
                ReplayPublicHands(session, bubble);
                ReplayGroundScrolls(session, bubble);
                // A sole/loading simulator can become Playing without a different bubble ID or epoch.
                if (bubble.LeaderNetId == session.NetId && session.SupportsWorldContentScrollPresentation)
                    foreach (uint net in bubble.MemberNetIds)
                        if (net != session.NetId && _sessionsByNetId.TryGetValue(net, out var viewer))
                            ReplayGroundScrolls(viewer, bubble);
            }
            ReplayUnlockedOnsenToSession(session);
            SendNativeShelfStockBaseline(session);
            UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out _);
            BroadcastWorldClockState(logicNowMs);
            BroadcastCrewRosterToAllPlaying();
            // A new leader must also stamp its environment with the last resume revision.
            if (_paused || _pauseRevision != 0u)
                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildPauseStateMsg());
            BroadcastPeerDirectoryDelta(session.NetId, session.PlayerId, session.PlayerName, session.ModApis, deleted: false);
            if (PluginHost != null && PluginHost.PluginCount > 0)
                PluginHost.NotifyPeerJoined(BuildPeerSnapshot(session));
        }

        internal MooringLinkDto[] FilterUnavailableMooringsExternal(MooringLinkDto[] links)
            => FilterUnavailableMoorings(links);

        internal bool ApplyHandoverSnapshotToDbExternal(VesselHandoverSnapshotMsg hSnap, uint producer, bool commit)
            => ApplyHandoverSnapshotToDb(hSnap, producer, commit);

        internal void SendModBaselinesExternal(WorldClientSession target, List<ModStateBaselineMsg> baselines, byte channel)
            => SendModBaselines(target, baselines, channel);

        internal void SendHandoverSnapshotExternal(WorldClientSession target, VesselHandoverSnapshotMsg fwd, long logicNowMs)
            => SendHandoverSnapshot(target, fwd, logicNowMs);

        internal PoseResult UpdatePlayerPoseFromStateExternal(WorldClientSession session, PlayerStateMsg pState)
            => UpdatePlayerPoseFromState(session, pState);

        internal VesselRecord ClaimPurchasedBoatIfTrackedExternal(Guid playerId, ushort boatIndex, long nowWallMs)
            => ClaimPurchasedBoatIfTracked(playerId, boatIndex, nowWallMs);

        internal int RecordRecentShopTakenExternal(ShopTakenMsg shopTaken, long logicNowMs, bool preserveDeadline = true)
            => RecordRecentShopTaken(shopTaken, logicNowMs, preserveDeadline);

        internal void SendWalletSnapshotExternal(WorldClientSession session)
            => SendPersonalWalletSnapshot(session);

        internal void BroadcastWalletStateToCrewExternal(Guid playerId, uint excludeSessionId)
            => BroadcastWalletStateToCrew(playerId, excludeSessionId);

        internal void SendCrewRosterToSessionExternal(WorldClientSession session)
            => SendCrewRosterToSession(session);

        internal bool UpdateServerSleepStateExternal(long logicNowMs)
        {
            UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out bool sleepChanged);
            return sleepChanged;
        }

        internal void BroadcastWorldClockExternal(long logicNowMs)
            => BroadcastWorldClockState(logicNowMs);

        private void BroadcastWithinBubble(WorldClientSession sender, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (sender.Stage != PeerJoinStage.Playing || msg == null) return;
            if (!Clusterer.CurrentBubbles.TryGetValue(sender.Routing.BubbleId, out ActiveBubble bubble)) return;
            var broadcast = new WorldFanout(_transport, msg);
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint target = bubble.MemberNetIds[i];
                if (target == sender.NetId) continue;
                if (_sessionsByNetId.TryGetValue(target, out WorldClientSession mSess) && mSess.Stage == PeerJoinStage.Playing)
                    broadcast.Send(mSess.SessionId, channel, method);
            }
        }

        private static ModFeatures RequiredModFeatureForPacket(MsgType type)
        {
            switch (type)
            {
                case MsgType.VittlesAction:
                    return ModFeatures.VittlesSoup;
                case MsgType.VittlesPourRequest:
                case MsgType.OvenDoorRequest:
                case MsgType.SoupMugState:
                    return ModFeatures.BetterStoves | ModFeatures.VittlesSoup;
                case MsgType.ClotheslineRequest:
                case MsgType.ClotheslineState:
                    return ModFeatures.Clothesline;
                case MsgType.PetRequest:
                case MsgType.PetState:
                    return ModFeatures.FurstMate;
                case MsgType.PostalBoardRequest:
                case MsgType.PostalBoard:
                    return ModFeatures.PostalExpansion;
                case MsgType.ThrowingHookPull:
                    return ModFeatures.ThrowingHooks;
                case MsgType.BoatColorState:
                    return ModFeatures.BoatColors;
                case MsgType.SailPaint:
                    return ModFeatures.SailCustomization;
                case MsgType.KeepsakeState:
                    return ModFeatures.SailorsKeepsakes;
                case MsgType.SeaLife:
                    return ModFeatures.SeaLife;
                case MsgType.HookAttachment:
                    return ModFeatures.HooksHangMore;
                case MsgType.BetterPortsDock:
                    return ModFeatures.BetterPorts;
                case MsgType.SailDamage:
                    return ModFeatures.SailDamage;
                case MsgType.PlayerHomeState:
                    return ModFeatures.PlayerHome;
                case MsgType.TarpState:
                    return ModFeatures.TentandPlank;
                case MsgType.AlarmClockState:
                    return ModFeatures.AlarmClock;
                case MsgType.LeopardState:
                    return ModFeatures.Leopard;
                case MsgType.ClimateState:
                    return ModFeatures.Climate;
                case MsgType.EconomicEventsState:
                    return ModFeatures.EconomicEvents;
                case MsgType.EncounterState:
                    return ModFeatures.RandomEncounters;
                case MsgType.FishingBoatState:
                    return ModFeatures.BetterNpcBoats;
                case MsgType.EoTraderVisual:
                    return ModFeatures.EoTraderVisual124;
                case MsgType.EoTraderFleet:
                    return EoTraderFleetMsg.Feature;
                case MsgType.FinancedCargo:
                case MsgType.OfficeState:
                    return ModFeatures.EconomyOverhaul;
                case MsgType.RadioState:
                case MsgType.RadioRequest:
                case MsgType.RadioAudio:
                    return ModFeatures.SailwindRadio;
                case MsgType.PaintingState:
                case MsgType.PaintingImageRequest:
                case MsgType.PaintingImageChunk:
                    return ModFeatures.CustomPaintings;
                default:
                    return ModFeatures.None;
            }
        }

        private void RefreshPrimaryEconomyAuthority()
        {
            if (ModCompat == null) return;
            if (_officeWagesOrder != null && DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= _officeWagesOrder.ExpiresAt)
                CancelOfficeWagesOrder();
            uint prevId = ModCompat.PrimaryEconomyNetId;
            uint nextId = 0u;
            int bestRank = -1;
            bool requiresReadyEconomy = ModCompat.RequiresEconomyOverhaulAdapter(Config);
            foreach (var sess in _sessionsByNetId.Values)
            {
                if (sess.Stage != PeerJoinStage.Playing || !sess.Routing.IsBubbleLeader || sess.NetId == 0u)
                    continue;
                bool ready = (sess.ModFeatures & ModFeatures.SharedMarkets) != 0;
                if (requiresReadyEconomy && !ready) continue;
                bool nativeReady = ready && ModCompat.CanLeadNativeMarkets(sess);
                if (ModCompat.HasNativeMarketContinuation && !nativeReady) continue;
                bool fleetReady = nativeReady && (sess.ModFeatures & EoTraderFleetMsg.Feature) == EoTraderFleetMsg.Feature;
                if (ModCompat.HasPairedFleet && !fleetReady) continue;
                int rank = fleetReady ? 8 : nativeReady ? 6 : ready ? 4 : (sess.ModFeatures & ModFeatures.EconomyOverhaul) != 0 ? 2 : 0;
                if ((sess.ModFeatures & ModFeatures.EconomicEvents) != 0) rank++;
                if (rank > bestRank || (rank == bestRank &&
                    (sess.NetId == prevId || (nextId != prevId && sess.NetId < nextId))))
                {
                    nextId = sess.NetId;
                    bestRank = rank;
                }
            }
            if (nextId == prevId) return;

            const ModFeatures economyFeatures = ModFeatures.SharedMarkets | ModFeatures.BetterTradeBook |
                ModFeatures.VirtualCrewTrade | ModFeatures.EconomyOverhaul | ModFeatures.EconomicEvents | ModFeatures.Climate |
                ModFeatures.DedicatedFinancedCargo124 | ModFeatures.EoMarketContinuation124 | ModFeatures.EoTraderFleet124;
            CancelOfficeWagesOrder();
            ModCompat.SetPrimaryEconomyLeader(nextId, _transport, BuildActiveModCompatPeers());
            if (prevId != 0u && _sessionsByNetId.TryGetValue(prevId, out WorldClientSession oldEco) &&
                oldEco.Stage == PeerJoinStage.Playing)
            {
                SendEconomyAuthorityToSession(oldEco);
                var baseline = ModCompat.BuildBaselineMessages(oldEco.ModFeatures & economyFeatures, playerId: oldEco.PlayerId);
                foreach (var item in baseline)
                    _transport.SendToPeer(oldEco.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, item.Message);
            }
            if (nextId != 0u && _sessionsByNetId.TryGetValue(nextId, out WorldClientSession newEco) &&
                newEco.Stage == PeerJoinStage.Playing)
            {
                var baselines = ModCompat.BuildBaselineMessages(newEco.ModFeatures & economyFeatures, playerId: newEco.PlayerId);
                foreach (var baseline in baselines)
                    _transport.SendToPeer(newEco.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, baseline.Message);
                SendEconomyAuthorityToSession(newEco);
                Clusterer.CurrentBubbles.TryGetValue(newEco.Routing.BubbleId, out ActiveBubble fleetBubble);
                ModCompat.SendEoFleetGrant(_transport, BuildModCompatSender(newEco, fleetBubble));
            }
        }

        private void SendEconomyAuthorityToSession(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing) return;
            bool isAuthority = ModCompat != null && session.NetId != 0u && ModCompat.PrimaryEconomyNetId == session.NetId;
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.EconomyAuthority,
                Payload = ModCompat?.EconomyAuthorityPayload(isAuthority, session.ModFeatures) ?? new byte[] { 0 },
            });
            if (isAuthority) SendClimateGrant(session);
        }

        private void SendClimateGrant(WorldClientSession session)
        {
            var grant = ModCompat?.ClimateWriterGrant(session.NetId,session.SessionId,session.ModFeatures);
            if (grant!=null) _transport.SendToPeer(session.SessionId,PeerExt.MarketChannel,DeliveryMethod.ReliableOrdered,grant);
        }

        internal void RefreshClimateCalendar(int previousDay)
        {
            if (ModCompat==null || previousDay==Database.GameDay) return;
            ModCompat.OnClimateCalendarChanged(previousDay);
            if (_sessionsByNetId.TryGetValue(ModCompat.PrimaryEconomyNetId,out var writer) && writer.Stage==PeerJoinStage.Playing)
                SendClimateGrant(writer);
        }

        // A Leopard packet names its parent hull, not the group as a whole. A bubble leader
        // that is still waiting for a particular vessel must not simulate its cutter or publish its state.
        private bool MayRouteLeopardVessel(WorldClientSession sender, ActiveBubble bubble, LeopardStateMsg msg)
        {
            ushort boat = msg.BoatIndex == 0 ? (ushort)207 : msg.BoatIndex;
            if (bubble == null || sender.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                !bubble.MemberNetIds.Contains(sender.NetId) || !bubble.SimulatedBoatIndices.Contains(boat) ||
                !Database.TryGetVesselByBoatIndex(boat, out var vessel) || vessel.IsStored || vessel.PrefabIndex != 207 ||
                vessel.AssignedBubbleId != bubble.BubbleId || Handovers.HasActiveHandover(boat) ||
                !_sessionsByNetId.TryGetValue(bubble.LeaderNetId, out var leader) ||
                leader.Stage != PeerJoinStage.Playing || !leader.Routing.IsBubbleLeader ||
                leader.Routing.BubbleId != bubble.BubbleId || leader.Routing.BubbleEpoch != bubble.BubbleEpoch ||
                !CanPublishScopedVessel(leader, boat)) return false;
            switch (msg.Kind)
            {
                case LeopardEventKind.Bell:
                case LeopardEventKind.GunportToggle:
                case LeopardEventKind.CarriageReq:
                case LeopardEventKind.CannonFireReq:
                case LeopardEventKind.CannonFireAllReq:
                case LeopardEventKind.CutterLaunchReq:
                case LeopardEventKind.CutterHoistReq:
                case LeopardEventKind.OarInput:
                    return true; // Member input will be forwarded to the exact current simulator.
                default:
                    return ReferenceEquals(sender, leader);
            }
        }

        private static ModCompatSenderContext BuildModCompatSender(WorldClientSession session, ActiveBubble bubble)
        {
            return new ModCompatSenderContext
            {
                SessionId = session.SessionId,
                NetId = session.NetId,
                PlayerId = session.PlayerId,
                BubbleId = session.Routing.BubbleId,
                BubbleEpoch = session.Routing.BubbleEpoch,
                BoatSetRevision = bubble?.BoatSetRevision ?? 0u,
                RealPos = session.Routing.RealPos,
                IsBubbleLeader = bubble != null && bubble.LeaderNetId == session.NetId && session.Routing.IsBubbleLeader,
                IsPlaying = session.Stage == PeerJoinStage.Playing,
                ModFeatures = session.ModFeatures,
                EoMarketSettings = session.EoMarketSettings,
            };
        }

        private List<ModCompatSenderContext> BuildActiveModCompatPeers()
        {
            var list = new List<ModCompatSenderContext>(_sessionsByNetId.Count);
            foreach (var s in _sessionsByNetId.Values)
            {
                if (s.Stage != PeerJoinStage.Playing || s.NetId == 0u) continue;
                Clusterer.CurrentBubbles.TryGetValue(s.Routing.BubbleId, out ActiveBubble b);
                list.Add(BuildModCompatSender(s, b));
            }
            return list;
        }

        private bool CanRouteOarStroke(WorldClientSession session, ActiveBubble bubble, ArraySegment<byte> payload)
        {
            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            if (!(Protocol.ReadBody(MsgType.OarStroke, reader) is OarStrokeMsg stroke) || !reader.EndOfData ||
                !bubble.MemberNetIds.Contains(session.NetId) || !bubble.SimulatedBoatIndices.Contains(stroke.BoatIndex) ||
                !Database.TryGetVesselByBoatIndex(stroke.BoatIndex, out var vessel) || vessel.IsStored ||
                (RequiresScopedAuthorityV1 && !ScopedMayRouteBoatMessage(session, MsgType.OarStroke, stroke)))
                return false;

            // Match the vessel policy rather than authorizing ownership of
            // the handheld oar. The simulator and the requester are distinct.
            if (Config.IsSingleCrewMode) return true;
            if (vessel.PrivateControls && vessel.OriginalOwnerPlayerId != Guid.Empty)
                return vessel.OriginalOwnerPlayerId == session.PlayerId;
            return !Config.LockVesselsToCrew || vessel.OwnerCrewId == Guid.Empty ||
                (Database.Players.TryGetValue(session.PlayerId, out var actor) && actor.CrewId == vessel.OwnerCrewId);
        }

        private bool ScopedMayRouteDecodedBoatMessage(WorldClientSession s, MsgType type, ArraySegment<byte> payload)
        {
            switch (type)
            {
                case MsgType.BoatState:
                case MsgType.ControlState:
                case MsgType.ControlRequest:
                case MsgType.AnchorRequest:
                case MsgType.SteerRequest:
                case MsgType.PushRequest:
                case MsgType.OarStroke:
                case MsgType.MooringCarryRequest:
                case MsgType.MooringCarryState:
                case MsgType.DamageRequest:
                case MsgType.WheelLockRequest:
                case MsgType.MooringRequest:
                case MsgType.AnchorState:
                case MsgType.MooringState:
                case MsgType.BoatDamageState:
                case MsgType.HatchSnapshot:
                case MsgType.ControlEvent:
                case MsgType.PumpStroke:
                case MsgType.ItemRequest:
                    var r = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                    var msg = Protocol.ReadBody(type, r);
                    return msg != null && ScopedMayRouteBoatMessage(s, type, msg);
                default:
                    return true;
            }
        }

        private bool EnqueueCatchUp(WorldClientSession session, byte channel, INetMessage msg)
        {
            if (RequiresScopedAuthorityV1)
            {
                if (session.ScopedResnapshotSent) return false;
                int bytes = Protocol.WriteShared(msg).Length;
                if (!ScopedAuthorityWire.WithinMailbox(session.CatchUpQueue.Count,
                    session.ScopedQueueBytes, bytes, Config.CatchUpMaxPendingDeltas))
                {
                    RequestScopedResnapshot(session, "catchup-queue");
                    return false;
                }
                session.ScopedQueueBytes += bytes;
            }
            else if (session.CatchUpQueue.Count >= Math.Max(64, Config.CatchUpMaxPendingDeltas))
            {
                // A spawn and its ownership can enqueue back to back on the same captured session.
                if (!_sessionsById.TryGetValue(session.SessionId, out var current) || !ReferenceEquals(current, session)) return false;
                DisconnectJoinPeer(session.SessionId, RejectReason.SessionLocked, "Catch-up queue overflow.");
                OnPeerDisconnected(session.SessionId, "catchup-overflow");
                return false;
            }
            session.CatchUpQueue.Enqueue(new KeyValuePair<byte, INetMessage>(channel, msg));
            if (session.CatchUpQueue.Count == 1)
                session.CatchUpBacklogStartedTimestamp = Stopwatch.GetTimestamp();
            return true;
        }

    }
}
