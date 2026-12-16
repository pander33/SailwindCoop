using System;
using System.Collections.Generic;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class ItemSync
    {
        private readonly HashSet<Guid> _sentCargoTrades = new HashSet<Guid>();
        private readonly HashSet<Guid> _appliedCargoTrades = new HashSet<Guid>();
        private readonly Dictionary<Guid, Guid> _unsavedCargoTrades = new Dictionary<Guid, Guid>();
        private readonly Dictionary<Guid, CargoPreparation> _cargoPreparations = new Dictionary<Guid, CargoPreparation>();
        private readonly HashSet<Guid> _rejectedCargoTrades = new HashSet<Guid>();
        private readonly Dictionary<int, SpawnObjectMsg> _deferredCargoSpawns = new Dictionary<int, SpawnObjectMsg>();
        private float _nextCargoTradeRetry, _nextCargoSave;
        private bool _cargoTradeDirty;
        private bool _notifiedClassicOrdersPaused;

        private sealed class CargoPreparation
        {
            public TradePurchaseMsg Trade;
            public NetPeer Peer;
            public uint Actor;
            public float Deadline;
            public ShipItem[] Items;
        }

        private bool _retryingCargoPreparations;

        private struct CargoInput
        {
            public int Id, Prefab;
            public Guid Author;
            public ShipItem Item;
            public List<KeyValuePair<List<SavePrefabData>, SavePrefabData>> Cached;
        }

        internal bool ClassicBatchHost => !SessionGateway.IsDedicatedActive && EconomyOverhaulCompat.ClassicBatchReady &&
            (_net.HostModFeatures & ModFeatures.ClassicEconomyBatch) != 0;
        private bool HostCargoTrade => ClassicBatchHost || SessionGateway.IsDedicatedPlaying ||
            (_net.HostModFeatures & ModFeatures.VirtualCrewTrade) != 0;
        internal bool CanQueueCargoTrade => !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo &&
            IsClientSession && TradeProfileReady() && _tradeWorld != Guid.Empty && HostCargoTrade;
        internal IReadOnlyList<TradePurchaseMsg> PendingCargoTradeBatches =>
            TradeProfileReady() && ActiveCargoTrades != null ? ActiveCargoTrades.Pending : (IReadOnlyList<TradePurchaseMsg>)Array.Empty<TradePurchaseMsg>();
        internal Guid CargoTradeWorld => TradeProfileReady() ? _tradeWorld : Guid.Empty;

        internal bool PendingCargoTrade(TradePurchaseMsg trade) => TradeProfileReady() && trade.World == _tradeWorld &&
            CanDispatchCargoTrade(trade.ClassicCurrency, ClassicBatchHost,
                SessionGateway.IsDedicatedPlaying || (_net.HostModFeatures & ModFeatures.VirtualCrewTrade) != 0);

        internal static bool CanDispatchCargoTrade(int currency, bool classic, bool legacy)
        {
            return currency >= 0 ? classic : legacy;
        }
        internal bool OverlayCargoTrade(TradePurchaseMsg trade) => PendingCargoTrade(trade) && !_appliedCargoTrades.Contains(trade.Trade);

        internal void QueueCargoTrade(bool betterTradeBook, IEnumerable<ShipItem> purchased, IEnumerable<TradeSaleCapture> sold,
            TradeMarketEffect[] market, int[] walletBefore, EconomyDeltaMsg overhaul,
            int classicCurrency = -1, int classicCart = -1, int classicOffice = 0)
        {
            EnsureDedicatedTradeWorld();
            if (!CanQueueCargoTrade) return;
            var purchases = new List<TradePurchaseLine>();
            foreach (var item in purchased)
            {
                if (item == null || _pendingClientItems.Contains(item))
                {
                    purchases.Add(new TradePurchaseLine { Item = new FishCatchMsg(), CargoPort = -1 });
                    continue;
                }
                int prefab = PrefabIndexOf(item);
                var author = CanAuthorSharedPrefab(prefab) ? Guid.NewGuid() : Guid.Empty;
                if (++_nextRequest == 0) ++_nextRequest;
                _pendingClientItems.Add(_nextRequest, item, prefab, author);
                purchases.Add(new TradePurchaseLine
                {
                    Author = author, Item = BuildAuthorRequest(item, _nextRequest, author), CargoPort = PurchasedCargoPort(item),
                });
            }
            var sales = new List<TradeSaleLine>();
            foreach (var sale in sold)
            {
                if (_pendingClientItems.MarkSoldBeforeBind(sale.Item, sale.Prefab, true, out var author))
                    sales.Add(new TradeSaleLine { Author = author, Prefab = sale.Prefab });
                else sales.Add(new TradeSaleLine
                {
                    Instance = _hostIds.Contains(sale.Instance) ? sale.Instance : 0, Prefab = sale.Prefab,
                });
            }
            if (purchases.Count == 0 && sales.Count == 0 && market.Length == 0) return;
            var sharedDelta = WalletSync.Instance?.CaptureCargoTradeDelta(walletBefore) ?? Array.Empty<int>();
            var trade = new TradePurchaseMsg
            {
                World = _tradeWorld, Trade = Guid.NewGuid(), BetterTradeBook = betterTradeBook,
                Purchases = purchases.ToArray(), Sales = sales.ToArray(), Market = market,
                SharedWallet = sharedDelta,
                PersonalWallet = sharedDelta.Length == 0 ? WalletSync.CargoTradeDifference(walletBefore) : Array.Empty<int>(),
                Overhaul = overhaul, ClassicCurrency = classicCurrency, ClassicCart = classicCart, ClassicOffice = classicOffice,
            };
            ActiveCargoTrades.Pending.Add(trade);
            if (!SessionGateway.IsDedicatedPlaying)
                _sentCargoTrades.Add(trade.Trade); // The live objects already own these request IDs.
            _cargoTradeDirty = true;
            SendPendingCargoTrades();
        }

        private static int PurchasedCargoPort(ShipItem item)
        {
            int port = CargoPortOf(item);
            if (port >= 0) return port;
            var carriers = CargoCarrier.carriers;
            if (carriers == null) return -1;
            for (int i = 0; i < carriers.Length; i++)
                if (carriers[i] != null && carriers[i].cargo?.Contains(item) == true) return i;
            return -1;
        }

        private void SendPendingCargoTrades()
        {
            if (!CanQueueCargoTrade) return;
            _nextCargoTradeRetry = Time.unscaledTime + 3f;
            if (_cargoTradeDirty)
            {
                _cargoTradeDirty = !PersistTradeProfile();
                if (_cargoTradeDirty) return;
            }
            foreach (var trade in PendingCargoTradeBatches)
            {
                if (!PendingCargoTrade(trade)) continue;
                // Keep batches in order. Never resubmit the head over Dedicated, even if
                // the server changes leaders before our next BubbleAssign arrives.
                if (SessionGateway.IsDedicatedPlaying && !_dedicatedTradeProfile.TryBeginDispatch(trade.Trade, Time.unscaledTime)) break;
                if (!SessionGateway.IsDedicatedPlaying && _sentCargoTrades.Add(trade.Trade))
                    foreach (var purchase in trade.Purchases)
                    {
                        if (++_nextRequest == 0) ++_nextRequest;
                        purchase.Item.RequestId = _nextRequest;
                    }
                if (SessionGateway.IsDedicatedPlaying)
                    SessionGateway.Send(_net, trade, DeliveryMethod.ReliableOrdered);
                else
                    _net.SendMod(trade, trade.ClassicCurrency >= 0 ? ModFeatures.ClassicEconomyBatch :
                        ModFeatures.VirtualCrewTrade, DeliveryMethod.ReliableOrdered);
                break; // Preserve purchase/sale order across reconnects and technical waits.
            }
        }

        private void TickCargoTrades()
        {
            TickClassicCarrier();
            if (IsClientSession && _tradeWorld != Guid.Empty && !ClassicBatchHost && !_notifiedClassicOrdersPaused &&
                PendingCargoTradeBatches.Any(trade => trade.World == _tradeWorld && trade.ClassicCurrency >= 0))
            {
                _notifiedClassicOrdersPaused = true;
                Runtime.CoopBehaviour.Notice("Pending Economy Overhaul orders were kept on disk. Rejoin this world with an updated Classic host to finish them.");
            }
            if (CanQueueCargoTrade && Time.unscaledTime >= _nextCargoTradeRetry) SendPendingCargoTrades();
            if (!SessionGateway.IsBubbleLeader(_net)) return;
            float now = Time.unscaledTime;
            if (_cargoPreparations.Count != 0)
                RetryPendingCargoPreparations();
            // The Dedicated leader simulates the bubble, not the world's save slot.
            if (SessionGateway.IsDedicatedActive) return;
            if (_unsavedCargoTrades.Count == 0 || now < _nextCargoSave || !GameState.playing ||
                GameState.currentlyLoading || SavePatches.WorldSaveBusy || SaveLoadManager.instance == null) return;
            Guid world = HostTradeWorld();
            foreach (var pair in _unsavedCargoTrades.ToArray())
                if (pair.Value == world && !TradeSaleJournal.IsCargoCommitted(GameState.modData, world, pair.Key))
                    _unsavedCargoTrades.Remove(pair.Key);
            if (!_unsavedCargoTrades.Values.Contains(world)) return;
            _nextCargoSave = now + 3f;
            Runtime.PatchGuard.Run(SavePatches.SaveCargoCheckpoint, CargoTradeCapture.Report);
        }

        internal void AfterCargoWorldWrite(SaveContainer saved)
        {
            AfterClassicCarrierSave(saved);
            if (!SessionGateway.IsBubbleLeader(_net) || _unsavedCargoTrades.Count == 0) return;
            foreach (var pair in _unsavedCargoTrades.ToArray())
                if (TradeSaleJournal.IsCargoCommitted(saved.modData, pair.Value, pair.Key))
                    _unsavedCargoTrades.Remove(pair.Key);
        }

        public void OnTradePurchase(TradePurchaseMsg trade, NetPeer peer)
        {
            uint actor = SessionGateway.SenderNetId(_net, peer);
            if (!SessionGateway.IsBubbleLeader(_net) || actor == 0 ||
                (trade.ClassicCurrency >= 0
                    ? SessionGateway.IsDedicatedActive || !EconomyOverhaulCompat.ClassicBatchReady ||
                        (_net.FeaturesOf(peer) & ModFeatures.ClassicEconomyBatch) == 0
                    : !SessionGateway.IsDedicatedPlaying && (_net.FeaturesOf(peer) & ModFeatures.VirtualCrewTrade) == 0) ||
                trade.Trade == Guid.Empty || trade.World == Guid.Empty || trade.World != HostTradeWorld()) return;

            if (TradeSaleJournal.IsCargoCommitted(GameState.modData, trade.World, trade.Trade))
            {
                ReplyToCargoTrade(trade, peer, DedicatedItemPolicy.AwaitingPersistence(
                    SessionGateway.IsDedicatedActive, _unsavedCargoTrades.ContainsKey(trade.Trade))
                    ? CargoTradeReceipt.AwaitingSave : CargoTradeReceipt.Committed);
                return;
            }
            if (_rejectedCargoTrades.Contains(trade.Trade)) { ReplyToRejectedCargoTrade(trade, peer); return; }
            if (!SavePatches.CargoSaveReady || !SavePatches.StagedLoadReady ||
                (trade.Purchases.Length == 0 && trade.Sales.Length == 0) ||
                (trade.BetterTradeBook && !BetterTradeBookCompat.Ready) ||
                (trade.ClassicCart >= 0 && BlocksClassicNativeCartBulk &&
                 (_net.FeaturesOf(peer) & ClassicCarrierMessage.AnyCheckout) != 0) ||
                (trade.Overhaul != null && !EconomyOverhaulCompat.MarketsOn))
            {
                RejectCargoTrade(trade);
                ReplyToRejectedCargoTrade(trade, peer);
                return;
            }
            if (_cargoPreparations.TryGetValue(trade.Trade, out var preparation) && preparation.Actor != actor)
            {
                DiscardCargoPreparation(preparation);
                _cargoPreparations.Remove(trade.Trade);
                preparation = null;
            }
            if (preparation == null)
            {
                preparation = new CargoPreparation
                {
                    Trade = trade, Peer = peer, Actor = actor, Deadline = Time.unscaledTime + 12f,
                    Items = new ShipItem[trade.Purchases.Length],
                };
                _cargoPreparations.Add(trade.Trade, preparation);
            }
            else
            {
                preparation.Peer = peer;
            }
            trade = preparation.Trade;
            if (Time.unscaledTime >= preparation.Deadline)
            {
                RejectCargoTrade(trade);
                ReplyToRejectedCargoTrade(trade, peer);
                return;
            }
            if (!GameState.playing || GameState.currentlyLoading || SavePatches.WorldSaveBusy ||
                MarketSync.Instance == null || !MarketSync.Instance.TradeMarketsReady(trade.Market) ||
                (trade.SharedWallet.Length != 0 && !WalletSync.Ready)) return;

            var inputs = new List<CargoInput>();
            var ids = new HashSet<int>();
            foreach (var sale in trade.Sales)
            {
                int id = sale.Author == Guid.Empty ? sale.Instance :
                    TradeSaleJournal.FindAuthor(GameState.modData, trade.World, sale.Author);
                if (id < 0 || (id == 0 && sale.Author == Guid.Empty) ||
                    (id > 0 && (!ItemOwnership.CanSellFor(actor, id) || _tombstones.Contains(id) || !ids.Add(id))))
                {
                    RejectCargoTrade(trade);
                    ReplyToRejectedCargoTrade(trade, peer);
                    return;
                }
                if (id == 0) return;
                var item = HostFindItem(id, sale.Prefab);
                if (item != null && _destroyingItems.Contains(item))
                {
                    RejectCargoTrade(trade);
                    ReplyToRejectedCargoTrade(trade, peer);
                    return;
                }
                var cached = item == null ? FindCachedCargoTradeInputs(id, sale.Prefab) : null;
                if (item == null && (cached == null || cached.Count == 0)) return;
                inputs.Add(new CargoInput
                {
                    Id = id, Prefab = sale.Prefab, Author = sale.Author, Item = item, Cached = cached,
                });
            }

            try
            {
                EconomyOverhaulCompat.ClassicSettlement settlement = null;
                if (trade.ClassicCurrency >= 0)
                {
                    if (!EconomyOverhaulCompat.ClassicQuoteReady()) return;
                    byte[] quoteLevels = EconomyOverhaulCompat.ClassicPersonalRepReady &&
                        (_net.FeaturesOf(peer) & ModFeatures.ClassicEconomyPersonalFees) != 0
                        ? MarketSync.Instance.ClassicPersonalFeeLevels(actor)
                        : null; // older Classic peer receives and uses the legacy host-wide levels
                    if (inputs.Any(input => input.Item != null && _byItem.TryGetValue(input.Item, out var live) && live.HolderNetId != 0))
                        throw new InvalidOperationException("Put held cargo down before selling.");
                    settlement = EconomyOverhaulCompat.QuoteClassic(trade, inputs.Select(input => input.Item).ToArray(), quoteLevels, actor);
                }
                if (!PrepareTradePurchases(preparation)) return;
                RegisterTradePurchases(preparation, actor, settlement);
            }
            catch (Exception error)
            {
                CargoTradeCapture.Report(error);
                RejectCargoTrade(trade);
                ReplyToRejectedCargoTrade(trade, peer);
                return;
            }
            // No yields between publication, consumption, market effects and recording the outcome.
            foreach (var input in inputs)
            {
                _tombstones.Add(input.Id);
                if (input.Item != null)
                {
                    _destroyingItems.Add(input.Item);
                    DestroySealingInput(input.Item);
                    _consumeRefresh = true;
                }
                else
                {
                    foreach (var cached in input.Cached) cached.Key.Remove(cached.Value);
                    SessionGateway.Send(_net, new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = input.Id },
                        DeliveryMethod.ReliableOrdered);
                }
                if (input.Author != Guid.Empty)
                    TradeSaleJournal.RecordAuthor(GameState.modData, trade.World, input.Author, -1);
            }
            MarketSync.Instance.ApplyCargoTrade(trade.Market, trade.Overhaul);
            WalletSync.Instance?.ApplyCargoTradeDelta(trade.SharedWallet);
            TradeSaleJournal.CommitCargo(GameState.modData, trade.World, trade.Trade);
            if (!SessionGateway.IsDedicatedActive) _unsavedCargoTrades[trade.Trade] = trade.World;
            _cargoPreparations.Remove(trade.Trade);
            FlushReceivedItems();
            ReplyToCargoTrade(trade, peer, CargoTradeReceipt.AwaitingSave);
        }

        private List<KeyValuePair<List<SavePrefabData>, SavePrefabData>> FindCachedCargoTradeInputs(int id, int prefab)
        {
            if (_fBoatCachedItems == null)
                _fBoatCachedItems = HarmonyLib.AccessTools.Field(typeof(BoatLocalItems), "cachedItems");
            if (_fBoatCachedItems == null) return null;
            var matches = new List<KeyValuePair<List<SavePrefabData>, SavePrefabData>>();
            foreach (var localItems in UnityEngine.Object.FindObjectsOfType<BoatLocalItems>())
                if (localItems != null && _fBoatCachedItems.GetValue(localItems) is List<SavePrefabData> items)
                    foreach (var item in items)
                        if (item != null && item.instanceId == id && item.prefabIndex == prefab)
                            matches.Add(new KeyValuePair<List<SavePrefabData>, SavePrefabData>(items, item));
            return matches;
        }

        private bool PrepareTradePurchases(CargoPreparation preparation)
        {
            var purchases = preparation.Trade.Purchases;
            var authors = new HashSet<Guid>();
            for (int i = 0; i < purchases.Length; i++)
            {
                var line = purchases[i];
                if (line.Author == Guid.Empty || !authors.Add(line.Author) || line.Item.RequestId == 0 ||
                    TradeSaleJournal.FindAuthor(GameState.modData, preparation.Trade.World, line.Author) != 0)
                    throw new InvalidOperationException("Trade purchase identity was already used");
                var state = PurchaseState(line);
                if (!CanCreateOperationItem(state) || !CreationMembershipTargetsReady(state)) return false;
            }
            for (int i = 0; i < purchases.Length; i++)
            {
                if (preparation.Items[i] != null) continue;
                var item = CreateOperationItem(PurchaseState(purchases[i]), stageCrateItem: true);
                if (item == null) throw new InvalidOperationException("Trade purchase prefab has no saveable item");
                preparation.Items[i] = item;
                item.GetComponent<Good>()?.RegisterAsMissionless();
            }
            // Leave all objects staged until every physical proxy can be attached.
            for (int i = 0; i < purchases.Length; i++)
                if (purchases[i].CargoPort >= 0 && preparation.Items[i].itemRigidbodyC == null) return false;
            return true;
        }

        private static ItemStateMsg PurchaseState(TradePurchaseLine line) => new ItemStateMsg
        {
            PrefabIndex = line.Item.PrefabIndex, Frame = line.Item.Frame, BoatIndex = line.Item.BoatIndex,
            Pos = line.Item.Pos, Rot = line.Item.Rot, Sold = line.Item.Sold, Amount = line.Item.Amount,
            Health = line.Item.Health, CargoPort = line.CargoPort,
        };

        private void RegisterTradePurchases(CargoPreparation preparation, uint actor,
            EconomyOverhaulCompat.ClassicSettlement settlement)
        {
            var purchases = preparation.Trade.Purchases;
            for (int i = 0; i < purchases.Length; i++)
            {
                var item = preparation.Items[i];
                var state = PurchaseState(purchases[i]);
                if (state.CargoPort < 0)
                {
                    if (!WireToWorld(state.Frame, state.BoatIndex, state.Pos, state.Rot, out var pos, out var rot))
                        throw new InvalidOperationException("Trade purchase position is no longer available");
                    item.transform.SetPositionAndRotation(pos, rot);
                    if (state.Frame == CoordFrame.Boat) EnsureBoatParentState(item, state.BoatIndex);
                    MoveProxyToItem(item, kinematic: false, Vector3.zero);
                }
                ApplyScalarState(item, state.Amount, state.Health, state.Sold, item.nailed);
                if (state.CargoPort >= 0 && TryApplyCargoMembership(item, state.CargoPort) != ItemApplyStatus.Applied)
                    throw new InvalidOperationException("Trade purchase cart is no longer available");
                RegisterOperationItem(item, state);
                settlement?.Record(item, i);
            }
            settlement?.CountOfficePurchases();
            for (int i = 0; i < purchases.Length; i++)
            {
                var item = preparation.Items[i];
                var line = purchases[i];
                TradeSaleJournal.RecordAuthor(GameState.modData, preparation.Trade.World, line.Author, InstanceIdOf(item));
                ItemOwnership.MarkPurchase(item);
                _authoredIdentity[item] = new KeyValuePair<uint, uint>(actor, line.Item.RequestId);
                _pendingAuthored.Add(item, new List<int>());
            }
        }

        internal void RetryPendingCargoPreparations()
        {
            if (_retryingCargoPreparations || !SessionGateway.IsBubbleLeader(_net) || _cargoPreparations.Count == 0) return;
            _retryingCargoPreparations = true;
            try
            {
                float now = Time.unscaledTime;
                foreach (var pair in _cargoPreparations.ToArray())
                {
                    var peer = pair.Value.Peer;
                    if (peer != null && peer.ConnectionState == ConnectionState.Connected)
                    {
                        if (SessionGateway.IsDedicatedPlaying)
                            Runtime.CoopBehaviour.Instance.Dedicated.Bubbles.RunWithEnvelopeSender(pair.Value.Actor, () => OnTradePurchase(pair.Value.Trade, peer));
                        else
                            OnTradePurchase(pair.Value.Trade, peer);
                    }
                    else if (now >= pair.Value.Deadline)
                    {
                        RejectCargoTrade(pair.Value.Trade);
                    }
                }
            }
            finally { _retryingCargoPreparations = false; }
        }

        private void DiscardCargoPreparationsForActor(uint actorNetId)
        {
            if (_cargoPreparations.Count == 0) return;
            foreach (var pair in _cargoPreparations.ToArray())
            {
                if (pair.Value.Actor != actorNetId) continue;
                _cargoPreparations.Remove(pair.Key);
                DiscardCargoPreparation(pair.Value);
            }
        }

        private void RejectCargoTrade(TradePurchaseMsg trade)
        {
            _rejectedCargoTrades.Add(trade.Trade);
            if (!_cargoPreparations.TryGetValue(trade.Trade, out var preparation)) return;
            _cargoPreparations.Remove(trade.Trade);
            DiscardCargoPreparation(preparation);
        }

        private void DiscardCargoPreparation(CargoPreparation preparation)
        {
            foreach (var item in preparation.Items)
            {
                if (item == null) continue;
                Runtime.PatchGuard.Run(() =>
                {
                    _pendingAuthored.Remove(item);
                    _authoredIdentity.Remove(item);
                    _destroyingItems.Add(item);
                    var carriers = CargoCarrier.carriers;
                    if (carriers != null)
                        foreach (var carrier in carriers) carrier?.cargo?.Remove(item);
                    if (InstanceIdOf(item) > 0) DestroySealingInput(item);
                    else UnityEngine.Object.Destroy(item.gameObject);
                }, CargoTradeCapture.Report);
            }
        }

        private void ReplyToRejectedCargoTrade(TradePurchaseMsg trade, NetPeer peer)
        {
            var restored = new HashSet<int>();
            var live = new List<ItemEntry>();
            foreach (var sale in trade.Sales)
            {
                int id = sale.Author == Guid.Empty ? sale.Instance : TradeSaleJournal.FindAuthor(GameState.modData, trade.World, sale.Author);
                if (id <= 0 || _tombstones.Contains(id) || restored.Contains(id)) continue;
                var entry = HostLookup(id, sale.Prefab);
                if (entry?.Item != null && !_destroyingItems.Contains(entry.Item))
                {
                    restored.Add(id);
                    live.Add(entry);
                }
                else if (FindCachedCargoTradeInputs(id, sale.Prefab)?.Count > 0) restored.Add(id);
            }
            ReplyToCargoTrade(trade, peer, CargoTradeReceipt.Rejected, restored.ToArray());
            foreach (var entry in live) BroadcastSpawn(entry, peer, snapshot: true);
        }

        private void ReplyToCargoTrade(TradePurchaseMsg trade, NetPeer peer, CargoTradeReceipt status, int[] restored = null)
        {
            SessionGateway.Send(_net, peer, new TradeSaleReceiptMsg
            {
                World = trade.World, Sale = trade.Trade, CargoStatus = status,
                RestoredCargo = restored ?? Array.Empty<int>(),
            }, DeliveryMethod.ReliableOrdered);
            if (!SessionGateway.IsDedicatedPlaying)
                MarketSync.Instance?.SendCargoTradeMarkets(trade.Market);
            if (trade.ClassicCurrency >= 0 && status == CargoTradeReceipt.Rejected)
            {
                MarketSync.Instance?.ResendClassicSnapshot(_net.PlayerNetIdForPeer(peer));
                MarketSync.Instance?.RefreshClassicFeeLevels();
                if (trade.ClassicOffice != 0) OfficeStateSync.Instance?.SendBaseline(peer);
            }
            WalletSync.Instance?.SendCargoTradeBalance(peer, trade.SharedWallet);
        }

        private bool TryDeferCargoTradeSpawn(SpawnObjectMsg msg)
        {
            if (!SessionGateway.IsBubbleMember(_net) || !HostCargoTrade || _tradeWorld == Guid.Empty) return false;
            var pending = PendingCargoTradeBatches;
            if (pending.Count == 0) return false;
            bool matchByAuthor = _pendingClientItems.HasPendingDurableSale(
                msg.AuthorRequester, SessionGateway.LocalNetId(_net), msg.AuthorRequestId, msg.PrefabIndex, out Guid author);
            for (int i = 0; i < pending.Count; i++)
            {
                var trade = pending[i];
                if (trade == null || !PendingCargoTrade(trade) || _appliedCargoTrades.Contains(trade.Trade) || trade.Sales == null)
                    continue;
                for (int j = 0; j < trade.Sales.Length; j++)
                {
                    var sale = trade.Sales[j];
                    if ((sale.Instance > 0 && sale.Instance == msg.InstanceId) ||
                        (matchByAuthor && sale.Author == author))
                    {
                        _deferredCargoSpawns[msg.InstanceId] = msg;
                        return true;
                    }
                }
            }
            return false;
        }

        private void ReplayDeferredCargoSpawns(NetPeer fromPeer)
        {
            if (_deferredCargoSpawns.Count == 0) return;
            var deferred = _deferredCargoSpawns.Values.ToArray();
            _deferredCargoSpawns.Clear();
            for (int i = 0; i < deferred.Length; i++)
                OnSpawnObject(deferred[i], fromPeer);
        }

        private void PurgeAcceptedCargoSales(TradePurchaseMsg trade)
        {
            if (trade?.Sales == null || trade.Sales.Length == 0) return;
            for (int i = 0; i < trade.Sales.Length; i++)
            {
                var sale = trade.Sales[i];
                if (sale.Instance > 0)
                {
                    _tombstones.Add(sale.Instance);
                    _deferredCargoSpawns.Remove(sale.Instance);
                    _pendingSpawns.Remove(sale.Instance);
                    _pendingStates.Remove(sale.Instance);
                    _spawnWait.Remove(sale.Instance);
                }
                if (sale.Author != Guid.Empty && _deferredCargoSpawns.Count > 0)
                {
                    List<int> matched = null;
                    foreach (var kv in _deferredCargoSpawns)
                    {
                        var msg = kv.Value;
                        if (_pendingClientItems.HasPendingDurableSale(
                                msg.AuthorRequester, SessionGateway.LocalNetId(_net), msg.AuthorRequestId, msg.PrefabIndex, out Guid author) &&
                            author == sale.Author)
                            (matched ?? (matched = new List<int>())).Add(kv.Key);
                    }
                    if (matched != null)
                    {
                        uint myNetId = SessionGateway.LocalNetId(_net);
                        for (int j = 0; j < matched.Count; j++)
                        {
                            int id = matched[j];
                            var msg = _deferredCargoSpawns[id];
                            _tombstones.Add(id);
                            _pendingClientItems.TakeSoldBeforeBind(
                                msg.AuthorRequester, myNetId, msg.AuthorRequestId, msg.PrefabIndex, id, out _);
                            _deferredCargoSpawns.Remove(id);
                            _pendingSpawns.Remove(id);
                            _pendingStates.Remove(id);
                            _spawnWait.Remove(id);
                        }
                    }
                }
            }
        }

        private bool ReceiveCargoTradeReceipt(TradeSaleReceiptMsg receipt, NetPeer fromPeer)
        {
            if (receipt.World != _tradeWorld) return false;
            var journal = ActiveCargoTrades;
            if (journal == null) return false;
            var pending = journal.Pending;
            var trade = pending.Find(batch => batch.World == receipt.World && batch.Trade == receipt.Sale);
            if (trade == null) return false;
            if (SessionGateway.IsDedicatedActive) _dedicatedTradeProfile.CompleteDispatch(receipt.Sale);
            if (receipt.CargoStatus == CargoTradeReceipt.AwaitingSave ||
                (SessionGateway.IsDedicatedActive && receipt.CargoStatus == CargoTradeReceipt.Committed))
            {
                // Dedicated currently relays the leader's receipt, not a durable server
                // transaction. Preserve it for reconciliation across reconnects; replaying
                // the purchase on another leader would apply the wallet and cargo twice.
                if (DedicatedItemPolicy.StageForReconciliation(SessionGateway.IsDedicatedActive,
                    pending, journal.NeedsReconciliation, trade))
                {
                    _sentCargoTrades.Remove(receipt.Sale);
                    _appliedCargoTrades.Remove(receipt.Sale);
                    _cargoTradeDirty = !PersistTradeProfile();
                    _nextCargoTradeRetry = 0f;
                }
                else _appliedCargoTrades.Add(receipt.Sale);
                PurgeAcceptedCargoSales(trade);
                ReplayDeferredCargoSpawns(fromPeer);
                return true;
            }
            pending.Remove(trade);
            _sentCargoTrades.Remove(receipt.Sale);
            _appliedCargoTrades.Remove(receipt.Sale);
            if (receipt.CargoStatus == CargoTradeReceipt.Rejected)
            {
                foreach (int id in receipt.RestoredCargo) _tombstones.Remove(id);
                foreach (var sale in trade.Sales) _pendingClientItems.CancelSold(sale.Author);
                bool dedicated = SessionGateway.IsDedicatedActive;
                if (DedicatedItemPolicy.CanReverseRejectedCargoWallet(dedicated, !trade.PersonalWalletUnknown))
                    WalletSync.ReversePersonalCargoTrade(trade.PersonalWallet);
                else journal.NeedsReconciliation.Add(trade);
                foreach (var line in trade.Purchases)
                {
                    var item = _pendingClientItems.Reject(line.Item.RequestId);
                    if (item == null) continue;
                    using (InteractionContext.Begin(InteractionSource.RemoteApply)) DestroySealingInput(item);
                }
                Runtime.CoopBehaviour.Notice(dedicated
                    ? "The server session could not complete the cargo trade. It was kept for review without changing the wallet."
                    : trade.PersonalWalletUnknown ? "The host rejected an older cargo trade. Its personal wallet change was not recorded."
                    : "The host could not complete the cargo trade.");
            }
            else
            {
                PurgeAcceptedCargoSales(trade);
            }
            _cargoTradeDirty = true;
            _nextCargoTradeRetry = 0f;
            if (SessionGateway.IsDedicatedActive) PersistDedicatedTradeProfile();
            ReplayDeferredCargoSpawns(fromPeer);
            return true;
        }
    }

    internal struct TradeSaleCapture
    {
        public ShipItem Item;
        public int Instance, Prefab;
    }
}
