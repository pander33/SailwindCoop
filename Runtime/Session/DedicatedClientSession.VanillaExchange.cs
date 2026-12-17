using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool SupportsVanillaExchange { get; private set; }
        internal bool SupportsExactMoneyOffers { get; private set; }
        private VanillaExchange _pendingExchange;

        internal bool SubmitExchange(VanillaExchange trade)
        {
            if (_pendingExchange != null)
            {
                NotificationUi.instance?.ShowNotification("Waiting for the previous currency exchange.");
                return false;
            }
            // Same reliable channel as earlier expenses. Nothing is debited or credited locally.
            WalletSync.Instance.FlushDedicatedDelta();
            if (!SendMarketEnvelope(trade.Encode()))
            {
                NotificationUi.instance?.ShowNotification("Currency exchange unavailable. Check your connection.");
                return false;
            }
            _pendingExchange = trade;
            return true;
        }

        private void ReceiveExchangeResult(byte[] payload)
        {
            var trade = _pendingExchange;
            if (trade == null || !trade.Matches(payload, out var result)) return;
            _pendingExchange = null;
            // Never play the native transaction again. The server sent the
            // canonical rate and balance ahead of the acknowledgement.
            try
            {
                if (CurrencyExchangeUI.instance?.uiActive == true) CurrencyExchangeUI.instance.RefreshUI();
                if (result != ExchangeResult.Applied)
                {
                    NotificationUi.instance?.ShowNotification(result == ExchangeResult.Insufficient
                        ? "Not enough money for this exchange."
                        : result == ExchangeResult.Stale ? "Rates changed. Check the quote and try again."
                        : result == ExchangeResult.Uncertain ? "Server save failed. Check your balance after recovery before trading again."
                        : result == ExchangeResult.Duplicate ? "Currency exchange already settled."
                        : "Currency exchange unavailable. Check your wallet and try again.");
                    return;
                }
                DayLogs.instance?.dayLogs[trade.Sell].LogTransaction(-trade.Cost, TransactionCategory.currencyExchange);
                DayLogs.instance?.dayLogs[trade.Buy].LogTransaction(trade.Amount, TransactionCategory.currencyExchange);
                UISoundPlayer.instance?.PlayGoldSound();
                NotificationUi.instance?.ShowNotification("Currency exchanged.");
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[Exchange] Receipt display: " + ex.Message); }
        }
    }
}
