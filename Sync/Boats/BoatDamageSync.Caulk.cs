using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    public sealed partial class BoatDamageSync
    {
        internal static bool CurrentCaulkScope(CaulkIntent target)
        {
            var coop = CoopBehaviour.Instance;
            var ded = coop?.Dedicated;
            var auth = coop?.Authority;
            return SessionGateway.IsDedicatedPlaying && ded?.SupportsDedicatedCaulk == true && auth?.HasBubbleAssignment == true &&
                target.InScope(ded.WorldEpoch, auth.ActiveBubbleId, auth.ActiveBubbleEpoch) &&
                BoatGenerationBook.Session.Compare(target.Boat, target.Generation) == GenerationOrder.Current;
        }

        // The Dedicated hook owns this input; do not let the game spend
        // locally before the hull simulator has measured its live capacity.
        internal void TakeDedicatedCaulkInput(BoatDamage damage, ShipItemOakum oakum)
        {
            if (_fleet == null || damage == null || oakum == null) return;
            foreach (var context in _fleet.Values)
            {
                if (context._damage != damage) continue;
                ushort boat = context._boatId;
                if (BoatSync.IsHandoverAwaitingSnapshot(boat)) break;
                bool simulates = SessionGateway.SimulatesBoat(_net, boat);
                if (simulates && ItemSync.Instance?.AwaitingCaulkProjection(boat) == true)
                    break; // an exact proposal is in flight; do not start a competing local fill
                var coop = CoopBehaviour.Instance;
                var ded = coop?.Dedicated;
                if (ded?.SupportsDedicatedCaulk != true)
                {
                    string why = !BoatDamagePatches.DedicatedCaulkReady || string.IsNullOrEmpty(NativeSailwindBuild.CaulkCatalogIdentity)
                        ? "This client's hull and oakum support could not be verified."
                        : "The server did not confirm compatible caulking support.";
                    NotificationUi.instance?.ShowNotification(why + " No oakum was used.");
                    return;
                }
                var auth = coop.Authority;
                var items = ItemSync.Instance;
                if ((!simulates && (!SessionGateway.IsBubbleMember(_net) || !SessionGateway.DrivesRemoteBoat(_net, boat))) ||
                    auth?.HasBubbleAssignment != true || items == null || !items.TryGetCaulkHeldKey(oakum, out int item, out int prefab))
                    break;
                if (!CaulkMath.TrySpend(damage.hullDamage, damage.waterUnitsCapacity, damage.oakum, oakum.amount, oakum.amount,
                    out _, out _, out float requested)) return;
                var target = new CaulkIntent(ded.WorldEpoch, auth.ActiveBubbleId, auth.ActiveBubbleEpoch, boat,
                    BoatGenerationBook.Session.Get(boat), context._layoutHash, item, prefab);
                if (!CurrentCaulkScope(target)) break;
                items.SendDedicatedCaulk(target, requested);
                return;
            }
            NotificationUi.instance?.ShowNotification("Wait for the hull and the oakum to sync. No oakum was used.");
        }

        internal BoatDamage DedicatedCaulkHull(CaulkIntent target, uint transfer)
        {
            if (_fleet == null || !CurrentCaulkScope(target) || !SessionGateway.SimulatesBoat(_net, target.Boat) ||
                BoatSync.IsHandoverAwaitingSnapshot(target.Boat)) return null;
            var coop = CoopBehaviour.Instance;
            if (coop.Dedicated.SupportsScopedAuthorityV1)
            {
                if (!coop.Authority.TryGetActiveScopedLease(target.Boat, out var lease) ||
                    lease.Transfer != transfer || transfer == 0 || lease.Generation != target.Generation) return null;
            }
            else if (transfer != 0) return null;
            var context = _fleet.Get(target.Boat);
            if (context == null || !BoatLayout.Matches(target.Boat, target.LayoutHash, context._layoutHash, "Dedicated caulk")) return null;
            context.RefreshBoat();
            return context._damage != null && !context._damage.sunk ? context._damage : null;
        }
    }
}
