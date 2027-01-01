using System;
using System.Diagnostics;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsShelfReservations { get; private set; }

        private sealed class ShelfClick
        {
            internal ShopRequestMsg Request;
            internal ShipItem Item;
            internal Shopkeeper Keeper;
            internal GoPointer Pointer, Held;
            internal PickupableItem InHand;
            internal ShipItem ActivePanelItem;
            internal bool Panel;
            internal int Price;
            internal long Start;
            internal bool Claimed, Paid;
        }

        private ShelfClick _pendingShelf, _approvedShelf;
        private int _shelfSequence;

        private static readonly System.Reflection.FieldInfo ShelfPointer = AccessTools.Field(typeof(ShipItem), "pointedAtBy");
        private static readonly System.Reflection.FieldInfo KeeperShop = AccessTools.Field(typeof(Shopkeeper), "shop");
        private static readonly System.Reflection.FieldInfo ActiveKeeper = AccessTools.Field(typeof(BuyItemUI), "activeShopkeeper");
        private static readonly System.Reflection.FieldInfo Selling = AccessTools.Field(typeof(BuyItemUI), "playerIsSelling");

        internal static bool ShelfFieldsReady => ShelfPointer != null && KeeperShop != null && ActiveKeeper != null && Selling != null;

        private void ResetShelfReservations()
        {
            _pendingShelf = _approvedShelf = null;
            SupportsShelfReservations = false;
            ResetNativeShelfCheckout();
        }

        private static bool AtBuyPanel(Shopkeeper keeper, ShipItem item)
        {
            var ui = BuyItemUI.instance;
            return ui != null && ui.menu != null && ui.menu.activeInHierarchy && ui.activeItem == item &&
                ReferenceEquals(ActiveKeeper.GetValue(ui), keeper) && Selling.GetValue(ui) is false;
        }

        private bool CanBuyShelf(Shopkeeper keeper, ShipItem item, out ushort slot, out Vector3 position)
        {
            slot = 0;
            position = default;
            if (!SupportsShelfReservations || !IsConnected || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading || !CoordSpace.Ready || InteractionContext.Suppressed ||
                !_authority.HasBubbleAssignment || keeper == null || item == null || item.sold ||
                !item.gameObject.activeInHierarchy || !keeper.gameObject.activeInHierarchy ||
                !(KeeperShop.GetValue(keeper) is ShopArea area) || area.itemsForSale?.Contains(item) != true ||
                !ShopSync.ShelfPlace(item, out var shelf)) return false;
            var prefab = item.GetComponent<SaveablePrefab>();
            return prefab != null && VanillaShelfSites.Resolve(prefab.prefabIndex, shelf, out slot, out position) &&
                ItemSync.Instance != null;
        }

        // TryToSellItem is reached both via R (ShipItem.OnAltActivate) and via
        // BuyItemUI.ClickBuyOrSell. Re-enter it only while the same interaction is live.
        internal bool BeforeShelfPurchase(Shopkeeper keeper, ShipItem item)
        {
            if (_approvedShelf != null)
            {
                if (_approvedShelf.Claimed || !ReferenceEquals(_approvedShelf.Item, item) ||
                    !ReferenceEquals(_approvedShelf.Keeper, keeper)) return false;
                _approvedShelf.Claimed = true;
                return true;
            }
            if (_pendingShelf != null) return false;
            if (!CanBuyShelf(keeper, item, out var slot, out var pos))
            {
                NotificationUi.instance?.ShowNotification("Shop item unavailable. Check your connection or shelf.");
                return false;
            }
            bool panel = AtBuyPanel(keeper, item);
            var pointer = ShelfPointer.GetValue(item) as GoPointer;
            if (!SafeHand(item, pointer, panel)) return false;
            var request = new ShopRequestMsg
            {
                Kind = ShopKind.ReserveShelf, InstanceId = checked(++_shelfSequence), KeeperIndex = slot,
                PrefabIndex = item.GetComponent<SaveablePrefab>().prefabIndex, RealPos = pos,
                ShelfBubble = _authority.ActiveBubbleId, ShelfEpoch = _authority.ActiveBubbleEpoch,
                ShelfLeader = _authority.LeaderNetId
            };
            _pendingShelf = new ShelfClick
            {
                Request = request, Item = item, Keeper = keeper, Pointer = pointer, Held = item.held,
                InHand = pointer != null ? pointer.GetHeldItem() : null, ActivePanelItem = BuyItemUI.instance?.activeItem,
                Panel = panel, Price = keeper.GetLocalPrice(item), Start = Stopwatch.GetTimestamp()
            };
            Send(request);
            return false;
        }

        // A stale pointedAtBy can survive several frames after looking away. Native
        // Sell calls PickUpItem without releasing the previous object first. Check
        // the actual hand and ray target, including R while already holding this item.
        private static bool SafeHand(ShipItem item, GoPointer pointer, bool panel)
        {
            if (item.held != null && item.held.GetHeldItem() != item) return false;
            if (pointer != null)
            {
                var inHand = pointer.GetHeldItem();
                if (inHand != null && inHand != item) return false;
                if (item.held != null && item.held != pointer) return false;
            }
            return panel || item.held != null || (pointer != null && pointer.GetPointedAtItem() == item);
        }

        private bool IsCurrentShelfClick(ShelfClick click)
        {
            var msg = click.Request;
            var item = click.Item;
            return ShelfClickInTime(click) &&
                State == DedicatedClientState.Playing && IsConnected && _authority.HasBubbleAssignment &&
                _authority.ActiveBubbleId == msg.ShelfBubble && _authority.ActiveBubbleEpoch == msg.ShelfEpoch &&
                _authority.LeaderNetId == msg.ShelfLeader && item != null && !item.sold &&
                ReferenceEquals(item.held, click.Held) && ReferenceEquals(BuyItemUI.instance?.activeItem, click.ActivePanelItem) &&
                ReferenceEquals(ShelfPointer.GetValue(item), click.Pointer) &&
                (click.Pointer == null || ReferenceEquals(click.Pointer.GetHeldItem(), click.InHand)) &&
                (!click.Panel || AtBuyPanel(click.Keeper, item)) && SafeHand(item, click.Pointer, click.Panel);
        }

        private void FinishShelf(ShelfClick click)
        {
            // Native Sell removes and registers the object before debit. If it
            // threw mid-sale, leave this ambiguous slot held to expiry.
            if (click.Claimed && !click.Paid && (click.Item == null || click.Item.sold ||
                click.Keeper == null || !(KeeperShop.GetValue(click.Keeper) is ShopArea area) ||
                area.itemsForSale?.Contains(click.Item) != true)) return;
            click.Request.Kind = click.Paid ? ShopKind.ConfirmShelf : ShopKind.ReleaseShelf;
            Send(click.Request);
        }

        // Both R and a panel click validate the original panel selection on reply. Only
        // defer third-party auto-close until that validation. Manual cancellation still
        // works, and a submitted purchase is already protected by the persistent journal.
        // A reply that is too late to buy must not hold the panel open either.
        internal bool AwaitingShelfSelection(ShipItem selected) => selected != null &&
            (ReferenceEquals(_pendingShelf?.ActivePanelItem, selected) && ShelfClickInTime(_pendingShelf) ||
             ReferenceEquals(_approvedShelf?.ActivePanelItem, selected) ||
             ReferenceEquals(_nativeShelfQuote?.PanelItem, selected) &&
                Time.realtimeSinceStartup < _nativeShelfQuote.ExpiresAt);

        private static bool ShelfClickInTime(ShelfClick click) =>
            Stopwatch.GetTimestamp() - click.Start < 3L * Stopwatch.Frequency;

        internal void CancelShelfPanel()
        {
            // A reopened panel can have the same item, keeper and price. Retire the
            // old quote on close, before a reply can mistake it for a new click.
            // Never clear a submitted purchase or a separate R-key request here.
            if (_nativeShelfQuote?.Panel == true) _nativeShelfQuote = null;
            if (_pendingShelf?.Panel == true) CancelPendingShelf();
        }

        private void CancelPendingShelf()
        {
            var click = _pendingShelf;
            _pendingShelf = null;
            if (click != null) FinishShelf(click);
        }

        internal void MarkShelfPaid(ShipItem item)
        {
            if (_approvedShelf?.Claimed == true && ReferenceEquals(_approvedShelf.Item, item))
                _approvedShelf.Paid = true;
        }

        private void ReceiveShelfGrant(ShopResultMsg result)
        {
            var click = _pendingShelf;
            if (click == null || result.Kind != ShopKind.ReserveShelf || result.InstanceId != click.Request.InstanceId) return;
            _pendingShelf = null;
            if (!result.Ok)
            {
                NotificationUi.instance?.ShowNotification(result.Reason == ShopFailReason.ItemNotFound
                    ? "This shelf is reserved or out of stock." : "Move closer to the merchant and try again.");
                return;
            }
            try
            {
                if (!IsCurrentShelfClick(click) || !CanBuyShelf(click.Keeper, click.Item, out var slot, out _) ||
                    slot != click.Request.KeeperIndex || click.Price != click.Keeper.GetLocalPrice(click.Item))
                {
                    NotificationUi.instance?.ShowNotification("Shop selection or price changed. Try again.");
                    return;
                }
                _approvedShelf = click;
                click.Keeper.TryToSellItem(click.Item);
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[Shop] Reserved purchase: " + ex.Message); }
            finally
            {
                _approvedShelf = null;
                FinishShelf(click);
                if (click.Paid) WalletSync.Instance?.FlushDedicatedDelta();
            }
        }
    }
}
