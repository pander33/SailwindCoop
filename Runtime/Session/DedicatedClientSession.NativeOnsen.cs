using System;
using SailwindCoop.Net;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        internal bool RequiresNativeOnsen { get; private set; }
        private OnsenBuyIntent _pendingNativeOnsen;
        private float _nativeOnsenRetryAt;
        private int _nativeOnsenRetries;

        private void ResetNativeOnsen()
        {
            RequiresNativeOnsen = false;
            _pendingNativeOnsen = default;
            _nativeOnsenRetryAt = 0f;
            _nativeOnsenRetries = 0;
        }

        internal void RequestNativeOnsen(GPButtonOnsenEntrance entrance)
        {
            if (!RequiresNativeOnsen || State != DedicatedClientState.Playing || !IsConnected || WorldEpoch == 0)
                return;
            if (HoldsNativeRescueWallet)
            {
                NotificationUi.instance?.ShowNotification("Finish recovery before using the hot springs.");
                return;
            }
            if (entrance?.cols == null || !NativeOnsen104.MatchesSite(
                SleepSync.AddressFor(entrance.transform, SleepSource.Onsen).Path, (int)entrance.currency, entrance.price))
            {
                NotificationUi.instance?.ShowNotification("This hot springs entrance is not in the server's verified catalog.");
                return;
            }
            if (_pendingNativeOnsen.Id != Guid.Empty)
            {
                NotificationUi.instance?.ShowNotification("Waiting for the server to confirm the hot springs purchase.");
                return;
            }

            // Preserve ordering with previous expenses. Never call OnActivate
            // or change PlayerGold locally for this purchase.
            WalletSync.Instance?.FlushDedicatedDelta();
            var intent = new OnsenBuyIntent(Guid.NewGuid(), WorldEpoch);
            if (!SendMarketEnvelope(intent.Pack()))
            {
                NotificationUi.instance?.ShowNotification("Hot springs purchase unavailable. Check your connection.");
                return;
            }
            _pendingNativeOnsen = intent;
            _nativeOnsenRetryAt = 3f;
            _nativeOnsenRetries = 0;
        }

        private void TickNativeOnsenPurchase(float dt)
        {
            if (_pendingNativeOnsen.Id == Guid.Empty || !RequiresNativeOnsen || _pendingNativeOnsen.Epoch != WorldEpoch ||
                HoldsNativeRescueWallet)
                return;
            if ((_nativeOnsenRetryAt -= dt) > 0f) return;
            if (_nativeOnsenRetries++ >= 5)
            {
                _pendingNativeOnsen = default;
                NotificationUi.instance?.ShowNotification("No hot springs confirmation. Check the entrance and your balance.");
                return;
            }
            _nativeOnsenRetryAt = 3f;
            SendMarketEnvelope(_pendingNativeOnsen.Pack());
        }

        private void ReceiveNativeOnsenReply(WorldAdminEnvelopeMsg message)
        {
            if (!RequiresNativeOnsen || State != DedicatedClientState.Playing || !OnsenBuyReply.TryRead(message, out var reply) ||
                reply.Intent.Epoch != WorldEpoch || !reply.Matches(_pendingNativeOnsen))
                return;
            _pendingNativeOnsen = default; // Duplicate packets cannot replay native effects.
            try
            {
                if (reply.Status == OnsenBuyStatus.Paid)
                {
                    DayLogs.instance?.dayLogs[reply.Currency].LogTransaction(-reply.Charged, TransactionCategory.other);
                    UISoundPlayer.instance?.PlayGoldSound();
                    MoneyNotification.instance?.PlayNotif(-reply.Charged, reply.Currency);
                }
                else if (reply.Status == OnsenBuyStatus.AlreadyOpen)
                    NotificationUi.instance?.ShowNotification("Hot springs are already open.");
                else if (reply.Status == OnsenBuyStatus.Insufficient)
                    NotificationUi.instance?.ShowNotification("Not enough money.");
                else if (reply.Status == OnsenBuyStatus.Uncertain)
                    NotificationUi.instance?.ShowNotification("The server could not confirm the purchase. Check your balance after recovery.");
                else if (reply.Status == OnsenBuyStatus.RecoveryPending)
                    NotificationUi.instance?.ShowNotification("Finish recovery before using the hot springs.");
                else
                    NotificationUi.instance?.ShowNotification("Hot springs purchase unavailable. Move closer and check your connection.");
            }
            catch (Exception ex) { Plugin.Logger.LogWarning("[Onsen] Receipt display: " + ex.Message); }
        }
    }
}
