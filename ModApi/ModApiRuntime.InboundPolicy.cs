using System;
using System.Collections.Generic;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        // Keep inbound data bounded even while startup defers callbacks. State, session and
        // transaction notifications do not consume the lossy packet/stream budget.
        private static readonly InboundDataCallbackBudget DataCallbackBudget =
            new InboundDataCallbackBudget(512, 4 * ModStreamInspector.MaxStreamTotalBytes);
        private const int MaxInboundStreamCount = 16;
        private const int MaxInboundStreamBytes = 8 * ModStreamInspector.MaxStreamTotalBytes;

        // Sum declared sizes, not MemoryStream.Length. The dictionary itself is bounded,
        // so completion, timeout, cancellation and detach automatically return their budget.
        private static bool CanOpenStreamLocked(uint sender, uint bytes, Dictionary<ulong, InboundStreamBuffer> streams)
        {
            if (streams.Count >= MaxInboundStreamCount) return false;
            long total = bytes;
            int bySender = 0;
            foreach (var active in streams.Values)
            {
                total += active.TotalBytes;
                if (active.SenderNetId == sender && ++bySender >= ModApiRouter.MaxInboundStreamsPerPeer)
                    return false;
            }
            return total <= MaxInboundStreamBytes;
        }

        // The relay needs only metadata. An optional mod may be absent on the transit host.
        private static readonly Dictionary<ulong, InboundStreamBuffer> RelayStreams =
            new Dictionary<ulong, InboundStreamBuffer>();

        private static void DropStreamLocked(Dictionary<ulong, InboundStreamBuffer> streams, ulong key)
        {
            if (streams.TryGetValue(key, out InboundStreamBuffer record))
            {
                streams.Remove(key);
                record.Buffer?.Dispose();
            }
        }

        private static void PruneStreamsLocked(Dictionary<ulong, InboundStreamBuffer> streams, float now, uint leaving = 0)
        {
            List<ulong> dead = null;
            foreach (var entry in streams)
            {
                if (leaving != 0 ? entry.Value.SenderNetId != leaving && entry.Value.TargetNetId != leaving :
                    now - entry.Value.LastActivityRealtime <= ModApiRouter.StreamIdleTimeoutMs / 1000f)
                    continue;
                if (dead == null) dead = new List<ulong>();
                dead.Add(entry.Key);
            }
            if (dead != null)
                for (int i = 0; i < dead.Count; i++) DropStreamLocked(streams, dead[i]);
        }

        private static ushort P2PSchemaLocked(uint player, uint modId)
        {
            if (player != 1u) return Endpoints.PeerSchema(player, modId);
            return HandlesById.TryGetValue(modId, out ModHandle local) ? local.SchemaVersion : (ushort)0;
        }

        private static bool RecipientMatches(uint player, uint modId, ushort senderSchema, bool requireMatch)
        {
            if (!requireMatch) return true;
            lock (Sync) return senderSchema != 0 && P2PSchemaLocked(player, modId) == senderSchema;
        }

        private static bool AdmitPacket(uint sender, uint modId, bool reliable, int payloadBytes, out ushort schema)
        {
            lock (Sync)
            {
                schema = P2PSchemaLocked(sender, modId);
                if (schema == 0) return false;
                if (sender == 1u) return true;
                if (!P2PRemotePeers.TryGetValue(sender, out P2PRemotePeerInfo peer)) return false;
                long now = FallbackClock.ElapsedMilliseconds;
                return reliable
                    ? peer.Reliable.TryConsume(now, ModApiRouter.ReliablePktsPerSec,
                        ModApiRouter.ReliableBytesPerSec, 2.0, payloadBytes + 32)
                    : peer.Unreliable.TryConsume(now, ModApiRouter.UnreliablePktsPerSec,
                        ModApiRouter.UnreliableBytesPerSec, 1.5, payloadBytes + 24);
            }
        }

        private static bool WithinNearbyRange(CoopBehaviour coop, uint sender, uint recipient, ModPacketUnreliableMsg msg)
        {
            if (msg.RoutingTarget != ModRoutingTarget.ToNearbyPeers) return true;
            if (coop.Players == null || !coop.Players.TryGetPlacedPlayerRealPos(sender, out Vector3 from) ||
                !coop.Players.TryGetPlacedPlayerRealPos(recipient, out Vector3 to)) return false;
            float range = (msg.Flags & ModPacketUnreliableMsg.FlagHasProximityRange) != 0
                ? msg.ProximityMeters : RelayRouter.NormalVoiceRangeMeters;
            return (to - from).sqrMagnitude <= range * range;
        }

        // P2P receives decoded objects, not a raw segment. Include all value and scene-key bytes.
        private static bool AdmitStateWriteLocked(P2PRemotePeerInfo peer, ModStateWriteMsg msg, long now)
        {
            int bytes = 27;
            if (msg.Ops != null)
            {
                foreach (var op in msg.Ops)
                {
                    if (op == null) return false;
                    bytes += 36 + (op.Value?.Length ?? 0) + Encoding.UTF8.GetByteCount(op.EntitySceneKey ?? "");
                }
            }
            return peer.StateWrites.TryConsume(now, ModApiRouter.StateWritesPerSecPerPeer,
                256 * 1024, 2.0, bytes);
        }

        private static bool AdmitRelayStream(ModStreamChunkMsg chunk, uint sender, uint target, out ushort schema)
        {
            lock (Sync)
            {
                schema = P2PSchemaLocked(sender, chunk.ModId);
                if (schema == 0) return false;
                if (sender == 1u) return true;
                if (!P2PRemotePeers.TryGetValue(sender, out P2PRemotePeerInfo peer)) return false;
                ulong key = ((ulong)sender << 32) | chunk.StreamId;
                int length = chunk.Data?.Length ?? 0;
                if (!peer.StreamFrames.TryConsume(FallbackClock.ElapsedMilliseconds, ModApiRouter.StreamFramesPerSecPerPeer,
                    ModApiRouter.StreamBytesPerSecPerPeer, 2.0, length + 64))
                {
                    if (chunk.Stage != ModStreamStage.Begin && chunk.Stage != ModStreamStage.CreditAck)
                    {
                        DropStreamLocked(RelayStreams, key);
                        DropStreamLocked(InboundStreams, key);
                    }
                    return false;
                }
                if (chunk.Stage == ModStreamStage.CreditAck) return target != 0u;
                if (chunk.Stage == ModStreamStage.Begin)
                {
                    if (RelayStreams.ContainsKey(key) || !CanOpenStreamLocked(sender, chunk.TotalBytes, RelayStreams) ||
                        !ModStreamInspector.ValidateBeginPayload(chunk.MediaKind, chunk.Data, chunk.TotalBytes, chunk.HeaderSha256, out _))
                        return false;
                    RelayStreams[key] = new InboundStreamBuffer
                    {
                        ModId = chunk.ModId, StreamId = chunk.StreamId, SenderNetId = sender,
                        TargetNetId = target, MediaKind = chunk.MediaKind, TotalBytes = chunk.TotalBytes,
                        ReceivedBytes = (uint)length, ExpectedNextChunk = 1, LastActivityRealtime = SafeRealtime(),
                    };
                    return true;
                }
                if (!RelayStreams.TryGetValue(key, out InboundStreamBuffer active) ||
                    active.ModId != chunk.ModId || active.TargetNetId != target) return false;
                if (chunk.Stage == ModStreamStage.Abort)
                {
                    RelayStreams.Remove(key);
                    return true;
                }
                if (chunk.Stage == ModStreamStage.Data && active.ExpectedNextChunk == chunk.ChunkIndex &&
                    active.MediaKind == chunk.MediaKind && active.TotalBytes == chunk.TotalBytes &&
                    active.ReceivedBytes + length <= active.TotalBytes)
                {
                    active.ReceivedBytes += (uint)length;
                    active.ExpectedNextChunk++;
                    active.LastActivityRealtime = SafeRealtime();
                    return true;
                }
                RelayStreams.Remove(key);
                if (chunk.Stage == ModStreamStage.End && active.ReceivedBytes == active.TotalBytes) return true;
                DropStreamLocked(InboundStreams, key);
                return false;
            }
        }
    }
}
