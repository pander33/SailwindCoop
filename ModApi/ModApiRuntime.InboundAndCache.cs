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
                    OnUnreliablePacket(raw as ModPacketUnreliableMsg);
                    return true;
                case MsgType.ModStateWrite:
                    return true; // Only the server takes writes.
                case MsgType.ModStateDelta:
                    OnModStateDelta(raw as ModStateDeltaMsg);
                    return true;
                case MsgType.ModStateBaseline:
                    OnModStateBaseline(raw as ModStateBaselineMsg);
                    return true;
                case MsgType.ModStreamChunk:
                    OnStreamChunk(raw as ModStreamChunkMsg);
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
                IsTerminalCompletion = true,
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
            if (msg.ModId == ScopedPageMirrorWire.ModId && (msg.MessageId != ScopedPageMirrorWire.ResponseId || msg.PeerNetId != 1u)) return;
            if (IsWorldOperationMessage(msg.ModId, msg.MessageId))
            {
                OnWorldOperationPacket(msg, fromPeer);
                return;
            }
            if (ReservedConsumableMessage(msg.ModId, msg.MessageId))
            {
                HandleConsumablePacket(msg);
                return;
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

        private static void OnUnreliablePacket(ModPacketUnreliableMsg msg)
        {
            if (msg == null || msg.ModId == 0u || msg.ModId == ScopedPageMirrorWire.ModId || IsWorldOperationMessage(msg.ModId, msg.MessageId) ||
                ReservedConsumableMessage(msg.ModId, msg.MessageId)) return;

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
                    if (e.Scope == ModStateScope.Vessel)
                    {
                        if (!TryResolveVesselDeltaBoatLocked(e, out ushort resolvedBoat, registerIfNew: false))
                            continue;
                        if (resolvedBoat != 0 && resolvedBoat != BoatLocator.NoBoat)
                            affectedBoats.Add(resolvedBoat);
                    }
                    ApplyDeltaEntryLocked(e, isBaseline: true);
                }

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

        private static void OnStreamChunk(ModStreamChunkMsg chunk)
        {
            if (chunk == null || chunk.ModId == 0u) return;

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

        private static bool TryResolveVesselDeltaBoatLocked(ModStateDeltaEntry e, out ushort boatIdx, bool registerIfNew)
        {
            boatIdx = 0;
            if (EntityBridge.IsRetired(e.EntityGuid)) return false;
            boatIdx = EntityBridge.ResolveBoatIndex(e.EntityGuid, (ushort)Math.Min(ushort.MaxValue, e.EntityUInt));
            if (e.EntityGuid != Guid.Empty && boatIdx != BoatLocator.NoBoat && boatIdx != 0)
            {
                if (EntityBridge.TryResolveVesselId(boatIdx, out Guid current) && current != e.EntityGuid)
                    return false; // A late delta cannot replace a lifecycle registration.
                if (registerIfNew)
                {
                    EntityBridge.RegisterVessel(boatIdx, e.EntityGuid);
                    foreach (var handle in OrderedHandles)
                        handle.StateBindings.MapVessel(boatIdx, e.EntityGuid, true);
                }
            }
            return true;
        }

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
            if (e.Scope == ModStateScope.Vessel && !TryResolveVesselDeltaBoatLocked(e, out boatIdx, registerIfNew: true))
                return null;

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
