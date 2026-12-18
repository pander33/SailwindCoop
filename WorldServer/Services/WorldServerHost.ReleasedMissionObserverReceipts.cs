using System.Collections.Generic;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // Keep one receipt per actual UI ID for slightly longer than the client's
        // 35-second pending window. Never evict a live entry to admit a duplicate.
        private const long ReleasedMissionObserverReceiptLifetimeMs = 40000L;
        private const int MaxReleasedMissionObserverReceipts = 256;

        internal sealed class ReleasedMissionObserverReceipt
        {
            internal readonly uint SessionId, SubscriptionId, RequestId;
            internal readonly long ExpiresAtMs;
            internal bool Completed;

            internal ReleasedMissionObserverReceipt(WorldClientSession session, uint requestId, long nowMs)
            {
                SessionId = session.SessionId;
                SubscriptionId = session.SubscriptionId;
                RequestId = requestId;
                ExpiresAtMs = nowMs + ReleasedMissionObserverReceiptLifetimeMs;
            }

            internal bool Matches(WorldClientSession session, long nowMs) =>
                SessionId == session.SessionId && SubscriptionId == session.SubscriptionId &&
                session.Stage == PeerJoinStage.Playing && ExpiresAtMs > nowMs;
        }

        private bool HasReleasedMissionObserverReceipt(WorldClientSession session, uint requestId) =>
            requestId != 0 && session.ReleasedMissionObserverReceipts != null &&
            session.ReleasedMissionObserverReceipts.TryGetValue(requestId, out var receipt) &&
            receipt.Matches(session, CurrentLogicMs());

        private bool TryBeginReleasedMissionObserverReceipt(WorldClientSession session, uint requestId,
            out ReleasedMissionObserverReceipt receipt)
        {
            receipt = null;
            long now = CurrentLogicMs();
            var receipts = session.ReleasedMissionObserverReceipts ??= new Dictionary<uint, ReleasedMissionObserverReceipt>();
            if (receipts.TryGetValue(requestId, out var existing) && existing.Matches(session, now)) return false;
            if (receipts.Count >= MaxReleasedMissionObserverReceipts)
            {
                var expired = new List<uint>();
                foreach (var pair in receipts)
                    if (!pair.Value.Matches(session, now)) expired.Add(pair.Key);
                foreach (uint id in expired) receipts.Remove(id);
                if (receipts.Count >= MaxReleasedMissionObserverReceipts) return false;
            }
            receipt = new ReleasedMissionObserverReceipt(session, requestId, now);
            receipts[requestId] = receipt;
            return true;
        }

        // A terminal result closes the original UI's request; it grants no
        // settlement authority. In particular a topology change cannot address
        // this to the replacement leader or to a reconnected peer with a reused ID.
        private void SendReleasedMissionObserverResult(ReleasedMissionObserverReceipt receipt, bool delivered, string text)
        {
            if (receipt == null || receipt.Completed) return;
            receipt.Completed = true;
            if (_sessionsById.TryGetValue(receipt.SessionId, out var observer) &&
                receipt.Matches(observer, CurrentLogicMs()) && observer.ReleasedMissionObserverReceipts != null &&
                observer.ReleasedMissionObserverReceipts.TryGetValue(receipt.RequestId, out var live) && live == receipt)
                SendMissionDeliveryResult(observer, receipt.RequestId, delivered, text);
        }
    }
}
