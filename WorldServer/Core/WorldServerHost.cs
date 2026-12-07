using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public enum PeerJoinStage : byte
    {
        Connected = 0,
        Handshaked = 1,
        StreamingTemplate = 2,
        LoadingBootstrap = 3,
        WaitingCatchUpAck = 4,
        Playing = 5,
    }

    public sealed class WorldClientSession
    {
        public uint SessionId;
        public uint NetId;
        public Guid PlayerId;
        public string PlayerName = "";
        public string Endpoint = "";
        public PeerJoinStage Stage = PeerJoinStage.Connected;
        public byte[] Challenge = Array.Empty<byte>();

        public bool TemplateTransferActive;
        public int TemplateNextChunkIndex;

        public uint SubscriptionId;
        public long LoadingStartedMs;
        public uint NextBarrierSeq = 1;
        public readonly Queue<KeyValuePair<byte, INetMessage>> CatchUpQueue = new Queue<KeyValuePair<byte, INetMessage>>();

        public int PingMs = 20;
        public float JitterMs = 2f;
        public float LossRate;
        public ushort AboardBoatIndex;
        public bool DegradedHost;

        public readonly PeerEndpointInfo Routing = new PeerEndpointInfo();
    }

    /// <summary>
    /// Shared authoritative server kernel run both by Dedicated SailwindCoop.Server (.NET 8)
    /// and EmbeddedWorldServer inside PeerHost (net46). Holds 0 Unity scene/GPU dependencies.
    /// </summary>
    public sealed class WorldServerHost : IDisposable
    {
        private readonly string _worldDir;
        private readonly IWorldServerTransport _transport;
        private readonly Dictionary<uint, WorldClientSession> _sessionsById = new Dictionary<uint, WorldClientSession>();
        private readonly Dictionary<uint, WorldClientSession> _sessionsByNetId = new Dictionary<uint, WorldClientSession>();
        private readonly Dictionary<uint, PeerEndpointInfo> _routingByNetId = new Dictionary<uint, PeerEndpointInfo>();
        private readonly Dictionary<Guid, uint> _onlineSessionByPlayerId = new Dictionary<Guid, uint>();
        private readonly List<HardDependencyEdge> _manualHardEdges = new List<HardDependencyEdge>();

        private uint _nextNetId = 2; // NetId 1 is reserved for WorldServer itself
        private uint _nextSubscriptionId = 1;
        private long _lastClusterTickMs = -1000;
        private long _lastCheckpointMs;
        private bool _draining;
        private bool _paused;
        private bool _disposed;

        public long TemplateChunksSentCount { get; private set; }

        public ServerConfig Config { get; private set; }
        public WorldDatabase Database { get; private set; }
        public WalJournal Wal { get; private set; }
        public ReceiptCache Receipts { get; private set; }
        public CheckpointWriter Checkpoints { get; private set; }
        public IdentityStore Identity { get; private set; }
        public BubbleClusterer Clusterer { get; private set; }
        public HandoverCoordinator Handovers { get; private set; }
        public EconomyEngine Economy { get; private set; }
        public ServerDiceEngine Dice { get; private set; }
        public RelayRouter Router { get; private set; }

        public int ConnectedPeerCount => _sessionsById.Count;
        public int PlayingCount
        {
            get
            {
                int count = 0;
                foreach (var s in _sessionsById.Values)
                    if (s.Stage == PeerJoinStage.Playing) count++;
                return count;
            }
        }
        public int ActiveBubbleCount => Clusterer.CurrentBubbles.Count;
        public bool IsPaused => _paused;
        public bool IsDraining => _draining;
        public long ReplayedWalRecords { get; private set; }

        public WorldServerHost(string worldDir, IWorldServerTransport transport, ServerConfig overrideConfig = null)
        {
            _worldDir = worldDir ?? throw new ArgumentException("World directory must not be empty.", nameof(worldDir));
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));

            Config = overrideConfig ?? ServerConfig.LoadOrCreate(_worldDir);
            Checkpoints = new CheckpointWriter(_worldDir);
            Checkpoints.AcquireWorldLock();
            Checkpoints.EnsureTemplate();

            Receipts = new ReceiptCache(Config.ReceiptRetentionCount, Config.ReceiptRetentionHours);
            Wal = new WalJournal(_worldDir, Config.WalSegmentRotateBytes);
            Identity = new IdentityStore(Config);
            Clusterer = new BubbleClusterer();
            Handovers = new HandoverCoordinator();
            Router = new RelayRouter(_transport);

            List<OperationReceiptRecord> checkpointReceipts;
            ulong checkpointOpId = 0UL;
            if (Checkpoints.TryLoadLatestValid(out WorldDatabase loadedDb, out checkpointReceipts, out GenerationManifest loadedManifest))
            {
                Database = loadedDb;
                checkpointOpId = loadedManifest.LastOperationId;
                for (int i = 0; i < checkpointReceipts.Count; i++)
                    Receipts.Add(checkpointReceipts[i]);
                if (!string.IsNullOrEmpty(Config.WorldId) && Database.WorldId != Config.WorldId)
                    Config.WorldId = Database.WorldId;
            }
            else
            {
                Database = WorldDatabase.CreateDefault(Config.WorldId);
                if (Config.WorldId != Database.WorldId)
                    Config.WorldId = Database.WorldId;
            }

            Economy = new EconomyEngine(Database, Wal, Receipts);
            Dice = new ServerDiceEngine(Economy);

            List<WalRecord> replayRecords;
            List<WalRecord> allValid = Wal.OpenAndScan(checkpointOpId, out replayRecords);
            for (int i = 0; i < allValid.Count; i++)
            {
                WalRecord rec = allValid[i];
                Receipts.Add(new OperationReceiptRecord
                {
                    OperationId = rec.OperationId,
                    PlayerId = rec.PlayerId,
                    ClientRequestGuid = rec.ClientRequestGuid,
                    OpKind = rec.OpKind,
                    Status = (byte)OperationReceiptStatus.Applied,
                    DomainRevision = Database.DomainRevision,
                    UtcMs = rec.UtcMs,
                    ResultPayload = rec.Receipt,
                });
            }
            for (int i = 0; i < replayRecords.Count; i++)
            {
                Economy.ApplyWalReplay(replayRecords[i]);
                ReplayedWalRecords++;
            }

            if (Checkpoints.CurrentGeneration <= 0)
                Checkpoints.WriteCheckpoint(Database.CloneSnapshot(), Receipts.Snapshot());

            if (_transport is LiteNetLibWorldTransport liteNet)
            {
                liteNet.PeerConnected += OnPeerConnected;
                liteNet.PeerDisconnected += OnPeerDisconnected;
                liteNet.PacketReceived += OnPacketReceived;
                liteNet.PeerLatencyUpdated += OnPeerLatencyUpdated;
            }
        }

        public void SetManualHardEdge(HardDependencyEdge edge)
        {
            _manualHardEdges.Add(edge);
        }

        public void ClearManualHardEdges()
        {
            _manualHardEdges.Clear();
        }

        public void OnPeerConnected(uint sessionId, string endpoint)
        {
            if (_draining)
            {
                _transport.DisconnectPeer(sessionId, RejectReason.SessionLocked, "Server is shutting down.");
                return;
            }

            byte[] challenge = new byte[32];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(challenge);

            var session = new WorldClientSession
            {
                SessionId = sessionId,
                Endpoint = endpoint ?? "",
                Challenge = challenge,
            };
            session.Routing.PeerSessionId = sessionId;
            _sessionsById[sessionId] = session;
        }

        public void OnPeerDisconnected(uint sessionId, string reason)
        {
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;

            _sessionsById.Remove(sessionId);
            if (session.NetId != 0u)
            {
                _sessionsByNetId.Remove(session.NetId);
                _routingByNetId.Remove(session.NetId);
            }

            if (session.PlayerId != Guid.Empty &&
                _onlineSessionByPlayerId.TryGetValue(session.PlayerId, out uint activeSess) &&
                activeSess == sessionId)
            {
                _onlineSessionByPlayerId.Remove(session.PlayerId);

                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.IsOnline = false;
                    pr.CurrentNetId = 0;
                    pr.CurrentBubbleId = 0;
                }

                // Release held items back to LastConfirmedSupport (prevent duplication or lost cargo on Alt+F4).
                Database.ReleaseDisconnectedPlayerHands(session.PlayerId);
                Dice.HandlePlayerDisconnected(session.PlayerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

                if (session.NetId != 0u)
                {
                    var failovers = Handovers.HandleLeaderDisconnected(
                        session.NetId,
                        DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                        Database,
                        boatIdx => FindReplacementLeader(boatIdx, session.NetId));
                    DispatchHandoverSnapshots(failovers);
                }
            }
        }

        public void OnPeerLatencyUpdated(uint sessionId, int pingMs)
        {
            if (_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                session.PingMs = Math.Max(0, pingMs);
        }

        public void OnPacketReceived(uint sessionId, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        {
            if (!_sessionsById.TryGetValue(sessionId, out WorldClientSession session))
                return;

            bool handshaked = session.Stage != PeerJoinStage.Connected;
            if (!MessageDirection.AcceptOnWorldServer(type, handshaked, session.Routing.IsBubbleLeader))
                return;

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

            // BubbleLeader physical requests stamped via RelayStampedEnvelope
            if (handshaked && MessageDirection.IsBubbleLeaderRequest(type))
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble reqBubble))
                {
                    Router.ForwardToBubbleLeader(session.Routing, reqBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            // BubbleLeader -> BubbleMembers state frames (isolated per BubbleId)
            if (handshaked && MessageDirection.IsBubbleBroadcastState(type) && type != MsgType.PlayerState)
            {
                if (session.Stage == PeerJoinStage.Playing &&
                    Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble stateBubble))
                {
                    Router.RelayBubbleBroadcast(session.Routing, stateBubble, _routingByNetId, type, payload, method);
                }
                return;
            }

            if (type == MsgType.FarBoatState)
            {
                var fbReader = new NetDataReader(payload.Array, payload.Offset, payload.Offset + payload.Count);
                if (Protocol.ReadBody(MsgType.FarBoatState, fbReader) is FarBoatStateMsg fb && session.Stage == PeerJoinStage.Playing)
                {
                    if (Database.TryGetVesselByBoatIndex(fb.BoatIndex, out VesselRecord vr))
                    {
                        vr.RealPos = fb.RealPos;
                        vr.Rot = fb.Rot;
                        vr.LinearVel = fb.RealVel;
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
            long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            switch (msg)
            {
                case HelloExtMsg hello:
                    HandleHelloExt(session, hello, nowMs);
                    break;

                case TemplateRequestMsg treq:
                    if (string.Equals(treq.TemplateSha256, Checkpoints.TemplateSha256, StringComparison.OrdinalIgnoreCase) ||
                        string.IsNullOrEmpty(treq.TemplateSha256))
                    {
                        if (treq.ResumeChunkIndex < 0)
                        {
                            BeginBootstrapForSession(session, nowMs);
                        }
                        else
                        {
                            session.Stage = PeerJoinStage.StreamingTemplate;
                            session.TemplateTransferActive = true;
                            session.TemplateNextChunkIndex = treq.ResumeChunkIndex;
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

                case ClientBootstrapReadyMsg ready:
                    HandleClientBootstrapReady(session, ready, nowMs);
                    break;

                case CatchUpAckMsg ack:
                    if (session.Stage == PeerJoinStage.WaitingCatchUpAck && ack.SubscriptionId == session.SubscriptionId)
                    {
                        session.Stage = PeerJoinStage.Playing;
                        session.Routing.IsPlaying = true;
                        StepClustering(nowMs, forceRun: true);
                    }
                    break;

                case BubbleCheckpointMsg cp:
                    HandleBubbleCheckpoint(session, cp);
                    break;

                case VesselHandoverSnapshotMsg hSnap:
                    if (Handovers.OnSnapshotReceived(session.NetId, hSnap, nowMs, out uint nextLeaderNetId, out VesselHandoverSnapshotMsg fwd))
                    {
                        ApplyHandoverSnapshotToDb(hSnap);
                        if (_sessionsByNetId.TryGetValue(nextLeaderNetId, out WorldClientSession leaderSess))
                            _transport.SendToPeer(leaderSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, fwd);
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
                    MarketSnapshotMsg mSnap = Economy.QueryMarket(mq);
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, mSnap);
                    break;

                case PlayerStateMsg pState:
                    UpdatePlayerPoseFromState(session, pState);
                    if (session.Stage == PeerJoinStage.Playing &&
                        Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble pBubble))
                    {
                        // Broadcast within same bubble only
                        for (int i = 0; i < pBubble.MemberNetIds.Count; i++)
                        {
                            uint target = pBubble.MemberNetIds[i];
                            if (target == session.NetId) continue;
                            if (_sessionsByNetId.TryGetValue(target, out WorldClientSession mSess) && mSess.Stage == PeerJoinStage.Playing)
                                _transport.SendRawDirect(mSess.SessionId, PeerExt.InteractiveChannel, method, MsgType.PlayerState, rawPayload);
                        }
                    }
                    break;

                case ShopRequestMsg shopReq:
                    OperationReceiptMsg shopReceipt = Economy.BuyShopItem(
                        session.PlayerId,
                        Guid.NewGuid(),
                        1,
                        "chandlery",
                        shopReq.KeeperIndex,
                        nowMs,
                        out _);
                    _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, shopReceipt);
                    break;

                case TimeSyncMsg tSync:
                    _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new TimeSyncMsg
                    {
                        ClientSendTick = tSync.ClientSendTick,
                        ServerTick = Database.ServerTick,
                    });
                    break;

                case WorldAdminEnvelopeMsg adminReq:
                    HandleAdminEnvelope(session, adminReq);
                    break;

                case DisconnectMsg _:
                    OnPeerDisconnected(session.SessionId, "client-disconnect");
                    break;
            }
        }

        private void HandleHelloExt(WorldClientSession session, HelloExtMsg hello, long nowMs)
        {
            // Support direct challenge-less verification where AuthSignature signs BuildHelloSignaturePayload(..., empty/client-nonce) OR pre-challenge
            if (!Identity.AuthorizeJoin(hello, Config.WorldId, Protocol.Version, Array.Empty<byte>(), out Guid playerId, out RejectReason rejectReason, out string detail))
            {
                _transport.DisconnectPeer(session.SessionId, rejectReason, detail);
                _sessionsById.Remove(session.SessionId);
                return;
            }

            // Reconnect handling: cleanly terminate any stale session for the same PlayerId first
            if (_onlineSessionByPlayerId.TryGetValue(playerId, out uint oldSessionId) && oldSessionId != session.SessionId)
            {
                _transport.DisconnectPeer(oldSessionId, RejectReason.AlreadyConnected, "Reconnected from new connection.");
                OnPeerDisconnected(oldSessionId, "reconnect-evicted");
            }

            PlayerRecord pr = Database.GetOrCreatePlayer(playerId, hello.PlayerName, hello.Avatar);
            uint netId = _nextNetId++;
            if (_nextNetId < 2) _nextNetId = 2;

            pr.IsOnline = true;
            pr.CurrentNetId = netId;
            pr.LastSeenUtcMs = nowMs;

            session.NetId = netId;
            session.PlayerId = playerId;
            session.PlayerName = pr.Name;
            session.Stage = PeerJoinStage.Handshaked;
            session.SubscriptionId = _nextSubscriptionId++;
            session.AboardBoatIndex = pr.SupportKind == SupportAnchorKind.Vessel ? pr.SupportBoatIndex : (ushort)0;
            session.Routing.NetId = netId;
            session.Routing.RealPos = pr.SupportKind == SupportAnchorKind.Vessel && Database.TryGetVesselByBoatIndex(pr.SupportBoatIndex, out VesselRecord sv)
                ? sv.RealPos
                : pr.SupportPos;

            _onlineSessionByPlayerId[playerId] = session.SessionId;
            _sessionsByNetId[netId] = session;
            _routingByNetId[netId] = session.Routing;

            uint flags = Config.AllowSteamFriendJoin ? (uint)HelloExtServerFlags.AllowSteamFriendJoin : 0u;
            if (Config.AllowAllOnlineSleepFastForward) flags |= (uint)HelloExtServerFlags.AllowSleepFastForward;

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtAckMsg
            {
                Mode = hello.RequestedMode,
                WorldId = Database.WorldId,
                SessionId = session.SessionId,
                AssignedNetId = netId,
                PlayerId = playerId,
                ServerTick = Database.ServerTick,
                ChallengeOrAck = session.Challenge,
                TemplateSha256 = Checkpoints.TemplateSha256,
                TemplateRawBytes = Checkpoints.TemplateBytes.Length,
                ServerFlags = flags,
            });

            // Send JoinBootstrap immediately if template already cached, else client starts TemplateRequest
            if (string.Equals(hello.CachedTemplateSha256, Checkpoints.TemplateSha256, StringComparison.OrdinalIgnoreCase))
            {
                BeginBootstrapForSession(session, nowMs);
            }
        }

        private void BeginBootstrapForSession(WorldClientSession session, long nowMs)
        {
            session.Stage = PeerJoinStage.LoadingBootstrap;
            session.LoadingStartedMs = nowMs;
            session.CatchUpQueue.Clear();

            long baselineTick = Database.ServerTick;
            byte[] packed = Database.BuildJoinBootstrapCompressed(session.PlayerId, baselineTick, out int rawBytes, out uint crc32);
            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.JoinBootstrapChunkBytes));
            int chunkCount = Math.Max(1, (packed.Length + chunkSize - 1) / chunkSize);

            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapBeginMsg
            {
                SessionId = session.SessionId,
                BaselineTick = baselineTick,
                TotalBytes = packed.Length,
                ChunkCount = chunkCount,
                RawBytes = rawBytes,
                PayloadCrc32 = crc32,
            });

            for (int c = 0; c < chunkCount; c++)
            {
                int offset = c * chunkSize;
                int count = Math.Min(chunkSize, packed.Length - offset);
                byte[] slice = new byte[count];
                if (count > 0) Buffer.BlockCopy(packed, offset, slice, 0, count);

                _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapChunkMsg
                {
                    SessionId = session.SessionId,
                    ChunkIndex = c,
                    Data = slice,
                });
            }

            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new JoinBootstrapEndMsg
            {
                SessionId = session.SessionId,
                BaselineTick = baselineTick,
                Ok = true,
                Error = "",
            });
        }

        private void HandleClientBootstrapReady(WorldClientSession session, ClientBootstrapReadyMsg ready, long nowMs)
        {
            if (!ready.SceneLoadOk)
            {
                _transport.DisconnectPeer(session.SessionId, RejectReason.WorldMismatch, ready.Error);
                OnPeerDisconnected(session.SessionId, "bootstrap-failed");
                return;
            }

            if (session.Stage == PeerJoinStage.Handshaked)
                session.Stage = PeerJoinStage.LoadingBootstrap;

            // Assign bubble before emitting SpawnGrant so client knows authoritative leader/bubble
            session.Stage = PeerJoinStage.WaitingCatchUpAck;
            StepClustering(nowMs, forceRun: true);

            while (session.CatchUpQueue.Count > 0)
            {
                var queued = session.CatchUpQueue.Dequeue();
                _transport.SendToPeer(session.SessionId, queued.Key, DeliveryMethod.ReliableOrdered, queued.Value);
            }

            uint seq0 = session.NextBarrierSeq++;
            uint seq1 = session.NextBarrierSeq++;
            uint seq2 = session.NextBarrierSeq++;
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.InteractiveChannel, Seq = seq0 });
            _transport.SendToPeer(session.SessionId, PeerExt.MarketChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.MarketChannel, Seq = seq1 });
            _transport.SendToPeer(session.SessionId, PeerExt.BulkStateChannel, DeliveryMethod.ReliableOrdered, new CatchUpBarrierMsg { SubscriptionId = session.SubscriptionId, ChannelIndex = PeerExt.BulkStateChannel, Seq = seq2 });

            PlayerRecord pr = Database.Players[session.PlayerId];
            uint leaderNetId = session.NetId;
            if (Clusterer.CurrentBubbles.TryGetValue(session.Routing.BubbleId, out ActiveBubble b))
                leaderNetId = b.LeaderNetId;

            Vector3 spawnPos = pr.SupportPos;
            Quaternion spawnRot = pr.SupportRot;
            ushort boatIdx = 0;
            uint gen = 1;
            if (pr.SupportKind == SupportAnchorKind.Vessel && Database.Vessels.TryGetValue(pr.SupportVesselId, out VesselRecord vessel))
            {
                boatIdx = vessel.BoatIndex;
                gen = vessel.Generation;
                spawnPos = vessel.RealPos;
                spawnRot = vessel.Rot;
            }

            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SpawnGrantMsg
            {
                BubbleId = session.Routing.BubbleId,
                BubbleEpoch = session.Routing.BubbleEpoch,
                LeaderNetId = leaderNetId,
                SupportKind = (byte)pr.SupportKind,
                VesselId = pr.SupportVesselId,
                BoatIndex = boatIdx,
                Generation = gen,
                PosePos = spawnPos,
                PoseRot = spawnRot,
                CatchUpBarrierSeq = new[] { seq0, seq1, seq2 },
            });
        }

        private void HandleBubbleCheckpoint(WorldClientSession session, BubbleCheckpointMsg cp)
        {
            if (session.Routing.BubbleId != cp.BubbleId || session.Routing.BubbleEpoch != cp.BubbleEpoch)
                return;
            if (!Clusterer.CurrentBubbles.TryGetValue(cp.BubbleId, out ActiveBubble bubble) ||
                bubble.LeaderNetId != session.NetId)
                return;

            for (int i = 0; i < cp.Vessels.Length; i++)
            {
                VesselCheckpointDto dto = cp.Vessels[i];
                if (!Database.Vessels.TryGetValue(dto.VesselId, out VesselRecord vr) &&
                    !Database.TryGetVesselByBoatIndex(dto.BoatIndex, out vr))
                    continue;

                vr.RealPos = dto.RealPos;
                vr.Rot = dto.Rot;
                vr.LinearVel = dto.LinearVel;
                vr.AngularVel = dto.AngularVel;
                vr.RopeLengths = (float[])(dto.RopeLengths ?? Array.Empty<float>()).Clone();
                vr.RudderInput = dto.RudderInput;
                vr.WheelLocked = dto.WheelLocked;
                vr.AnchorSet = dto.Anchor.Set;
                vr.AnchorHeld = dto.Anchor.Held;
                vr.AnchorLength = dto.Anchor.CurrentLength;
                vr.HullDamage = dto.Damage.HullDamage;
                vr.WaterLevel = dto.Damage.WaterLevel;
                vr.Oakum = dto.Damage.Oakum;
                vr.LastCheckpointTick = cp.Tick;
                vr.Moorings.Clear();
                if (dto.Moorings != null)
                {
                    for (int m = 0; m < dto.Moorings.Length; m++)
                        vr.Moorings.Add(dto.Moorings[m]);
                }
            }

            for (int i = 0; i < cp.SettledItems.Length; i++)
            {
                SettledItemPoseDto si = cp.SettledItems[i];
                if (Database.Items.TryGetValue(si.ItemId, out ItemRecord ir) &&
                    ir.Placement != ItemPlacementKind.Tombstone &&
                    si.ItemRevision >= ir.ItemRevision)
                {
                    ir.Placement = si.VesselId != Guid.Empty ? ItemPlacementKind.VesselDeck : ItemPlacementKind.WorldShore;
                    ir.VesselId = si.VesselId;
                    ir.LocalPos = si.LocalPos;
                    ir.LocalRot = si.LocalRot;
                    ir.Nailed = si.Nailed;
                    ir.ItemRevision = si.ItemRevision;
                    ir.Health = si.Health;
                    ir.Amount = si.Amount;
                }
            }
        }

        private void ApplyHandoverSnapshotToDb(VesselHandoverSnapshotMsg snap)
        {
            if (!Database.TryGetVesselByBoatIndex(snap.BoatIndex, out VesselRecord vr))
                return;

            vr.RealPos = snap.RealPos;
            vr.Rot = snap.Rot;
            vr.LinearVel = snap.LinearVel;
            vr.AngularVel = snap.AngularVel;
            vr.RopeLengths = (float[])(snap.RopeLengths ?? Array.Empty<float>()).Clone();
            vr.RudderInput = snap.RudderInput;
            vr.WheelLocked = snap.WheelLocked;
            vr.AnchorSet = snap.Anchor.Set;
            vr.AnchorHeld = snap.Anchor.Held;
            vr.AnchorLength = snap.Anchor.CurrentLength;
            vr.HullDamage = snap.Damage.HullDamage;
            vr.WaterLevel = snap.Damage.WaterLevel;
            vr.Oakum = snap.Damage.Oakum;
            vr.Moorings.Clear();
            if (snap.Moorings != null)
                vr.Moorings.AddRange(snap.Moorings);

            if (snap.LiveItems != null)
            {
                for (int i = 0; i < snap.LiveItems.Length; i++)
                {
                    DeckItemPoseDto live = snap.LiveItems[i];
                    if (Database.Items.TryGetValue(live.ItemId, out ItemRecord ir) &&
                        ir.Placement != ItemPlacementKind.Tombstone &&
                        live.ItemRevision >= ir.ItemRevision)
                    {
                        ir.Placement = ItemPlacementKind.VesselDeck;
                        ir.VesselId = vr.VesselId;
                        ir.LocalPos = live.LocalPos;
                        ir.LocalRot = live.LocalRot;
                        ir.ItemRevision = live.ItemRevision;
                    }
                }
            }
        }

        private void UpdatePlayerPoseFromState(WorldClientSession session, PlayerStateMsg state)
        {
            Vector3 realPos = state.Pos;
            if (state.Frame == CoordFrame.Boat && Database.TryGetVesselByBoatIndex(state.BoatIndex, out VesselRecord vr))
            {
                realPos = vr.RealPos + (vr.Rot * state.Pos);
                session.AboardBoatIndex = state.BoatIndex;
                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.SupportKind = SupportAnchorKind.Vessel;
                    pr.SupportVesselId = vr.VesselId;
                    pr.SupportBoatIndex = vr.BoatIndex;
                    pr.SupportPos = state.Pos;
                }
            }
            else
            {
                session.AboardBoatIndex = 0;
                if (Database.Players.TryGetValue(session.PlayerId, out PlayerRecord pr))
                {
                    pr.SupportKind = SupportAnchorKind.Shore;
                    pr.SupportVesselId = Guid.Empty;
                    pr.SupportBoatIndex = 0;
                    pr.SupportPos = realPos;
                }
            }
            session.Routing.RealPos = realPos;
        }

        private void HandleAdminEnvelope(WorldClientSession session, WorldAdminEnvelopeMsg msg)
        {
            string arg = msg.Payload != null && msg.Payload.Length > 0 ? Encoding.UTF8.GetString(msg.Payload) : "";
            string replyText;
            switch ((WorldAdminSubType)msg.SubType)
            {
                case WorldAdminSubType.StatusQuery:
                    replyText = ExecuteAdminCommand("status");
                    break;
                case WorldAdminSubType.SaveNow:
                    replyText = ExecuteAdminCommand("save");
                    break;
                case WorldAdminSubType.PauseToggle:
                    replyText = ExecuteAdminCommand("pause " + arg);
                    break;
                default:
                    replyText = ExecuteAdminCommand(arg);
                    break;
            }
            _transport.SendToPeer(session.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new WorldAdminEnvelopeMsg
            {
                SubType = (ushort)WorldAdminSubType.CommandResult,
                Payload = Encoding.UTF8.GetBytes(replyText ?? ""),
            });
        }

        public string ExecuteAdminCommand(string commandLine)
        {
            if (string.IsNullOrWhiteSpace(commandLine)) return "Empty command.";
            string[] parts = commandLine.Trim().Split(new[] { ' ' }, 2, StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";

            switch (cmd)
            {
                case "status":
                    return "World=" + Database.WorldId +
                           " Tick=" + Database.ServerTick +
                           " Day=" + Database.GameDay +
                           " Peers=" + _sessionsById.Count +
                           " Playing=" + PlayingCount +
                           " Bubbles=" + Clusterer.CurrentBubbles.Count +
                           " OpId=" + Database.LastOperationId +
                           " Gen=" + Checkpoints.CurrentGeneration +
                           " Paused=" + _paused;

                case "save":
                    GenerationManifest m = Checkpoints.WriteCheckpoint(Database.CloneSnapshot(), Receipts.Snapshot());
                    return "Saved checkpoint generation " + m.Generation + " at OpId=" + m.LastOperationId;

                case "pause":
                    _paused = string.Equals(arg, "on", StringComparison.OrdinalIgnoreCase) ||
                              string.Equals(arg, "true", StringComparison.OrdinalIgnoreCase) ||
                              (string.IsNullOrEmpty(arg) && !_paused);
                    return "Paused=" + _paused;

                case "kick":
                    if (uint.TryParse(arg, out uint kickNetId) && _sessionsByNetId.TryGetValue(kickNetId, out WorldClientSession kSess))
                    {
                        _transport.DisconnectPeer(kSess.SessionId, RejectReason.SessionLocked, "Kicked by operator.");
                        OnPeerDisconnected(kSess.SessionId, "admin-kick");
                        return "Kicked NetId " + kickNetId;
                    }
                    return "Unknown NetId.";

                case "ban":
                    Identity.Ban(arg);
                    return "Banned identifier " + arg;

                case "drain":
                    _draining = true;
                    return "Draining server; new joins disabled.";

                default:
                    return "Unknown command: " + cmd;
            }
        }

        public void Tick(long nowMs)
        {
            if (_disposed) return;

            if (_transport is LiteNetLibWorldTransport liteNet)
                liteNet.PollEvents();

            if (!_paused && (!Config.PauseWhenEmpty || PlayingCount > 0))
            {
                Database.ServerTick++;
                Database.TimeOfDay += 1f / (Math.Max(1, Config.TicksPerSecond) * 1440f);
                if (Database.TimeOfDay >= 1f)
                {
                    Database.TimeOfDay -= 1f;
                    Database.GameDay++;
                }
            }

            PumpTemplateTransfers(nowMs);
            CheckLoadingDeadlines(nowMs);

            if (nowMs - _lastClusterTickMs >= 250)
            {
                _lastClusterTickMs = nowMs;
                StepClustering(nowMs, forceRun: false);
            }

            var timeouts = Handovers.PollTimeouts(nowMs, Config.HandoverTimeoutMs, Database);
            DispatchHandoverSnapshots(timeouts);

            long cpIntervalMs = Math.Max(5, Config.CheckpointIntervalSeconds) * 1000L;
            if (_lastCheckpointMs == 0) _lastCheckpointMs = nowMs;
            if (nowMs - _lastCheckpointMs >= cpIntervalMs)
            {
                _lastCheckpointMs = nowMs;
                Checkpoints.WriteCheckpoint(Database.CloneSnapshot(), Receipts.Snapshot());
            }
        }

        public ClusterStepResult StepClustering(long nowMs, bool forceRun = false)
        {
            var prevLeaders = new Dictionary<ushort, uint>();
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                for (int i = 0; i < bubble.SimulatedBoatIndices.Count; i++)
                    prevLeaders[bubble.SimulatedBoatIndices[i]] = bubble.LeaderNetId;
            }

            var playerInputs = new List<ClusterPlayerInput>();
            foreach (var s in _sessionsByNetId.Values)
            {
                if (s.Stage != PeerJoinStage.Playing && s.Stage != PeerJoinStage.WaitingCatchUpAck) continue;
                Guid crewId = Database.Players.TryGetValue(s.PlayerId, out PlayerRecord pr) ? pr.CrewId : Guid.Empty;
                playerInputs.Add(new ClusterPlayerInput
                {
                    NetId = s.NetId,
                    PlayerId = s.PlayerId,
                    CrewId = crewId,
                    RealPos = s.Routing.RealPos,
                    RealVel = default(Vector3),
                    AboardBoatIndex = s.AboardBoatIndex,
                    RttP95Ms = s.PingMs,
                    JitterMs = s.JitterMs,
                    LossRate = s.LossRate,
                    IsLoadingOrTeleporting = s.Stage != PeerJoinStage.Playing,
                    DegradedHost = s.DegradedHost,
                });
            }

            var vesselInputs = new List<ClusterVesselInput>();
            foreach (var v in Database.Vessels.Values)
            {
                vesselInputs.Add(new ClusterVesselInput
                {
                    VesselId = v.VesselId,
                    BoatIndex = v.BoatIndex,
                    OwnerCrewId = v.OwnerCrewId,
                    RealPos = v.RealPos,
                    RealVel = v.LinearVel,
                });
            }

            var hardEdges = new List<HardDependencyEdge>(_manualHardEdges);
            Handovers.CollectHardDependencyEdges(hardEdges);
            foreach (var v in Database.Vessels.Values)
            {
                for (int m = 0; m < v.Moorings.Count; m++)
                {
                    var mooring = v.Moorings[m];
                    if (mooring.IsActive && mooring.IsVesselTarget && mooring.TargetBoatIndex != 0)
                    {
                        hardEdges.Add(new HardDependencyEdge
                        {
                            Kind = HardDependencyKind.TowOrMooring,
                            BoatIndexA = v.BoatIndex,
                            BoatIndexB = mooring.TargetBoatIndex,
                        });
                    }
                }
            }

            ClusterStepResult step = Clusterer.Step(nowMs, playerInputs, vesselInputs, hardEdges);

            // Apply updated Parked vs Simulated vessel states
            for (int i = 0; i < step.ParkedBoatIndices.Count; i++)
            {
                if (Database.TryGetVesselByBoatIndex(step.ParkedBoatIndices[i], out VesselRecord vr))
                {
                    if (vr.SimState != VesselSimState.Parked)
                    {
                        vr.SimState = VesselSimState.Parked;
                        vr.AssignedBubbleId = 0;
                        vr.ParkedAtUtcMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    }
                }
            }

            for (int b = 0; b < step.Bubbles.Count; b++)
            {
                ActiveBubble bubble = step.Bubbles[b];
                for (int v = 0; v < bubble.SimulatedBoatIndices.Count; v++)
                {
                    ushort boatIdx = bubble.SimulatedBoatIndices[v];
                    if (Database.TryGetVesselByBoatIndex(boatIdx, out VesselRecord vr))
                    {
                        vr.SimState = VesselSimState.Simulated;
                        vr.AssignedBubbleId = bubble.BubbleId;
                    }

                    if (prevLeaders.TryGetValue(boatIdx, out uint oldLeader) &&
                        oldLeader != 0u &&
                        oldLeader != bubble.LeaderNetId &&
                        _sessionsByNetId.ContainsKey(oldLeader))
                    {
                        VesselHandoverFreezeMsg freeze = Handovers.BeginHandover(
                            boatIdx,
                            vr != null ? vr.VesselId : Guid.Empty,
                            bubble.BubbleId,
                            bubble.BubbleEpoch,
                            oldLeader,
                            bubble.LeaderNetId,
                            nowMs);

                        if (_sessionsByNetId.TryGetValue(oldLeader, out WorldClientSession oldLeaderSess))
                            _transport.SendToPeer(oldLeaderSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, freeze);
                    }
                }

                for (int m = 0; m < bubble.MemberNetIds.Count; m++)
                {
                    uint netId = bubble.MemberNetIds[m];
                    if (_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess))
                    {
                        sess.Routing.BubbleId = bubble.BubbleId;
                        sess.Routing.BubbleEpoch = bubble.BubbleEpoch;
                        sess.Routing.IsBubbleLeader = bubble.LeaderNetId == netId;
                    }
                }
            }

            // Emit BubbleAssign for every changed bubble
            for (int t = 0; t < step.Transitions.Count; t++)
            {
                BubbleTransition tr = step.Transitions[t];
                for (int m = 0; m < tr.MemberNetIds.Length; m++)
                {
                    uint netId = tr.MemberNetIds[m];
                    if (!_sessionsByNetId.TryGetValue(netId, out WorldClientSession sess)) continue;

                    bool isLeader = tr.LeaderNetId == netId;
                    var assign = new BubbleAssignMsg
                    {
                        BubbleId = tr.BubbleId,
                        BubbleEpoch = tr.BubbleEpoch,
                        LeaderNetId = tr.LeaderNetId,
                        Reason = tr.Reason,
                        MemberNetIds = tr.MemberNetIds,
                        SimulatedBoatIndices = isLeader ? tr.SimulatedBoatIndices : Array.Empty<ushort>(),
                        SlavedBoatIndices = isLeader ? Array.Empty<ushort>() : tr.SimulatedBoatIndices,
                    };

                    if (sess.Stage == PeerJoinStage.LoadingBootstrap)
                        EnqueueCatchUp(sess, PeerExt.InteractiveChannel, assign);
                    else
                        _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, assign);
                }
            }

            return step;
        }

        private void PumpTemplateTransfers(long nowMs)
        {
            byte[] template = Checkpoints.TemplateBytes;
            int chunkSize = Math.Max(1024, Math.Min(BubbleWire.MaxChunkBytes, Config.TemplateChunkBytes));
            int totalChunks = Math.Max(1, (template.Length + chunkSize - 1) / chunkSize);
            int maxPerTick = Math.Max(1, Config.TemplateChunksPerTickPerClient);

            foreach (var sess in _sessionsById.Values)
            {
                if (!sess.TemplateTransferActive) continue;
                int sent = 0;
                while (sess.TemplateNextChunkIndex < totalChunks && sent < maxPerTick)
                {
                    int idx = sess.TemplateNextChunkIndex++;
                    int offset = idx * chunkSize;
                    int len = Math.Min(chunkSize, template.Length - offset);
                    byte[] slice = new byte[len];
                    if (len > 0) Buffer.BlockCopy(template, offset, slice, 0, len);

                    _transport.SendToPeer(sess.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateChunkMsg
                    {
                        ChunkIndex = idx,
                        Data = slice,
                    });
                    sent++;
                    TemplateChunksSentCount++;
                }

                if (sess.TemplateNextChunkIndex >= totalChunks)
                {
                    sess.TemplateTransferActive = false;
                    _transport.SendToPeer(sess.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateEndMsg
                    {
                        Ok = true,
                        TemplateSha256 = Checkpoints.TemplateSha256,
                        Error = "",
                    });
                    BeginBootstrapForSession(sess, nowMs);
                }
            }
        }

        private void CheckLoadingDeadlines(long nowMs)
        {
            long maxLoadMs = Math.Max(5, Config.CatchUpMaxLoadSeconds) * 1000L;
            var timedOut = new List<uint>();
            foreach (var s in _sessionsById.Values)
            {
                if (s.Stage == PeerJoinStage.LoadingBootstrap &&
                    s.LoadingStartedMs > 0 &&
                    nowMs - s.LoadingStartedMs > maxLoadMs)
                {
                    timedOut.Add(s.SessionId);
                }
            }
            for (int i = 0; i < timedOut.Count; i++)
            {
                _transport.DisconnectPeer(timedOut[i], RejectReason.SessionLocked, "Join load deadline exceeded.");
                OnPeerDisconnected(timedOut[i], "loading-timeout");
            }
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

        private void DispatchHandoverSnapshots(List<KeyValuePair<uint, VesselHandoverSnapshotMsg>> snapshots)
        {
            for (int i = 0; i < snapshots.Count; i++)
            {
                uint targetNetId = snapshots[i].Key;
                if (_sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession sess))
                    _transport.SendToPeer(sess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, snapshots[i].Value);
            }
        }

        private uint FindReplacementLeader(ushort boatIndex, uint deadLeaderNetId)
        {
            foreach (var bubble in Clusterer.CurrentBubbles.Values)
            {
                if (!bubble.SimulatedBoatIndices.Contains(boatIndex)) continue;
                for (int i = 0; i < bubble.MemberNetIds.Count; i++)
                {
                    uint cand = bubble.MemberNetIds[i];
                    if (cand != deadLeaderNetId && _sessionsByNetId.ContainsKey(cand))
                        return cand;
                }
            }
            return 0u;
        }

        public void DrainAndSave()
        {
            _draining = true;
            var ids = new List<uint>(_sessionsById.Keys);
            for (int i = 0; i < ids.Count; i++)
                _transport.DisconnectPeer(ids[i], RejectReason.None, "Server draining");

            foreach (var s in _sessionsById.Values)
            {
                if (s.PlayerId != Guid.Empty)
                    Database.ReleaseDisconnectedPlayerHands(s.PlayerId);
            }
            _sessionsById.Clear();
            _sessionsByNetId.Clear();
            _routingByNetId.Clear();
            _onlineSessionByPlayerId.Clear();

            Checkpoints.WriteCheckpoint(Database.CloneSnapshot(), Receipts.Snapshot());
        }

        /// <summary>Releases locks/streams without writing a clean shutdown checkpoint (for crash recovery tests).</summary>
        public void SimulateCrashDispose()
        {
            if (_disposed) return;
            _disposed = true;
            _draining = true;
            Wal?.Dispose();
            Checkpoints?.Dispose();
            (_transport as IDisposable)?.Dispose();
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            if (!_draining)
            {
                try { DrainAndSave(); } catch { }
            }
            Wal?.Dispose();
            Checkpoints?.Dispose();
            (_transport as IDisposable)?.Dispose();
        }
    }
}
