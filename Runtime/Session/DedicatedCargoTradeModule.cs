using System;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed class DedicatedCargoTradeModule : DedicatedSyncModuleBase
    {
        private readonly DedicatedClientSession _session;
        private CargoTradeIntent _intent;
        private readonly CargoReceiptRetry _receiptRetry = new CargoReceiptRetry();
        private Guid _intentScope, _intentPlayer;
        private int _intentSlot;
        private float _nextOpen, _nextStatus;
        private int _notFound;
        private bool _statusRequested;
        private CargoTradeQuoteRequestMsg _input;
        private CargoTradeQuoteMsg _quote;
        private EconomyUI _ui;
        private ShipItemCrate _pledge;
        private bool _modifierReleased;
        internal static bool PayoffModifier => Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
        private bool _buy, _economyOverhaul, _betterTradeBook;
        private int _quantity = 1;
        private int _shownCost;
        private float _expires;
        private readonly CargoMarketView _book = new CargoMarketView();
        private float _nextQuery;
        private int _selectedGood;

        public override string ModuleId => "core.cargo_trade";

        internal DedicatedCargoTradeModule(DedicatedClientSession session) => _session = session;

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            // Only direct Dedicated packets go through this router. Relayed peer game
            // messages are dispatched separately and cannot complete a cargo intent.
            router.Register(MsgType.MarketSnapshot, (msg, peer) =>
            {
                if (_session.SupportsCargoPriceGrid && _session.IsServerPeer(peer) && !_session.ReceivingUnreliable &&
                    Connected && _book.Apply((MarketSnapshotMsg)msg) && _economyOverhaul &&
                    _quote != null && _book.Port == _input?.PortId && _book.Revision > _quote.PortRevision)
                    ClearQuote();
            });
            router.Register(MsgType.CargoTradeQuote, (msg, peer) =>
            {
                if (_session.IsServerPeer(peer) && !_session.ReceivingUnreliable)
                    ReceiveQuote((CargoTradeQuoteMsg)msg);
            });
            router.Register(MsgType.CargoTradeReceipt, (msg, peer) =>
            {
                if (_session.IsServerPeer(peer) && !_session.ReceivingUnreliable)
                    ReceiveReceipt((CargoTradeReceiptMsg)msg);
            });
        }

        private bool Connected => (_session.SupportsAuthoritativeCargoTrade || _session.SupportsVanillaWarehouseCheckout) &&
            _session.IsConnected &&
            _session.State == DedicatedClientState.Playing && GameState.playing && !GameState.currentlyLoading;

        private static bool CanTradeNow()
        {
            var coop = CoopBehaviour.Instance;
            return coop != null && !coop.WorldGameplayPaused && coop.Items != null && coop.Items.BaselineReady;
        }

        private bool EnsureIntent()
        {
            if (!Connected) return false;
            Guid scope = TradeWorldIdentity.DeriveDedicated(_session.WorldId, _session.WorldEpoch);
            Guid player = _session.PlayerId;
            int slot = LocalInstanceSlot.CurrentSlot;
            if (scope == Guid.Empty || player == Guid.Empty) return false;
            if (_intent != null && _intentScope == scope && _intentSlot == slot && _intentPlayer == player) return true;
            if (Time.unscaledTime < _nextOpen) return false;
            try
            {
                _intent = CargoTradeIntent.Open(Application.persistentDataPath, slot, scope, player, _session.WorldEpoch);
                _intentScope = scope;
                _intentSlot = slot;
                _intentPlayer = player;
                _nextStatus = 0f;
                _statusRequested = false;
                _notFound = 0;
                return true;
            }
            catch (Exception e)
            {
                _nextOpen = Time.unscaledTime + 3f;
                Plugin.Logger?.LogWarning("[Cargo trade] Cannot load local trade intent: " + e.Message);
                return false;
            }
        }

        internal void Select(EconomyUI ui, bool buy, bool economyOverhaul = false, bool borrow = false, int quantity = 1, bool betterTradeBook = false)
        {
            if (!CanTradeNow() || !EnsureIntent())
            {
                AuthoritativeCargoTradePatches.Notify("Server trading isn't ready.");
                return;
            }
            if (_intent.Pending)
            {
                AuthoritativeCargoTradePatches.Notify("Checking the previous cargo trade with the server.");
                return;
            }
            int requestedQuantity = quantity > 0 ? quantity : 1;
            if (buy && requestedQuantity > 1 && (economyOverhaul || betterTradeBook))
            {
                ClearQuote(); AuthoritativeCargoTradePatches.Notify(CargoTxWire.BulkPlacementRefusal); return;
            }
            if (!ReadSelection(ui, buy, economyOverhaul, betterTradeBook, requestedQuantity, out var input, out int price, out string error))
            {
                ClearQuote();
                AuthoritativeCargoTradePatches.Notify(error);
                return;
            }

            if (_input?.IsStandalonePayoff == true) ClearQuote();
            input.Borrow = borrow;
            float now = Time.unscaledTime;
            if (now < _expires && _ui == ui && _selectedGood == ui.currentSelectedGood && _buy == buy && _economyOverhaul == economyOverhaul && _betterTradeBook == betterTradeBook && SameSelection(input, _input))
            {
                if (_quote != null) Commit();
                return;
            }
            input.RequestId = Guid.NewGuid();
            _selectedGood = ui.currentSelectedGood;
            _input = input;
            _quote = null;
            _ui = ui;
            _buy = buy;
            _economyOverhaul = economyOverhaul;
            _betterTradeBook = betterTradeBook;
            _quantity = requestedQuantity;
            _shownCost = price;
            _expires = now + 8f;
            _session.Send(input, DeliveryMethod.ReliableOrdered);
        }

        // A separate physical action, never an empty sale or a trade-book
        // confirmation. Holding the unseal key cannot accept the resulting quote.
        internal void SelectPayoff(ShipItemCrate crate)
        {
            if (!_session.SupportsCreditPayoff || !CanTradeNow() || !EnsureIntent() || _intent.Pending)
            {
                AuthoritativeCargoTradePatches.Notify("Waiting for server trading or a previous receipt.");
                return;
            }
            int id = crate != null ? crate.GetComponent<SaveablePrefab>()?.instanceId ?? 0 : 0;
            if (id <= 0) { ClearQuote(); return; }
            if (_pledge == crate && _input?.PayoffItemId == (uint)id && Time.unscaledTime < _expires)
            {
                if (_quote != null && _modifierReleased && PayoffStillValid()) Commit();
                return;
            }
            ClearQuote();
            _pledge = crate;
            _input = new CargoTradeQuoteRequestMsg { RequestId = Guid.NewGuid(), PortId = -1,
                Currency = byte.MaxValue, PayoffItemId = (uint)id };
            _expires = Time.unscaledTime + 8f;
            _session.Send(_input, DeliveryMethod.ReliableOrdered);
        }

        private bool PayoffStillValid() => _session.SupportsCreditPayoff && Connected && CanTradeNow() &&
            _pledge != null && _pledge.GetComponent<SaveablePrefab>()?.instanceId == (int)_input.PayoffItemId &&
            FinancedCargoSync.Instance?.Blocks(_pledge) == true;

        private bool ReadSelection(EconomyUI ui, bool buy, bool eo, bool betterTradeBook, int quantity,
            out CargoTradeQuoteRequestMsg request, out int price, out string error)
        {
            if (eo) return EconomyOverhaulCompat.ReadCargoPilotSelection(ui, buy, out request, out price, out error, quantity);
            if (betterTradeBook)
            {
                request = null; price = 0; error = "Select the local warehouse for server trading.";
                // A closed/destroyed third-party book can disappear between the quote
                // request and reply. It must not confirm or throw on the network callback.
                try
                {
                    if (ui == null || BetterTradeBookCompat.Book == null ||
                        !AuthoritativeModTradeBook.CanQuoteWarehouse(buy, BetterTradeBookCompat.Book.IsCartSelected(ui), quantity)) return false;
                }
                catch (Exception ex) { Plugin.Logger?.LogWarning("[Cargo trade] Could not read the delivery mode: " + ex.Message); return false; }
            }
            return AuthoritativeCargoTradePatches.TryRead(ui, buy, out request, out price, out error,
                readDisplayedPrice: !betterTradeBook, quantity: quantity, liveWarehouse: _session.SupportsVanillaWarehouseCheckout);
        }

        private static bool SameSelection(CargoTradeQuoteRequestMsg a, CargoTradeQuoteRequestMsg b) =>
            b != null && a.PortId == b.PortId && a.Currency == b.Currency && a.Borrow == b.Borrow &&
            a.Buys.SequenceEqual(b.Buys) && a.Sales.SequenceEqual(b.Sales);

        private void ReceiveQuote(CargoTradeQuoteMsg msg)
        {
            if (!EnsureIntent() || _intent.Pending || _input == null || _input.RequestId != msg.RequestId ||
                Time.unscaledTime >= _expires) return;
            if (_input.IsStandalonePayoff)
            {
                if (msg.Code != CargoTxCode.Ok || msg.QuoteId == Guid.Empty || msg.NetCost <= 0 || !PayoffStillValid())
                {
                    ClearQuote();
                    AuthoritativeCargoTradePatches.Notify("Repayment unavailable. " + msg.Detail);
                    return;
                }
                _quote = msg;
                _expires = Time.unscaledTime + 8f;
                _modifierReleased = !PayoffModifier;
                AuthoritativeCargoTradePatches.Notify("Repay " + msg.NetCost + " local coins? " + msg.Detail +
                    " Release Shift, then Shift + Unseal the same crate again within 8 seconds.");
                return;
            }
            if (msg.Code != CargoTxCode.Ok || msg.QuoteId == Guid.Empty ||
                (_buy ? msg.NetCost < 0 : msg.NetCost > 0 && !_session.SupportsAtomicCargoCredit))
            {
                ClearQuote();
                AuthoritativeCargoTradePatches.Notify("Trade unavailable: " + msg.Detail);
                return;
            }
            // No background confirmations after closing the book or changing selection.
            if (!CanTradeNow() || !ReadSelection(_ui, _buy, _economyOverhaul, _betterTradeBook, _quantity, out var current, out var price, out _))
            {
                ClearQuote();
                return;
            }
            current.Borrow = _input.Borrow;
            if (!SameSelection(current, _input)) { ClearQuote(); return; }
            if (_economyOverhaul && (_ui.currentSelectedGood != _selectedGood ||
                (_book.Port == _input.PortId && msg.PortRevision < _book.Revision)))
            {
                ClearQuote();
                return;
            }
            _quote = msg;
            _expires = Time.unscaledTime + 8f;
            // EO's visible book price and its internal trade batch can differ;
            // require explicit acknowledgement of the exact pilot server amount.
            if (!_economyOverhaul && !_betterTradeBook && msg.NetCost == _shownCost && msg.NetCost == price) Commit();
            else AuthoritativeCargoTradePatches.Notify(
                (msg.NetCost >= 0 ? "Pay " : "Receive ") + Math.Abs((long)msg.NetCost) +
                (_session.SupportsVanillaWarehouseCheckout ? " in the selected currency. " : " local coins. ") +
                (msg.TryMerchandiseTotal(out int gross) ? "Goods: " + gross + ". " : "") +
                (string.IsNullOrEmpty(msg.Detail) ? "" : msg.Detail + " ") + "Press the same trade button again to confirm.");
        }

        private void Commit()
        {
            if (_quote == null || _input == null || _intent == null) return;
            var quote = _quote;
            var presentation = CaptureReceiptTerms(quote);
            ClearQuote();
            try
            {
                if (!_intent.Record(quote.RequestId, quote.QuoteId, quote.NetCost, presentation)) return;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Cargo trade] Cannot save the local intent: " + e.Message);
                AuthoritativeCargoTradePatches.Notify("Could not save your trade confirmation. Nothing was sent.");
                return;
            }
            _notFound = 0;
            _statusRequested = false;
            _nextStatus = Time.unscaledTime + 3f;
            _session.Send(new CargoTradeCommitMsg
            {
                RequestId = quote.RequestId,
                QuoteId = quote.QuoteId,
                WorldEpoch = _session.WorldEpoch,
            }, DeliveryMethod.ReliableOrdered);
        }

        private void ReceiveReceipt(CargoTradeReceiptMsg msg)
        {
            if (!EnsureIntent() || !_intent.Pending || msg.RequestId != _intent.RequestId ||
                msg.WorldEpoch != _session.WorldEpoch) return;
            if (msg.Code == CargoTxCode.Busy || msg.Code == CargoTxCode.Disabled)
            {
                _notFound = 0;
                return; // still unresolved, never convert a temporary reply into a retry
            }
            if (msg.Code == CargoTxCode.NotFound)
            {
                if (!_statusRequested) return;
                _statusRequested = false;
                if (++_notFound < 2) return;
            }
            _statusRequested = false;
            var terms = _intent.Presentation;
            bool first = false, unsaved = _intent.LostPresentation;
            try
            {
                if (msg.Code == CargoTxCode.Ok)
                {
                    if (!_intent.FinishConfirmed(msg.RequestId, msg.OperationId, msg.NetCost, msg.GrantedIds, msg.SoldIds,
                        !string.IsNullOrEmpty(msg.Detail), t => TryProjectReceipt(msg, t, out first, out unsaved))) return;
                }
                else if (!_intent.Resolve(msg.RequestId)) return;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Cargo trade] Cannot close the local intent: " + e.Message);
                return;
            }
            _nextQuery = 0f;
            if (first && _session.SupportsVanillaWarehouseCheckout) ShowWarehouseFeedback(msg, terms);
            // A receipt confirms the outcome only. Normal server wallet, market and item
            // snapshots project all state, including after reconnect. Never run the vanilla action.
            AuthoritativeCargoTradePatches.Notify(msg.Code == CargoTxCode.Ok
                ? ConfirmedTradeNotice(msg, terms != null, unsaved) +
                    (terms?.Financed == true && !unsaved ? " Goods: " + terms.MerchandiseTotal + "; principal: " + terms.PrincipalTotal +
                        (terms.Quantity > 0 ? "; interest due: " : "; interest repaid: ") + terms.InterestTotal + "." : "")
                : msg.Code == CargoTxCode.NotFound ? "No completed trade was found. Request a fresh quote if needed."
                : "Trade not completed: " + msg.Detail);
            if (EconomyUI.instance != null && EconomyUI.instance.uiActive)
                EconomyUI.instance.RefreshPage();
        }

        internal static string ConfirmedTradeNotice(CargoTradeReceiptMsg msg, bool hadTerms, bool unsaved)
        {
            if (msg.GrantedIds.Length == 0 && msg.SoldIds.Length == 0)
                return "Loan repaid. Your crate is still sealed.";
            if (unsaved) return "Trade confirmed, but the receipt could not be saved or displayed.";
            if (!hadTerms && !string.IsNullOrEmpty(msg.Detail))
                return "Trade confirmed. No printed receipt: the server did not itemize the cargo price and loan.";
            return hadTerms ? "Trade confirmed by the server." :
                "Trade confirmed. No printed receipt: the original trade details were unavailable.";
        }

        private CargoReceiptTerms CaptureReceiptTerms(CargoTradeQuoteMsg quote)
        {
            if (_input.IsStandalonePayoff || _ui == null) return null;
            try
            {
                var market = AuthoritativeCargoTradePatches.ReadSelectedMarket(_ui);
                if (market == null || _ui.currentSelectedGood != _selectedGood) return null;
                return CargoScribeProjection.Describe(_input, quote, market.GetPortIndex(), market.GetPortName(),
                    GameState.day, _selectedGood);
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Cargo trade] Could not capture native receipt terms: " + e.Message);
                return null; // a missing cosmetic adapter is not authority to change or cancel a trade
            }
        }

        private bool TryProjectReceipt(CargoTradeReceiptMsg msg, CargoReceiptTerms terms, out bool first, out bool unsaved)
        {
            bool added = false;
            bool Store()
            {
                try
                {
                    // Native CloseUI does not clear the selected market. Keeping the original
                    // book's draft works even if the player closed it while awaiting the ACK.
                    int port = -1;
                    try
                    {
                        var market = AuthoritativeCargoTradePatches.ReadSelectedMarket(EconomyUI.instance);
                        if (market != null) port = market.GetPortIndex();
                    }
                    catch (Exception) { /* Stale/unloaded scene: prefer a print at the captured port. */ }
                    int day = GameState.day;
                    return _session.TryProjectTradeReceipt(msg.RequestId, (printed, draft) =>
                        CargoScribeProjection.Apply(printed, draft, terms, msg.NetCost, port, day), out added);
                }
                catch (Exception ex)
                {
                    Plugin.Logger?.LogWarning("[Cargo trade] Could not store the receipt: " + ex.Message);
                    return false;
                }
            }

            bool complete = _receiptRetry.Complete(msg.RequestId, Time.unscaledTime, Store, out unsaved);
            first = added && !unsaved;
            return complete;
        }

        private static void ShowWarehouseFeedback(CargoTradeReceiptMsg msg, CargoReceiptTerms terms)
        {
            try
            {
                if (GameState.day != terms.Day) return; // don't record yesterday's settlement in today's DayLogs
                var item = PrefabsDirectory.instance?.GetGood(terms.Good);
                if (item != null) DayLogs.instance?.dayLogs[terms.Currency].LogTransaction(-msg.NetCost, item);
                var ui = EconomyUI.instance;
                if (ui != null && ui.uiActive && AuthoritativeCargoTradePatches.ReadSelectedMarket(ui)?.GetPortIndex() == terms.Port)
                    UISoundPlayer.instance?.PlayGoldSound();
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Cargo trade] Could not display feedback: " + ex.Message); }
        }

        private void TickMarketBook()
        {
            var ui = EconomyUI.instance;
            var market = Connected && ui != null && ui.uiActive ? AuthoritativeCargoTradePatches.ReadSelectedMarket(ui) : null;
            int port = market == null ? -1 : market.GetPortIndex();
            if (port < 0) { _book.Close(); return; }
            if (_input != null && (_input.PortId != port || ui.currentSelectedGood != _selectedGood)) ClearQuote();
            float now = Time.unscaledTime;
            if (_book.Port == port && now < _nextQuery) return;
            _session.Send(_book.Query(port));
            _nextQuery = now + (_book.Loaded ? 10f : 2f);
        }

        internal void RenderPilotBook(EconomyUI ui, EconomyUIButton buy, EconomyUIButton sell, string selectionError, TextMesh amounts, Material[] materials, GoPointerButton loan, TextMesh loanText)
        {
            var market = AuthoritativeCargoTradePatches.ReadSelectedMarket(ui);
            if (market == null || buy == null || sell == null) return;
            int port = market.GetPortIndex();
            int good = ui.currentSelectedGood;
            bool loaded = _book.Port == port && _book.Loaded;
            var row = loaded ? _book.Find(good) : null;
            bool ready = Connected && CanTradeNow() && _intent?.Pending != true;
            bool allowed = ready && row != null && selectionError == null;
            string detail = !ready ? "Waiting for server trading." : !loaded ? "Reading server stock." :
                row == null ? "This good is outside the verified market." : selectionError ??
                "Server stock: " + row.Supply.ToString("G9") + ". Request a quote before confirming.";
            if (amounts != null)
            {
                int count = market.currentPlayerGoods != null && good >= 0 && good < market.currentPlayerGoods.Length
                    ? market.currentPlayerGoods[good] : 0;
                amounts.text = (row == null ? "-" : row.Supply.ToString("0.##")) + "\n" + count;
            }
            int quantity = EconomyOverhaulCompat.PilotQuantity();
            bool quoted = _quote != null && _input != null && _ui == ui && _selectedGood == good &&
                _input.PortId == port && (_buy ? _input.Buys[0].Quantity : _input.Sales.Length) == quantity &&
                _expires > Time.unscaledTime && _quote.PortRevision >= _book.Revision;
            void UpdateButton(EconomyUIButton button, bool buying)
            {
                bool active = allowed && (!buying || (quantity == 1 && row.CurrentPrice != MarketGoodsDto.UnavailablePrice));
                string label = buying ? "Buy" : "Sell";
                if (quantity > 1) label += " " + quantity;
                // MarketSnapshot only carries float buy prices. Never use a rounded
                // float as a confirmation or substitute a local sale estimate.
                if (!active) label += loaded && ready ? " unavailable" : " ...";
                else if (quoted && !_input.Borrow && _buy == buying) label = "Confirm (" + Math.Abs((long)_quote.NetCost) + ")";
                else if (buying && quantity == 1 && row.CurrentPrice < 16777216f) label += " (" + (int)row.CurrentPrice + ")";
                else label += " (quote)";
                button.unclickable = !active;
                button.description = buying && quantity > 1 ? CargoTxWire.BulkPlacementRefusal : detail;
                button.SetButtonText(label);
                if (materials != null && materials.Length >= 2) button.SetButtonMaterial(materials[active ? 0 : 1]);
            }
            UpdateButton(buy, true);
            UpdateButton(sell, false);
            bool lend = _session.SupportsAtomicCargoCredit && allowed && quantity == 1 &&
                row.CurrentPrice != MarketGoodsDto.UnavailablePrice;
            bool confirmLoan = lend && quoted && _input.Borrow;
            if (loan != null)
            {
                loan.unclickable = !lend;
                loan.description = quantity > 1 ? CargoTxWire.BulkPlacementRefusal : !lend ? "Loan unavailable." : confirmLoan ? _quote.Detail : "Request a cargo credit quote.";
            }
            if (loanText != null)
                loanText.text = !lend ? "Loan unavailable" : confirmLoan ? "Confirm (" + _quote.NetCost + ")" : "Loan (quote)";
        }

        public override void OnFrameTick(float dt)
        {
            if (_session.SupportsCargoPriceGrid) TickMarketBook();
            else if (_book.Port >= 0) _book.Close();
            if (_input?.IsStandalonePayoff == true)
            {
                if (Time.unscaledTime >= _expires || !PayoffStillValid()) ClearQuote();
                else if (_quote != null && !PayoffModifier) _modifierReleased = true;
            }
            else if (_input != null && (Time.unscaledTime >= _expires || _ui == null || !_ui.uiActive)) ClearQuote();
            if (!EnsureIntent() || !_intent.Pending || Time.unscaledTime < _nextStatus) return;
            _nextStatus = Time.unscaledTime + 3f;
            _statusRequested = true;
            _session.Send(new CargoTradeStatusMsg
            {
                RequestId = _intent.RequestId, WorldEpoch = _session.WorldEpoch
            }, DeliveryMethod.ReliableOrdered);
        }

        private void ClearQuote()
        {
            _input = null;
            _quote = null;
            _ui = null;
            _pledge = null;
            _modifierReleased = false;
            _buy = _economyOverhaul = _betterTradeBook = false;
            _expires = 0f;
        }

        public override void OnTeardown()
        {
            _book.Close();
            _nextQuery = 0f;
            _intent = null;
            _intentScope = _intentPlayer = Guid.Empty;

            _nextOpen = _nextStatus = 0f;
            _statusRequested = false;
            _notFound = 0;
            ClearQuote();
        }
    }
}
