using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Money between players. The WorldServer owns every balance; <c>PlayerGold.currency</c> shows the
    /// personal or the crew wallet. Local changes go to the server as deltas, its snapshots come back.
    /// The giver sends <see cref="MoneyTransferMsg"/>, the server moves the money and tells the receiver.
    ///
    /// Handing money over in person adds <see cref="MoneyOfferMsg"/> in front of that: the giver
    /// announces what it holds out, the other player takes it, and only then the giver sends the
    /// transfer. An offer moves no money, so a lost or stale one costs nothing.
    /// </summary>
    public sealed class WalletSync
    {
        public static WalletSync Instance { get; private set; }

        public string WalletText { get; private set; } = "—";

        internal WalletSync() { Instance = this; }

        /// <summary>The local wallet exists: a world is loaded on this machine.</summary>
        public static bool Ready => PlayerGold.currency != null && GameState.playing;

        public static int CurrencyCount => PlayerGold.currency != null ? PlayerGold.currency.Length : 0;

        public static int Balance(int currency)
        {
            return currency >= 0 && currency < CurrencyCount ? PlayerGold.currency[currency] : 0;
        }

        /// <summary>Requests a transfer. Null means no local error, not confirmed receipt.</summary>
        public string Give(uint toNetId, int currency, int amount)
        {
            try
            {
                if (!SessionGateway.IsGameplayConnected()) return "No active session";
                if (Shared && IsDedicatedTeammate(toNetId)) return "The crew shares one wallet";
                if (!Ready || currency < 0 || currency >= CurrencyCount) return "Your wallet is not loaded yet";
                uint myNetId = SessionGateway.LocalNetId();
                if (toNetId == myNetId) return "Pick another player";
                if (amount <= 0) return "Enter an amount above zero";
                string unit = PlayerGold.GetCurrencyName(currency);
                if (PlayerGold.currency[currency] < amount)
                    return "You have only " + PlayerGold.currency[currency] + " " + unit;

                var msg = new MoneyTransferMsg
                {
                    FromNetId = myNetId, ToNetId = toNetId, Currency = (byte)currency, Amount = amount,
                };
                if (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsHandTransfers == true)
                    return "This world requires a confirmed hand offer.";
                // Same reliable channel as earlier wallet changes. A delayed
                // native expense cannot be overtaken by this transfer.
                FlushDedicatedDelta();
                if (Runtime.CoopBehaviour.Instance?.Dedicated?.SendWalletTransfer(msg) != true)
                    return "The connection closed before the transfer was sent.";
                Remember("transfer requested: " + amount + " " + unit + " to " + SessionGateway.GetPlayerName(toNetId) + " (" + toNetId + ")");
                return null;
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Wallet] Give: " + e);
                return "Could not give money: " + e.Message;
            }
        }

        public void OnMoneyTransfer(MoneyTransferMsg msg)
        {
            try { if (SessionGateway.IsDedicatedPlaying) Receive(msg); }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnMoneyTransfer: " + e); }
        }

        // The balance itself comes with the server's wallet snapshot, which can arrive before Ready.
        private void Receive(MoneyTransferMsg msg)
        {
            int currency = msg.Currency;
            if (!Ready || currency >= CurrencyCount)
            {
                if (msg.Returned)
                    Plugin.Logger.LogWarning("[Wallet] role=Client returned money could not be shown: " + msg.Amount + " cur=" + currency);
                return;
            }
            string unit = PlayerGold.GetCurrencyName(currency);
            string text = msg.Returned
                ? "The server did not complete that transfer. No money was taken for it."
                : SessionGateway.GetPlayerName(msg.FromNetId) + " gave you " + msg.Amount + " " + unit + ".";
            if (NotificationUi.instance != null) { try { NotificationUi.instance.ShowNotification(text); } catch { } }
            if (MoneyNotification.instance != null) { try { MoneyNotification.instance.PlayNotif(msg.Amount, currency); } catch { } }
            if (!msg.Returned && UISoundPlayer.instance != null) { try { UISoundPlayer.instance.PlayGoldSound(); } catch { } }
            Remember((msg.Returned ? "got back " : "received ") + msg.Amount + " " + unit +
                     (msg.Returned ? " (to " + msg.ToNetId + ")" : " from " + SessionGateway.GetPlayerName(msg.FromNetId) + " (" + msg.FromNetId + ")"));
        }

        // Hand to hand

        private struct Incoming
        {
            public MoneyOfferTerms Terms;
            public float At;
        }

        private const float OfferRepeatSecs = 1f;     // an offer is repeated while the hand is out
        private const float OfferChangeSecs = 0.15f;  // a changing amount is sent no more often than this

        private readonly Dictionary<uint, Incoming> _incoming = new Dictionary<uint, Incoming>();
        private bool _offerActive;
        private bool _offerDirty;
        private bool _offerTaken;
        private uint _offerTo;
        private float _offerSentAt, _offerStartedAt, _offerStatusAt;
        private MoneyOfferTerms _offerTerms, _publishedOffer;
        private MoneyOfferKind? _offerStatus;

        private bool UsesExactOffer() =>
            SessionGateway.IsDedicatedPlaying && Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsExactMoneyOffers == true;

        internal MoneyOfferDeliveryState GetOfferDeliveryState(uint target)
        {
            if (!_offerActive || target != _offerTo) return MoneyOfferDeliveryState.Unavailable;
            float now = Time.unscaledTime;
            return _offerTerms.DeliveryState(now - _offerStartedAt, _offerStatus, now - _offerStatusAt);
        }

        private void ObserveOfferStatus(MoneyOfferMsg reply)
        {
            float now = Time.unscaledTime;
            if (!_offerActive || !_offerTerms.MatchesStatus(reply, _offerTo, _publishedOffer.Generation, now - _offerSentAt))
                return;
            _offerStatus = reply.Kind;
            _offerStatusAt = now;
        }

        /// <summary>The local player holds out money. Call every frame while the hand is out.</summary>
        public void HoldOffer(uint toNetId, int currency, int amount)
        {
            bool exact = UsesExactOffer();
            if (amount <= 0 || currency < 0 || currency >= CurrencyCount ||
                currency > byte.MaxValue || (exact && currency >= 4)) { DropOffer(); return; }
            float now = Time.unscaledTime;
            if (_offerActive && (_offerTo != toNetId || exact != (_offerTerms.Generation != Guid.Empty))) DropOffer();
            bool first = !_offerActive;
            if (first || _offerTerms.Currency != currency || _offerTerms.Amount != amount)
            {
                _offerTerms = new MoneyOfferTerms(exact ? Guid.NewGuid() : Guid.Empty, (byte)currency, amount);
                _offerStartedAt = now;
                _offerStatus = null;
                _offerDirty = true;
            }
            _offerActive = true;
            _offerTo = toNetId;
            float since = now - _offerSentAt;
            if (first || since >= OfferRepeatSecs || _offerDirty && since >= OfferChangeSecs)
            {
                _offerSentAt = now;
                _offerDirty = false;
                _publishedOffer = _offerTerms;
                SendOffer(exact ? MoneyOfferKind.OfferExact : MoneyOfferKind.Offer, toNetId, _publishedOffer);
            }
            if (SessionGateway.IsDedicatedPlaying)
                Runtime.CoopBehaviour.Instance?.Dedicated?.ConfirmCurrentHandOffer(this);
        }

        /// <summary>The local player lowered the hand.</summary>
        public void DropOffer()
        {
            if (!_offerActive) return;
            _offerActive = false;
            var withdrawn = _publishedOffer;
            _publishedOffer = default;
            SendOffer(withdrawn.Generation == Guid.Empty ? MoneyOfferKind.Withdraw : MoneyOfferKind.WithdrawExact,
                _offerTo, new MoneyOfferTerms(withdrawn.Generation, withdrawn.Currency, 0));
        }

        /// <summary>True once after the other player took what the local player held out.</summary>
        public bool ConsumeOfferTaken()
        {
            bool taken = _offerTaken;
            _offerTaken = false;
            return taken;
        }

        /// <summary>What that player is holding out to the local player right now.</summary>
        public bool TryGetOffer(uint fromNetId, out int currency, out int amount)
        {
            bool ready = TryGetOffer(fromNetId, out MoneyOfferTerms terms);
            currency = terms.Currency;
            amount = terms.Amount;
            return ready;
        }

        internal bool TryGetOffer(uint fromNetId, out MoneyOfferTerms terms)
        {
            terms = default;
            if (!_incoming.TryGetValue(fromNetId, out var offer)) return false;
            if (Time.unscaledTime - offer.At > MoneyOfferTerms.LifetimeSeconds)
            {
                _incoming.Remove(fromNetId);
                return false;
            }
            terms = offer.Terms;
            return terms.Currency < CurrencyCount;
        }

        /// <summary>The local player takes what that player holds out.</summary>
        public void Take(uint fromNetId)
        {
            if (TryGetOffer(fromNetId, out MoneyOfferTerms terms)) TakeDisplayedOffer(fromNetId, terms);
        }

        internal bool TakeDisplayedOffer(uint fromNetId, MoneyOfferTerms shown)
        {
            if (!TryGetOffer(fromNetId, out MoneyOfferTerms current) || !current.Same(shown)) return false;
            _incoming.Remove(fromNetId);
            SendOffer(shown.Generation == Guid.Empty ? MoneyOfferKind.Take : MoneyOfferKind.TakeExact, fromNetId, shown);
            Plugin.Logger.LogInfo("[Wallet] role=" + WalletRoleLabel + " takes the offer of " + fromNetId);
            return true;
        }

        private void SendOffer(MoneyOfferKind kind, uint toNetId, MoneyOfferTerms terms)
        {
            if (!SessionGateway.IsGameplayConnected()) return;
            var msg = new MoneyOfferMsg
            {
                FromNetId = SessionGateway.LocalNetId(), ToNetId = toNetId, Kind = kind,
                Currency = terms.Currency, Amount = terms.Amount, Generation = terms.Generation,
            };
            if (SessionGateway.IsDedicatedPlaying &&
                Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsHandTransfers == true)
                Runtime.CoopBehaviour.Instance.Dedicated.SendHandOffer(msg);
            else SessionGateway.Send(msg, DeliveryMethod.ReliableOrdered);
        }

        internal bool CanConfirmHandTransfer(HandTransferWire.Control authorization) =>
            _offerActive && _offerTo == authorization.Other && Ready &&
            CanHandTransferTo(_offerTo) && authorization.Currency < CurrencyCount &&
            PlayerGold.currency[authorization.Currency] >= authorization.Amount &&
            _offerTerms.AllowsTake(authorization.Terms, _publishedOffer.Generation, Time.unscaledTime - _offerSentAt) &&
            GetOfferDeliveryState(_offerTo) == MoneyOfferDeliveryState.Received;

        internal void RetireConfirmedHandOffer()
        {
            _offerActive = false;
            _offerTaken = true;
        }

        public void OnMoneyOffer(MoneyOfferMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (!SessionGateway.IsDedicatedPlaying) return;
                if (msg.IsExact &&
                    (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsExactMoneyOffers != true ||
                     !SessionGateway.IsServerPushInDedicated(fromPeer))) return;

                if (msg.FromNetId == 0 || msg.FromNetId == msg.ToNetId ||
                    msg.ToNetId != SessionGateway.LocalNetId()) return;
                switch (msg.Kind)
                {
                    case MoneyOfferKind.Offer:
                    case MoneyOfferKind.OfferExact:
                        if (!Ready || !msg.Terms.IsDisplayable || msg.Currency >= CurrencyCount) break;
                        if (!msg.IsExact && TryGetOffer(msg.FromNetId, out MoneyOfferTerms existing) &&
                            existing.Generation != Guid.Empty) break; // an exact offer cannot silently downgrade
                        _incoming[msg.FromNetId] = new Incoming { Terms = msg.Terms, At = Time.unscaledTime };
                        if (msg.IsExact) SendOffer(MoneyOfferKind.ReceivedExact, msg.FromNetId, msg.Terms);
                        break;
                    case MoneyOfferKind.ReceivedExact:
                    case MoneyOfferKind.UnavailableExact:
                    case MoneyOfferKind.UpgradeRequiredExact:
                        ObserveOfferStatus(msg);
                        break;
                    case MoneyOfferKind.Withdraw:
                    case MoneyOfferKind.WithdrawExact:
                        if (_incoming.TryGetValue(msg.FromNetId, out var received) &&
                            received.Terms.Generation == msg.Generation)
                            _incoming.Remove(msg.FromNetId);
                        break;
                    case MoneyOfferKind.Take:
                    case MoneyOfferKind.TakeExact:
                        if (Runtime.CoopBehaviour.Instance?.Dedicated?.SupportsHandTransfers == true) break;
                        if (!_offerActive || _offerTo != msg.FromNetId ||
                            !_offerTerms.AllowsTake(msg.Terms, _publishedOffer.Generation, Time.unscaledTime - _offerSentAt) ||
                            (msg.IsExact && GetOfferDeliveryState(msg.FromNetId) != MoneyOfferDeliveryState.Received)) break;
                        _offerActive = false;
                        _offerTaken = true;
                        string refused = Give(msg.FromNetId, _offerTerms.Currency, _offerTerms.Amount);
                        string text = refused ?? "Transfer requested: " + _offerTerms.Amount + " " + PlayerGold.GetCurrencyName(_offerTerms.Currency) +
                                                 " to " + SessionGateway.GetPlayerName(msg.FromNetId) + ".";
                        try
                        {
                            NotificationUi nui = NotificationUi.instance;
                            if (nui != null) nui.ShowNotification(text);
                        }
                        catch { }
                        break;
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnMoneyOffer: " + e); }
        }

        /// <summary>A player left: their offer and the offer made to them are gone.</summary>
        public void ClearRemoteActor(uint netId)
        {
            _incoming.Remove(netId);
            if (_offerActive && _offerTo == netId) _offerActive = false;
        }

        // Dedicated receives the shared-wallet policy from the server with each wallet state.
        private const uint DedicatedSharedSeqFlag = 0x80000000u;
        private struct DedicatedPendingDelta
        {
            internal uint Seq;
            internal bool WasShared;
            internal int[] Delta;
            internal ITradeBookPayment CrewBook;
        }
        private int[] _dedicatedBaseline;
        private bool _dedicatedShared;
        internal bool HasUnsettledAdminBodyFlight=>_dedicatedPending.Count!=0;
        private readonly List<DedicatedPendingDelta> _dedicatedPending = new List<DedicatedPendingDelta>();
        private uint _seq;
        private WalletStateMsg _waiting;  // arrived before the wallet existed
        private readonly HeldTrades<ShipItem> _held = new HeldTrades<ShipItem>();
        private static double Now => System.Diagnostics.Stopwatch.GetTimestamp() / (double)System.Diagnostics.Stopwatch.Frequency;

        internal void BindTradeItem(ShipItem item, int id) => _held.Bind(item, id);

        internal static void PublishCargoPurchases(int[] before, ShipItem[] items, ITradeBookCut<ShipItem> crewBook=null)
        {
            if (items == null || items.Length == 0) return;
            var delta = CargoTradeDifference(before);
            bool paid = Array.Exists(delta, n => n < 0);
            if (SessionGateway.IsDedicatedPlaying && paid && items.Length > WalletDeltaMsg.MaxTradeItems)
            {
                ReversePersonalCargoTrade(delta);
                Runtime.CoopBehaviour.Notice("Trade too large to confirm. Please rejoin to check your inventory.");
                return;
            }
            var sync = ItemSync.Instance;
            if (paid)
                foreach (var item in items) sync?.MarkWalletTrade(item, false);
            // A leader scans the entire batch and can replace colliding IDs. A follower
            // creates a pending author request per item. Capture IDs only after that.
            if (SessionGateway.IsBubbleLeader()) sync?.NotifyClientAuthored(items[0]);
            else foreach (var item in items) sync?.NotifyClientAuthored(item);
            Instance?.RecordTrade(before, false, items, crewBook:crewBook);
        }

        internal static void PublishCargoSales(int[] before, ShipItem[] items, int[] ids, int[] prefabs,
            bool saveTradeSale = true, ITradeBookCut<ShipItem> crewBook=null)
        {
            if (items == null || items.Length == 0) return;
            if (SessionGateway.IsDedicatedPlaying && before != null && items.Length > WalletDeltaMsg.MaxTradeItems)
            {
                var delta = CargoTradeDifference(before);
                if (Array.Exists(delta, n => n > 0)) ReversePersonalCargoTrade(delta);
                Runtime.CoopBehaviour.Notice("Trade too large to confirm. Please rejoin to check your inventory.");
                return;
            }
            try { Instance?.RecordTrade(before, true, items, ids, crewBook); }
            finally
            {
                var sync = ItemSync.Instance;
                if (sync != null)
                {
                    for (int i = 0; i < items.Length; i++)
                        sync.NotifySold(items[i], ids[i], prefabs[i], saveTradeSale: saveTradeSale, flushLeader: false);
                    sync.FlushLeaderSales();
                    if (!saveTradeSale) sync.FlushTradeSales();
                }
            }
        }

        internal bool HasNativeCargoBatch(Guid batch) => _held.HasBatch(batch);
        internal bool NativePurchaseWaitsForFunds(Guid batch) =>
            _held.WaitsForPurchaseFunds(batch, _dedicatedBaseline, _dedicatedShared);
        internal bool NativePurchaseFundsExpired(Guid batch) => _held.PurchaseFundsExpired(batch, Now);
        internal uint[] BoundNativeCargoSaleIds(Guid batch, out bool expired) => _held.BoundSaleIds(batch, Now, out expired);
        internal void ResolveNativeCargoBatch(Guid batch,bool accepted)=>_held.ResolveBatch(batch,accepted);

        // Only a direct server WAL result can mark an in-flight crew projection.
        internal void ObserveNativeBookReceipt(OperationReceiptMsg r)
        {
            if(r==null||r.ClientRequestGuid==Guid.Empty)return;
            foreach(var pending in _dedicatedPending) pending.CrewBook?.Observe(r.ClientRequestGuid,r.Status,r.OperationId);
        }

        internal void RecordTrade(int[] before, bool sale, ShipItem[] items, int[] capturedIds = null,
            ITradeBookCut<ShipItem> crewBook=null, Guid cargoBatch=default)
        {
            if (!SessionGateway.IsDedicatedPlaying || items.Length == 0 || CargoTradeCapture.Active ||
                InteractionContext.Suppressed || before == null) return;
            var delta = CargoTradeDifference(before);
            if (!Array.Exists(delta, n => sale ? n > 0 : n < 0)) return;
            if (items.Length > WalletDeltaMsg.MaxTradeItems)
            {
                ReversePersonalCargoTrade(delta);
                Runtime.CoopBehaviour.Notice("Trade too large to confirm. Please rejoin to check your inventory.");
                return;
            }
            var ids = new uint[items.Length];
            for (int i = 0; i < items.Length; i++)
            {
                var item = items[i];
                ItemSync.Instance?.MarkWalletTrade(item, sale);
                if (ItemSync.Instance?.AwaitsServerItem(item) == true) continue;
                int id = capturedIds != null ? capturedIds[i] :
                    (item != null ? item.GetComponent<SaveablePrefab>()?.instanceId ?? 0 : 0);
                if (id > 0) ids[i] = (uint)id;
            }
            _dedicatedBaseline ??= _held.WithoutPending(before, _dedicatedShared);
            _held.Add(delta, sale, _dedicatedShared, Now + 15, items, ids, cargoBatch, crewBook);
        }

        private Runtime.CoopLog.Repeat _tickFailures;

        /// <summary>The crew uses a shared wallet right now.</summary>
        public bool Shared => SessionGateway.IsDedicatedPlaying && _dedicatedShared;

        internal bool CanHandTransferTo(uint toNetId)
            => !Shared || !IsDedicatedTeammate(toNetId);

        private static bool IsDedicatedTeammate(uint netId)
        {
            var coop = Runtime.CoopBehaviour.Instance;
            var ded = coop != null ? coop.Dedicated : null;
            var roster = ded != null ? ded.LatestCrewRoster : null;
            if (roster == null) return true;
            if (roster.CrewMode == 1) return true;
            if (roster.Members == null) return false;
            for (int i = 0; i < roster.Members.Length; i++)
            {
                if (roster.Members[i] != null && roster.Members[i].Online && roster.Members[i].OnlineNetId == netId)
                    return true;
            }
            return false;
        }

        /// <summary>What the local character profile stores as its money.</summary>
        public static int[] WalletForProfile => PlayerGold.currency;

        public void Tick()
        {
            try
            {
                if (SessionGateway.IsDedicatedPlaying) TickDedicated();
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Wallet] Tick failed", e, ref _tickFailures); }
        }

        public void OnWalletState(WalletStateMsg msg)
        {
            try
            {
                if (!SessionGateway.IsDedicatedPlaying && !SessionGateway.IsDedicatedCatchingUp) return;
                if (msg == null || msg.Currency == null) return;
                if (SessionGateway.IsDedicatedPlaying && Ready &&
                    Runtime.CoopBehaviour.Instance?.Dedicated?.HoldsNativeRescueWallet != true)
                {
                    _waiting = null;
                    FlushDedicatedDelta();
                    _dedicatedShared = msg.Shared;
                    ApplyDedicatedSnapshot(msg);
                }
                else _waiting = msg;
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Wallet] OnWalletState: " + e); }
        }

        private void TickDedicated()
        {
            if (!Ready || Runtime.CoopBehaviour.Instance?.Dedicated?.HoldsNativeRescueWallet == true) return;
            if (_waiting != null)
            {
                WalletStateMsg waiting = _waiting;
                _waiting = null;
                FlushDedicatedDelta();
                _dedicatedShared = waiting.Shared;
                if (waiting.Currency != null)
                    ApplyDedicatedSnapshot(waiting);
            }
            FlushDedicatedDelta();
        }

        internal void FlushDedicatedDelta()
        {
            if (!Ready || Runtime.CoopBehaviour.Instance?.Dedicated?.HoldsNativeRescueWallet == true) return;
            int[] wallet = PlayerGold.currency;
            if (wallet == null) return;
            while (_held.Take(Now, out var trade, out bool expired, _dedicatedBaseline, _dedicatedShared))
            {
                if (expired)
                {
                    if (trade.Shared == _dedicatedShared) ReversePersonalCargoTrade(trade.Delta);
                    Runtime.CoopBehaviour.Notice("Trade item was not confirmed. Please rejoin to check your inventory.");
                    continue;
                }
                if (trade.Shared == _dedicatedShared && _dedicatedBaseline != null)
                    for (int i = 0; i < trade.Delta.Length && i < _dedicatedBaseline.Length; i++)
                        _dedicatedBaseline[i] += trade.Delta[i];
                SendDedicatedDelta(trade.Delta, trade.Shared, trade);
            }
            int[] seen = _held.WithoutPending(wallet, _dedicatedShared);
            if (_dedicatedBaseline == null)
            {
                _dedicatedBaseline = seen;
                return;
            }
            if (Same(seen, _dedicatedBaseline)) return;
            var delta = new int[seen.Length];
            for (int i = 0; i < seen.Length; i++)
                delta[i] = seen[i] - (i < _dedicatedBaseline.Length ? _dedicatedBaseline[i] : 0);
            _dedicatedBaseline = seen;
            SendDedicatedDelta(delta, _dedicatedShared);
        }

        private void SendDedicatedDelta(int[] delta, bool wasShared, HeldTrades<ShipItem>.Trade trade = null)
        {
            _seq = (_seq + 1u) & 0x7FFFFFFFu;
            if (_seq == 0u) _seq = 1u;
            var pending=new DedicatedPendingDelta { Seq = _seq, WasShared = wasShared, Delta = delta };
            // Canonical IDs now exist. A bad optional projection must not swallow a payment.
            if(trade?.Book!=null)
                try{pending.CrewBook=trade.Book.Bind(trade.Id,trade.Items,trade.Ids);}catch(Exception e){CargoTradeCapture.Report(e);}
            _dedicatedPending.Add(pending);
            uint wireSeq = wasShared ? (_seq | DedicatedSharedSeqFlag) : _seq;
            SessionGateway.Send(new WalletDeltaMsg
            {
                Seq = wireSeq, Delta = delta, TradeId = trade?.Id ?? Guid.Empty,
                TradeItems = trade?.Ids ?? Array.Empty<uint>(), Sale = trade?.Sale == true,
            }, DeliveryMethod.ReliableOrdered);
        }

        // The server ordered this absolute state immediately before the confirmed recovery.
        // Do not feed a server debit back through the client delta detector.
        internal bool ApplyNativeRescueWallet(WalletStateMsg msg)
        {
            if (!Ready || msg?.Currency == null || PlayerGold.currency == null ||
                msg.Currency.Length != 4 || PlayerGold.currency.Length != 4) return false;
            uint ack = msg.AckSeq & 0x7FFFFFFFu;
            for (int i = 0; i < _dedicatedPending.Count; i++)
                if (_dedicatedPending[i].Seq > ack) return false;
            var crew = TakeAcknowledgedBookPayments(ack, msg.Shared);
            _waiting = null;
            _dedicatedShared = msg.Shared;
            // Payments still held are not in the server balance yet, but the player has made them.
            int[] seen = _held.WithoutPending(PlayerGold.currency, _dedicatedShared);
            for (int i = 0; i < 4; i++) PlayerGold.currency[i] = msg.Currency[i] - (seen[i] - PlayerGold.currency[i]);
            _dedicatedBaseline = (int[])msg.Currency.Clone();
            // Recover can acknowledge ordinary trades as well as the rescue itself.
            // Complete their confirmed local book entries only after installing that balance.
            FinishBookPayments(crew);
            return true;
        }

        private void ApplyDedicatedSnapshot(WalletStateMsg msg)
        {
            int[] wallet = PlayerGold.currency;
            int[] currency = msg.Currency;
            if (wallet == null || currency == null) return;

            uint rawAck = msg.AckSeq & 0x7FFFFFFFu;
            var crew = TakeAcknowledgedBookPayments(rawAck, msg.Shared);
            int[] unsent = new int[wallet.Length];
            if (_dedicatedBaseline != null)
            {
                // Preserve only held trades belonging to the incoming wallet mode so a
                // shared<->personal flip does not project one wallet's pending debit onto the other.
                int[] seenForIncoming = _held.WithoutPending(wallet, msg.Shared);
                for (int i = 0; i < wallet.Length; i++)
                    unsent[i] = wallet[i] - seenForIncoming[i];
            }

            int count = Math.Min(wallet.Length, currency.Length);
            if (_dedicatedBaseline == null || _dedicatedBaseline.Length != wallet.Length)
                _dedicatedBaseline = new int[wallet.Length];
            for (int i = 0; i < count; i++)
            {
                int val = currency[i];
                for (int p = 0; p < _dedicatedPending.Count; p++)
                {
                    DedicatedPendingDelta pending = _dedicatedPending[p];
                    if (pending.WasShared == msg.Shared && pending.Delta != null && i < pending.Delta.Length)
                        val += pending.Delta[i];
                }
                wallet[i] = val + unsent[i];
                _dedicatedBaseline[i] = val;
            }
            FinishBookPayments(crew);
        }

        private List<ITradeBookPayment> TakeAcknowledgedBookPayments(uint ack, bool shared)
        {
            List<ITradeBookPayment> crew = null;
            foreach (var pending in _dedicatedPending)
                if (pending.Seq <= ack && pending.WasShared == shared && pending.CrewBook != null)
                    (crew ?? (crew = new List<ITradeBookPayment>())).Add(pending.CrewBook);
            // Remove all acknowledged deltas before running optional callbacks; a mismatched
            // wallet mode must not retain an old captain's commission for a later snapshot.
            _dedicatedPending.RemoveAll(p => p.Seq <= ack);
            return crew;
        }

        private static void FinishBookPayments(List<ITradeBookPayment> crew)
        {
            if (crew != null)
                foreach (var payment in crew)
                    try { payment.Finish(); } catch (Exception e) { CargoTradeCapture.Report(e); }
        }

        internal static int[] CargoTradeDifference(int[] before)
        {
            int[] wallet = PlayerGold.currency;
            if (before == null || wallet == null || before.Length != wallet.Length) return Array.Empty<int>();
            var delta = new int[wallet.Length];
            for (int i = 0; i < wallet.Length; i++) delta[i] = wallet[i] - before[i];
            return delta;
        }

        internal static void ReversePersonalCargoTrade(int[] delta)
        {
            int[] wallet = WalletForProfile;
            if (wallet == null) return;
            for (int i = 0; i < delta.Length && i < wallet.Length; i++) wallet[i] -= delta[i];
        }

        internal void ApplyCargoTradeDelta(int[] delta)
        {
            if (!SessionGateway.IsBubbleLeader() || delta.Length == 0 || !Ready) return;
            for (int i = 0; i < delta.Length && i < PlayerGold.currency.Length; i++)
                PlayerGold.currency[i] += delta[i];
        }

        /// <summary>
        /// Client, shared wallet: the game has just taken a recovery fee from the balance it sees,
        /// which is the crew's. Whoever is recovered pays: the amount goes back before it is sent
        /// to the server, and the same share is taken from the player's personal reserve there.
        /// </summary>
        /// <returns>What the player paid.</returns>
        internal int MoveFeeToOwn(int currency, int taken, float share)
        {
            int[] wallet = PlayerGold.currency;
            if (SessionGateway.IsDedicatedPlaying && _dedicatedShared)
            {
                if (wallet == null || currency < 0 || currency >= wallet.Length || currency >= 4 || taken < 0)
                    return taken;
                // Undo vanilla's debit before the next shared-wallet diff. Only the player
                // being recovered owes the fee, even when the visible treasury is empty.
                wallet[currency] += taken;
                var session = Runtime.CoopBehaviour.Instance?.Dedicated;
                var reserve = session?.LatestCrewRoster?.PersonalReserve ?? session?.Bootstrap?.LastBootstrap?.Player?.PersonalReserve;
                int balance = reserve != null && currency < reserve.Length ? Math.Max(0, reserve[currency]) : 0;
                int fee = share >= 1f ? balance : Mathf.RoundToInt(balance * Mathf.Clamp01(share));
                if (fee > 0)
                {
                    var delta = new int[4];
                    delta[currency] = -fee;
                    SendDedicatedDelta(delta, false);
                }
                return fee;
            }
            return taken;
        }

        private static bool Same(int[] a, int[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public void Clear()
        {
            _waiting = null;
            _dedicatedBaseline = null;
            _held.Clear();
            _dedicatedShared = false;
            _dedicatedPending.Clear();
            _seq = 0;
            WalletText = "—";
            _incoming.Clear();
            _offerActive = _offerDirty = _offerTaken = false;
            _offerTerms = _publishedOffer = default;
        }

        private static bool InWorldServerScene =>
            Runtime.CoopBehaviour.Instance?.HasDedicatedSceneOrTransition == true;

        private string WalletRoleLabel => InWorldServerScene
            ? "WorldServerClient" : "None";

        private void Remember(string text)
        {
            WalletText = text;
            Plugin.Logger.LogInfo("[Wallet] role=" + WalletRoleLabel + " " + text);
        }
    }
}
