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
            lock (Sync)
            {
                _sessionActiveFlag = true;
                NegotiatedServerEndpoints.Clear();
                AdvertisedServerEndpoints.Clear();
                HasServerEndpointsAdvertisement = false;
                ServerBerths.Clear();
                if (effectiveModApis != null)
                {
                    for (int i = 0; i < effectiveModApis.Length; i++)
                    {
                        NegotiatedModApiEntry e = effectiveModApis[i];
                        if (e != null && e.ModId != 0u)
                            NegotiatedServerEndpoints[e.ModId] = e;
                    }
                }
                if (localNetId != 0u && localPlayerId != Guid.Empty)
                    PeerPlayerIdByNetId[localNetId] = localPlayerId;
            }
        }

        internal static void OnDedicatedBubblePrewarm(VesselManifestDto[] vessels)
        {
            if (vessels == null) return;
            lock (Sync)
            {
                for (int i = 0; i < vessels.Length; i++)
                {
                    VesselManifestDto v = vessels[i];
                    if (v != null && v.BoatIndex != 0 && v.VesselId != Guid.Empty)
                    {
                        VesselIdsByBoat[v.BoatIndex] = v.VesselId;
                        BoatByVesselId[v.VesselId] = v.BoatIndex;
                    }
                }
            }
        }

        internal static void OnDedicatedBubbleAssign(BubbleAssignMsg assign, uint localNetId)
        {
            if (assign == null) return;
            ModHandle[] snapshot;
            var released = new List<ushort>();
            var acquired = new List<ushort>();

            lock (Sync)
            {
                snapshot = OrderedHandles.ToArray();
                var nextSim = new HashSet<ushort>();
                if (assign.LeaderNetId == localNetId && assign.SimulatedBoatIndices != null)
                {
                    for (int i = 0; i < assign.SimulatedBoatIndices.Length; i++)
                        nextSim.Add(assign.SimulatedBoatIndices[i]);
                }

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
                        var relCtx = new VesselSimReleasedContext(b, vid, assign.Reason.ToString());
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
        }

        internal static void OnDedicatedVesselRegistered(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 || boatIndex == BoatLocator.NoBoat || vesselId == Guid.Empty)
                return;
            lock (Sync)
            {
                if (VesselIdsByBoat.TryGetValue(boatIndex, out Guid prevId) && prevId != Guid.Empty && prevId != vesselId)
                    BoatByVesselId.Remove(prevId);
                if (BoatByVesselId.TryGetValue(vesselId, out ushort prevBoat) && prevBoat != 0 && prevBoat != boatIndex)
                    VesselIdsByBoat.Remove(prevBoat);
                VesselIdsByBoat[boatIndex] = vesselId;
                BoatByVesselId[vesselId] = boatIndex;
            }
        }

        internal static void OnDedicatedVesselRemoved(ushort boatIndex, Guid vesselId)
        {
            if (boatIndex == 0 && vesselId == Guid.Empty)
                return;
            lock (Sync)
            {
                if (boatIndex != 0 && VesselIdsByBoat.TryGetValue(boatIndex, out Guid mappedId))
                {
                    VesselIdsByBoat.Remove(boatIndex);
                    if (mappedId != Guid.Empty)
                        BoatByVesselId.Remove(mappedId);
                }
                if (vesselId != Guid.Empty && BoatByVesselId.TryGetValue(vesselId, out ushort mappedBoat))
                {
                    BoatByVesselId.Remove(vesselId);
                    if (mappedBoat != 0)
                        VesselIdsByBoat.Remove(mappedBoat);
                }
            }
        }

        internal static void SeedDedicatedBootstrapVessels(JoinBootstrapData bootstrap)
        {
            if (bootstrap == null || bootstrap.Vessels == null)
                return;
            lock (Sync)
            {
                for (int i = 0; i < bootstrap.Vessels.Count; i++)
                {
                    VesselRecord vr = bootstrap.Vessels[i];
                    if (vr != null && vr.BoatIndex != 0 && vr.VesselId != Guid.Empty)
                    {
                        VesselIdsByBoat[vr.BoatIndex] = vr.VesselId;
                        BoatByVesselId[vr.VesselId] = vr.BoatIndex;
                    }
                }
            }
        }

        internal static void OnDedicatedCatchUpComplete(string worldId, uint localNetId, Guid localPlayerId, JoinBootstrapData bootstrap)
        {
            SeedDedicatedBootstrapVessels(bootstrap);
            ModHandle[] snapshot;
            lock (Sync)
            {
                _sessionActiveFlag = true;
                if (localNetId != 0u && localPlayerId != Guid.Empty)
                    PeerPlayerIdByNetId[localNetId] = localPlayerId;

                snapshot = OrderedHandles.ToArray();
                if (!_sessionStartedEmitted)
                {
                    _sessionStartedEmitted = true;
                    QueuedCallback[] preStartCallbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
                    QueuedCallbacks.Clear();

                    CoopBehaviour coop = CoopBehaviour.Instance;
                    bool isLeader = coop != null && coop.Authority != null && coop.Authority.HasBubbleAssignment && coop.Authority.IsBubbleLeader;
                    bool isAuth = coop != null && coop.IsBubbleHosting;
                    var startCtx = new ModSessionStartedContext(CurrentTopology, localNetId, localPlayerId, isLeader, isAuth);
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
                if (playerId != Guid.Empty)
                {
                    PeerPlayerIdByNetId[netId] = playerId;
                    if (_p2pHostDb != null)
                        _p2pHostDb.Players[playerId] = new PlayerRecord { PlayerId = playerId, CurrentNetId = netId };
                }

                var map = new Dictionary<uint, ushort>();
                if (mods != null)
                {
                    for (int i = 0; i < mods.Length; i++)
                    {
                        ModRegistrationRecord r = mods[i];
                        if (r != null && r.ModId != 0u)
                            map[r.ModId] = r.SchemaVersion == 0 ? (ushort)1 : r.SchemaVersion;
                    }
                }
                PeerModSchemasByNetId[netId] = map;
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
                PeerModSchemasByNetId.Remove(netId);
                PeerPlayerIdByNetId.Remove(netId);
                PeerNameByNetId.Remove(netId);
                if (pid != Guid.Empty && _p2pHostDb != null)
                    _p2pHostDb.Players.Remove(pid);

                CoopBehaviour coop = CoopBehaviour.Instance;
                isHost = coop != null && coop.Net != null && coop.Net.Role == Role.Host && coop.Net.State == LinkState.Connected;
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

            lock (Sync)
            {
                snapshot = OrderedHandles.ToArray();
                wasStarted = _sessionStartedEmitted;
                _sessionActiveFlag = false;
                _sessionStartedEmitted = false;
                _p2pClientAwaitingInitialBaseline = false;

                VesselIdsByBoat.Clear();
                BoatByVesselId.Clear();
                PeerModSchemasByNetId.Clear();
                NegotiatedServerEndpoints.Clear();
                AdvertisedServerEndpoints.Clear();
                HasServerEndpointsAdvertisement = false;
                ServerBerths.Clear();
                PeerPlayerIdByNetId.Clear();
                PeerNameByNetId.Clear();
                PendingTransactions.Clear();
                PendingBaselines.Clear();
                ActiveSimulatedBoats.Clear();
                PendingVesselAcquired.Clear();
                PendingHandoverDeadline.Clear();
                BufferedHandoverElapsed.Clear();
                AcquiredNotifiedBoats.Clear();
                P2PRemotePeers.Clear();
                QueuedCallbacks.Clear();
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

                for (int i = 0; i < snapshot.Length; i++)
                {
                    ModHandle h = snapshot[i];
                    h.StateCache.Clear();
                    h.BubbleService.ClearSession();
                    h.Faults.ResetForNewSession();
                    h.SoloRevisionSeq = 0u;
                    h.InputCaptureFlags = ModInputCaptureFlags.None;
                    h.ConsumedEscapeFrame = -1;
                }
            }

            for (int i = 0; i < abortedStreams.Count; i++)
                try { abortedStreams[i].Dispose(); } catch { }

            CoopModApiBridgeEntry.ClearBridgeLeases();

            if (wasStarted)
            {
                var endedCtx = new ModSessionEndedContext(reason);
                for (int i = 0; i < snapshot.Length; i++)
                    snapshot[i].EmitSessionEnded(endedCtx);
            }
        }

        // ---- Frame Tick / Dispatch -----------------------------------------

        public static void Tick(float dt)
        {
            ModHandle[] snapshot;
            QueuedCallback[] callbacks;
            PendingVesselAcquiredSnapshot(out VesselSimAcquiredContext[] flushAcquired);
            float nowRt = SafeRealtime();

            CoopBehaviour coop = CoopBehaviour.Instance;
            bool deferDedicatedBootstrapCallbacks = coop != null && coop.Dedicated != null && coop.Dedicated.IsActive && !_sessionStartedEmitted;

            lock (Sync)
            {
                if (_p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted && nowRt >= _p2pClientJoinBaselineDeadline)
                    EmitP2PClientSessionStartedLocked();

                bool deferBootstrapCallbacks = deferDedicatedBootstrapCallbacks || (_p2pClientAwaitingInitialBaseline && !_sessionStartedEmitted);
                snapshot = OrderedHandles.ToArray();
                if (deferBootstrapCallbacks)
                {
                    callbacks = Array.Empty<QueuedCallback>();
                }
                else
                {
                    callbacks = QueuedCallbacks.Count > 0 ? QueuedCallbacks.ToArray() : Array.Empty<QueuedCallback>();
                    QueuedCallbacks.Clear();
                }

                if (PendingTransactions.Count > 0)
                {
                    var expired = new List<Guid>();
                    foreach (KeyValuePair<Guid, PendingTxEntry> kv in PendingTransactions)
                    {
                        if (nowRt - kv.Value.CreatedRealtime > 30f)
                            expired.Add(kv.Key);
                    }
                    for (int i = 0; i < expired.Count; i++)
                        PendingTransactions.Remove(expired[i]);
                }

                if (InboundStreams.Count > 0)
                {
                    var timedOut = new List<ulong>();
                    foreach (KeyValuePair<ulong, InboundStreamBuffer> kv in InboundStreams)
                    {
                        if (nowRt - kv.Value.LastActivityRealtime > 30f)
                            timedOut.Add(kv.Key);
                    }
                    for (int i = 0; i < timedOut.Count; i++)
                    {
                        if (InboundStreams.TryGetValue(timedOut[i], out InboundStreamBuffer b))
                            b.Buffer?.Dispose();
                        InboundStreams.Remove(timedOut[i]);
                    }
                }
            }

            for (int i = 0; i < callbacks.Length; i++)
            {
                QueuedCallback q = callbacks[i];
                if (q.TargetMod != null)
                    q.TargetMod.Faults.ExecuteGuarded(q.Site, NowMs(), q.Invoke);
                else
                    q.Invoke?.Invoke();
            }

            for (int i = 0; i < flushAcquired.Length; i++)
            {
                VesselSimAcquiredContext ctx = flushAcquired[i];
                for (int m = 0; m < snapshot.Length; m++)
                    snapshot[m].EmitVesselAcquired(ctx);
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

        private static void PendingVesselAcquiredSnapshot(out VesselSimAcquiredContext[] result)
        {
            float nowRt = SafeRealtime();
            lock (Sync)
            {
                bool sessionReadyForFlush = CoopBehaviour.Instance != null
                    ? (IsInSession && _sessionStartedEmitted)
                    : (_sessionActiveFlag && _sessionStartedEmitted);
                if (PendingVesselAcquired.Count == 0 || !sessionReadyForFlush)
                {
                    result = Array.Empty<VesselSimAcquiredContext>();
                    return;
                }
                var ready = new List<VesselSimAcquiredContext>(PendingVesselAcquired.Count);
                var removeKeys = new List<ushort>(PendingVesselAcquired.Count);
                foreach (KeyValuePair<ushort, VesselSimAcquiredContext> kv in PendingVesselAcquired)
                {
                    if (PendingHandoverDeadline.TryGetValue(kv.Key, out float deadline) && nowRt < deadline)
                        continue;
                    ready.Add(kv.Value);
                    removeKeys.Add(kv.Key);
                }
                for (int i = 0; i < removeKeys.Count; i++)
                {
                    ushort b = removeKeys[i];
                    PendingVesselAcquired.Remove(b);
                    PendingHandoverDeadline.Remove(b);
                    AcquiredNotifiedBoats.Add(b);
                }
                result = ready.Count > 0 ? ready.ToArray() : Array.Empty<VesselSimAcquiredContext>();
            }
        }

    }
}
