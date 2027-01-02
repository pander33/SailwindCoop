using System;
using System.Collections.Generic;

namespace SailwindCoop.Sync
{
    public struct ClientItemLedgerEntry
    {
        public uint ItemId;
        public uint Revision;
        public ushort BoatIndex;
        public uint ParentItemId;
        public Guid OwnerId;
        public byte AccessMode;
        public bool IsTombstone;
        public bool IsBaseline;
        internal uint CargoAgeGenerationFloor;
        // Local observation identity, not item revision or persistent state.
        internal ulong PlacementObservation;
    }

    /// <summary>
    /// Pure, Unity-free authoritative ledger of Dedicated client item snapshots,
    /// revisions, container hierarchy, ownership metadata, and tombstones.
    /// Enforces monotonic revision acceptance and explicit server restore revocation.
    /// </summary>
    public sealed class ClientItemLedger
    {
        private readonly Dictionary<uint, ClientItemLedgerEntry> _entries = new Dictionary<uint, ClientItemLedgerEntry>();
        private ulong _placementObservation;
        private ulong NextPlacementObservation()
        {
            if (++_placementObservation==0) ++_placementObservation;
            return _placementObservation;
        }

        private struct AdminFloor {internal uint floor;internal bool hidden;}
        private readonly Dictionary<uint,AdminFloor> _adminProjection = new Dictionary<uint,AdminFloor>();
        public int Count => _entries.Count;
        internal bool BlocksAdminProjection(uint id,uint revision) => _adminProjection.Count!=0 &&
            _adminProjection.TryGetValue(id,out var p) && (p.hidden || revision<p.floor);
        internal bool IsAdminHidden(uint id)=>_adminProjection.Count!=0 && _adminProjection.TryGetValue(id,out var p)&&p.hidden;
        internal bool SetAdminProjection(uint id,uint floor,bool hidden)
        {
            if(id==0||id>int.MaxValue||floor<2||
                _adminProjection.TryGetValue(id,out var old)&&floor<=old.floor)return false;
            _adminProjection[id]=new AdminFloor{floor=floor,hidden=hidden};
            // The authenticated server floor beats a speculative peer revision, but
            // never a newer authenticated floor. The body still comes from scoped baseline.
            if(_entries.TryGetValue(id,out var current)&&current.Revision>floor){current.Revision=floor;_entries[id]=current;}
            if(hidden)MarkTombstone(id,floor);
            return true;
        }
        // A refresh of this link cannot revoke a newer hidden floor already received on another lane.
        internal void BeginBootstrap()=>_entries.Clear();

        public bool TryGet(uint itemId, out ClientItemLedgerEntry entry)
            => _entries.TryGetValue(itemId, out entry);

        internal bool IsUnchangedColdBeltBaseline(uint itemId, uint revision)
            => revision != 0u && _entries.TryGetValue(itemId, out var entry) &&
               entry.IsBaseline && !entry.IsTombstone && entry.Revision == revision &&
               entry.BoatIndex == 0 && entry.ParentItemId == 0;

        public bool IsTombstoned(uint itemId)
            => IsAdminHidden(itemId) || _entries.TryGetValue(itemId, out ClientItemLedgerEntry e) && e.IsTombstone;

        public bool IsLive(uint itemId)
            => itemId != 0u && !IsAdminHidden(itemId) && _entries.TryGetValue(itemId, out ClientItemLedgerEntry e) && !e.IsTombstone;

        /// <summary>
        /// Accepts an incoming item snapshot if its revision is newer (or equal on initial/explicit restore)
        /// and the item is not tombstoned.
        /// </summary>
        public bool TryAcceptSnapshot(
            uint itemId,
            uint revision,
            ushort boatIndex,
            uint parentItemId,
            bool isBaseline,
            bool explicitRestore = false)
        {
            if (itemId == 0u || BlocksAdminProjection(itemId,revision)) return false;
            if (_entries.TryGetValue(itemId, out ClientItemLedgerEntry cur))
            {
                if (cur.IsTombstone && !explicitRestore)
                    return false;
                if (revision != 0u && cur.Revision != 0u && revision < cur.Revision)
                    return false;

                if (cur.IsTombstone) BeginRestoredCargoAgeGeneration(ref cur, revision);
                cur.Revision = revision > cur.Revision ? revision : cur.Revision;
                cur.BoatIndex = boatIndex;
                cur.ParentItemId = parentItemId;
                cur.PlacementObservation = NextPlacementObservation();
                cur.IsBaseline = isBaseline;
                cur.IsTombstone = false;
                _entries[itemId] = cur;
                return true;
            }

            _entries[itemId] = new ClientItemLedgerEntry
            {
                ItemId = itemId,
                Revision = revision,
                BoatIndex = boatIndex,
                ParentItemId = parentItemId,
                PlacementObservation = NextPlacementObservation(),
                IsBaseline = isBaseline,
                IsTombstone = false,
            };
            return true;
        }

        public bool MarkTombstone(uint itemId, uint revision = 0u)
        {
            if (itemId == 0u) return false;
            if (_entries.TryGetValue(itemId, out ClientItemLedgerEntry cur))
            {
                if (revision != 0u && cur.Revision != 0u && revision < cur.Revision)
                    return false;
                cur.IsTombstone = true;
                cur.BoatIndex = 0;
                cur.ParentItemId = 0u;
                if (revision > cur.Revision) cur.Revision = revision;
                _entries[itemId] = cur;
                return true;
            }

            _entries[itemId] = new ClientItemLedgerEntry
            {
                ItemId = itemId,
                Revision = revision,
                IsTombstone = true,
            };
            return true;
        }

        public bool ClearTombstoneOnRestore(uint itemId, uint revision = 0u)
        {
            if (itemId == 0u || BlocksAdminProjection(itemId,revision)) return false;
            if (!_entries.TryGetValue(itemId, out ClientItemLedgerEntry cur))
                return false;
            if (!cur.IsTombstone)
                return false;
            BeginRestoredCargoAgeGeneration(ref cur, revision);
            cur.PlacementObservation = NextPlacementObservation();
            cur.IsTombstone = false;
            if (revision > cur.Revision) cur.Revision = revision;
            _entries[itemId] = cur;
            return true;
        }

        private static void BeginRestoredCargoAgeGeneration(ref ClientItemLedgerEntry entry, uint revision)
        {
            // A restore may reuse the ID. Accept a new deposit's age, but no
            // previously observed stay, even if its item ID and cart match.
            uint afterRetired = entry.Revision == uint.MaxValue ? uint.MaxValue : entry.Revision + 1u;
            entry.CargoAgeGenerationFloor = Math.Max(entry.CargoAgeGenerationFloor, Math.Max(revision, afterRetired));
        }

        internal void RecordRetiredCargoAge(uint itemId, uint priorStay)
        {
            if (priorStay == 0 || !_entries.TryGetValue(itemId, out var cur)) return;
            uint floor = priorStay == uint.MaxValue ? uint.MaxValue : priorStay + 1u;
            cur.CargoAgeGenerationFloor = Math.Max(cur.CargoAgeGenerationFloor, floor);
            _entries[itemId] = cur;
        }

        public bool TryUpdateOwnership(uint itemId, Guid ownerId, byte accessMode)
        {
            if (itemId == 0u || IsAdminHidden(itemId)) return false;
            if (!_entries.TryGetValue(itemId, out ClientItemLedgerEntry cur))
            {
                _entries[itemId] = new ClientItemLedgerEntry
                {
                    ItemId = itemId,
                    OwnerId = ownerId,
                    AccessMode = accessMode,
                };
                return true;
            }
            if (cur.IsTombstone) return false;
            cur.OwnerId = ownerId;
            cur.AccessMode = accessMode;
            _entries[itemId] = cur;
            return true;
        }

        public int CountActiveOnBoat(ushort boatIndex)
        {
            if (boatIndex == 0) return 0;
            int n = 0;
            foreach (ClientItemLedgerEntry e in _entries.Values)
            {
                if (!e.IsTombstone && e.BoatIndex == boatIndex)
                    n++;
            }
            return n;
        }

        public void Clear() { _entries.Clear(); _adminProjection.Clear(); }
    }
}
