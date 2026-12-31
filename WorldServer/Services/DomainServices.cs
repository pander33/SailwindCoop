using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    /// <summary>
    /// Domain service owning bubble clustering, spatial queries, checkpoints, gameplay notices, and vessel handovers.
    /// </summary>
    public sealed class BubbleDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public BubbleDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.BubbleCheckpoint, (in PacketDispatchContext ctx) =>
                _host.HandleBubbleCheckpointExternal(ctx.Session, (BubbleCheckpointMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.GameplayNotice, (in PacketDispatchContext ctx) =>
                HandleGameplayNotice(ctx.Session, (GameplayNoticeMsg)ctx.Message));
            dispatcher.RegisterDecoded(MsgType.VesselHandoverSnapshot, (in PacketDispatchContext ctx) =>
                HandleVesselHandoverSnapshot(ctx.Session, (VesselHandoverSnapshotMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.VesselHandoverCommit, (in PacketDispatchContext ctx) =>
                HandleVesselHandoverCommit(ctx.Session, (VesselHandoverCommitMsg)ctx.Message));
        }

        private void HandleGameplayNotice(WorldClientSession session, GameplayNoticeMsg notice)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !session.Routing.IsBubbleLeader ||
                session.Routing.BubbleId == 0u)
                return;

            string detail = notice.Detail ?? "";
            if (detail.Length > 256) detail = detail.Substring(0, 256);
            notice.Detail = detail;
            if (notice.ActorNetId != 0u &&
                notice.ActorNetId != session.NetId &&
                _host.SessionsByNetIdInternal.TryGetValue(notice.ActorNetId, out WorldClientSession noticeTarget) &&
                noticeTarget.Stage == PeerJoinStage.Playing &&
                noticeTarget.Routing.BubbleId == session.Routing.BubbleId)
            {
                _host.TransportInternal.SendToPeer(noticeTarget.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
            }
            else if (notice.ActorNetId == 0u &&
                     notice.Kind == GameplayNoticeKind.BoatAlarm &&
                     _host.Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble alarmBubble))
            {
                for (int i = 0; i < alarmBubble.MemberNetIds.Count; i++)
                {
                    uint memberNetId = alarmBubble.MemberNetIds[i];
                    if (memberNetId == 0u || memberNetId == session.NetId) continue;
                    if (_host.SessionsByNetIdInternal.TryGetValue(memberNetId, out WorldClientSession alarmTarget) &&
                        alarmTarget.Stage == PeerJoinStage.Playing &&
                        alarmTarget.Routing.BubbleId == alarmBubble.BubbleId)
                    {
                        _host.TransportInternal.SendToPeer(alarmTarget.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, notice);
                    }
                }
            }
        }

        private void HandleVesselHandoverSnapshot(WorldClientSession session, VesselHandoverSnapshotMsg hSnap, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing ||
                !_host.Database.TryGetVesselByBoatIndex(hSnap.BoatIndex, out var sourceVessel) || sourceVessel.IsStored ||
                (hSnap.Generation != 0 && sourceVessel.Generation != 0 && hSnap.Generation != sourceVessel.Generation) ||
                (_host.RequiresScopedAuthorityV1 && (!session.ScopedGrantSent || hSnap.Generation != sourceVessel.Generation)))
                return;
            if (_host.Handovers.OnSnapshotReceived(session.NetId, hSnap, logicNowMs, out uint nextLeaderNetId, out VesselHandoverSnapshotMsg fwd))
            {
                hSnap.Moorings = _host.FilterUnavailableMooringsExternal(hSnap.Moorings);
                if (!_host.Handovers.TryGetActive(hSnap.BoatIndex, out var pending)) return;
                if (!_host.ApplyHandoverSnapshotToDbExternal(hSnap, session.NetId, commit: false))
                {
                    if (pending.ScopedContinuingSource.HasValue)
                    {
                        pending.Stage = HandoverStage.FreezeSent;
                        pending.OfferedSnapshot = null;
                        return;
                    }
                    pending.Stage = HandoverStage.FailedOver;
                    fwd = pending.OfferedSnapshot = HandoverCoordinator.SynthesizeFromDatabase(pending, _host.Database);
                }
                else
                {
                    // A canonical write between offer and commit invalidates this
                    // view regardless of which producer's clock the offer used.
                    pending.CheckpointTickAtOffer = sourceVessel.LastCheckpointTick;
                }
                if (_host.SessionsByNetIdInternal.TryGetValue(nextLeaderNetId, out WorldClientSession leaderSess))
                {
                    if (_host.ModApi != null)
                    {
                        _host.SendModBaselinesExternal(leaderSess, _host.ModApi.BuildVesselScopeBaselines(
                            ModBaselineReason.VesselHandover,
                            leaderSess.ModApis,
                            new[] { hSnap.BoatIndex },
                            0.0,
                            0.0), PeerExt.InteractiveChannel);
                    }
                    _host.SendHandoverSnapshotExternal(leaderSess, fwd, logicNowMs);
                }
            }
        }

        private void HandleVesselHandoverCommit(WorldClientSession session, VesselHandoverCommitMsg hCommit)
        {
            if (_host.RequiresScopedAuthorityV1 || session.Stage != PeerJoinStage.Playing ||
                !_host.Handovers.TryGetActive(hCommit.BoatIndex, out var pending) ||
                pending.OfferedSnapshot == null || pending.HandoverId != hCommit.HandoverId ||
                pending.NewLeaderNetId != session.NetId || pending.NewEpoch != hCommit.NewEpoch ||
                !_host.Database.TryGetVesselByBoatIndex(hCommit.BoatIndex, out var vessel) ||
                vessel.IsStored || vessel.VesselId != pending.VesselId ||
                (pending.OfferedSnapshot.Generation != 0 && vessel.Generation != pending.OfferedSnapshot.Generation) ||
                vessel.AssignedBubbleId != pending.NewBubbleId ||
                session.Routing.BubbleId != pending.NewBubbleId || session.Routing.BubbleEpoch != pending.NewEpoch ||
                !_host.Clusterer.CurrentBubbles.TryGetValue(pending.NewBubbleId, out ActiveBubble cBubble) ||
                cBubble.BubbleEpoch != pending.NewEpoch || cBubble.LeaderNetId != session.NetId ||
                !cBubble.SimulatedBoatIndices.Contains(hCommit.BoatIndex)) return;
            // Validate and install before giving up the barrier. A failed
            // application is not a commit; require a fresh canonical offer/ID.
            if (pending.Stage == HandoverStage.SnapshotForwarded &&
                (pending.CheckpointTickAtOffer != vessel.LastCheckpointTick ||
                 !_host.ApplyHandoverSnapshotToDbExternal(pending.OfferedSnapshot, pending.OldLeaderNetId, commit: true)))
            {
                _host.Handovers.BeginHandover(vessel.BoatIndex, vessel.VesselId, pending.NewBubbleId, pending.NewEpoch,
                    0u, pending.NewLeaderNetId, _host.CurrentLogicMsExternal());
                return;
            }
            if (_host.Handovers.OnCommitReceived(session.NetId, hCommit, out _))
            {
                for (int i = 0; i < cBubble.MemberNetIds.Count; i++)
                {
                    if (_host.SessionsByNetIdInternal.TryGetValue(cBubble.MemberNetIds[i], out WorldClientSession mSess))
                        _host.TransportInternal.SendToPeer(mSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, hCommit);
                }
                _host.BroadcastDeckFenceState(cBubble, vessel.BoatIndex, vessel.Generation, fenced: false);
                _host.FlushCommittedBeltWithdrawals(cBubble, pending, vessel);
            }
        }

        public int ActiveBubbleCount => _host.ActiveBubbleCount;

        public ClusterStepResult ForceRecluster()
        {
            _host.Scheduler.AssertServerThread(nameof(ForceRecluster));
            return _host.StepClustering(_host.CurrentLogicMsExternal(), forceRun: true);
        }
    }

    /// <summary>
    /// Domain service owning player moderation (kick/ban/unban/whitelist/op) and admin envelopes.
    /// </summary>
    public sealed class ModerationDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public ModerationDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.WorldAdminEnvelope, (in PacketDispatchContext ctx) =>
            {
                var message = (WorldAdminEnvelopeMsg)ctx.Message;
                if(AdminPlayerMoveControl.IsSubtype(message.SubType)){
                    if(ctx.Method==DeliveryMethod.ReliableOrdered&& (ctx.Channel==PeerExt.InteractiveChannel||ctx.Channel==PeerExt.MarketChannel))
                        _host.HandleAdminPlayerMoveControl(ctx.Session,message,ctx.Channel);
                    return;
                }
                if(AdminDeckTeleportWire.IsSubtype(message.SubType)){
                    if(message.SubType==AdminDeckTeleportWire.DrainSubtype&&ctx.Method==DeliveryMethod.ReliableOrdered&&
                        (ctx.Channel==PeerExt.InteractiveChannel||ctx.Channel==PeerExt.MarketChannel))
                        _host.HandleDeckTeleportDrain(ctx.Session,message,ctx.Channel);
                    if(message.SubType==AdminDeckTeleportWire.AckSubtype&&ctx.Method==DeliveryMethod.ReliableOrdered&&ctx.Channel==PeerExt.InteractiveChannel)
                        _host.HandleDeckTeleportAck(ctx.Session,message);
                    return;
                }
                if(AdminPlayerTeleportWire.IsSubtype(message.SubType)){
                    if(message.SubType==AdminPlayerTeleportWire.AckSubtype&&ctx.Method==DeliveryMethod.ReliableOrdered&&ctx.Channel==PeerExt.InteractiveChannel)
                        _host.HandleDirectTeleportAck(ctx.Session,message);
                    return;
                }
                if (message.SubType==AdminSupportWire.Subtype)
                {
                    if (ctx.Method==DeliveryMethod.ReliableOrdered && ctx.Channel==PeerExt.InteractiveChannel)
                        _host.HandleAdminSupportPeer(ctx.Session,message);
                    return;
                }
                if (message.SubType == SupportReportWire.Subtype)
                {
                    if (ctx.Method == DeliveryMethod.ReliableOrdered &&
                        (ctx.Channel == PeerExt.FileTransferChannel || ctx.Channel == PeerExt.InteractiveChannel))
                        _host.HandleSupportReport(ctx.Session, message);
                    return;
                }
                if (message.SubType==AdminQuarantineWire.ProjectionSubtype) return; // Server-to-client only, never raw admin.
                if(message.SubType==AdminFreeBodyFlightWire.SupportSubtype)
                {
                    if(ctx.Method==DeliveryMethod.ReliableOrdered&&ctx.Channel==PeerExt.InteractiveChannel)
                        _host.AuthorizeFreeBodySupport(ctx.Session,message);
                    return;
                }
                if(message.SubType==AdminBodyFlightWire.MarketFence||message.SubType==AdminBodyFlightWire.ReleaseRequest||message.SubType==AdminBodyFlightWire.Released||message.SubType==AdminBodyFlightWire.ReturnNotice)
                {
                    if(ctx.Method==DeliveryMethod.ReliableOrdered&&(message.SubType==AdminBodyFlightWire.MarketFence&&ctx.Channel==PeerExt.MarketChannel||
                        message.SubType==AdminBodyFlightWire.ReleaseRequest&&ctx.Channel==PeerExt.InteractiveChannel))_host.AuthorizeBodyControl(ctx.Session,message);
                    return;
                }
                if (message.SubType == ItemTemplateWire.Subtype)
                {
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.InteractiveChannel)
                        _host.HandleItemTemplates(ctx.Session, message);
                    return;
                }
                if (AdminWorkbenchWire.IsSubtype(message.SubType))
                {
                    if (message.SubType == AdminWorkbenchWire.RequestSubtype && ctx.Method == DeliveryMethod.ReliableOrdered &&
                        ctx.Channel == PeerExt.InteractiveChannel)
                        _host.HandleAdminWorkbenchRequest(ctx.Session, message);
                    return; // Never route either workbench direction to legacy token-based commands.
                }
                if (AtomicBoundMissionTransport.IsOurSubtype(message.SubType))
                {
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.MarketChannel)
                        _host.HandleAtomicBoundMissionEnvelope(ctx.Session, message, ctx.WallNowMs);
                    return;
                }
                if (message.SubType == DeckChartWire.Subtype) { if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.MarketChannel) _host.HandleDeckChart(ctx.Session, message); return; }
                if (message.SubType >= NativeWaterCommitWire.IntentSubtype && message.SubType <= NativeWaterCommitWire.DetachedSubtype)
                {
                    // NWR3 orders requests, proposals and both ACKs with item custody.
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.InteractiveChannel)
                        _host.HandleNativeWater(ctx.Session, message);
                    return;
                }
                if (message.SubType == ShipyardOrderWire.RequestSubtype)
                {
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.MarketChannel)
                        _host.HandleNativeShipyard(ctx.Session, message, ctx.WallNowMs);
                    return;
                }
                if (message.SubType == ShipyardOrderWire.ReplySubtype) return;
                if (message.SubType == (ushort)WorldAdminSubType.NativeShelfCheckoutIntentV1)
                {
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.MarketChannel)
                        _host.HandleNativeShelfCheckout(ctx.Session, message, ctx.WallNowMs, ctx.LogicNowMs);
                    return;
                }
                if (message.SubType == (ushort)WorldAdminSubType.NativeShelfCheckoutResultV1 ||
                    message.SubType == (ushort)WorldAdminSubType.NativeShelfCheckoutStockV1) return;
                if (message.SubType == (ushort)WorldAdminSubType.CanonicalMissionAcceptV1)
                {
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.InteractiveChannel)
                        _host.HandleCanonicalMissionAccept(ctx.Session, message, ctx.WallNowMs);
                    return;
                }
                if (message.SubType == (ushort)WorldAdminSubType.NativeOnsenPurchaseV1)
                {
                    // Purchases and preceding wallet deltas share reliable market ordering.
                    if (ctx.Method == DeliveryMethod.ReliableOrdered && ctx.Channel == PeerExt.MarketChannel)
                        _host.HandleNativeOnsenPurchase(ctx.Session, message, ctx.WallNowMs);
                    return;
                }
                if (message.SubType != (ushort)WorldAdminSubType.CanonicalMissionAcceptResultV1 &&
                    message.SubType != (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1)
                    _host.HandleAdminEnvelopeExternal(ctx.Session, message);
            });
        }

        public void KickPeer(uint netId, string reason)
        {
            _host.Scheduler.AssertServerThread(nameof(KickPeer));
            _host.KickPeerExternal(netId, reason);
        }

        public void BanPlayer(Guid playerId, string reason)
        {
            _host.Scheduler.AssertServerThread(nameof(BanPlayer));
            _host.BanPlayerExternal(playerId, reason);
        }

        private static readonly HashSet<string> AllowedModerationCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "kick", "ban", "unban", "banlist", "whitelist", "op", "deop", "players", "status",
        };

        public string ExecuteModerationCommand(string commandLine)
        {
            _host.Scheduler.AssertServerThread(nameof(ExecuteModerationCommand));
            string trimmed = (commandLine ?? "").Trim();
            if (trimmed.Length == 0)
                throw new ArgumentException("Command line must not be empty.", nameof(commandLine));
            int spaceIdx = trimmed.IndexOfAny(new[] { ' ', '\t' });
            string verb = spaceIdx > 0 ? trimmed.Substring(0, spaceIdx) : trimmed;
            if (!AllowedModerationCommands.Contains(verb))
                throw new UnauthorizedAccessException("Moderation permission cannot execute non-moderation command '" + verb + "'.");
            return _host.ExecuteAdminCommand(trimmed);
        }
    }

    /// <summary>
    /// Domain service owning peer authentication, join handshake, template/catch-up flow, and session lifecycle packets.
    /// </summary>
    public sealed class AuthAndJoinService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public AuthAndJoinService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.HelloExt, (in PacketDispatchContext ctx) =>
                _host.HandleHelloExtExternal(ctx.Session, (HelloExtMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.SecureStart, (in PacketDispatchContext ctx) =>
                _host.HandleSecureStart(ctx.Session, (SecureStartMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.SpawnSelect, (in PacketDispatchContext ctx) =>
                _host.HandleSpawnSelectExternal(ctx.Session, (SpawnSelectMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.ClientBootstrapReady, (in PacketDispatchContext ctx) =>
                _host.HandleClientBootstrapReadyExternal(ctx.Session, (ClientBootstrapReadyMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.TemplateRequest, (in PacketDispatchContext ctx) =>
                HandleTemplateRequest(ctx.Session, (TemplateRequestMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.CatchUpAck, (in PacketDispatchContext ctx) =>
                HandleCatchUpAck(ctx.Session, (CatchUpAckMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.TimeSync, (in PacketDispatchContext ctx) =>
                HandleTimeSync(ctx.Session, (TimeSyncMsg)ctx.Message, ctx.LogicNowMs));
#if !THUNDERSTORE
            dispatcher.RegisterDecoded(MsgType.ModFileRequest, (in PacketDispatchContext ctx) =>
                HandleModFileRequest(ctx.Session, (ModFileRequestMsg)ctx.Message, ctx.LogicNowMs));
#endif
            dispatcher.RegisterDecoded(MsgType.ModSyncResult, (in PacketDispatchContext ctx) =>
                _host.HandleModSyncResultExternal(ctx.Session, (ModSyncResultMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs));
            dispatcher.RegisterDecoded(MsgType.Disconnect, (in PacketDispatchContext ctx) =>
                _host.OnPeerDisconnected(ctx.Session.SessionId, "client-disconnect"));
        }

        private void HandleTemplateRequest(WorldClientSession session, TemplateRequestMsg treq, long logicNowMs, long wallNowMs)
        {
            if (session.Stage != PeerJoinStage.Handshaked && session.Stage != PeerJoinStage.StreamingTemplate)
                return;
            if (!string.IsNullOrEmpty(treq.TemplateSha256) &&
                string.Equals(treq.TemplateSha256, _host.Checkpoints.TemplateSha256, StringComparison.OrdinalIgnoreCase))
            {
                if (treq.ResumeChunkIndex < 0)
                {
                    session.TemplateTransferActive = false;
                    _host.GateSpawnOrBeginBootstrapExternal(session, logicNowMs, wallNowMs);
                }
                else
                {
                    int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, _host.Config.TemplateChunkBytes));
                    int totalChunks = Math.Max(1, (_host.Checkpoints.TemplateBytes.Length + chunkSize - 1) / chunkSize);
                    if (treq.ResumeChunkIndex >= totalChunks)
                    {
                        _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                        {
                            Ok = false,
                            TemplateSha256 = _host.Checkpoints.TemplateSha256,
                            Error = "Invalid template chunk index.",
                        });
                        return;
                    }
                    session.Stage = PeerJoinStage.StreamingTemplate;
                    session.TemplateTransferActive = true;
                    session.TemplateNextChunkIndex = treq.ResumeChunkIndex;
                    session.TemplateStartedMs = logicNowMs;
                }
            }
            else
            {
                _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                {
                    Ok = false,
                    TemplateSha256 = _host.Checkpoints.TemplateSha256,
                    Error = "Template hash mismatch.",
                });
            }
        }

        private void HandleCatchUpAck(WorldClientSession session, CatchUpAckMsg ack, long logicNowMs)
        {
            if (_host.RequiresScopedAuthorityV1 || session.Stage != PeerJoinStage.WaitingCatchUpAck ||
                ack.SubscriptionId != session.SubscriptionId ||
                ack.LastSeq < session.CatchUpBarrierMaxSeq)
                return;

            _host.CompleteJoinAdmission(session, logicNowMs);
        }

        private void HandleTimeSync(WorldClientSession session, TimeSyncMsg tSync, long logicNowMs)
        {
            if (!tSync.IsReply && session.Stage == PeerJoinStage.Playing)
                session.LeaderLink.RecordHeartbeat(logicNowMs);
            _host.TransportInternal.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new TimeSyncMsg
            {
                IsReply = true,
                ClientSendTick = tSync.ClientSendTick,
                ServerTick = _host.CurrentLogicMsExternal(),
            });
        }

#if !THUNDERSTORE
        private void HandleModFileRequest(WorldClientSession session, ModFileRequestMsg modFileReq, long logicNowMs)
        {
            if (session.Stage == PeerJoinStage.CheckingMods)
                _host.ModSharing?.OnFileRequest(session, modFileReq, _host.TransportInternal, logicNowMs, _host.IsDraining);
        }
#endif

        public int ConnectedPeerCount => _host.Sessions.ConnectedCount;
        public int PlayingCount => _host.Sessions.PlayingCount;

        public bool TryGetSessionByNetId(uint netId, out WorldClientSession session)
            => _host.Sessions.TryGetByNetId(netId, out session);

        public bool TryGetSessionByPlayerId(Guid playerId, out WorldClientSession session)
            => _host.Sessions.TryGetByPlayerId(playerId, out session);

        public bool IsAdmin(Guid playerId, string pubKeyHex = "")
            => _host.Identity.IsAdmin(playerId, pubKeyHex);

        public bool IsBanned(Guid playerId, string pubKeyHex = "")
            => _host.Identity.IsBanned(playerId, pubKeyHex);
    }

    /// <summary>
    /// Domain service owning third-party ModApi packet routing and durable mod state writes.
    /// </summary>
    public sealed class ModPlatformDomainService : IServerPacketRegistrar
    {
        private readonly WorldServerHost _host;

        public ModPlatformDomainService(WorldServerHost host)
        {
            _host = host ?? throw new ArgumentNullException(nameof(host));
        }

        public void RegisterHandlers(PacketDispatcher dispatcher)
        {
            if (dispatcher == null) return;
            dispatcher.RegisterDecoded(MsgType.ModPacketReliable, HandleModPacketReliable);
            dispatcher.RegisterDecoded(MsgType.ModPacketUnreliable, (in PacketDispatchContext ctx) =>
                HandleModPacketUnreliable(ctx.Session, (ModPacketUnreliableMsg)ctx.Message, ctx.LogicNowMs));
            dispatcher.RegisterDecoded(MsgType.ModStateWrite, (in PacketDispatchContext ctx) =>
                _host.HandleModStateWriteExternal(ctx.Session, (ModStateWriteMsg)ctx.Message, ctx.LogicNowMs, ctx.WallNowMs, ctx.RawPayload.Count));
            dispatcher.RegisterDecoded(MsgType.ModStreamChunk, (in PacketDispatchContext ctx) =>
                HandleModStreamChunk(ctx.Session, (ModStreamChunkMsg)ctx.Message, ctx.LogicNowMs));
        }

        // Only the transaction request has an exact lane contract. Keep other Mod API routes
        // on their existing behavior and enforce this before the authoritative router/writer.
        internal static bool MatchesReliableModIngressLane(WorldClientSession session, uint mod, ushort messageId, byte channel, DeliveryMethod method) =>
            (mod != ScopedPageMirrorWire.ModId && mod != SealCrateWire.ModId && mod != SwapLureWire.ModId && (messageId != ModWorldOperationWire.RequestId || !session.ReservesWorldOperation(mod, messageId))) ||
            (channel == PeerExt.InteractiveChannel && method == DeliveryMethod.ReliableOrdered);

        private void HandleModPacketReliable(in PacketDispatchContext ctx)
        {
            var session = ctx.Session;
            var modRel = (ModPacketReliableMsg)ctx.Message;
            if (session.Stage != PeerJoinStage.Playing ||
                !MatchesReliableModIngressLane(session, modRel.ModId, modRel.MessageId, ctx.Channel, ctx.Method)) return;
            _host.Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble relBubble);
            _host.ModRouter?.RouteReliablePacket(session, session.ModApis, relBubble, _host.SessionsByNetIdInternal, s => s.ModApis, modRel, ctx.LogicNowMs);
        }

        private void HandleModPacketUnreliable(WorldClientSession session, ModPacketUnreliableMsg modUnrel, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            _host.Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble unrelBubble);
            _host.ModRouter?.RouteUnreliablePacket(session, session.ModApis, unrelBubble, _host.SessionsByNetIdInternal, s => s.ModApis, modUnrel, logicNowMs);
        }

        private void HandleModStreamChunk(WorldClientSession session, ModStreamChunkMsg modStream, long logicNowMs)
        {
            if (session.Stage != PeerJoinStage.Playing) return;
            _host.Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble streamBubble);
            _host.ModRouter?.RouteStreamChunk(session, session.ModApis, streamBubble, _host.SessionsByNetIdInternal, s => s.ModApis, modStream, logicNowMs);
        }
    }
}
