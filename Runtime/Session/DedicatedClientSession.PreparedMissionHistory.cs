using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private bool _supportsPreparedMissionHistory, _preparedMissionHistoryNeedsColdJoin;
        private PreparedMissionBook _pendingPreparedMissionBook;

        private void ResetPreparedMissionBook()
        {
            _supportsPreparedMissionHistory = false;
            _preparedMissionHistoryNeedsColdJoin = false;
            _pendingPreparedMissionBook = null;
        }

        private void ReceivePreparedMissionBook(byte[] payload)
        {
            if (!_supportsPreparedMissionHistory || _preparedMissionHistoryNeedsColdJoin || PlayerId == Guid.Empty) return;
            try
            {
                uint subscription = SupportsScopedAuthorityV1 ? _scopedJoin.Subscription : _subscriptionId;
                if (subscription == 0) return;
                var history = PreparedMissionBook.ReadProjection(payload, WorldEpoch, PlayerId, subscription);
                if (history == null) return;
                if (_pendingPreparedMissionBook == null || history.LastOperation >= _pendingPreparedMissionBook.LastOperation)
                    _pendingPreparedMissionBook = history;
            }
            catch (Exception ex) when (ex is IOException || ex is ArgumentException)
            {
                Plugin.Logger?.LogWarning("[MissionHistory] Ignored invalid private snapshot: " + ex.Message);
            }
        }

        private void TickPreparedMissionBook()
        {
            if (_pendingPreparedMissionBook == null || State != DedicatedClientState.Playing ||
                !GameState.playing || GameState.currentlyLoading) return;

            // Do not temporarily replace today's sheet on a history packet
            // which arrived before the authoritative midnight clock frame.
            if (_pendingPreparedMissionBook.Recent.Exists(x => x.Day > GameState.day)) return;

            try
            {
                var status = PreparedMissionLogProjection.Apply(_pendingPreparedMissionBook, WorldId, WorldEpoch, PlayerId);
                if (status == PreparedMissionLogProjection.Status.NotReady) return;
                _pendingPreparedMissionBook = null;
                if (status != PreparedMissionLogProjection.Status.NeedsNewScene) return;
                // Keep the game playable and require a clean history baseline
                // on the next join instead of guessing at unretained log rows.
                _preparedMissionHistoryNeedsColdJoin = true;
                CoopBehaviour.Instance?.InvalidateLoadedHostWorld();
                NotificationUi.instance?.ShowNotification("Mission history will refresh on the next full reconnect.");
            }
            catch (Exception ex)
            {
                _pendingPreparedMissionBook = null;
                Plugin.Logger?.LogWarning("[MissionHistory] Could not project prepared freight history: " + ex.Message);
            }
        }
    }
}
