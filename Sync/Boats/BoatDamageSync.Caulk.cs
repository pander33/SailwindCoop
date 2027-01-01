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
            ushort boat = 0;
            string wait = "no tracked boat owns this hull";
            foreach (var context in _fleet.Values)
            {
                if (context._damage != damage) continue;
                boat = context._boatId;
                if (BoatSync.IsHandoverAwaitingSnapshot(boat)) { wait = "the vessel handover still awaits its snapshot"; break; }
                bool simulates = SessionGateway.SimulatesBoat(boat);
                if (simulates && ItemSync.Instance?.AwaitingCaulkProjection(boat) == true)
                {
                    wait = "an earlier caulk proposal is still unresolved";
                    break; // an exact proposal is in flight; do not start a competing local fill
                }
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
                if ((!simulates && (!SessionGateway.IsBubbleMember() || !SessionGateway.DrivesRemoteBoat(boat))) ||
                    auth?.HasBubbleAssignment != true || items == null)
                {
                    wait = "this client neither simulates the hull nor drives it as a bubble member";
                    break;
                }
                if (!items.TryGetCaulkHeldKey(oakum, out int item, out int prefab))
                {
                    wait = "the held oakum has no synced identity or custody";
                    break;
                }
                if (!CaulkMath.TrySpend(damage.hullDamage, damage.waterUnitsCapacity, damage.oakum, oakum.amount, oakum.amount,
                    out _, out _, out float requested))
                {
                    ExplainCaulkRefusal(boat, damage, oakum, simulates);
                    return;
                }
                var target = new CaulkIntent(ded.WorldEpoch, auth.ActiveBubbleId, auth.ActiveBubbleEpoch, boat,
                    BoatGenerationBook.Session.Get(boat), context._layoutHash, item, prefab);
                if (!CurrentCaulkScope(target))
                {
                    wait = "the hull is outside the server's caulk scope";
                    break;
                }
                items.SendDedicatedCaulk(target, requested);
                return;
            }
            if (ShouldLogCaulkRefusal())
                Plugin.Logger?.LogWarning("[BoatDamageSync] Caulk deferred: " + wait + CaulkState(boat, damage, oakum));
            NotificationUi.instance?.ShowNotification("Wait for the hull and the oakum to sync. No oakum was used.");
        }

        private int _caulkRefusalLogs;

        // Player input, not a peer: the first presses and every 60th after them reach the log.
        // LogWarning always keeps the line in the recent report, so a report taken later shows it.
        private bool ShouldLogCaulkRefusal() => ++_caulkRefusalLogs <= 3 || _caulkRefusalLogs % 60 == 0;

        // The native control stays silent when the hull cannot take more oakum: num <= 0.01f
        // spends nothing. Without a word a sealed but still damaged hull reads as broken oakum.
        private void ExplainCaulkRefusal(ushort boat, BoatDamage damage, ShipItemOakum oakum, bool simulates)
        {
            bool hullFull = damage.hullDamage > 0f && damage.waterUnitsCapacity > 0f &&
                damage.hullDamage * damage.waterUnitsCapacity - damage.oakum <= CaulkMath.MinimumNativeUse;
            bool stackEmpty = !CaulkMath.Positive(oakum.amount);
            if (ShouldLogCaulkRefusal())
                Plugin.Logger?.LogWarning("[BoatDamageSync] Caulk refused: " +
                    (hullFull ? "hull already caulked" : stackEmpty ? "oakum stack empty" : "hull values are not usable") +
                    CaulkState(boat, damage, oakum) + " simulates=" + simulates);
            if (hullFull)
                NotificationUi.instance?.ShowNotification(
                    "This hull is already caulked to the limit. Repair the hull at a shipyard. No oakum was used.");
        }

        private static string CaulkState(ushort boat, BoatDamage damage, ShipItemOakum oakum)
        {
            var auth = CoopBehaviour.Instance?.Authority;
            return " boat=" + boat + " hull=" + damage.hullDamage.ToString("0.0000") +
                   " capacity=" + damage.waterUnitsCapacity.ToString("0.#") +
                   " oakum=" + damage.oakum.ToString("0.0000") +
                   " room=" + (damage.hullDamage * damage.waterUnitsCapacity - damage.oakum).ToString("0.0000") +
                   " stack=" + (oakum != null ? oakum.amount.ToString("0.0000") + "/" + oakum.maxAmount.ToString("0.#") : "null") +
                   " water=" + damage.waterLevel.ToString("0.000") +
                   " netId=" + SessionGateway.LocalNetId() +
                   " bubble=" + (auth != null ? auth.ActiveBubbleId + ":" + auth.ActiveBubbleEpoch : "none") +
                   " leader=" + (auth != null && auth.HasBubbleAssignment && auth.IsBubbleLeader);
        }

        internal BoatDamage DedicatedCaulkHull(CaulkIntent target, uint transfer)
        {
            if (_fleet == null || !CurrentCaulkScope(target) || !SessionGateway.SimulatesBoat(target.Boat) ||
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
