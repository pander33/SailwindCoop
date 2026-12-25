using System;
using System.Reflection;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal enum ForcedDropMode : byte
    {
        SilentLocal = 0,
        NotifyThroughHooks = 1,
        NotifySuppressedFallback = 2,
    }

    internal static class ForcedHandDropPolicy
    {
        internal static ForcedDropMode ResolveDropMode(bool notifyNetwork, bool contextSuppressed)
        {
            if (!notifyNetwork) return ForcedDropMode.SilentLocal;
            return contextSuppressed ? ForcedDropMode.NotifySuppressedFallback : ForcedDropMode.NotifyThroughHooks;
        }

        internal static bool ShouldWrapRemoteApply(bool notifyNetwork) => !notifyNetwork;

        internal static bool ShouldInvokeSuppressedFallback(bool notifyNetwork, bool contextSuppressed)
            => notifyNetwork && contextSuppressed;

        internal static bool ShouldDropVesselHeldItem(
            bool forceAll,
            bool underBody,
            bool underWalkCol,
            bool underAnchor,
            bool belongsToBoatMooring)
            => forceAll || underBody || underWalkCol || underAnchor || belongsToBoatMooring;

        internal static bool ShouldDropOnPreRecover(bool isConnected, bool hasNativeSession, bool nativeRescueStarted)
        {
            if (!isConnected) return false;
            return !hasNativeSession || nativeRescueStarted;
        }

        internal static bool ShouldNotifyNetworkOnEviction(bool isBootstrapOrTeardown) => !isBootstrapOrTeardown;
    }

    /// <summary>
    /// Unified sync-safe local hand drop coordinator for recovery, vessel eviction, and bootstrap cleanup.
    /// Avoids opening <see cref="InteractionSource.RemoteApply"/> during live gameplay drops so Harmony
    /// drop postfixes notify the network naturally, and dispatches synchronous drop notifications when
    /// called from an already-suppressed network dispatch scope.
    /// </summary>
    internal static class ForcedHandDrop
    {
        private static readonly FieldInfo PointerThrowPowerField =
            typeof(GoPointer).GetField("currentThrowPower", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly FieldInfo ShipItemInRangeOfWallField =
            typeof(ShipItem).GetField("inRangeOfWall", BindingFlags.Instance | BindingFlags.NonPublic);

        private static int _inProgressDepth;

        /// <summary>True while <see cref="DropPointerItem"/> is executing a forced local drop.</summary>
        internal static bool InProgress => _inProgressDepth > 0;

        /// <summary>
        /// Bound by ItemSync to dispatch a ShipItem drop notification when a forced local drop executes
        /// inside an outer <see cref="InteractionSource.RemoteApply"/> scope.
        /// </summary>
        internal static Action<GoPointer, ShipItem> OnSuppressedShipItemDrop = null;

        internal static void DropPointerItem(GoPointer pointer, PickupableItem held, bool notifyNetwork)
        {
            if (pointer == null || held == null) return;
            if (pointer.GetHeldItem() != held) return;

            try { PointerThrowPowerField?.SetValue(pointer, 0f); } catch { }
            // Prevent wall-attachable items (lanterns, compasses, hooks) from snapping onto a nearby
            // bulkhead or doomed boat wall inside ShipItem.OnDrop() during a forced drop.
            if (held is ShipItem wallItem && wallItem.wallAttachment)
            {
                try { ShipItemInRangeOfWallField?.SetValue(wallItem, false); } catch { }
            }

            ForcedDropMode mode = ForcedHandDropPolicy.ResolveDropMode(notifyNetwork, InteractionContext.Suppressed);
            _inProgressDepth++;
            try
            {
                if (mode == ForcedDropMode.SilentLocal)
                {
                    using (InteractionContext.Begin(InteractionSource.RemoteApply))
                    {
                        ReleasePointerLocal(pointer, held);
                    }
                    return;
                }

                ReleasePointerLocal(pointer, held);
                if (mode == ForcedDropMode.NotifySuppressedFallback && pointer.GetHeldItem() != held)
                    NotifySuppressedDrop(pointer, held);
            }
            finally
            {
                _inProgressDepth--;
            }
        }

        internal static void DropAllLocalHeld(bool notifyNetwork)
        {
            try
            {
                GoPointer[] pointers = UnityEngine.Object.FindObjectsOfType<GoPointer>();
                if (pointers == null) return;
                for (int i = 0; i < pointers.Length; i++)
                {
                    GoPointer pointer = pointers[i];
                    if (pointer == null) continue;
                    PickupableItem held = pointer.GetHeldItem();
                    if (held == null) continue;
                    DropPointerItem(pointer, held, notifyNetwork);
                }
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[ForcedHandDrop] DropAllLocalHeld failed: " + e.Message);
            }
        }

        private static void ReleasePointerLocal(GoPointer pointer, PickupableItem held)
        {
            try { held.OnDrop(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[ForcedHandDrop] OnDrop failed: " + e.Message); }
            try { pointer.DropItem(); }
            catch (Exception e) { Plugin.Logger?.LogWarning("[ForcedHandDrop] DropItem failed: " + e.Message); }
        }

        private static void NotifySuppressedDrop(GoPointer pointer, PickupableItem held)
        {
            if (held is ShipItem shipItem)
            {
                try { OnSuppressedShipItemDrop?.Invoke(pointer, shipItem); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[ForcedHandDrop] Suppressed ShipItem drop failed: " + e.Message); }
            }
            else if (held is Anchor anchor)
            {
                try { AnchorSync.ForceNotifyDrop(anchor); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[ForcedHandDrop] Suppressed Anchor drop failed: " + e.Message); }
            }
            else if (held is PickupableBoatMooringRope || held is MooringRopeLengthAdjuster)
            {
                try { MooringSync.ForceNotifyDrop(held); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[ForcedHandDrop] Suppressed Mooring drop failed: " + e.Message); }
            }
            else if (held is WindTotemOrb orb)
            {
                try { WindTotemSync.ForceNotifyOrbDrop(orb); }
                catch (Exception e) { Plugin.Logger?.LogWarning("[ForcedHandDrop] Suppressed WindTotemOrb drop failed: " + e.Message); }
            }
        }
    }
}
