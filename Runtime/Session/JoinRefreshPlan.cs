using System;
using System.Collections.Generic;

namespace SailwindCoop.Runtime
{
    internal readonly struct JoinRefreshSailState : IEquatable<JoinRefreshSailState>
    {
        internal readonly int Prefab, Mast, Color;
        internal readonly float Height, MinAngle, MaxAngle, Health, ScaleY, ScaleZ;

        internal JoinRefreshSailState(int prefab, int mast, float height, float minAngle, float maxAngle,
            float health, int color, float scaleY, float scaleZ)
        {
            Prefab = prefab;
            Mast = mast;
            Height = height;
            MinAngle = minAngle;
            MaxAngle = maxAngle;
            Health = health;
            Color = color;
            ScaleY = scaleY;
            ScaleZ = scaleZ;
        }

        public bool Equals(JoinRefreshSailState other) =>
            Prefab == other.Prefab &&
            Mast == other.Mast &&
            Color == other.Color &&
            BitEquals(Height, other.Height) &&
            BitEquals(MinAngle, other.MinAngle) &&
            BitEquals(MaxAngle, other.MaxAngle) &&
            BitEquals(Health, other.Health) &&
            BitEquals(ScaleY, other.ScaleY) &&
            BitEquals(ScaleZ, other.ScaleZ);

        public override bool Equals(object obj) => obj is JoinRefreshSailState s && Equals(s);
        public override int GetHashCode() => Prefab ^ (Mast * 397) ^ Color;

        internal static bool BitEquals(float a, float b) =>
            (float.IsNaN(a) && float.IsNaN(b)) || a == b;
    }

    internal readonly struct JoinRefreshMooringState : IEquatable<JoinRefreshMooringState>
    {
        internal readonly byte MooringIndex;
        internal readonly bool IsVesselTarget, IsActive;
        internal readonly int TargetDockId, TargetCleatIndex;
        internal readonly ushort TargetBoatIndex;
        internal readonly float SpringLength, TargetX, TargetY, TargetZ;

        internal JoinRefreshMooringState(byte mooringIndex, bool isVesselTarget, int targetDockId,
            ushort targetBoatIndex, int targetCleatIndex, float springLength, bool isActive,
            float targetX, float targetY, float targetZ)
        {
            MooringIndex = mooringIndex;
            IsVesselTarget = isVesselTarget;
            TargetDockId = targetDockId;
            TargetBoatIndex = targetBoatIndex;
            TargetCleatIndex = targetCleatIndex;
            SpringLength = springLength;
            IsActive = isActive;
            TargetX = targetX;
            TargetY = targetY;
            TargetZ = targetZ;
        }

        public bool Equals(JoinRefreshMooringState other) =>
            MooringIndex == other.MooringIndex &&
            IsVesselTarget == other.IsVesselTarget &&
            TargetDockId == other.TargetDockId &&
            TargetBoatIndex == other.TargetBoatIndex &&
            TargetCleatIndex == other.TargetCleatIndex &&
            IsActive == other.IsActive &&
            JoinRefreshSailState.BitEquals(SpringLength, other.SpringLength) &&
            JoinRefreshSailState.BitEquals(TargetX, other.TargetX) &&
            JoinRefreshSailState.BitEquals(TargetY, other.TargetY) &&
            JoinRefreshSailState.BitEquals(TargetZ, other.TargetZ);

        public override bool Equals(object obj) => obj is JoinRefreshMooringState m && Equals(m);
        public override int GetHashCode() => MooringIndex ^ (TargetDockId * 397) ^ TargetBoatIndex;
    }

    internal sealed class JoinRefreshBoatState
    {
        internal ushort BoatIndex;
        internal Guid VesselId;
        internal int PrefabIndex;
        internal uint Generation = 1;
        internal Guid OwnerCrewId;
        internal bool HasCustomRig;
        internal int[] PartLayout = Array.Empty<int>();
        internal int[] HullColors = Array.Empty<int>();
        internal JoinRefreshSailState[] Sails = Array.Empty<JoinRefreshSailState>();
        internal string ModRig = "";
        internal float HullDamage;
        internal float WaterLevel;
        internal float Oakum = 1f;
        internal bool AnchorSet;
        internal bool AnchorHeld;
        internal float AnchorLength;
        internal float[] RopeLengths = Array.Empty<float>();
        internal float RudderInput;
        internal bool WheelLocked;
        internal JoinRefreshMooringState[] Moorings = Array.Empty<JoinRefreshMooringState>();
        internal bool NeedsInitialDockMooring;
        internal string CustomName = "";
        internal int PurchasePriceGold;
        internal bool StarterSetPending;
        internal float PosX, PosY, PosZ;
        internal float RotX, RotY, RotZ, RotW = 1f;

        internal bool SameNonPose(JoinRefreshBoatState other)
        {
            if (other == null) return false;
            return BoatIndex == other.BoatIndex &&
                VesselId == other.VesselId &&
                PrefabIndex == other.PrefabIndex &&
                Generation == other.Generation &&
                OwnerCrewId == other.OwnerCrewId &&
                HasCustomRig == other.HasCustomRig &&
                string.Equals(ModRig ?? "", other.ModRig ?? "", StringComparison.Ordinal) &&
                JoinRefreshSailState.BitEquals(HullDamage, other.HullDamage) &&
                JoinRefreshSailState.BitEquals(WaterLevel, other.WaterLevel) &&
                JoinRefreshSailState.BitEquals(Oakum, other.Oakum) &&
                AnchorSet == other.AnchorSet &&
                AnchorHeld == other.AnchorHeld &&
                JoinRefreshSailState.BitEquals(AnchorLength, other.AnchorLength) &&
                JoinRefreshSailState.BitEquals(RudderInput, other.RudderInput) &&
                WheelLocked == other.WheelLocked &&
                NeedsInitialDockMooring == other.NeedsInitialDockMooring &&
                string.Equals(CustomName ?? "", other.CustomName ?? "", StringComparison.Ordinal) &&
                PurchasePriceGold == other.PurchasePriceGold &&
                StarterSetPending == other.StarterSetPending &&
                IntsEqual(PartLayout, other.PartLayout) &&
                IntsEqual(HullColors, other.HullColors) &&
                FloatsEqual(RopeLengths, other.RopeLengths) &&
                ArrayEqual(Sails, other.Sails) &&
                ArrayEqual(Moorings, other.Moorings);
        }

        internal bool SamePose(JoinRefreshBoatState other) =>
            other != null &&
            JoinRefreshSailState.BitEquals(PosX, other.PosX) &&
            JoinRefreshSailState.BitEquals(PosY, other.PosY) &&
            JoinRefreshSailState.BitEquals(PosZ, other.PosZ) &&
            JoinRefreshSailState.BitEquals(RotX, other.RotX) &&
            JoinRefreshSailState.BitEquals(RotY, other.RotY) &&
            JoinRefreshSailState.BitEquals(RotZ, other.RotZ) &&
            JoinRefreshSailState.BitEquals(RotW, other.RotW);

        private static bool IntsEqual(int[] a, int[] b)
        {
            int la = a?.Length ?? 0, lb = b?.Length ?? 0;
            if (la != lb) return false;
            for (int i = 0; i < la; i++) if (a[i] != b[i]) return false;
            return true;
        }

        private static bool FloatsEqual(float[] a, float[] b)
        {
            int la = a?.Length ?? 0, lb = b?.Length ?? 0;
            if (la != lb) return false;
            for (int i = 0; i < la; i++) if (!JoinRefreshSailState.BitEquals(a[i], b[i])) return false;
            return true;
        }

        private static bool ArrayEqual<T>(T[] a, T[] b) where T : struct, IEquatable<T>
        {
            int la = a?.Length ?? 0, lb = b?.Length ?? 0;
            if (la != lb) return false;
            for (int i = 0; i < la; i++) if (!a[i].Equals(b[i])) return false;
            return true;
        }
    }

    internal sealed class JoinRefreshPlan
    {
        private readonly HashSet<ushort> _addedSet;
        private readonly HashSet<ushort> _changedSet;
        private readonly HashSet<ushort> _movedSet;
        private readonly HashSet<ushort> _removedSet;

        internal IReadOnlyList<ushort> Added { get; }
        internal IReadOnlyList<ushort> Changed { get; }
        internal IReadOnlyList<ushort> Moved { get; }
        internal IReadOnlyList<ushort> Removed { get; }
        internal IReadOnlyList<ushort> Equal { get; }

        internal bool HasAnyBoatChange =>
            Added.Count > 0 || Changed.Count > 0 || Moved.Count > 0 || Removed.Count > 0;

        internal bool NeedsRebuild(ushort boatIndex) =>
            _addedSet.Contains(boatIndex) || _changedSet.Contains(boatIndex);

        internal bool IsMovedOnly(ushort boatIndex) => _movedSet.Contains(boatIndex);
        internal bool IsRemoved(ushort boatIndex) => _removedSet.Contains(boatIndex);

        private JoinRefreshPlan(List<ushort> added, List<ushort> changed, List<ushort> moved,
            List<ushort> removed, List<ushort> equal)
        {
            added.Sort();
            changed.Sort();
            moved.Sort();
            removed.Sort();
            equal.Sort();
            Added = added.ToArray();
            Changed = changed.ToArray();
            Moved = moved.ToArray();
            Removed = removed.ToArray();
            Equal = equal.ToArray();
            _addedSet = new HashSet<ushort>(added);
            _changedSet = new HashSet<ushort>(changed);
            _movedSet = new HashSet<ushort>(moved);
            _removedSet = new HashSet<ushort>(removed);
        }

        internal static JoinRefreshPlan Build(IReadOnlyList<JoinRefreshBoatState> before,
            IReadOnlyList<JoinRefreshBoatState> after)
        {
            var prevByIndex = new Dictionary<ushort, JoinRefreshBoatState>();
            if (before != null)
            {
                for (int i = 0; i < before.Count; i++)
                {
                    var b = before[i];
                    if (b != null && b.BoatIndex != 0)
                        prevByIndex[b.BoatIndex] = b;
                }
            }

            var nextByIndex = new Dictionary<ushort, JoinRefreshBoatState>();
            if (after != null)
            {
                for (int i = 0; i < after.Count; i++)
                {
                    var a = after[i];
                    if (a != null && a.BoatIndex != 0)
                        nextByIndex[a.BoatIndex] = a;
                }
            }

            var added = new List<ushort>();
            var changed = new List<ushort>();
            var moved = new List<ushort>();
            var removed = new List<ushort>();
            var equal = new List<ushort>();

            foreach (var kv in prevByIndex)
            {
                if (!nextByIndex.ContainsKey(kv.Key))
                    removed.Add(kv.Key);
            }

            foreach (var kv in nextByIndex)
            {
                if (!prevByIndex.TryGetValue(kv.Key, out var prev))
                {
                    added.Add(kv.Key);
                }
                else if (!prev.SameNonPose(kv.Value))
                {
                    changed.Add(kv.Key);
                }
                else if (!prev.SamePose(kv.Value))
                {
                    moved.Add(kv.Key);
                }
                else
                {
                    equal.Add(kv.Key);
                }
            }

            return new JoinRefreshPlan(added, changed, moved, removed, equal);
        }
    }

    internal sealed class ScopedJoinRefreshGate<TMessage>
    {
        private uint _initialSub;
        private readonly uint[] _initialSeq = new uint[3];
        private readonly uint[] _refreshSeq = new uint[3];
        private readonly uint[] _seenRefresh = new uint[3];
        private bool _armed;

        internal bool HasRefreshFence { get; private set; }
        internal bool SnapshotStarted { get; private set; }
        internal bool SnapshotComplete { get; private set; }
        internal bool RefreshGrantReceived { get; private set; }
        internal bool Failed { get; private set; }
        internal string FailureReason { get; private set; } = "";
        internal List<TMessage> BeforeBarriers { get; } = new List<TMessage>();
        internal List<TMessage> AfterBarriers { get; } = new List<TMessage>();

        internal bool AfterBarrier(byte channel) => _armed && channel < 3 && _seenRefresh[channel] != 0u;

        private bool HasAnyRefreshBarrier =>
            _seenRefresh[0] != 0u || _seenRefresh[1] != 0u || _seenRefresh[2] != 0u;

        internal bool IsReadyToApplyRefresh =>
            _armed && !Failed && HasRefreshFence && SnapshotComplete && RefreshGrantReceived &&
            _seenRefresh[0] == _refreshSeq[0] &&
            _seenRefresh[1] == _refreshSeq[1] &&
            _seenRefresh[2] == _refreshSeq[2];

        internal void Reset()
        {
            _armed = false;
            _initialSub = 0u;
            Array.Clear(_initialSeq, 0, _initialSeq.Length);
            Array.Clear(_refreshSeq, 0, _refreshSeq.Length);
            Array.Clear(_seenRefresh, 0, _seenRefresh.Length);
            HasRefreshFence = false;
            SnapshotStarted = false;
            SnapshotComplete = false;
            RefreshGrantReceived = false;
            Failed = false;
            FailureReason = "";
            BeforeBarriers.Clear();
            AfterBarriers.Clear();
        }

        internal void ArmInitial(uint subscription, uint interactive, uint market, uint bulk,
            IEnumerable<TMessage> preExisting)
        {
            Reset();
            _armed = true;
            _initialSub = subscription;
            _initialSeq[0] = interactive;
            _initialSeq[1] = market;
            _initialSeq[2] = bulk;
            if (preExisting != null)
                BeforeBarriers.AddRange(preExisting);
        }

        internal bool OnRefreshFence(uint subscription, uint interactive, uint market, uint bulk,
            Func<bool> renewWaitOnce, out string error)
        {
            error = "";
            if (!_armed || Failed)
            {
                error = Failed ? FailureReason : "Refresh arrived outside WaitingLiveGrant.";
                return false;
            }
            if (subscription != _initialSub ||
                interactive == 0u || market == 0u || bulk == 0u ||
                interactive == market || interactive == bulk || market == bulk ||
                interactive == _initialSeq[0] || market == _initialSeq[1] || bulk == _initialSeq[2])
            {
                return Fail("Invalid world refresh fence.", out error);
            }
            if (HasRefreshFence)
            {
                if (_refreshSeq[0] == interactive && _refreshSeq[1] == market && _refreshSeq[2] == bulk)
                    return true; // Duplicate of the same fence: never renew wait twice.
                return Fail("Server sent a second conflicting world refresh.", out error);
            }

            _refreshSeq[0] = interactive;
            _refreshSeq[1] = market;
            _refreshSeq[2] = bulk;
            HasRefreshFence = true;

            for (int c = 0; c < 3; c++)
            {
                if (_seenRefresh[c] != 0u && _seenRefresh[c] != _refreshSeq[c])
                    return Fail("World refresh barrier did not match its fence.", out error);
            }

            if (renewWaitOnce != null && !renewWaitOnce())
                return Fail("Could not renew live grant wait for world refresh.", out error);
            return true;
        }

        internal bool OnSnapshotBegin(out string error)
        {
            error = "";
            if (!_armed || Failed || SnapshotStarted || SnapshotComplete)
                return Fail("Invalid world bootstrap header.", out error);
            SnapshotStarted = true;
            return true;
        }

        internal bool OnSnapshotComplete(out string error)
        {
            error = "";
            if (!_armed || Failed || !SnapshotStarted || SnapshotComplete)
                return Fail("Invalid world bootstrap end.", out error);
            SnapshotComplete = true;
            return true;
        }

        internal void OnSnapshotFailed(string error)
        {
            Failed = true;
            FailureReason = string.IsNullOrEmpty(error) ? "Failed to initialize dedicated world bootstrap." : error;
        }

        internal bool OnBarrier(byte channel, uint subscription, byte reportedChannel, uint seq, out string error)
        {
            error = "";
            if (!_armed || Failed)
            {
                error = Failed ? FailureReason : "Barrier arrived outside WaitingLiveGrant.";
                return false;
            }
            if (channel >= 3 || reportedChannel != channel || subscription != _initialSub || seq == 0u)
                return Fail("Invalid world refresh barrier.", out error);
            if (seq == _initialSeq[channel])
                return true; // Duplicate of the initial fence barrier on this lane.
            if (_seenRefresh[channel] != 0u)
            {
                if (_seenRefresh[channel] == seq) return true;
                return Fail("Conflicting world refresh barrier.", out error);
            }
            if (HasRefreshFence && seq != _refreshSeq[channel])
                return Fail("World refresh barrier did not match its fence.", out error);
            if (channel == 2 && !SnapshotComplete)
                return Fail("Refresh barrier arrived without a complete snapshot.", out error);

            _seenRefresh[channel] = seq;
            return true;
        }

        internal bool OnLiveGrant(uint subscription, uint interactive, uint market, uint bulk,
            out bool applyNormal, out bool applyRefresh, out string error)
        {
            applyNormal = false;
            applyRefresh = false;
            error = "";
            if (!_armed || Failed)
            {
                error = Failed ? FailureReason : "Live grant arrived outside WaitingLiveGrant.";
                return false;
            }
            if (subscription != _initialSub)
                return Fail("Live grant subscription did not match the active join.", out error);

            if (!HasRefreshFence)
            {
                if (interactive == _initialSeq[0] && market == _initialSeq[1] && bulk == _initialSeq[2])
                {
                    if (SnapshotStarted || SnapshotComplete || HasAnyRefreshBarrier)
                        return Fail("Live grant conflicted with an in-progress world refresh.", out error);
                    applyNormal = true;
                    return true;
                }
                return Fail("Live grant fence did not match the active join.", out error);
            }

            if (interactive == _refreshSeq[0] && market == _refreshSeq[1] && bulk == _refreshSeq[2])
            {
                RefreshGrantReceived = true;
                applyRefresh = IsReadyToApplyRefresh;
                return true;
            }

            return Fail("Live grant fence did not match the active join.", out error);
        }

        internal bool BufferMessage(byte channel, TMessage msg)
        {
            if (!_armed || Failed || channel >= 3) return false;
            if (_seenRefresh[channel] != 0u)
                AfterBarriers.Add(msg);
            else
                BeforeBarriers.Add(msg);
            return true;
        }

        private bool Fail(string reason, out string error)
        {
            Failed = true;
            FailureReason = reason;
            error = reason;
            return false;
        }
    }
}
