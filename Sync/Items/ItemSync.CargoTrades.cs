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
        private readonly Dictionary<Guid, CargoPreparation> _cargoPreparations = new Dictionary<Guid, CargoPreparation>();
        private readonly HashSet<Guid> _rejectedCargoTrades = new HashSet<Guid>();
        private readonly Dictionary<int, SpawnObjectMsg> _deferredCargoSpawns = new Dictionary<int, SpawnObjectMsg>();
        private float _nextCargoTradeRetry;
        private bool _cargoTradeDirty;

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

        internal bool CanQueueCargoTrade => !AuthoritativeCargoTradePatches.RequiresAuthoritativeCargo &&
            IsClientSession && TradeProfileReady() && _tradeWorld != Guid.Empty;
        internal IReadOnlyList<TradePurchaseMsg> PendingCargoTradeBatches =>
            TradeProfileReady() && ActiveCargoTrades != null ? ActiveCargoTrades.Pending : (IReadOnlyList<TradePurchaseMsg>)Array.Empty<TradePurchaseMsg>();
        internal Guid CargoTradeWorld => TradeProfileReady() ? _tradeWorld : Guid.Empty;

        internal bool PendingCargoTrade(TradePurchaseMsg trade) => SessionGateway.IsDedicatedPlaying && TradeProfileReady() &&
            trade.World == _tradeWorld && trade.ClassicCurrency < 0;
        internal bool OverlayCargoTrade(TradePurchaseMsg trade) => PendingCargoTrade(trade);

        internal void QueueCargoTrade(bool betterTradeBook, IEnumerable<ShipItem> purchased, IEnumerable<TradeSaleCapture> sold,
            TradeMarketEffect[] market, int[] walletBefore, EconomyDeltaMsg overhaul, VirtualCrewBookCut crewBook=null)
        {
            EnsureDedicatedTradeWorld();
            if (!CanQueueCargoTrade) return;
            bool crewDebit=crewBook!=null && Array.Exists(WalletSync.CargoTradeDifference(walletBefore),n=>n<0);
            var purchases = new List<TradePurchaseLine>();
            foreach (var item in purchased)
            {
                if (item == null || _pendingClientItems.Contains(item))
                {
                    purchases.Add(new TradePurchaseLine { Item = new FishCatchMsg(), CargoPort = -1 });
                    continue;
                }
                // A sale or disconnect before a confirmed guest purchase must not leave free stock.
                if(crewDebit)MarkWalletTrade(item,false);
                int prefab = PrefabIndexOf(item);
                var author = Guid.NewGuid();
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
            var trade = new TradePurchaseMsg
            {
                World = _tradeWorld, Trade = Guid.NewGuid(), BetterTradeBook = betterTradeBook,
                Purchases = purchases.ToArray(), Sales = sales.ToArray(), Market = market,
                PersonalWallet = WalletSync.CargoTradeDifference(walletBefore),
                Overhaul = overhaul,
            };
            ActiveCargoTrades.Pending.Add(trade);
            // The common guest batch keeps its native market and item semantics. Only
            // a qualified crew projection needs an item-backed wallet transaction.
            // Hold the existing local delta (do not send it again as plain cash) until
            // the elected leader accepts this batch and the server can prove its items.
            if(crewBook!=null)
            {
                var lines=sold.ToArray();
                var units=lines.Length!=0?lines.Select(s=>s.Item).ToArray():purchased.ToArray();
                WalletSync.Instance?.RecordTrade(walletBefore,lines.Length!=0,units,
                    sales.Count!=0?sales.Select(s=>s.Instance).ToArray():null,crewBook,trade.Trade);
            }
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
                // Keep a purchase that depends on a pending native sale out of the
                // simulator until its credit is dispatched. Its grant/payment window
                // starts at actual publication, not while waiting for the earlier sale.
                if (trade.Purchases.Length != 0 && WalletSync.Instance?.NativePurchaseWaitsForFunds(trade.Trade) == true &&
                    SailwindCoop.ModApi.ModApiRuntime.IsVirtualCrewGuestSaleNegotiated())
                {
                    if (WalletSync.Instance.NativePurchaseFundsExpired(trade.Trade)) CancelUnfundedCargoPurchase(trade);
                    break;
                }
                var wire = trade;
                if (trade.Sales.Length != 0 && WalletSync.Instance?.HasNativeCargoBatch(trade.Trade) == true &&
                    SailwindCoop.ModApi.ModApiRuntime.IsVirtualCrewGuestSaleNegotiated())
                {
                    var ids = WalletSync.Instance.BoundNativeCargoSaleIds(trade.Trade, out bool expired);
                    if (ids == null)
                    {
                        if (expired)
                        {
                            // No server outcome exists: the unbound order never left
                            // this client. Park it without inventing a network receipt.
                            WalletSync.Instance.ResolveNativeCargoBatch(trade.Trade, false);
                            foreach (var sale in trade.Sales) _pendingClientItems.CancelSold(sale.Author);
                            var journal = ActiveCargoTrades;
                            DedicatedItemPolicy.StageForReconciliation(true, journal.Pending, journal.NeedsReconciliation, trade);
                            _cargoTradeDirty = !PersistTradeProfile();
                            _nextCargoTradeRetry = 0f;
                            ReplayDeferredCargoSpawns(null);
                            Runtime.CoopBehaviour.Notice("The sale was not sent: an item ID was not confirmed. Rejoin to refresh your cargo.");
                        }
                        break;
                    }
                    wire = trade.ForWalletBackedSale(ids);
                }
                if (!_dedicatedTradeProfile.TryBeginDispatch(trade.Trade, Time.unscaledTime)) break;
                SessionGateway.Send(wire, DeliveryMethod.ReliableOrdered);
                break; // Preserve purchase/sale order across reconnects and technical waits.
            }
        }

        // The sale that pays for this purchase has no result, for example because its leader left.
        // Nothing was sent, so undo the purchase here instead of holding every later order behind it.
        private void CancelUnfundedCargoPurchase(TradePurchaseMsg trade)
        {
            WalletSync.Instance.ResolveNativeCargoBatch(trade.Trade, false);
            foreach (var line in trade.Purchases)
            {
                var item = _pendingClientItems.Reject(line.Item.RequestId);
                if (item == null) continue;
                using (InteractionContext.Begin(InteractionSource.RemoteApply)) DestroySealingInput(item);
            }
            var journal = ActiveCargoTrades;
            DedicatedItemPolicy.StageForReconciliation(true, journal.Pending, journal.NeedsReconciliation, trade);
            _cargoTradeDirty = !PersistTradeProfile();
            _nextCargoTradeRetry = 0f;
            Runtime.CoopBehaviour.Notice("The purchase was cancelled: the sale that pays for it was not confirmed.");
        }

        private void TickCargoTrades()
        {
            if (CanQueueCargoTrade && Time.unscaledTime >= _nextCargoTradeRetry) SendPendingCargoTrades();
            if (SessionGateway.IsBubbleLeader() && _cargoPreparations.Count != 0) RetryPendingCargoPreparations();
        }

        public void OnTradePurchase(TradePurchaseMsg trade, NetPeer peer)
        {
            uint actor = SessionGateway.SenderNetId();
            if (!SessionGateway.IsBubbleLeader() || actor == 0 || trade.ClassicCurrency >= 0 ||
                trade.Trade == Guid.Empty || trade.World == Guid.Empty || trade.World != HostTradeWorld()) return;

            if (TradeSaleJournal.IsCargoCommitted(GameState.modData, trade.World, trade.Trade))
            {
                // The leader's in-memory trade journal is not a persistence acknowledgement.
                ReplyToCargoTrade(trade, CargoTradeReceipt.AwaitingSave);
                return;
            }
            if (_rejectedCargoTrades.Contains(trade.Trade)) { ReplyToRejectedCargoTrade(trade, peer); return; }
            if (!SavePatches.CargoSaveReady || !SavePatches.StagedLoadReady ||
                (trade.Purchases.Length == 0 && trade.Sales.Length == 0) ||
                (trade.BetterTradeBook && !BetterTradeBookCompat.Ready) ||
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
                if (_restoringItems.ContainsKey(id))
                {
                    if (IsCurrentItemEntry(HostLookup(id, sale.Prefab)))
                        _restoringItems.Remove(id);
                    else
                    {
                        _nextRestoreCheck = 0f;
                        FlushRestoredItems();
                    }
                }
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
                if (!PrepareTradePurchases(preparation)) return;
                RegisterTradePurchases(preparation, actor);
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
                    SessionGateway.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = input.Id },
                        DeliveryMethod.ReliableOrdered);
                }
                if (input.Author != Guid.Empty)
                    TradeSaleJournal.RecordAuthor(GameState.modData, trade.World, input.Author, -1);
            }
            MarketSync.Instance.ApplyCargoTrade(trade.Market, trade.Overhaul);
            WalletSync.Instance?.ApplyCargoTradeDelta(trade.SharedWallet);
            TradeSaleJournal.CommitCargo(GameState.modData, trade.World, trade.Trade);
            _cargoPreparations.Remove(trade.Trade);
            FlushReceivedItems();
            ReplyToCargoTrade(trade, CargoTradeReceipt.AwaitingSave);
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

        private void RegisterTradePurchases(CargoPreparation preparation, uint actor)
        {
            var purchases = preparation.Trade.Purchases;
            for (int i = 0; i < purchases.Length; i++)
            {
                var item = preparation.Items[i];
                var state = PurchaseState(purchases[i]);
                bool remotePersonalCart = state.CargoPort >= 0 && SessionGateway.IsDedicatedPlaying &&
                    actor != SessionGateway.LocalNetId();
                if (state.CargoPort < 0)
                {
                    if (!WireToWorld(state.Frame, state.BoatIndex, state.Pos, state.Rot, out var pos, out var rot))
                        throw new InvalidOperationException("Trade purchase position is no longer available");
                    item.transform.SetPositionAndRotation(pos, rot);
                    if (state.Frame == CoordFrame.Boat) EnsureBoatParentState(item, state.BoatIndex);
                    MoveProxyToItem(item, kinematic: false, Vector3.zero);
                }
                else if (remotePersonalCart)
                {
                    var carrier = TargetCargoCarrier(state.CargoPort);
                    if (carrier == null || carrier.cargo == null)
                        throw new InvalidOperationException("Trade purchase cart is no longer available");
                    item.transform.SetPositionAndRotation(carrier.transform.position, Quaternion.identity);
                    MoveProxyToItem(item, kinematic: true, Vector3.zero);
                }
                ApplyScalarState(item, state.Amount, state.Health, state.Sold, item.nailed);
                if (remotePersonalCart)
                {
                    EnterRemoteInventoryHidden(item, "host remote trade cargo #" + i);
                    _authoredPersonalCartPorts[item] = state.CargoPort;
                }
                else if (state.CargoPort >= 0 && TryApplyCargoMembership(item, state.CargoPort) != ItemApplyStatus.Applied)
                    throw new InvalidOperationException("Trade purchase cart is no longer available");
                if(purchases[i].Item.WalletTrade)MarkWalletTrade(item,false);
                RegisterOperationItem(item, state);
            }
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
            if (_retryingCargoPreparations || !SessionGateway.IsBubbleLeader() || _cargoPreparations.Count == 0) return;
            _retryingCargoPreparations = true;
            try
            {
                float now = Time.unscaledTime;
                foreach (var pair in _cargoPreparations.ToArray())
                {
                    var peer = pair.Value.Peer;
                    if (peer != null && peer.ConnectionState == ConnectionState.Connected)
                    {
                        Runtime.CoopBehaviour.Instance?.Dedicated?.Bubbles.RunWithEnvelopeSender(pair.Value.Actor, () => OnTradePurchase(pair.Value.Trade, peer));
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
                    _authoredPersonalCartPorts.Remove(item);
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
            ReplyToCargoTrade(trade, CargoTradeReceipt.Rejected, restored.ToArray());
            foreach (var entry in live) BroadcastSpawn(entry, peer, snapshot: true);
        }

        private void ReplyToCargoTrade(TradePurchaseMsg trade, CargoTradeReceipt status, int[] restored = null)
        {
            SessionGateway.Send(new TradeSaleReceiptMsg
            {
                World = trade.World, Sale = trade.Trade, CargoStatus = status,
                RestoredCargo = restored ?? Array.Empty<int>(),
            }, DeliveryMethod.ReliableOrdered);
        }

        private bool TryDeferCargoTradeSpawn(SpawnObjectMsg msg)
        {
            if (!SessionGateway.IsBubbleMember() || _tradeWorld == Guid.Empty) return false;
            var pending = PendingCargoTradeBatches;
            if (pending.Count == 0) return false;
            bool matchByAuthor = _pendingClientItems.HasPendingDurableSale(
                msg.AuthorRequester, SessionGateway.LocalNetId(), msg.AuthorRequestId, msg.PrefabIndex, out Guid author);
            for (int i = 0; i < pending.Count; i++)
            {
                var trade = pending[i];
                if (trade == null || !PendingCargoTrade(trade) || trade.Sales == null)
                    continue;
                for (int j = 0; j < trade.Sales.Length; j++)
                {
                    var sale = trade.Sales[j];
                    if ((sale.Instance > 0 && sale.Instance == msg.InstanceId) ||
                        (matchByAuthor && sale.Author == author))
                    {
                        // A rapid purchase/resale can suppress the visible spawn. The exact author
                        // reply still binds each held wallet leg before the pending author is retired.
                        if(matchByAuthor && sale.Author==author)
                        {
                            var item=_pendingClientItems.Resolve(msg.AuthorRequester,SessionGateway.LocalNetId(),
                                msg.AuthorRequestId,msg.PrefabIndex,msg.InstanceId);
                            if(!ReferenceEquals(item,null))WalletSync.Instance?.BindTradeItem(item,msg.InstanceId);
                        }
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
                                msg.AuthorRequester, SessionGateway.LocalNetId(), msg.AuthorRequestId, msg.PrefabIndex, out Guid author) &&
                            author == sale.Author)
                            (matched ?? (matched = new List<int>())).Add(kv.Key);
                    }
                    if (matched != null)
                    {
                        uint myNetId = SessionGateway.LocalNetId();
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
            // Review rows are never redispatched. Only a still-held payment in
            // this very session can complete a late, exact result on that row.
            if (trade == null && WalletSync.Instance?.HasNativeCargoBatch(receipt.Sale) == true)
                trade = journal.NeedsReconciliation.Find(batch => batch.World == receipt.World && batch.Trade == receipt.Sale);
            if (trade == null) return false;
            WalletSync.Instance?.ResolveNativeCargoBatch(trade.Trade,
                receipt.CargoStatus==CargoTradeReceipt.Committed || receipt.CargoStatus==CargoTradeReceipt.AwaitingSave);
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
                    _cargoTradeDirty = !PersistTradeProfile();
                    _nextCargoTradeRetry = 0f;
                }
                PurgeAcceptedCargoSales(trade);
                ReplayDeferredCargoSpawns(fromPeer);
                return true;
            }
            pending.Remove(trade);
            if (receipt.CargoStatus == CargoTradeReceipt.Rejected)
            {
                foreach (int id in receipt.RestoredCargo) ReviveTombstone(id);
                foreach (var sale in trade.Sales) _pendingClientItems.CancelSold(sale.Author);
                bool dedicated = SessionGateway.IsDedicatedActive;
                if (DedicatedItemPolicy.CanReverseRejectedCargoWallet(dedicated, !trade.PersonalWalletUnknown))
                    WalletSync.ReversePersonalCargoTrade(trade.PersonalWallet);
                else if (!journal.NeedsReconciliation.Contains(trade)) journal.NeedsReconciliation.Add(trade);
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
