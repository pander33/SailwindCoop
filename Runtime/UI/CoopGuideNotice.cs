using System;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    /// <summary>
    /// Displays the on-screen notice pointing new players to the Co-op Guide on their belt
    /// (or explaining what to do if their belt was full on join), and sequences the existing
    /// emote/money hints after it.
    /// </summary>
    internal sealed class CoopGuideNotice
    {
        private const float BeltSettleGraceSec = 1.5f;
        private const float MissingGuideGraceSec = 2.5f;
        private const float MaxBeltRepairWaitSec = 8f;

        private bool _inSession;
        private bool _done;
        private bool _shownThisJoin;
        private float _readySince = -1f;
        private float _repairWaitSince = -1f;
        private float _noticeExpiresAt;
        private string _activeNotice;
        private string _characterKey = "";
        private CoopNotifications _notifications;

        /// <summary>
        /// True while the Co-op Guide notice is still pending or on screen for this session,
        /// so the one-time emote and money hints wait until it is gone.
        /// </summary>
        internal bool BlocksOtherHints => _inSession && !_done;

        internal void Reset()
        {
            DismissActive();
            _inSession = false;
            _done = false;
            _shownThisJoin = false;
            _readySince = -1f;
            _repairWaitSince = -1f;
            _noticeExpiresAt = 0f;
            _characterKey = "";
        }

        internal void Update(bool inSession, bool readyToShow, string worldId, Guid playerId, CoopNotifications notifications)
        {
            _notifications = notifications;
            if (!inSession)
            {
                DismissActive();
                _inSession = false;
                return;
            }

            _inSession = true;
            if (!readyToShow || notifications == null)
                return;

            string key = CoopGuideCharacterStore.MakeKey(worldId, playerId);
            if (string.IsNullOrEmpty(key))
            {
                float nowKey = Time.realtimeSinceStartup;
                if (_readySince < 0f) _readySince = nowKey;
                if (nowKey - _readySince >= MissingGuideGraceSec)
                    _done = true;
                return;
            }

            if (!string.Equals(_characterKey, key, StringComparison.OrdinalIgnoreCase))
            {
                DismissActive();
                _characterKey = key;
                _done = false;
                _shownThisJoin = false;
                _readySince = -1f;
                _repairWaitSince = -1f;
            }

            if (_done) return;

            var cfg = Plugin.Cfg;
            if (cfg != null && CoopGuideCharacterStore.HasOpened(cfg.GuideOpenedCharacters.Value, _characterKey))
            {
                DismissActive();
                _done = true;
                return;
            }

            if (IsHoldingGuide())
            {
                NotifyOpened(worldId, playerId);
                return;
            }

            float now = Time.realtimeSinceStartup;
            if (_activeNotice != null)
            {
                if (now >= _noticeExpiresAt)
                {
                    _activeNotice = null;
                    _done = true;
                }
                return;
            }

            if (_shownThisJoin)
            {
                _done = true;
                return;
            }

            if (HasGuideOnBelt())
            {
                _activeNotice = CoopGuideContent.BeltNoticeText;
                _noticeExpiresAt = now + CoopGuideContent.BeltNoticeSeconds;
                _shownThisJoin = true;
                notifications.Add(_activeNotice, CoopGuideContent.BeltNoticeSeconds);
                return;
            }

            // Wait while cold-belt hydration is still repairing staged belt items, with a bounded cap
            // so a stuck repair can never permanently block the full-belt notice or other hints.
            if (ItemSync.Instance?.HasPendingBeltRepair == true)
            {
                if (_repairWaitSince < 0f) _repairWaitSince = now;
                if (now - _repairWaitSince < MaxBeltRepairWaitSec)
                {
                    _readySince = now;
                    return;
                }
            }
            else
            {
                _repairWaitSince = -1f;
            }

            if (_readySince < 0f) _readySince = now;
            float elapsed = now - _readySince;

            if (IsBeltFull() && elapsed >= BeltSettleGraceSec)
            {
                _activeNotice = CoopGuideContent.FullBeltNoticeText;
                _noticeExpiresAt = now + CoopGuideContent.FullBeltNoticeSeconds;
                _shownThisJoin = true;
                notifications.Add(_activeNotice, CoopGuideContent.FullBeltNoticeSeconds);
                return;
            }

            if (elapsed >= MissingGuideGraceSec)
            {
                _shownThisJoin = true;
                _done = true;
            }
        }

        internal void NotifyOpened(string fallbackWorldId = null, Guid fallbackPlayerId = default)
        {
            string key = _characterKey;
            if (string.IsNullOrEmpty(key) && !string.IsNullOrEmpty(fallbackWorldId) && fallbackPlayerId != Guid.Empty)
                key = CoopGuideCharacterStore.MakeKey(fallbackWorldId, fallbackPlayerId);

            var cfg = Plugin.Cfg;
            if (cfg != null && !string.IsNullOrEmpty(key))
            {
                string updated = CoopGuideCharacterStore.MarkOpened(cfg.GuideOpenedCharacters.Value, key);
                if (!string.Equals(updated, cfg.GuideOpenedCharacters.Value, StringComparison.Ordinal))
                    cfg.GuideOpenedCharacters.Value = updated;
            }
            DismissActive();
            _shownThisJoin = true;
            _done = true;
        }

        private void DismissActive()
        {
            if (_activeNotice != null)
            {
                _notifications?.Remove(_activeNotice);
                _activeNotice = null;
            }
        }

        private static bool HasGuideOnBelt()
        {
            var slots = GPButtonInventorySlot.inventorySlots;
            if (slots == null || slots.Length == 0) return false;
            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                if (slot != null && CoopGuideScrollPatches.IsGuide(slot.currentItem))
                    return true;
            }
            return false;
        }

        private static bool IsBeltFull()
        {
            var slots = GPButtonInventorySlot.inventorySlots;
            if (slots == null || slots.Length == 0) return false;
            for (int i = 0; i < slots.Length; i++)
                if (slots[i] == null || slots[i].currentItem == null) return false;
            return true;
        }

        private static bool IsHoldingGuide()
        {
            var held = ItemSync.Instance?.LocalHeldItem;
            return held != null && CoopGuideScrollPatches.IsGuide(held);
        }
    }
}
