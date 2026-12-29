using System;
using SailwindCoop.Sync;

namespace SailwindCoop.Runtime
{
    public sealed partial class DedicatedClientSession
    {
        private long _receiptTicket, _confirmedReceiptTicket;
        private EconomyUIReceiptScribe _receiptScribe;
        private bool _draftDisplayPending;

        private PrintedReceiptBook CurrentReceiptBook()
        {
            if (_stopping || _disposed || !IsPublishedJoin(JoinTicket) ||
                !LocalInstanceSlot.IsActiveOwnerLease(Bootstrap.ProfileLease)) return null;
            var book = Bootstrap.ReceiptBook;
            return book != null && book.Matches(Bootstrap.ProfileLease.Slot, WorldId, WorldEpoch, PlayerId) ? book : null;
        }

        // All three grant routes call this before publishing callbacks. A reset profile cannot reuse an old lease.
        private void PublishTradeReceipts(long ticket)
        {
            try
            {
                lock (LocalInstanceSlot.Gate)
                {
                    if (ticket != JoinTicket) return;
                    var book = CurrentReceiptBook();
                    if (book == null || _receiptTicket == ticket) return;
                    _receiptTicket = ticket;
                    _receiptScribe = null;
                    _draftDisplayPending = false;
                    if (!book.IsLoaded) return; // still publish the scoped ticket, not an unknown list/draft
                    var ui = TradeReceiptsUI.instance;
                    if (ui != null && book.HasState) ui.LoadData(book.OverlayRows(ui.GetData()));
                    var scribe = EconomyUIReceiptScribe.instance;
                    if (scribe != null) BindReceiptScribe(book, scribe, Bootstrap.PreserveNativeReceiptDraft);
                }
            }
            catch (Exception e) { WarnReceipt(e); }
        }

        // A join-finished callback may synchronously abandon an otherwise ready join. Only now may
        // a first bound import become durable and native input begin updating this profile.
        private void ConfirmTradeReceipts(long ticket)
        {
            try
            {
                lock (LocalInstanceSlot.Gate)
                {
                    if (ticket != JoinTicket || _receiptTicket != ticket) return;
                    var book = CurrentReceiptBook();
                    if (book == null) return;
                    _confirmedReceiptTicket = ticket;
                    bool deferred = !book.IsLoaded;
                    RetryReceiptDisplaySave(book);
                    if (deferred && book.IsLoaded)
                    {
                        var ui = TradeReceiptsUI.instance;
                        if (ui != null && book.HasState) ui.LoadData(book.OverlayRows(ui.GetData()));
                        BindRecoveredReceiptScribe(book, EconomyUIReceiptScribe.instance);
                    }
                }
            }
            catch (Exception e) { WarnReceipt(e); }
        }

        private static void RetryReceiptDisplaySave(PrintedReceiptBook book)
        {
            // A recovered in-memory list is useful even if its follow-up write is still blocked.
            // An unresolved read, by contrast, has no authoritative rows to publish.
            try { book.SaveSeed(); }
            catch (Exception e) { WarnReceipt(e); }
        }

        // Final slot export precedes Bootstrap.Reset/Depart. Recheck the
        // locally leased and published book before taking that irreversible
        // personal-data cut; a cold view may have been loaded while it was busy.
        internal TradeReceipt[] CaptureTradeReceiptRowsForSave(TradeReceipt[] nativeRows)
        {
            if (!IsActive) return nativeRows; // ordinary Solo: no scoped receipt store
            lock (LocalInstanceSlot.Gate)
            {
                var book = CurrentReceiptBook();
                if (book == null || _confirmedReceiptTicket != JoinTicket) return null;
                return CaptureScopedTradeReceiptRowsForSave(book, nativeRows);
            }
        }

        private static TradeReceipt[] CaptureScopedTradeReceiptRowsForSave(PrintedReceiptBook book, TradeReceipt[] nativeRows)
        {
            // One existing bounded attempt only. If the read is still deferred
            // don't replace the reviewed slot's receipts with an unknown/stale UI.
            RetryReceiptDisplaySave(book);
            if (!book.IsLoaded) return null; // absent field preserves the source slot
            return book.HasState ? book.OverlayRows(nativeRows) : nativeRows;
        }
        private void BindReceiptScribe(PrintedReceiptBook book, EconomyUIReceiptScribe scribe, bool keepNativeDraft)
        {
            var draft = book.Draft;
            if (draft != null || !keepNativeDraft) scribe.currentReceipt = draft ?? new TradeReceipt();
            _receiptScribe = scribe;
            _draftDisplayPending = false;
        }

        private void BindRecoveredReceiptScribe(PrintedReceiptBook book, EconomyUIReceiptScribe scribe)
        {
            if (!book.IsLoaded || scribe == null || ReferenceEquals(scribe, _receiptScribe)) return;
            // Native trading may already have resumed while the receipt file was unavailable.
            // Never replace a live unrelated draft with an older projected one. The durable draft
            // remains in the book and can be restored when that native draft is blank again.
            if (book.HasDraft && scribe.currentReceipt != null && scribe.currentReceipt.day >= 0) return;
            BindReceiptScribe(book, scribe, true);
        }

        internal void OnReceiptScribeAwake(EconomyUIReceiptScribe scribe)
        {
            lock (LocalInstanceSlot.Gate)
            {
                var book = CurrentReceiptBook();
                if (book != null && book.IsLoaded && _receiptTicket == JoinTicket && ReferenceEquals(scribe, EconomyUIReceiptScribe.instance))
                    BindReceiptScribe(book, scribe, false);
            }
        }

        internal void OnReceiptListOpened(TradeReceiptsUI ui)
        {
            lock (LocalInstanceSlot.Gate)
            {
                var book = CurrentReceiptBook();
                if (book == null || _receiptTicket != JoinTicket || !ReferenceEquals(ui, TradeReceiptsUI.instance)) return;
                // Retry a deferred read before publishing the list, not after. OnEnable refreshes the
                // text and clears the selected page itself; an unavailable book leaves its live list alone.
                if (_confirmedReceiptTicket == JoinTicket)
                {
                    RetryReceiptDisplaySave(book);
                    BindRecoveredReceiptScribe(book, EconomyUIReceiptScribe.instance);
                }
                if (book.HasState) ui.LoadData(book.OverlayRows(ui.GetData()));
            }
        }

        internal long NativeReceiptTicket(TradeReceiptsUI ui)
        {
            lock (LocalInstanceSlot.Gate)
                return GameState.playing && !GameState.currentlyLoading && _confirmedReceiptTicket == JoinTicket &&
                    ReferenceEquals(ui, TradeReceiptsUI.instance) && CurrentReceiptBook() != null
                    ? JoinTicket : 0;
        }

        internal void OnNativeReceiptPrinted(TradeReceiptsUI ui, TradeReceipt row, long ticket)
        {
            lock (LocalInstanceSlot.Gate)
            {
                if (ticket <= 0 || ticket != JoinTicket || !ReferenceEquals(ui, TradeReceiptsUI.instance)) return;
                var book = CurrentReceiptBook();
                if (book == null || row == null) return;
                var scribe = EconomyUIReceiptScribe.instance;
                bool fromCurrentDraft = scribe != null && ReferenceEquals(scribe, _receiptScribe) && ReferenceEquals(scribe.currentReceipt, row);
                ApplyNativePrint(book, ui, row, fromCurrentDraft);
                if (ui.isActiveAndEnabled) ui.RefreshList();
            }
        }

        // The native ReceiveReceipt did the actual print. Keep its one new row even when a
        // partially loaded UI happened to hold an incomplete list. No value-based deduplication.
        private static void ApplyNativePrint(PrintedReceiptBook book, TradeReceiptsUI ui, TradeReceipt row, bool fromCurrentDraft)
        {
            book.Printed(row, fromCurrentDraft);
            ui.LoadData(book.OverlayRows(ui.GetData()));
        }

        internal void OnNativeDraftChanged(EconomyUIReceiptScribe scribe)
        {
            lock (LocalInstanceSlot.Gate)
            {
                var book = CurrentReceiptBook();
                if (GameState.playing && !GameState.currentlyLoading && book != null && book.HasDraft && _confirmedReceiptTicket == JoinTicket && scribe != null &&
                    ReferenceEquals(scribe, _receiptScribe) && ReferenceEquals(scribe, EconomyUIReceiptScribe.instance))
                    book.TrackDraft(scribe.currentReceipt);
            }
        }

        private partial void ProjectTradeReceiptCore(Guid requestId, Func<TradeReceipt[], TradeReceipt, TradeReceipt> project,
            ref bool first, ref bool ok)
        {
            try
            {
                lock (LocalInstanceSlot.Gate)
                {
                    var book = CurrentReceiptBook();
                    if (book == null || _confirmedReceiptTicket != JoinTicket) return;
                    // Read the latest book/cursor before choosing the draft and projecting the ACK.
                    // Unavailability uses the existing bounded status retry; never project against empty state.
                    book.SaveSeed();
                    var scribe = EconomyUIReceiptScribe.instance;
                    BindRecoveredReceiptScribe(book, scribe);
                    bool bound = scribe != null && ReferenceEquals(_receiptScribe, scribe);
                    var current = bound ? scribe.currentReceipt : book.Draft;
                    ok = CommitAndPresent(book, requestId, current, project, draftChanged =>
                    {
                        if (draftChanged) _draftDisplayPending = true;
                        // Never replace an unrelated, newer native draft on duplicate ACK.
                        if (bound && _draftDisplayPending) BindReceiptScribe(book, scribe, false);
                        var ui = TradeReceiptsUI.instance;
                        if (ui != null)
                        {
                            ui.LoadData(book.OverlayRows(ui.GetData()));
                            if (ui.isActiveAndEnabled) ui.RefreshList();
                        }
                    }, out first);
                }
            }
            catch (Exception e) { WarnReceipt(e); }
        }

        // Opening the list or rejoining restores durable rows even if the native UI throws now.
        // This is a presentation failure, never a reason to keep a settled financial intent pending.
        private static bool CommitAndPresent(PrintedReceiptBook book, Guid request, TradeReceipt native,
            Func<TradeReceipt[], TradeReceipt, TradeReceipt> project, Action<bool> present, out bool first)
        {
            first = book.Project(request, native, project, out bool draftChanged);
            try { present(draftChanged); }
            catch (Exception e) { WarnReceipt(e); }
            return true;
        }

        internal static void WarnReceipt(Exception e) =>
            Plugin.Logger?.LogWarning("[Trade receipts] Could not update local receipt display: " + e.Message);
    }
}
