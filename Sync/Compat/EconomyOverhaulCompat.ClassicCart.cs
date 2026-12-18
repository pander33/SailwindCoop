using System;
using System.Reflection;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    internal static partial class EconomyOverhaulCompat
    {
        private static Type _classicBulkUi;
        private static MethodInfo _classicBulkCartSelected;
        private static bool _classicCarrierSaleFence;
        internal static bool ClassicCarrierGuardReady => !Present || (_classicBulkCartSelected != null && _classicCarrierSaleFence);

        private static void BindClassicCarrierGuard(Harmony harmony)
        {
            _classicBulkUi = T("BulkTradeUI");
            var getter = _classicBulkUi == null ? null : AccessTools.PropertyGetter(_classicBulkUi, "CartSelected");
            if (getter != null && typeof(Component).IsAssignableFrom(_classicBulkUi) && !getter.IsStatic &&
                getter.ReturnType == typeof(bool) && getter.GetParameters().Length == 0) _classicBulkCartSelected = getter;
            _classicCarrierSaleFence = Patch(harmony, "BulkTrade", "Sellable", prefix: nameof(ExcludeClassicCarrierPendingGoods));
        }

        private static void ExcludeClassicCarrierPendingGoods(ref IEnumerable<Good> __0)
        {
            try
            {
                var sync = ItemSync.Instance;
                if (__0 != null && sync?.HasClassicCarrierSavePending == true)
                    __0 = __0.Where(good => good != null && !sync.ClassicCarrierSaveProtects(good.GetComponent<ShipItem>()));
            }
            catch (Exception e) { Fault("exclude Classic carrier pending goods", e); }
        }

        private static bool AllowClassicNonCartBulk(object[] args)
        {
            try
            {
                if (_classicBulkCartSelected != null && args?.Length == 3 && args[0] is EconomyUI ui && ui != null)
                {
                    var book = ui.GetComponent(_classicBulkUi);
                    if (book == null || (bool)_classicBulkCartSelected.Invoke(book, null) == false) return true;
                }
            }
            catch (Exception e) { Fault("read Classic cart selection", e); }
            Notify("Trade-book cart checkout is unavailable in shared cart mode. Deselect the cart to trade at the warehouse.");
            return false;
        }

        private static CargoCarrier ResolveClassicCart(IslandMarket market, int index, uint actor)
        {
            if (index == -1) return null;
            var carriers = CargoCarrier.carriers;
            if (index < 0 || carriers == null || index >= carriers.Length || carriers[index] == null ||
                carriers[index].portIndex != index || (int)carriers[index].currency < 0 || (int)carriers[index].currency >= 4)
                throw new InvalidOperationException("Cart unavailable.");
            var port = market.GetComponent<Port>();
            var horizon = port != null && port.island != null
                ? port.island.GetComponentInParent<IslandHorizon>() : market.GetComponentInParent<IslandHorizon>();
            var players = CoopBehaviour.Instance?.Players;
            if (horizon == null || players == null || !players.TryGetPlacedPlayerRealPos(actor, out var actorPosition))
                throw new InvalidOperationException("The selected market's transport is not available on the host.");

            // CargoStorageUI.currentDude/currentCarrier are the local UI's active
            // selection. Never use the host's UI to validate a remote actor.
            foreach (var merchant in UnityEngine.Object.FindObjectsOfType<CargoTransportDude>())
            {
                if (merchant == null || !merchant.gameObject.activeInHierarchy || merchant.carrierIndex != index)
                    continue;
                var scenery = merchant.GetComponentInParent<IslandSceneryScene>();
                var localHorizon = scenery == null ? merchant.GetComponentInParent<IslandHorizon>() : null;
                if (ClassicCartRoute.Matches(horizon.islandIndex,
                    scenery == null ? (int?)null : scenery.parentIslandIndex,
                    localHorizon == null ? (int?)null : localHorizon.islandIndex, merchant.carrierIndex, index,
                    (CoordSpace.LocalToReal(merchant.transform.position) - actorPosition).sqrMagnitude))
                    return carriers[index];
            }
            throw new InvalidOperationException("Hire a nearby transport merchant serving the selected market.");
        }
    }
}
