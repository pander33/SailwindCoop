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

            lock (Sync)
            {
                PendingTxEntry pending;
                bool matched = ModStateStore.TryDecodeTransactionReceiptMetadata(receipt.ResultPayload, out uint receiptModId, out _)
                    ? PendingTransactions.TryTake(receiptModId, receipt.ClientRequestGuid, out pending)
                    : PendingTransactions.TryTakeByGuid(receipt.ClientRequestGuid, out pending);
                if (!matched)
                    return false;

                var status = Enum.IsDefined(typeof(OperationReceiptStatus), receipt.Status)
                    ? (OperationReceiptStatus)receipt.Status
                    : (pending.IsSavedKey ? OperationReceiptStatus.UnknownOrArchived : OperationReceiptStatus.Rejected);
                uint[] revs = Array.Empty<uint>();
                string err = "";
                if (status == OperationReceiptStatus.Applied ||
                    status == OperationReceiptStatus.DuplicateCached)
                {
                    revs = ModStateStore.DecodeTransactionResultPayload(receipt.ResultPayload);
                }
                else if (status == OperationReceiptStatus.Conflict)
                {
                    if (ModStateStore.TryDecodeTransactionResultPayload(receipt.ResultPayload, out uint[] conflictRevs))
                    {
                        revs = conflictRevs;
                        err = "CAS revision conflict.";
                    }
                    else
                    {
                        err = receipt.ResultPayload != null && receipt.ResultPayload.Length > 0
                            ? Encoding.UTF8.GetString(receipt.ResultPayload)
                            : "Transaction conflict.";
                    }
                }
                else if (receipt.ResultPayload != null && receipt.ResultPayload.Length > 0)
                {
                    err = Encoding.UTF8.GetString(receipt.ResultPayload);
                }

                if (pending.IsSavedKey)
                {
                    if (pending.IsStatusQuery)
                    {
                        // A read-only status query only proves outcome on definitive Applied/DuplicateCached.
                        // Rejected (e.g. rate limit / transient error), Conflict, or UnknownOrArchived must NEVER
                        // clear an active uncertain fence.
                        if (status == OperationReceiptStatus.Applied || status == OperationReceiptStatus.DuplicateCached)
                            ClearUncertainSavedKeyLocked(pending.Mod, receipt.ClientRequestGuid);
                        else if (status == OperationReceiptStatus.UnknownOrArchived)
                            MarkUncertainSavedKeyLocked(pending.Mod, receipt.ClientRequestGuid);
                    }
                    else
                    {
                        if (status == OperationReceiptStatus.UnknownOrArchived)
                            MarkUncertainSavedKeyLocked(pending.Mod, receipt.ClientRequestGuid);
                        else if (status != OperationReceiptStatus.Pending)
                            ClearUncertainSavedKeyLocked(pending.Mod, receipt.ClientRequestGuid);
                    }
                }

                QueuedCallbacks.Enqueue(MakeTransactionCompletion(pending,
                    new ModTransactionResult(receipt.ClientRequestGuid, receipt.OperationId, status, revs, err)));
                return true;
            }
        }

        private static QueuedCallback MakeTransactionCompletion(PendingTxEntry pending, ModTransactionResult result)
            => new QueuedCallback
            {
                TargetMod = pending.Mod,
                Site = pending.IsStatusQuery ? "TransactionStatus" : "TransactionReceipt",
                IsTransactionCompletion = true,
                Invoke = () => pending.Callback(result),
            };

        private static QueuedCallback MakeMissingReceiptCompletion(KeyValuePair<Guid, PendingTxEntry> entry, string error)
        {
            if (entry.Value.IsSavedKey)
            {
                MarkUncertainSavedKeyLocked(entry.Value.Mod, entry.Key);
                return MakeTransactionCompletion(entry.Value,
                    new ModTransactionResult(entry.Key, 0UL, OperationReceiptStatus.UnknownOrArchived, Array.Empty<uint>(), error));
            }
            return MakeTransactionCompletion(entry.Value,
                new ModTransactionResult(entry.Key, 0UL, OperationReceiptStatus.Rejected, Array.Empty<uint>(), error));
        }

        private static void OnReliablePacket(ModPacketReliableMsg msg, NetPeer fromPeer)
        {
            if (msg == null || msg.ModId == 0u) return;
            if (IsWorldOperationMessage(msg.ModId, msg.MessageId))
            {
                OnWorldOperationPacket(msg, fromPeer);
                return;
            }
            if (ReservedConsumableMessage(msg.ModId, msg.MessageId))
            {
                HandleConsumablePacket(msg, fromPeer);
                return;
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (fromPeer != null && (senderNet == 0u || senderNet == 1u)) return;
                if (senderNet != 1u)
                {
                    uint explicitTarget = msg.PeerNetId;
                    msg.PeerNetId = senderNet;
                    RelayP2PReliableFromPeer(msg, senderNet, explicitTarget);
                    return;
                }
            }

            if (!TryGetHandleById(msg.ModId, out ModHandle handle)) return;
            IAuthorityContext auth = GetAuthority();
            var ctx = new ModPacketContext(
                msg.PeerNetId,
                msg.ModId,
                msg.MessageId,
                reliable: true,
                auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleId : 0u,
                msg.BubbleEpoch);
            if (TryHandleRpcReliablePacket(handle, msg, ctx))
                return;

            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!handle.ReliableHandlers.TryGetValue(msg.MessageId, out handler))
                    return;
            }
            lock (Sync)
            {
                if (!DataCallbackBudget.TryReserve(msg.Payload?.Length ?? 0)) return;
                byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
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
            if (msg == null || msg.ModId == 0u || IsWorldOperationMessage(msg.ModId, msg.MessageId) ||
                ReservedConsumableMessage(msg.ModId, msg.MessageId)) return;

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host && (coop.Dedicated == null || !coop.Dedicated.IsActive))
            {
                uint senderNet = fromPeer != null ? coop.Net.PlayerNetIdForPeer(fromPeer) : 1u;
                if (fromPeer != null && (senderNet == 0u || senderNet == 1u)) return;
                if (senderNet != 1u)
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
            lock (Sync)
            {
                if (!DataCallbackBudget.TryReserve(msg.Payload?.Length ?? 0)) return;
                byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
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
            if (senderNet == 0u || msg == null) return;

            ModStateStore store;
            Guid playerId;
            ModRegistrationRecord[] senderMods;
            bool admitted;
            bool sendRejection;
            lock (Sync)
            {
                store = _p2pHostStore;
                if (store == null || !P2PRemotePeers.TryGetValue(senderNet, out P2PRemotePeerInfo info) ||
                    P2PSchemaLocked(senderNet, msg.ModId) == 0)
                    return;
                long now = FallbackClock.ElapsedMilliseconds;
                admitted = AdmitStateWriteLocked(info, msg, now);
                // At most one extra receipt per second per peer. Immediate writes have no
                // request callback; further rejections complete by the client's deadline.
                sendRejection = !admitted && info.PlayerId != Guid.Empty &&
                    msg.WriteMode == ModStateWriteMode.DurableWalTransaction &&
                    msg.ClientRequestGuid != Guid.Empty &&
                    info.StateWriteRejections.TryConsume(now, 1, 1, 1, 1);
                playerId = info.PlayerId;
                senderMods = info.Mods;
                if (admitted) EnsureP2PHostVesselsLocked();
            }

            if (!admitted)
            {
                if (sendRejection && fromPeer != null)
                {
                    fromPeer.Send(new OperationReceiptMsg
                    {
                        ClientRequestGuid = msg.ClientRequestGuid,
                        Status = (byte)OperationReceiptStatus.Rejected,
                        ResultPayload = Encoding.UTF8.GetBytes("ModStateWrite rate limit exceeded."),
                    }, DeliveryMethod.ReliableOrdered);
                }
                return;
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
                if (fromPeer != null && (senderNet == 0u || senderNet == 1u)) return;
                if (senderNet != 1u)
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
                    if (InboundStreams.TryGetValue(key, out InboundStreamBuffer ab) && ab.ModId == chunk.ModId)
                        DropStreamLocked(InboundStreams, key);
                    if (OutboundStreams.TryGetValue(chunk.StreamId, out OutboundStreamRecord ob) &&
                        ob.ModId == chunk.ModId && (ob.TargetNetId == chunk.PeerNetId || chunk.PeerNetId == 1u))
                        ob.Aborted = true;
                }
                return;
            }

            if (chunk.Stage == ModStreamStage.Begin)
            {
                lock (Sync)
                {
                    if (InboundStreams.ContainsKey(key) ||
                        !HandlesById.TryGetValue(chunk.ModId, out ModHandle owner) ||
                        !owner.StreamHandlers.ContainsKey(chunk.MediaKind) ||
                        !CanOpenStreamLocked(chunk.PeerNetId, chunk.TotalBytes, InboundStreams) ||
                        !ModStreamInspector.ValidateBeginPayload(chunk.MediaKind, chunk.Data, chunk.TotalBytes, chunk.HeaderSha256, out _))
                        return;

                    var ms = new MemoryStream(chunk.Data.Length);
                    ms.Write(chunk.Data, 0, chunk.Data.Length);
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
                    if (chunk.ModId == existing.ModId && existing.Buffer != null && existing.Buffer.Length == existing.TotalBytes &&
                        DataCallbackBudget.CanReserve(existing.TotalBytes))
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
                    if (!DataCallbackBudget.TryReserve(fullData.Length)) return;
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
            if (Endpoints.TryApplySystemStateEntry(e, out uint dirPeerNetId, out int dirChange))
            {
                if (!isBaseline && _sessionStartedEmitted && dirChange != 0 && dirPeerNetId != 0u && dirPeerNetId != CurrentLocalNetId())
                {
                    ModHandle[] snapshot = OrderedHandles.ToArray();
                    if (dirChange > 0)
                        EnqueueCallbackForAll(snapshot, "PeerJoinedSession", h => h.EmitPeerJoinedSession(dirPeerNetId));
                    else
                        EnqueueCallbackForAll(snapshot, "PeerLeftSession", h => h.EmitPeerLeftSession(dirPeerNetId));
                }
                return null;
            }

            if (!HandlesById.TryGetValue(e.ModId, out ModHandle handle))
                return null;

            ushort boatIdx = 0;
            if (e.Scope == ModStateScope.Vessel)
            {
                boatIdx = EntityBridge.ResolveBoatIndex(e.EntityGuid, (ushort)Math.Min(ushort.MaxValue, e.EntityUInt));
                if (e.EntityGuid != Guid.Empty && boatIdx != BoatLocator.NoBoat && boatIdx != 0)
                    EntityBridge.RegisterVessel(boatIdx, e.EntityGuid);
            }

            ModStateChangeEvent? changeEv = ModStateMirror.ApplyDeltaToCache(handle.StateCache, e, boatIdx, isBaseline);
            if (changeEv.HasValue && enqueueCallback)
            {
                ModStateChangeEvent ev = changeEv.Value;
                NotifyStateBinding(handle, ev);
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "StateChanged",
                    Invoke = () => handle.EmitStateChanged(ev),
                });
            }
            return changeEv;
        }

    }
}
