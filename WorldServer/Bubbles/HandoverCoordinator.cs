using System;
using System.Collections.Generic;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public enum HandoverStage : byte
    {
        FreezeSent = 0,
        SnapshotForwarded = 1,
        Committed = 2,
        FailedOver = 3,
    }

    public sealed class PendingHandover
    {
        public uint HandoverId;
        public Guid VesselId;
        public ushort BoatIndex;
        public uint NewBubbleId;
        public uint NewEpoch;
        public uint OldLeaderNetId;
        public uint NewLeaderNetId;
        public HandoverStage Stage;
        public bool IsColdWakeup;
        public long StartedAtMs;
        public long SnapshotAtMs;
        internal VesselHandoverSnapshotMsg OfferedSnapshot;
        internal long CheckpointTickAtOffer;
        internal int SnapshotRetries;
        internal ScopedLease? ScopedOffer;
        internal byte[] ScopedVesselBasis;
        internal VesselManifestDto ScopedManifest;
        // Last granted writer while we are still waiting for a different receiver.
        internal ScopedLease? ScopedOutgoingSource;
        // A continuing, exact source cannot be replaced with a persisted pose.
        internal ScopedLease? ScopedContinuingSource;
        internal bool ScopedFreshFinalRetried;
        internal bool ScopedReacquired;
        internal bool ScopedRetired;
        internal bool ScopedManifestOverflow;
        internal string LastPrepareDispatch;
        internal int PrepareDispatchCount;
        internal bool AnyReadyReceived;
        internal string LastReadyReject;
    }

    /// <summary>
    /// Coordinates Freeze -> Snapshot -> Commit vessel ownership transfers and executes
    /// 1500 ms Leader Failover from the latest BubbleCheckpoint / DB state if an old leader disappears.
    /// </summary>
    public sealed class HandoverCoordinator
    {
        private readonly Dictionary<ushort, PendingHandover> _activeByBoat = new Dictionary<ushort, PendingHandover>();
        private readonly Dictionary<uint, PendingHandover> _activeById = new Dictionary<uint, PendingHandover>();
        // Only the source identity and a comparison with the offered basis survive a failed
        // preparation. Do not retain the old Final/Ready, a lease, or a hard dependency.
        internal readonly struct UncommittedFinalSource
        {
            internal readonly ScopedLease Lease;
            internal readonly long CheckpointTick;
            internal readonly byte[] Basis;
            internal readonly bool HasFinal;
            internal UncommittedFinalSource(ScopedLease lease, long tick, byte[] basis, bool hasFinal)
            { Lease = lease; CheckpointTick = tick; Basis = basis; HasFinal = hasFinal; }
        }
        private readonly Dictionary<ushort, UncommittedFinalSource> _waitingFinalSources = new Dictionary<ushort, UncommittedFinalSource>();
        private uint _nextHandoverId = 1;

        public int ActiveCount => _activeById.Count;

        /// <summary>True while any live vessel takeover/failover handover is in flight (excludes cold wakeups from Parked).</summary>
        public bool HasLiveLeaderHandover
        {
            get
            {
                foreach (var h in _activeById.Values)
                    if (!h.ScopedRetired && !h.IsColdWakeup) return true;
                return false;
            }
        }
        // Experimental opt-in preparation budget; separate from Final/Freeze.
        internal const long ScopedPrepareTimeoutMs = 15_000;
        // A continuing source gets a separate window to Final its current
        // live body. The legacy fallback deadline is not safe for this case.
        internal const long ScopedFinalTimeoutMs = 15_000;

        internal bool CommitScoped(uint sender, ScopedLease ready)
        {
            if (!_activeById.TryGetValue(ready.Transfer, out var pending) ||
                !pending.ScopedOffer.HasValue || !pending.ScopedOffer.Value.Equals(ready))
                return false;
            return OnCommitReceived(sender, new VesselHandoverCommitMsg
            {
                HandoverId = ready.Transfer,
                BoatIndex = ready.Boat,
                NewEpoch = ready.Epoch,
            }, out _);
        }

        internal List<KeyValuePair<uint, VesselHandoverSnapshotMsg>> PollScopedTimeouts(long nowMs, int freezeTimeoutMs,
            WorldDatabase db, out List<PendingHandover> expired)
        {
            expired = new List<PendingHandover>();
            var sends = new List<KeyValuePair<uint, VesselHandoverSnapshotMsg>>();
            foreach (var h in _activeById.Values)
            {
                if (h.ScopedRetired) continue;
                if (h.Stage == HandoverStage.FreezeSent && h.ScopedContinuingSource.HasValue)
                {
                    if (nowMs - h.StartedAtMs >= ScopedFinalTimeoutMs) expired.Add(h);
                    continue; // A live holder can never fall back to a persisted pose.
                }
                if (h.Stage == HandoverStage.FreezeSent &&
                    (h.OldLeaderNetId == 0u || nowMs - h.StartedAtMs >= freezeTimeoutMs))
                {
                    h.Stage = HandoverStage.FailedOver;
                    h.SnapshotAtMs = nowMs;
                    h.OfferedSnapshot = SynthesizeFromDatabase(h, db);
                    sends.Add(new KeyValuePair<uint, VesselHandoverSnapshotMsg>(h.NewLeaderNetId, h.OfferedSnapshot));
                    continue;
                }
                if (h.Stage != HandoverStage.SnapshotForwarded && h.Stage != HandoverStage.FailedOver) continue;
                long age = nowMs - h.SnapshotAtMs;
                if (age >= ScopedPrepareTimeoutMs)
                {
                    expired.Add(h);
                }
                else if (age >= ScopedPrepareTimeoutMs / 2 && h.SnapshotRetries == 0)
                {
                    h.SnapshotRetries++;
                    sends.Add(new KeyValuePair<uint, VesselHandoverSnapshotMsg>(h.NewLeaderNetId, h.OfferedSnapshot));
                }
            }
            foreach (var h in expired)
            {
                if (h.ScopedContinuingSource.HasValue) h.ScopedRetired = true;
                else RetireUnprepared(h);
            }
            return sends;
        }

        internal IEnumerable<PendingHandover> TakeScopedFreshFinalRetries(long nowMs, int freezeTimeoutMs)
        {
            foreach (PendingHandover h in _activeById.Values)
                if (h.ScopedContinuingSource.HasValue && !h.ScopedRetired && h.Stage == HandoverStage.FreezeSent &&
                    !h.ScopedFreshFinalRetried && nowMs - h.StartedAtMs >= Math.Min(ScopedFinalTimeoutMs / 2, freezeTimeoutMs))
                {
                    h.ScopedFreshFinalRetried = true;
                    yield return h;
                }
        }

        internal static VesselHandoverFreezeMsg FreezeMessage(PendingHandover h) => new VesselHandoverFreezeMsg
        {
            HandoverId = h.HandoverId, NewBubbleId = h.NewBubbleId, NewEpoch = h.NewEpoch,
            NewLeaderNetId = h.NewLeaderNetId, BoatIndices = new[] { h.BoatIndex }
        };

        public bool HasActiveHandover(ushort boatIndex) => _activeByBoat.ContainsKey(boatIndex);

        internal bool TryGetActive(ushort boatIndex, out PendingHandover handover) =>
            _activeByBoat.TryGetValue(boatIndex, out handover);

        internal bool TryGetUncommittedSource(ushort boat, PendingHandover pending, out UncommittedFinalSource source)
        {
            if (pending == null) return _waitingFinalSources.TryGetValue(boat, out source);
            if (pending.ScopedOutgoingSource is ScopedLease lease &&
                (pending.Stage == HandoverStage.FreezeSent ||
                 (pending.Stage == HandoverStage.SnapshotForwarded || pending.Stage == HandoverStage.FailedOver) &&
                 pending.ScopedOffer.HasValue && !pending.ScopedManifestOverflow))
            {
                source = new UncommittedFinalSource(
                    lease,
                    pending.CheckpointTickAtOffer,
                    pending.ScopedVesselBasis,
                    pending.Stage == HandoverStage.SnapshotForwarded);
                return true;
            }
            source = default;
            return false;
        }

        // Retiring the offer prevents a delayed Ready from ever granting it. When its
        // actual writer is still in the world we can request a NEW Final on the next handoff.
        internal void RetireUnprepared(PendingHandover h)
        {
            if (!_activeByBoat.TryGetValue(h.BoatIndex, out var active) || !ReferenceEquals(active, h)) return;
            // If neither peer answered (source missed Freeze, receiver missed the cold
            // Prepare), there is no evidence of a live cut to retain through backoff.
            // A real forwarded Final is different: do not hand the former writer a stale DB pose.
            var source = default(UncommittedFinalSource);
            bool hadSource = h.Stage != HandoverStage.FailedOver && TryGetUncommittedSource(h.BoatIndex, h, out source);
            CancelBoat(h.BoatIndex);
            if (hadSource) _waitingFinalSources[h.BoatIndex] = source;
        }

        internal void ForgetFinalSource(ScopedJoinKey departed)
        {
            // Offers to another receiver may remain valid, but this exact connection
            // can no longer be the producer for another Freeze, even if its id is reused.
            foreach (var active in _activeByBoat.Values)
                if (active.ScopedOutgoingSource is ScopedLease lease && lease.Holder.Equals(departed))
                    active.ScopedOutgoingSource = null;
            List<ushort> remove = null;
            foreach (var entry in _waitingFinalSources)
                if (entry.Value.Lease.Holder.Equals(departed))
                    (remove ?? (remove = new List<ushort>())).Add(entry.Key);
            if (remove != null)
                foreach (ushort boat in remove) _waitingFinalSources.Remove(boat);
        }

        public bool CancelBoat(ushort boatIndex)
        {
            _waitingFinalSources.Remove(boatIndex);
            if (!_activeByBoat.TryGetValue(boatIndex, out PendingHandover h))
                return false;
            _activeByBoat.Remove(boatIndex);
            if (h != null)
                _activeById.Remove(h.HandoverId);
            return true;
        }

        public int PurgeMissingVessels(WorldDatabase db)
        {
            if (db == null || (_activeByBoat.Count == 0 && _waitingFinalSources.Count == 0)) return 0;
            var removeBoats = new List<ushort>();
            foreach (var kv in _waitingFinalSources)
                if (!db.TryGetVesselByBoatIndex(kv.Key, out var vessel) || vessel.IsStored ||
                    vessel.Generation != kv.Value.Lease.Generation || vessel.VesselId != kv.Value.Lease.Vessel)
                    removeBoats.Add(kv.Key);
            foreach (var kv in _activeByBoat)
            {
                if (!db.TryGetVesselByBoatIndex(kv.Key, out VesselRecord hv) || hv == null || hv.IsStored)
                    removeBoats.Add(kv.Key);
            }
            foreach (ushort boat in removeBoats) CancelBoat(boat);
            return removeBoats.Count;
        }

        public void CollectHardDependencyEdges(List<HardDependencyEdge> edges)
        {
            if (edges == null) return;
            foreach (var h in _activeByBoat.Values)
            {
                edges.Add(new HardDependencyEdge
                {
                    Kind = HardDependencyKind.ActiveHandover,
                    BoatIndexA = h.BoatIndex,
                    PlayerNetId = h.NewLeaderNetId,
                });
            }
        }

        public VesselHandoverFreezeMsg BeginHandover(
            ushort boatIndex,
            Guid vesselId,
            uint newBubbleId,
            uint newEpoch,
            uint oldLeaderNetId,
            uint newLeaderNetId,
            long nowMs,
            bool isColdWakeup = false) => BeginHandoverCore(boatIndex, vesselId, newBubbleId, newEpoch, oldLeaderNetId,
                newLeaderNetId, nowMs, inheritLegacySource: true, continuingSource: null, outgoingSource: null, isColdWakeup: isColdWakeup);

        internal VesselHandoverFreezeMsg BeginScopedHandover(ushort boatIndex, Guid vesselId, uint newBubbleId,
            uint newEpoch, uint oldLeaderNetId, uint newLeaderNetId, long nowMs, ScopedLease? continuingSource,
            ScopedLease? outgoingSource = null, bool isColdWakeup = false)
            => BeginHandoverCore(boatIndex, vesselId, newBubbleId, newEpoch, oldLeaderNetId, newLeaderNetId,
                nowMs, inheritLegacySource: false, continuingSource: continuingSource, outgoingSource: outgoingSource, isColdWakeup: isColdWakeup);

        private VesselHandoverFreezeMsg BeginHandoverCore(ushort boatIndex, Guid vesselId, uint newBubbleId,
            uint newEpoch, uint oldLeaderNetId, uint newLeaderNetId, long nowMs,
            bool inheritLegacySource, ScopedLease? continuingSource, ScopedLease? outgoingSource = null, bool isColdWakeup = false)
        {
            _waitingFinalSources.Remove(boatIndex);
            if (_activeByBoat.TryGetValue(boatIndex, out PendingHandover prev))
            {
                if (inheritLegacySource && prev.OldLeaderNetId != 0u && prev.OldLeaderNetId != newLeaderNetId)
                {
                    if (prev.OldLeaderNetId != oldLeaderNetId && prev.Stage == HandoverStage.FreezeSent)
                        oldLeaderNetId = prev.OldLeaderNetId;
                }
                _activeById.Remove(prev.HandoverId);
            }

            uint id = _nextHandoverId++;
            if (_nextHandoverId == 0) _nextHandoverId = 1;

            var entry = new PendingHandover
            {
                HandoverId = id,
                VesselId = vesselId,
                BoatIndex = boatIndex,
                NewBubbleId = newBubbleId,
                NewEpoch = newEpoch,
                OldLeaderNetId = oldLeaderNetId,
                NewLeaderNetId = newLeaderNetId,
                Stage = HandoverStage.FreezeSent,
                IsColdWakeup = isColdWakeup,
                StartedAtMs = nowMs,
                ScopedContinuingSource = continuingSource,
                ScopedOutgoingSource = outgoingSource ?? continuingSource,
            };

            _activeByBoat[boatIndex] = entry;
            _activeById[id] = entry;

            return new VesselHandoverFreezeMsg
            {
                HandoverId = id,
                NewBubbleId = newBubbleId,
                NewEpoch = newEpoch,
                NewLeaderNetId = newLeaderNetId,
                BoatIndices = new[] { boatIndex },
            };
        }

        public bool OnSnapshotReceived(
            uint senderNetId,
            VesselHandoverSnapshotMsg snapshot,
            long nowMs,
            out uint forwardToLeaderNetId,
            out VesselHandoverSnapshotMsg forwardMsg)
        {
            forwardToLeaderNetId = 0u;
            forwardMsg = null;
            if (snapshot == null) return false;
            if (!_activeById.TryGetValue(snapshot.HandoverId, out PendingHandover pending)) return false;
            if (pending.Stage != HandoverStage.FreezeSent || pending.ScopedRetired ||
                (pending.ScopedContinuingSource.HasValue && nowMs - pending.StartedAtMs >= ScopedFinalTimeoutMs))
                return false;
            if (pending.OldLeaderNetId != senderNetId || pending.NewEpoch != snapshot.NewEpoch) return false;
            if (pending.BoatIndex != snapshot.BoatIndex) return false;

            pending.Stage = HandoverStage.SnapshotForwarded;
            pending.SnapshotAtMs = nowMs;
            pending.OfferedSnapshot = snapshot;
            forwardToLeaderNetId = pending.NewLeaderNetId;
            forwardMsg = snapshot;
            return true;
        }

        public bool OnCommitReceived(uint senderNetId, VesselHandoverCommitMsg commit, out PendingHandover completed)
        {
            completed = null;
            if (commit == null) return false;
            if (!_activeById.TryGetValue(commit.HandoverId, out PendingHandover pending)) return false;
            if (pending.ScopedRetired || pending.NewLeaderNetId != senderNetId || pending.NewEpoch != commit.NewEpoch) return false;
            if (pending.BoatIndex != commit.BoatIndex || pending.OfferedSnapshot == null ||
                (pending.Stage != HandoverStage.SnapshotForwarded && pending.Stage != HandoverStage.FailedOver))
                return false;

            pending.Stage = HandoverStage.Committed;
            completed = pending;
            _activeById.Remove(pending.HandoverId);
            _activeByBoat.Remove(pending.BoatIndex);
            return true;
        }

        public List<KeyValuePair<uint, VesselHandoverSnapshotMsg>> PollTimeouts(
            long nowMs,
            int handoverTimeoutMs,
            WorldDatabase db)
        {
            var synthesized = new List<KeyValuePair<uint, VesselHandoverSnapshotMsg>>();
            if (handoverTimeoutMs <= 0) handoverTimeoutMs = 1500;

            var due = new List<PendingHandover>();
            var staleCommit = new List<PendingHandover>();
            foreach (var h in _activeById.Values)
            {
                if (h.Stage == HandoverStage.FreezeSent && nowMs - h.StartedAtMs >= handoverTimeoutMs)
                    due.Add(h);
                else if ((h.Stage == HandoverStage.SnapshotForwarded || h.Stage == HandoverStage.FailedOver) &&
                         nowMs - h.SnapshotAtMs >= (long)handoverTimeoutMs * 2L)
                    staleCommit.Add(h);
            }

            for (int i = 0; i < due.Count; i++)
            {
                PendingHandover h = due[i];
                h.Stage = HandoverStage.FailedOver;
                h.SnapshotAtMs = nowMs;
                h.OfferedSnapshot = SynthesizeFromDatabase(h, db);
                synthesized.Add(new KeyValuePair<uint, VesselHandoverSnapshotMsg>(h.NewLeaderNetId, h.OfferedSnapshot));
            }
            for (int i = 0; i < staleCommit.Count; i++)
            {
                PendingHandover h = staleCommit[i];
                // First retry the exact reliable offer. Then retire an old
                // leader overlay and rebase on a fresh canonical manifest and
                // snapshot, with a new ID so no late confirmation can grant it.
                if (h.SnapshotRetries++ == 0)
                {
                    h.SnapshotAtMs = nowMs;
                    synthesized.Add(new KeyValuePair<uint, VesselHandoverSnapshotMsg>(h.NewLeaderNetId, h.OfferedSnapshot));
                    continue;
                }
                _activeById.Remove(h.HandoverId);
                BeginHandover(h.BoatIndex, h.VesselId, h.NewBubbleId, h.NewEpoch, 0u, h.NewLeaderNetId, nowMs, isColdWakeup: h.IsColdWakeup);
                PendingHandover rebased = _activeByBoat[h.BoatIndex];
                rebased.Stage = HandoverStage.FailedOver;
                rebased.SnapshotAtMs = nowMs;
                rebased.OfferedSnapshot = SynthesizeFromDatabase(rebased, db);
                synthesized.Add(new KeyValuePair<uint, VesselHandoverSnapshotMsg>(rebased.NewLeaderNetId, rebased.OfferedSnapshot));
            }
            return synthesized;
        }

        public List<KeyValuePair<uint, VesselHandoverSnapshotMsg>> HandleLeaderDisconnected(
            uint lostLeaderNetId,
            long nowMs,
            WorldDatabase db,
            Func<ushort, ActiveBubble> replacementBubbleSelector)
        {
            var synthesized = new List<KeyValuePair<uint, VesselHandoverSnapshotMsg>>();
            var affected = new List<PendingHandover>();
            foreach (var h in _activeById.Values)
            {
                if (h.OldLeaderNetId == lostLeaderNetId || h.NewLeaderNetId == lostLeaderNetId)
                    affected.Add(h);
            }

            for (int i = 0; i < affected.Count; i++)
            {
                PendingHandover h = affected[i];
                bool replacedTarget = h.NewLeaderNetId == lostLeaderNetId;
                if (replacedTarget)
                {
                    ActiveBubble replacement = replacementBubbleSelector?.Invoke(h.BoatIndex);
                    if (replacement == null || replacement.LeaderNetId == 0u)
                    {
                        _activeById.Remove(h.HandoverId);
                        _activeByBoat.Remove(h.BoatIndex);
                        continue;
                    }
                    h.NewLeaderNetId = replacement.LeaderNetId;
                    h.NewBubbleId = replacement.BubbleId;
                    h.NewEpoch = replacement.BubbleEpoch;
                }

                if (replacedTarget || (h.OldLeaderNetId == lostLeaderNetId && h.Stage == HandoverStage.FreezeSent))
                {
                    h.Stage = HandoverStage.FailedOver;
                    h.SnapshotAtMs = nowMs;
                    h.SnapshotRetries = 0;
                    h.OfferedSnapshot = SynthesizeFromDatabase(h, db);
                    synthesized.Add(new KeyValuePair<uint, VesselHandoverSnapshotMsg>(h.NewLeaderNetId, h.OfferedSnapshot));
                }
            }
            return synthesized;
        }

        // A transfer carries positions for loose items already on this deck. It does
        // not claim shore items, change membership, or unpack a crate/carrier.
        internal static bool IsLooseDeckItem(ItemRecord item, VesselRecord vessel)
            => item != null && vessel != null && !vessel.IsStored && vessel.VesselId != Guid.Empty &&
               item.Placement == ItemPlacementKind.VesselDeck && item.VesselId == vessel.VesselId && !item.Nailed &&
               item.ParentItemId == 0 && item.HolderPlayerId == Guid.Empty &&
               !WorldServerHost.HasNonWorldSceneMetadata(item.SceneKey);

        public static VesselHandoverSnapshotMsg SynthesizeFromDatabase(PendingHandover handover, WorldDatabase db)
        {
            VesselRecord vessel = null;
            if (db != null) db.TryGetVesselByBoatIndex(handover.BoatIndex, out vessel);

            // Match bootstrap order even after a reload changes dictionary iteration order.
            // This is a bounded pose overlay, not a replacement for deck membership.
            var liveItems = Array.Empty<DeckItemPoseDto>();
            if (vessel != null && db != null)
            {
                var ids = new SortedSet<uint>();
                foreach (var item in db.Items.Values)
                {
                    if (!IsLooseDeckItem(item, vessel)) continue;
                    // Current native attachments stay in the canonical manifest,
                    // never in a synthesized loose physics overlay. This hint is
                    // transient: after reload the receiver still verifies its replica.
                    if (item.LastLoosePose.Attached && item.LastLoosePose.Revision == item.ItemRevision &&
                        item.LastLoosePose.SampleTick > 0) continue;
                    if (ids.Count == VesselHandoverSnapshotMsg.MaxLiveItems)
                    {
                        if (item.ItemId >= ids.Max) continue;
                        ids.Remove(ids.Max);
                    }
                    ids.Add(item.ItemId);
                }

                liveItems = new DeckItemPoseDto[ids.Count];
                int index = 0;
                foreach (uint id in ids)
                {
                    ItemRecord item = db.Items[id];
                    liveItems[index++] = new DeckItemPoseDto
                    {
                        ItemId = item.ItemId,
                        PrefabIndex = item.PrefabIndex,
                        LocalPos = item.LocalPos,
                        LocalRot = item.LocalRot,
                        ItemRevision = item.ItemRevision,
                    };
                }
            }

            return new VesselHandoverSnapshotMsg
            {
                HandoverId = handover.HandoverId,
                NewEpoch = handover.NewEpoch,
                BoatIndex = handover.BoatIndex,
                Generation = vessel != null ? vessel.Generation : 1u,
                Tick = db != null ? db.ServerTick : 0L,
                RealPos = vessel != null ? vessel.RealPos : default(UnityEngine.Vector3),
                Rot = vessel != null ? vessel.Rot : UnityEngine.Quaternion.identity,
                LinearVel = vessel != null ? vessel.LinearVel : default(UnityEngine.Vector3),
                AngularVel = vessel != null ? vessel.AngularVel : default(UnityEngine.Vector3),
                RopeLengths = vessel != null ? (float[])vessel.RopeLengths.Clone() : Array.Empty<float>(),
                RudderInput = vessel != null ? vessel.RudderInput : 0f,
                WheelLocked = vessel != null && vessel.WheelLocked,
                Anchor = new AnchorSnapshotDto
                {
                    Set = vessel != null && vessel.AnchorSet,
                    Held = vessel != null && vessel.AnchorHeld,
                    CurrentLength = vessel != null ? vessel.AnchorLength : 0f,
                },
                Moorings = vessel != null ? vessel.Moorings.ToArray() : Array.Empty<MooringLinkDto>(),
                Damage = new BoatDamageDto
                {
                    HullDamage = vessel != null ? vessel.HullDamage : 0f,
                    WaterLevel = vessel != null ? vessel.WaterLevel : 0f,
                    Oakum = vessel != null ? vessel.Oakum : 1f,
                },
                // A cold takeover has no running decay clock. An already sunken vessel
                // has completed the animation and must not cache its cargo again.
                Sunk = vessel != null && vessel.WaterLevel >= 1f,
                SunkTime = vessel != null && vessel.WaterLevel >= 1f ? 1f : 0f,
                SinkRotation = vessel != null && vessel.WaterLevel >= 1f
                    ? ValidOrIdentity(vessel.Rot)
                    : UnityEngine.Quaternion.identity,
                LiveItems = liveItems,
            };
        }

        private static UnityEngine.Quaternion ValidOrIdentity(UnityEngine.Quaternion q)
        {
            if (float.IsNaN(q.x) || float.IsInfinity(q.x) ||
                float.IsNaN(q.y) || float.IsInfinity(q.y) ||
                float.IsNaN(q.z) || float.IsInfinity(q.z) ||
                float.IsNaN(q.w) || float.IsInfinity(q.w))
                return UnityEngine.Quaternion.identity;
            float sq = q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w;
            return sq >= 0.01f && sq <= 100f ? q : UnityEngine.Quaternion.identity;
        }
    }
}
