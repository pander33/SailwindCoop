using System;
using System.Reflection;
using System.Runtime.CompilerServices;
using HarmonyLib;
using UnityEngine;
using Decision = SailwindCoop.Sync.ItemEmbarkPolicy.Action;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class EmbarkField
        {
            private readonly AccessTools.FieldRef<ShipItem, Collider> _access;
            private readonly FieldInfo _fallback;

            internal EmbarkField(string name)
            {
                try { _access = AccessTools.FieldRefAccess<ShipItem, Collider>(name); }
                catch (Exception e)
                {
                    _fallback = typeof(ShipItem).GetField(name, BindingFlags.NonPublic | BindingFlags.Instance);
                    Plugin.Logger?.LogWarning("[ItemSync] ShipItem." + name + " field access: " + e.Message);
                }
            }

            internal Collider Get(ShipItem item) => _access != null ? _access(item) : _fallback?.GetValue(item) as Collider;
            internal void Set(ShipItem item, Collider value)
            {
                if (_access != null) _access(item) = value;
                else _fallback?.SetValue(item, value);
            }
        }

        private static readonly EmbarkField CurrentEmbark = new EmbarkField("currentBoatCollider");
        private static readonly EmbarkField StayedEmbark = new EmbarkField("currentlyStayedEmbarkCol");

        // Unity may deliver B-enter before A-exit. Retain the suppressed candidate until
        // A-exit, then verify actual overlap again. Never hold destroyed items alive.
        private sealed class PendingEmbark
        {
            internal Transform Hull;
            internal readonly ItemEmbarkNeighbors<Collider> Neighbors = new ItemEmbarkNeighbors<Collider>();
            internal bool Recheck;
        }

        private ConditionalWeakTable<ShipItem, PendingEmbark> _pendingEmbarks;

        private PendingEmbark PendingFor(ShipItem item, bool create = false)
        {
            if (_pendingEmbarks != null && _pendingEmbarks.TryGetValue(item, out var pending))
            {
                if (pending.Hull == item.currentActualBoat) return pending;
                _pendingEmbarks.Remove(item);
            }
            if (!create) return null;
            if (_pendingEmbarks == null) _pendingEmbarks = new ConditionalWeakTable<ShipItem, PendingEmbark>();
            pending = new PendingEmbark { Hull = item.currentActualBoat };
            _pendingEmbarks.Add(item, pending);
            return pending;
        }

        private static bool ValidItemTrigger(Collider col)
        {
            if (col == null || !col.CompareTag("EmbarkCol")) return false;
            var embark = col.GetComponent<BoatEmbarkCollider>();
            return embark != null && embark.walkCollider != null && col.transform.parent != null;
        }

        private bool RemoteBoatMembership(ShipItem item) =>
            IsHostSession ? HeldByRemotePlayer(item) : IsRemotePuppetItem(item);

        private static bool StoredItem(ShipItem item)
        {
            var proxy = item.itemRigidbodyC;
            return item.gameObject.layer == 26 || (proxy != null &&
                (proxy.GetCurrentInventorySlot() != null || proxy.GetCurrentBox() != null)) || InCrate(item);
        }

        private static bool ProtectedMembership(ShipItem item) =>
            GameState.sleeping || SleepPhysics.FreezeCargoActive || item.nailed ||
            (item.itemRigidbodyC != null && (item.itemRigidbodyC.attached || item.itemRigidbodyC.inStove)) ||
            StoredItem(item);

        internal bool AllowEmbarkEnter(ShipItem item, Collider other)
        {
            bool valid = ValidItemTrigger(other);
            bool foreign = item.currentActualBoat != null && other.transform.parent != item.currentActualBoat;
            bool held = item.held != null;
            if (RemoteBoatMembership(item)) return false;
            if (!held && (item.currentActualBoat == null ? StoredItem(item) : ProtectedMembership(item))) return false;
            bool shifting = CoordSpace.ShiftingThisFrame;
            var own = valid && foreign && !held ? OwnEmbark(item, shifting) : null;
            var decision = ItemEmbarkPolicy.Enter(valid, foreign, held, own != null, shifting);
            var pending = valid && foreign ? PendingFor(item, true) : null;
            if (pending != null) pending.Neighbors.Remember(other);
            if (decision != Decision.KeepOwn) return decision == Decision.Vanilla;
            pending.Recheck |= shifting;
            StayedEmbark.Set(item, own);
            item.frameCounter = 0;
            return false;
        }

        internal bool AllowEmbarkExit(ShipItem item, Collider other)
        {
            var stayed = StayedEmbark.Get(item);
            bool matches = stayed == other;
            bool tagged = other.CompareTag("EmbarkCol");
            if (!tagged && !matches) return true; // includes vanilla house triggers
            bool own = item.currentActualBoat != null && other.transform.parent == item.currentActualBoat;
            var pending = PendingFor(item);
            pending?.Neighbors.Forget(other);
            if (!ItemEmbarkPolicy.ShouldResolveExit(!tagged || ValidItemTrigger(other), matches, own) ||
                RemoteBoatMembership(item)) return false;
            if (item.currentActualBoat == null) return true;
            if (ProtectedMembership(item))
            {
                // Exit will not fire again when sleep, a fixture or a crate releases this item.
                // Keep its support for now, but do not trust the old trigger after release.
                PendingFor(item, true).Recheck = true;
                return false;
            }
            return ResolveEmbark(item, matches ? null : stayed, pending, exiting: true);
        }

        internal bool AllowBoatMembership(ShipItem item)
        {
            var stayed = StayedEmbark.Get(item);
            if (item.currentActualBoat == null)
            {
                if (stayed != null && (!ValidItemTrigger(stayed) || StoredItem(item))) StayedEmbark.Set(item, null);
                return true;
            }
            var pending = PendingFor(item);
            // Steady state: no geometry, component lookup or hierarchy scan.
            if (stayed != null && stayed == CurrentEmbark.Get(item) && stayed.CompareTag("EmbarkCol") &&
                stayed.transform.parent == item.currentActualBoat && pending?.Recheck != true) return true;
            if (ProtectedMembership(item)) return false;
            return ResolveEmbark(item, stayed, pending, exiting: false);
        }

        private bool ResolveEmbark(ShipItem item, Collider stayed, PendingEmbark pending, bool exiting)
        {
            bool foreign = ValidItemTrigger(stayed) && stayed.transform.parent != item.currentActualBoat;
            bool held = item.held != null;
            bool shifting = CoordSpace.ShiftingThisFrame;
            var own = held && foreign ? null : OwnEmbark(item, shifting);
            if (foreign)
            {
                pending = PendingFor(item, true);
                pending.Neighbors.Remember(stayed);
            }
            Collider neighbor = null;
            if (!(held && foreign) && own == null && !shifting && pending != null)
                neighbor = pending.Neighbors.FindOverlap(candidate => ValidItemTrigger(candidate) &&
                    candidate.transform.parent != item.currentActualBoat && IsItemInEmbarkCollider(item, candidate));
            bool insideNeighbor = neighbor != null;
            var decision = ItemEmbarkPolicy.Resolve(held, foreign, own != null, shifting, insideNeighbor);
            switch (decision)
            {
                case Decision.Vanilla:
                    return true;
                case Decision.KeepOwn:
                    if (shifting || exiting || foreign)
                        pending = PendingFor(item, true);
                    if (pending != null) pending.Recheck = shifting || exiting;
                    StayedEmbark.Set(item, own);
                    item.frameCounter = 0;
                    return false;
                default:
                    // Until vanilla actually changes currentActualBoat, another
                    // neighbor may enter or leave during its fixed-update grace.
                    if (decision == Decision.Leave) _pendingEmbarks?.Remove(item);
                    StayedEmbark.Set(item, decision == Decision.Transfer ? neighbor : null);
                    // Skip the exit callback (we already resolved its target), but let
                    // ExtraFixedUpdate apply vanilla grace, shipyard and disembark rules.
                    return !exiting;
            }
        }
    }
}
