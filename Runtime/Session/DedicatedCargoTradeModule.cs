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
        private Guid _intentScope, _intentPlayer;
        private int _intentSlot;
        private float _nextOpen, _nextStatus;
        private int _notFound;
        private bool _statusRequested;
        private CargoTradeQuoteRequestMsg _input;
        private CargoTradeQuoteMsg _quote;
        private EconomyUI _ui;
        private bool _buy, _economyOverhaul;
        private int _shownCost;
        private float _expires;
        public override string ModuleId => "core.cargo_trade";

        internal DedicatedCargoTradeModule(DedicatedClientSession session) => _session = session;

        public override void RegisterPackets(DedicatedPacketRouter router)
        {
            // Only direct Dedicated packets go through this router. Relayed peer game
            // messages are dispatched separately and cannot complete a cargo intent.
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

        private bool Connected => _session.SupportsAuthoritativeCargoTrade && _session.IsConnected &&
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

        internal void Select(EconomyUI ui, bool buy, bool economyOverhaul = false)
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
            if (!ReadSelection(ui, buy, economyOverhaul, out var input, out int price, out string error))
            {
                ClearQuote();
                AuthoritativeCargoTradePatches.Notify(error);
                return;
            }

            float now = Time.unscaledTime;
            if (now < _expires && _ui == ui && _buy == buy && _economyOverhaul == economyOverhaul && SameSelection(input, _input))
            {
                if (_quote != null) Commit();
                return;
            }
            input.RequestId = Guid.NewGuid();
            _input = input;
            _quote = null;
            _ui = ui;
            _buy = buy;
            _economyOverhaul = economyOverhaul;
            _shownCost = price;
            _expires = now + 8f;
            _session.Send(input, DeliveryMethod.ReliableOrdered);
        }

        private static bool ReadSelection(EconomyUI ui, bool buy, bool eo, out CargoTradeQuoteRequestMsg request,
            out int price, out string error) => eo ? EconomyOverhaulCompat.ReadCargoPilotSelection(ui, buy, out request, out price, out error) :
                AuthoritativeCargoTradePatches.TryRead(ui, buy, out request, out price, out error);

        private static bool SameSelection(CargoTradeQuoteRequestMsg a, CargoTradeQuoteRequestMsg b) =>
            b != null && a.PortId == b.PortId && a.Currency == b.Currency &&
            a.Buys.SequenceEqual(b.Buys) && a.Sales.SequenceEqual(b.Sales);

        private void ReceiveQuote(CargoTradeQuoteMsg msg)
        {
            if (!EnsureIntent() || _intent.Pending || _input == null || _input.RequestId != msg.RequestId ||
                Time.unscaledTime >= _expires) return;
            if (msg.Code != CargoTxCode.Ok || msg.QuoteId == Guid.Empty ||
                (_buy ? msg.NetCost < 0 : msg.NetCost > 0))
            {
                ClearQuote();
                AuthoritativeCargoTradePatches.Notify("Trade unavailable: " + msg.Detail);
                return;
            }
            // No background confirmations after closing the book or changing selection.
            if (!CanTradeNow() || !ReadSelection(_ui, _buy, _economyOverhaul, out var current, out var price, out _) ||
                !SameSelection(current, _input))
            {
                ClearQuote();
                return;
            }
            _quote = msg;
            _expires = Time.unscaledTime + 8f;
            // EO's visible book price and its internal trade batch can differ;
            // require explicit acknowledgement of the exact pilot server amount.
            if (!_economyOverhaul && msg.NetCost == _shownCost && msg.NetCost == price) Commit();
            else AuthoritativeCargoTradePatches.Notify(
                (_buy ? "Server price: " : "Server payout: ") + Math.Abs((long)msg.NetCost) +
                " local coins. Press the same trade button again to confirm.");
        }

        private void Commit()
        {
            if (_quote == null || _input == null || _intent == null) return;
            var quote = _quote;
            ClearQuote();
            try
            {
                if (!_intent.Record(quote.RequestId, quote.QuoteId, quote.NetCost)) return;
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
            if (msg.Code == CargoTxCode.Ok && (msg.OperationId == 0 || msg.NetCost != _intent.NetCost)) return;
            _statusRequested = false;
            try
            {
                if (!_intent.Resolve(msg.RequestId)) return;
            }
            catch (Exception e)
            {
                Plugin.Logger?.LogWarning("[Cargo trade] Cannot close the local intent: " + e.Message);
                return;
            }
            // A receipt confirms the outcome only. Normal server wallet, market and item
            // snapshots project all state, including after reconnect. Never run the vanilla action.
            AuthoritativeCargoTradePatches.Notify(msg.Code == CargoTxCode.Ok
                ? "Trade confirmed by the server."
                : msg.Code == CargoTxCode.NotFound ? "No completed trade was found. Request a fresh quote if needed."
                : "Trade not completed: " + msg.Detail);
            if (EconomyUI.instance != null && EconomyUI.instance.uiActive)
                EconomyUI.instance.RefreshPage();
        }

        public override void OnFrameTick(float dt)
        {
            if (_input != null && (Time.unscaledTime >= _expires || _ui == null || !_ui.uiActive)) ClearQuote();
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
            _expires = 0f;
        }

        public override void OnTeardown()
        {
            _intent = null;
            _intentScope = _intentPlayer = Guid.Empty;
            _nextOpen = _nextStatus = 0f;
            _statusRequested = false;
            _notFound = 0;
            ClearQuote();
        }
    }
}
