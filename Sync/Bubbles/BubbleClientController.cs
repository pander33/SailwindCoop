using System;
using System.Collections.Generic;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class VesselHandoverClient
    {
        internal void ForgetIncomingMoorings(ushort target)
        {
            foreach (var takeover in _pendingTakeovers)
            {
                var snapshot = takeover.Snapshot;
                if (snapshot != null && snapshot.BoatIndex != target)
                    snapshot.Moorings = MooringSync.WithoutVesselTarget(snapshot.Moorings, target);
            }
        }
    }

    /// <summary>
    /// Coordinates client-side bubble membership (BubbleAssign), stamped leader request
    /// unwrapping (RelayStampedEnvelope), and 1.5s durable checkpoints (BubbleCheckpoint).
    /// </summary>
    public sealed class BubbleClientController
    {
        public const float CheckpointIntervalSec = 1.5f;
        public const float FarBoatIntervalSec = 0.5f;

        private readonly CoopSessionContext _authority;
        private readonly BoatSync _boats;
        // A server slot may be assigned or withdrawn before any manifest/pose. It never becomes a
        // locally derived geometric alias during this join. This is negative evidence, not a grant.
        private readonly System.Collections.BitArray _worldVesselSlots = new System.Collections.BitArray(1 << 16);
        // A retiring controller must never read or clear the replacement session's handovers.
        private readonly DedicatedClientSession _owner;
        private long _worldVesselSlotsTicket;
        private readonly List<ushort> _simulatedBoats = new List<ushort>();
        // Reuse storage, never the hierarchy: refits and a new leader can change rope order.
        private readonly List<RopeController> _farRopes = new List<RopeController>();
        private readonly List<byte> _farLengths = new List<byte>(FarBoatStateMsg.MaxSailBytes);
        private readonly HashSet<ushort> _slavedBoats = new HashSet<ushort>();
        private readonly Dictionary<ushort, float> _pendingHandoverReleaseAt = new Dictionary<ushort, float>();
        private readonly Dictionary<ushort, float> _handoverHoldStartedAt = new Dictionary<ushort, float>();
        private readonly Dictionary<ushort, Guid> _vesselIdsByBoat = new Dictionary<ushort, Guid>();
        private readonly Dictionary<ushort, VesselManifestDto> _knownVesselStates = new Dictionary<ushort, VesselManifestDto>();
        private readonly Dictionary<ushort, float> _pendingColdWakeupDeadlines = new Dictionary<ushort, float>();
        private readonly HashSet<ushort> _pendingRelocatedPierMoorings = new HashSet<ushort>();
        private struct HandledPier
        {
            public VesselManifestDto Manifest;
            public bool FallbackAnchor;
        }
        private readonly Dictionary<ushort, HandledPier> _coldWakeupMooringsHandled = new Dictionary<ushort, HandledPier>();
        private readonly HashSet<uint> _currentMembers = new HashSet<uint>();
        private float _checkpointTimer;
        private float _farBoatTimer;
        private ushort _lastSentShipyardPreviewBoat;
        private uint _lastSentShipyardPreviewBubble;
        private uint _lastSentShipyardPreviewEpoch;
        private float _shipyardPreviewTimer;
        private bool _hadLeaderState;
        private bool _lastIsLeader;
        private uint _lastLeaderNetId;
        private uint _lastBubbleId;

        public VesselLifecycleCoordinator Lifecycle { get; } = new VesselLifecycleCoordinator();

        public Action<uint> OnMemberDeparted;
        public Action<bool> OnLeaderChanged;
        public Action<uint> OnLeaderNetIdChanged;
        internal Action<ModFeatures> OnFollowerProducersLost;
        internal ModFeatures? ProducerFeatures { get; private set; }
        public uint CurrentEnvelopeSenderNetId { get; private set; }
        public long CheckpointsSent { get; private set; }
        public long FarBoatsSent { get; private set; }
        public long EnvelopesAccepted { get; private set; }
        public long EnvelopesRejected { get; private set; }
        internal int OtherMemberCount
        {
            get
            {
                int count = 0;
                uint localId = _authority.LocalNetId;
                foreach (uint id in _currentMembers)
                    if (id != 0u && id != localId) count++;
                return count;
            }
        }

        public bool HasMember(uint netId) => netId != 0u && _currentMembers.Contains(netId);

        internal uint[] CopyMemberNetIds()
        {
            if (_currentMembers.Count == 0) return Array.Empty<uint>();
            var snapshot = new uint[_currentMembers.Count];
            _currentMembers.CopyTo(snapshot);
            Array.Sort(snapshot);
            return snapshot;
        }

        public BubbleClientController(CoopSessionContext authority, BoatSync boats) : this(authority, boats, null) { }

        internal BubbleClientController(CoopSessionContext authority, BoatSync boats, DedicatedClientSession owner)
        {
            _authority = authority ?? throw new ArgumentNullException(nameof(authority));
            _boats = boats;
            _owner = owner;
        }

        private void SyncWorldVesselSlotsTicket()
        {
            long ticket = _owner?.JoinTicket ?? 0L;
            if (ticket == _worldVesselSlotsTicket) return;
            _worldVesselSlots.SetAll(false);
            _worldVesselSlotsTicket = ticket;
        }

        private void RememberWorldVesselSlots(ushort[] indices)
        {
            if (indices == null) return;
            for (int i = 0; i < indices.Length; i++) _worldVesselSlots[indices[i]] = true;
        }

        internal bool IsIndependentWorldVesselIndex(ushort boat)
        {
            SyncWorldVesselSlotsTicket();
            return _worldVesselSlots[boat] || _knownVesselStates.ContainsKey(boat) ||
                _authority.SimulatesBoat(boat) || _authority.DrivesRemoteBoat(boat);
        }

        public void RegisterBootstrapVessels(JoinBootstrapData bootstrap)
        {
            if (bootstrap == null || bootstrap.Vessels == null) return;
            for (int i = 0; i < bootstrap.Vessels.Count; i++)
            {
                VesselRecord vr = bootstrap.Vessels[i];
                if (vr != null && vr.VesselId != Guid.Empty)
                {
                    DynamicBoatCloneManager.ExpectClone(vr.BoatIndex, vr.IsDynamicClone);
                    _vesselIdsByBoat[vr.BoatIndex] = vr.VesselId;
                    BoatGenerationBook.Session.Set(vr.BoatIndex, Math.Max(1u, vr.Generation));
                    ItemManifestDto[] existingDeckItems = null;
                    if (_knownVesselStates.TryGetValue(vr.BoatIndex, out VesselManifestDto existing) &&
                        existing != null && existing.VesselId == vr.VesselId)
                    {
                        existingDeckItems = existing.DeckItems;
                    }
                    _knownVesselStates[vr.BoatIndex] = new VesselManifestDto
                    {
                        VesselId = vr.VesselId,
                        BoatIndex = vr.BoatIndex,
                        Generation = vr.Generation,
                        PrefabIndex = vr.PrefabIndex,
                        RealPos = vr.RealPos,
                        Rot = vr.Rot,
                        PartLayout = (int[])(vr.PartLayout ?? Array.Empty<int>()).Clone(),
                        HullColors = (int[])(vr.HullColors ?? Array.Empty<int>()).Clone(),
                        // JoinBootstrap vessels do not carry an authoritative DeckItems list; leave
                        // null until a PrewarmManifest arrives so cold wake-up does not treat an
                        // empty default array as "no items on deck" and destroy loaded cargo.
                        DeckItems = existingDeckItems,
                        RopeLengths = (float[])(vr.RopeLengths ?? Array.Empty<float>()).Clone(),
                        RudderInput = vr.RudderInput,
                        WheelLocked = vr.WheelLocked,
                        Anchor = new AnchorSnapshotDto
                        {
                            Set = vr.AnchorSet,
                            Held = vr.AnchorHeld,
                            CurrentLength = vr.AnchorLength,
                        },
                        Damage = new BoatDamageDto
                        {
                            HullDamage = vr.HullDamage,
                            WaterLevel = vr.WaterLevel,
                            Oakum = vr.Oakum,
                        },
                        Moorings = vr.Moorings != null ? vr.Moorings.ToArray() : Array.Empty<MooringLinkDto>(),
                        NeedsInitialDockMooring = vr.NeedsInitialDockMooring,
                        OwnerCrewId = vr.OwnerCrewId,
                        CustomName = vr.CustomName ?? "",
                        PurchasePriceGold = vr.PurchasePriceGold,
                        StarterSetPending = vr.StarterSetPending,
                        HasCustomRig = vr.HasCustomRig,
                        Sails = VesselRecord.CloneSails(vr.Sails),
                        ModRig = vr.ModRig ?? "",
                    };
                    if (!_simulatedBoats.Contains(vr.BoatIndex) && !_slavedBoats.Contains(vr.BoatIndex))
                        _freshColdWakeupBoats.Add(vr.BoatIndex);
                }
            }
        }

        internal bool IsStaleLiveManifest(VesselManifestDto manifest)
        {
            if (_knownVesselStates.TryGetValue(manifest.BoatIndex, out var current) && current != null &&
                VesselManifestOrder.IsPast(manifest.VesselId, manifest.Generation, current.VesselId, current.Generation))
                return true;
            if (_vesselIdsByBoat.TryGetValue(manifest.BoatIndex, out var id) &&
                VesselManifestOrder.IsPast(manifest.VesselId, manifest.Generation, id, BoatGenerationBook.Session.Get(manifest.BoatIndex)))
                return true;
            if (DynamicBoatCloneManager.HasNewerProjectedGeneration(manifest)) return true;
            return _authority.TryGetActiveScopedLease(manifest.BoatIndex, out var lease) &&
                VesselManifestOrder.IsPast(manifest.VesselId, manifest.Generation, lease.Vessel, lease.Generation);
        }

        private void RegisterLiveIdentity(VesselManifestDto manifest)
        {
            ushort slot = manifest.BoatIndex;
            bool alreadyKnown = _vesselIdsByBoat.TryGetValue(slot, out var previous);
            if (!alreadyKnown || previous != manifest.VesselId)
            {
                if (!manifest.IsDynamicClone && alreadyKnown && GameState.playing && !GameState.currentlyLoading)
                    HouseDoorSync.ResetVanillaCabin(slot, DynamicBoatCloneManager.RegisteredObject(slot), manifest.VesselId);
                // The old occupant's routing generation cannot reject the new vessel's first manifest.
                BoatGenerationBook.Session.Set(slot, Math.Max(1u, manifest.Generation));
            }
            _vesselIdsByBoat[slot] = manifest.VesselId;
        }

        public void RegisterPrewarmVessels(VesselManifestDto[] vessels)
        {
            if (vessels == null) return;
            for (int i = 0; i < vessels.Length; i++)
            {
                VesselManifestDto v = vessels[i];
                if (v != null && v.VesselId != Guid.Empty && !IsStaleLiveManifest(v))
                {
                    DynamicBoatCloneManager.ExpectClone(v.BoatIndex, v.IsDynamicClone);
                    RegisterLiveIdentity(v);
                    _knownVesselStates[v.BoatIndex] = v;
                    if (!_simulatedBoats.Contains(v.BoatIndex) && !_slavedBoats.Contains(v.BoatIndex))
                        _freshColdWakeupBoats.Add(v.BoatIndex);
                    if (!v.IsDynamicClone)
                    {
                        DynamicBoatCloneManager.ApplyManifestToVanillaVesselIfLoaded(v);
                    }
                    else if (v.PrefabIndex > 0 && GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready)
                    {
                        DynamicBoatCloneManager.EnsureVesselFromManifest(v);
                    }
                    else
                    {
                        BoatGenerationBook.Session.Set(v.BoatIndex, Math.Max(1u, v.Generation));
                    }
                }
            }
        }

        internal void RequestImmediateCheckpoint()
        {
            _checkpointTimer = CheckpointIntervalSec;
        }

        /// <summary>
        /// Updates cached vessel metadata after an authoritative teleport/recovery of an already-loaded
        /// vessel without scheduling a cold-wakeup deck-item reconciliation (which would wipe live deck
        /// items not yet captured in the server's last 1.5s checkpoint) or triggering a rig rebuild.
        /// </summary>
        internal void UpdateRelocatedVesselInPlace(VesselManifestDto manifest)
        {
            if (manifest == null || manifest.VesselId == Guid.Empty || IsStaleLiveManifest(manifest)) return;
            DynamicBoatCloneManager.ExpectClone(manifest.BoatIndex, manifest.IsDynamicClone);
            RegisterLiveIdentity(manifest);
            _knownVesselStates[manifest.BoatIndex] = manifest;
            _pendingColdWakeupDeadlines.Remove(manifest.BoatIndex);
            _coldWakeupMooringsHandled.Remove(manifest.BoatIndex);
            _freshColdWakeupBoats.Remove(manifest.BoatIndex);
            // Membership alone does not mean the lease for this generation is live.
            if (manifest.NeedsInitialDockMooring)
                _pendingRelocatedPierMoorings.Add(manifest.BoatIndex);
            else
                _pendingRelocatedPierMoorings.Remove(manifest.BoatIndex);
            if (!manifest.IsDynamicClone && DynamicBoatCloneManager.IsHiddenStoredVanillaBoat(manifest.BoatIndex))
                DynamicBoatCloneManager.ApplyManifestToVanillaVesselIfLoaded(manifest);
            else
                DynamicBoatCloneManager.AdvanceAppliedGeneration(manifest.BoatIndex, Math.Max(1u, manifest.Generation));
        }

        internal void ClearNeedsInitialDockMooring(ushort boatIndex)
        {
            _pendingRelocatedPierMoorings.Remove(boatIndex);
            if (_knownVesselStates.TryGetValue(boatIndex, out VesselManifestDto manifest) && manifest != null)
                manifest.NeedsInitialDockMooring = false;
        }

        internal void MarkColdWakeupMooringHandled(ushort boatIndex, bool fallbackAnchor)
        {
            _pendingRelocatedPierMoorings.Remove(boatIndex);
            if (_pendingColdWakeupDeadlines.ContainsKey(boatIndex) &&
                _knownVesselStates.TryGetValue(boatIndex, out var state))
                _coldWakeupMooringsHandled[boatIndex] = new HandledPier { Manifest = state, FallbackAnchor = fallbackAnchor };
        }

        private bool ConsumeColdWakeupMooring(ushort boatIndex, VesselManifestDto state, out bool preserveAnchor)
        {
            preserveAnchor = false;
            if (!_coldWakeupMooringsHandled.TryGetValue(boatIndex, out var handled)) return false;
            _coldWakeupMooringsHandled.Remove(boatIndex);
            if (!ReferenceEquals(handled.Manifest, state)) return false;
            preserveAnchor = handled.FallbackAnchor && state.Anchor?.Set != true;
            return true;
        }

        internal void RecordInitialDockAttempt(ushort boatIndex, bool accepted)
        {
            if (accepted) _pendingRelocatedPierMoorings.Remove(boatIndex);
            else _pendingRelocatedPierMoorings.Add(boatIndex);
        }

        public void RegisterPurchasedVessel(VesselManifestDto manifest, bool instantiateNow)
        {
            if (manifest == null || manifest.VesselId == Guid.Empty || IsStaleLiveManifest(manifest)) return;
            _pendingRelocatedPierMoorings.Remove(manifest.BoatIndex);
            _coldWakeupMooringsHandled.Remove(manifest.BoatIndex);
            DynamicBoatCloneManager.ExpectClone(manifest.BoatIndex, manifest.IsDynamicClone);
            RegisterLiveIdentity(manifest);
            _knownVesselStates[manifest.BoatIndex] = manifest;
            if (!manifest.IsDynamicClone)
            {
                DynamicBoatCloneManager.OnVanillaVesselRegistered(manifest.BoatIndex);
                if (GameState.playing && !GameState.currentlyLoading)
                    DynamicBoatCloneManager.ApplyManifestToVanillaVesselIfLoaded(manifest);
                else
                    BoatGenerationBook.Session.Set(manifest.BoatIndex, Math.Max(1u, manifest.Generation));
            }
            else if (instantiateNow &&
                manifest.PrefabIndex > 0 &&
                GameState.playing &&
                !GameState.currentlyLoading && CoordSpace.Ready)
            {
                DynamicBoatCloneManager.EnsureVesselFromManifest(manifest);
            }
            else
            {
                BoatGenerationBook.Session.Set(manifest.BoatIndex, Math.Max(1u, manifest.Generation));
            }
            if (_simulatedBoats.Contains(manifest.BoatIndex) &&
                SessionGateway.IsBubbleLeader())
            {
                _pendingColdWakeupDeadlines[manifest.BoatIndex] = SafeUnscaledTime() + 12f;
            }
            else if (!_simulatedBoats.Contains(manifest.BoatIndex) && !_slavedBoats.Contains(manifest.BoatIndex))
            {
                _freshColdWakeupBoats.Add(manifest.BoatIndex);
            }
        }

        public void RemoveVessel(ushort boatIndex)
        {
            SyncWorldVesselSlotsTicket();
            _worldVesselSlots[boatIndex] = true;
            MooringSync.Instance?.RetireVessel(boatIndex);
            _authority.RemoveVessel(boatIndex);
            _vesselIdsByBoat.Remove(boatIndex);
            _knownVesselStates.Remove(boatIndex);
            _simulatedBoats.Remove(boatIndex);
            _slavedBoats.Remove(boatIndex);
            _pendingHandoverReleaseAt.Remove(boatIndex);
            _handoverHoldStartedAt.Remove(boatIndex);
            _owner?.Handovers?.ClearFrozenTimestamp(boatIndex);
            _pendingColdWakeupDeadlines.Remove(boatIndex);
            _pendingRelocatedPierMoorings.Remove(boatIndex);
            _coldWakeupMooringsHandled.Remove(boatIndex);
            _freshColdWakeupBoats.Remove(boatIndex);
            _grantedStarterVessels.Remove(boatIndex);
            _starterClaimCooldownUntil.Remove(boatIndex);
            VesselBodyHoldTable.Instance.ReleaseRemovedVessel(boatIndex);
            Lifecycle.NotifyVesselRemoved(boatIndex);
        }

        internal bool TryGetKnownVesselState(ushort boatIndex, out VesselManifestDto state)
            => _knownVesselStates.TryGetValue(boatIndex, out state);

        internal ICollection<VesselManifestDto> KnownVesselStates => _knownVesselStates.Values;

        internal void RememberShipyardOrder(ShipyardOrderWire.Reply applied, bool repair)
        {
            if (!_knownVesselStates.TryGetValue(applied.Boat, out var state) || state == null ||
                state.Generation > applied.Generation) return;
            state.Generation = applied.Generation;
            state.HullColors = (int[])applied.Colors.Clone();
            if (repair && state.Damage != null)
            {
                state.Damage.HullDamage = 0f;
                state.Damage.WaterLevel = 0f;
            }
        }

        internal void ApplyBootstrapSailState()
        {
            foreach (ushort boatIndex in _slavedBoats)
            {
                if (!_knownVesselStates.TryGetValue(boatIndex, out VesselManifestDto manifest)) continue;
                Transform boat = BoatLocator.FindByIndex(boatIndex);
                ApplyManifestReefState(boat, manifest);
            }
        }

        internal static void ApplyManifestReefState(Transform hull, VesselManifestDto manifest, bool newlyCreated = false)
        {
            if (hull == null) return;
            float[] lengths = manifest.RopeLengths;
            bool hasLengths = lengths != null && lengths.Length != 0;
            if (!hasLengths && !newlyCreated && !manifest.StarterSetPending && !manifest.NeedsInitialDockMooring)
                return;

            var ropes = BoatLocator.RigComponents<RopeController>(hull);
            if (hasLengths && ropes.Length != lengths.Length) return;
            for (int i = 0; i < ropes.Length; i++)
            {
                if (ropes[i] is RopeControllerSailReef reef)
                    ControlsSync.ApplyReplicatedRopeLength(reef, hasLengths ? lengths[i] : (reef.reverseReefing ? 1f : 0f));
            }
        }

        internal bool ScopedAuthorityEnabled { get; set; }

        public bool OnBubbleAssign(BubbleAssignMsg msg, uint localNetId, bool isDedicatedClient)
        {
            if (msg == null) return false;

            bool wasLeader = _hadLeaderState && _lastIsLeader;
            uint prevBubbleId = _lastBubbleId;
            if (!_authority.ApplyBubbleAssign(
                msg.BubbleId,
                msg.BubbleEpoch,
                msg.LeaderNetId,
                localNetId,
                msg.SimulatedBoatIndices,
                msg.SlavedBoatIndices,
                isDedicatedClient))
            {
                return false;
            }

            // Only accepted assignments can fence geometric aliases; a delayed rejected packet cannot.
            SyncWorldVesselSlotsTicket();
            RememberWorldVesselSlots(msg.SimulatedBoatIndices);
            RememberWorldVesselSlots(msg.SlavedBoatIndices);
            RememberWorldVesselSlots(msg.PendingHandoverBoatIndices);
            RememberWorldVesselSlots(msg.FencedBoatIndices);
            _authority.ConfigureScopedLeases(ScopedAuthorityEnabled, msg.PendingHandoverBoatIndices);
            _authority.SetServerFencedBoats(msg.FencedBoatIndices);

            ModFeatures lostProducers = ProducerFeatures.GetValueOrDefault() & ~msg.ProducerFeatures.GetValueOrDefault();
            ProducerFeatures = msg.ProducerFeatures;
            var prevSimulated = _simulatedBoats.Count > 0 ? new List<ushort>(_simulatedBoats) : null;
            _simulatedBoats.Clear();
            var nextSimulated = new HashSet<ushort>();
            if (msg.SimulatedBoatIndices != null)
            {
                for (int i = 0; i < msg.SimulatedBoatIndices.Length; i++)
                {
                    ushort boatIdx = msg.SimulatedBoatIndices[i];
                    _simulatedBoats.Add(boatIdx);
                    nextSimulated.Add(boatIdx);
                    bool wasPreviouslySimulated = prevSimulated != null && prevSimulated.Contains(boatIdx);
                    if (ScopedAuthorityEnabled ? _authority.IsScopedLeasePending(boatIdx) :
                        (msg.PendingHandoverBoatIndices != null
                            ? Array.IndexOf(msg.PendingHandoverBoatIndices, boatIdx) >= 0
                            : msg.Reason != BubbleAssignReason.Spawn &&
                              (_slavedBoats.Contains(boatIdx) || _pendingHandoverReleaseAt.ContainsKey(boatIdx))))
                    {
                        if (ScopedAuthorityEnabled && _authority.IsScopedLeasePending(boatIdx))
                        {
                            var handovers = _owner?.Handovers;
                            if (wasLeader && _authority.IsBubbleLeader && prevBubbleId == msg.BubbleId &&
                                wasPreviouslySimulated && ShipyardSync.IsLocalPierPreview(boatIdx))
                                handovers?.MarkContinuingPierPreview(boatIdx);
                            else
                                handovers?.ClearContinuingPierPreview(boatIdx);
                        }
                        // Wait for VesselHandoverSnapshot + BoatLocalItems unpack before dropping slave hold.
                        if (!_pendingHandoverReleaseAt.ContainsKey(boatIdx))
                        {
                            float now = SafeUnscaledTime();
                            _pendingHandoverReleaseAt[boatIdx] = now;
                            if (!_handoverHoldStartedAt.ContainsKey(boatIdx))
                                _handoverHoldStartedAt[boatIdx] = now;
                        }
                        if (_authority.IsScopedLeasePending(boatIdx))
                            _boats?.FreezeForHandover(boatIdx, out _, out _, out _, out _);
                    }
                    else
                    {
                        var handovers = _owner?.Handovers;
                        handovers?.ClearContinuingPierPreview(boatIdx);
                        handovers?.ClearFrozenTimestamp(boatIdx);
                        _pendingHandoverReleaseAt.Remove(boatIdx);
                        _handoverHoldStartedAt.Remove(boatIdx);
                        _boats?.DisengageSlave(boatIdx);
                        if (_authority.IsBubbleLeader &&
                            _freshColdWakeupBoats.Remove(boatIdx) &&
                            (!wasPreviouslySimulated || !wasLeader))
                        {
                            _pendingColdWakeupDeadlines[boatIdx] = SafeUnscaledTime() + 12f;
                        }
                    }
                }
            }

            var nextSlaved = new HashSet<ushort>();
            if (msg.SlavedBoatIndices != null)
            {
                for (int i = 0; i < msg.SlavedBoatIndices.Length; i++)
                {
                    ushort slaveIdx = msg.SlavedBoatIndices[i];
                    nextSlaved.Add(slaveIdx);
                    if (!_slavedBoats.Contains(slaveIdx))
                    {
                        if (ScopedAuthorityEnabled) _boats?.FreezeForHandover(slaveIdx, out _, out _, out _, out _);
                        _boats?.ResetRemotePoseReadiness(slaveIdx);
                    }
                    _pendingHandoverReleaseAt.Remove(slaveIdx);
                    _handoverHoldStartedAt.Remove(slaveIdx);
                    _owner?.Handovers?.ClearFrozenTimestamp(slaveIdx);
                    _pendingColdWakeupDeadlines.Remove(slaveIdx);
                    _pendingRelocatedPierMoorings.Remove(slaveIdx);
                    _coldWakeupMooringsHandled.Remove(slaveIdx);
                    _freshColdWakeupBoats.Remove(slaveIdx);
                }
            }
            foreach (ushort prevSlave in _slavedBoats)
            {
                if (!nextSimulated.Contains(prevSlave) && !nextSlaved.Contains(prevSlave))
                {
                    _pendingHandoverReleaseAt.Remove(prevSlave);
                    _handoverHoldStartedAt.Remove(prevSlave);
                    _owner?.Handovers?.ClearFrozenTimestamp(prevSlave);
                    if (ScopedAuthorityEnabled) _boats?.ReleaseOutOfBubbleToHorizonIdle(prevSlave);
                    else _boats?.DisengageSlave(prevSlave);
                }
            }
            if (prevSimulated != null)
            {
                for (int i = 0; i < prevSimulated.Count; i++)
                {
                    ushort prevSim = prevSimulated[i];
                    if (!nextSimulated.Contains(prevSim))
                    {
                        var handovers = _owner?.Handovers;
                        handovers?.ClearContinuingPierPreview(prevSim);
                        handovers?.ClearFrozenTimestamp(prevSim);
                        ShipyardSync.CloseForHandover(prevSim);
                        if (!nextSlaved.Contains(prevSim))
                        {
                            _pendingHandoverReleaseAt.Remove(prevSim);
                            _handoverHoldStartedAt.Remove(prevSim);
                            _pendingColdWakeupDeadlines.Remove(prevSim);
                            _pendingRelocatedPierMoorings.Remove(prevSim);
                            _coldWakeupMooringsHandled.Remove(prevSim);
                            if (ScopedAuthorityEnabled) _boats?.ReleaseOutOfBubbleToHorizonIdle(prevSim);
                            else _boats?.DisengageSlave(prevSim);
                        }
                    }
                }
            }
            _slavedBoats.Clear();
            foreach (ushort s in nextSlaved) _slavedBoats.Add(s);

            var nextMembers = new HashSet<uint>();
            if (msg.MemberNetIds != null)
            {
                for (int i = 0; i < msg.MemberNetIds.Length; i++)
                {
                    if (msg.MemberNetIds[i] != 0u)
                        nextMembers.Add(msg.MemberNetIds[i]);
                }
            }
            if (_currentMembers.Count > 0 && OnMemberDeparted != null)
            {
                foreach (uint prevId in _currentMembers)
                {
                    if (prevId != localNetId && !nextMembers.Contains(prevId))
                        OnMemberDeparted(prevId);
                }
            }
            _currentMembers.Clear();
            foreach (uint memberId in nextMembers)
                _currentMembers.Add(memberId);

            bool isLeader = _authority.IsBubbleLeader;
            if (!isLeader)
                _owner?.Handovers?.ClearAllContinuingPierPreviews();
            bool roleChanged = !_hadLeaderState || _lastIsLeader != isLeader;
            bool leaderTargetChanged = !_hadLeaderState || _lastLeaderNetId != msg.LeaderNetId || _lastBubbleId != msg.BubbleId;
            _hadLeaderState = true;
            _lastIsLeader = isLeader;
            _lastLeaderNetId = msg.LeaderNetId;
            _lastBubbleId = msg.BubbleId;
            if (roleChanged)
                OnLeaderChanged?.Invoke(isLeader);
            if (leaderTargetChanged)
                OnLeaderNetIdChanged?.Invoke(msg.LeaderNetId);
            // Per-vessel transition dispatch runs after BoatSync has pinned/released bodies.
            var assignedUnion = new List<ushort>(_simulatedBoats.Count + _slavedBoats.Count);
            for (int i = 0; i < _simulatedBoats.Count; i++) assignedUnion.Add(_simulatedBoats[i]);
            foreach (ushort s in _slavedBoats) assignedUnion.Add(s);
            Lifecycle.ApplyAssignment(msg.BubbleId, msg.BubbleEpoch, msg.LeaderNetId, leaderTargetChanged, _authority, assignedUnion);
            // Other adapters already reset on role changes. RE intentionally keeps wrecks during
            // a compatible handoff, so its native producer visuals also need this loss callback.
            if (roleChanged) lostProducers &= ModFeatures.RandomEncounters;
            if (!isLeader && lostProducers != ModFeatures.None)
                OnFollowerProducersLost?.Invoke(lostProducers);

            Plugin.Logger?.LogInfo("[Bubble] Assign BubbleId=" + msg.BubbleId +
                " Epoch=" + msg.BubbleEpoch +
                " Leader=" + msg.LeaderNetId +
                " Reason=" + msg.Reason +
                " Sim=" + _simulatedBoats.Count +
                " Slave=" + (msg.SlavedBoatIndices != null ? msg.SlavedBoatIndices.Length : 0));
            return true;
        }

        public bool TryDispatchEnvelope(
            RelayStampedEnvelopeMsg env,
            Action<MsgType, INetMessage, uint> onInnerMessage)
        {
            if (env == null || onInnerMessage == null)
            {
                EnvelopesRejected++;
                return false;
            }
            if (!_authority.HasBubbleAssignment ||
                !_authority.IsBubbleLeader ||
                env.BubbleId != _authority.ActiveBubbleId ||
                env.BubbleEpoch != _authority.ActiveBubbleEpoch)
            {
                EnvelopesRejected++;
                return false;
            }

            byte[] payload = env.InnerPayload ?? Array.Empty<byte>();
            var reader = new NetDataReader(payload, 0, payload.Length);
            INetMessage inner = Protocol.ReadBody(env.InnerMsgType, reader);
            if (inner == null)
            {
                EnvelopesRejected++;
                return false;
            }

            EnvelopesAccepted++;
            uint prevSender = CurrentEnvelopeSenderNetId;
            CurrentEnvelopeSenderNetId = env.TrueSenderNetId;
            try
            {
                onInnerMessage(env.InnerMsgType, inner, env.TrueSenderNetId);
                return true;
            }
            finally
            {
                CurrentEnvelopeSenderNetId = prevSender;
            }
        }

        internal void RunWithEnvelopeSender(uint senderNetId, Action callback)
        {
            if (callback == null) return;
            uint prevSender = CurrentEnvelopeSenderNetId;
            CurrentEnvelopeSenderNetId = senderNetId;
            try { callback(); }
            finally { CurrentEnvelopeSenderNetId = prevSender; }
        }

        public void Tick(float dt, long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (_authority.HasBubbleAssignment && GameState.playing && !GameState.currentlyLoading && CoordSpace.Ready)
            {
                EnsureAssignedClones(_simulatedBoats);
                EnsureAssignedClones(_slavedBoats);
                DynamicBoatCloneManager.TickVanillaBerths(dt);
            }

            if (sendReliable != null && _authority.HasBubbleAssignment && GameState.playing && !GameState.currentlyLoading)
                SyncShipyardPreviewPresence(dt, sendReliable);

            // Legacy assign has no list of active handovers. A previous slave may
            // simply have cold-woken without any old writer. Never use this
            // compatibility fallback once a corresponding snapshot was received.
            if (_pendingHandoverReleaseAt.Count > 0 &&
                _owner?.SupportsDeckHandoverFence != true)
            {
                float now = SafeUnscaledTime();
                List<ushort> releaseNow = null;
                foreach (var kv in _pendingHandoverReleaseAt)
                {
                    if (now - kv.Value >= 3.5f &&
                        _owner?.Handovers.HasRetainedSnapshot(kv.Key) != true &&
                        !ShipyardSync.Suspended(kv.Key))
                        (releaseNow ?? (releaseNow = new List<ushort>())).Add(kv.Key);
                }
                if (releaseNow != null)
                {
                    for (int i = 0; i < releaseNow.Count; i++)
                    {
                        _pendingHandoverReleaseAt.Remove(releaseNow[i]);
                        _handoverHoldStartedAt.Remove(releaseNow[i]);
                        _owner?.Handovers?.ClearFrozenTimestamp(releaseNow[i]);
                        _boats?.DisengageSlave(releaseNow[i]);
                        ItemSync.Instance?.ReleaseHandoverDeckItems(BoatLocator.FindByIndex(releaseNow[i]), null);
                    }
                }
            }

            if (sendReliable == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader)
                return;

            ProcessPendingColdWakeups();
            ProcessRelocatedPierMoorings();
            ProcessPendingStarterSets(sendReliable);

            _farBoatTimer += dt;
            if (_farBoatTimer >= FarBoatIntervalSec)
            {
                _farBoatTimer = 0f;
                SendFarBoatStatesNow(serverTick, sendReliable);
            }

            _checkpointTimer += dt;
            if (_checkpointTimer < CheckpointIntervalSec) return;
            _checkpointTimer = 0f;

            SendCheckpointNow(serverTick, sendReliable);
        }

        private void SyncShipyardPreviewPresence(float dt, Action<INetMessage, DeliveryMethod> sendReliable)
        {
            ushort activeBoat = ShipyardSync.TryGetActivePreviewBoat(out ushort editingBoat) &&
                (_simulatedBoats.Contains(editingBoat) || _slavedBoats.Contains(editingBoat))
                ? editingBoat
                : (ushort)0;

            uint bubbleId = _authority.ActiveBubbleId;
            uint bubbleEpoch = _authority.ActiveBubbleEpoch;
            if (bubbleId == 0u || bubbleEpoch == 0u) return;

            if (activeBoat == 0)
            {
                if (_lastSentShipyardPreviewBoat != 0)
                {
                    _lastSentShipyardPreviewBoat = 0;
                    _lastSentShipyardPreviewBubble = bubbleId;
                    _lastSentShipyardPreviewEpoch = bubbleEpoch;
                    _shipyardPreviewTimer = 0f;
                    sendReliable(ShipyardPreviewWire.Encode(bubbleId, bubbleEpoch, 0), DeliveryMethod.ReliableOrdered);
                }
                return;
            }

            _shipyardPreviewTimer += dt;
            bool changed = activeBoat != _lastSentShipyardPreviewBoat ||
                bubbleId != _lastSentShipyardPreviewBubble ||
                bubbleEpoch != _lastSentShipyardPreviewEpoch;
            if (!changed && _shipyardPreviewTimer < CheckpointIntervalSec)
                return;

            _lastSentShipyardPreviewBoat = activeBoat;
            _lastSentShipyardPreviewBubble = bubbleId;
            _lastSentShipyardPreviewEpoch = bubbleEpoch;
            _shipyardPreviewTimer = 0f;
            sendReliable(ShipyardPreviewWire.Encode(bubbleId, bubbleEpoch, activeBoat), DeliveryMethod.ReliableOrdered);
        }

        private void EnsureAssignedClones(IEnumerable<ushort> boats)
        {
            foreach (ushort boatIndex in boats)
            {
                // The locator also finds inactive hulls. A hidden stock hull still needs its manifest.
                if (!_knownVesselStates.TryGetValue(boatIndex, out VesselManifestDto manifest) ||
                    (BoatLocator.FindByIndex(boatIndex) != null &&
                     !DynamicBoatCloneManager.IsHiddenStoredVanillaBoat(boatIndex)))
                    continue;
                if (!manifest.IsDynamicClone)
                    DynamicBoatCloneManager.ApplyManifestToVanillaVesselIfLoaded(manifest);
                else
                    DynamicBoatCloneManager.EnsureVesselFromManifest(manifest);
            }
        }

        private readonly HashSet<ushort> _freshColdWakeupBoats = new HashSet<ushort>();
        private readonly Dictionary<ushort, Guid> _grantedStarterVessels = new Dictionary<ushort, Guid>();

        public bool IsPendingColdWakeup(ushort boatIndex)
            => _pendingColdWakeupDeadlines.ContainsKey(boatIndex) || _freshColdWakeupBoats.Contains(boatIndex);

        internal void NotifyHandoverSnapshot(ushort boatIndex)
        {
            // Start the fallback grace period from the accepted snapshot, not an earlier
            // assignment: a server-synthesized snapshot can arrive well after assignment.
            if (_pendingHandoverReleaseAt.ContainsKey(boatIndex))
                _pendingHandoverReleaseAt[boatIndex] = SafeUnscaledTime();
        }

        internal void NotifyHandoverCommitted(ushort boatIndex)
        {
            _pendingHandoverReleaseAt.Remove(boatIndex);
            _handoverHoldStartedAt.Remove(boatIndex);
        }

        internal bool TryGetHandoverHoldStartedAt(ushort boatIndex, out float startedAt)
            => _handoverHoldStartedAt.TryGetValue(boatIndex, out startedAt);

        internal void NotifyHandoverPromoted(ushort boatIndex)
        {
            NotifyHandoverCommitted(boatIndex);
            _pendingColdWakeupDeadlines.Remove(boatIndex);
            // ApplyTakeoverMoorings may still be waiting for the owned hull context.
            _coldWakeupMooringsHandled.Remove(boatIndex);
            _freshColdWakeupBoats.Remove(boatIndex);
        }

        // Assignment can precede clone creation, the gameplay gate or a lease.
        // Do not consume a relocated berth until its mooring context takes over.
        private void ProcessRelocatedPierMoorings()
        {
            if (_pendingRelocatedPierMoorings.Count == 0 || !SessionGateway.IsGameplayConnected() ||
                !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready) return;
            foreach (ushort id in _simulatedBoats)
            {
                if (!_pendingRelocatedPierMoorings.Contains(id) || _pendingHandoverReleaseAt.ContainsKey(id) ||
                    _pendingColdWakeupDeadlines.ContainsKey(id) || ShipyardSync.Suspended(id) ||
                    VesselRelocationRunner.IsRelocatingBoat(id) ||
                    !_knownVesselStates.TryGetValue(id, out var state) || state == null ||
                    !VesselRelocationRunner.CanSimulateBoatForRelocation(CoopBehaviour.Instance, id, state.Generation))
                    continue;
                if (!state.NeedsInitialDockMooring)
                {
                    _pendingRelocatedPierMoorings.Remove(id);
                    continue;
                }
                Transform boat = _boats != null ? _boats.GetBoatByIndex(id) : BoatLocator.FindByIndex(id);
                // Mooring contexts exist only for owned hulls. Avoid forcing a
                // complete fleet rescan each frame while registration catches up.
                if (boat != null && BoatLocator.FindBoats().Contains(boat) &&
                    MooringSync.Instance?.ApplyInitialStarterDockMooring(id, boat, state.RealPos) == true)
                    _pendingRelocatedPierMoorings.Remove(id);
            }
        }

        internal void ProcessPendingColdWakeups()
        {
            if (_pendingColdWakeupDeadlines.Count == 0 || !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready)
                return;

            float now = SafeUnscaledTime();
            List<ushort> resolved = null;
            List<ushort> deferred = null;
            foreach (var kv in _pendingColdWakeupDeadlines)
            {
                ushort boatIdx = kv.Key;
                if (ShipyardSync.Suspended(boatIdx) || _authority.IsScopedLeasePending(boatIdx) ||
                    VesselRelocationRunner.IsRelocatingBoat(boatIdx))
                {
                    (deferred ?? (deferred = new List<ushort>())).Add(boatIdx);
                    continue;
                }
                if (!_knownVesselStates.TryGetValue(boatIdx, out VesselManifestDto state) || state == null)
                    continue;
                if (IsStaleLiveManifest(state) || (ScopedAuthorityEnabled &&
                    (!_authority.TryGetActiveScopedLease(boatIdx, out var lease) ||
                     !VesselManifestOrder.ExactLease(state.VesselId, state.Generation, lease.Vessel, lease.Generation))))
                {
                    (deferred ?? (deferred = new List<ushort>())).Add(boatIdx);
                    continue;
                }

                if (state.IsDynamicClone)
                {
                    if (!DynamicBoatCloneManager.EnsureVesselFromManifest(state)) continue;
                }
                else if (BoatLocator.FindByIndex(boatIdx) == null ||
                         DynamicBoatCloneManager.IsHiddenStoredVanillaBoat(boatIdx))
                    DynamicBoatCloneManager.ApplyManifestToVanillaVesselIfLoaded(state);

                Transform boat = _boats != null ? _boats.GetBoatByIndex(boatIdx) : BoatLocator.FindByIndex(boatIdx);
                if (boat == null)
                    continue;

                // Keep the cargo wait bounded, but never clear the pending wake-up without
                // applying the authoritative vessel state once the boat is present. On a slow
                // cargo load PromoteToDynamicLeader accepts the server pose while BoatHorizon
                // still holds the body kinematic until BoatLocalItems unpacks.
                if (now + 1f < kv.Value && BoatSync.WaitingForCargo(boat)) continue;
                // Spawning absent manifest IDs is forbidden until the native save
                // baseline is indexed. A partial fitting graph also makes an
                // absent deck row ambiguous; retry against the latest manifest.
                var coopWakeup = Runtime.CoopBehaviour.Instance;
                if (state.DeckItems != null &&
                    (coopWakeup?.Dedicated?.CanReconcileNativeFixtureDeck == false ||
                     state.DeckItems.Length > 0 && coopWakeup?.Items?.BaselineReady != true)) continue;

                if (!DynamicBoatCloneManager.RigReadyForAuthority(state, boat, true)) continue;
                bool mooringAlreadyPending = MooringSync.Instance?.HasPendingInitialOrHandoverMooring(boatIdx) == true;
                bool mooringHandledByRelocation = ConsumeColdWakeupMooring(boatIdx, state, out bool preserveAnchor);
                if (_boats != null)
                    _boats.PromoteToDynamicLeader(boatIdx, state.RealPos, state.Rot, Vector3.zero, Vector3.zero,
                        holdKinematic: mooringAlreadyPending);
                // Cargo indexing may outlast the dock retry. The original manifest's
                // stowed anchor must not lift a fallback anchor that has since dropped.
                ApplyBoatSubsystems(boat, state.RopeLengths, state.RudderInput, state.WheelLocked, state.Anchor, state.Damage,
                    preserveAnchor: preserveAnchor);
                if (state.DeckItems != null)
                    coopWakeup?.Items?.ReconcileColdWakeupDeckItems(boatIdx, boat, state.DeckItems);

                if (state.Moorings != null && state.Moorings.Length > 0)
                {
                    _pendingRelocatedPierMoorings.Remove(boatIdx);
                    MooringSync.Instance?.ApplyHandoverMoorings(boatIdx, state.Moorings);
                }
                else if (!mooringHandledByRelocation && !mooringAlreadyPending)
                {
                    MooringSync.Instance?.UnmoorAll(boatIdx, boat);
                    if (state.NeedsInitialDockMooring)
                        RecordInitialDockAttempt(boatIdx,
                            MooringSync.Instance?.ApplyInitialStarterDockMooring(boatIdx, boat, state.RealPos) == true);
                }

                Plugin.Logger?.LogInfo("[Bubble] Cold wake-up applied boat=" + boatIdx +
                    " moorings=" + (state.Moorings != null ? state.Moorings.Length : 0) +
                    " needsStarterDock=" + state.NeedsInitialDockMooring +
                    " anchorSet=" + (state.Anchor != null && state.Anchor.Set));
                (resolved ?? (resolved = new List<ushort>())).Add(boatIdx);
            }
            if (resolved != null)
                for (int i = 0; i < resolved.Count; i++) _pendingColdWakeupDeadlines.Remove(resolved[i]);
            if (deferred != null)
                for (int i = 0; i < deferred.Count; i++)
                {
                    ushort id = deferred[i];
                    if (_pendingColdWakeupDeadlines.TryGetValue(id, out float dl))
                        _pendingColdWakeupDeadlines[id] = Math.Max(dl, now + 5f);
                }
        }

        private readonly Dictionary<ushort, float> _starterClaimCooldownUntil = new Dictionary<ushort, float>();

        internal bool MarkStarterSetGranted(ushort boatIndex, Guid vesselId)
        {
            // Scene indices can be reused. A late reply cannot consume the next
            // vessel's claim or spawn another legacy kit on its replacement.
            if (!_knownVesselStates.TryGetValue(boatIndex, out var manifest) || manifest == null ||
                vesselId == Guid.Empty || manifest.VesselId != vesselId ||
                (_grantedStarterVessels.TryGetValue(boatIndex, out var granted) && granted == vesselId))
                return false;
            _grantedStarterVessels[boatIndex] = vesselId;
            _starterClaimCooldownUntil.Remove(boatIndex);
            manifest.StarterSetPending = false;
            return true;
        }

        private void ProcessPendingStarterSets(Action<INetMessage, DeliveryMethod> sendReliable)
        {
            if (sendReliable == null || !GameState.playing || GameState.currentlyLoading ||
                GameState.loadingScenes > 0 || !CoordSpace.Ready)
                return;
            var coopItems = Runtime.CoopBehaviour.Instance;
            var items = coopItems != null ? coopItems.Items : null;
            if (items == null || !items.BaselineReady)
                return;
            float now = SafeUnscaledTime();

            for (int i = 0; i < _simulatedBoats.Count; i++)
            {
                ushort boatIdx = _simulatedBoats[i];
                if (_pendingColdWakeupDeadlines.ContainsKey(boatIdx) ||
                    _authority.IsScopedLeasePending(boatIdx) || BoatSync.IsHandoverAwaitingSnapshot(boatIdx))
                    continue;
                if (_starterClaimCooldownUntil.TryGetValue(boatIdx, out float retryAt) && now < retryAt)
                    continue;
                if (!_knownVesselStates.TryGetValue(boatIdx, out VesselManifestDto manifest) ||
                    manifest == null ||
                    !manifest.StarterSetPending ||
                    (_grantedStarterVessels.TryGetValue(boatIdx, out var granted) && granted == manifest.VesselId))
                    continue;
                int region = (manifest.PrefabIndex == 90 || manifest.PrefabIndex == 80) ? 1 : (manifest.PrefabIndex == 40 ? 2 : 0);
                if (!StarterSetCatalog.TryGetTemplates(region, out var templates))
                    continue;
                if (BoatLocator.FindByIndex(boatIdx) == null)
                    continue;

                _starterClaimCooldownUntil[boatIdx] = now + 5f;
                sendReliable(new CrewActionRequestMsg
                {
                    Action = CrewActionKind.ClaimStarterSet,
                    StarterItems = coopItems.Dedicated?.SupportsAtomicStarterSet == true ? templates : null,
                    TargetVesselId = manifest.VesselId,
                    TargetBoatIndex = boatIdx,
                }, DeliveryMethod.ReliableOrdered);
            }
        }

        internal bool HasPendingVesselHandover => _pendingHandoverReleaseAt.Count != 0;

        public bool IsHandoverAwaitingSnapshot(ushort boatIndex) => _pendingHandoverReleaseAt.ContainsKey(boatIndex);

        internal void SendNoticeToOtherMembers(GameplayNoticeKind kind, string detail)
        {
            var coopDed = Runtime.CoopBehaviour.Instance;
            var ded = coopDed != null ? coopDed.Dedicated : null;
            if (ded == null || !ded.IsConnected || !CoordSpace.Ready) return;
            uint localNetId = _authority.LocalNetId;
            foreach (uint memberId in _currentMembers)
            {
                if (memberId == 0u || memberId == localNetId) continue;
                ded.Send(new GameplayNoticeMsg
                {
                    Kind = kind,
                    ActorNetId = memberId,
                    Detail = detail ?? "",
                }, DeliveryMethod.ReliableOrdered);
            }
        }

        /// <summary>Broadcasts 2 Hz far-boat silhouette poses and compact sail lengths across bubbles.</summary>
        public void SendFarBoatStatesNow(long serverTick, Action<INetMessage, DeliveryMethod> send)
        {
            if (send == null || !_authority.HasBubbleAssignment || !_authority.IsBubbleLeader || !CoordSpace.Ready)
                return;

            for (int i = 0; i < _simulatedBoats.Count; i++)
            {
                ushort idx = _simulatedBoats[i];
                if (Runtime.CoopBehaviour.Instance?.Dedicated?.PlayerMoveHoldsBoat(idx)==true || _pendingColdWakeupDeadlines.ContainsKey(idx) || ShipyardSync.Suspended(idx) ||
                    _authority.IsScopedLeasePending(idx) || VesselRelocationRunner.IsRelocatingBoat(idx) ||
                    _pendingRelocatedPierMoorings.Contains(idx) || MooringSync.Instance?.BlocksVesselPublication(idx) == true) continue;
                Transform boat = _boats != null ? _boats.GetBoatByIndex(idx) : BoatLocator.FindByIndex(idx);
                if (boat == null) continue;

                FarBoatStateMsg msg = CaptureFarBoatState(idx, boat, _boats, serverTick);
                send(msg, DeliveryMethod.Unreliable);
                FarBoatsSent++;
            }
        }

        internal FarBoatStateMsg CaptureFarBoatState(ushort boatIndex, Transform boat, BoatSync boatSync, long serverTick)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            Vector3 realPos = CoordSpace.LocalToReal(body != null ? body.position : boat.position);
            Quaternion rot = body != null ? body.rotation : boat.rotation;
            Vector3 linVel = Vector3.zero;
            if (boatSync != null)
                boatSync.TryGetSimulatedBodyPose(boatIndex, out realPos, out rot, out linVel, out _);

            byte[] sailCompact = Array.Empty<byte>();
            try
            {
                boat.GetComponentsInChildren(true, _farRopes);
                for (int i = 0; i < _farRopes.Count && _farLengths.Count < FarBoatStateMsg.MaxSailBytes; i++)
                {
                    RopeController rc = _farRopes[i];
                    if (rc == null || rc is RopeControllerAnchor || rc is RopeControllerSteeringWheel) continue;
                    _farLengths.Add((byte)Mathf.RoundToInt(Mathf.Clamp01(rc.currentLength) * 255f));
                }
                // Messages can outlive this capture; give them their own compact bytes.
                if (_farLengths.Count > 0) sailCompact = _farLengths.ToArray();
            }
            finally
            {
                _farRopes.Clear();
                _farLengths.Clear();
            }

            return new FarBoatStateMsg
            {
                BoatIndex = boatIndex,
                Generation = BoatGenerationBook.Session.Get(boatIndex),
                Tick = serverTick,
                RealPos = realPos,
                Rot = rot,
                RealVel = linVel,
                MotionRate = BoatSync.CaptureMotionRate(),
                SailUnrollCompact = sailCompact,
                SimWaveYmm = BoatStateMsg.EncodeSimWaveY(OceanSurfaceEvaluator.GetLastSimWaveY(boatIndex)),
            };
        }

        private static float SafeUnscaledTime()
        {
            try { return Time.unscaledTime; }
            catch { return 0f; }
        }

        public void SendCheckpointNow(long serverTick, Action<INetMessage, DeliveryMethod> sendReliable)
            => SendCheckpointNow(serverTick, sendReliable, out _);

        public void SendCheckpointNow(long serverTick, Action<INetMessage, DeliveryMethod> sendReliable, out BubbleCheckpointMsg sentCheckpoint)
        {
            sentCheckpoint = sendReliable == null ? null : CaptureCurrentCheckpoint(serverTick);
            if (sentCheckpoint == null) return;
            sendReliable(sentCheckpoint, DeliveryMethod.ReliableOrdered);
            CheckpointsSent++;
        }

        internal BubbleCheckpointMsg CaptureCurrentCheckpoint(long serverTick)
            => CaptureCheckpoint(serverTick, null);

        internal BubbleCheckpointMsg CaptureEmbeddedOwnerCheckpoint(long serverTick, out EmbeddedWallDeckRetention[] retained)
        {
            var walls = new List<EmbeddedWallDeckRetention>();
            var sample = CaptureCheckpoint(serverTick, walls);
            retained = walls.Count == 0 ? null : walls.ToArray();
            return sample;
        }

        private BubbleCheckpointMsg CaptureCheckpoint(long serverTick, List<EmbeddedWallDeckRetention> retained)
        {
            if (!_authority.HasBubbleAssignment || !_authority.IsBubbleLeader || !CoordSpace.Ready) return null;

            var vessels = new List<VesselCheckpointDto>(_simulatedBoats.Count);
            var settledItems = new List<SettledItemPoseDto>();
            var dockLookup = new DockSpringLookup();

            for (int i = 0; i < _simulatedBoats.Count; i++)
            {
                ushort idx = _simulatedBoats[i];
                if (Runtime.CoopBehaviour.Instance?.Dedicated?.PlayerMoveHoldsBoat(idx)==true || _pendingColdWakeupDeadlines.ContainsKey(idx) || ShipyardSync.Suspended(idx) ||
                    _authority.IsScopedLeasePending(idx) || VesselRelocationRunner.IsRelocatingBoat(idx) ||
                    _pendingRelocatedPierMoorings.Contains(idx) || MooringSync.Instance?.BlocksVesselPublication(idx) == true) continue;
                Transform boat = _boats != null ? _boats.GetBoatByIndex(idx) : BoatLocator.FindByIndex(idx);
                if (boat == null) continue;

                _vesselIdsByBoat.TryGetValue(idx, out Guid vesselId);
                VesselCheckpointDto dto = CaptureVesselCheckpoint(idx, boat, _boats, vesselId, ref dockLookup);
                vessels.Add(dto);
                if (vesselId != Guid.Empty)
                    CaptureSettledItems(boat, vesselId, settledItems, retained, BoatLocator.SceneIndexOf(idx));
            }

            if (vessels.Count == 0 && settledItems.Count == 0) return null;

            return new BubbleCheckpointMsg
            {
                BubbleId = _authority.ActiveBubbleId,
                BubbleEpoch = _authority.ActiveBubbleEpoch,
                Tick = serverTick,
                Vessels = vessels.ToArray(),
                SettledItems = settledItems.Count > 0 ? settledItems.ToArray() : Array.Empty<SettledItemPoseDto>(),
            };
        }

        internal bool HasCompleteOwnerCheckpoint(BubbleCheckpointMsg checkpoint) =>
            !_authority.IsBubbleLeader || (_simulatedBoats.Count == 0
                ? checkpoint == null
                : checkpoint?.Vessels.Length == _simulatedBoats.Count);

        internal static VesselCheckpointDto CaptureVesselCheckpoint(ushort boatIndex, Transform boat, BoatSync boatSync, Guid vesselId,
                                                                    ref DockSpringLookup dockLookup)
        {
            Transform body = BoatSync.ResolveSaveableBody(boat);
            Vector3 realPos = CoordSpace.LocalToReal(body != null ? body.position : boat.position);
            Quaternion rot = body != null ? body.rotation : boat.rotation;
            Vector3 linVel = Vector3.zero;
            Vector3 angVel = Vector3.zero;
            if (boatSync != null)
                boatSync.TryGetSimulatedBodyPose(boatIndex, out realPos, out rot, out linVel, out angVel);

            CaptureBoatSubsystems(
                boat,
                out float[] ropes,
                out float rudderInput,
                out bool wheelLocked,
                out AnchorSnapshotDto anchor,
                out BoatDamageDto damage);

            return new VesselCheckpointDto
            {
                VesselId = vesselId,
                BoatIndex = boatIndex,
                Generation = BoatGenerationBook.Session.Get(boatIndex),
                RealPos = realPos,
                Rot = rot,
                LinearVel = linVel,
                AngularVel = angVel,
                RopeLengths = ropes,
                RudderInput = rudderInput,
                WheelLocked = wheelLocked,
                Anchor = anchor,
                Moorings = CaptureBoatMoorings(boatIndex, boat, ref dockLookup),
                Damage = damage,
            };
        }

        internal static void CaptureBoatSubsystems(
            Transform boat,
            out float[] ropeLengths,
            out float rudderInput,
            out bool wheelLocked,
            out AnchorSnapshotDto anchor,
            out BoatDamageDto damage,
            bool includeAnchorPose = false)
        {
            RopeController[] ropes = BoatLocator.RigComponents<RopeController>(boat);
            ropeLengths = ropes != null && ropes.Length > 0 ? new float[ropes.Length] : Array.Empty<float>();
            if (ropes != null)
            {
                for (int i = 0; i < ropes.Length; i++)
                    ropeLengths[i] = ropes[i] != null ? ropes[i].currentLength : 0f;
            }

            GPButtonSteeringWheel[] wheels = BoatLocator.RigComponents<GPButtonSteeringWheel>(boat);
            rudderInput = 0f;
            wheelLocked = false;
            if (wheels != null)
            {
                for (int i = 0; i < wheels.Length; i++)
                {
                    GPButtonSteeringWheel w = wheels[i];
                    if (w == null) continue;
                    if (Mathf.Abs(w.currentInput) > Mathf.Abs(rudderInput))
                        rudderInput = w.currentInput;
                    if (ControlsSync.Locked(w))
                        wheelLocked = true;
                }
            }

            RopeControllerAnchor anchorRope = boat.GetComponentInChildren<RopeControllerAnchor>(true);
            Anchor anc = anchorRope != null && anchorRope.joint != null
                ? anchorRope.joint.GetComponent<Anchor>()
                : boat.GetComponentInChildren<Anchor>(true);
            bool anchorSet = anc != null && anc.IsSet();
            float anchorLen = anchorRope != null ? anchorRope.currentLength : 0f;
            anchor = new AnchorSnapshotDto
            {
                Set = anchorSet,
                Held = includeAnchorPose && anc != null && anc.held != null,
                CurrentLength = anchorLen,
            };
            if (includeAnchorPose && anc != null && CoordSpace.Ready)
            {
                float maxLen = anchorRope != null && anchorRope.maxLength > 0.1f ? anchorRope.maxLength : 50f;
                bool world = anchorSet || anchorLen * maxLen > 0.5f;
                anchor.HasPose = true;
                anchor.Frame = world ? CoordFrame.World : CoordFrame.Boat;
                anchor.Pos = world ? CoordSpace.LocalToReal(anc.transform.position) : boat.InverseTransformPoint(anc.transform.position);
                anchor.Rot = world ? anc.transform.rotation : Quaternion.Inverse(boat.rotation) * anc.transform.rotation;
            }

            BoatDamage dmg = BoatDamageSync.FindDamage(boat);
            damage = new BoatDamageDto
            {
                HullDamage = dmg != null ? dmg.hullDamage : 0f,
                WaterLevel = dmg != null ? dmg.waterLevel : 0f,
                Oakum = dmg != null ? dmg.oakum : 1f,
            };
        }

        internal static MooringLinkDto[] CaptureBoatMoorings(ushort boatIndex, Transform boat)
        {
            var dockLookup = new DockSpringLookup();
            return CaptureBoatMoorings(boatIndex, boat, ref dockLookup);
        }

        private static MooringLinkDto[] CaptureBoatMoorings(ushort boatIndex, Transform boat, ref DockSpringLookup dockLookup)
        {
            if (boat == null) return Array.Empty<MooringLinkDto>();
            BoatMooringRopes mooring = boat.GetComponentInChildren<BoatMooringRopes>(true);
            if (mooring == null) mooring = boat.GetComponentInParent<BoatMooringRopes>();
            PickupableBoatMooringRope[] ropes = mooring != null ? mooring.ropes : null;
            List<MooringLinkDto> result = null;
            int count = ropes == null ? 0 : Math.Min(ropes.Length, byte.MaxValue);
            for (int i = 0; i < count; i++)
            {
                PickupableBoatMooringRope rope = ropes[i];
                if (rope == null || !rope.IsMoored()) continue;

                SpringJoint spring = MooringSync.GetMooredSpring(rope);
                GPButtonDockMooring dock = spring != null ? spring.GetComponent<GPButtonDockMooring>() : null;
                if (dock == null)
                    dock = rope.GetComponentInParent<GPButtonDockMooring>();
                if (dock == null && spring != null)
                    dock = dockLookup.Find(spring);
                if (dock == null && spring == null) continue;

                Transform targetTr = dock != null ? dock.transform : spring.transform;

                ushort targetBoatIdx = ResolveTargetBoatIndex(targetTr, boatIndex);
                if (targetBoatIdx == BoatLocator.NoBoat && dock == null && spring != null && spring.connectedBody != null)
                    targetBoatIdx = ResolveTargetBoatIndex(spring.connectedBody.transform, boatIndex);

                bool isVesselTarget = targetBoatIdx != BoatLocator.NoBoat && targetBoatIdx != boatIndex;
                int targetCleatIndex = targetTr != null ? targetTr.GetSiblingIndex() : 0;
                int targetDockId = 0;
                ushort wireTargetBoatIndex = isVesselTarget ? targetBoatIdx : (ushort)0;
                if (isVesselTarget && targetTr != null)
                {
                    Transform targetBoat = BoatLocator.FindByIndex(targetBoatIdx);
                    Transform cleatRoot = targetBoat != null && (targetTr == targetBoat || targetTr.IsChildOf(targetBoat))
                        ? targetBoat
                        : BoatSync.ResolveSaveableBody(targetBoat);
                    targetDockId = ComputeRelativeCleatPathHash(cleatRoot, targetTr, dock);
                }
                else if (!isVesselTarget && targetTr != null)
                {
                    Vector3 dockReal = CoordSpace.Ready ? CoordSpace.LocalToReal(targetTr.position) : targetTr.position;
                    string dockName = dock != null ? dock.name : targetTr.name;
                    targetDockId = ComputeStableDockHash(dockName, dockReal);
                    wireTargetBoatIndex = ComputeNameHash16(dockName);
                }

                float springLen = rope.currentRopeLengthSquared >= 0f
                    ? Mathf.Sqrt(rope.currentRopeLengthSquared)
                    : (spring != null ? spring.maxDistance : 0f);
                if (float.IsNaN(springLen) || float.IsInfinity(springLen) || springLen < 0f)
                    springLen = 0f;

                Vector3 targetReal = CoordSpace.Ready ? CoordSpace.LocalToReal(targetTr.position) : targetTr.position;
                (result ?? (result = new List<MooringLinkDto>())).Add(new MooringLinkDto
                {
                    MooringIndex = (byte)i,
                    IsVesselTarget = isVesselTarget,
                    TargetDockId = targetDockId,
                    TargetBoatIndex = wireTargetBoatIndex,
                    TargetCleatIndex = targetCleatIndex,
                    SpringLength = springLen,
                    IsActive = true,
                    TargetRealPos = targetReal,
                });
            }

            if (MooringSync.Instance != null)
            {
                if (result == null) result = new List<MooringLinkDto>();
                MooringSync.Instance.CollectPendingHandoverMoorings(boatIndex, result);
            }

            return result != null && result.Count > 0 ? result.ToArray() : Array.Empty<MooringLinkDto>();
        }

        private static ushort ResolveTargetBoatIndex(Transform target, ushort selfBoatIndex)
        {
            if (target == null) return BoatLocator.NoBoat;
            List<Transform> boats = BoatLocator.FindAllBoats();
            for (int i = 0; i < boats.Count; i++)
            {
                Transform b = boats[i];
                if (b == null) continue;
                ushort idx = BoatLocator.IndexOf(b);
                if (idx == BoatLocator.NoBoat || idx == selfBoatIndex) continue;
                if (target.IsChildOf(b)) return idx;
                Transform body = BoatSync.ResolveSaveableBody(b);
                if (body != null && target.IsChildOf(body)) return idx;
            }
            return BoatLocator.NoBoat;
        }

        internal static int ComputeStableDockHash(string name, Vector3 realPos)
            => ComputeStableDockHashQuantized(
                name,
                Mathf.RoundToInt(realPos.x * 10f),
                Mathf.RoundToInt(realPos.y * 10f),
                Mathf.RoundToInt(realPos.z * 10f));

        internal static int ComputeStableDockHashQuantized(string name, int qx, int qy, int qz)
        {
            unchecked
            {
                uint hash = 2166136261u;
                if (!string.IsNullOrEmpty(name))
                {
                    for (int i = 0; i < name.Length; i++)
                    {
                        hash ^= name[i];
                        hash *= 16777619u;
                    }
                }
                hash ^= (uint)qx; hash *= 16777619u;
                hash ^= (uint)qy; hash *= 16777619u;
                hash ^= (uint)qz; hash *= 16777619u;
                int signed = (int)hash;
                return signed == 0 ? 1 : signed;
            }
        }

        internal static ushort ComputeNameHash16(string name)
        {
            if (string.IsNullOrEmpty(name)) return 0;
            unchecked
            {
                uint hash = 2166136261u;
                for (int i = 0; i < name.Length; i++)
                {
                    hash ^= name[i];
                    hash *= 16777619u;
                }
                ushort folded = (ushort)((hash >> 16) ^ (hash & 0xFFFFu));
                return folded == 0 ? (ushort)1 : folded;
            }
        }

        internal static int ComputeRelativeCleatPathHash(Transform root, Transform target, GPButtonDockMooring dock)
        {
            if (root == null || target == null) return 0;
            unchecked
            {
                uint hash = 2166136261u;
                bool reachedRoot = false;
                for (Transform t = target; t != null; t = t.parent)
                {
                    if (t == root) { reachedRoot = true; break; }
                    int ordinal = 0;
                    if (t.parent != null)
                    {
                        int sib = t.GetSiblingIndex();
                        for (int i = 0; i < sib; i++)
                            if (t.parent.GetChild(i).name == t.name) ordinal++;
                    }
                    string name = t.name ?? "";
                    for (int i = 0; i < name.Length; i++)
                    {
                        hash ^= name[i];
                        hash *= 16777619u;
                    }
                    hash ^= (uint)ordinal; hash *= 16777619u;
                    hash ^= (uint)'/'; hash *= 16777619u;
                }
                if (!reachedRoot && target != root) return 0;
                int compOrd = 0;
                if (dock != null)
                {
                    var sameObj = target.GetComponents<GPButtonDockMooring>();
                    for (int i = 0; i < sameObj.Length; i++)
                    {
                        if (sameObj[i] == dock) { compOrd = i; break; }
                    }
                }
                hash ^= (uint)compOrd; hash *= 16777619u;
                int signed = (int)hash;
                return signed == 0 ? 1 : signed;
            }
        }

        internal static void ApplyBoatSubsystems(
            Transform boat,
            float[] ropeLengths,
            float rudderInput,
            bool wheelLocked,
            AnchorSnapshotDto anchor,
            BoatDamageDto damage,
            bool staged = false, VesselHandoverSnapshotMsg live = null, bool preserveAnchor = false)
        {
            if (boat == null) return;
            if (ropeLengths != null && ropeLengths.Length > 0)
            {
                RopeController[] ropes = BoatLocator.RigComponents<RopeController>(boat);
                int count = ropes != null && ropes.Length == ropeLengths.Length ? ropes.Length : 0;
                for (int i = 0; i < count; i++)
                {
                    if (ropes[i] != null && !(preserveAnchor && ropes[i] is RopeControllerAnchor))
                    {
                        ControlsSync.ApplyReplicatedRopeLength(ropes[i], ropeLengths[i]);
                    }
                }
            }

            GPButtonSteeringWheel[] wheels = BoatLocator.RigComponents<GPButtonSteeringWheel>(boat);
            if (wheels != null)
            {
                for (int i = 0; i < wheels.Length; i++)
                {
                    if (wheels[i] != null)
                        ControlsSync.ApplyWheelDirect(wheels[i], rudderInput, wheelLocked);
                }
            }

            if (anchor != null && !preserveAnchor)
            {
                RopeControllerAnchor anchorRope = boat.GetComponentInChildren<RopeControllerAnchor>(true);
                Anchor anc = anchorRope != null && anchorRope.joint != null
                    ? anchorRope.joint.GetComponent<Anchor>()
                    : boat.GetComponentInChildren<Anchor>(true);
                AnchorSync.ApplyAuthoritativeAnchorState(
                    boat, anc, anchorRope, anchor.Set, anchor.CurrentLength,
                    seatIfStowed: true, snapshot: anchor, staged: staged);
            }

            BoatDamage dmg = BoatDamageSync.FindDamage(boat);
            if (dmg != null && damage != null)
            {
                dmg.hullDamage = damage.HullDamage;
                dmg.waterLevel = damage.WaterLevel;
                dmg.oakum = damage.Oakum;
                BoatDamageSync.RestoreFlooding(boat, dmg, live);
            }
        }

        private static void CaptureSettledItems(Transform boat, Guid vesselId, List<SettledItemPoseDto> dest,
            List<EmbeddedWallDeckRetention> retained, int nativeBoatParent)
        {
            if (boat == null || vesselId == Guid.Empty) return;
            Transform body = BoatSync.ResolveSaveableBody(boat);
            SaveablePrefab[] prefabs = boat.GetComponentsInChildren<SaveablePrefab>(true);
            if (prefabs == null) return;
            for (int i = 0; i < prefabs.Length; i++)
            {
                SaveablePrefab sp = prefabs[i];
                if (sp == null || !sp.gameObject.activeInHierarchy) continue;
                ShipItem item = sp.GetComponent<ShipItem>();
                if (item != null && item.held != null) continue;
                bool publish = ItemSync.IsSharedSaveableItem(item, sp, boat);
                uint retainedRevision = 0;
                if (!publish && (retained == null || body == null ||
                    !ItemSync.TryObserveRetainedEmbeddedWall(item, sp, boat, out retainedRevision))) continue;
                SavePrefabData data = sp.PrepareSaveData();
                if (data == null || data.instanceId <= 0 || data.inventorySlot >= 0 || data.crateId > 0 || data.itemParentObject <= 0)
                    continue;

                if (!publish)
                {
                    if (data.instanceId == sp.instanceId && data.prefabIndex == sp.prefabIndex &&
                        data.itemParentObject == nativeBoatParent && data.crateId == 0 && !data.isNailed)
                        retained.Add(new EmbeddedWallDeckRetention((uint)data.instanceId, data.prefabIndex, vesselId,
                            retainedRevision, body.InverseTransformPoint(sp.transform.position),
                            Quaternion.Inverse(body.rotation) * sp.transform.rotation, data.itemHealth, data.itemAmount));
                    continue;
                }

                // Canonical ItemRecord deck pose is SaveableObject body-local (both pos and rot).
                // SaveablePrefab.PrepareSaveData() returns body-local pos but world-space rotation.
                Vector3 bodyLocalPos = body != null
                    ? body.InverseTransformPoint(sp.transform.position)
                    : data.position;
                Quaternion bodyLocalRot = body != null
                    ? WorldPortCatalog.NormalizeOrIdentity(Quaternion.Inverse(body.rotation) * sp.transform.rotation)
                    : WorldPortCatalog.NormalizeOrIdentity(data.rotation);

                dest.Add(new SettledItemPoseDto
                {
                    ItemId = (uint)data.instanceId,
                    VesselId = vesselId,
                    LocalPos = bodyLocalPos,
                    LocalRot = bodyLocalRot,
                    Nailed = data.isNailed,
                    ItemRevision = ItemSync.Instance != null ? ItemSync.Instance.GetTrackedRevision(data.instanceId) : 1u,
                    Health = data.itemHealth,
                    Amount = data.itemAmount,
                });
            }
        }

        public void Clear()
        {
            _worldVesselSlots.SetAll(false);
            _simulatedBoats.Clear();
            _slavedBoats.Clear();
            _pendingHandoverReleaseAt.Clear();
            _handoverHoldStartedAt.Clear();
            _pendingColdWakeupDeadlines.Clear();
            _pendingRelocatedPierMoorings.Clear();
            _coldWakeupMooringsHandled.Clear();
            _freshColdWakeupBoats.Clear();
            _grantedStarterVessels.Clear();
            _starterClaimCooldownUntil.Clear();
            _vesselIdsByBoat.Clear();
            _knownVesselStates.Clear();
            _currentMembers.Clear();
            _checkpointTimer = 0f;
            _farBoatTimer = 0f;
            _lastSentShipyardPreviewBoat = 0;
            _lastSentShipyardPreviewBubble = 0u;
            _lastSentShipyardPreviewEpoch = 0u;
            _shipyardPreviewTimer = 0f;
            ProducerFeatures = null;
            _hadLeaderState = false;
            _lastIsLeader = false;
            _lastLeaderNetId = 0u;
            _lastBubbleId = 0u;
            CurrentEnvelopeSenderNetId = 0u;
            Lifecycle.Clear();
        }
    }
}
