using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.ModApi;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private sealed class PublicScrollPage
        {
            internal ItemEntry Entry;
            internal bool Open;
            internal long Sequence;
            internal uint Revision;
        }

        private sealed class PendingPublicScroll
        {
            internal ItemRequestMsg Message;
        }

        private readonly Dictionary<int, PublicScrollPage> _publicScrollPages = new Dictionary<int, PublicScrollPage>();
        private readonly Dictionary<int, PendingPublicScroll> _pendingPublicScrolls = new Dictionary<int, PendingPublicScroll>();
        private readonly List<int> _publicScrollRetry = new List<int>();
        private uint _publicScrollBubble, _publicScrollEpoch, _publicScrollLeader, _nextPublicScrollRequest;
        private bool _publicScrollRouteEnabled;
        private long _publicScrollRouteSequence;
        private float _nextPublicScrollCheck;
        private ItemEntry _publicScrollRequestEntry;
        private WorldContentSlotPolicy.ScrollReceipt _publicScrollReceipt;
        private static ulong _nextPublicScrollToken; // local UI correlation, never reset with a session/item
        private const int PendingPublicScrollLimit = 512;

        // Trusted server presentation replay can arrive after LiveGranted,
        // before Unity enables any gameplay input on in-place rejoin.
        private static bool SupportsPublicScrollProtocol
            => Runtime.CoopBehaviour.Instance?.Dedicated?.CanReceivePublicScrollPresentation == true;
        private bool SupportsPublicScrolls => SupportsPublicScrollProtocol && _publicScrollRouteEnabled;

        // Only a live, exactly registered and freely placed native scroll. No
        // physical state is changed by finding the public presentation.
        private bool PublicScrollIsFreeNative(ItemEntry e)
            => e != null && IsCurrentItemEntry(e) && e.Item is ShipItemScroll && e.Item.sold && !e.Item.nailed &&
               ModApiRuntime.CanProjectHeraldGroundScroll(e.PrefabIndex, e.Item) &&
               e.HolderNetId == 0 && e.InventorySlot < 0 && !e.NativeContainerReplica &&
               !LocalHand(e.Item) && e.Item.held == null && !InPersonalInventory(e.Item) &&
               CrateIdOf(e) == 0 && CargoPortOf(e.Item) < 0 && !InStove(e) && !IsHanging(e.Item);

        private bool PublicScrollReady(ItemEntry e)
            => PublicScrollIsFreeNative(e) && !e.PendingDrop && !DeckAuthorityHeld(e);

        // Explicit tri-state for optional reader input. A compatible route that
        // is not yet confirmed, is frozen, or is settling cannot fall back to
        // an unsynchronized local open.
        public int GetWorldContentScrollPresentationAvailability(ShipItem item)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            bool protocol = coop?.Dedicated?.SupportsWorldContentScrollPresentation == true;
            bool ready = SessionGateway.IsGameplayConnected() && item != null &&
                _byItem.TryGetValue(item, out var e) && PublicScrollReady(e);
            return WorldContentSlotPolicy.GroundScrollAvailability(protocol, _publicScrollRouteSequence > 0,
                _publicScrollRouteEnabled, _publicScrollLeader != 0, ready);
        }

        // Optional interop seam for a mod's private reader. The returned bit
        // is the shared physical page, never the reader's texture or input.
        public bool TryGetWorldContentScrollPresentation(ShipItem item, out bool open)
        {
            open = false;
            if (!SupportsPublicScrolls || item == null || !_byItem.TryGetValue(item, out var e) ||
                !PublicScrollIsFreeNative(e)) return false;
            if (_publicScrollPages.TryGetValue(e.InstanceId, out var page) && ReferenceEquals(page.Entry, e))
                open = page.Open;
            return true;
        }

        public bool HasPendingWorldContentScrollPresentationRequest(ShipItem item)
            => GetWorldContentScrollPresentationRequestResult(item, _publicScrollReceipt.Token) == 1;

        public bool RequestWorldContentScrollPresentation(ShipItem item, bool open)
            => RequestWorldContentScrollPresentationWithToken(item, open) != 0;

        // Local-only token; no change to the protocol's per-session request ID.
        // Terminal result is retained until custody, route, object or request
        // changes, so the mod never infers ACK from someone else's public bit.
        public int GetWorldContentScrollPresentationRequestResult(ShipItem item, ulong token)
        {
            if (token == 0 || !SupportsPublicScrolls || item == null || !_byItem.TryGetValue(item, out var e) ||
                !PublicScrollIsFreeNative(e) || PublicScrollRetired(e.InstanceId)) return 0;
            var a = Runtime.CoopBehaviour.Instance?.Authority;
            if (a == null || !a.HasBubbleAssignment || a.ActiveBubbleId != _publicScrollBubble ||
                a.ActiveBubbleEpoch != _publicScrollEpoch || a.LeaderNetId != _publicScrollLeader) return 0;
            return _publicScrollReceipt.Result(token, ReferenceEquals(e, _publicScrollRequestEntry));
        }

        public ulong RequestWorldContentScrollPresentationWithToken(ShipItem item, bool open)
        {
            if (GetWorldContentScrollPresentationAvailability(item) != 2 ||
                !TryGetWorldContentScrollPresentation(item, out _) ||
                !_byItem.TryGetValue(item, out var e)) return 0;
            var coop = Runtime.CoopBehaviour.Instance;
            uint epoch = coop.Authority.ActiveBubbleEpoch;
            if (epoch == 0 || !coop.Authority.HasBubbleAssignment || _nextPublicScrollToken == ulong.MaxValue) return 0;
            var ledger = coop.Dedicated.ItemLedger;
            // Do not guess the server revision (including locally built but
            // not yet accepted revisions on the leader).
            if (!ledger.TryGet((uint)e.InstanceId, out var row) || row.IsTombstone || row.Revision == 0) return 0;
            if (++_nextPublicScrollRequest == 0) ++_nextPublicScrollRequest;
            ulong token = ++_nextPublicScrollToken;
            _publicScrollRequestEntry = e;
            _publicScrollReceipt.Begin(token, _nextPublicScrollRequest, open);
            SessionGateway.Send(new ItemRequestMsg
            {
                Action = ItemAction.ScrollPresentation, IsInteraction = true,
                InstanceId = e.InstanceId, PrefabIndex = e.PrefabIndex,
                Sold = true, KnownRevision = PublicScrollCurrentRevision(e.InstanceId), RequestId = _nextPublicScrollRequest, Tick = epoch,
                CrateId = unchecked((int)coop.Authority.ActiveBubbleId),
                Details = new ItemDetails { HasScroll = true, ScrollOpen = open, ScrollPage = 0 }
            }, DeliveryMethod.ReliableOrdered);
            return token;
        }

        private bool PublicScrollReplyInCurrentRoute(ItemRequestMsg msg)
        {
            var a = Runtime.CoopBehaviour.Instance?.Authority;
            // CrateId/CargoIndex of Action14 REPLIES are route stamps,
            // not membership. Action14 is consumed before ordinary routing.
            return a != null && a.HasBubbleAssignment && WorldContentSlotPolicy.MatchesScrollRoute(
                a.ActiveBubbleId, a.ActiveBubbleEpoch, msg.CrateId, msg.CargoIndex);
        }

        private uint PublicScrollCurrentRevision(int id)
        {
            uint durable = 0, proof = 0;
            var ledger = Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger;
            if (ledger != null && ledger.TryGet((uint)id, out var row)) durable = row.Revision;
            if (_publicScrollPages.TryGetValue(id, out var current) &&
                _byInstanceId.TryGetValue(id, out var e) && ReferenceEquals(current.Entry, e))
                proof = current.Revision;
            return WorldContentSlotPolicy.ScrollRequestRevision(durable, GetTrackedRevision(id), proof);
        }

        private bool PublicScrollRetired(int id)
            => _tombstones.Contains(id) ||
               Runtime.CoopBehaviour.Instance?.Dedicated?.ItemLedger.IsTombstoned((uint)id) == true;

        internal void ReceiveWorldContentScrollPresentation(ItemRequestMsg msg, NetPeer fromPeer)
        {
            bool server = fromPeer != null && SessionGateway.IsServerPushInDedicated(fromPeer);
            if (msg == null || msg.Action != ItemAction.ScrollPresentation || msg.IsInteraction || msg.Details == null ||
                msg.InventorySlot >= 0 || msg.CargoPort >= 0 || msg.Attached || msg.Nailed ||
                !server || !SupportsPublicScrollProtocol || !PublicScrollReplyInCurrentRoute(msg)) return;

            // Reserved direct route status. A negotiated viewer with an old
            // leader retains local-only desk behavior, never sends Action14.
            if (msg.InstanceId == 0)
            {
                if (msg.PrefabIndex == 0 && msg.RequestId == 0 && msg.KnownRevision == 0 && !msg.Details.HasScroll &&
                    msg.Tick > _publicScrollRouteSequence)
                {
                    _publicScrollRouteSequence = msg.Tick;
                    _publicScrollRouteEnabled = msg.Details.ScrollOpen;
                    if (!_publicScrollRouteEnabled) RetirePublicScrollPages();
                }
                return;
            }
            if (msg.InstanceId < 0 || msg.PrefabIndex <= 0 || !msg.Details.HasScroll || msg.Details.ScrollPage != 0) return;
            int id = msg.InstanceId;
            long seen = 0L;
            uint proof = 0;
            bool previousOpen = false;
            if (_publicScrollPages.TryGetValue(id, out var page))
            {
                seen = page.Sequence;
                proof = page.Revision;
                previousOpen = page.Open;
            }
            if (_pendingPublicScrolls.TryGetValue(id, out var waiting) &&
                (waiting.Message.Tick > seen || waiting.Message.Tick == seen && waiting.Message.KnownRevision > proof))
            {
                seen = waiting.Message.Tick;
                proof = waiting.Message.KnownRevision;
                previousOpen = waiting.Message.Details.ScrollOpen;
            }
            // A definitive rejection often returns the already accepted
            // state; resolve its matching local intent even if the bit itself
            // requires no new projection. Other requests never clear it.
            uint currentRevision = PublicScrollCurrentRevision(id);
            if (_byInstanceId.TryGetValue(id, out var requested) && requested.PrefabIndex == msg.PrefabIndex &&
                SupportsPublicScrolls && !PublicScrollRetired(id) && PublicScrollIsFreeNative(requested))
                _publicScrollReceipt.Resolve(msg.RequestId, ReferenceEquals(requested, _publicScrollRequestEntry),
                    msg.KnownRevision, Math.Max(currentRevision, proof), msg.Tick, seen, previousOpen, msg.Details.ScrollOpen);
            // Same serial may acknowledge a higher physical revision without
            // changing the presentation. It may never change the bit itself.
            if (msg.Tick == seen && previousOpen != msg.Details.ScrollOpen ||
                !WorldContentSlotPolicy.AcceptScrollSnapshot(SupportsPublicScrolls, server, msg.KnownRevision,
                    currentRevision, msg.Tick, seen, proof) || PublicScrollRetired(id)) return;
            if (ApplyPublicScrollReply(msg))
            {
                _pendingPublicScrolls.Remove(id);
                return;
            }
            // The authoritative bit may precede the restored item's native Awake.
            // Retain only a bounded set of exact current-route replies.
            if (_pendingPublicScrolls.Count < PendingPublicScrollLimit || _pendingPublicScrolls.ContainsKey(id))
                _pendingPublicScrolls[id] = new PendingPublicScroll { Message = msg };
        }

        private bool ApplyPublicScrollReply(ItemRequestMsg msg)
        {
            if (!_byInstanceId.TryGetValue(msg.InstanceId, out var e) || e.Item == null) return false;
            if (e.PrefabIndex != msg.PrefabIndex) return true;
            if (!PublicScrollReady(e)) return false;
            _publicScrollPages[msg.InstanceId] = new PublicScrollPage
                { Entry = e, Open = msg.Details.ScrollOpen, Sequence = msg.Tick, Revision = msg.KnownRevision };
            // Store accepted bit before applying native presentation: an
            // optional private reader may consult it in its Harmony seam.
            try
            {
                ItemComponents.ApplyInstruments(e.Item, new ItemDetails
                    { HasScroll = true, ScrollOpen = msg.Details.ScrollOpen, ScrollPage = 0 });
                return true;
            }
            catch (Exception ex)
            {
                _publicScrollPages.Remove(msg.InstanceId);
                Plugin.Logger?.LogWarning("[ItemSync] Public scroll projection pending: " + ex.Message);
                return false;
            }
        }

        private void RetryPublicScrollPresentations()
        {
            if (_pendingPublicScrolls.Count == 0 || Time.unscaledTime < _nextPublicScrollCheck) return;
            _nextPublicScrollCheck = Time.unscaledTime + .25f;
            _publicScrollRetry.Clear();
            foreach (var pair in _pendingPublicScrolls)
            {
                var m = pair.Value.Message;
                if (!PublicScrollReplyInCurrentRoute(m) ||
                    PublicScrollRetired(pair.Key) || m.KnownRevision < PublicScrollCurrentRevision(pair.Key) ||
                    ApplyPublicScrollReply(m)) _publicScrollRetry.Add(pair.Key);
            }
            foreach (int id in _publicScrollRetry) _pendingPublicScrolls.Remove(id);
            _publicScrollRetry.Clear();
        }

        private void CancelPublicScrollRequest()
        {
            _publicScrollRequestEntry = null;
            _publicScrollReceipt.Clear();
        }

        private void ForgetPublicScrollPresentation(int id, bool preserveCurrentFreeReply = false)
        {
            _publicScrollPages.Remove(id);
            if (_publicScrollRequestEntry != null && _publicScrollRequestEntry.InstanceId == id)
                CancelPublicScrollRequest();
            if (_pendingPublicScrolls.TryGetValue(id, out var pending))
            {
                uint current = PublicScrollCurrentRevision(id);
                // A server-confirmed free visual may precede its matching native
                // release state; keep that exact newer reply, never an old hand.
                if (pending.Message.KnownRevision < current ||
                    !preserveCurrentFreeReply && pending.Message.KnownRevision == current)
                    _pendingPublicScrolls.Remove(id);
            }
        }

        private void ForgetPublicScrollPresentationForItem(ShipItem item)
        {
            if (item is ShipItemScroll && _byItem.TryGetValue(item, out var e))
                ForgetPublicScrollPresentation(e.InstanceId);
        }

        internal void ObservePublicScrollRoute(uint bubble, uint epoch, uint leader)
        {
            bool changed = _publicScrollBubble != bubble || _publicScrollLeader != leader || _publicScrollEpoch != epoch;
            _publicScrollBubble = bubble; _publicScrollEpoch = epoch; _publicScrollLeader = leader;
            if (!changed) return;
            // Even the same bubble/leader can have split/remerged members.
            // Every epoch must re-prove route support and replay open rows;
            // absent rows are closed and cannot inherit an old world's bit.
            _publicScrollRouteSequence = 0;
            _publicScrollRouteEnabled = false;
            RetirePublicScrollPages();
        }

        private void RetirePublicScrollPages()
        {
            CancelPublicScrollRequest();
            _pendingPublicScrolls.Clear();
            if (_publicScrollPages.Count == 0) return;
            // Close old visible free pages, never alter held geometry.
            var old = new List<PublicScrollPage>(_publicScrollPages.Values);
            _publicScrollPages.Clear();
            foreach (var p in old)
                if (p.Open && PublicScrollIsFreeNative(p.Entry))
                    try { ItemComponents.ApplyInstruments(p.Entry.Item, new ItemDetails { HasScroll = true }); }
                    catch (Exception ex) { Plugin.Logger?.LogWarning("[ItemSync] Old scroll projection: " + ex.Message); }
        }

        private void ClearPublicScrollPresentations()
        {
            CancelPublicScrollRequest();
            _publicScrollPages.Clear();
            _pendingPublicScrolls.Clear();
            _publicScrollRetry.Clear();
            _publicScrollBubble = _publicScrollEpoch = _publicScrollLeader = _nextPublicScrollRequest = 0;
            _publicScrollRouteEnabled = false;
            _publicScrollRouteSequence = 0;
            _nextPublicScrollCheck = 0;
        }
    }
}
