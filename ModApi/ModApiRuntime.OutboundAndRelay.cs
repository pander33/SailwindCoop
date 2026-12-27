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
        // ---- Outbound Senders ----------------------------------------------

        private static byte[] SerializeModPayload(ModHandle owner, Action<ModPayloadWriter> write)
        {
            if (write == null) return Array.Empty<byte>();
            ModPayloadWriter writer = _pooledWriter ?? new ModPayloadWriter();
            _pooledWriter = null;
            writer.Reset();
            try
            {
                write(writer);
                return writer.ToArray();
            }
            finally
            {
                if (writer.Length <= 32768)
                {
                    writer.Reset();
                    _pooledWriter = writer;
                }
                else
                {
                    writer.Dispose();
                }
            }
        }

        private static void SendReliableInternal(
            ModHandle owner,
            ModRoutingTarget target,
            ushort messageId,
            uint targetNetId,
            ushort scopeRef,
            bool includeSelf,
            Action<ModPayloadWriter> write)
        {
            if (IsWorldOperationMessage(owner.ModId, messageId) || ReservedConsumableMessage(owner.ModId, messageId)) return;
            if (owner.ModId == ScopedPageMirrorWire.ModId && (target != ModRoutingTarget.ToWorldServer || messageId != ScopedPageMirrorWire.RequestId)) return;
            byte[] payload = SerializeModPayload(owner, write);
            if (payload.Length > ModPacketReliableMsg.MaxPayloadBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Reliable payload too large (" + payload.Length + " > " + ModPacketReliableMsg.MaxPayloadBytes + "); dropped.");
                return;
            }

            byte flags = ModPacketReliableMsg.FlagRequireSchemaMatch;
            if (includeSelf) flags |= ModPacketReliableMsg.FlagIncludeSelf;
            IAuthorityContext auth = GetAuthority();

            var msg = new ModPacketReliableMsg
            {
                RoutingTarget = target,
                Flags = flags,
                ModId = owner.ModId,
                MessageId = messageId,
                PeerNetId = target == ModRoutingTarget.ToSpecificPlayer ? targetNetId : CurrentLocalNetId(),
                ScopeRef = scopeRef,
                BubbleEpoch = auth != null && auth.HasBubbleAssignment ? auth.ActiveBubbleEpoch : 0u,
                Payload = payload,
            };

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                if (IsSoloWorld && (includeSelf || target == ModRoutingTarget.ToBubbleLeader))
                    DeliverLoopbackReliable(owner, msg);
                return;
            }

            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.ReliableOrdered);
                return;
            }
        }

        private static void SendUnreliableInternal(
            ModHandle owner,
            ModRoutingTarget target,
            ushort messageId,
            uint targetNetId,
            ushort boatOrRangeRef,
            float maxRangeMeters,
            bool includeSelf,
            Action<ModPayloadWriter> write)
        {
            if (IsWorldOperationMessage(owner.ModId, messageId) || ReservedConsumableMessage(owner.ModId, messageId)) return;
            if (owner.ModId == ScopedPageMirrorWire.ModId) return; // the private endpoint is reliable-only
            byte[] payload = SerializeModPayload(owner, write);
            if (payload.Length > ModPacketUnreliableMsg.MaxPayloadBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Unreliable payload exceeds " + ModPacketUnreliableMsg.MaxPayloadBytes + " B; dropped.");
                return;
            }

            byte flags = ModPacketUnreliableMsg.FlagRequireSchemaMatch;
            if (includeSelf) flags |= ModPacketUnreliableMsg.FlagIncludeSelf;
            ushort clampedMeters = 0;
            if (maxRangeMeters > 0f)
            {
                flags |= ModPacketUnreliableMsg.FlagHasProximityRange;
                clampedMeters = (ushort)Mathf.Clamp(Mathf.RoundToInt(maxRangeMeters), 1, ModPacketUnreliableMsg.MaxProximityMeters);
            }

            var msg = new ModPacketUnreliableMsg
            {
                RoutingTarget = target,
                Flags = flags,
                ModId = owner.ModId,
                MessageId = messageId,
                PeerNetId = target == ModRoutingTarget.ToSpecificPlayer ? targetNetId : CurrentLocalNetId(),
                ServerTick = unchecked((uint)CurrentInterpClockMs()),
                BoatOrRangeRef = boatOrRangeRef,
                ProximityMeters = clampedMeters,
                Payload = payload,
            };

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                if (IsSoloWorld && (includeSelf || target == ModRoutingTarget.ToBubbleLeader))
                    DeliverLoopbackUnreliable(owner, msg);
                return;
            }

            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.Unreliable);
                return;
            }
        }

        private static bool TryGetStateInternal(
            ModHandle owner,
            ModStateScope scope,
            ushort keyId,
            ushort boatIndex,
            Guid vesselId,
            uint itemId,
            Guid playerId,
            string sceneKey,
            out byte[] value,
            out uint revision)
        {
            if (scope == ModStateScope.Vessel && vesselId == Guid.Empty && boatIndex != 0 && boatIndex != BoatLocator.NoBoat &&
                TryResolveVesselId(boatIndex, out Guid mappedId))
                vesselId = mappedId;
            if (scope == ModStateScope.Vessel && (boatIndex == 0 || boatIndex == BoatLocator.NoBoat) && vesselId != Guid.Empty)
                boatIndex = ResolveBoatIndex(vesselId, 0);

            var cacheKey = new ModStateCacheKey
            {
                Scope = scope,
                KeyId = keyId,
                BoatIndex = scope == ModStateScope.Vessel ? boatIndex : (ushort)0,
                VesselId = scope == ModStateScope.Vessel ? vesselId : Guid.Empty,
                ItemId = scope == ModStateScope.Item ? itemId : 0u,
                PlayerId = scope == ModStateScope.Player ? playerId : Guid.Empty,
                SceneKey = scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
            };

            lock (Sync)
            {
                return ModStateMirror.TryLookup(owner.StateCache, cacheKey, out value, out revision);
            }
        }

        private static void SendImmediateWriteInternal(
            ModHandle owner,
            ModStateScope scope,
            ushort keyId,
            ushort boatIndex,
            uint itemId,
            Guid playerId,
            string sceneKey,
            byte[] value,
            ModVisibility vis,
            ModWritePolicy policy)
        {
            bool isDelete = value == null;
            byte[] safeVal = value ?? Array.Empty<byte>();
            if (safeVal.Length > ModStateWriteOp.MaxValueBytes)
                throw new ArgumentException("State value exceeds " + ModStateWriteOp.MaxValueBytes + " bytes.", nameof(value));

            Guid vid = Guid.Empty;
            uint entUInt = 0u;
            if (scope == ModStateScope.Vessel)
            {
                if (!TryResolveVesselId(boatIndex, out vid))
                    vid = Guid.Empty;
                entUInt = boatIndex;
            }
            else if (scope == ModStateScope.Item)
            {
                entUInt = itemId;
            }

            var writeMsg = new ModStateWriteMsg
            {
                ClientRequestGuid = Guid.Empty,
                WriteMode = ModStateWriteMode.UpsertImmediate,
                ModId = owner.ModId,
                BubbleEpoch = GetAuthority()?.ActiveBubbleEpoch ?? 0u,
                Ops = new[]
                {
                    new ModStateWriteOp
                    {
                        Scope = scope,
                        OpFlags = ModStateOpFlags.Persistent | (isDelete ? ModStateOpFlags.Delete : ModStateOpFlags.None),
                        Visibility = vis,
                        WritePolicy = policy,
                        KeyId = keyId,
                        EntityGuid = scope == ModStateScope.Player ? playerId : vid,
                        EntityUInt = entUInt,
                        EntitySceneKey = scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(sceneKey) : "",
                        Value = (byte[])safeVal.Clone(),
                    },
                },
            };

            ExecuteWriteMessage(owner, writeMsg, null);
        }

        private const int MaxUncertainSavedKeysPerMod = 256;
        private const int MaxSoloSavedReceiptsPerMod = 256;

        private static void MarkUncertainSavedKeyLocked(ModHandle owner, Guid key)
        {
            if (owner == null || key == Guid.Empty) return;
            if (!string.IsNullOrEmpty(_activeDedicatedWorldId))
                owner.UncertainSavedKeysWorldId = _activeDedicatedWorldId;
            if (owner.UncertainSavedKeys.TryGetValue(key, out LinkedListNode<Guid> existing))
            {
                owner.UncertainSavedKeyOrder.Remove(existing);
                owner.UncertainSavedKeyOrder.AddLast(existing);
                return;
            }
            var node = owner.UncertainSavedKeyOrder.AddLast(key);
            owner.UncertainSavedKeys[key] = node;
            while (owner.UncertainSavedKeys.Count > MaxUncertainSavedKeysPerMod && owner.UncertainSavedKeyOrder.First != null)
            {
                LinkedListNode<Guid> oldest = owner.UncertainSavedKeyOrder.First;
                owner.UncertainSavedKeyOrder.RemoveFirst();
                owner.UncertainSavedKeys.Remove(oldest.Value);
            }
        }

        private static bool ClearUncertainSavedKeyLocked(ModHandle owner, Guid key)
        {
            if (owner == null || key == Guid.Empty) return false;
            if (!owner.UncertainSavedKeys.TryGetValue(key, out LinkedListNode<Guid> node)) return false;
            owner.UncertainSavedKeys.Remove(key);
            owner.UncertainSavedKeyOrder.Remove(node);
            return true;
        }

        private static uint[] CloneRevs(uint[] revs)
        {
            if (revs == null || revs.Length == 0) return Array.Empty<uint>();
            return (uint[])revs.Clone();
        }

        private static bool IsTransactionUncertainInternal(ModHandle owner, Guid clientRequestGuid)
        {
            if (owner == null || clientRequestGuid == Guid.Empty) return false;
            lock (Sync) return owner.UncertainSavedKeys.ContainsKey(clientRequestGuid);
        }

        private static bool AcknowledgeUncertainTransactionInternal(ModHandle owner, Guid clientRequestGuid)
        {
            if (owner == null || clientRequestGuid == Guid.Empty) return false;
            lock (Sync) return ClearUncertainSavedKeyLocked(owner, clientRequestGuid);
        }

        private static Guid SubmitTransactionInternal(
            ModHandle owner,
            Guid explicitRequestGuid,
            bool isSavedKey,
            Action<ModStateTransactionBuilder> build,
            Action<ModTransactionResult> onReceipt)
        {
            if (build == null) throw new ArgumentNullException(nameof(build));
            if (isSavedKey && explicitRequestGuid == Guid.Empty)
                throw new ArgumentException("Saved-key transactions require a non-empty ClientRequestGuid.", nameof(explicitRequestGuid));

            var builder = new ModStateTransactionBuilder();
            build(builder);
            if (builder.Ops.Count == 0)
                throw new ArgumentException("Transaction must contain at least one operation.");

            for (int i = 0; i < builder.Ops.Count; i++)
            {
                ModStateWriteOp op = builder.Ops[i];
                if (op.Scope == ModStateScope.Vessel && op.EntityGuid == Guid.Empty && op.EntityUInt > 0)
                {
                    if (TryResolveVesselId((ushort)op.EntityUInt, out Guid resolvedVid))
                        op.EntityGuid = resolvedVid;
                }
            }

            Guid reqGuid = isSavedKey ? explicitRequestGuid : Guid.NewGuid();
            SessionTopology topo = CurrentTopology;
            if (isSavedKey && topo != SessionTopology.Offline)
            {
                ModTransactionResult? blocked = null;
                lock (Sync)
                {
                    if (PendingTransactions.Contains(owner.ModId, reqGuid))
                    {
                        blocked = new ModTransactionResult(reqGuid, 0UL, OperationReceiptStatus.Pending,
                            Array.Empty<uint>(), "Transaction is already in flight.");
                    }
                    else if (owner.UncertainSavedKeys.ContainsKey(reqGuid))
                    {
                        blocked = new ModTransactionResult(reqGuid, 0UL, OperationReceiptStatus.UnknownOrArchived,
                            Array.Empty<uint>(), "Transaction outcome is uncertain; call QueryTransactionStatus or AcknowledgeUncertainTransaction first.");
                    }
                }
                if (blocked.HasValue)
                {
                    if (onReceipt != null)
                        owner.Faults.ExecuteGuarded("TransactionReceipt", NowMs(), () => onReceipt(blocked.Value));
                    return reqGuid;
                }
            }

            var msg = new ModStateWriteMsg
            {
                ClientRequestGuid = reqGuid,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = owner.ModId,
                BubbleEpoch = GetAuthority()?.ActiveBubbleEpoch ?? 0u,
                Ops = builder.Ops.ToArray(),
            };

            ExecuteWriteMessage(owner, msg, onReceipt, isSavedKey);
            return reqGuid;
        }

        private static bool QueryTransactionStatusInternal(
            ModHandle owner,
            Guid clientRequestGuid,
            Action<ModTransactionResult> onStatus)
        {
            if (owner == null || clientRequestGuid == Guid.Empty || onStatus == null)
                return false;

            lock (Sync)
            {
                if (PendingTransactions.Contains(owner.ModId, clientRequestGuid))
                {
                    var inFlight = new ModTransactionResult(clientRequestGuid, 0UL, OperationReceiptStatus.Pending,
                        Array.Empty<uint>(), "Transaction is currently in flight.");
                    QueuedCallbacks.Enqueue(new QueuedCallback
                    {
                        TargetMod = owner,
                        Site = "TransactionStatus",
                        IsTerminalCompletion = true,
                        Invoke = () => onStatus(inFlight),
                    });
                    return true;
                }
            }

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                ModTransactionResult res;
                if (!IsSoloWorld)
                {
                    res = new ModTransactionResult(clientRequestGuid, 0UL, OperationReceiptStatus.UnknownOrArchived,
                        Array.Empty<uint>(), "Network session is not ready.");
                }
                else
                {
                    lock (Sync)
                    {
                        if (owner.SoloSavedReceipts.TryGetValue(clientRequestGuid, out SoloSavedReceipt saved))
                        {
                            res = new ModTransactionResult(clientRequestGuid, saved.Result.OperationId,
                                OperationReceiptStatus.DuplicateCached, CloneRevs(saved.Result.Revisions), "");
                        }
                        else
                        {
                            res = new ModTransactionResult(clientRequestGuid, 0UL, OperationReceiptStatus.UnknownOrArchived,
                                Array.Empty<uint>(), "Transaction receipt not found or archived.");
                        }
                    }
                }
                owner.Faults.ExecuteGuarded("TransactionStatus", NowMs(), () => onStatus(res));
                return true;
            }

            if (topo != SessionTopology.Dedicated && topo != SessionTopology.EmbeddedBubble)
            {
                var unsupported = new ModTransactionResult(clientRequestGuid, 0UL, OperationReceiptStatus.UnknownOrArchived,
                    Array.Empty<uint>(), "Transaction status query requires a WorldServer session.");
                owner.Faults.ExecuteGuarded("TransactionStatus", NowMs(), () => onStatus(unsupported));
                return true;
            }

            var queryMsg = new ModStateWriteMsg
            {
                ClientRequestGuid = clientRequestGuid,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = owner.ModId,
                BubbleEpoch = GetAuthority()?.ActiveBubbleEpoch ?? 0u,
                Ops = Array.Empty<ModStateWriteOp>(),
            };

            lock (Sync)
            {
                if (PendingTransactions.Contains(owner.ModId, clientRequestGuid))
                {
                    var inFlight = new ModTransactionResult(clientRequestGuid, 0UL, OperationReceiptStatus.Pending,
                        Array.Empty<uint>(), "Transaction is currently in flight.");
                    QueuedCallbacks.Enqueue(new QueuedCallback
                    {
                        TargetMod = owner,
                        Site = "TransactionStatus",
                        IsTerminalCompletion = true,
                        Invoke = () => onStatus(inFlight),
                    });
                    return true;
                }
                PendingTransactions.Register(owner.ModId, clientRequestGuid, new PendingTxEntry
                {
                    Mod = owner,
                    Callback = onStatus,
                    IsSavedKey = true,
                    IsStatusQuery = true,
                }, SafeRealtime() + 30f);
            }

            CoopBehaviour coopDed = CoopBehaviour.Instance;
            if (coopDed != null && coopDed.Dedicated != null && coopDed.Dedicated.IsConnected)
            {
                coopDed.Dedicated.Send(queryMsg, DeliveryMethod.ReliableOrdered);
                return true;
            }

            // Transport dropped between topology check and send — consume pending entry, preserve/mark uncertain, report UnknownOrArchived.
            lock (Sync)
            {
                if (PendingTransactions.TryTake(owner.ModId, clientRequestGuid, out PendingTxEntry dropped))
                {
                    MarkUncertainSavedKeyLocked(owner, clientRequestGuid);
                    var lost = new ModTransactionResult(clientRequestGuid, 0UL, OperationReceiptStatus.UnknownOrArchived,
                        Array.Empty<uint>(), "Network transport unavailable for status query.");
                    QueuedCallbacks.Enqueue(MakeTransactionCompletion(dropped, lost));
                }
            }
            return true;
        }

        private static bool ValidateSoloOp(ModStateWriteOp op, out string error)
        {
            error = "";
            if (op == null) { error = "Null op in ModStateWrite."; return false; }
            if (!Enum.IsDefined(typeof(ModStateScope), op.Scope) ||
                !Enum.IsDefined(typeof(ModVisibility), op.Visibility) ||
                !Enum.IsDefined(typeof(ModWritePolicy), op.WritePolicy))
            {
                error = "Invalid ModStateWrite op metadata.";
                return false;
            }
            bool del = (op.OpFlags & ModStateOpFlags.Delete) != 0;
            if (!del && op.Value != null && op.Value.Length > ModStateWriteOp.MaxValueBytes)
            {
                error = "Value exceeds 8192 bytes.";
                return false;
            }
            switch (op.Scope)
            {
                case ModStateScope.Global:
                    return true;
                case ModStateScope.Vessel:
                    if (op.EntityGuid == Guid.Empty && (op.EntityUInt == 0u || op.EntityUInt > ushort.MaxValue))
                    {
                        error = "Vessel key requires non-empty VesselId or valid BoatIndex.";
                        return false;
                    }
                    return true;
                case ModStateScope.Item:
                    if (op.EntityUInt == 0u)
                    {
                        error = "Item key requires non-zero ItemId.";
                        return false;
                    }
                    return true;
                case ModStateScope.Player:
                    if (op.EntityGuid == Guid.Empty)
                    {
                        error = "Player key requires non-empty PlayerId.";
                        return false;
                    }
                    return true;
                case ModStateScope.Scene:
                    if (ModIdHasher.SanitizeSceneKey(op.EntitySceneKey).Length == 0)
                    {
                        error = "Scene key requires non-empty SceneKey.";
                        return false;
                    }
                    return true;
                default:
                    error = "Unknown ModStateScope.";
                    return false;
            }
        }

        private static ModStateCacheKey BuildSoloCacheKey(ModStateWriteOp op)
        {
            ushort boatIdx = op.Scope == ModStateScope.Vessel
                ? ResolveBoatIndex(op.EntityGuid, (ushort)Math.Min(ushort.MaxValue, op.EntityUInt))
                : (ushort)0;
            return new ModStateCacheKey
            {
                Scope = op.Scope,
                KeyId = op.KeyId,
                BoatIndex = boatIdx,
                VesselId = op.Scope == ModStateScope.Vessel ? op.EntityGuid : Guid.Empty,
                ItemId = op.Scope == ModStateScope.Item ? op.EntityUInt : 0u,
                PlayerId = op.Scope == ModStateScope.Player ? op.EntityGuid : Guid.Empty,
                SceneKey = op.Scope == ModStateScope.Scene ? ModIdHasher.SanitizeSceneKey(op.EntitySceneKey) : "",
            };
        }

        private static void ExecuteWriteMessage(ModHandle owner, ModStateWriteMsg msg, Action<ModTransactionResult> onReceipt,
            bool isSavedKey = false)
        {
            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                // A network world can already have a baseline before it enters Playing.
                // Never advance its revisions locally, even for an immediate write.
                if (!IsSoloWorld)
                {
                    if (onReceipt != null)
                    {
                        var rejected = new ModTransactionResult(msg.ClientRequestGuid, 0UL,
                            OperationReceiptStatus.Rejected, Array.Empty<uint>(), "Network session is not ready.");
                        owner.Faults.ExecuteGuarded("TransactionReceipt", NowMs(), () => onReceipt(rejected));
                    }
                    return;
                }

                for (int i = 0; i < msg.Ops.Length; i++)
                {
                    if (!ValidateSoloOp(msg.Ops[i], out string soloValErr))
                    {
                        if (onReceipt != null)
                        {
                            var rejected = new ModTransactionResult(msg.ClientRequestGuid, 0UL,
                                OperationReceiptStatus.Rejected, Array.Empty<uint>(), soloValErr);
                            owner.Faults.ExecuteGuarded("TransactionReceipt", NowMs(), () => onReceipt(rejected));
                        }
                        return;
                    }
                }

                byte[] soloReqHash = isSavedKey ? ModStateStore.ComputeCanonicalRequestHash(owner.ModId, msg.Ops) : null;
                uint[] revs = new uint[msg.Ops.Length];
                uint[] conflictRevs = null;
                var offlineChanges = new List<ModStateChangeEvent>(msg.Ops.Length);
                bool casConflict = false;
                ModTransactionResult? cachedSoloResult = null;
                lock (Sync)
                {
                    if (isSavedKey && owner.SoloSavedReceipts.TryGetValue(msg.ClientRequestGuid, out SoloSavedReceipt existingSolo))
                    {
                        if (ConstantTimeEqual(existingSolo.RequestHash, soloReqHash))
                        {
                            cachedSoloResult = new ModTransactionResult(msg.ClientRequestGuid, existingSolo.Result.OperationId,
                                OperationReceiptStatus.DuplicateCached, CloneRevs(existingSolo.Result.Revisions), "");
                        }
                        else
                        {
                            cachedSoloResult = new ModTransactionResult(msg.ClientRequestGuid, 0UL,
                                OperationReceiptStatus.Conflict, Array.Empty<uint>(),
                                "Idempotency key reused with different transaction parameters.");
                        }
                    }

                    if (!cachedSoloResult.HasValue)
                    {
                        var stagedRevs = new Dictionary<ModStateCacheKey, uint>();
                        uint stagedHighWater = owner.SoloRevisionSeq;
                        for (int i = 0; i < msg.Ops.Length; i++)
                        {
                            ModStateWriteOp op = msg.Ops[i];
                            ModStateCacheKey k = BuildSoloCacheKey(op);
                            uint currentRev = stagedRevs.TryGetValue(k, out uint sRev)
                                ? sRev
                                : (owner.StateCache.TryGetValue(k, out CachedStateValue cur) && !cur.Deleted ? cur.Revision : 0u);
                            bool checkCas = (op.OpFlags & ModStateOpFlags.CheckExpectedRevision) != 0 ||
                                            op.WritePolicy == ModWritePolicy.TransactionalCasOnly;
                            if (checkCas && currentRev != op.ExpectedRevision)
                            {
                                casConflict = true;
                                conflictRevs = new uint[msg.Ops.Length];
                                for (int r = 0; r < msg.Ops.Length; r++)
                                {
                                    ModStateCacheKey rk = BuildSoloCacheKey(msg.Ops[r]);
                                    conflictRevs[r] = owner.StateCache.TryGetValue(rk, out CachedStateValue rCur) && !rCur.Deleted
                                        ? rCur.Revision : 0u;
                                }
                                break;
                            }
                            uint stagedNext = Math.Max(stagedHighWater, currentRev) + 1u;
                            if (stagedNext == 0u) stagedNext = 1u;
                            stagedHighWater = stagedNext;
                            stagedRevs[k] = stagedNext;
                        }

                        if (!casConflict)
                        {
                            for (int i = 0; i < msg.Ops.Length; i++)
                            {
                                ModStateWriteOp op = msg.Ops[i];
                                bool del = (op.OpFlags & ModStateOpFlags.Delete) != 0;
                                ModStateCacheKey k = BuildSoloCacheKey(op);
                                uint existingRev = owner.StateCache.TryGetValue(k, out CachedStateValue cur) && !cur.Deleted
                                    ? cur.Revision : 0u;
                                uint nextRev = Math.Max(owner.SoloRevisionSeq, existingRev) + 1u;
                                if (nextRev == 0u) nextRev = 1u;
                                owner.SoloRevisionSeq = nextRev;
                                revs[i] = nextRev;
                                ModStateChangeEvent? ev = ApplyDeltaEntryLocked(new ModStateDeltaEntry
                                {
                                    ModId = owner.ModId,
                                    Scope = op.Scope,
                                    DeltaFlags = (del ? ModStateDeltaFlags.Deleted : ModStateDeltaFlags.None) | ModStateDeltaFlags.Persistent,
                                    Visibility = op.Visibility,
                                    WritePolicy = op.WritePolicy,
                                    KeyId = op.KeyId,
                                    EntityGuid = op.EntityGuid,
                                    EntityUInt = op.EntityUInt,
                                    EntitySceneKey = op.EntitySceneKey,
                                    Revision = nextRev,
                                    Value = op.Value,
                                }, isBaseline: false, enqueueCallback: false);
                                if (ev.HasValue)
                                    offlineChanges.Add(ev.Value);
                            }

                            if (isSavedKey)
                            {
                                var storedRes = new ModTransactionResult(msg.ClientRequestGuid,
                                    revs.Length > 0 ? revs[revs.Length - 1] : 0UL, OperationReceiptStatus.Applied, CloneRevs(revs), "");
                                owner.SoloSavedReceipts[msg.ClientRequestGuid] = new SoloSavedReceipt
                                {
                                    RequestHash = soloReqHash,
                                    Result = storedRes,
                                };
                                owner.SoloSavedReceiptOrder.AddLast(msg.ClientRequestGuid);
                                while (owner.SoloSavedReceipts.Count > MaxSoloSavedReceiptsPerMod && owner.SoloSavedReceiptOrder.First != null)
                                {
                                    Guid oldest = owner.SoloSavedReceiptOrder.First.Value;
                                    owner.SoloSavedReceiptOrder.RemoveFirst();
                                    owner.SoloSavedReceipts.Remove(oldest);
                                }
                            }
                        }
                    }
                }

                for (int i = 0; i < offlineChanges.Count; i++)
                    owner.EmitStateChanged(offlineChanges[i]);

                if (onReceipt != null)
                {
                    ModTransactionResult txRes = cachedSoloResult.HasValue
                        ? cachedSoloResult.Value
                        : (casConflict
                            ? new ModTransactionResult(msg.ClientRequestGuid, 0UL, OperationReceiptStatus.Conflict, conflictRevs ?? Array.Empty<uint>(), "Solo CAS revision mismatch.")
                            : new ModTransactionResult(msg.ClientRequestGuid, revs.Length > 0 ? revs[revs.Length - 1] : 0UL, OperationReceiptStatus.Applied, CloneRevs(revs), ""));
                    owner.Faults.ExecuteGuarded("TransactionReceipt", NowMs(), () => onReceipt(txRes));
                }
                return;
            }

            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                bool canSend = coopDed != null && coopDed.Dedicated != null && coopDed.Dedicated.IsConnected;
                if (!canSend)
                {
                    if (onReceipt != null)
                    {
                        var disconnected = new ModTransactionResult(msg.ClientRequestGuid, 0UL,
                            OperationReceiptStatus.Rejected, Array.Empty<uint>(), "Network transport is disconnected.");
                        owner.Faults.ExecuteGuarded("TransactionReceipt", NowMs(), () => onReceipt(disconnected));
                    }
                    return;
                }

                if (msg.WriteMode == ModStateWriteMode.DurableWalTransaction && msg.ClientRequestGuid != Guid.Empty && (onReceipt != null || isSavedKey))
                {
                    lock (Sync)
                    {
                        if (isSavedKey && (PendingTransactions.Contains(owner.ModId, msg.ClientRequestGuid) || owner.UncertainSavedKeys.ContainsKey(msg.ClientRequestGuid)))
                        {
                            var blocked = PendingTransactions.Contains(owner.ModId, msg.ClientRequestGuid)
                                ? new ModTransactionResult(msg.ClientRequestGuid, 0UL, OperationReceiptStatus.Pending, Array.Empty<uint>(), "Transaction is already in flight.")
                                : new ModTransactionResult(msg.ClientRequestGuid, 0UL, OperationReceiptStatus.UnknownOrArchived, Array.Empty<uint>(), "Transaction outcome is uncertain.");
                            if (onReceipt != null)
                                QueuedCallbacks.Enqueue(MakeTransactionCompletion(new PendingTxEntry { Mod = owner, Callback = onReceipt, IsSavedKey = true }, blocked));
                            return;
                        }
                        PendingTransactions.Register(owner.ModId, msg.ClientRequestGuid, new PendingTxEntry
                        {
                            Mod = owner,
                            Callback = onReceipt ?? (_ => { }),
                            IsSavedKey = isSavedKey,
                        }, SafeRealtime() + 30f);
                    }
                }

                coopDed.Dedicated.Send(msg, DeliveryMethod.ReliableOrdered);
                return;
            }
        }

        private static uint SendMediaStreamInternal(ModHandle owner, uint targetNetId, ModMediaKind mediaKind, byte[] data)
        {
            if (data == null || data.Length == 0 || data.Length > ModStreamInspector.MaxStreamTotalBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Rejected media stream due to invalid length.");
                return 0u;
            }

            byte[] sha;
            using (var s = SHA256.Create())
                sha = s.ComputeHash(data);

            int firstLen = Math.Min(ModStreamInspector.MaxStreamChunkBytes, data.Length);
            var firstChunk = new byte[firstLen];
            Buffer.BlockCopy(data, 0, firstChunk, 0, firstLen);

            if (!ModStreamInspector.ValidateBeginPayload(mediaKind, firstChunk, (uint)data.Length, sha, out string inspectErr))
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Blocked outbound media stream: " + inspectErr);
                return 0u;
            }

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
                return 0u;

            byte[] payloadCopy = null;
            if (firstLen < data.Length)
            {
                payloadCopy = new byte[data.Length];
                Buffer.BlockCopy(data, 0, payloadCopy, 0, data.Length);
            }

            uint streamId;
            lock (Sync)
            {
                if (payloadCopy != null && OutboundStreams.Count >= MaxOutboundStreams)
                {
                    Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Too many concurrent outbound streams (max " + MaxOutboundStreams + "); dropped.");
                    return 0u;
                }
                streamId = _nextStreamId++;
                if (streamId == 0u) streamId = _nextStreamId++;
                if (payloadCopy != null)
                {
                    OutboundStreams[streamId] = new OutboundStreamRecord
                    {
                        ModId = owner.ModId,
                        StreamId = streamId,
                        TargetNetId = targetNetId,
                        MediaKind = mediaKind,
                        Payload = payloadCopy,
                        Offset = firstLen,
                        NextChunkIndex = 1,
                    };
                }
            }

            var beginMsg = new ModStreamChunkMsg
            {
                ModId = owner.ModId,
                StreamId = streamId,
                PeerNetId = targetNetId,
                Stage = ModStreamStage.Begin,
                MediaKind = mediaKind,
                TotalBytes = (uint)data.Length,
                ChunkIndex = 0,
                HeaderSha256 = sha,
                Data = firstChunk,
            };
            SendStreamWireMessage(beginMsg, targetNetId);

            if (payloadCopy == null)
            {
                SendStreamWireMessage(new ModStreamChunkMsg
                {
                    ModId = owner.ModId,
                    StreamId = streamId,
                    PeerNetId = targetNetId,
                    Stage = ModStreamStage.End,
                    MediaKind = mediaKind,
                    TotalBytes = (uint)data.Length,
                    ChunkIndex = 1,
                }, targetNetId);
            }

            return streamId;
        }

        internal static int ActiveOutboundStreamCount
        {
            get
            {
                lock (Sync) return OutboundStreams.Count;
            }
        }

        private const int OutboundStreamChunksPerTick = 4;
        private const int MaxOutboundStreams = 32;

        private static void PumpOutboundStreams()
        {
            List<KeyValuePair<ModStreamChunkMsg, uint>> toSend = null;
            lock (Sync)
            {
                if (OutboundStreams.Count == 0)
                    return;

                if (CurrentTopology == SessionTopology.Offline)
                {
                    OutboundStreams.Clear();
                    return;
                }

                toSend = new List<KeyValuePair<ModStreamChunkMsg, uint>>(OutboundStreamChunksPerTick);
                List<uint> finished = null;
                int budget = OutboundStreamChunksPerTick;

                foreach (KeyValuePair<uint, OutboundStreamRecord> kv in OutboundStreams)
                {
                    OutboundStreamRecord rec = kv.Value;
                    if (rec == null || rec.Aborted || rec.Payload == null)
                    {
                        (finished ?? (finished = new List<uint>())).Add(kv.Key);
                        continue;
                    }

                    while (budget > 0 && rec.Offset < rec.Payload.Length)
                    {
                        int len = Math.Min(ModStreamInspector.MaxStreamChunkBytes, rec.Payload.Length - rec.Offset);
                        var slice = new byte[len];
                        Buffer.BlockCopy(rec.Payload, rec.Offset, slice, 0, len);
                        toSend.Add(new KeyValuePair<ModStreamChunkMsg, uint>(new ModStreamChunkMsg
                        {
                            ModId = rec.ModId,
                            StreamId = rec.StreamId,
                            PeerNetId = rec.TargetNetId,
                            Stage = ModStreamStage.Data,
                            MediaKind = rec.MediaKind,
                            TotalBytes = (uint)rec.Payload.Length,
                            ChunkIndex = rec.NextChunkIndex++,
                            Data = slice,
                        }, rec.TargetNetId));
                        rec.Offset += len;
                        budget--;
                    }

                    if (rec.Offset >= rec.Payload.Length)
                    {
                        toSend.Add(new KeyValuePair<ModStreamChunkMsg, uint>(new ModStreamChunkMsg
                        {
                            ModId = rec.ModId,
                            StreamId = rec.StreamId,
                            PeerNetId = rec.TargetNetId,
                            Stage = ModStreamStage.End,
                            MediaKind = rec.MediaKind,
                            TotalBytes = (uint)rec.Payload.Length,
                            ChunkIndex = rec.NextChunkIndex,
                        }, rec.TargetNetId));
                        (finished ?? (finished = new List<uint>())).Add(kv.Key);
                    }

                    if (budget <= 0)
                        break;
                }

                if (finished != null)
                {
                    for (int i = 0; i < finished.Count; i++)
                        OutboundStreams.Remove(finished[i]);
                }
            }

            if (toSend != null)
            {
                for (int i = 0; i < toSend.Count; i++)
                    SendStreamWireMessage(toSend[i].Key, toSend[i].Value);
            }
        }

        private static void AbortOutboundStreamInternal(ModHandle owner, uint streamId)
        {
            if (owner == null || streamId == 0u) return;
            OutboundStreamRecord abortedRec = null;
            lock (Sync)
            {
                if (!OutboundStreams.TryGetValue(streamId, out OutboundStreamRecord rec) || rec == null || rec.ModId != owner.ModId)
                    return;
                rec.Aborted = true;
                abortedRec = rec;
                OutboundStreams.Remove(streamId);
            }

            SendStreamWireMessage(new ModStreamChunkMsg
            {
                ModId = owner.ModId,
                StreamId = streamId,
                PeerNetId = abortedRec.TargetNetId,
                Stage = ModStreamStage.Abort,
                MediaKind = abortedRec.MediaKind,
                TotalBytes = abortedRec.Payload != null ? (uint)abortedRec.Payload.Length : 0u,
                ChunkIndex = abortedRec.NextChunkIndex,
            }, abortedRec.TargetNetId);
        }

        private static void SendStreamWireMessage(ModStreamChunkMsg msg, uint targetNetId)
        {
            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Dedicated || topo == SessionTopology.EmbeddedBubble)
            {
                CoopBehaviour coopDed = CoopBehaviour.Instance;
                if (coopDed != null && coopDed.Dedicated != null)
                    coopDed.Dedicated.Send(msg, DeliveryMethod.ReliableOrdered);
                return;
            }
        }

        private const byte RpcEnvelopeRequest = 0x01;
        private const byte RpcEnvelopeResponse = 0x02;
        private const int MaxPendingRpcs = 512;

        private static QueuedCallback MakeRpcCompletion(ModHandle mod, Action<ModPayloadReader> callback, string site,
            ushort method, byte[] body = null) => new QueuedCallback
        {
            TargetMod = mod,
            Site = site + method,
            IsTerminalCompletion = true,
            Invoke = () => callback?.Invoke(body == null ? null : new ModPayloadReader(body)),
        };

        private static void SendRpcInternal(
            ModHandle owner,
            ModRoutingTarget target,
            ushort messageId,
            Action<ModPayloadWriter> write,
            Action<ModPayloadReader> onResponse,
            long timeoutMs)
        {
            if (owner == null || IsWorldOperationMessage(owner.ModId, messageId) || ReservedConsumableMessage(owner.ModId, messageId))
            {
                if (onResponse != null && owner != null)
                {
                    lock (Sync)
                        QueuedCallbacks.Enqueue(MakeRpcCompletion(owner, onResponse, "RpcError#", messageId));
                }
                return;
            }

            byte[] reqBody = SerializeModPayload(owner, write);
            if (reqBody.Length + 5 > ModPacketReliableMsg.MaxPayloadBytes)
            {
                Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] RPC payload too large (" + reqBody.Length + "); dropped.");
                if (onResponse != null)
                {
                    lock (Sync)
                        QueuedCallbacks.Enqueue(MakeRpcCompletion(owner, onResponse, "RpcTooLarge#", messageId));
                }
                return;
            }

            uint corrId;
            lock (Sync)
            {
                if (onResponse != null && PendingRpcs.Count >= MaxPendingRpcs)
                {
                    Plugin.Logger?.LogWarning("[ModApi][" + owner.ModGuid + "] Too many pending RPC calls (max " + MaxPendingRpcs + ").");
                    QueuedCallbacks.Enqueue(MakeRpcCompletion(owner, onResponse, "RpcQuota#", messageId));
                    return;
                }
                corrId = _nextRpcCorrId++;
                if (_nextRpcCorrId == 0u) _nextRpcCorrId = 1u;
            }

            SessionTopology topo = CurrentTopology;
            if (topo == SessionTopology.Offline)
            {
                if (IsSoloWorld && target == ModRoutingTarget.ToBubbleLeader)
                {
                    Func<ModPacketContext, ModPayloadReader, byte[]> soloHandler;
                    lock (Sync) owner.RpcHandlers.TryGetValue(messageId, out soloHandler);
                    if (soloHandler != null)
                    {
                        var soloCtx = new ModPacketContext(CurrentLocalNetId(), owner.ModId, messageId, reliable: true, 0u, 0u);
                        byte[] copyReq = (byte[])reqBody.Clone();
                        lock (Sync)
                        {
                            QueuedCallbacks.Enqueue(new QueuedCallback
                            {
                                TargetMod = owner,
                                Site = "SoloRpc#" + messageId,
                                IfSessionCloses = onResponse == null ? null : MakeRpcCompletion(owner, onResponse, "RpcSessionClosed#", messageId),
                                Invoke = () =>
                                {
                                    byte[] resp = null;
                                    try { resp = soloHandler(soloCtx, new ModPayloadReader(copyReq)) ?? Array.Empty<byte>(); }
                                    finally { onResponse?.Invoke(resp == null ? null : new ModPayloadReader(resp)); }
                                },
                            });
                        }
                        return;
                    }
                }
                if (onResponse != null)
                {
                    lock (Sync)
                        QueuedCallbacks.Enqueue(MakeRpcCompletion(owner, onResponse, "RpcOffline#", messageId));
                }
                return;
            }

            byte[] envelope = new byte[5 + reqBody.Length];
            envelope[0] = RpcEnvelopeRequest;
            Buffer.BlockCopy(BitConverter.GetBytes(corrId), 0, envelope, 1, 4);
            if (reqBody.Length > 0) Buffer.BlockCopy(reqBody, 0, envelope, 5, reqBody.Length);

            if (onResponse != null)
            {
                float safeTimeoutSec = Mathf.Clamp(timeoutMs, 100L, 60000L) / 1000f;
                lock (Sync)
                {
                    PendingRpcs[corrId] = new PendingRpcEntry
                    {
                        Mod = owner,
                        MessageId = messageId,
                        ExpectedTarget = target,
                        Callback = onResponse,
                        DeadlineRealtime = SafeRealtime() + safeTimeoutSec,
                    };
                }
            }

            SendReliableInternal(owner, target, messageId, 0u, 0, includeSelf: target == ModRoutingTarget.ToBubbleLeader,
                w => w.WriteRawBytes(envelope, 0, envelope.Length));
        }

        private static bool TryHandleRpcReliablePacket(ModHandle handle, ModPacketReliableMsg msg, ModPacketContext ctx)
        {
            byte[] payload = msg.Payload;
            if (payload == null || payload.Length < 5)
                return false;

            byte kind = payload[0];
            if (kind != RpcEnvelopeRequest && kind != RpcEnvelopeResponse)
                return false;

            uint corrId = BitConverter.ToUInt32(payload, 1);
            if (kind == RpcEnvelopeResponse)
            {
                lock (Sync)
                {
                    if (!PendingRpcs.TryGetValue(corrId, out PendingRpcEntry pending) ||
                        pending.Mod.ModId != handle.ModId || pending.MessageId != msg.MessageId ||
                        (pending.ExpectedTarget == ModRoutingTarget.ToWorldServer && ctx.SenderNetId != 1u))
                        return false;
                    byte[] body = new byte[payload.Length - 5];
                    if (body.Length > 0) Buffer.BlockCopy(payload, 5, body, 0, body.Length);
                    // Claim and enqueue in one critical section. Close or timeout can never win the same call.
                    PendingRpcs.Remove(corrId);
                    QueuedCallbacks.Enqueue(MakeRpcCompletion(pending.Mod, pending.Callback, "RpcResponse#", pending.MessageId, body));
                }
                return true;
            }

            Func<ModPacketContext, ModPayloadReader, byte[]> rpcHandler;
            lock (Sync)
            {
                if (!handle.RpcHandlers.TryGetValue(msg.MessageId, out rpcHandler))
                    return false;
            }

            byte[] reqBody = new byte[payload.Length - 5];
            if (reqBody.Length > 0) Buffer.BlockCopy(payload, 5, reqBody, 0, reqBody.Length);
            lock (Sync)
            {
                if (!DataCallbackBudget.TryReserve(reqBody.Length)) return true;
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = handle,
                    Site = "RpcRequest#" + msg.MessageId,
                    Invoke = () =>
                    {
                        byte[] respBody = rpcHandler(ctx, new ModPayloadReader(reqBody)) ?? Array.Empty<byte>();
                        if (respBody.Length + 5 > ModPacketReliableMsg.MaxPayloadBytes)
                        {
                            Plugin.Logger?.LogWarning("[ModApi][" + handle.ModGuid + "] RPC response too large (" + respBody.Length + "); dropped.");
                            return;
                        }
                        byte[] env = new byte[5 + respBody.Length];
                        env[0] = RpcEnvelopeResponse;
                        Buffer.BlockCopy(BitConverter.GetBytes(corrId), 0, env, 1, 4);
                        if (respBody.Length > 0) Buffer.BlockCopy(respBody, 0, env, 5, respBody.Length);

                        uint localNet = CurrentLocalNetId();
                        if (ctx.SenderNetId != 0u && ctx.SenderNetId == localNet)
                        {
                            TryHandleRpcReliablePacket(handle, new ModPacketReliableMsg
                            {
                                ModId = handle.ModId,
                                MessageId = msg.MessageId,
                                PeerNetId = localNet,
                                Payload = env,
                            }, ctx);
                        }
                        else if (ctx.SenderNetId == 1u)
                        {
                            SendReliableInternal(handle, ModRoutingTarget.ToWorldServer, msg.MessageId, 0u, 0, includeSelf: false,
                                w => w.WriteRawBytes(env, 0, env.Length));
                        }
                        else if (ctx.SenderNetId != 0u)
                        {
                            SendReliableInternal(handle, ModRoutingTarget.ToSpecificPlayer, msg.MessageId, ctx.SenderNetId, 0, includeSelf: false,
                                w => w.WriteRawBytes(env, 0, env.Length));
                        }
                    },
                });
            }
            return true;
        }

        // ---- Local delivery (includeSelf and Solo) ---------------------------

        private static void DeliverLoopbackReliable(ModHandle owner, ModPacketReliableMsg msg)
        {
            var ctx = new ModPacketContext(msg.PeerNetId, msg.ModId, msg.MessageId, reliable: true, 0u, 0u);
            if (TryHandleRpcReliablePacket(owner, msg, ctx))
                return;
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!owner.ReliableHandlers.TryGetValue(msg.MessageId, out handler)) return;
            }
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = owner,
                    Site = "LoopbackReliable#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void DeliverLoopbackUnreliable(ModHandle owner, ModPacketUnreliableMsg msg)
        {
            Action<ModPacketContext, ModPayloadReader> handler;
            lock (Sync)
            {
                if (!owner.UnreliableHandlers.TryGetValue(msg.MessageId, out handler)) return;
            }
            byte[] copy = (byte[])(msg.Payload ?? Array.Empty<byte>()).Clone();
            var ctx = new ModPacketContext(msg.PeerNetId, msg.ModId, msg.MessageId, reliable: false, 0u, 0u);
            lock (Sync)
            {
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = owner,
                    Site = "LoopbackUnreliable#" + msg.MessageId,
                    Invoke = () => handler(ctx, new ModPayloadReader(copy)),
                });
            }
        }

        private static void EnqueueCallbackForAll(ModHandle[] handles, string site, Action<ModHandle> perMod)
        {
            for (int i = 0; i < handles.Length; i++)
            {
                ModHandle mod = handles[i];
                QueuedCallbacks.Enqueue(new QueuedCallback
                {
                    TargetMod = mod,
                    Site = site,
                    Invoke = () => perMod(mod),
                });
            }
        }

        private static IAuthorityContext GetAuthority()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            return coop != null ? coop.Authority : null;
        }

        private static uint CurrentLocalNetId()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return 0u;
            return SessionGateway.LocalNetId();
        }

        private static Guid CurrentLocalPlayerId()
        {
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return Guid.Empty;
            // Dedicated keeps its key loaded across disconnects. It must not replace
            // the slot's local identity after returning to Solo.
            if (!IsSoloWorld)
                return coop.IsDedicatedActive ? coop.Dedicated.PlayerId : Guid.Empty;
            if (Guid.TryParse(coop.LocalProfileGuid, out Guid parsed))
                return parsed;
            return Guid.Empty;
        }

        private static long NowMs() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

        private static readonly System.Diagnostics.Stopwatch FallbackClock = System.Diagnostics.Stopwatch.StartNew();
        private static bool _unityRealtimeUnavailable;
        private static bool _unityFrameCountUnavailable;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static float ReadUnityRealtimeUnsafe() => Time.realtimeSinceStartup;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static int ReadUnityFrameCountUnsafe() => Time.frameCount;

        internal static float SafeRealtime()
        {
            if (!_unityRealtimeUnavailable)
            {
                try { return ReadUnityRealtimeUnsafe(); }
                catch { _unityRealtimeUnavailable = true; }
            }
            return (float)FallbackClock.Elapsed.TotalSeconds;
        }

        internal static int SafeFrameCount()
        {
            if (!_unityFrameCountUnavailable)
            {
                try { return ReadUnityFrameCountUnsafe(); }
                catch { _unityFrameCountUnavailable = true; }
            }
            return 1;
        }

        internal static void SetModInputCapture(ModHandle owner, ModInputCaptureFlags flags)
        {
            if (owner == null) return;
            int frame = (flags & ModInputCaptureFlags.ConsumedEscape) != 0 ? SafeFrameCount() : -1;
            lock (Sync)
            {
                owner.InputCaptureFlags = flags & ~ModInputCaptureFlags.ConsumedEscape;
                if (frame >= 0)
                    owner.ConsumedEscapeFrame = frame;
            }
        }

        internal static bool AnyModTypingText
        {
            get
            {
                lock (Sync)
                {
                    for (int i = 0; i < OrderedHandles.Count; i++)
                    {
                        ModHandle h = OrderedHandles[i];
                        if (h.Faults.IsTripped) continue;
                        if ((h.InputCaptureFlags & ModInputCaptureFlags.TypingText) != 0)
                            return true;
                    }
                }
                return false;
            }
        }

        internal static bool AnyModSuppressingGameplayInput(int frameCount)
        {
            lock (Sync)
            {
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    if (h.Faults.IsTripped) continue;
                    if ((h.InputCaptureFlags & (ModInputCaptureFlags.SuppressGameplayInput | ModInputCaptureFlags.TypingText)) != 0)
                        return true;
                    if (h.ConsumedEscapeFrame >= 0 && h.ConsumedEscapeFrame == frameCount)
                        return true;
                }
            }
            return false;
        }

        internal static CoopUiBlockFlags GetExternalUiBlocksForMod(uint excludeModId)
        {
            CoopUiBlockFlags blocks = CoopUiBlockFlags.None;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null)
            {
                if (coop.ModalOverlayOpen) blocks |= CoopUiBlockFlags.ModalOverlay;
                if (coop.InternalMenuTypingText) blocks |= CoopUiBlockFlags.TypingText;
                if (coop.WorldGameplayPaused) blocks |= CoopUiBlockFlags.WorldGameplayPaused;
                if (coop.IsMoneyHandOffering) blocks |= CoopUiBlockFlags.MoneyHandOffering;
                if (coop.GameMenu != null && coop.GameMenu.WorldMenuOpen) blocks |= CoopUiBlockFlags.WorldMenuOpen;
            }

            int frame = SafeFrameCount();
            try
            {
                if (CoopKeybinds.IsCaptureSuppressingAt(frame))
                    blocks |= CoopUiBlockFlags.KeybindCapture;
            }
            catch
            {
            }

            lock (Sync)
            {
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    if (h.ModId == excludeModId || h.Faults.IsTripped) continue;
                    if ((h.InputCaptureFlags & ModInputCaptureFlags.TypingText) != 0)
                        blocks |= CoopUiBlockFlags.TypingText;
                    if ((h.InputCaptureFlags & ModInputCaptureFlags.SuppressGameplayInput) != 0 ||
                        (h.ConsumedEscapeFrame >= 0 && h.ConsumedEscapeFrame == frame))
                        blocks |= CoopUiBlockFlags.OtherModSuppressingInput;
                }
            }
            return blocks;
        }

        internal static void ShowToastInternal(string text, float lifetimeSeconds)
        {
            if (string.IsNullOrEmpty(text)) return;
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return;
            float clamped = lifetimeSeconds;
            if (float.IsNaN(clamped) || float.IsInfinity(clamped) || clamped <= 0f)
                clamped = 5f;
            else if (clamped > 30f)
                clamped = 30f;
            coop.ShowToast(text, clamped);
        }

        internal static bool TryResolveExactPlayerName(uint netId, out string name)
        {
            name = "";
            if (netId == 0u) return false;
            if (TryResolvePeerName(netId, out string dirName) && !string.IsNullOrWhiteSpace(dirName))
            {
                name = dirName;
                return true;
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return false;

            uint localNet = SessionGateway.LocalNetId();
            if (coop.Dedicated != null && coop.Dedicated.IsActive)
            {
                if (netId == localNet && !string.IsNullOrWhiteSpace(coop.Dedicated.LocalPlayerName))
                {
                    name = coop.Dedicated.LocalPlayerName;
                    return true;
                }
                var roster = coop.Dedicated.LatestCrewRoster;
                if (roster != null && roster.OnlinePlayers != null)
                {
                    for (int i = 0; i < roster.OnlinePlayers.Length; i++)
                    {
                        var entry = roster.OnlinePlayers[i];
                        if (entry != null && entry.NetId == netId && !string.IsNullOrWhiteSpace(entry.Name))
                        {
                            name = entry.Name;
                            return true;
                        }
                    }
                }
                return false;
            }

            return false;
        }

        internal static bool IsKnownSessionPeer(uint netId)
        {
            if (netId == 0u) return false;
            lock (Sync)
            {
                if (Endpoints.IsKnownPeer(netId))
                    return true;
            }
            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop == null) return false;
            if (coop.Dedicated != null && coop.Dedicated.IsActive)
            {
                var dRoster = coop.Dedicated.LatestCrewRoster;
                if (dRoster != null && dRoster.OnlinePlayers != null)
                {
                    for (int i = 0; i < dRoster.OnlinePlayers.Length; i++)
                    {
                        var entry = dRoster.OnlinePlayers[i];
                        if (entry != null && entry.NetId == netId)
                            return true;
                    }
                }
            }
            return false;
        }

        internal static uint[] GetSessionPeerNetIds()
        {
            uint selfNet = CurrentLocalNetId();
            var set = new HashSet<uint>();
            lock (Sync)
                Endpoints.CollectKnownPeerNetIds(selfNet, set);

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null)
            {
                if (coop.Dedicated != null && coop.Dedicated.IsActive)
                {
                    var dRoster = coop.Dedicated.LatestCrewRoster;
                    if (dRoster != null && dRoster.OnlinePlayers != null)
                    {
                        for (int i = 0; i < dRoster.OnlinePlayers.Length; i++)
                        {
                            var entry = dRoster.OnlinePlayers[i];
                            if (entry != null && entry.NetId != 0u && entry.NetId != selfNet)
                                set.Add(entry.NetId);
                        }
                    }
                }
            }

            if (set.Count == 0) return Array.Empty<uint>();
            var arr = new uint[set.Count];
            set.CopyTo(arr);
            Array.Sort(arr);
            return arr;
        }

        private static bool ConstantTimeEqual(byte[] a, byte[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }
    }
}
