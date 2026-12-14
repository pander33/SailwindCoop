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
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;

            if (Dispatcher != null && Dispatcher.HasRawHandlers &&
                Dispatcher.TryDispatchRaw(new PacketDispatchContext
                {
                    Session = session,
                    Channel = channel,
                    Method = method,
                    Type = type,
                    RawPayload = payload,
                    LogicNowMs = CurrentLogicMs(),
                    WallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                }))
                return;

            if (type == MsgType.Hello)
            {
                RejectedByDirectionGateCount++;
                _transport.DisconnectPeer(sessionId, RejectReason.ProtocolMismatch, "Dedicated server requires HelloExt.");
                OnPeerDisconnected(sessionId, "legacy-hello");
                return;
            }

            if (session.Stage == PeerJoinStage.CheckingMods)
            {
#if !THUNDERSTORE
                if (type != MsgType.ModSyncResult &&
                    type != MsgType.ModFileRequest &&
                    type != MsgType.TimeSync &&
                    type != MsgType.Disconnect)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
#else
                if (type != MsgType.Disconnect)
                {
                    RejectedByDirectionGateCount++;
                    return;
                }
#endif
            }

            bool handshaked = session.Stage != PeerJoinStage.Connected;
            if (!MessageDirection.AcceptOnWorldServer(type, handshaked, session.Routing.IsBubbleLeader))
            {
                RejectedByDirectionGateCount++;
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
                    for (int i = 0; i < radioBubble.MemberNetIds.Count; i++)
                    {
                        uint targetNetId = radioBubble.MemberNetIds[i];
                        if (targetNetId == session.NetId) continue;
                        if (!_sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession member) ||
                            member.Stage != PeerJoinStage.Playing ||
                            member.Routing.BubbleId != radioBubble.BubbleId ||
                            (member.ModFeatures & ModFeatures.SailwindRadio) == 0)
                            continue;
                        _transport.SendRawDirect(member.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, MsgType.RadioAudio, payload);
                    }
                }
                return;
            }

            // Dual-role bubble messages: BubbleLeader broadcasts state, non-leader forwards stamped request to BubbleLeader
            if (handshaked && (type == MsgType.ControlEvent || type == MsgType.PumpStroke || type == MsgType.ItemRequest))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble dualBubble))
                {
                    if (type == MsgType.ItemRequest && !session.Routing.IsBubbleLeader &&
                        Config.ItemOwnershipPolicy != ItemOwnershipPolicy.Open)
                    {
                        var itemReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(type, itemReader) is ItemRequestMsg action) ||
                            !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord sender)) return;
                        if (Database.Items.TryGetValue((uint)action.InstanceId, out ItemRecord item) &&
                            (action.Action == ItemAction.Consume ||
                             action.Action == ItemAction.Unseal ||
                             (action.Action == ItemAction.Inventory && action.InventorySlot >= 0) ||
                             (action.Action == ItemAction.Cargo && action.CargoPort >= 0) ||
                             (action.Action == ItemAction.Pickup &&
                              Config.ItemOwnershipPolicy == ItemOwnershipPolicy.StrictPersonal)) && !Economy.CanUse(sender, item))
                            return;
                    }
                    if (session.Routing.IsBubbleLeader)
                        Router.RelayBubbleBroadcast(session.Routing, dualBubble, _routingByNetId, type, payload, method);
                    else
                        Router.ForwardToBubbleLeader(session.Routing, dualBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            // BubbleLeader physical requests stamped via RelayStampedEnvelope
            if (handshaked && MessageDirection.IsBubbleLeaderRequest(type))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble reqBubble))
                {
                    if (type == MsgType.ResyncRequest && (session.ModFeatures & ModFeatures.EconomicEvents) != 0)
                    {
                        var resyncReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (Protocol.ReadBody(type, resyncReader) is ResyncRequestMsg resync && resync.Domain == ResyncDomain.World)
                            ModCompat?.SendBaselineSidecars(_transport, session.SessionId, ModFeatures.EconomicEvents);
                    }
                    if (type == MsgType.RefitRequest)
                    {
                        var refitReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        if (!(Protocol.ReadBody(MsgType.RefitRequest, refitReader) is RefitRequestMsg refitReq) ||
                            refitReq.BoatIndex == 0 ||
                            !reqBubble.SimulatedBoatIndices.Contains(refitReq.BoatIndex) ||
                            !Database.Players.TryGetValue(session.PlayerId, out PlayerRecord refitPr) ||
                            !Database.TryGetVesselByBoatIndex(refitReq.BoatIndex, out VesselRecord refitVr))
                        {
                            RejectedByDirectionGateCount++;
                            return;
                        }
                        if (!Config.IsSingleCrewMode &&
                            refitVr.OwnerCrewId != Guid.Empty &&
                            (refitVr.OwnerCrewId != refitPr.CrewId || !refitVr.AllowsControls(session.PlayerId)))
                        {
                            EmitLog("Rejected RefitRequest on vessel #" + refitReq.BoatIndex + " by non-owner player \"" +
                                SanitizeForLog(session.PlayerName) + "\".");
                            return;
                        }
                        if (!refitReq.Baseline)
                        {
                            _authorizedRefitLeases[RefitLeaseKey(reqBubble.BubbleId, refitReq.BoatIndex)] = new AuthorizedRefitLease
                            {
                                ExpiryLogicMs = CurrentLogicMs() + 15000L,
                                VesselId = refitVr.VesselId,
                                OwnerCrewId = refitVr.OwnerCrewId,
                            };
                        }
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
                        if (petReq.Data.Length >= 41 && (petReq.Data[0] == 15 || petReq.Data[0] == 18))
                        {
                            var purchaseBytes = new byte[16];
                            Buffer.BlockCopy(petReq.Data, 25, purchaseBytes, 0, 16);
                            ModCompat?.RecordPetPurchaseRequester(session.Routing.BubbleId, new Guid(purchaseBytes), session.SessionId, session.NetId);
                        }
                    }
                    if (type == MsgType.MissionDeliver || type == MsgType.TradeSale || type == MsgType.TradePurchase)
                    {
                        var accessReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                        var request = Protocol.ReadBody(type, accessReader);
                        if (!Database.Players.TryGetValue(session.PlayerId, out PlayerRecord sender)) return;
                        if (request is MissionDeliverMsg delivery && !delivery.PostalDropOff && !delivery.StagedCargo)
                        {
                            if (!Database.Items.TryGetValue((uint)delivery.InstanceId, out var cargo) ||
                                !Economy.CanDeliverCargo(sender, cargo, delivery.PrefabIndex, delivery.PortIndex)) return;
                        }
                        else if (request is MissionDeliverMsg other && Database.Items.TryGetValue((uint)other.InstanceId, out var special) &&
                            !Economy.CanUse(sender, special)) return;
                        if (request is TradePurchaseMsg batch)
                        {
                            foreach (var line in batch.Sales)
                                if (Database.Items.TryGetValue((uint)line.Instance, out ItemRecord entry) &&
                                    !Economy.CanSellCargo(sender, entry)) return;
                        }
                        if (request is TradeSaleMsg sale && Database.Items.TryGetValue((uint)sale.Instance, out ItemRecord sold) &&
                            !Economy.CanSellCargo(sender, sold)) return;
                    }
                    Router.ForwardToBubbleLeader(session.Routing, reqBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            if (handshaked && (ServerModCompatCoordinator.IsHandledMsgType(type) || (ModCompat != null && ModCompat.HandlesCustomMsgType(type))))
            {
                if (session.Stage == PeerJoinStage.Playing)
                {
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble compatBubble);
                    ModCompat?.HandleModMessage(type, payload, BuildModCompatSender(session, compatBubble), _transport, BuildActiveModCompatPeers());
                }
                return;
            }

            if (handshaked && type == MsgType.BubbleControlEnvelope)
            {
                var envReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                if (Protocol.ReadBody(MsgType.BubbleControlEnvelope, envReader) is BubbleControlEnvelopeMsg env &&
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
                            if (Protocol.ReadBody(innerType, innerReader) == null)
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

                    if (session.Routing.IsBubbleLeader &&
                        stateBubble != null &&
                        stateBubble.LeaderNetId == session.NetId)
                    {
                        if (type == MsgType.EnvState || type == MsgType.WavePhases)
                        {
                            CacheLeaderWaveState(session.Routing.BubbleId, session.NetId, type, payload);
                        }
                        else if (type == MsgType.RefitState)
                        {
                            var refitReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (Protocol.ReadBody(MsgType.RefitState, refitReader) is RefitStateMsg refitMsg &&
                                !refitMsg.Baseline &&
                                refitMsg.Outcome == RefitOutcome.Applied)
                            {
                                if (!stateBubble.SimulatedBoatIndices.Contains(refitMsg.BoatIndex) ||
                                    !Database.TryGetVesselByBoatIndex(refitMsg.BoatIndex, out VesselRecord rsVr))
                                    return;
                                if (!Config.IsSingleCrewMode && rsVr.OwnerCrewId != Guid.Empty)
                                {
                                    bool ownerSameCrew = Database.Players.TryGetValue(session.PlayerId, out PlayerRecord leaderPr) &&
                                                         leaderPr != null &&
                                                         leaderPr.CrewId == rsVr.OwnerCrewId && rsVr.AllowsControls(session.PlayerId);
                                    ulong leaseKey = RefitLeaseKey(stateBubble.BubbleId, refitMsg.BoatIndex);
                                    bool hasLease = false;
                                    if (_authorizedRefitLeases.TryGetValue(leaseKey, out AuthorizedRefitLease lease))
                                    {
                                        hasLease = CurrentLogicMs() <= lease.ExpiryLogicMs &&
                                                   lease.VesselId == rsVr.VesselId &&
                                                   lease.OwnerCrewId == rsVr.OwnerCrewId;
                                        _authorizedRefitLeases.Remove(leaseKey);
                                    }
                                    if (!ownerSameCrew && !hasLease)
                                    {
                                        EmitLog("Rejected unauthorized RefitState on vessel #" + refitMsg.BoatIndex +
                                            " from BubbleLeader \"" + SanitizeForLog(session.PlayerName) + "\".");
                                        return;
                                    }
                                }
                                long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                                if (!Economy.ApplyVesselRefit(session.PlayerId, refitMsg, wallNowMs))
                                    return;
                            }
                        }
                        else if (type == MsgType.ItemOperationResult)
                        {
                            var operationReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(type, operationReader) is ItemOperationResultMsg result)) return;
                            InheritOperationOwnership(stateBubble, session, result);
                        }
                        else if (type == MsgType.SpawnObject)
                        {
                            var spReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.SpawnObject, spReader) is SpawnObjectMsg spMsg) ||
                                !HandleBubbleLeaderSpawnObject(stateBubble, session, spMsg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                                return;
                        }
                        else if (type == MsgType.DespawnObject)
                        {
                            var dsoReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.DespawnObject, dsoReader) is DespawnObjectMsg dsoMsg) ||
                                !HandleBubbleLeaderDespawnObject(stateBubble, dsoMsg))
                                return;
                        }
                        else if (type == MsgType.ItemState)
                        {
                            var isReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.ItemState, isReader) is ItemStateMsg isMsg) ||
                                !HandleBubbleLeaderItemState(stateBubble, session, isMsg, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
                                return;
                        }
                        else if (type == MsgType.ItemExtra)
                        {
                            var ieReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                            if (!(Protocol.ReadBody(MsgType.ItemExtra, ieReader) is ItemExtraStateMsg ieMsg) ||
                                !HandleBubbleLeaderItemExtra(stateBubble, ieMsg))
                                return;
                        }
                    }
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
                    fbBubble.SimulatedBoatIndices.Contains(fb.BoatIndex))
                {
                    if (Database.TryGetVesselByBoatIndex(fb.BoatIndex, out VesselRecord vr))
                    {
                        if (vr.IsStored)
                            return;
                        if (CurrentLogicMs() < vr.SuppressPoseUpdatesUntilLogicMs)
                            return;
                        if (fb.Generation != 0u && vr.Generation != 0u && fb.Generation != vr.Generation)
                            return;
                        if (fb.Tick > 0L && _lastFarStateTickByBoat.TryGetValue(fb.BoatIndex, out long lastFbTick) && fb.Tick < lastFbTick)
                            return;
                        if (fb.Tick > 0L)
                            _lastFarStateTickByBoat[fb.BoatIndex] = fb.Tick;
                        vr.RealPos = fb.RealPos;
                        vr.Rot = fb.Rot;
                        vr.LinearVel = fb.RealVel;
                        UpdateStarterHarbourLeftFlag(vr);
                        foreach (var s in _sessionsById.Values)
                        {
                            if (s.Stage != PeerJoinStage.Playing ||
                                s.AboardBoatIndex != fb.BoatIndex ||
                                s.PendingTeleportGuardUntilMs > 0L)
                                continue;
                            Vector3 updatedPos = fb.RealPos;
                            if (s.PlayerId != Guid.Empty &&
                                Database.Players.TryGetValue(s.PlayerId, out PlayerRecord apr) &&
                                apr != null &&
                                apr.SupportKind == SupportAnchorKind.Vessel &&
                                apr.SupportBoatIndex == fb.BoatIndex &&
                                IsFinite(apr.SupportPos))
                            {
                                Vector3 candidatePos = fb.RealPos + (fb.Rot * apr.SupportPos);
                                if (IsReasonablePos(candidatePos))
                                    updatedPos = candidatePos;
                            }
                            if (IsReasonablePos(updatedPos))
                                s.Routing.RealPos = updatedPos;
                        }
                    }
                    var list = new List<ActiveBubble>(Clusterer.CurrentBubbles.Values);
                    Router.RelayFarBoatState(fb.BoatIndex, session.Routing, list, _routingByNetId, payload);
                }
                return;
            }

            var reader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
            INetMessage msg = Protocol.ReadBody(type, reader);
            if (msg == null) return;

            HandleDecodedMessage(session, msg, payload, method);
        }

        private void HandleDecodedMessage(WorldClientSession session, INetMessage msg, ArraySegment<byte> rawPayload, DeliveryMethod method)
        {
            long logicNowMs = CurrentLogicMs();
            long wallNowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (Dispatcher != null && Dispatcher.HasDecodedHandlers &&
                Dispatcher.TryDispatchDecoded(new PacketDispatchContext
                {
                    Session = session,
                    Method = method,
                    Type = msg.Type,
                    Message = msg,
                    RawPayload = rawPayload,
                    LogicNowMs = logicNowMs,
                    WallNowMs = wallNowMs,
                }))
                return;

            switch (msg)
            {
                case HelloExtMsg hello:
                    HandleHelloExt(session, hello, logicNowMs, wallNowMs);
                    break;

                case TemplateRequestMsg treq:
                    if (session.Stage != PeerJoinStage.Handshaked && session.Stage != PeerJoinStage.StreamingTemplate)
                        break;
                    if (!string.IsNullOrEmpty(treq.TemplateSha256) &&
                        string.Equals(treq.TemplateSha256, Checkpoints.TemplateSha256, StringComparison.OrdinalIgnoreCase))
                    {
                        if (treq.ResumeChunkIndex < 0)
                        {
                            session.TemplateTransferActive = false;
                            GateSpawnOrBeginBootstrap(session, logicNowMs, wallNowMs);
                        }
                        else
                        {
                            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.TemplateChunkBytes));
                            int totalChunks = Math.Max(1, (Checkpoints.TemplateBytes.Length + chunkSize - 1) / chunkSize);
                            if (treq.ResumeChunkIndex >= totalChunks)
                            {
                                _transport.SendToPeer(session.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                                {
                                    Ok = false,
                                    TemplateSha256 = Checkpoints.TemplateSha256,
                                    Error = "Invalid template chunk index.",
                                });
                                break;
                            }
                            session.Stage = PeerJoinStage.StreamingTemplate;
                            session.TemplateTransferActive = true;
                            session.TemplateNextChunkIndex = treq.ResumeChunkIndex;
                            session.TemplateStartedMs = logicNowMs;
                        }
                    }
                    else
                    {
                        _transport.SendToPeer(session.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                        {
                            Ok = false,
                            TemplateSha256 = Checkpoints.TemplateSha256,
                            Error = "Template hash mismatch.",
                        });
                    }
                    break;

                case SpawnSelectMsg spawnSel:
                    HandleSpawnSelect(session, spawnSel, logicNowMs, wallNowMs);
                    break;

                case CrewActionRequestMsg crewAction:
                    HandleCrewActionRequest(session, crewAction, logicNowMs, wallNowMs);
                    break;

                case CrewMissionRequestMsg crewMissionReq:
                    HandleCrewMissionRequest(session, crewMissionReq, wallNowMs);
                    break;

                case MissionRewardMsg missionReward:
                    HandleMissionReward(session, missionReward, wallNowMs);
                    break;

                case VesselPurchaseOrHouseRequestMsg purchaseReq:
                    HandleVesselPurchaseOrHouseRequest(session, purchaseReq, logicNowMs, wallNowMs);
                    break;

                case PlayerCharacterStateMsg charState:
                    ApplyPlayerCharacterState(session, charState, logicNowMs, wallNowMs, ignoreThrottle: false);
                    break;

                case ClientBootstrapReadyMsg ready:
                    HandleClientBootstrapReady(session, ready, logicNowMs);
                    break;

                case CatchUpAckMsg ack:
                    if (session.Stage == PeerJoinStage.WaitingCatchUpAck &&
                        ack.SubscriptionId == session.SubscriptionId &&
                        ack.LastSeq >= session.CatchUpBarrierMaxSeq)
                    {
                        session.Stage = PeerJoinStage.Playing;
                        session.Routing.IsPlaying = true;
                        session.JoinedPlayingAtMs = logicNowMs;
                        // Stored scene hulls are absent from the bootstrap but present in the Unity scene.
                        foreach (var stored in Database.Vessels.Values)
                            if (stored.IsStored && stored.BoatIndex < WorldDatabase.FirstClonedBoatIndex)
                                _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                                    new VesselLifecycleStateMsg { Kind = VesselLifecycleStateMsg.KindRemovedSoldVessel,
                                        BoatIndex = stored.BoatIndex, VesselId = stored.VesselId, OwnerCrewId = stored.OwnerCrewId,
                                        ErrorReason = "stored", Succeeded = true });
                        StepClustering(logicNowMs, forceRun: true);
                        EmitLog("Player \"" + SanitizeForLog(session.PlayerName) + "\" joined the world (NetId=" + session.NetId +
                            ", Bubble=" + session.Routing.BubbleId +
                            ", Online=" + PlayingCount + "/" + Config.MaxClients + ")");
                        SendBubbleDiceBaselineToSession(session, session.Routing.BubbleId);
                        SendEconomyAuthorityToSession(session);
                        SendPersonalWalletSnapshot(session);
                        SendCrewRosterToSession(session);
                        SendCrewMissionsToSession(session);
                        ReplayBubbleWorldState(session, logicNowMs);
                        ReplayUnlockedOnsenToSession(session);
                        UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out _);
                        BroadcastWorldClockState(logicNowMs);
                        BroadcastCrewRosterToAllPlaying();
                        if (_paused)
                            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, BuildPauseStateMsg());
                        BroadcastPeerDirectoryDelta(session.NetId, session.PlayerId, session.PlayerName, session.ModApis, deleted: false);
                        if (PluginHost != null && PluginHost.PluginCount > 0)
                            PluginHost.NotifyPeerJoined(BuildPeerSnapshot(session));
                    }
                    break;

                case GameplayNoticeMsg notice:
                    if (session.Stage == PeerJoinStage.Playing &&
                        session.Routing.IsBubbleLeader &&
                        session.Routing.BubbleId != 0u)
                    {
                        string detail = notice.Detail ?? "";
                        if (detail.Length > 256) detail = detail.Substring(0, 256);
                        notice.Detail = detail;
                        if (notice.ActorNetId != 0u &&
                            notice.ActorNetId != session.NetId &&
                            _sessionsByNetId.TryGetValue(notice.ActorNetId, out WorldClientSession noticeTarget) &&
                            noticeTarget.Stage == PeerJoinStage.Playing &&
                            noticeTarget.Routing.BubbleId == session.Routing.BubbleId)
                        {
                            _transport.SendToPeer(noticeTarget.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
                        }
                        else if (notice.ActorNetId == 0u &&
                                 notice.Kind == GameplayNoticeKind.BoatAlarm &&
                                 Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble alarmBubble))
                        {
                            for (int i = 0; i < alarmBubble.MemberNetIds.Count; i++)
                            {
                                uint memberNetId = alarmBubble.MemberNetIds[i];
                                if (memberNetId == 0u || memberNetId == session.NetId) continue;
                                if (_sessionsByNetId.TryGetValue(memberNetId, out WorldClientSession alarmTarget) &&
                                    alarmTarget.Stage == PeerJoinStage.Playing &&
                                    alarmTarget.Routing.BubbleId == alarmBubble.BubbleId)
                                {
                                    _transport.SendToPeer(alarmTarget.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
                                }
                            }
                        }
                    }
                    break;

                case BubbleCheckpointMsg cp:
                    HandleBubbleCheckpoint(session, cp);
                    break;

                case VesselHandoverSnapshotMsg hSnap:
                    if (!Database.TryGetVesselByBoatIndex(hSnap.BoatIndex, out var sourceVessel) || sourceVessel.IsStored ||
                        (hSnap.Generation != 0 && sourceVessel.Generation != 0 && hSnap.Generation != sourceVessel.Generation))
                        break;
                    if (Handovers.OnSnapshotReceived(session.NetId, hSnap, logicNowMs, out uint nextLeaderNetId, out VesselHandoverSnapshotMsg fwd))
                    {
                        // The same snapshot is forwarded to the next leader.
                        hSnap.Moorings = FilterStoredMoorings(hSnap.Moorings);
                        ApplyHandoverSnapshotToDb(hSnap);
                        if (_sessionsByNetId.TryGetValue(nextLeaderNetId, out WorldClientSession leaderSess))
                        {
                            if (ModApi != null)
                            {
                                SendModBaselines(leaderSess, ModApi.BuildVesselScopeBaselines(
                                    ModBaselineReason.VesselHandover,
                                    leaderSess.ModApis,
                                    new[] { hSnap.BoatIndex },
                                    0.0,
                                    0.0), PeerExt.InteractiveChannel);
                            }
                            SendHandoverSnapshot(leaderSess, fwd, logicNowMs);
                        }
                    }
                    break;

                case VesselHandoverCommitMsg hCommit:
                    if (Handovers.OnCommitReceived(session.NetId, hCommit, out PendingHandover committed) &&
                        Clusterer.CurrentBubbles.TryGetValue(committed.NewBubbleId, out ActiveBubble cBubble))
                    {
                        for (int i = 0; i < cBubble.MemberNetIds.Count; i++)
                        {
                            if (_sessionsByNetId.TryGetValue(cBubble.MemberNetIds[i], out WorldClientSession mSess))
                                _transport.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, hCommit);
                        }
                    }
                    break;

                case MarketQueryMsg mq:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    MarketSnapshotMsg mSnap = Economy.QueryMarket(mq);
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, mSnap);
                    break;

                case PlayerStateMsg pState:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    if (!IsFinite(pState.Pos) || !IsFinite(pState.Rot) || !IsFinite(pState.Vel))
                        break;
                    // A late boat-local pose must neither reattach a player nor reach peers.
                    if (pState.Frame == CoordFrame.Boat &&
                        (!Database.TryGetVesselByBoatIndex(pState.BoatIndex, out var support) || support.IsStored))
                        break;
                    pState.NetId = session.NetId;
                    UpdatePlayerPoseFromState(session, pState);
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, pState);
                    break;

                case BeltStateMsg beltState:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    beltState.NetId = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, beltState);
                    break;

                case PlayerSoundMsg pSound:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    pSound.ActorNetId = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, pSound);
                    break;

                case ChartCursorMsg chartCursor:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    if (!IsFinite(chartCursor.X) || !IsFinite(chartCursor.Y) ||
                        !IsFinite(chartCursor.StartX) || !IsFinite(chartCursor.StartY))
                        break;
                    chartCursor.ActorNetId = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, chartCursor);
                    break;

                case CrewNoteMsg crewNote:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    crewNote.Actor = session.NetId;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, method, crewNote);
                    break;

                case ShopRequestMsg shopReq:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    HandleShopRequest(session, shopReq, wallNowMs);
                    break;

                case AvatarChangeMsg avatarChange:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    string bundle = avatarChange.BundleFile ?? "";
                    if (bundle.Length > BubbleWire.MaxAvatarChars) bundle = "npc:auto";
                    avatarChange.BundleFile = bundle;
                    avatarChange.NetId = session.NetId;
                    if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord avatarPr))
                        avatarPr.Avatar = bundle;
                    BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, avatarChange);
                    break;

                case HouseDoorMsg houseDoor:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        _houseDoorStates[houseDoor.Door] = houseDoor.Open;
                        BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, houseDoor);
                    }
                    break;

                case ShopTakenMsg shopTaken:
                    if (session.Stage == PeerJoinStage.Playing && IsFinite(shopTaken.Pos))
                    {
                        shopTaken.RemainingMs = ShopTakenMsg.RespawnMs;
                        RecordRecentShopTaken(shopTaken, logicNowMs);
                        BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, shopTaken);
                    }
                    break;

                case ForageTakenMsg forageTaken:
                    if (session.Stage == PeerJoinStage.Playing && IsFinite(forageTaken.Cooldown))
                    {
                        double nowHours = ModStateStore.TotalGameHours(Database.GameDay, Database.TimeOfDay);
                        if ((forageTaken.Cooldown > 0f || forageTaken.Cooldown <= -10f) &&
                            (_forageRespawnHours.Count < 8192 || _forageRespawnHours.ContainsKey(forageTaken.Spawner)))
                            _forageRespawnHours[forageTaken.Spawner] = forageTaken.Cooldown <= -10f
                                ? double.PositiveInfinity
                                : nowHours + forageTaken.Cooldown;
                        BroadcastWithinBubble(session, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, forageTaken);
                    }
                    break;

                case BoatPurchaseMsg boatPurchase:
                    if (session.Stage == PeerJoinStage.Playing &&
                        boatPurchase.Owned &&
                        boatPurchase.SceneIndex > 0 &&
                        boatPurchase.SceneIndex < WorldDatabase.FirstClonedBoatIndex &&
                        !WorldPortCatalog.IsHouseSceneIndex((ushort)boatPurchase.SceneIndex))
                    {
                        if (ClaimPurchasedBoatIfTracked(session.PlayerId, (ushort)boatPurchase.SceneIndex, wallNowMs) != null)
                        {
                            StepClustering(logicNowMs, forceRun: true);
                            foreach (var other in _sessionsById.Values)
                            {
                                if (other.SessionId != session.SessionId && other.Stage == PeerJoinStage.Playing)
                                    _transport.SendToPeer(other.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, boatPurchase);
                            }
                            BroadcastCrewRosterToAllPlaying();
                        }
                    }
                    break;

                case MoneyOfferMsg offer:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    offer.FromNetId = session.NetId;
                    if (offer.ToNetId != 0 && offer.ToNetId != session.NetId &&
                        _sessionsByNetId.TryGetValue(offer.ToNetId, out WorldClientSession offerTarget) &&
                        offerTarget.Stage == PeerJoinStage.Playing &&
                        offerTarget.Routing.BubbleId == session.Routing.BubbleId)
                    {
                        _transport.SendToPeer(offerTarget.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, offer);
                    }
                    break;

                case MoneyTransferMsg xfer:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    xfer.FromNetId = session.NetId;
                    xfer.Returned = false;
                    if (xfer.Amount > 0 && xfer.Currency < 4 && xfer.ToNetId != 0 && xfer.ToNetId != session.NetId &&
                        _sessionsByNetId.TryGetValue(xfer.ToNetId, out WorldClientSession rxSess) &&
                        rxSess.Stage == PeerJoinStage.Playing)
                    {
                        OperationReceiptMsg rec = Economy.TransferWallet(session.PlayerId, rxSess.PlayerId, Guid.NewGuid(), xfer.Currency, xfer.Amount, wallNowMs);
                        if (rec.Status == (byte)OperationReceiptStatus.Applied)
                        {
                            _transport.SendToPeer(rxSess.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, xfer);
                            BroadcastWalletStateToCrew(session.PlayerId);
                            BroadcastWalletStateToCrew(rxSess.PlayerId);
                            break;
                        }
                    }
                    xfer.Returned = true;
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, xfer);
                    break;

                case WalletDeltaMsg wDelta:
                {
                    if (session.Stage != PeerJoinStage.Playing || wDelta.Delta == null)
                        break;
                    bool deltaShared = (wDelta.Seq & 0x80000000u) != 0u;
                    uint rawSeq = wDelta.Seq & 0x7FFFFFFFu;
                    if (rawSeq == 0u || rawSeq <= session.LastWalletDeltaSeq)
                        break;
                    session.LastWalletDeltaSeq = rawSeq;
                    bool anyRejected = false;
                    int deltaCount = Math.Min(4, wDelta.Delta.Length);
                    for (int c = 0; c < deltaCount; c++)
                    {
                        if (wDelta.Delta[c] == 0) continue;
                        Guid reqGuid = BuildDeterministicWalletGuid(session.PlayerId, session.SubscriptionId, rawSeq, c);
                        OperationReceiptMsg rec = Economy.ApplyWalletDeltaExplicit(session.PlayerId, reqGuid, c, wDelta.Delta[c], deltaShared, wallNowMs);
                        if (rec.Status == (byte)OperationReceiptStatus.Rejected)
                            anyRejected = true;
                    }
                    bool activeShared = Economy.IsPlayerUsingSharedWallet(session.PlayerId);
                    bool modeMismatch = deltaShared != activeShared;
                    BroadcastWalletStateToCrew(session.PlayerId, excludeSessionId: (anyRejected || modeMismatch) ? 0u : session.SessionId);
                    if (activeShared && !deltaShared) SendCrewRosterToSession(session);
                    break;
                }

                case DiceRequestMsg diceReq:
                    if (session.Stage != PeerJoinStage.Playing) break;
                    HandleDiceRequest(session, diceReq, wallNowMs);
                    break;

                case TimeSyncMsg tSync:
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new TimeSyncMsg
                    {
                        IsReply = true,
                        ClientSendTick = tSync.ClientSendTick,
                        ServerTick = CurrentLogicMs(),
                    });
                    break;

                case WorldAdminEnvelopeMsg adminReq:
                    HandleAdminEnvelope(session, adminReq);
                    break;

                case ModPacketReliableMsg modRel:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble relBubble);
                        ModRouter?.RouteReliablePacket(session, session.ModApis, relBubble, _sessionsByNetId, s => s.ModApis, modRel, logicNowMs);
                    }
                    break;

                case ModPacketUnreliableMsg modUnrel:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble unrelBubble);
                        ModRouter?.RouteUnreliablePacket(session, session.ModApis, unrelBubble, _sessionsByNetId, s => s.ModApis, modUnrel, logicNowMs);
                    }
                    break;

                case ModStateWriteMsg modWrite:
                    if (session.Stage == PeerJoinStage.Playing)
                        HandleModStateWrite(session, modWrite, logicNowMs, wallNowMs);
                    break;

                case ModStreamChunkMsg modStream:
                    if (session.Stage == PeerJoinStage.Playing)
                    {
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble streamBubble);
                        ModRouter?.RouteStreamChunk(session, session.ModApis, streamBubble, _sessionsByNetId, s => s.ModApis, modStream, logicNowMs);
                    }
                    break;

                case SleepPresenceMsg sleepPres:
                    if (session.Stage == PeerJoinStage.Playing && sleepPres != null)
                    {
                        byte incomingFlags = sleepPres.Flags;
                        if (logicNowMs < _sleepWarpCooldownUntilLogicMs)
                            incomingFlags &= unchecked((byte)~(SleepPresenceMsg.InBed | SleepPresenceMsg.Wants));
                        session.SleepPresenceFlags = incomingFlags;
                        session.LastSleepPresenceMs = logicNowMs;
                        UpdateServerSleepState(logicNowMs, out _, out _, out _, out _, out bool sleepChanged);
                        if (sleepChanged)
                            BroadcastWorldClockState(logicNowMs);
                    }
                    break;

                case SleepRequestMsg sleepReq:
                    HandleOnsenSleepRequest(session, sleepReq);
                    break;

                case RecoverVesselRequestMsg recReq:
                    HandleRecoverVesselRequest(session, recReq, logicNowMs);
                    break;

#if !THUNDERSTORE
                case ModFileRequestMsg modFileReq:
                    if (session.Stage == PeerJoinStage.CheckingMods)
                        ModSharing?.OnFileRequest(session, modFileReq, _transport, logicNowMs, _draining);
                    break;

                case ModSyncResultMsg modSyncRes:
                    HandleModSyncResult(session, modSyncRes, logicNowMs, wallNowMs);
                    break;
#endif

                case DisconnectMsg _:
                    OnPeerDisconnected(session.SessionId, "client-disconnect");
                    break;
            }
        }

        private void BroadcastWithinBubble(WorldClientSession sender, byte channel, DeliveryMethod method, INetMessage msg)
        {
            if (sender.Stage != PeerJoinStage.Playing) return;
            if (!Clusterer.CurrentBubbles.TryGetValue(sender.Routing.BubbleId, out ActiveBubble bubble)) return;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint target = bubble.MemberNetIds[i];
                if (target == sender.NetId) continue;
                if (_sessionsByNetId.TryGetValue(target, out WorldClientSession mSess) && mSess.Stage == PeerJoinStage.Playing)
                    _transport.SendToPeer(mSess.SessionId, channel, method, msg);
            }
        }

        private static ModFeatures RequiredModFeatureForPacket(MsgType type)
        {
            switch (type)
            {
                case MsgType.VittlesPourRequest:
                case MsgType.VittlesAction:
                    return ModFeatures.VittlesSoup;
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
            uint prevId = ModCompat.PrimaryEconomyNetId;
            uint nextId = 0u;
            int bestRank = -1;
            foreach (var sess in _sessionsByNetId.Values)
            {
                if (sess.Stage != PeerJoinStage.Playing || !sess.Routing.IsBubbleLeader || sess.NetId == 0u)
                    continue;
                int rank = 0;
                if ((sess.ModFeatures & (ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets)) != 0) rank += 2;
                if ((sess.ModFeatures & ModFeatures.EconomicEvents) != 0) rank++;
                if (rank > bestRank || (rank == bestRank &&
                    (sess.NetId == prevId || (nextId != prevId && sess.NetId < nextId))))
                {
                    nextId = sess.NetId;
                    bestRank = rank;
                }
            }
            if (nextId == prevId) return;

            ModCompat.SetPrimaryEconomyLeader(nextId);
            if (prevId != 0u && _sessionsByNetId.TryGetValue(prevId, out WorldClientSession oldEco) &&
                oldEco.Stage == PeerJoinStage.Playing)
            {
                SendEconomyAuthorityToSession(oldEco);
                var baseline = ModCompat.BuildBaselineMessages(oldEco.ModFeatures & ModFeatures.EconomicEvents);
                foreach (var item in baseline)
                    _transport.SendToPeer(oldEco.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, item.Message);
            }
            if (nextId != 0u && _sessionsByNetId.TryGetValue(nextId, out WorldClientSession newEco) &&
                newEco.Stage == PeerJoinStage.Playing)
            {
                const ModFeatures economyFeatures = ModFeatures.SharedMarkets | ModFeatures.BetterTradeBook |
                    ModFeatures.VirtualCrewTrade | ModFeatures.EconomyOverhaul | ModFeatures.EconomicEvents;
                var baselines = ModCompat.BuildBaselineMessages(newEco.ModFeatures & economyFeatures);
                foreach (var baseline in baselines)
                    _transport.SendToPeer(newEco.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, baseline.Message);
                SendEconomyAuthorityToSession(newEco);
            }
        }

        private void SendEconomyAuthorityToSession(WorldClientSession session)
        {
            if (session == null || session.Stage != PeerJoinStage.Playing) return;
            bool isAuthority = ModCompat != null && session.NetId != 0u && ModCompat.PrimaryEconomyNetId == session.NetId;
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.EconomyAuthority,
                Payload = new[] { (byte)(isAuthority ? 1 : 0) },
            });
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
                IsBubbleLeader = bubble != null && bubble.LeaderNetId == session.NetId && session.Routing.IsBubbleLeader,
                IsPlaying = session.Stage == PeerJoinStage.Playing,
                ModFeatures = session.ModFeatures,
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

        private void EnqueueCatchUp(WorldClientSession session, byte channel, INetMessage msg)
        {
            if (session.CatchUpQueue.Count >= Math.Max(64, Config.CatchUpMaxPendingDeltas))
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.SessionLocked, "Catch-up queue overflow.");
                OnPeerDisconnected(session.SessionId, "catchup-overflow");
                return;
            }
            session.CatchUpQueue.Enqueue(new KeyValuePair<byte, INetMessage>(channel, msg));
        }

    }
}
