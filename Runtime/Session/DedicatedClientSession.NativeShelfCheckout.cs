using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsNativeShelfCheckout { get; private set; }

        private static readonly System.Reflection.FieldInfo ShelfKeeperRegion = AccessTools.Field(typeof(Shopkeeper), "parentRegion");
        internal static bool NativeShelfCheckoutFieldsReady => ShelfFieldsReady && ShelfKeeperRegion != null;

        private const float ShelfQuoteSeconds = 4f;
        private const int ShelfStatusSeconds = 3;
        // First status may be immediate after reconnect. The final scheduled
        // read-only probe must still occur strictly after the server lease.
        private const int ShelfStatusAttempts =
            NativeShelfCheckoutWire.PreparedQuoteLeaseSeconds / ShelfStatusSeconds + 2;

        private sealed class NativeShelfClick
        {
            internal NativeShelfCheckoutWire.Intent Quote;
            internal bool Reconcile;
            internal ShipItem Item;
            internal Shopkeeper Keeper;
            internal GoPointer Pointer, Held;
            internal PickupableItem InHand;
            internal ShipItem PanelItem;
            internal bool Panel;
            internal int Prefab, Currency, Debit;
            internal float ExpiresAt;
        }

        private readonly struct NativeShelfCooldown
        {
            internal readonly uint Revision;
            internal readonly float Deadline;
            internal NativeShelfCooldown(uint revision, float deadline) { Revision = revision; Deadline = deadline; }
        }

        private NativeShelfClick _nativeShelfQuote, _nativeShelfPurchasedPanel;
        private NativeShelfPurchaseJournal.Pending _nativeShelfPending;
        private string _nativeShelfJournalPath;
        private bool _nativeShelfJournalRead, _nativeShelfJournalCorrupt;
        private float _nativeShelfNextStatus, _lastNativeShelfCooldown;
        private int _nativeShelfStatusChecks;
        private readonly Dictionary<ushort, NativeShelfCooldown> _nativeShelfCooldowns =
            new Dictionary<ushort, NativeShelfCooldown>();

        private bool NativeShelfCheckoutLive => SupportsNativeShelfCheckout && _joinCommitted &&
            State == DedicatedClientState.Playing && IsConnected && GameState.playing && !GameState.currentlyLoading;

        private void ResetNativeShelfCheckout()
        {
            SupportsNativeShelfCheckout = false;
            _nativeShelfQuote = _nativeShelfPurchasedPanel = null;
            _nativeShelfPending = default;
            _embeddedShelfMutation = default;
            _nativeShelfJournalPath = null;
            _nativeShelfJournalRead = _nativeShelfJournalCorrupt = false;
            _nativeShelfNextStatus = _lastNativeShelfCooldown = 0f;
            _nativeShelfStatusChecks = 0;
            _nativeShelfCooldowns.Clear();
        }

        internal void RequestNativeShelfCheckout(Shopkeeper keeper, ShipItem item)
        {
            // Starting a request requires local gameplay, but revalidating a matching
            // authenticated quote runs under RemoteApply and only reads the selection.
            if (InteractionContext.Suppressed) return;
            if (!TryReadNativeShelfTerms(keeper, item, out ushort site, out int prefab, out int currency, out int debit))
            {
                ShelfNotice("This shelf is not available for server checkout.");
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (_nativeShelfQuote != null && now < _nativeShelfQuote.ExpiresAt)
            {
                ShelfNotice("Waiting for the server's shelf quote.");
                return;
            }

            if (!ReadNativeShelfJournal())
            {
                ShelfNotice("Cannot check the previous shelf purchase. No new charge was sent.");
                return;
            }

            // After uncertain delivery, a fresh quote at the very same revision
            // can prove that this slot did not commit. The user must click again
            // after reconciliation; this click can never buy twice.
            if (_nativeShelfPending.Valid && _nativeShelfPending.Site != site)
            {
                ShelfNotice("Check the previous shelf purchase before buying another item.");
                return;
            }

            bool panel = AtBuyPanel(keeper, item);
            var pointer = ShelfPointer.GetValue(item) as GoPointer;
            if (!SafeHand(item, pointer, panel)) return;
            var quote = new NativeShelfCheckoutWire.Intent(Guid.NewGuid(), site, _authority.ActiveBubbleId,
                _authority.ActiveBubbleEpoch, NativeShelfCheckoutWire.QuoteRevision);
            if (!SendMarketEnvelope(NativeShelfCheckoutWire.EncodeIntent(quote)))
            {
                ShelfNotice("Could not request a shelf quote. Nothing was charged.");
                return;
            }

            _nativeShelfQuote = new NativeShelfClick
            {
                Quote = quote, Reconcile = _nativeShelfPending.Valid, Keeper = keeper, Item = item,
                Pointer = pointer, Held = item.held, InHand = pointer != null ? pointer.GetHeldItem() : null,
                Panel = panel, PanelItem = BuyItemUI.instance?.activeItem, Prefab = prefab, Currency = currency,
                Debit = debit, ExpiresAt = now + ShelfQuoteSeconds,
            };
        }

        private bool TryReadNativeShelfTerms(Shopkeeper keeper, ShipItem item, out ushort site, out int prefab,
            out int currency, out int debit)
        {
            site = 0;
            prefab = currency = debit = 0;
            if (!NativeShelfCheckoutLive || HoldsNativeRescueWallet || !_authority.HasBubbleAssignment ||
                !CoordSpace.Ready || !ShopPatches.NativeShelfCheckoutReady ||
                !TryReadNativeShelfBody(keeper, item, out var body, out site))
                return false;
            prefab = body.Prefab;
            currency = (int)body.Region.portRegion;
            debit = keeper.GetLocalPrice(item);
            return NativeShelfCheckoutWire.ValidTerms(prefab, currency, debit);
        }

        private readonly struct NativeShelfBody
        {
            internal readonly ushort Site;
            internal readonly int Prefab;
            internal readonly ShopArea Area;
            internal readonly Region Region;
            internal readonly ShopItemSpawner Spawner;
            internal readonly Vector3 Anchor, SpawnerAnchor;

            internal NativeShelfBody(ushort site, int prefab, ShopArea area, Region region, ShopItemSpawner spawner,
                Vector3 anchor, Vector3 spawnerAnchor)
            {
                Site = site; Prefab = prefab; Area = area; Region = region; Spawner = spawner;
                Anchor = anchor; SpawnerAnchor = spawnerAnchor;
            }
        }

        // Shared physical read. Keep legacy authorization, price and quote
        // logic in its original caller; the diagnostic cannot run any of it.
        private static bool TryReadNativeShelfBody(Shopkeeper keeper, ShipItem item, out NativeShelfBody body, out ushort site)
        {
            body = default;
            site = 0;
            if (keeper == null || item == null || item.sold ||
                !item.gameObject.activeInHierarchy || !keeper.gameObject.activeInHierarchy ||
                !(KeeperShop.GetValue(keeper) is ShopArea area) || area.itemsForSale?.Contains(item) != true ||
                !(ShelfKeeperRegion.GetValue(keeper) is Region region) || item.transform.parent == null ||
                !(item.transform.parent.GetComponent<ShopItemSpawner>() is ShopItemSpawner spawner) ||
                !ShopSync.ShelfPlace(item, out var anchor))
                return false;
            var spawnerAnchor = CoordSpace.LocalToReal(spawner.transform.position);
            if (!NativeShelfGeometry.Same(anchor, spawnerAnchor)) return false;
            var save = item.GetComponent<SaveablePrefab>();
            if (save == null || !VanillaShelfSites.Resolve(save.prefabIndex, anchor, out site, out _) ||
                !VanillaShelfSites.IsNativeCheckoutSite(site) || ItemSync.Instance?.CanAuthorSharedPrefab(save.prefabIndex) != true)
                return false;
            body = new NativeShelfBody(site, save.prefabIndex, area, region, spawner, anchor, spawnerAnchor);
            return true;
        }

        private bool IsCurrentNativeShelfClick(NativeShelfClick click)
        {
            return Time.realtimeSinceStartup < click.ExpiresAt &&
                _authority.ActiveBubbleId == click.Quote.Bubble && _authority.ActiveBubbleEpoch == click.Quote.Epoch &&
                TryReadNativeShelfTerms(click.Keeper, click.Item, out var site, out var prefab, out var currency, out var debit) &&
                site == click.Quote.Site && prefab == click.Prefab && currency == click.Currency && debit == click.Debit &&
                ReferenceEquals(click.Item.held, click.Held) &&
                ReferenceEquals(BuyItemUI.instance?.activeItem, click.PanelItem) &&
                ReferenceEquals(ShelfPointer.GetValue(click.Item), click.Pointer) &&
                (click.Pointer == null || ReferenceEquals(click.Pointer.GetHeldItem(), click.InHand)) &&
                (!click.Panel || AtBuyPanel(click.Keeper, click.Item)) &&
                SafeHand(click.Item, click.Pointer, click.Panel);
        }

        private bool HandleNativeShelfCheckoutPacket(INetMessage msg, byte channel, DeliveryMethod delivery)
        {
            if (!(msg is WorldAdminEnvelopeMsg env)) return false;
            bool stock = env.SubType == (ushort)WorldAdminSubType.NativeShelfCheckoutStockV1;
            if (!stock && env.SubType != (ushort)WorldAdminSubType.NativeShelfCheckoutResultV1) return false;
            // Caller verified the current server peer. Stock may arrive during the sealed baseline.
            if (!SupportsNativeShelfCheckout || string.IsNullOrEmpty(WorldId) ||
                channel != PeerExt.MarketChannel || delivery != DeliveryMethod.ReliableOrdered)
                return true;
            if (stock)
            {
                if (NativeShelfCheckoutWire.TryStock(env, out var update)) ProjectNativeShelfStock(update);
            }
            else if (NativeShelfCheckoutLive && NativeShelfCheckoutWire.TryResult(env, out var receipt))
                ReceiveNativeShelfCheckout(receipt);
            return true;
        }

        private void ReceiveNativeShelfCheckout(OperationReceiptMsg receipt)
        {
            var click = _nativeShelfQuote;
            if (click != null && receipt.ClientRequestGuid == click.Quote.Id)
            {
                _nativeShelfQuote = null;
                if (receipt.OperationId == 0 && receipt.Status == (byte)OperationReceiptStatus.Applied &&
                    NativeShelfCheckoutWire.TryProjection(receipt.ResultPayload, out var quote) &&
                    quote.Site == click.Quote.Site && quote.PrefabIndex == click.Prefab && quote.ItemId == 0 &&
                    IsCurrentNativeShelfClick(click))
                {
                    if (click.Reconcile)
                    {
                        if (_nativeShelfPending.Valid && _nativeShelfPending.Site == quote.Site &&
                            _nativeShelfPending.Revision == quote.Revision && RetireNativeShelfPending())
                            ShelfNotice("The previous purchase did not go through. Click Buy again.");
                        else
                            ShelfNotice("Previous purchase not confirmed. No new charge was sent.");
                        return;
                    }

                    // The fresh stock sample precedes the quote on the same
                    // channel. Do not start a financial request while it is cooling.
                    if (_nativeShelfCooldowns.TryGetValue(quote.Site, out var stock) &&
                        (stock.Revision > quote.Revision ||
                         stock.Revision == quote.Revision && Time.realtimeSinceStartup < stock.Deadline))
                    {
                        ShelfNotice("This shelf is still replenishing. Nothing was charged.");
                        return;
                    }

                    if (quote.Currency != click.Currency || quote.Debit != click.Debit)
                    {
                        ShelfNotice("The server quote differs from the displayed price. Nothing was charged.");
                        return;
                    }
                    CommitNativeShelfQuote(click, quote);
                    return;
                }
                ShelfNotice("The shelf is out of stock or the selection changed. No new charge was sent.");
                return;
            }

            if (!_nativeShelfPending.Valid || receipt.ClientRequestGuid != _nativeShelfPending.Id) return;
            if (NativeShelfCheckoutWire.IsArchivedStatus(receipt, _nativeShelfPending.Id, _nativeShelfPending.Site))
            {
                Telemetry.CompleteOperation(receipt.ClientRequestGuid, ClientOperationOutcome.UnknownOrArchived);
                ObserveEmbeddedMutationSettled(ref _embeddedShelfMutation, receipt.ClientRequestGuid);
                if (RetireNativeShelfPending(archiveUnknown: true))
                    ShelfNotice("The old purchase can no longer go through, but its result is unknown. Check your wallet before buying again.");
                return;
            }
            if (receipt.Status == (byte)OperationReceiptStatus.Rejected && receipt.OperationId == 0)
            {
                Telemetry.CompleteOperation(receipt.ClientRequestGuid, ClientOperationOutcome.Rejected);
                ObserveEmbeddedMutationSettled(ref _embeddedShelfMutation, receipt.ClientRequestGuid);
                if (RetireNativeShelfPending())
                    ShelfNotice("The server declined this purchase. Check your balance and the shelf.");
                return;
            }
            if ((receipt.Status != (byte)OperationReceiptStatus.Applied && receipt.Status != (byte)OperationReceiptStatus.DuplicateCached) ||
                receipt.OperationId == 0 || !NativeShelfCheckoutWire.TryProjection(receipt.ResultPayload, out var bought) ||
                !_nativeShelfPending.Matches(bought))
                return; // still unknown: never resubmit a purchase from a reconciliation ticket

            // WalletState, item spawn and current stock each arrive through
            // authoritative server streams. A historical receipt is UI-only.
            Telemetry.CompleteOperation(receipt.ClientRequestGuid, receipt.Status);
            var boughtClick = _nativeShelfPurchasedPanel;
            ObserveEmbeddedMutationSettled(ref _embeddedShelfMutation, receipt.ClientRequestGuid);
            if (!RetireNativeShelfPending()) return; // do not repeat purchase feedback while a journal is unreadable
            if (boughtClick != null)
            {
                var panel = BuyItemUI.instance;
                if (panel != null && boughtClick.Panel && AtBuyPanel(boughtClick.Keeper, boughtClick.Item))
                    panel.DeactivateUI();
                var sound = UISoundPlayer.instance;
                if (sound != null) sound.PlayGoldSound();
                var money = MoneyNotification.instance;
                if (money != null) money.PlayNotif(-bought.Debit, bought.Currency);
                ShelfNotice("Purchase confirmed. Pick up your item by the shelf.");
            }
            else
                ShelfNotice("The server confirmed your earlier shelf purchase.");
        }

        private void CommitNativeShelfQuote(NativeShelfClick click, NativeShelfCheckoutWire.Projection quote)
        {
            var request = new NativeShelfCheckoutWire.Intent(click.Quote.Id, quote.Site, click.Quote.Bubble,
                click.Quote.Epoch, quote.Revision);
            try
            {
                using var handle = NativeShelfPurchaseJournal.Lock(_nativeShelfJournalPath);
                var existing = NativeShelfPurchaseJournal.Read(_nativeShelfJournalPath);
                if (existing.Valid)
                {
                    _nativeShelfPending = existing;
                    _nativeShelfStatusChecks = 0;
                    _nativeShelfNextStatus = Time.realtimeSinceStartup;
                    ShelfNotice("Checking an earlier shelf purchase. No new charge was sent.");
                    return;
                }

                var pending = new NativeShelfPurchaseJournal.Pending(request.Id, request.Site, request.ExpectedRevision,
                    click.Prefab, click.Currency, click.Debit);
                NativeShelfPurchaseJournal.WriteNew(_nativeShelfJournalPath, pending);
                _nativeShelfPending = pending;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Shelf] Could not record checkout ticket: " + e.Message);
                ShelfNotice("Could not record this purchase safely. Nothing was charged.");
                return;
            }

            _nativeShelfPurchasedPanel = click;
            _nativeShelfStatusChecks = 0;
            _nativeShelfNextStatus = Time.realtimeSinceStartup + ShelfStatusSeconds;
            // Existing local wallet deltas precede checkout on the same ordered channel.
            WalletSync.Instance?.FlushDedicatedDelta();
            if (SendMarketEnvelope(NativeShelfCheckoutWire.EncodeIntent(request)))
            {
                Telemetry.BeginOperation(request.Id);
                ObserveEmbeddedMutationQueued(ref _embeddedShelfMutation, request.Id);
            }
            else if (RetireNativeShelfPending())
                ShelfNotice("Shop connection closed before sending the purchase. Nothing was charged.");
        }

        private bool ReadNativeShelfJournal()
        {
            if (_nativeShelfJournalRead) return true;
            if (_nativeShelfJournalCorrupt) return false;
            if (!Guid.TryParse(WorldId, out Guid world) || world == Guid.Empty || WorldEpoch == 0 || PlayerId == Guid.Empty)
                return false;
            try
            {
                string key = ResolveIdentityKeyPath(out _);
                _nativeShelfJournalPath = Path.Combine(Path.GetDirectoryName(key),
                    "shelf-" + world.ToString("N") + "-" + WorldEpoch.ToString(CultureInfo.InvariantCulture) + "-" +
                    PlayerId.ToString("N") + ".bin");
                using (NativeShelfPurchaseJournal.Lock(_nativeShelfJournalPath))
                    _nativeShelfPending = NativeShelfPurchaseJournal.Read(_nativeShelfJournalPath);
                _nativeShelfJournalRead = true;
                return true;
            }
            catch (Exception e)
            {
                // Invalid content is not a missing file. Stop rereading or
                // logging it every tick; reconnect allows a repaired ticket.
                if (e is InvalidDataException) _nativeShelfJournalCorrupt = true;
                Plugin.Logger?.LogWarning("[Shelf] Could not read checkout ticket: " + e.Message);
                return false;
            }
        }

        private bool RetireNativeShelfPending(bool archiveUnknown = false)
        {
            try
            {
                using var handle = NativeShelfPurchaseJournal.Lock(_nativeShelfJournalPath);
                var onDisk = NativeShelfPurchaseJournal.Read(_nativeShelfJournalPath);
                bool sameTicket = _nativeShelfPending.SameTicket(onDisk);
                if (sameTicket)
                {
                    if (archiveUnknown) NativeShelfPurchaseJournal.ArchiveUnknown(_nativeShelfJournalPath, onDisk);
                    else File.Delete(_nativeShelfJournalPath);
                }
                _nativeShelfPending = sameTicket ? default : onDisk;
                _nativeShelfPurchasedPanel = null;
                _nativeShelfNextStatus = Time.realtimeSinceStartup;
                _nativeShelfStatusChecks = 0;
                return sameTicket;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Shelf] Could not retire checkout ticket: " + e.Message);
                return false;
            }
        }

        private void TickNativeShelfCheckout()
        {
            if (!NativeShelfCheckoutLive) return;
            float now = Time.realtimeSinceStartup;
            if (_nativeShelfQuote != null && now >= _nativeShelfQuote.ExpiresAt)
            {
                _nativeShelfQuote = null;
                ShelfNotice("No shelf quote arrived. No new charge was sent.");
            }
            if (now < _nativeShelfNextStatus) return;
            if (!ReadNativeShelfJournal())
            {
                _nativeShelfNextStatus = now + ShelfStatusSeconds;
                return;
            }
            if (!_nativeShelfPending.Valid || _nativeShelfStatusChecks > ShelfStatusAttempts) return;
            if (++_nativeShelfStatusChecks > ShelfStatusAttempts)
            {
                ShelfNotice("Purchase status not available yet. Rejoin to check, or ask for a quote at the same shelf.");
                return;
            }

            _nativeShelfNextStatus = now + ShelfStatusSeconds;
            // Status is read-only and intentionally unscoped by bubble/leader.
            var status = new NativeShelfCheckoutWire.Intent(_nativeShelfPending.Id, _nativeShelfPending.Site,
                0, 0, NativeShelfCheckoutWire.StatusRevision);
            SendMarketEnvelope(NativeShelfCheckoutWire.EncodeIntent(status));
        }

        private void ProjectNativeShelfStock(NativeShelfCheckoutWire.Stock stock)
        {
            if (!VanillaShelfSites.IsNativeCheckoutSite(stock.Site)) return;
            float now = Time.realtimeSinceStartup;
            // Use the time at the server's own stock observation, then move
            // the remaining duration onto this process's monotonic clock.
            if (stock.ServerUnixMs <= 0) return;
            long left = stock.RestockUnixMs > stock.ServerUnixMs
                ? Math.Min(ShopTakenMsg.RespawnMs, stock.RestockUnixMs - stock.ServerUnixMs)
                : 0L;
            float deadline = now + left / 1000f;
            if (_nativeShelfCooldowns.TryGetValue(stock.Site, out var prior))
            {
                if (prior.Revision > stock.Revision) return;
                if (prior.Revision == stock.Revision) deadline = Math.Min(deadline, prior.Deadline);
            }
            _nativeShelfCooldowns[stock.Site] = new NativeShelfCooldown(stock.Revision, deadline);
            if (deadline > _lastNativeShelfCooldown) _lastNativeShelfCooldown = deadline;
        }

        internal bool HasNativeShelfCooldown => NativeShelfCheckoutLive &&
            Time.realtimeSinceStartup < _lastNativeShelfCooldown;

        internal bool NativeShelfIsCooling(int prefab, Vector3 anchor)
        {
            return VanillaShelfSites.Resolve(prefab, anchor, out ushort site, out _) &&
                _nativeShelfCooldowns.TryGetValue(site, out var stock) && Time.realtimeSinceStartup < stock.Deadline;
        }

        private static void ShelfNotice(string message)
        {
            if (NotificationUi.instance != null) NotificationUi.instance.ShowNotification(message);
            else CoopBehaviour.Instance?.ShowToast(message);
        }
    }
}
