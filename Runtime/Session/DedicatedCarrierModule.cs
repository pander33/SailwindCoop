using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal sealed class DedicatedCarrierModule : DedicatedSyncModuleBase
    {
        private const float QuoteSeconds = 8f, StatusSeconds = 2f;
        private const int ProjectionLimit = 1024;
        private readonly DedicatedClientSession _session;
        private CarrierQuoteRequestMsg _selection;
        private CarrierQuoteMsg _quote;
        private float _expires, _nextOpen, _nextStatus;
        private CarrierIntent _intent;
        private CarrierReceiptMsg _receipt;
        private int _slot = -1, _notFound, _successWithoutProjection;
        private Guid _player, _scope;
        private bool _statusRequested, _projectionWarning;
        private readonly Dictionary<int, CarrierPlacementMsg> _placements = new Dictionary<int, CarrierPlacementMsg>();
        private readonly Dictionary<int, uint> _applied = new Dictionary<int, uint>();
        private readonly List<int> _work = new List<int>();
        private int _projectCursor;
        public override string ModuleId => "core.paid_carrier";
        internal DedicatedCarrierModule(DedicatedClientSession session) => _session = session;

        private bool Connected => _session.SupportsAuthoritativeCargoCarrierFees && _session.IsConnected &&
            _session.State == DedicatedClientState.Playing && GameState.playing && !GameState.currentlyLoading;

        private static bool CanRequest => CoopBehaviour.Instance?.Items?.BaselineReady == true &&
            CoopBehaviour.Instance.WorldGameplayPaused == false;

        // Reserve the actor's empty hand only after explicit, durable approval.
        // An authoritative projection runs inside RemoteApply and bypasses this.
        internal bool BlocksLocalPickup => _intent?.Pending?.Withdraw == true && !_projectionWarning;

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            router.Register(MsgType.CarrierQuote, (msg, peer) =>
            { if (ValidServer(peer)) ReceiveQuote((CarrierQuoteMsg)msg); });
            router.Register(MsgType.CarrierReceipt, (msg, peer) =>
            { if (ValidServer(peer)) ReceiveReceipt((CarrierReceiptMsg)msg); });
            router.Register(MsgType.CarrierPlacement, (msg, peer) =>
            { if (ValidServer(peer)) ReceivePlacement((CarrierPlacementMsg)msg); });
        }

        private bool ValidServer(NetPeer peer) => _session.SupportsAuthoritativeCargoCarrierFees &&
            _session.IsServerPeer(peer) && !_session.ReceivingUnreliable &&
            _session.Bubbles.CurrentEnvelopeSenderNetId == 0;

        internal void Select(CargoCarrier carrier, ShipItem item, GoPointer pointer, bool withdraw)
        {
            try
            {
                if (!Connected || !CanRequest || !EnsureIntent())
                { Notify("Server cart is not ready. No fee was charged."); return; }
                if (_intent.Pending != null)
                { Notify("Still checking the previous cart move with the server."); return; }
                if (!withdraw && item != null && !ItemOwnership.CanStoreInPersonalCart(item))
                { ClearQuote(); Notify("Cannot store another player's protected item in your cart."); return; }
                if (CoopBehaviour.Instance.Items.TrySelectManagedCarrier(carrier, item, pointer, withdraw, out var input) == false)
                { ClearQuote(); Notify("Use the cart with free hands and select a synced item."); return; }

                input.WorldEpoch = _session.WorldEpoch;
                float now = Time.unscaledTime;
                if (now < _expires && SameSelection(input, _selection))
                {
                    if (_quote != null) Commit();
                    return;
                }
                input.RequestId = Guid.NewGuid();
                _selection = input;
                _quote = null;
                _expires = now + QuoteSeconds;
                _session.Send(input, DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex) { Plugin.Logger?.LogWarning("[Managed carrier] Cannot request cart fee: " + ex.Message); }
        }

        private static bool SameSelection(CarrierQuoteRequestMsg a, CarrierQuoteRequestMsg b) =>
            b != null && a.WorldEpoch == b.WorldEpoch && a.ItemId == b.ItemId && a.ItemRevision == b.ItemRevision &&
            a.PortId == b.PortId && a.Withdraw == b.Withdraw;

        private void ReceiveQuote(CarrierQuoteMsg msg)
        {
            if (!Connected || _intent?.Pending != null || _selection == null || _selection.RequestId != msg.RequestId ||
                _selection.WorldEpoch != _session.WorldEpoch || Time.unscaledTime >= _expires) return;
            if (msg.Code != CargoTxCode.Ok || msg.QuoteId == Guid.Empty || msg.Fee < 0 || msg.Currency > 3)
            {
                ClearQuote();
                Notify("Cart move unavailable. " + msg.Detail);
                return;
            }
            _quote = msg;
            _expires = Time.unscaledTime + QuoteSeconds;
            Notify("Cart fee: " + FeeLabel(msg.Fee, msg.Currency) + ". Repeat the same action to confirm.");
        }

        internal string FeeHint(CargoCarrier carrier, ShipItem item, bool withdraw)
        {
            if (_intent?.Pending != null) return "Checking the cart move";
            if (_quote == null || _selection == null || Time.unscaledTime >= _expires || carrier == null || item == null ||
                _selection.Withdraw != withdraw || _selection.PortId != carrier.portIndex) return "Server fee on selection";
            var save = item.GetComponent<SaveablePrefab>();
            return save != null && save.instanceId > 0 && _selection.ItemId == (uint)save.instanceId
                ? "Confirm: " + FeeLabel(_quote.Fee, _quote.Currency)
                : "Server fee on selection";
        }

        private void Commit()
        {
            var sel = _selection;
            var quote = _quote;
            ClearQuote();
            if (sel == null || quote == null || !EnsureIntent()) return;
            try
            {
                if (!_intent.Record(new CarrierIntent.Selection
                {
                    Request = sel.RequestId, Quote = quote.QuoteId, Item = sel.ItemId,
                    Revision = sel.ItemRevision, Port = sel.PortId, Withdraw = sel.Withdraw,
                    Fee = quote.Fee, Currency = quote.Currency
                })) return;
                _receipt = null;
                _statusRequested = _projectionWarning = false;
                _notFound = _successWithoutProjection = 0;
                _nextStatus = Time.unscaledTime + StatusSeconds;
                _session.Send(new CarrierCommitMsg { RequestId = sel.RequestId, QuoteId = quote.QuoteId, WorldEpoch = sel.WorldEpoch },
                    DeliveryMethod.ReliableOrdered);
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Managed carrier] Confirm failed: " + ex.Message);
                Notify("The cart move could not be confirmed locally. Check its server status.");
            }
        }

        private void ReceiveReceipt(CarrierReceiptMsg msg)
        {
            if (!Connected || !EnsureIntent() || msg.WorldEpoch != _session.WorldEpoch ||
                !(_intent.Pending is CarrierIntent.Selection pending) || pending.Request != msg.RequestId) return;
            if (msg.Code == CargoTxCode.Busy)
            { _statusRequested = false; _nextStatus = Time.unscaledTime + StatusSeconds; return; }
            if (msg.Code == CargoTxCode.NotFound && _receipt == null)
            {
                if (!_statusRequested || ++_notFound < 3)
                { _statusRequested = false; return; }
            }
            if (msg.Code != CargoTxCode.Ok)
            {
                if (_receipt != null) return; // a delayed status failure cannot erase proof of commit
                Resolve(msg.RequestId, "Cart move not completed. " + msg.Detail);
                return;
            }
            if (msg.OperationId == 0 || msg.ItemId != pending.Item || msg.ItemRevision <= pending.Revision ||
                msg.Fee != pending.Fee || msg.Currency != pending.Currency)
                return;
            if (_receipt != null && (_receipt.OperationId != msg.OperationId || _receipt.ItemRevision != msg.ItemRevision)) return;
            if (_statusRequested) ++_successWithoutProjection;
            _statusRequested = false;
            _receipt = msg;
            CompleteIfProjected();
        }

        private void ReceivePlacement(CarrierPlacementMsg msg)
        {
            if (msg == null || msg.WorldEpoch == 0 || msg.WorldEpoch != _session.WorldEpoch ||
                msg.ActorNetId == 0 || msg.Item == null || msg.Item.InstanceId <= 0 ||
                msg.Item.PrefabIndex <= 0 || msg.Item.Revision == 0 || msg.Item.Kind != (byte)NetObjKind.Item ||
                !msg.Item.IsBaselineItem || !msg.Item.IsSnapshot || msg.Item.CrateId != 0 ||
                msg.Item.InventorySlot != -1 || msg.Item.CargoPort < -1 ||
                msg.Item.CargoPort > CarrierQuoteRequestMsg.MaxCarrierId ||
                (msg.Item.CargoPort >= 0 ? msg.Item.HolderNetId != 0 : msg.Item.HolderNetId != msg.ActorNetId))
                return;
            int id = msg.Item.InstanceId;
            if (_applied.TryGetValue(id, out uint applied) && msg.Item.Revision <= applied) return;
            if (_placements.TryGetValue(id, out var prior) && prior.Item.Revision >= msg.Item.Revision) return;
            if (prior == null && _placements.Count >= ProjectionLimit) return; // no off-world instantiate under pressure
            _placements[id] = msg;
            FlushPlacements();
        }

        internal uint PendingRevision(int itemId) =>
            _placements.TryGetValue(itemId, out var msg) ? msg.Item.Revision : 0;

        private float _nextProject;
        private void FlushPlacements()
        {
            var items = CoopBehaviour.Instance?.Items;
            if (!Connected || items?.BaselineReady != true || Time.unscaledTime < _nextProject || _placements.Count == 0) return;
            _nextProject = Time.unscaledTime + .12f;
            _work.Clear();
            _work.AddRange(_placements.Keys);
            int budget = Math.Min(24, _work.Count);
            for (int i = 0; i < budget; i++)
            {
                if (_projectCursor >= _work.Count) _projectCursor = 0;
                int id = _work[_projectCursor++];
                var state = _placements[id];
                try
                {
                    if (!items.TryProjectManagedCarrier(state)) continue;
                    if (_applied.Count >= ProjectionLimit && !_applied.ContainsKey(id)) _applied.Clear();
                    _applied[id] = state.Item.Revision;
                    _placements.Remove(id);
                }
                catch (Exception ex) { Plugin.Logger?.LogWarning("[Managed carrier] Awaiting projection: " + ex.Message); }
            }
            _work.Clear();
        }

        private void CompleteIfProjected()
        {
            if (_receipt == null) return;
            int id = (int)_receipt.ItemId;
            uint revision = _receipt.ItemRevision;
            var items = CoopBehaviour.Instance?.Items;
            if ((_applied.TryGetValue(id, out uint actual) && actual >= revision) ||
                (items != null && items.GetTrackedRevision(id) > revision) ||
                (_session.ItemLedger.TryGet((uint)id, out var record) && record.IsTombstone &&
                    record.Revision >= revision))
            {
                Resolve(_receipt.RequestId, "Cargo moved. Cart fee: " + FeeLabel(_receipt.Fee, _receipt.Currency) + ".");
            }
            else if (_successWithoutProjection >= 3)
            {
                if (!_placements.ContainsKey(id))
                    Resolve(_receipt.RequestId, "The server completed the cart move. Reopen the cart if its view has not updated.");
                else if (!_projectionWarning)
                {
                    // A scene which cannot materialize the approved object must not
                    // permanently disable local pickup or silently journal it as placed.
                    _projectionWarning = true;
                    Notify("The server completed the cart move, but this view has not updated. Reconnect if the cargo is missing.");
                }
            }
        }

        public override void OnFrameTick(float dt)
        {
            if (!Connected) return;
            FlushPlacements();
            if (!EnsureIntent()) return;
            if (_selection != null && Time.unscaledTime >= _expires) ClearQuote();
            CompleteIfProjected();
            if (_intent.Pending == null || Time.unscaledTime < _nextStatus) return;
            _nextStatus = Time.unscaledTime + (_projectionWarning ? 8f : StatusSeconds);
            _statusRequested = true;
            _session.Send(new CarrierStatusMsg { RequestId = _intent.Pending.Request, WorldEpoch = _session.WorldEpoch },
                DeliveryMethod.ReliableOrdered);
        }

        private bool EnsureIntent()
        {
            Guid scope = TradeWorldIdentity.DeriveDedicated(_session.WorldId, _session.WorldEpoch);
            Guid player = _session.PlayerId;
            int slot = LocalInstanceSlot.CurrentSlot;
            if (scope == Guid.Empty || player == Guid.Empty || slot < 0) return false;
            if (_intent != null && _slot == slot && _scope == scope && _player == player) return true;
            if (Time.unscaledTime < _nextOpen) return false;
            try
            {
                _intent = CarrierIntent.Open(Application.persistentDataPath, slot, scope, player, _session.WorldEpoch);
                _slot = slot; _scope = scope; _player = player;
                _nextStatus = 0; _statusRequested = _projectionWarning = false; _notFound = _successWithoutProjection = 0;
                return true;
            }
            catch (Exception ex)
            {
                _nextOpen = Time.unscaledTime + 3f;
                Plugin.Logger?.LogWarning("[Managed carrier] Cannot verify local intent: " + ex.Message);
                return false;
            }
        }

        private void Resolve(Guid id, string text)
        {
            try
            {
                if (!_intent.Resolve(id)) return;
                _receipt = null;
                _statusRequested = _projectionWarning = false;
                _notFound = _successWithoutProjection = 0;
                Notify(text);
                if (CargoStorageUI.instance != null &&
                    ItemComponents.Read<CargoCarrier>(CargoStorageUI.instance, "currentCarrier") is CargoCarrier carrier &&
                    carrier != null && carrier.cargo != null) CargoStorageUI.instance.UpdateButtons();
            }
            catch (Exception ex)
            {
                Plugin.Logger?.LogWarning("[Managed carrier] Cannot resolve local intent: " + ex.Message);
            }
        }

        private static string FeeLabel(int fee, byte currency) => fee == 0 ? "free" : fee + " " + PlayerGold.GetCurrencyName(currency);
        private static void Notify(string text)
        {
            if (NotificationUi.instance != null) NotificationUi.instance.ShowNotification(text);
        }

        private void ClearQuote() { _selection = null; _quote = null; _expires = 0; }

        public override void OnTeardown()
        {
            ClearQuote();
            _intent = null; _receipt = null;
            _placements.Clear(); _applied.Clear(); _work.Clear(); _projectCursor = 0;
            _nextOpen = _nextStatus = _nextProject = 0;
            _statusRequested = _projectionWarning = false; _notFound = _successWithoutProjection = 0;
        }
    }
}
