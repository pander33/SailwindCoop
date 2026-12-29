using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    internal struct PeerModBucketKey : IEquatable<PeerModBucketKey>
    {
        public uint SessionId;
        public uint ModId;

        public bool Equals(PeerModBucketKey other) => SessionId == other.SessionId && ModId == other.ModId;
        public override bool Equals(object obj) => obj is PeerModBucketKey other && Equals(other);
        public override int GetHashCode()
        {
            unchecked { return ((int)SessionId * 397) ^ (int)ModId; }
        }
    }

    internal struct PeerStreamKey : IEquatable<PeerStreamKey>
    {
        public uint SenderNetId;
        public uint StreamId;

        public bool Equals(PeerStreamKey other) => SenderNetId == other.SenderNetId && StreamId == other.StreamId;
        public override bool Equals(object obj) => obj is PeerStreamKey other && Equals(other);
        public override int GetHashCode()
        {
            unchecked { return ((int)SenderNetId * 397) ^ (int)StreamId; }
        }
    }

    public sealed class ModBubbleLeaseEntry
    {
        public uint OwnerSessionId;
        public uint OwnerNetId;
        public uint ModId;
        public ushort BoatIndexA;
        public ushort BoatIndexB;
        public long ExpiresAtMs;
    }

    /// <summary>
    /// Enforces ModApi rate limits, Stream header/SHA-256 inspection, dynamic Bubble hard-edge leases,
    /// SenderNetId anti-spoofing, and routing between peers and ISailwindServerPlugin endpoints.
    /// </summary>
    public sealed class ModApiRouter
    {
        internal Action<WorldClientSession, uint, ModWorldOperationWire.Request> WorldOperationRequest;
        internal Action<WorldClientSession, SealCrateWire.Request> SealCrateRequest;
        internal Action<WorldClientSession, ModConsumable.Request> ConsumableRequest;
        internal Action<WorldClientSession, ModPacketReliableMsg> SwapLureRequest;
        internal Action<WorldClientSession, ModPacketReliableMsg> VirtualCrewRequest;
        internal Action<WorldClientSession, ScopedPageMirrorWire.Frame, long> MirrorRequest;
        internal Func<uint, bool> IsWorldContentMod;
        internal Action<WorldClientSession, uint, ModConsumable.Request> WorldContentRequest;
        public const int ReliablePktsPerSec = 30;
        public const int ReliableBytesPerSec = 128 * 1024;
        public const int UnreliablePktsPerSec = 60;
        public const int UnreliableBytesPerSec = 36 * 1024;
        public const int UnreliableTotalPktsPerSecPerPeer = 180;
        public const int StateWritesPerSecPerPeer = 20;
        public const int StreamFramesPerSecPerPeer = 140;
        public const int StreamBytesPerSecPerPeer = 540 * 1024;
        public const int MaxPreInspectChunks = 64;
        public const int MaxInboundStreamsPerPeer = 2;
        public const int MaxLeasesPerPeer = 16;
        public const long StreamIdleTimeoutMs = 30000L;

        internal sealed class TokenBucket
        {
            public double Pkts;
            public double Bytes;
            public long LastRefillMs = -1;

            public bool TryConsume(long nowMs, double maxPktsPerSec, double maxBytesPerSec, double burstScale, int bytes)
            {
                if (LastRefillMs < 0)
                {
                    LastRefillMs = nowMs;
                    Pkts = maxPktsPerSec * burstScale;
                    Bytes = maxBytesPerSec * burstScale;
                }
                else if (nowMs > LastRefillMs)
                {
                    double dt = (nowMs - LastRefillMs) / 1000.0;
                    LastRefillMs = nowMs;
                    Pkts = Math.Min(maxPktsPerSec * burstScale, Pkts + dt * maxPktsPerSec);
                    Bytes = Math.Min(maxBytesPerSec * burstScale, Bytes + dt * maxBytesPerSec);
                }

                if (Pkts < 1.0 || Bytes < bytes)
                    return false;

                Pkts -= 1.0;
                Bytes -= bytes;
                return true;
            }
        }

        private sealed class InboundStreamTrack
        {
            public uint OwnerSessionId;
            public PeerStreamKey Key;
            public uint ModId;
            public uint TotalBytes;
            public ModMediaKind MediaKind;
            public byte[] ExpectedSha256;
            public uint ReceivedBytes;
            public ushort ExpectedNextChunk;
            public long LastActivityMs;
            public SHA256 Hasher;
            public uint TargetNetId;
            public List<WorldClientSession> Targets;
            public MemoryStream HeaderAccum;
            public List<ModStreamChunkMsg> PreInspectChunks;
            public bool HeaderVerifiedAndForwarded;
            public System.Text.Decoder Utf8JsonDecoder;
        }

        private readonly IWorldServerTransport _transport;
        private readonly ServerPluginHost _plugins;
        private readonly Dictionary<PeerModBucketKey, TokenBucket> _reliableBuckets = new Dictionary<PeerModBucketKey, TokenBucket>();
        private readonly Dictionary<PeerModBucketKey, TokenBucket> _unreliableBuckets = new Dictionary<PeerModBucketKey, TokenBucket>();
        private readonly Dictionary<uint, TokenBucket> _peerTotalUnreliableBuckets = new Dictionary<uint, TokenBucket>();
        private readonly Dictionary<uint, TokenBucket> _peerStateWriteBuckets = new Dictionary<uint, TokenBucket>();
        private readonly Dictionary<uint, TokenBucket> _peerStreamBuckets = new Dictionary<uint, TokenBucket>();
        private readonly Dictionary<PeerStreamKey, InboundStreamTrack> _activeStreams = new Dictionary<PeerStreamKey, InboundStreamTrack>();
        private readonly List<ModBubbleLeaseEntry> _leases = new List<ModBubbleLeaseEntry>();

        public long DroppedByRateLimitCount { get; private set; }
        public long DroppedByAuthorityCount { get; private set; }
        public long RejectedStreamsCount { get; private set; }

        public ModApiRouter(IWorldServerTransport transport, ServerPluginHost plugins = null)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _plugins = plugins;
        }

        public bool TryConsumeStateWriteQuota(uint sessionId, long nowMs, int byteEstimate)
        {
            if (!_peerStateWriteBuckets.TryGetValue(sessionId, out TokenBucket b))
            {
                b = new TokenBucket();
                _peerStateWriteBuckets[sessionId] = b;
            }
            if (!b.TryConsume(nowMs, StateWritesPerSecPerPeer, 256 * 1024, 2.0, byteEstimate))
            {
                DroppedByRateLimitCount++;
                return false;
            }
            return true;
        }

        public void OnPeerDisconnected(uint sessionId, uint netId)
        {
            var relRemove = new List<PeerModBucketKey>();
            foreach (var k in _reliableBuckets.Keys)
                if (k.SessionId == sessionId) relRemove.Add(k);
            for (int i = 0; i < relRemove.Count; i++) _reliableBuckets.Remove(relRemove[i]);

            var unrelRemove = new List<PeerModBucketKey>();
            foreach (var k in _unreliableBuckets.Keys)
                if (k.SessionId == sessionId) unrelRemove.Add(k);
            for (int i = 0; i < unrelRemove.Count; i++) _unreliableBuckets.Remove(unrelRemove[i]);

            _peerTotalUnreliableBuckets.Remove(sessionId);
            _peerStateWriteBuckets.Remove(sessionId);
            _peerStreamBuckets.Remove(sessionId);

            var streamRemove = new List<PeerStreamKey>();
            foreach (var kv in _activeStreams)
            {
                if (kv.Value.OwnerSessionId == sessionId || kv.Key.SenderNetId == netId)
                    streamRemove.Add(kv.Key);
            }
            for (int i = 0; i < streamRemove.Count; i++)
            {
                if (_activeStreams.TryGetValue(streamRemove[i], out InboundStreamTrack tr))
                {
                    if (tr.HeaderVerifiedAndForwarded)
                        SendAbortToTargetsOnly(tr, 0);
                    DisposeStreamTrack(tr);
                }
                _activeStreams.Remove(streamRemove[i]);
            }

            for (int i = _leases.Count - 1; i >= 0; i--)
            {
                if (_leases[i].OwnerSessionId == sessionId || _leases[i].OwnerNetId == netId)
                    _leases.RemoveAt(i);
            }
        }

        public bool HandleBubbleLeaseEnvelope(
            WorldClientSession sender,
            ModRegistrationRecord[] senderMods,
            ActiveBubble senderBubble,
            ModBubbleControlSubType subType,
            byte[] payload,
            long nowMs)
        {
            if (sender == null || payload == null) return false;
            if (subType == ModBubbleControlSubType.VesselLinkLease)
            {
                if (payload.Length < 4 + 2 + 2 + 4) return false;
                uint modId = BitConverter.ToUInt32(payload, 0);
                ushort boatA = BitConverter.ToUInt16(payload, 4);
                ushort boatB = BitConverter.ToUInt16(payload, 6);
                uint ttlMs = BitConverter.ToUInt32(payload, 8);
                if (modId == 0u || modId == ModStateStore.SystemPeerDirectoryModId ||
                    boatA == 0 || boatB == 0 || boatA == boatB ||
                    !TryGetNegotiatedSchema(senderMods, modId, out _))
                {
                    DroppedByAuthorityCount++;
                    return false;
                }
                if (!sender.Routing.IsBubbleLeader || senderBubble == null || senderBubble.LeaderNetId != sender.NetId)
                {
                    DroppedByAuthorityCount++;
                    return false;
                }
                bool simA = senderBubble.SimulatedBoatIndices.Contains(boatA);
                bool simB = senderBubble.SimulatedBoatIndices.Contains(boatB);
                bool nearA = simA || senderBubble.PrewarmBoatIndices.Contains(boatA);
                bool nearB = simB || senderBubble.PrewarmBoatIndices.Contains(boatB);
                if ((!simA && !simB) || !nearA || !nearB)
                {
                    DroppedByAuthorityCount++;
                    return false;
                }

                ushort anchorBoat = simA ? boatA : boatB;
                ushort linkedBoat = simA ? boatB : boatA;
                ttlMs = Math.Max(1000u, Math.Min(30000u, ttlMs));
                long exp = nowMs + ttlMs;

                int owned = 0;
                for (int i = 0; i < _leases.Count; i++)
                {
                    ModBubbleLeaseEntry l = _leases[i];
                    if (l.OwnerSessionId == sender.SessionId && l.ModId == modId &&
                        ((l.BoatIndexA == anchorBoat && l.BoatIndexB == linkedBoat) ||
                         (l.BoatIndexA == linkedBoat && l.BoatIndexB == anchorBoat)))
                    {
                        l.ExpiresAtMs = exp;
                        return true;
                    }
                    if (l.OwnerSessionId == sender.SessionId) owned++;
                }

                if (owned >= MaxLeasesPerPeer)
                    return false;

                _leases.Add(new ModBubbleLeaseEntry
                {
                    OwnerSessionId = sender.SessionId,
                    OwnerNetId = sender.NetId,
                    ModId = modId,
                    BoatIndexA = anchorBoat,
                    BoatIndexB = linkedBoat,
                    ExpiresAtMs = exp,
                });
                return true;
            }
            if (subType == ModBubbleControlSubType.VesselLinkRelease)
            {
                if (payload.Length < 8) return false;
                uint modId = BitConverter.ToUInt32(payload, 0);
                ushort boatA = BitConverter.ToUInt16(payload, 4);
                ushort boatB = BitConverter.ToUInt16(payload, 6);
                for (int i = _leases.Count - 1; i >= 0; i--)
                {
                    ModBubbleLeaseEntry l = _leases[i];
                    if (l.OwnerSessionId == sender.SessionId && l.ModId == modId &&
                        ((l.BoatIndexA == boatA && l.BoatIndexB == boatB) ||
                         (l.BoatIndexA == boatB && l.BoatIndexB == boatA)))
                    {
                        _leases.RemoveAt(i);
                    }
                }
                return true;
            }
            return false;
        }

        public void CollectActiveHardEdges(long nowMs, List<HardDependencyEdge> output)
        {
            for (int i = _leases.Count - 1; i >= 0; i--)
            {
                ModBubbleLeaseEntry l = _leases[i];
                if (nowMs > l.ExpiresAtMs)
                {
                    _leases.RemoveAt(i);
                    continue;
                }
                output?.Add(new HardDependencyEdge
                {
                    Kind = HardDependencyKind.TowOrMooring,
                    BoatIndexA = l.BoatIndexA,
                    BoatIndexB = l.BoatIndexB,
                    PlayerNetId = l.OwnerNetId,
                });
            }
        }

        public void PumpMaintenance(long nowMs)
        {
            var expiredStreams = new List<PeerStreamKey>();
            foreach (var kv in _activeStreams)
            {
                if (nowMs - kv.Value.LastActivityMs > StreamIdleTimeoutMs)
                    expiredStreams.Add(kv.Key);
            }
            for (int i = 0; i < expiredStreams.Count; i++)
            {
                if (_activeStreams.TryGetValue(expiredStreams[i], out InboundStreamTrack tr))
                {
                    if (tr.HeaderVerifiedAndForwarded)
                        SendAbortToTargetsOnly(tr, 0);
                    DisposeStreamTrack(tr);
                }
                _activeStreams.Remove(expiredStreams[i]);
            }

            for (int i = _leases.Count - 1; i >= 0; i--)
            {
                if (nowMs > _leases[i].ExpiresAtMs)
                    _leases.RemoveAt(i);
            }
        }

        public void RouteReliablePacket(
            WorldClientSession sender,
            ModRegistrationRecord[] senderMods,
            ActiveBubble senderBubble,
            IReadOnlyDictionary<uint, WorldClientSession> sessionsByNetId,
            Func<WorldClientSession, ModRegistrationRecord[]> peerModsLookup,
            ModPacketReliableMsg msg,
            long nowMs)
        {
            if (sender == null || msg == null || msg.ModId == 0u || msg.ModId == ModStateStore.SystemPeerDirectoryModId)
            {
                DroppedByAuthorityCount++;
                return;
            }
            if (!TryGetNegotiatedSchema(senderMods, msg.ModId, out ushort senderSchema))
            {
                DroppedByAuthorityCount++;
                return;
            }

            var bKey = new PeerModBucketKey { SessionId = sender.SessionId, ModId = msg.ModId };
            if (!_reliableBuckets.TryGetValue(bKey, out TokenBucket bucket))
                _reliableBuckets[bKey] = bucket = new TokenBucket();
            int byteSize = 20 + (msg.Payload?.Length ?? 0);
            if (!bucket.TryConsume(nowMs, ReliablePktsPerSec, ReliableBytesPerSec, 2.0, byteSize))
            {
                DroppedByRateLimitCount++;
                return;
            }

            if (_plugins != null)
            {
                ModHookVerdict v = _plugins.EvaluateBeforeModPacketRelay(new ModPacketRelayHookContext
                {
                    SenderNetId = sender.NetId,
                    SenderPlayerId = sender.PlayerId,
                    ModId = msg.ModId,
                    MessageId = msg.MessageId,
                    RoutingTarget = msg.RoutingTarget,
                    Reliable = true,
                    PayloadBytes = msg.Payload?.Length ?? 0,
                });
                if (v.IsDenied) return;
            }

            if (msg.ModId == ScopedPageMirrorWire.ModId)
            {
                if (msg.MessageId == ScopedPageMirrorWire.RequestId && msg.RoutingTarget == ModRoutingTarget.ToWorldServer &&
                    sender.Stage == PeerJoinStage.Playing && msg.PeerNetId == sender.NetId && msg.ScopeRef == 0 &&
                    msg.Flags == ModPacketReliableMsg.FlagRequireSchemaMatch && msg.BubbleEpoch == sender.Routing.BubbleEpoch &&
                    senderSchema == ScopedPageMirrorWire.Schema && Array.Exists(senderMods, ScopedPageMirrorWire.IsRegistration) &&
                    MirrorRequest != null && ScopedPageMirrorWire.ReadRequest(msg.Payload, out var mirror))
                    MirrorRequest(sender, mirror, nowMs);
                else DroppedByAuthorityCount++;
                return; // private application namespace can never become an ordinary relay
            }

            if (msg.ModId == SealCrateWire.ModId)
            {
                if (msg.MessageId == SealCrateWire.RequestId && msg.RoutingTarget == ModRoutingTarget.ToWorldServer &&
                    sender.Stage == PeerJoinStage.Playing && msg.PeerNetId==sender.NetId && msg.ScopeRef==0 && msg.Flags==ModPacketReliableMsg.FlagRequireSchemaMatch && msg.BubbleEpoch==sender.Routing.BubbleEpoch && Array.Exists(sender.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>(),
                        e => e != null && e.ModId == msg.ModId && (e.NegotiatedFlags & SealCrateWire.Flag) != 0) &&
                    SealCrateRequest != null && SealCrateWire.TryRead(msg.Payload,out SealCrateWire.Request request))
                    SealCrateRequest(sender,request);
                else DroppedByAuthorityCount++;
                return;
            }

            if (sender.ReservesWorldOperation(msg.ModId, msg.MessageId))
            {
                if (msg.MessageId == ModWorldOperationWire.RequestId && msg.RoutingTarget == ModRoutingTarget.ToWorldServer &&
                    sender.Stage == PeerJoinStage.Playing && msg.PeerNetId == sender.NetId && msg.ScopeRef == 0 &&
                    msg.Flags == ModPacketReliableMsg.FlagRequireSchemaMatch && WorldOperationRequest != null &&
                    ModWorldOperationWire.TryRead(msg.Payload, out ModWorldOperationWire.Request op) && msg.BubbleEpoch == op.BubbleEpoch)
                    WorldOperationRequest(sender, msg.ModId, op);
                else DroppedByAuthorityCount++;
                return;
            }

            if(msg.ModId==VirtualCrewPayrollWire.Mod)
            {
                if(msg.MessageId==VirtualCrewPayrollWire.Ingress&&msg.RoutingTarget==ModRoutingTarget.ToWorldServer&&sender.Stage==PeerJoinStage.Playing&&
                    msg.PeerNetId==sender.NetId&&msg.ScopeRef==0&&msg.Flags==ModPacketReliableMsg.FlagRequireSchemaMatch&&
                    Array.Exists(sender.EffectiveModApis??Array.Empty<NegotiatedModApiEntry>(),x=>x!=null&&x.ModId==msg.ModId&&(x.NegotiatedFlags&VirtualCrewPayrollWire.Flag)!=0))
                    VirtualCrewRequest?.Invoke(sender,msg);
                else DroppedByAuthorityCount++;
                return; // A captain's profile cannot be relayed to another player or a world-global channel.
            }
            if (msg.ModId == SwapLureWire.ModId)
            {
                if (msg.RoutingTarget == ModRoutingTarget.ToWorldServer && sender.Stage == PeerJoinStage.Playing &&
                    (msg.MessageId == SwapLureWire.RequestId || msg.MessageId == SwapLureWire.QueryId || msg.MessageId == SwapLureWire.StatusId || msg.MessageId == SwapLureWire.ProjectionAckId) &&
                    msg.PeerNetId == sender.NetId && msg.ScopeRef == 0 && msg.Flags == ModPacketReliableMsg.FlagRequireSchemaMatch &&
                    senderBubble != null && senderBubble.BubbleId == sender.Routing.BubbleId && senderBubble.BubbleEpoch == sender.Routing.BubbleEpoch &&
                    msg.BubbleEpoch == senderBubble.BubbleEpoch && senderBubble.MemberNetIds.Contains(sender.NetId) &&
                    Array.Exists(sender.EffectiveModApis ?? Array.Empty<NegotiatedModApiEntry>(), e => e != null && e.ModId == msg.ModId && (e.NegotiatedFlags & SwapLureWire.Flag) != 0) &&
                    SwapLureRequest != null)
                    SwapLureRequest(sender, msg);
                else DroppedByAuthorityCount++;
                return; // Never relay client-supplied projections or receipts.
            }

            // Consume only the reserved opcodes of this negotiated product. Never relay
            // client-supplied acknowledgements or forward requests to another player.
            if (msg.ModId == ModConsumable.ModId &&
                (msg.MessageId == ModConsumable.RequestId || msg.MessageId == ModConsumable.ResponseId))
            {
                if (msg.MessageId == ModConsumable.RequestId && msg.RoutingTarget == ModRoutingTarget.ToWorldServer &&
                    sender.Stage == PeerJoinStage.Playing && senderMods != null &&
                    Array.Exists(senderMods, ModConsumable.IsCompatible) && ConsumableRequest != null &&
                    ModConsumable.TryRead(msg.Payload, out ModConsumable.Request operation))
                    ConsumableRequest(sender, operation);
                else DroppedByAuthorityCount++;
                return;
            }

            if (IsWorldContentMod?.Invoke(msg.ModId) == true &&
                (msg.MessageId == ModConsumable.RequestId || msg.MessageId == ModConsumable.ResponseId))
            {
                if (msg.MessageId == ModConsumable.RequestId && msg.RoutingTarget == ModRoutingTarget.ToWorldServer &&
                    sender.Stage == PeerJoinStage.Playing && WorldContentRequest != null &&
                    ModConsumable.TryReadWorldContent(msg.Payload, out ModConsumable.Request operation))
                    WorldContentRequest(sender, msg.ModId, operation);
                else DroppedByAuthorityCount++;
                return;
            }

            if (msg.RoutingTarget == ModRoutingTarget.ToWorldServer)
            {
                if (_plugins != null && _plugins.HasEndpoint(msg.ModId, out ushort epSchema) && epSchema == senderSchema)
                {
                    _plugins.DispatchModPacket(msg.ModId, ToSnapshot(sender), msg.MessageId, msg.Payload, reliable: true);
                }
                return;
            }

            bool requireMatch = (msg.Flags & ModPacketReliableMsg.FlagRequireSchemaMatch) != 0;
            bool includeSelf = (msg.Flags & ModPacketReliableMsg.FlagIncludeSelf) != 0;

            uint originalTarget = msg.PeerNetId;
            msg.PeerNetId = sender.NetId; // Anti-spoofing stamp

            switch (msg.RoutingTarget)
            {
                case ModRoutingTarget.ToBubbleLeader:
                    if (senderBubble == null || senderBubble.LeaderNetId == 0u) return;
                    if (msg.BubbleEpoch != 0u && msg.BubbleEpoch != senderBubble.BubbleEpoch)
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    if (sessionsByNetId.TryGetValue(senderBubble.LeaderNetId, out WorldClientSession leaderSess) &&
                        CanDeliverModToPeer(leaderSess, peerModsLookup(leaderSess), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf: true))
                    {
                        _transport.SendToPeer(leaderSess.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    }
                    break;

                case ModRoutingTarget.ToBubbleMembers:
                    if (senderBubble == null || !sender.Routing.IsBubbleLeader || senderBubble.LeaderNetId != sender.NetId)
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    if (msg.BubbleEpoch != 0u && msg.BubbleEpoch != senderBubble.BubbleEpoch)
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    SendToBubbleMembers(sender, senderBubble, sessionsByNetId, peerModsLookup, msg.ModId, senderSchema, requireMatch, includeSelf, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    break;

                case ModRoutingTarget.ToBoatSimulators:
                    if (senderBubble == null || !senderBubble.SimulatedBoatIndices.Contains(msg.ScopeRef))
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    if (msg.BubbleEpoch != 0u && msg.BubbleEpoch != senderBubble.BubbleEpoch)
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    if (sender.Routing.IsBubbleLeader && senderBubble.LeaderNetId == sender.NetId)
                    {
                        SendToBubbleMembers(sender, senderBubble, sessionsByNetId, peerModsLookup, msg.ModId, senderSchema, requireMatch, includeSelf, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    }
                    else if (sessionsByNetId.TryGetValue(senderBubble.LeaderNetId, out WorldClientSession boatLeader) &&
                             CanDeliverModToPeer(boatLeader, peerModsLookup(boatLeader), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf: false))
                    {
                        _transport.SendToPeer(boatLeader.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    }
                    break;

                case ModRoutingTarget.ToAllSessionPeers:
                    foreach (WorldClientSession other in sessionsByNetId.Values)
                    {
                        if (CanDeliverModToPeer(other, peerModsLookup(other), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf))
                            _transport.SendToPeer(other.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    }
                    break;

                case ModRoutingTarget.ToSpecificPlayer:
                    if (originalTarget != 0u && sessionsByNetId.TryGetValue(originalTarget, out WorldClientSession target) &&
                        CanDeliverModToPeer(target, peerModsLookup(target), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf: true))
                    {
                        _transport.SendToPeer(target.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, msg);
                    }
                    break;
            }
        }

        public void RouteUnreliablePacket(
            WorldClientSession sender,
            ModRegistrationRecord[] senderMods,
            ActiveBubble senderBubble,
            IReadOnlyDictionary<uint, WorldClientSession> sessionsByNetId,
            Func<WorldClientSession, ModRegistrationRecord[]> peerModsLookup,
            ModPacketUnreliableMsg msg,
            long nowMs)
        {
            if (sender == null || msg == null || msg.ModId == 0u || msg.ModId == ModStateStore.SystemPeerDirectoryModId)
            {
                DroppedByAuthorityCount++;
                return;
            }
            if (!TryGetNegotiatedSchema(senderMods, msg.ModId, out ushort senderSchema))
            {
                DroppedByAuthorityCount++;
                return;
            }

            if (msg.ModId == VirtualCrewPayrollWire.Mod || msg.ModId == ScopedPageMirrorWire.ModId || msg.ModId == SwapLureWire.ModId || msg.ModId == SealCrateWire.ModId || sender.ReservesWorldOperation(msg.ModId, msg.MessageId))
            { DroppedByAuthorityCount++; return; }

            if ((msg.ModId == ModConsumable.ModId || IsWorldContentMod?.Invoke(msg.ModId) == true) &&
                (msg.MessageId == ModConsumable.RequestId || msg.MessageId == ModConsumable.ResponseId))
            {
                DroppedByAuthorityCount++;
                return;
            }

            int byteSize = 20 + (msg.Payload?.Length ?? 0);
            if (!_peerTotalUnreliableBuckets.TryGetValue(sender.SessionId, out TokenBucket totalBucket))
                _peerTotalUnreliableBuckets[sender.SessionId] = totalBucket = new TokenBucket();
            if (!totalBucket.TryConsume(nowMs, UnreliableTotalPktsPerSecPerPeer, 128 * 1024, 1.5, byteSize))
            {
                DroppedByRateLimitCount++;
                return;
            }

            var bKey = new PeerModBucketKey { SessionId = sender.SessionId, ModId = msg.ModId };
            if (!_unreliableBuckets.TryGetValue(bKey, out TokenBucket bucket))
                _unreliableBuckets[bKey] = bucket = new TokenBucket();
            if (!bucket.TryConsume(nowMs, UnreliablePktsPerSec, UnreliableBytesPerSec, 1.5, byteSize))
            {
                DroppedByRateLimitCount++;
                return;
            }

            if (_plugins != null)
            {
                ModHookVerdict v = _plugins.EvaluateBeforeModPacketRelay(new ModPacketRelayHookContext
                {
                    SenderNetId = sender.NetId,
                    SenderPlayerId = sender.PlayerId,
                    ModId = msg.ModId,
                    MessageId = msg.MessageId,
                    RoutingTarget = msg.RoutingTarget,
                    Reliable = false,
                    PayloadBytes = msg.Payload?.Length ?? 0,
                });
                if (v.IsDenied) return;
            }

            if (msg.RoutingTarget == ModRoutingTarget.ToWorldServer)
            {
                if (_plugins != null && _plugins.HasEndpoint(msg.ModId, out ushort epSchema) && epSchema == senderSchema)
                    _plugins.DispatchModPacket(msg.ModId, ToSnapshot(sender), msg.MessageId, msg.Payload, reliable: false);
                return;
            }

            bool hasRange = (msg.Flags & ModPacketUnreliableMsg.FlagHasProximityRange) != 0 && msg.ProximityMeters > 0;
            float maxDistSq = hasRange ? (float)msg.ProximityMeters * msg.ProximityMeters : float.MaxValue;
            bool includeSelf = (msg.Flags & ModPacketUnreliableMsg.FlagIncludeSelf) != 0;
            bool requireMatch = (msg.Flags & ModPacketUnreliableMsg.FlagRequireSchemaMatch) != 0;

            uint originalTarget = msg.PeerNetId;
            msg.PeerNetId = sender.NetId; // Anti-spoofing stamp

            switch (msg.RoutingTarget)
            {
                case ModRoutingTarget.ToBubbleLeader:
                    if (senderBubble == null || senderBubble.LeaderNetId == 0u) return;
                    if (sessionsByNetId.TryGetValue(senderBubble.LeaderNetId, out WorldClientSession leader) &&
                        CanDeliverModToPeer(leader, peerModsLookup(leader), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf: true))
                    {
                        _transport.SendToPeer(leader.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg);
                    }
                    break;

                case ModRoutingTarget.ToBubbleMembers:
                    if (senderBubble == null || !sender.Routing.IsBubbleLeader || senderBubble.LeaderNetId != sender.NetId)
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    SendToBubbleMembers(sender, senderBubble, sessionsByNetId, peerModsLookup, msg.ModId, senderSchema, requireMatch, includeSelf, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg, hasRange ? maxDistSq : -1f);
                    break;

                case ModRoutingTarget.ToBoatSimulators:
                    if (senderBubble == null || !senderBubble.SimulatedBoatIndices.Contains(msg.BoatOrRangeRef))
                    {
                        DroppedByAuthorityCount++;
                        return;
                    }
                    if (sender.Routing.IsBubbleLeader && senderBubble.LeaderNetId == sender.NetId)
                    {
                        SendToBubbleMembers(sender, senderBubble, sessionsByNetId, peerModsLookup, msg.ModId, senderSchema, requireMatch, includeSelf, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg, hasRange ? maxDistSq : -1f);
                    }
                    else if (sessionsByNetId.TryGetValue(senderBubble.LeaderNetId, out WorldClientSession unrelBoatLeader) &&
                             CanDeliverModToPeer(unrelBoatLeader, peerModsLookup(unrelBoatLeader), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf: false))
                    {
                        _transport.SendToPeer(unrelBoatLeader.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg);
                    }
                    break;

                case ModRoutingTarget.ToNearbyPeers:
                    if (senderBubble == null) return;
                    SendToBubbleMembers(sender, senderBubble, sessionsByNetId, peerModsLookup, msg.ModId, senderSchema, requireMatch, includeSelf, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg, hasRange ? maxDistSq : (RelayRouter.NormalVoiceRangeMeters * RelayRouter.NormalVoiceRangeMeters));
                    break;

                case ModRoutingTarget.ToAllSessionPeers:
                    foreach (WorldClientSession other in sessionsByNetId.Values)
                    {
                        if (CanDeliverModToPeer(other, peerModsLookup(other), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf))
                            _transport.SendToPeer(other.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg);
                    }
                    break;

                case ModRoutingTarget.ToSpecificPlayer:
                    if (originalTarget != 0u && sessionsByNetId.TryGetValue(originalTarget, out WorldClientSession target) &&
                        CanDeliverModToPeer(target, peerModsLookup(target), msg.ModId, msg.MessageId, senderSchema, requireMatch, sender.NetId, includeSelf: true))
                    {
                        _transport.SendToPeer(target.SessionId, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, msg);
                    }
                    break;
            }
        }

        public void RouteStreamChunk(
            WorldClientSession sender,
            ModRegistrationRecord[] senderMods,
            ActiveBubble senderBubble,
            IReadOnlyDictionary<uint, WorldClientSession> sessionsByNetId,
            Func<WorldClientSession, ModRegistrationRecord[]> peerModsLookup,
            ModStreamChunkMsg chunk,
            long nowMs)
        {
            if (sender == null || chunk == null || chunk.ModId == 0u ||
                chunk.ModId == ScopedPageMirrorWire.ModId || chunk.ModId == ModStateStore.SystemPeerDirectoryModId ||
                !TryGetNegotiatedSchema(senderMods, chunk.ModId, out ushort senderSchema))
            {
                DroppedByAuthorityCount++;
                return;
            }

            var sKey = new PeerStreamKey { SenderNetId = sender.NetId, StreamId = chunk.StreamId };

            if (chunk.Stage == ModStreamStage.Abort)
            {
                if (_activeStreams.TryGetValue(sKey, out InboundStreamTrack abortTrack))
                {
                    if (abortTrack.HeaderVerifiedAndForwarded)
                        SendAbortToTargetsOnly(abortTrack, chunk.ChunkIndex);
                    DisposeStreamTrack(abortTrack);
                    _activeStreams.Remove(sKey);
                }
                return;
            }

            if (!_peerStreamBuckets.TryGetValue(sender.SessionId, out TokenBucket streamBucket))
                _peerStreamBuckets[sender.SessionId] = streamBucket = new TokenBucket();
            int chunkWireCost = 48 + (chunk.Data?.Length ?? 0);
            if (!streamBucket.TryConsume(nowMs, StreamFramesPerSecPerPeer, StreamBytesPerSecPerPeer, 2.0, chunkWireCost))
            {
                DroppedByRateLimitCount++;
                if ((chunk.Stage == ModStreamStage.Data || chunk.Stage == ModStreamStage.End) &&
                    _activeStreams.TryGetValue(sKey, out InboundStreamTrack rateAbortTrack))
                {
                    RelayStreamAbort(sender, rateAbortTrack, chunk);
                    DisposeStreamTrack(rateAbortTrack);
                    _activeStreams.Remove(sKey);
                }
                else if (chunk.Stage == ModStreamStage.Begin)
                {
                    SendAbortToSender(sender, chunk);
                }
                return;
            }

            if (chunk.Stage == ModStreamStage.CreditAck)
            {
                if (chunk.PeerNetId == 0u || chunk.PeerNetId == sender.NetId ||
                    !sessionsByNetId.TryGetValue(chunk.PeerNetId, out WorldClientSession ackTarget) ||
                    !CanDeliverModToPeer(ackTarget, peerModsLookup(ackTarget), chunk.ModId, senderSchema, requireSchemaMatch: true, sender.NetId, includeSelf: false))
                {
                    DroppedByAuthorityCount++;
                    return;
                }
                chunk.PeerNetId = sender.NetId;
                _transport.SendToPeer(ackTarget.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, chunk);
                return;
            }

            if (chunk.Stage == ModStreamStage.Begin)
            {
                if (_activeStreams.ContainsKey(sKey))
                {
                    RejectedStreamsCount++;
                    return;
                }

                int peerActive = 0;
                foreach (var kv in _activeStreams)
                    if (kv.Value.OwnerSessionId == sender.SessionId) peerActive++;
                if (peerActive >= MaxInboundStreamsPerPeer)
                {
                    RejectedStreamsCount++;
                    SendAbortToSender(sender, chunk);
                    return;
                }

                if (!ModStreamInspector.ValidateBeginPayload(chunk.MediaKind, chunk.Data, chunk.TotalBytes, chunk.HeaderSha256, out _))
                {
                    RejectedStreamsCount++;
                    SendAbortToSender(sender, chunk);
                    return;
                }

                System.Text.Decoder utf8Decoder = null;
                if (chunk.MediaKind == ModMediaKind.Utf8Json)
                {
                    utf8Decoder = new System.Text.UTF8Encoding(false, true).GetDecoder();
                    if (!ModStreamInspector.ValidateUtf8JsonChunk(utf8Decoder, chunk.Data, flush: (uint)chunk.Data.Length == chunk.TotalBytes, out _))
                    {
                        RejectedStreamsCount++;
                        SendAbortToSender(sender, chunk);
                        return;
                    }
                }

                var targets = ResolveStreamTargets(sender, senderBubble, sessionsByNetId, peerModsLookup, chunk.ModId, senderSchema, chunk.PeerNetId);
                SHA256 hasher = SHA256.Create();
                if (chunk.Data.Length > 0)
                    hasher.TransformBlock(chunk.Data, 0, chunk.Data.Length, null, 0);

                var headerAccum = new MemoryStream(Math.Min((int)chunk.TotalBytes, ModStreamInspector.HeaderInspectBytes));
                AppendUpToHeaderLimit(headerAccum, chunk.Data);

                var track = new InboundStreamTrack
                {
                    OwnerSessionId = sender.SessionId,
                    Key = sKey,
                    ModId = chunk.ModId,
                    TotalBytes = chunk.TotalBytes,
                    MediaKind = chunk.MediaKind,
                    ExpectedSha256 = (byte[])chunk.HeaderSha256.Clone(),
                    ReceivedBytes = (uint)chunk.Data.Length,
                    ExpectedNextChunk = 1,
                    LastActivityMs = nowMs,
                    Hasher = hasher,
                    TargetNetId = chunk.PeerNetId,
                    Targets = targets,
                    HeaderAccum = headerAccum,
                    PreInspectChunks = new List<ModStreamChunkMsg>(),
                    HeaderVerifiedAndForwarded = false,
                    Utf8JsonDecoder = utf8Decoder,
                };
                _activeStreams[sKey] = track;

                track.PreInspectChunks.Add(CloneChunkWithSender(chunk, sender.NetId));
                if (!TryVerifyOrForwardPreInspect(sender, track, chunk))
                {
                    RejectedStreamsCount++;
                    RelayStreamAbort(sender, track, chunk);
                    DisposeStreamTrack(track);
                    _activeStreams.Remove(sKey);
                }
                return;
            }

            if (!_activeStreams.TryGetValue(sKey, out InboundStreamTrack existing))
            {
                RejectedStreamsCount++;
                return;
            }

            if (chunk.Stage == ModStreamStage.Data)
            {
                if (chunk.ModId != existing.ModId || chunk.ChunkIndex != existing.ExpectedNextChunk ||
                    chunk.Data == null || chunk.Data.Length == 0 ||
                    (long)existing.ReceivedBytes + chunk.Data.Length > existing.TotalBytes)
                {
                    RejectedStreamsCount++;
                    RelayStreamAbort(sender, existing, chunk);
                    DisposeStreamTrack(existing);
                    _activeStreams.Remove(sKey);
                    return;
                }

                if (existing.MediaKind == ModMediaKind.Utf8Json &&
                    !ModStreamInspector.ValidateUtf8JsonChunk(existing.Utf8JsonDecoder, chunk.Data, flush: false, out _))
                {
                    RejectedStreamsCount++;
                    RelayStreamAbort(sender, existing, chunk);
                    DisposeStreamTrack(existing);
                    _activeStreams.Remove(sKey);
                    return;
                }

                existing.Hasher.TransformBlock(chunk.Data, 0, chunk.Data.Length, null, 0);
                existing.ReceivedBytes += (uint)chunk.Data.Length;
                existing.ExpectedNextChunk++;
                existing.LastActivityMs = nowMs;

                if (!existing.HeaderVerifiedAndForwarded)
                {
                    if (existing.PreInspectChunks.Count >= MaxPreInspectChunks)
                    {
                        RejectedStreamsCount++;
                        RelayStreamAbort(sender, existing, chunk);
                        DisposeStreamTrack(existing);
                        _activeStreams.Remove(sKey);
                        return;
                    }

                    AppendUpToHeaderLimit(existing.HeaderAccum, chunk.Data);
                    existing.PreInspectChunks.Add(CloneChunkWithSender(chunk, sender.NetId));
                    if (!TryVerifyOrForwardPreInspect(sender, existing, chunk))
                    {
                        RejectedStreamsCount++;
                        RelayStreamAbort(sender, existing, chunk);
                        DisposeStreamTrack(existing);
                        _activeStreams.Remove(sKey);
                    }
                    return;
                }

                chunk.PeerNetId = sender.NetId;
                for (int i = 0; i < existing.Targets.Count; i++)
                    _transport.SendToPeer(existing.Targets[i].SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, chunk);
                return;
            }

            if (chunk.Stage == ModStreamStage.End)
            {
                bool validEnd = chunk.ModId == existing.ModId && existing.ReceivedBytes == existing.TotalBytes;
                if (validEnd && existing.MediaKind == ModMediaKind.Utf8Json)
                    validEnd = ModStreamInspector.ValidateUtf8JsonChunk(existing.Utf8JsonDecoder, Array.Empty<byte>(), flush: true, out _);
                if (validEnd && !existing.HeaderVerifiedAndForwarded)
                    validEnd = TryVerifyOrForwardPreInspect(sender, existing, chunk);

                bool shaOk = false;
                if (validEnd)
                {
                    existing.Hasher.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    byte[] actualHash = existing.Hasher.Hash;
                    shaOk = ConstantTimeEqual(actualHash, existing.ExpectedSha256);
                }

                if (!shaOk)
                {
                    RejectedStreamsCount++;
                    RelayStreamAbort(sender, existing, chunk);
                }
                else
                {
                    chunk.PeerNetId = sender.NetId;
                    for (int i = 0; i < existing.Targets.Count; i++)
                        _transport.SendToPeer(existing.Targets[i].SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, chunk);
                }

                DisposeStreamTrack(existing);
                _activeStreams.Remove(sKey);
            }
        }

        private List<WorldClientSession> ResolveStreamTargets(
            WorldClientSession sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, WorldClientSession> sessionsByNetId,
            Func<WorldClientSession, ModRegistrationRecord[]> peerModsLookup,
            uint modId,
            ushort senderSchema,
            uint requestedTargetNetId)
        {
            var targets = new List<WorldClientSession>();
            if (requestedTargetNetId != 0u)
            {
                if (sessionsByNetId.TryGetValue(requestedTargetNetId, out WorldClientSession one) &&
                    CanDeliverModToPeer(one, peerModsLookup(one), modId, senderSchema, requireSchemaMatch: true, sender.NetId, includeSelf: false))
                    targets.Add(one);
                return targets;
            }
            if (bubble == null) return targets;
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                if (sessionsByNetId.TryGetValue(bubble.MemberNetIds[i], out WorldClientSession member) &&
                    CanDeliverModToPeer(member, peerModsLookup(member), modId, senderSchema, requireSchemaMatch: true, sender.NetId, includeSelf: false))
                    targets.Add(member);
            }
            return targets;
        }

        private void SendAbortToSender(WorldClientSession sender, ModStreamChunkMsg src)
        {
            _transport.SendToPeer(sender.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new ModStreamChunkMsg
            {
                ModId = src.ModId,
                StreamId = src.StreamId,
                PeerNetId = 1u,
                Stage = ModStreamStage.Abort,
                MediaKind = src.MediaKind,
                TotalBytes = src.TotalBytes,
                ChunkIndex = src.ChunkIndex,
            });
        }

        private static void AppendUpToHeaderLimit(MemoryStream accum, byte[] data)
        {
            if (accum == null || data == null || data.Length == 0) return;
            int remaining = ModStreamInspector.HeaderInspectBytes - (int)accum.Length;
            if (remaining <= 0) return;
            int count = Math.Min(remaining, data.Length);
            accum.Write(data, 0, count);
        }

        private static ModStreamChunkMsg CloneChunkWithSender(ModStreamChunkMsg src, uint senderNetId)
        {
            return new ModStreamChunkMsg
            {
                ModId = src.ModId,
                StreamId = src.StreamId,
                PeerNetId = senderNetId,
                Stage = src.Stage,
                MediaKind = src.MediaKind,
                TotalBytes = src.TotalBytes,
                ChunkIndex = src.ChunkIndex,
                HeaderSha256 = src.HeaderSha256 != null ? (byte[])src.HeaderSha256.Clone() : Array.Empty<byte>(),
                Data = src.Data != null ? (byte[])src.Data.Clone() : Array.Empty<byte>(),
            };
        }

        private bool TryVerifyOrForwardPreInspect(WorldClientSession sender, InboundStreamTrack track, ModStreamChunkMsg latestChunk)
        {
            if (track.HeaderVerifiedAndForwarded) return true;
            uint targetInspectBytes = Math.Min(track.TotalBytes, (uint)ModStreamInspector.HeaderInspectBytes);
            bool readyToForward = track.ReceivedBytes >= targetInspectBytes;
            bool shouldInspectNow = readyToForward || track.HeaderAccum.Length >= 262;
            if (!shouldInspectNow) return true;

            byte[] headerBytes = track.HeaderAccum.ToArray();
            if (!ModStreamInspector.ValidatePrefixAndContent(track.MediaKind, headerBytes, isComplete: (uint)headerBytes.Length == track.TotalBytes, out _))
                return false;

            if (!readyToForward) return true;

            track.HeaderVerifiedAndForwarded = true;
            for (int c = 0; c < track.PreInspectChunks.Count; c++)
            {
                ModStreamChunkMsg queued = track.PreInspectChunks[c];
                for (int i = 0; i < track.Targets.Count; i++)
                    _transport.SendToPeer(track.Targets[i].SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, queued);
            }
            track.PreInspectChunks.Clear();
            track.HeaderAccum.Dispose();
            track.HeaderAccum = null;
            return true;
        }

        private static void DisposeStreamTrack(InboundStreamTrack track)
        {
            if (track == null) return;
            track.Hasher?.Dispose();
            track.Hasher = null;
            track.HeaderAccum?.Dispose();
            track.HeaderAccum = null;
            track.PreInspectChunks?.Clear();
        }

        private void SendAbortToTargetsOnly(InboundStreamTrack track, ushort chunkIndex)
        {
            var abort = new ModStreamChunkMsg
            {
                ModId = track.ModId,
                StreamId = track.Key.StreamId,
                PeerNetId = track.Key.SenderNetId,
                Stage = ModStreamStage.Abort,
                MediaKind = track.MediaKind,
                TotalBytes = track.TotalBytes,
                ChunkIndex = chunkIndex,
            };
            for (int i = 0; i < track.Targets.Count; i++)
            {
                WorldClientSession target = track.Targets[i];
                if (target != null && target.Stage == PeerJoinStage.Playing)
                    _transport.SendToPeer(target.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, abort);
            }
        }

        private void RelayStreamAbort(WorldClientSession sender, InboundStreamTrack track, ModStreamChunkMsg src)
        {
            var abort = new ModStreamChunkMsg
            {
                ModId = track.ModId,
                StreamId = track.Key.StreamId,
                PeerNetId = sender.NetId,
                Stage = ModStreamStage.Abort,
                MediaKind = track.MediaKind,
                TotalBytes = track.TotalBytes,
                ChunkIndex = src.ChunkIndex,
            };
            SendAbortToSender(sender, abort);
            if (track.HeaderVerifiedAndForwarded)
            {
                for (int i = 0; i < track.Targets.Count; i++)
                {
                    WorldClientSession target = track.Targets[i];
                    if (target != null && target.Stage == PeerJoinStage.Playing)
                        _transport.SendToPeer(target.SessionId, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, abort);
                }
            }
        }

        private void SendToBubbleMembers(
            WorldClientSession sender,
            ActiveBubble bubble,
            IReadOnlyDictionary<uint, WorldClientSession> sessionsByNetId,
            Func<WorldClientSession, ModRegistrationRecord[]> peerModsLookup,
            uint modId,
            ushort senderSchema,
            bool requireMatch,
            bool includeSelf,
            byte channel,
            DeliveryMethod method,
            INetMessage msg,
            float maxDistSq = -1f)
        {
            for (int i = 0; i < bubble.MemberNetIds.Count; i++)
            {
                uint targetNetId = bubble.MemberNetIds[i];
                if (!sessionsByNetId.TryGetValue(targetNetId, out WorldClientSession member)) continue;
                ushort message = msg is ModPacketReliableMsg rel ? rel.MessageId : ((ModPacketUnreliableMsg)msg).MessageId;
                if (!CanDeliverModToPeer(member, peerModsLookup(member), modId, message, senderSchema, requireMatch, sender.NetId, includeSelf))
                    continue;
                if (maxDistSq >= 0f && (member.Routing.RealPos - sender.Routing.RealPos).sqrMagnitude > maxDistSq)
                    continue;
                _transport.SendToPeer(member.SessionId, channel, method, msg);
            }
        }

        // Legacy peers may still use the same numbers. Never forward their payload into
        // a recipient's negotiated operation channel, even in a mixed-version bubble.
        private static bool CanDeliverModToPeer(WorldClientSession target, ModRegistrationRecord[] targetMods,
            uint modId, ushort messageId, ushort schema, bool requireMatch, uint sender, bool includeSelf) =>
            CanDeliverModToPeer(target, targetMods, modId, schema, requireMatch, sender, includeSelf) &&
            !target.ReservesWorldOperation(modId, messageId);

        public static bool CanDeliverModToPeer(
            WorldClientSession target,
            ModRegistrationRecord[] targetMods,
            uint modId,
            ushort requiredSchemaVersion,
            bool requireSchemaMatch,
            uint senderNetId,
            bool includeSelf)
        {
            if (target == null || target.Stage != PeerJoinStage.Playing) return false;
            if (!includeSelf && target.NetId == senderNetId) return false;
            if (ModWorldPolicy.IsInactive(target.EffectiveModApis, modId)) return false;
            if (!requireSchemaMatch) return true;
            return TryGetNegotiatedSchema(targetMods, modId, out ushort targetSchema) && targetSchema == requiredSchemaVersion;
        }

        private static bool TryGetNegotiatedSchema(ModRegistrationRecord[] list, uint modId, out ushort schemaVersion)
        {
            if (list != null)
            {
                for (int i = 0; i < list.Length; i++)
                {
                    if (list[i] != null && list[i].ModId == modId)
                    {
                        schemaVersion = list[i].SchemaVersion == 0 ? (ushort)1 : list[i].SchemaVersion;
                        return true;
                    }
                }
            }
            schemaVersion = 0;
            return false;
        }

        private static PeerSessionSnapshot ToSnapshot(WorldClientSession s) => new PeerSessionSnapshot
        {
            SessionId = s.SessionId,
            NetId = s.NetId,
            PlayerId = s.PlayerId,
            PlayerName = s.PlayerName,
            BubbleId = s.Routing.BubbleId,
            IsBubbleLeader = s.Routing.IsBubbleLeader,
            AboardBoatIndex = s.AboardBoatIndex == ushort.MaxValue ? (ushort)0 : s.AboardBoatIndex,
            PingMs = s.PingMs,
            RealX = s.Routing.RealPos.x,
            RealY = s.Routing.RealPos.y,
            RealZ = s.Routing.RealPos.z,
        };

        private static bool ConstantTimeEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
