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
        // ---- Session & Dedicated Lifecycle Hooks ---------------------------

        internal static void OnDedicatedHandshakeAck(NegotiatedModApiEntry[] effectiveModApis, uint localNetId, Guid localPlayerId)
        {
            System.Threading.Volatile.Write(ref _worldOperationThreadId, Environment.CurrentManagedThreadId);
            ModSyncOwnership.Reset(); // This world's list follows the acknowledgement; servers before API 5 send none.
            ForEachScope(scope => scope.Reset());
            lock (Sync)
            {
                _sessionActiveFlag = true;
                Endpoints.ResetForDedicatedHandshake(effectiveModApis, localNetId, localPlayerId);
                _dedicatedSupply = effectiveModApis != null && Array.Exists(effectiveModApis, e =>
                    e != null && e.ModId == ModConsumable.ModId && e.SchemaVersion == ModConsumable.Schema &&
                    e.Requirement == ModRequirementPolicy.WorldCritical && (e.NegotiatedFlags & ModConsumable.NegotiatedFlag) != 0);
            }
            ForEachBinding(bindings => bindings.EndSession()); // The world sends all of its values again.
        }

        internal static void OnDedicatedBubblePrewarm(VesselManifestDto[] vessels)
        {
            if (vessels == null) return;
            lock (Sync)
                EntityBridge.SeedFromManifests(vessels);
        }

        internal static void OnDedicatedBubbleAssign(BubbleAssignMsg assign, uint localNetId)
        {
            if (assign == null) return;
            var active = assign.LeaderNetId == localNetId && assign.SimulatedBoatIndices != null
                ? new HashSet<ushort>(assign.SimulatedBoatIndices) : new HashSet<ushort>();
            lock (Sync) ApplyDedicatedSimulationRosterLocked(active, assign.Reason.ToString());
        }

        internal static void OnDedicatedBubbleStateChanged(
            uint bubbleId,
            uint bubbleEpoch,
            uint leaderNetId,
            bool isBubbleLeader,
            uint[] memberNetIds,
            uint localNetId,
            string reason)
        {
            lock (Sync)
            {
                bool wasLeader = _hasNotifiedBubbleState && _lastNotifiedIsLeader;
                bool authorityChanged = !_hasNotifiedBubbleState ||
                    _lastNotifiedBubbleId != bubbleId ||
                    _lastNotifiedBubbleEpoch != bubbleEpoch ||
                    _lastNotifiedLeaderNetId != leaderNetId ||
                    _lastNotifiedIsLeader != isBubbleLeader;

                _lastNotifiedBubbleId = bubbleId;
                _lastNotifiedBubbleEpoch = bubbleEpoch;
                _lastNotifiedLeaderNetId = leaderNetId;
                _lastNotifiedIsLeader = isBubbleLeader;
                _hasNotifiedBubbleState = true;

                var nextPeers = new HashSet<uint>();
                if (memberNetIds != null)
                {
                    for (int i = 0; i < memberNetIds.Length; i++)
                    {
                        uint m = memberNetIds[i];
                        if (m != 0u && m != localNetId) nextPeers.Add(m);
                    }
                }

                List<uint> joinedPeers = null;
                List<uint> leftPeers = null;
                if (_sessionStartedEmitted)
                {
                    foreach (uint p in nextPeers)
                        if (!ActiveBubblePeers.Contains(p)) (joinedPeers ?? (joinedPeers = new List<uint>())).Add(p);
                    foreach (uint p in ActiveBubblePeers)
                        if (!nextPeers.Contains(p)) (leftPeers ?? (leftPeers = new List<uint>())).Add(p);
                }

                ActiveBubblePeers.Clear();
                foreach (uint p in nextPeers) ActiveBubblePeers.Add(p);

                if (!_sessionStartedEmitted || OrderedHandles.Count == 0)
                    return;

                ModHandle[] snapshot = OrderedHandles.ToArray();
                if (authorityChanged)
                {
                    var ctx = new ModBubbleAuthorityChangedContext(
                        bubbleId, bubbleEpoch, leaderNetId, isBubbleLeader, wasLeader, reason ?? "");
                    EnqueueCallbackForAll(snapshot, "BubbleAuthorityChanged", h => h.EmitBubbleAuthorityChanged(ctx));
                }
                if (leftPeers != null)
                {
                    for (int i = 0; i < leftPeers.Count; i++)
                    {
                        uint pid = leftPeers[i];
                        EnqueueCallbackForAll(snapshot, "PeerLeftBubble", h => h.EmitPeerLeftBubble(pid));
                    }
                }
                if (joinedPeers != null)
                {
                    for (int i = 0; i < joinedPeers.Count; i++)
                    {
                        uint pid = joinedPeers[i];
                        EnqueueCallbackForAll(snapshot, "PeerJoinedBubble", h => h.EmitPeerJoinedBubble(pid));
                    }
                }
            }
        }

        internal static void NotifyItemRegistered(uint itemId, int prefabIndex, GameObject go)
        {
            if (itemId == 0u || go == null) return;
            ForEachBinding(bindings => bindings.OnObjectLoaded(ModStateKeyRef.Item(itemId)));
            lock (Sync)
            {
                if (OrderedHandles.Count == 0 || (!_sessionActiveFlag && !IsSoloWorld)) return;
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    if (h.HasItemRegisteredSubscribers)
                    {
                        QueuedCallbacks.Enqueue(new QueuedCallback
                        {
                            TargetMod = h,
                            Site = "ItemRegistered",
                            Invoke = () => { if (go != null) h.EmitItemRegistered(itemId, prefabIndex, go); },
                        });
                    }
                }
            }
        }

        internal static void NotifyItemDespawned(uint itemId)
        {
            if (itemId == 0u) return;
            lock (Sync)
            {
                if (OrderedHandles.Count == 0 || (!_sessionActiveFlag && !IsSoloWorld)) return;
                for (int i = 0; i < OrderedHandles.Count; i++)
                {
                    ModHandle h = OrderedHandles[i];
                    if (h.HasItemDespawnedSubscribers)
                    {
                        QueuedCallbacks.Enqueue(new QueuedCallback
                        {
                            TargetMod = h,
                            Site = "ItemDespawned",
                            Invoke = () => h.EmitItemDespawned(itemId),
                        });
                    }
                }
            }
        }

        private sealed class ScopedVesselEventWitness
        {
            internal CoopSessionContext Authority;
            internal LocalScopedVesselLease Lease;

            internal bool IsCurrent() => Authority.TryGetActiveScopedLease(Lease.Boat, out var current) &&
                Lease.EqualsLease(current) && BoatGenerationBook.Session.Get(Lease.Boat) == Lease.Generation;
        }

        private static readonly Dictionary<ushort, ScopedVesselEventWitness> ScopedVesselEvents =
            new Dictionary<ushort, ScopedVesselEventWitness>();

        // A server roster is only a revocation/fencing hint on this lane.
        // The exact local native promotion is the only source of acquisitions.
        internal static void PruneDedicatedScopedVesselEvents(BubbleAssignReason reason)
        {
            lock (Sync)
            {
                var removed = new List<ushort>();
                foreach (var pair in ScopedVesselEvents)
                    if (!pair.Value.IsCurrent()) removed.Add(pair.Key);
                foreach (ushort boat in removed) ScopedVesselEvents.Remove(boat);
                ApplyDedicatedSimulationRosterLocked(new HashSet<ushort>(ScopedVesselEvents.Keys), reason.ToString());
            }
        }

        internal static void OnDedicatedScopedVesselActivated(CoopSessionContext authority, LocalScopedVesselLease lease)
        {
            lock (Sync)
            {
                if (!_sessionStartedEmitted || !authority.TryGetActiveScopedLease(lease.Boat, out var current) ||
                    !lease.EqualsLease(current) || BoatGenerationBook.Session.Get(lease.Boat) != lease.Generation) return;
                if (ScopedVesselEvents.TryGetValue(lease.Boat, out var existing))
                {
                    if (existing.IsCurrent()) return;
                    bool hadBuffered = BufferedHandoverElapsed.TryGetValue(lease.Boat, out var buffered);
                    ScopedVesselEvents.Remove(lease.Boat);
                    ApplyDedicatedSimulationRosterLocked(new HashSet<ushort>(ScopedVesselEvents.Keys), "ScopedGenerationChanged");
                    if (hadBuffered) BufferedHandoverElapsed[lease.Boat] = buffered;
                }
                ScopedVesselEvents[lease.Boat] = new ScopedVesselEventWitness { Authority = authority, Lease = lease };
                ApplyDedicatedSimulationRosterLocked(new HashSet<ushort>(ScopedVesselEvents.Keys), "ScopedGrant");
            }
        }

        internal static void OnDedicatedScopedVesselFreeze(ushort[] boats)
        {
            if (boats == null || boats.Length == 0) return;
            FlushVesselBindings(boats);
            lock (Sync)
            {
                foreach (ushort boat in boats) ScopedVesselEvents.Remove(boat);
                ApplyDedicatedSimulationRosterLocked(new HashSet<ushort>(ScopedVesselEvents.Keys), "ScopedFreeze");
            }
        }

        private static void ApplyDedicatedSimulationRosterLocked(HashSet<ushort> nextSim, string releaseReason)
        {
            ModHandle[] snapshot = OrderedHandles.ToArray();
            var released = new List<ushort>();
            var acquired = new List<ushort>();

            foreach (ushort prev in ActiveSimulatedBoats)
            {
                if (!nextSim.Contains(prev))
                    released.Add(prev);
            }
            foreach (ushort next in nextSim)
            {
                if (!ActiveSimulatedBoats.Contains(next))
                    acquired.Add(next);
            }

            ActiveSimulatedBoats.Clear();
            foreach (ushort s in nextSim) ActiveSimulatedBoats.Add(s);

            if (_sessionStartedEmitted)
            {
                float nowRt = SafeRealtime();
                for (int i = 0; i < released.Count; i++)
                {
                    ushort b = released[i];
                    AcquiredNotifiedBoats.Remove(b);
                    PendingVesselAcquired.Remove(b);
                    PendingHandoverDeadline.Remove(b);
                    BufferedHandoverElapsed.Remove(b);
                    TryResolveVesselId(b, out Guid vid);
                    var relCtx = new VesselSimReleasedContext(b, vid, releaseReason);
                    EnqueueCallbackForAll(snapshot, "VesselSimulationReleased", h => h.EmitVesselReleased(relCtx));
                }
                for (int i = 0; i < acquired.Count; i++)
                {
                    ushort b = acquired[i];
                    if (BufferedHandoverElapsed.TryGetValue(b, out VesselSimAcquiredContext buffered))
                    {
                        BufferedHandoverElapsed.Remove(b);
                        PendingVesselAcquired[b] = buffered;
                        PendingHandoverDeadline.Remove(b);
                    }
                    else if (!AcquiredNotifiedBoats.Contains(b))
                    {
                        TryResolveVesselId(b, out Guid vid);
                        PendingVesselAcquired[b] = new VesselSimAcquiredContext(
                            b, vid, ModBaselineReason.VesselHandover, 0.0, 0.0);
                        PendingHandoverDeadline[b] = nowRt + 1.8f;
                    }
                }
            }
        }

        internal static void OnDedicatedVesselRegistered(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || vesselId == Guid.Empty)
                return;
            lock (Sync)
                EntityBridge.RegisterVessel(boatIndex, vesselId);
        }

        internal static void OnDedicatedVesselRemoved(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 && vesselId == Guid.Empty)
                return;
            lock (Sync)
                EntityBridge.RemoveVessel(boatIndex, vesselId);
        }

        internal static void SeedDedicatedBootstrapVessels(JoinBootstrapData bootstrap)
        {
            if (bootstrap == null || bootstrap.Vessels == null)
                return;
            lock (Sync)
                EntityBridge.SeedFromVessels(bootstrap.Vessels);
        }

        internal static void OnDedicatedCatchUpComplete(string worldId, uint localNetId, Guid localPlayerId, JoinBootstrapData bootstrap)
        {
            SeedDedicatedBootstrapVessels(bootstrap);
            ModHandle[] snapshot;
            lock (Sync)
            {
                _sessionActiveFlag = true;
                string normalizedWorldId = worldId ?? "";
                _activeDedicatedWorldId = normalizedWorldId;
                Endpoints.SetPeerPlayerId(localNetId, localPlayerId);

                snapshot = OrderedHandles.ToArray();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    ModHandle h = snapshot[i];
                    h.SoloSavedReceipts.Clear();
                    h.SoloSavedReceiptOrder.Clear();
                    if (!string.IsNullOrEmpty(normalizedWorldId) &&
                        !string.IsNullOrEmpty(h.UncertainSavedKeysWorldId) &&
                        !string.Equals(h.UncertainSavedKeysWorldId, normalizedWorldId, StringComparison.Ordinal))
                    {
                        h.UncertainSavedKeys.Clear();
                        h.UncertainSavedKeyOrder.Clear();
                    }
                    if (!string.IsNullOrEmpty(normalizedWorldId))
                        h.UncertainSavedKeysWorldId = normalizedWorldId;
                }
                if (!_sessionStartedEmitted)
                {
                    _sessionStartedEmitted = true;
                    QueuedCallback[] preStartCallbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
                    QueuedCallbacks.Clear();

                    CoopBehaviour coop = CoopBehaviour.Instance;
                    bool isLeader = coop != null && coop.Authority != null && coop.Authority.HasBubbleAssignment && coop.Authority.IsBubbleLeader;
                    var startCtx = new ModSessionStartedContext(CurrentTopology, localNetId, localPlayerId, isLeader,
                        isWorldAuthority: false);
                    EnqueueCallbackForAll(snapshot, "SessionStarted", h => h.EmitSessionStarted(startCtx));

                    foreach (ushort b in ActiveSimulatedBoats)
                    {
                        bool hasNewerOverride = PendingVesselAcquired.TryGetValue(b, out VesselSimAcquiredContext existingCtx);
                        if (!hasNewerOverride)
                            hasNewerOverride = BufferedHandoverElapsed.TryGetValue(b, out existingCtx);
                        PendingVesselAcquired.Remove(b);
                        PendingHandoverDeadline.Remove(b);
                        BufferedHandoverElapsed.Remove(b);
                        AcquiredNotifiedBoats.Add(b);
                        TryResolveVesselId(b, out Guid vid);
                        VesselSimAcquiredContext acqCtx = hasNewerOverride
                            ? new VesselSimAcquiredContext(
                                b,
                                existingCtx.VesselId != Guid.Empty ? existingCtx.VesselId : vid,
                                existingCtx.Reason,
                                Math.Max(_pendingJoinElapsedHours, existingCtx.ElapsedGameHours),
                                Math.Max(_pendingJoinElapsedRealSec, existingCtx.ElapsedRealSeconds))
                            : new VesselSimAcquiredContext(b, vid, ModBaselineReason.WorldJoin, _pendingJoinElapsedHours, _pendingJoinElapsedRealSec);
                        EnqueueCallbackForAll(snapshot, "VesselSimulationAcquired", h => h.EmitVesselAcquired(acqCtx));
                    }
                    _pendingJoinElapsedHours = 0.0;
                    _pendingJoinElapsedRealSec = 0.0;

                    for (int i = 0; i < preStartCallbacks.Length; i++)
                        QueuedCallbacks.Enqueue(preStartCallbacks[i]);
                }
            }
        }

        internal static void OnP2PHostStarted()
        {
            lock (Sync)
            {
                _sessionActiveFlag = true;
                _p2pHostDb = new WorldDatabase();
                _p2pHostStore = new ModStateStore(_p2pHostDb);
                ResetClassicItemFixtures();
                P2PRemotePeers.Clear();
                Guid hostPid = CurrentLocalPlayerId();
                if (hostPid != Guid.Empty)
                    _p2pHostDb.Players[hostPid] = new PlayerRecord { PlayerId = hostPid, CurrentNetId = 1u };
                if (!_sessionStartedEmitted)
                {
                    _p2pClientAwaitingInitialBaseline = false;
                    _sessionStartedEmitted = true;
                    ModHandle[] snapshot = OrderedHandles.ToArray();
                    uint netId = CurrentLocalNetId();
                    Guid pid = CurrentLocalPlayerId();
                    var startCtx = new ModSessionStartedContext(SessionTopology.LegacyP2P, netId, pid, isBubbleLeader: true, isWorldAuthority: true);
                    EnqueueCallbackForAll(snapshot, "SessionStarted", h => h.EmitSessionStarted(startCtx));
                }
            }
        }

        internal static void OnP2PClientJoined()
        {
            lock (Sync)
            {
                _sessionActiveFlag = true;
                if (!_sessionStartedEmitted)
                {
                    _p2pClientAwaitingInitialBaseline = true;
                    _p2pClientJoinBaselineDeadline = SafeRealtime() + 0.5f;
                }
            }
        }

        private static void EmitP2PClientSessionStartedLocked()
        {
            if (_sessionStartedEmitted) return;
            _p2pClientAwaitingInitialBaseline = false;
            _sessionStartedEmitted = true;
            ModHandle[] snapshot = OrderedHandles.ToArray();
            QueuedCallback[] preStartCallbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
            QueuedCallbacks.Clear();
            uint netId = CurrentLocalNetId();
            Guid pid = CurrentLocalPlayerId();
            var startCtx = new ModSessionStartedContext(SessionTopology.LegacyP2P, netId, pid, isBubbleLeader: false, isWorldAuthority: false);
            EnqueueCallbackForAll(snapshot, "SessionStarted", h => h.EmitSessionStarted(startCtx));
            for (int i = 0; i < preStartCallbacks.Length; i++)
                QueuedCallbacks.Enqueue(preStartCallbacks[i]);
        }

        internal static void OnP2PPeerValidated(uint netId, Guid playerId, ModRegistrationRecord[] mods)
        {
            if (netId == 0u) return;
            lock (Sync)
            {
                P2PRemotePeers[netId] = new P2PRemotePeerInfo
                {
                    NetId = netId,
                    PlayerId = playerId,
                    Mods = mods ?? Array.Empty<ModRegistrationRecord>(),
                };
                if (playerId != Guid.Empty && _p2pHostDb != null)
                    _p2pHostDb.Players[playerId] = new PlayerRecord { PlayerId = playerId, CurrentNetId = netId };
                Endpoints.RegisterP2PPeer(netId, playerId, mods);
            }
        }

        internal static void OnP2PClientReady(uint netId, NetPeer peer)
        {
            if (netId == 0u || peer == null) return;
            ModStateStore store;
            ModRegistrationRecord[] clientMods = Array.Empty<ModRegistrationRecord>();
            Guid playerId = Guid.Empty;
            var dirEntries = new List<ModStateDeltaEntry>();
            ActiveBubble p2pBubble = null;

            lock (Sync)
            {
                store = _p2pHostStore;
                if (P2PRemotePeers.TryGetValue(netId, out P2PRemotePeerInfo p))
                {
                    clientMods = p.Mods;
                    playerId = p.PlayerId;
                }
                EnsureP2PHostVesselsLocked();
                p2pBubble = new ActiveBubble();
                p2pBubble.MemberNetIds.Add(1u);
                p2pBubble.MemberNetIds.Add(netId);
                foreach (P2PRemotePeerInfo rp in P2PRemotePeers.Values)
                {
                    if (rp.NetId != netId)
                    {
                        p2pBubble.MemberNetIds.Add(rp.NetId);
                        dirEntries.Add(BuildLocalPeerDirectoryEntry(rp.NetId, rp.PlayerId, rp.Mods, deleted: false));
                    }
                }
                if (_p2pHostDb != null)
                {
                    foreach (VesselRecord vr in _p2pHostDb.Vessels.Values)
                        p2pBubble.SimulatedBoatIndices.Add(vr.BoatIndex);
                }
                dirEntries.Add(BuildLocalPeerDirectoryEntry(1u, CurrentLocalPlayerId(), BuildHandshakeRecords(), deleted: false));
            }

            SendClassicConsumableWorld(peer, clientMods);
            if (store != null)
            {
                List<ModStateBaselineMsg> baselines = store.BuildWorldJoinBaselines(playerId, clientMods, p2pBubble, dirEntries);
                for (int i = 0; i < baselines.Count; i++)
                    peer.Send(baselines[i], DeliveryMethod.ReliableOrdered);
            }

            CoopBehaviour coop = CoopBehaviour.Instance;
            if (coop != null && coop.Net != null && coop.Net.Role == Role.Host)
            {
                var delta = new ModStateDeltaMsg
                {
                    ModId = ModStateStore.SystemPeerDirectoryModId,
                    SourceNetId = 1u,
                    Entries = new[] { BuildLocalPeerDirectoryEntry(netId, playerId, clientMods, deleted: false) },
                };
                coop.Net.Broadcast(delta, DeliveryMethod.ReliableOrdered);
            }
        }

        internal static void OnP2PPeerLeft(uint netId)
        {
            if (netId == 0u) return;
            bool isHost = false;
            Guid pid = Guid.Empty;
            lock (Sync)
            {
                if (P2PRemotePeers.TryGetValue(netId, out P2PRemotePeerInfo info))
                    pid = info.PlayerId;
                P2PRemotePeers.Remove(netId);
                PruneStreamsLocked(InboundStreams, 0f, netId);
                PruneStreamsLocked(RelayStreams, 0f, netId);
                Endpoints.RemovePeer(netId);
                if (pid != Guid.Empty && _p2pHostDb != null)
                    _p2pHostDb.Players.Remove(pid);

                CoopBehaviour coop = CoopBehaviour.Instance;
                isHost = coop != null && coop.Net != null && coop.Net.Role == Role.Host && coop.Net.State == LinkState.Connected;
                if (isHost) coop.Items?.ForgetClassicFixtureActor(netId);
            }
            if (isHost)
            {
                var delDelta = new ModStateDeltaMsg
                {
                    ModId = ModStateStore.SystemPeerDirectoryModId,
                    SourceNetId = 1u,
                    Entries = new[] { BuildLocalPeerDirectoryEntry(netId, pid, Array.Empty<ModRegistrationRecord>(), deleted: true) },
                };
                CoopBehaviour coopNow = CoopBehaviour.Instance;
                if (coopNow != null && coopNow.Net != null)
                    coopNow.Net.Broadcast(delDelta, DeliveryMethod.ReliableOrdered);
            }
        }

        internal static void OnBeforeHandoverFreeze(ushort[] boatIndices)
        {
            if (boatIndices == null || boatIndices.Length == 0) return;
            FlushVesselBindings(boatIndices);
            lock (Sync)
            {
                for (int i = 0; i < boatIndices.Length; i++)
                {
                    ushort b = boatIndices[i];
                    PendingVesselAcquired.Remove(b);
                    PendingHandoverDeadline.Remove(b);
                    AcquiredNotifiedBoats.Remove(b);
                }
            }
        }

        internal static void OnSessionTeardown(string reason)
        {
            ModHandle[] snapshot;
            bool wasStarted;
            var abortedStreams = new List<MemoryStream>();
            var transactionCompletions = new List<QueuedCallback>();

            lock (Sync)
            {
                snapshot = OrderedHandles.ToArray();
                wasStarted = _sessionStartedEmitted;
                _teardownInProgress = true;
                _sessionActiveFlag = false;
                _sessionStartedEmitted = false;
                _p2pClientAwaitingInitialBaseline = false;

                EntityBridge.Clear();
                Endpoints.Clear();
                foreach (QueuedCallback callback in QueuedCallbacks)
                    if (callback.IsTransactionCompletion) transactionCompletions.Add(callback);
                foreach (var tx in PendingTransactions.TakeDue(0f, drain: true))
                    transactionCompletions.Add(MakeMissingReceiptCompletion(tx, "Session closed without a transaction receipt; outcome unknown."));
                if (PendingRpcs.Count > 0)
                {
                    foreach (PendingRpcEntry rpc in PendingRpcs.Values)
                    {
                        PendingRpcEntry captured = rpc;
                        transactionCompletions.Add(new QueuedCallback
                        {
                            TargetMod = captured.Mod,
                            Site = "RpcSessionClosed#" + captured.MessageId,
                            Invoke = () => captured.Callback?.Invoke(null),
                        });
                    }
                    PendingRpcs.Clear();
                }
                ActiveBubblePeers.Clear();
                _hasNotifiedBubbleState = false;
                _lastNotifiedBubbleId = 0u;
                _lastNotifiedBubbleEpoch = 0u;
                _lastNotifiedLeaderNetId = 0u;
                _lastNotifiedIsLeader = false;
                PendingBaselines.Clear();
                ActiveSimulatedBoats.Clear();
                ScopedVesselEvents.Clear();
                PendingVesselAcquired.Clear();
                PendingHandoverDeadline.Clear();
                BufferedHandoverElapsed.Clear();
                AcquiredNotifiedBoats.Clear();
                P2PRemotePeers.Clear();
                RelayStreams.Clear();
                QueuedCallbacks.Clear();
                DataCallbackBudget.Reset();
                _pendingJoinElapsedHours = 0.0;
                _pendingJoinElapsedRealSec = 0.0;
                _p2pHostDb = null;
                _p2pHostStore = null;

                foreach (InboundStreamBuffer b in InboundStreams.Values)
                {
                    if (b.Buffer != null) abortedStreams.Add(b.Buffer);
                }
                InboundStreams.Clear();
                OutboundStreams.Clear();

                List<Action> worldOperationCallbacks = new List<Action>();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    ModHandle h = snapshot[i];
                    CollectWorldOperations(h, ending: true, transactionCompletions.Add, worldOperationCallbacks);
                    h.StateCache.Clear();
                    h.SoloSavedReceipts.Clear();
                    h.SoloSavedReceiptOrder.Clear();
                    h.BubbleService.ClearSession();
                    h.Faults.ResetForNewSession();
                    h.SoloRevisionSeq = 0u;
                    h.InputCaptureFlags = ModInputCaptureFlags.None;
                    h.ConsumedEscapeFrame = -1;
                }
            }

            try
            {
                for (int i = 0; i < abortedStreams.Count; i++)
                    try { abortedStreams[i].Dispose(); } catch { }

                ModSyncOwnership.Reset();
                ForEachScope(scope => scope.Reset());
                ResetClassicItemFixtures();
                ClearConsumableSession();
                CoopModApiBridgeEntry.ClearBridgeLeases();
                CoopModApiBridgeEntry.ClearBridgeInterpolators();

                foreach (QueuedCallback callback in transactionCompletions)
                    callback.TargetMod.Faults.ExecuteGuarded(callback.Site, NowMs(), callback.Invoke);

                if (wasStarted)
                {
                    var endedCtx = new ModSessionEndedContext(reason);
                    for (int i = 0; i < snapshot.Length; i++)
                        snapshot[i].EmitSessionEnded(endedCtx);
                }
                ForEachBinding(bindings => bindings.EndSession());
            }
            finally
            {
                lock (Sync) _teardownInProgress = false;
            }
        }

        // ---- Frame Tick / Dispatch -----------------------------------------

        public static void Tick(float dt)
        {
            TickConsumables();
            PumpOutboundStreams();
            ForEachScope(scope => scope.Tick(dt));
            ModHandle[] snapshot;
            QueuedCallback[] callbacks;
            PendingVesselAcquiredSnapshot(out PendingVesselDispatch[] flushAcquired);
            float nowRt = SafeRealtime();

            CoopBehaviour coop = CoopBehaviour.Instance;
            bool deferDedicatedBootstrapCallbacks = coop != null && coop.Dedicated != null && coop.Dedicated.IsActive && !_sessionStartedEmitted;

            lock (Sync)
            {
                if (_p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted && nowRt >= _p2pClientJoinBaselineDeadline)
                    EmitP2PClientSessionStartedLocked();

                foreach (var tx in PendingTransactions.TakeDue(nowRt))
                    QueuedCallbacks.Enqueue(MakeMissingReceiptCompletion(tx, "No transaction receipt before the deadline; outcome unknown."));

                if (PendingRpcs.Count > 0)
                {
                    List<uint> expiredRpcs = null;
                    foreach (KeyValuePair<uint, PendingRpcEntry> kv in PendingRpcs)
                    {
                        if (nowRt >= kv.Value.DeadlineRealtime)
                            (expiredRpcs ?? (expiredRpcs = new List<uint>())).Add(kv.Key);
                    }
                    if (expiredRpcs != null)
                    {
                        for (int i = 0; i < expiredRpcs.Count; i++)
                        {
                            uint id = expiredRpcs[i];
                            PendingRpcEntry rpc = PendingRpcs[id];
                            PendingRpcs.Remove(id);
                            QueuedCallbacks.Enqueue(new QueuedCallback
                            {
                                TargetMod = rpc.Mod,
                                Site = "RpcTimeout#" + rpc.MessageId,
                                Invoke = () => rpc.Callback?.Invoke(null),
                            });
                        }
                    }
                }

                bool deferBootstrapCallbacks = deferDedicatedBootstrapCallbacks || (_p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted);
                snapshot = OrderedHandles.ToArray();
                var worldOperationCallbacks = new List<Action>();
                foreach (ModHandle handle in snapshot)
                    CollectWorldOperations(handle, ending: false, QueuedCallbacks.Enqueue, worldOperationCallbacks);
                if (deferBootstrapCallbacks)
                {
                    callbacks = Array.Empty<QueuedCallback>();
                }
                else
                {
                    callbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
                    QueuedCallbacks.Clear();
                    DataCallbackBudget.Reset();
                }

                PruneStreamsLocked(InboundStreams, nowRt);
                PruneStreamsLocked(RelayStreams, nowRt);
            }

            for (int i = 0; i < callbacks.Length; i++)
            {
                QueuedCallback q = callbacks[i];
                if (q.TargetMod != null)
                    q.TargetMod.Faults.ExecuteGuarded(q.Site, NowMs(), q.Invoke);
                else
                    q.Invoke?.Invoke();
            }

            TickStateBindings();

            for (int i = 0; i < flushAcquired.Length; i++)
            {
                var pending = flushAcquired[i];
                for (int m = 0; m < snapshot.Length; m++)
                {
                    if (pending.Scoped != null && !IsCurrentScopedVesselEvent(pending.Scoped)) break;
                    snapshot[m].EmitVesselAcquired(pending.Context);
                }
            }

            for (int i = 0; i < snapshot.Length; i++)
            {
                ModHandle h = snapshot[i];
                h.BubbleService.TickRenewals();
                h.EmitNetworkTick(dt);
            }
        }

        public static void LateTick(float dt)
        {
            ModHandle[] snapshot;
            lock (Sync) snapshot = OrderedHandles.ToArray();
            for (int i = 0; i < snapshot.Length; i++)
                snapshot[i].EmitNetworkLateTick(dt);
        }

        private static bool IsCurrentScopedVesselEvent(ScopedVesselEventWitness witness)
        {
            lock (Sync)
                return ScopedVesselEvents.TryGetValue(witness.Lease.Boat, out var current) &&
                    ReferenceEquals(witness, current) && witness.IsCurrent();
        }

        private struct PendingVesselDispatch
        {
            internal VesselSimAcquiredContext Context;
            internal ScopedVesselEventWitness Scoped;
        }

        private static void PendingVesselAcquiredSnapshot(out PendingVesselDispatch[] result)
        {
            float nowRt = SafeRealtime();
            lock (Sync)
            {
                bool sessionReadyForFlush = CoopBehaviour.Instance != null
                    ? (IsInSession && _sessionStartedEmitted)
                    : (_sessionActiveFlag && _sessionStartedEmitted);
                if (PendingVesselAcquired.Count == 0 || !sessionReadyForFlush)
                {
                    result = Array.Empty<PendingVesselDispatch>();
                    return;
                }
                var ready = new List<PendingVesselDispatch>(PendingVesselAcquired.Count);
                var removeKeys = new List<ushort>(PendingVesselAcquired.Count);
                var notifiedKeys = new List<ushort>(PendingVesselAcquired.Count);
                foreach (KeyValuePair<ushort, VesselSimAcquiredContext> kv in PendingVesselAcquired)
                {
                    if (PendingHandoverDeadline.TryGetValue(kv.Key, out float deadline) && nowRt < deadline)
                        continue;
                    ScopedVesselEvents.TryGetValue(kv.Key, out var witness);
                    removeKeys.Add(kv.Key);
                    if (witness != null && !witness.IsCurrent())
                        continue;
                    var context = kv.Value;
                    if (witness != null)
                        context = new VesselSimAcquiredContext(context.BoatIndex, witness.Lease.Vessel,
                            context.Reason, context.ElapsedGameHours, context.ElapsedRealSeconds);
                    ready.Add(new PendingVesselDispatch { Context = context, Scoped = witness });
                    notifiedKeys.Add(kv.Key);
                }
                for (int i = 0; i < removeKeys.Count; i++)
                {
                    ushort b = removeKeys[i];
                    PendingVesselAcquired.Remove(b);
                    PendingHandoverDeadline.Remove(b);
                }
                for (int i = 0; i < notifiedKeys.Count; i++)
                    AcquiredNotifiedBoats.Add(notifiedKeys[i]);
                result = ready.Count > 0 ? ready.ToArray() : Array.Empty<PendingVesselDispatch>();
            }
        }

    }
}
