using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.ModApi
{
    internal static partial class ModApiRuntime
    {
        // ---- Inbound Wire Message Dispatch ---------------------------------

        internal static bool HandleWireMessage(MsgType type, INetMessage raw, NetPeer fromPeer)
        {
            switch (type)
            {
                case MsgType.ModPacketReliable:
                    OnReliablePacket(raw as ModPacketReliableMsg, fromPeer);
                    return true;
                case MsgType.ModPacketUnreliable:
                    OnUnreliablePacket(raw as ModPacketUnreliableMsg, fromPeer);
                    return true;
                case MsgType.ModStateWrite:
                    OnP2PModStateWrite(raw as ModStateWriteMsg, fromPeer);
                    return true;
                case MsgType.ModStateDelta:
                    OnModStateDelta(raw as ModStateDeltaMsg);
                    return true;
                case MsgType.ModStateBaseline:
                    OnModStateBaseline(raw as ModStateBaselineMsg);
                    return true;
                case MsgType.ModStreamChunk:
                    OnStreamChunk(raw as ModStreamChunkMsg, fromPeer);
                    return true;
                default:
                    return false;
            }
        }

        internal static bool OnOperationReceipt(OperationReceiptMsg receipt)
        {
            if (receipt == null || receipt.ClientRequestGuid == Guid.Empty)
                return false;

            PendingTxEntry pending;
            lock (Sync)
            {
                if (!PendingTransactions.TryGetValue(receipt.ClientRequestGuid, out pending))
                    return false;
                PendingTransactions.Remove(receipt.ClientRequestGuid);
            }

            if (pending.Callback == null)
                return true;

            var status = Enum.IsDefined(typeof(OperationReceiptStatus), receipt.Status)
                ? (OperationReceiptStatus)receipt.Status
                : OperationReceiptStatus.Rejected;
            uint[] revs = Array.Empty<uint>();
            string err = "";
            if (status == OperationReceiptStatus.Applied ||
                status == OperationReceiptStatus.DuplicateCached ||
                status == OperationReceiptStatus.Conflict)
            {
                revs = ModStateStore.DecodeTransactionResultPayload(receipt.ResultPayload);
                if (status == OperationReceiptStatus.Conflict)
                    err = "CAS revision conflict.";
            }
            else if (receipt.ResultPayload != null && receipt.ResultPayload.Length > 0)
            {
                err = Encoding.UTF8.GetString(receipt.ResultPayload);
            }

            var res = new ModTransactionResult(receipt.ClientRequestGuid, receipt.OperationId, status, revs, err);
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = pending.Mod,
                    Site = "TransactionReceipt",
                    Invoke = () => pending.Callback(res),
                });
            }
            return true;
        }

        private static void OnReliablePacket(ModPacketReliableMsg msg, NetPeer fromPeer)
        {
            if (msg == null || msg.ModId == 0u) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (senderNet != 0u && senderNet != 1u)
                {
                    uint explicitTarget = msg.PeerNetId;
                    msg.PeerNetId = senderNet;
                    RelayP2PReliableFromPeer(msg, senderNet, explicitTarget);
                    return;
                }
            }

            if (!TryGetHandleById(msg.ModId, out ModHandle handle)) return;
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!handle.ReliableHandlers.TryGetValue(msg.MessageId, out handler))
                    return;
            }

            IAuthorityContext auth = GetAuthority();
            var ctx = new ModPacketContext(
                msg.PeerNetId,
                msg.ModId,
                msg.MessageId,
                reliable: true,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleId : 0u,
                msg.BubbleEpoch);
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "ReliablePacket#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void OnUnreliablePacket(ModPacketUnreliableMsg msg, NetPeer fromPeer)
        {
            if (msg == null || msg.ModId == 0u) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (senderNet != 0u && senderNet != 1u)
                {
                    uint explicitTarget = msg.PeerNetId;
                    msg.PeerNetId = senderNet;
                    RelayP2PUnreliableFromPeer(msg, senderNet, explicitTarget);
                    return;
                }
            }

            if (!TryGetHandleById(msg.ModId, out ModHandle handle)) return;
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!handle.UnreliableHandlers.TryGetValue(msg.MessageId, out handler))
                    return;
            }

            IAuthorityContext auth = GetAuthority();
            var ctx = new ModPacketContext(
                msg.PeerNetId,
                msg.ModId,
                msg.MessageId,
                reliable: false,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleId : 0u,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleEpoch : 0u);
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "UnreliablePacket#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void OnP2PModStateWrite(ModStateWriteMsg msg, NetPeer fromPeer)
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null || coop.Net == null || coop.Net.Role != Role.Host || (coop.Dedicated != null && coop.Dedicated.IsActive))
                return;

            uint senderNet = coop.Net.PlayerNetIdForPeer(fromPeer);
            if (senderNet == 0u) return;

            ModStateStore store;
            Guid playerId;
            ModRegistrationRecord[] senderMods;
            lock (Sync)
            {
                store = _p2pHostStore;
                if (store == null || !P2PRemotePeers.TryGetValue(senderNet, out P2PRemotePeerInfo info))
                    return;
                playerId = info.PlayerId;
                senderMods = info.Mods;
                EnsureP2PHostVesselsLocked();
            }

            bool ok = store.ApplyClientWrite(
                playerId,
                senderNet,
                null,
                senderIsBubbleLeader: false,
                senderBubbleEpoch: 0u,
                null,
                senderMods,
                msg,
                NowMs(),
                out OperationReceiptMsg receipt,
                out List<ModStateDeltaEntry> deltas);

            if (receipt != null && fromPeer != null)
                fromPeer.Send(receipt, DeliveryMethod.ReliableOrdered);

            if (ok && deltas != null && deltas.Count > 0)
                BroadcastP2PHostDeltas(senderNet, deltas);
        }

        private static void OnModStateDelta(ModStateDeltaMsg msg)
        {
            if (msg == null || msg.Entries == null || msg.Entries.Length == 0) return;

            lock (Sync)
            {
                for (int i = 0; i < msg.Entries.Length; i++)
                {
                    ModStateDeltaEntry e = msg.Entries[i];
                    if (e == null) continue;
                    e.ModId = msg.ModId;
                    ApplyDeltaEntryLocked(e, isBaseline: false);
                }
            }
        }

        private static void OnModStateBaseline(ModStateBaselineMsg msg)
        {
            if (msg == null || msg.BatchCount == 0u || msg.BatchIndex >= msg.BatchCount) return;

            lock (Sync)
            {
                if (!PendingBaselines.TryGetValue(msg.BaselineId, out BaselineAssembly asm))
                {
                    asm = new BaselineAssembly
                    {
                        BaselineId = msg.BaselineId,
                        Reason = msg.Reason,
                        BatchCount = msg.BatchCount,
                        ElapsedGameHours = msg.ElapsedGameHours,
                        ElapsedRealSeconds = msg.ElapsedRealSeconds,
                    };
                    PendingBaselines[msg.BaselineId] = asm;
                }

                if (asm.SeenBatches.Add(msg.BatchIndex))
                {
                    asm.ReceivedBatches++;
                    if (msg.Entries != null)
                        asm.Entries.AddRange(msg.Entries);
                }

                if (asm.ReceivedBatches < (int)asm.BatchCount)
                    return;

                PendingBaselines.Remove(msg.BaselineId);

                if (asm.Reason == ModBaselineReason.WorldJoin)
                {
                    for (int i = 0; i < OrderedHandles.Count; i++)
                        OrderedHandles[i].StateCache.Clear();
                    _pendingJoinElapsedHours = asm.ElapsedGameHours;
                    _pendingJoinElapsedRealSec = asm.ElapsedRealSeconds;
                }

                var affectedBoats = new HashSet<ushort>();
                for (int i = 0; i < asm.Entries.Count; i++)
                {
                    ModStateDeltaEntry e = asm.Entries[i];
                    if (e == null) continue;
                    if (e.Scope == ModStateScope.Vessel && e.EntityUInt > 0 && e.EntityUInt <= ushort.MaxValue)
                        affectedBoats.Add((ushort)e.EntityUInt);
                    ApplyDeltaEntryLocked(e, isBaseline: true);
                }

                if (asm.Reason == ModBaselineReason.WorldJoin && _p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted)
                    EmitP2PClientSessionStartedLocked();

                ModHandle[] snapshot = OrderedHandles.ToArray();
                if (asm.Reason == ModBaselineReason.BubblePrewarm)
                {
                    foreach (ushort boatIdx in affectedBoats)
                    {
                        TryResolveVesselId(boatIdx, out Guid vid);
                        var preCtx = new VesselPrewarmContext(boatIdx, vid);
                        EnqueueCallbackForAll(snapshot, "VesselPrewarmed", h => h.EmitVesselPrewarmed(preCtx));
                    }
                }
                else if (asm.Reason == ModBaselineReason.VesselHandover || asm.Reason == ModBaselineReason.Failover)
                {
                    if (affectedBoats.Count == 0)
                    {
                        foreach (ushort awaitingBoat in PendingHandoverDeadline.Keys)
                            affectedBoats.Add(awaitingBoat);
                        if (affectedBoats.Count == 0)
                        {
                            foreach (ushort simBoat in ActiveSimulatedBoats)
                            {
                                if (!AcquiredNotifiedBoats.Contains(simBoat))
                                    affectedBoats.Add(simBoat);
                            }
                        }
                    }
                    foreach (ushort boatIdx in affectedBoats)
                    {
                        TryResolveVesselId(boatIdx, out Guid vid);
                        var ctx = new VesselSimAcquiredContext(
                            boatIdx, vid, asm.Reason, asm.ElapsedGameHours, asm.ElapsedRealSeconds);
                        if (ActiveSimulatedBoats.Contains(boatIdx))
                        {
                            if (!AcquiredNotifiedBoats.Contains(boatIdx))
                            {
                                PendingVesselAcquired[boatIdx] = ctx;
                                PendingHandoverDeadline.Remove(boatIdx);
                            }
                        }
                        else
                        {
                            BufferedHandoverElapsed[boatIdx] = ctx;
                        }
                    }
                }
            }
        }

        private static void OnStreamChunk(ModStreamChunkMsg chunk, NetPeer fromPeer)
        {
            if (chunk == null || chunk.ModId == 0u) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (senderNet != 0u && senderNet != 1u)
                {
                    RelayP2PStreamChunk(chunk, senderNet);
                    return;
                }
            }

            if (chunk.Stage == ModStreamStage.CreditAck)
                return;

            ulong key = ((ulong)chunk.PeerNetId << 32) | chunk.StreamId;

            if (chunk.Stage == ModStreamStage.Abort)
            {
                lock (Sync)
                {
                    if (InboundStreams.TryGetValue(key, out InboundStreamBuffer ab))
                    {
                        ab.Buffer?.Dispose();
                        InboundStreams.Remove(key);
                    }
                    if (OutboundStreams.TryGetValue(chunk.StreamId, out OutboundStreamRecord ob))
                        ob.Aborted = true;
                }
                return;
            }

            if (chunk.Stage == ModStreamStage.Begin)
            {
                if (!ModStreamInspector.ValidateBeginPayload(chunk.MediaKind, chunk.Data, chunk.TotalBytes, chunk.HeaderSha256, out _))
                    return;

                var ms = new MemoryStream((int)Math.Min(chunk.TotalBytes, ModStreamInspector.MaxStreamTotalBytes));
                if (chunk.Data != null && chunk.Data.Length > 0)
                    ms.Write(chunk.Data, 0, chunk.Data.Length);

                lock (Sync)
                {
                    if (InboundStreams.ContainsKey(key))
                    {
                        ms.Dispose();
                        return;
                    }
                    InboundStreams[key] = new InboundStreamBuffer
                    {
                        ModId = chunk.ModId,
                        StreamId = chunk.StreamId,
                        SenderNetId = chunk.PeerNetId,
                        MediaKind = chunk.MediaKind,
                        TotalBytes = chunk.TotalBytes,
                        ExpectedNextChunk = 1,
                        ExpectedSha256 = (byte[])(chunk.HeaderSha256 ?? Array.Empty<byte>()).Clone(),
                        Buffer = ms,
                        LastActivityRealtime = SafeRealtime(),
                    };
                }
                return;
            }

            InboundStreamBuffer existing;
            lock (Sync)
            {
                if (!InboundStreams.TryGetValue(key, out existing))
                    return;
            }

            if (chunk.Stage == ModStreamStage.Data)
            {
                lock (Sync)
                {
                    if (chunk.ModId != existing.ModId || chunk.ChunkIndex != existing.ExpectedNextChunk ||
                        chunk.Data == null || chunk.Data.Length == 0 ||
                        existing.Buffer.Length + chunk.Data.Length > existing.TotalBytes)
                    {
                        existing.Buffer?.Dispose();
                        InboundStreams.Remove(key);
                        return;
                    }
                    existing.Buffer.Write(chunk.Data, 0, chunk.Data.Length);
                    existing.ExpectedNextChunk++;
                    existing.LastActivityRealtime = SafeRealtime();
                }
                return;
            }

            if (chunk.Stage == ModStreamStage.End)
            {
                byte[] fullData = null;
                ModHandle targetHandle = null;
                Action<ModStreamReceivedContext> handler = null;
                uint senderNetId = existing.SenderNetId;
                uint streamId = existing.StreamId;
                ModMediaKind kind = existing.MediaKind;

                lock (Sync)
                {
                    InboundStreams.Remove(key);
                    if (chunk.ModId == existing.ModId && existing.Buffer != null && existing.Buffer.Length == existing.TotalBytes)
                    {
                        fullData = existing.Buffer.ToArray();
                    }
                    existing.Buffer?.Dispose();

                    if (fullData != null && HandlesById.TryGetValue(chunk.ModId, out targetHandle))
                        targetHandle.StreamHandlers.TryGetValue(kind, out handler);
                }

                if (fullData == null || handler == null)
                    return;

                if (!ModStreamInspector.ValidatePrefixAndContent(kind, fullData, isComplete: true, out _))
                    return;

                using (var sha = SHA256.Create())
                {
                    byte[] actual = sha.ComputeHash(fullData);
                    if (!ConstantTimeEqual(actual, existing.ExpectedSha256))
                        return;
                }

                var ctx = new ModStreamReceivedContext(senderNetId, streamId, kind, fullData);
                lock (Sync)
                {
                    QueuedCallbacks.Enqueue(new QueuedCallback
                    {
                        TargetMod = targetHandle,
                        Site = "Stream#" + kind,
                        Invoke = () => handler(ctx),
                    });
                }
            }
        }

        // ---- Internal State Cache Helpers (locked by Sync) -----------------

        private static ModStateChangeEvent? ApplyDeltaEntryLocked(ModStateDeltaEntry e, bool isBaseline, bool enqueueCallback = true)
        {
            if (e.ModId == ModStateStore.SystemPeerDirectoryModId)
            {
                ApplySystemPeerDirectoryEntryLocked(e);
                return null;
            }
            if (e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemBerthKeyId)
            {
                if (e.EntityUInt == 0) ServerBerths.Clear();
                if ((e.DeltaFlags & ModStateDeltaFlags.Deleted) == 0 && e.Value != null)
                {
                    try { ServerBerths.Add(VesselSpawnService.PierBerthSpec.DecodeDock(e.Value)); }
                    catch (IOException) { }
                    catch (FormatException) { }
                }
                return null;
            }
            if (e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemServerEndpointsKeyId)
            {
                ApplySystemServerEndpointsEntryLocked(e);
                return null;
            }

            if (!HandlesById.TryGetValue(e.ModId, out ModHandle handle))
                return null;

            ushort boatIdx = 0;
            if (e.Scope == ModStateScope.Vessel)
            {
                boatIdx = ResolveBoatIndex(e.EntityGuid, (ushort)Math.Min(ushort.MaxValue, e.EntityUInt));
                if (e.EntityGuid != Guid.Empty && boatIdx != BoatLocator.NoBoat && boatIdx != 0)
                {
                    VesselIdsByBoat[boatIdx] = e.EntityGuid;
                    BoatByVesselId[e.EntityGuid] = boatIdx;
                }
            }

            bool deleted = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            bool fromPlugin = (e.DeltaFlags & ModStateDeltaFlags.FromServerPlugin) != 0;
            var cacheKey = new ModStateCacheKey
            {
                Scope = e.Scope,
                KeyId = e.KeyId,
                BoatIndex = boatIdx,
                VesselId = e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                ItemId = e.Scope == ModStateScope.Item ? e.EntityUInt : 0u,
                PlayerId = e.Scope == ModStateScope.Player ? e.EntityGuid : Guid.Empty,
                SceneKey = e.Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(e.EntitySceneKey) : "",
            };

            if (handle.StateCache.TryGetValue(cacheKey, out CachedStateValue existing) && e.Revision <= existing.Revision)
                return null;

            byte[] valCopy = deleted ? Array.Empty<byte>() : (byte[])(e.Value ?? Array.Empty<byte>()).Clone();
            handle.StateCache[cacheKey] = new CachedStateValue
            {
                Scope = e.Scope,
                Visibility = e.Visibility,
                WritePolicy = e.WritePolicy,
                Deleted = deleted,
                FromServerPlugin = fromPlugin,
                BoatIndex = boatIdx,
                VesselId = e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                ItemId = cacheKey.ItemId,
                PlayerId = cacheKey.PlayerId,
                SceneKey = cacheKey.SceneKey,
                KeyId = e.KeyId,
                Revision = e.Revision,
                Value = valCopy,
            };

            var changeEv = new ModStateChangeEvent(
                e.Scope,
                e.KeyId,
                boatIdx,
                e.Scope == ModStateScope.Vessel ? e.EntityGuid : Guid.Empty,
                cacheKey.ItemId,
                cacheKey.PlayerId,
                cacheKey.SceneKey,
                e.Revision,
                deleted,
                fromPlugin,
                isBaseline,
                (byte[])valCopy.Clone());
            if (enqueueCallback)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "StateChanged",
                    Invoke = () => handle.EmitStateChanged(changeEv),
                });
            }
            return changeEv;
        }

        private static void ApplySystemPeerDirectoryEntryLocked(ModStateDeltaEntry e)
        {
            uint peerNet = e.EntityUInt;
            if (peerNet == 0u) return;

            bool deleted = (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0;
            if (deleted)
            {
                PeerModSchemasByNetId.Remove(peerNet);
                PeerPlayerIdByNetId.Remove(peerNet);
                PeerNameByNetId.Remove(peerNet);
                return;
            }

            if (e.EntityGuid != Guid.Empty)
                PeerPlayerIdByNetId[peerNet] = e.EntityGuid;

            var schemas = new Dictionary<uint, ushort>();
            if (e.Value != null && e.Value.Length >= 2)
            {
                try
                {
                    using (var ms = new MemoryStream(e.Value, false))
                    using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                    {
                        ushort count = br.ReadUInt16();
                        for (int i = 0; i < count && ms.Position + 6 <= ms.Length; i++)
                        {
                            uint modId = br.ReadUInt32();
                            ushort schema = br.ReadUInt16();
                            if (modId != 0u) schemas[modId] = schema;
                        }
                        if (ms.Position < ms.Length)
                        {
                            string peerName = br.ReadString();
                            if (!string.IsNullOrEmpty(peerName))
                                PeerNameByNetId[peerNet] = peerName;
                        }
                    }
                }
                catch { }
            }
            PeerModSchemasByNetId[peerNet] = schemas;
        }

        private static void ApplySystemServerEndpointsEntryLocked(ModStateDeltaEntry e)
        {
            HasServerEndpointsAdvertisement = true;
            AdvertisedServerEndpoints.Clear();
            if ((e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0 || e.Value == null || e.Value.Length < 3)
                return;
            try
            {
                using (var ms = new MemoryStream(e.Value, false))
                using (var br = new BinaryReader(ms, Encoding.UTF8, true))
                {
                    byte formatVersion = br.ReadByte();
                    if (formatVersion != 1) return;
                    ushort count = br.ReadUInt16();
                    for (int i = 0; i < count && ms.Position + 6 <= ms.Length; i++)
                    {
                        uint modId = br.ReadUInt32();
                        ushort schema = br.ReadUInt16();
                        if (modId != 0u && schema > 0)
                            AdvertisedServerEndpoints[modId] = schema;
                    }
                }
            }
            catch { }
        }

    }
}
