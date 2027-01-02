using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.WorldServer
{
    public sealed partial class EconomyEngine
    {
        internal const byte CargoCheckoutWalTag = 16;
        private const byte WarehouseFactsVersion = 5;
        private const byte CargoCheckoutFactsVersion = 1, PriceGridCheckoutFactsVersion = 2;
        private const string PriceGridCargoIndex = "cargo.v1.pricegrid.items";
        private const int PriceGridCargoLimit = 4096;
        private const int CargoReceiptShardMaxBytes = 1 << 16;
        private const int CargoQuoteLifetimeMs = 30_000;

        private sealed class CargoPlan
        {
            public CargoTradeQuoteRequestMsg Request;
            public CargoTradeCatalog.Port Port;
            public Guid TreasuryId;
            public int WalletAtQuote, WalletAfter, NetCost;
            public int NewPrincipal, NewInterest, Repaid;
            public List<CreditUnit> Grants; // same order as the canonical granted item IDs; loans only
            public List<CreditUnit> Releases; // one row per sold ID (zero for ordinary cargo in a mixed sale)
            public List<CreditUnit> CreditRows => Grants ?? Releases;
            public bool BatchCredit => ChangesCredit && CreditRows?.Count > 1;
            public bool ChangesCredit => NewPrincipal > 0 || Repaid > 0;
            public string FinanceDetail = "";
            public uint Revision, WarehouseWriter;
            public Dictionary<int, float> Stock = new Dictionary<int, float>();
            public readonly List<CargoUnitTerm> UnitTerms = new List<CargoUnitTerm>();
            public List<CargoTradeCatalog.Good> Buys = new List<CargoTradeCatalog.Good>();
            public List<ItemRecord> Sales = new List<ItemRecord>();
        }

        private static bool SameCargoUnits(CargoPlan a, CargoPlan b)
        {
            if (a.UnitTerms.Count != b.UnitTerms.Count) return false;
            for (int i = 0; i < a.UnitTerms.Count; i++)
            {
                var x=a.UnitTerms[i]; var y=b.UnitTerms[i];
                if (x.ItemId!=y.ItemId || x.Good!=y.Good || x.Price!=y.Price || x.Principal!=y.Principal || x.Interest!=y.Interest) return false;
            }
            return true;
        }

        private sealed class LiveCargoQuote
        {
            public Guid QuoteId;
            public string CatalogDigest;
            public long Expiration;
            public CargoPlan Plan;
            public WarehouseDelivery Delivery;
        }

        // At most one outstanding quote per authenticated actor; quote/status
        // are not themselves durable economy events.
        private readonly Dictionary<Guid, LiveCargoQuote> _cargoQuotes = new Dictionary<Guid, LiveCargoQuote>();

        internal void ClearCargoQuote(Guid actor)
        {
            lock (_txLock)
            {
                _cargoQuotes.Remove(actor);
                _carrierQuotes.Remove(actor);
            }
        }

        internal CargoTradeQuoteMsg QuoteCargo(CargoTradeCatalog catalog, Guid actor, Vector3 position,
            CargoTradeQuoteRequestMsg request, long now, ServerModCompatCoordinator markets = null, bool itemize = false, WarehouseDelivery delivery = null)
        {
            lock (_txLock)
            {
                if (TryReadCargoReceipt(actor, request.RequestId, out _, out _))
                    return new CargoTradeQuoteMsg { RequestId = request.RequestId, Code = CargoTxCode.Conflict,
                        Detail = "This trade already has a server receipt." };
                if (!TryPlanCargo(catalog, actor, position, request, out var plan, out var code, out var detail, markets))
                    return new CargoTradeQuoteMsg { RequestId = request.RequestId, Code = code, Detail = detail };
                if (delivery != null && !delivery.Covers(actor, request, plan.Port, now))
                    return new CargoTradeQuoteMsg { RequestId = request.RequestId, Code = CargoTxCode.StaleQuote, Detail = CargoTxWire.BulkPlacementRefusal };
                Guid quoteId = Guid.NewGuid();
                delivery?.Quoted(quoteId, now);
                _cargoQuotes[actor] = new LiveCargoQuote { Plan = plan, QuoteId = quoteId, Delivery = delivery,
                    CatalogDigest = catalog.Digest, Expiration = now + CargoQuoteLifetimeMs };
                var result = new CargoTradeQuoteMsg { RequestId = request.RequestId, QuoteId = quoteId,
                    Code = CargoTxCode.Ok, NetCost = plan.NetCost, PortRevision = plan.Revision, Detail = plan.FinanceDetail };
                if (itemize && plan.ChangesCredit && request.PayoffItemId == 0)
                {
                    result.UnitTerms = plan.UnitTerms.ToArray();
                    // A sale worth more than a native int can still settle financially; it just cannot print.
                    if (!result.TryMerchandiseTotal(out _)) result.UnitTerms = Array.Empty<CargoUnitTerm>();
                }
                return result;
            }
        }

        internal CargoTradeReceiptMsg CargoStatus(Guid actor, ulong epoch, Guid request)
        {
            lock (_txLock)
            {
                if (epoch != _db.WorldEpoch || actor == Guid.Empty || request == Guid.Empty)
                    return CargoFailure(epoch, request, CargoTxCode.Conflict, "This trade belongs to a different world.");
                return TryReadCargoReceipt(actor, request, out _, out var receipt) ? receipt :
                    CargoFailure(epoch, request, CargoTxCode.NotFound, "No committed server receipt for this trade.");
            }
        }

        internal CargoTradeReceiptMsg CommitCargo(CargoTradeCatalog catalog, Guid actor, Vector3 position,
            CargoTradeCommitMsg commit, long now, out bool applied, out int portId, out Vector3 portPosition,
            ServerModCompatCoordinator markets = null, Action<EconomyStateMsg> publish = null, WorldClientSession buyerSession = null)
        {
            applied = false;
            portId = -1;
            portPosition = default;
            lock (_txLock)
            {
                if (actor == Guid.Empty || commit.RequestId == Guid.Empty || commit.QuoteId == Guid.Empty)
                    return CargoFailure(commit.WorldEpoch, commit.RequestId, CargoTxCode.Invalid, "Invalid trade request.");
                if (commit.WorldEpoch != _db.WorldEpoch)
                    return CargoFailure(commit.WorldEpoch, commit.RequestId, CargoTxCode.Conflict, "This trade belongs to a different world.");
                if (TryReadCargoReceipt(actor, commit.RequestId, out Guid originalQuote, out var receipt))
                    return originalQuote == commit.QuoteId ? receipt :
                        CargoFailure(commit.WorldEpoch, commit.RequestId, CargoTxCode.Conflict, "Trade identity is already in use.");
                CargoTradeReceiptMsg Fail(CargoTxCode reason, string detail) =>
                    CargoFailure(commit.WorldEpoch, commit.RequestId, reason, detail);
                if (catalog == null || WalTx.IsReadOnly)
                    return Fail(CargoTxCode.Disabled, "Authoritative cargo trading is unavailable.");
                if (!_cargoQuotes.TryGetValue(actor, out var quote) || quote.QuoteId != commit.QuoteId ||
                    quote.Plan.Request.RequestId != commit.RequestId || now >= quote.Expiration ||
                    (quote.Delivery != null && !quote.Delivery.ForBuyer(buyerSession)) ||
                    !string.Equals(quote.CatalogDigest, catalog.Digest, StringComparison.Ordinal))
                    return Fail(CargoTxCode.StaleQuote, "This quote expired; request a new quote.");
                // Consume each quote even on an explicit denial. Retrying an expired or
                // denied confirmation cannot invent a new checkout later.
                _cargoQuotes.Remove(actor);
                if (!TryPlanCargo(catalog, actor, position, quote.Plan.Request, out var plan, out var code, out var detail, markets))
                    return Fail(code, detail);
                if (quote.Delivery != null && !quote.Delivery.Fresh(commit.QuoteId, actor, plan.Request, plan.Port, now))
                    return Fail(CargoTxCode.StaleQuote, CargoTxWire.BulkPlacementRefusal);
                if (plan.Revision != quote.Plan.Revision || plan.WarehouseWriter != quote.Plan.WarehouseWriter ||
                    plan.NetCost != quote.Plan.NetCost ||
                    plan.TreasuryId != quote.Plan.TreasuryId || plan.WalletAtQuote != quote.Plan.WalletAtQuote ||
                    !SameCreditTerms(plan, quote.Plan) || !SameCargoUnits(plan, quote.Plan))
                    return Fail(CargoTxCode.StaleQuote, "The market or wallet changed; request a new quote.");
                uint payoff = plan.Request.PayoffItemId;
                var sold = new List<ItemRecord>(plan.Sales.Count);
                foreach (var original in plan.Sales)
                {
                    if (original.ItemRevision == uint.MaxValue || original.LifecycleRevision == uint.MaxValue)
                        return Fail(CargoTxCode.Conflict, "Cargo revision limit has been reached.");
                    var tombstone = original.Clone();
                    tombstone.Placement = ItemPlacementKind.Tombstone;
                    tombstone.HolderPlayerId = Guid.Empty;
                    tombstone.LifecycleRevision++;
                    tombstone.ItemRevision++;
                    tombstone.LastTickUtcMs = now;
                    tombstone.TombstoneReason = "CargoCheckout";
                    sold.Add(tombstone);
                }

                var granted = new List<ItemRecord>(plan.Buys.Count);
                foreach (var good in plan.Buys)
                {
                    uint id = granted.Count == 0 ? PeekNextItemId() : granted[granted.Count - 1].ItemId + 1u;
                    while (id <= int.MaxValue && _db.Items.ContainsKey(id)) id++;
                    if (id == 0 || id > int.MaxValue)
                        return Fail(CargoTxCode.Rejected, "No available world item identifiers.");
                    Vector3 at = plan.Port.Spawn; Quaternion rotation = plan.Port.Rotation;
                    if (quote.Delivery != null)
                    {
                        var pose = quote.Delivery.At(granted.Count);
                        at = pose.Real; rotation = pose.Rotation;
                    }
                    if (!_db.AllowsPrefab(good.Prefab)) return Fail(CargoTxCode.Rejected, "Unknown cargo prefab.");
                    var item = new ItemRecord { ItemId = id, PrefabIndex = good.Prefab,
                        Placement = ItemPlacementKind.WorldShore, LocalPos = at, LastConfirmedPos = at,
                        LocalRot = rotation, LastConfirmedRot = rotation,
                        Amount = good.Amount, Health = good.Health, LastTickUtcMs = now };
                    // A personal lender and personal wallet require personal collateral,
                    // even when an Embedded host crew shares other purchased items.
                    if (plan.Request.Borrow) SetAccess(item, ItemAccessMode.Personal, actor);
                    else AssignPurchase(item, actor, mission: false);
                    granted.Add(item);
                }

                if (PluginHooks != null)
                {
                    var veto = PluginHooks.EvaluateBeforeEconomyOp(new EconomyOpHookContext
                    {
                        PlayerId = actor, ActorNetId = GetPlayerNetIdLocked(actor),
                        OpKind = WalOpKind.CargoCheckout, PortId = plan.Port.Id,
                        TotalCostOrDelta = -(long)plan.NetCost, CurrencyIndex = plan.Port.Currency,
                        TargetItemId = sold.Count > 0 ? sold[0].ItemId : payoff,
                    });
                    if (veto.IsDenied)
                        return Fail(CargoTxCode.Rejected, "Cargo transaction declined by server policy.");
                }

                byte[] stock = null;
                EconomyStateMsg projection = null;
                if (PluginHooks != null)
                {
                    // A policy hook can re-enter and change the selected cargo, wallet,
                    // market, active crew, credit state or next item ID. Recheck before writing facts.
                    if (_receipts.TryGet(actor, commit.RequestId, now, out _) ||
                        !TryPlanCargo(catalog, actor, position, plan.Request, out var current, out _, out _, markets) ||
                        (quote.Delivery != null && !quote.Delivery.Fresh(commit.QuoteId, actor, current.Request, current.Port, now)) ||
                        current.Revision != plan.Revision || current.WarehouseWriter != plan.WarehouseWriter ||
                        current.WalletAtQuote != plan.WalletAtQuote ||
                        current.TreasuryId != plan.TreasuryId || current.NetCost != plan.NetCost ||
                        current.ChangesCredit != plan.ChangesCredit ||
                        !SameCreditTerms(current, plan) || !SameCargoUnits(current, plan) ||
                        current.Buys.Count != granted.Count || current.Sales.Count != sold.Count ||
                        (granted.Count != 0 && PeekNextItemId() != granted[0].ItemId))
                        return Fail(CargoTxCode.StaleQuote, "The warehouse or wallet changed; request a new quote.");
                    for (int i = 0; i < granted.Count; i++)
                    {
                        if (_db.Items.ContainsKey(granted[i].ItemId))
                            return Fail(CargoTxCode.StaleQuote, "The warehouse or wallet changed; request a new quote.");
                    }
                    for (int i = 0; i < sold.Count; i++)
                    {
                        if (current.Sales[i].ItemId != sold[i].ItemId ||
                            !_db.Items.TryGetValue(sold[i].ItemId, out var liveSold) ||
                            liveSold == null || liveSold.Placement == ItemPlacementKind.Tombstone ||
                            liveSold.ItemRevision + 1u != sold[i].ItemRevision ||
                            liveSold.LifecycleRevision + 1u != sold[i].LifecycleRevision)
                            return Fail(CargoTxCode.StaleQuote, "The warehouse or wallet changed; request a new quote.");
                    }
                }
                if (catalog.LiveWarehouse &&
                    !markets.StageWarehouse(plan.Port.Id, plan.Revision, plan.Stock, granted.Count != 0, out stock, out projection))
                    return Fail(CargoTxCode.StaleQuote, "The warehouse or wallet changed; request a new quote.");
                var result = new CargoTradeReceiptMsg { RequestId = commit.RequestId,
                    WorldEpoch = _db.WorldEpoch, Code = CargoTxCode.Ok,
                    OperationId = Math.Max(_db.LastOperationId, _wal.LastOperationId) + 1,
                    PortRevision = payoff != 0 ? 0u : plan.Revision + 1, NetCost = plan.NetCost, Detail = plan.FinanceDetail, ChangedCredit = plan.ChangesCredit,
                    GrantedIds = granted.ConvertAll(i => i.ItemId).ToArray(),
                    SoldIds = sold.ConvertAll(i => i.ItemId).ToArray() };
                byte[] receiptBody = EncodeCargoReceipt(result);
                string shard = CargoShardKey(commit.RequestId);
                _db.Sidecars.TryGetValue(shard, out var old);
                if ((old?.Length ?? 0) + receiptBody.Length + 34 > CargoReceiptShardMaxBytes)
                    return Fail(CargoTxCode.Busy, "Cargo receipt storage reached its limit. Contact the server operator.");
                if (!catalog.LiveWarehouse) stock = payoff != 0 ? Array.Empty<byte>() : EncodeCargoStock(plan.Port.Id, result.PortRevision, plan.Stock);
                byte[] requestBody;
                var writer = new NetDataWriter();
                plan.Request.Serialize(writer);
                requestBody = writer.CopyData();
                byte[] facts = EncodeFacts(w =>
                {
                    w.Write(CargoCheckoutWalTag);
                    w.Write(catalog.LiveWarehouse ? WarehouseFactsVersion : payoff != 0 ? CreditPayoffFactsVersion : plan.BatchCredit ? CreditBatchFactsVersion : plan.ChangesCredit ? CreditCheckoutFactsVersion : catalog.PriceGrid != null ? PriceGridCheckoutFactsVersion : CargoCheckoutFactsVersion);
                    w.Write(commit.QuoteId.ToByteArray());
                    w.Write(plan.TreasuryId.ToByteArray());
                    w.Write(plan.WalletAfter); w.Write(plan.Port.Currency); w.Write(plan.Port.Id);
                    w.Write((ushort)requestBody.Length); w.Write(requestBody);
                    w.Write(stock.Length); w.Write(stock);
                    w.Write((byte)sold.Count); foreach (var item in sold) WorldDatabase.WriteItem(w, item, 7);
                    w.Write((byte)granted.Count); foreach (var item in granted) WorldDatabase.WriteItem(w, item, 7);
                    if (plan.BatchCredit)
                    {
                        var collateral = plan.Request.Borrow ? granted : sold;
                        w.Write((byte)plan.CreditRows.Count);
                        for (int i = 0; i < plan.CreditRows.Count; i++)
                        {
                            w.Write(collateral[i].ItemId);
                            w.Write(plan.CreditRows[i].Principal); w.Write(plan.CreditRows[i].Interest);
                        }
                    }
                    else if (plan.ChangesCredit) { w.Write(plan.NewPrincipal); w.Write(plan.NewInterest); }
                });
                bool didApply = false;
                void ApplyCommitted(ulong op)
                {
                    didApply = true;
                    ApplyCargoCheckout(actor, op, commit.QuoteId, plan.TreasuryId, plan.Port.Currency,
                        plan.Port.Id, plan.WalletAfter, stock, sold, granted, result, receiptBody, catalog.PriceGrid != null,
                        plan.NewPrincipal, plan.NewInterest, plan.ChangesCredit, payoff, catalog.LiveWarehouse, plan.BatchCredit ? plan.CreditRows : null);
                    if (catalog.LiveWarehouse) markets.PublishWarehouse(projection);
                }

                // LiveWarehouse has already staged its authoritative stock and
                // exact V5 bytes. Leave pilot and finance routes on their prior path.
                if (plan.BatchCredit && !TryFenceBulkCargoCredit())
                    return Fail(CargoTxCode.Busy, "Could not safely persist this bulk credit order; no funds or cargo changed.");
                var committed = catalog.LiveWarehouse
                    ? CommitExistingCommerce(new PreparedExistingCommerce(WalOpKind.CargoCheckout, actor,
                        commit.RequestId, facts, receiptBody, ApplyCommitted), now)
                    : CommitAndReceipt(WalOpKind.CargoCheckout, actor, commit.RequestId, now, facts, receiptBody, ApplyCommitted);
                applied = didApply;
                if (!didApply)
                    return TryReadCargoReceipt(actor, commit.RequestId, out _, out var cached)
                        ? cached
                        : Fail(CargoTxCode.Conflict, "This cargo trade request was already finalized.");
                portId = plan.Port.Id;
                portPosition = plan.Port.Anchor;
                if (projection != null) publish?.Invoke(projection);
                NotifyCommittedEconomyOp(committed, WalOpKind.CargoCheckout, actor, plan.Port.Id,
                    -(long)plan.NetCost, plan.Port.Currency, sold.Count + granted.Count, 0, now);
                return result;
            }
        }

        private bool TryPlanCargo(CargoTradeCatalog catalog, Guid actor, Vector3 position,
            CargoTradeQuoteRequestMsg request, out CargoPlan plan, out CargoTxCode code, out string detail,
            ServerModCompatCoordinator markets = null)
        {
            plan = null; code = CargoTxCode.Rejected;
            if (catalog == null || WalTx.IsReadOnly)
            { code = CargoTxCode.Disabled; detail = "Authoritative cargo trading is unavailable."; return false; }
            if (catalog.LiveWarehouse && (request.Borrow || request.PayoffItemId != 0 || markets == null ||
                request.Buys.Length + request.Sales.Length != 1 || (request.Buys.Length == 1 && request.Buys[0].Quantity != 1)))
            { detail = "Select one vanilla cargo purchase or sale."; return false; }
            if (request.PayoffItemId != 0)
                return TryPlanPayoff(catalog, actor, position, request, out plan, out code, out detail);
            bool native = catalog.PriceGrid?.NativeQuotes == true;
            // Published mod books select one good at a time (1/5/10/20). Keep the
            // original basket cap for mixed orders and the single-unit legacy grid.
            bool singleBook = !catalog.LiveWarehouse && catalog.PriceGrid == null &&
                ((request.Buys.Length == 1 && request.Sales.Length == 0) || (request.Buys.Length == 0 && request.Sales.Length > CargoTxWire.Limit));
            int units = native || singleBook ? CargoTxWire.NativeLimit : CargoTxWire.Limit;
            if (actor == Guid.Empty || request.RequestId == Guid.Empty ||
                (request.Sales.Length == 0 && request.Buys.Length == 0) ||
                request.Sales.Length > units || request.Buys.Length > units)
            { code = CargoTxCode.Invalid; detail = "Invalid cargo basket."; return false; }
            if (!catalog.Ports.TryGetValue(request.PortId, out var port) || (!catalog.LiveWarehouse && port.Currency != request.Currency))
            { detail = "This port or currency is not in the server cargo catalog."; return false; }
            if (!IsFiniteVec3(position) || (position - port.Anchor).sqrMagnitude > 35f * 35f)
            { detail = "Move closer to the cargo merchant."; return false; }
            if (!_db.Players.TryGetValue(actor, out var player))
            { detail = "Player not available."; return false; }
            var wallet = ResolveActiveWallet(player, out var treasury);
            if (wallet == null || port.Currency >= wallet.Length)
            { detail = "Wallet not available."; return false; }
            uint revision;
            Dictionary<int, float> state;
            if (catalog.LiveWarehouse)
            {
                if (markets.PrimaryEconomyNetId == 0)
                { detail = "Waiting for the market authority."; return false; }
                if (treasury != null && !treasury.MemberPlayerIds.Contains(actor))
                { detail = "Crew changed; try again."; return false; }
                int selection;
                if (request.Buys.Length == 1) selection = request.Buys[0].Good;
                else if (_db.Items.TryGetValue(request.Sales[0].ItemId, out var cargo) &&
                    port.TryGoodForPrefab(cargo.PrefabIndex, out var offered)) selection = offered.Id;
                else { detail = "Warehouse cargo not found."; return false; }
                if (!markets.TryWarehouseStock(port, selection, request.Currency, out float supply, out float rate, out revision) ||
                    request.Currency >= wallet.Length)
                { detail = "Wait for shared stock and rates or check the selected currency."; return false; }
                port = port.ForPayment(request.Currency, rate);
                state = new Dictionary<int, float> { [selection] = supply };
            }
            else state = ReadCargoStock(port, out revision);
            if (revision == uint.MaxValue)
            { detail = "Market revision limit has been reached."; return false; }

            bool grid = catalog.PriceGrid != null;
            var paidCargo = grid ? ReadPriceGridCargo() : null;
            var loans = ReadCreditLedger();
            if (request.Borrow && (!grid || catalog.Credit == null || request.Buys.Length != 1 || request.Sales.Length != 0 ||
                request.Buys[0].Quantity < 1 || request.Buys[0].Quantity > units ||
                (request.Buys[0].Quantity != 1 && (!native || !catalog.Credit.Native || !CanPrepareBulkCargoCredit)) ||
                loans.Count + request.Buys[0].Quantity > PriceGridCargoLimit))
            { detail = "Cargo credit is unavailable for this request."; return false; }
            if (grid) PruneRetiredPriceGridCargo(paidCargo);
            if (native && !(request.Buys.Length == 0 || (request.Buys.Length == 1 && request.Sales.Length == 0)))
            { detail = "Select one cargo good and one action per quote."; return false; }
            if (grid && !native && (request.Sales.Length + request.Buys.Length != 1 ||
                (request.Buys.Length != 0 && request.Buys[0].Quantity != 1)))
            { detail = "This pilot supports a single ordinary cargo per transaction."; return false; }
            if (grid && request.Buys.Length != 0 && paidCargo.Count + (int)request.Buys[0].Quantity > PriceGridCargoLimit)
            { detail = "The cargo pilot has reached its outstanding item limit."; return false; }
            var result = new CargoPlan { Request = request, Port = port, Revision = revision, Stock = state,
                WarehouseWriter = catalog.LiveWarehouse ? markets.PrimaryEconomyNetId : 0,
                TreasuryId = treasury?.CrewId ?? Guid.Empty, WalletAtQuote = wallet[port.Currency] };
            long net = 0;
            var seen = new HashSet<uint>();
            bool multiSale = native && catalog.Credit?.Native == true && request.Sales.Length > 1 && CanPrepareBulkCargoCredit;
            if (multiSale) result.Releases = new List<CreditUnit>(request.Sales.Length);
            foreach (var line in request.Sales)
            {
                loans.TryGetValue(line.ItemId, out var credit);
                if (grid && !paidCargo.Contains(line.ItemId))
                { detail = "Only cargo acquired in this pilot can be sold here."; return false; }
                if (credit != null && (catalog.Credit == null || credit.Port != port.Id || credit.Currency != port.Currency ||
                    credit.Owner != actor || result.TreasuryId != Guid.Empty || request.Buys.Length != 0 || (request.Sales.Length != 1 && !multiSale)))
                { detail = "Only the borrower can settle this cargo credit at its originating warehouse."; return false; }
                if (!seen.Add(line.ItemId) || !_db.Items.TryGetValue(line.ItemId, out var item) ||
                    item.ItemId == 0 || item.ItemId > int.MaxValue || line.Revision != item.ItemRevision ||
                    !item.IsSold || item.MissionIndex >= 0 || item.Placement != ItemPlacementKind.WorldShore ||
                    item.HolderPlayerId != Guid.Empty || item.ParentItemId != 0 || item.Nailed ||
                    item.VesselId != Guid.Empty || !IsFiniteVec3(item.LocalPos) ||
                    !port.ContainsSaleCargo(item.LocalPos) ||
                    // No authoritative warehouse provider negotiates a cart or
                    // house/container sale. inv:100+cartId is not a market match.
                    WorldServerHost.HasNonWorldSceneMetadata(item.SceneKey) ||
                    !port.TryGoodForPrefab(item.PrefabIndex, out var good) ||
                    !CargoTradeCatalog.IsFinite(item.Amount) || !CargoTradeCatalog.IsFinite(item.Health) ||
                    item.Amount < good.MinAmount || item.Health < good.MinHealth ||
                    !(credit == null ? CanSellCargo(player, item) : ItemAccessPolicyEngine.CanSellCargo(_db, OwnershipPolicy, player, item)))
                { detail = "Cargo changed, is incomplete or cannot be sold at this warehouse."; return false; }
                if (grid)
                {
                    bool sampled = EoCargoCondition.TryRead(item.ExtraValues, out var condition);
                    if (!sampled && catalog.PriceGrid.RequiresVerifiedCondition)
                    { detail = "Cargo condition is not verified by the current world yet. Wait for synchronization and request a new quote."; return false; }
                    if ((!sampled && EoCargoCondition.Tagged(item.ExtraValues)) || (sampled && !condition.IsPristine))
                    { detail = "The price grid can only quote unopened, undamaged cargo."; return false; }
                }
                foreach (var child in _db.Items.Values)
                    if (child.ParentItemId == item.ItemId && child.Placement != ItemPlacementKind.Tombstone)
                    { detail = "A nonempty container cannot be sold."; return false; }
                if ((native || singleBook) && result.Sales.Count > 0 && result.Sales[0].PrefabIndex != item.PrefabIndex)
                { detail = "Select one cargo good and one action per quote."; return false; }
                float next = state[good.Id] + 1f;
                if (!port.TryPrice(good, grid ? state[good.Id] : next, buy: false, out int price))
                { detail = "This item cannot be priced at the current stock."; return false; }
                if (credit != null)
                {
                    if ((long)result.Repaid + credit.Due > int.MaxValue) { detail = "Bulk repayment exceeds the wallet limit."; return false; }
                    result.Repaid += credit.Due;
                    net += credit.Due;
                    result.FinanceDetail = "Repays cargo credit of " + result.Repaid + " local coins.";
                }
                result.Releases?.Add(credit == null ? default : new CreditUnit(credit.Principal, credit.Interest));
                if (catalog.Credit != null)
                    result.UnitTerms.Add(new CargoUnitTerm { ItemId=item.ItemId, Good=good.Id, Price=price,
                        Principal=credit?.Principal ?? 0, Interest=credit?.Interest ?? 0 });
                state[good.Id] = next; net -= price; result.Sales.Add(item);
            }
            foreach (var line in request.Buys)
            {
                if (line.Quantity == 0 || line.Quantity + result.Buys.Count > units ||
                    !port.Goods.TryGetValue(line.Good, out var good) || !good.CanBuy)
                { detail = "Requested cargo is not available."; return false; }
                for (int i = 0; i < line.Quantity; i++)
                {
                    float supply = state[good.Id];
                    if (supply < good.PurchaseLimit || !port.TryPrice(good, supply, buy: true, out int price))
                    { detail = "The market cannot supply the entire basket."; return false; }
                    if (request.Borrow)
                    {
                        if (!TryBorrow(catalog, result, player, loans, price, out detail)) return false;
                        net -= result.Grants[result.Grants.Count - 1].Principal;
                    }
                    if (catalog.Credit != null)
                    {
                        var unit = request.Borrow ? result.Grants[result.Grants.Count - 1] : default;
                        result.UnitTerms.Add(new CargoUnitTerm { Good=good.Id, Price=price, Principal=unit.Principal, Interest=unit.Interest });
                    }
                    state[good.Id] = supply - 1f; net += price; result.Buys.Add(good);
                }
            }
            long after = result.WalletAtQuote - net;
            if (after > int.MaxValue || after < 0 || net < int.MinValue || net > int.MaxValue)
            { detail = "Insufficient funds or wallet limit reached."; return false; }
            result.WalletAfter = (int)after; result.NetCost = (int)net;
            plan = result; code = CargoTxCode.Ok; detail = "";
            return true;
        }

        internal MarketSnapshotMsg CargoMarketSnapshot(CargoTradeCatalog catalog, MarketQueryMsg query)
        {
            if (catalog == null || query == null || !catalog.Ports.TryGetValue(query.PortId, out var port)) return null;
            lock (_txLock)
            {
                var current = ReadCargoStock(port, out uint rev);
                var goods = new List<MarketGoodsDto>(port.Goods.Count);
                foreach (var entry in port.Goods.Values)
                {
                    bool available = port.TryPrice(entry, current[entry.Id], true, out int cost);
                    if (entry.PriceGrid != null && (!available || !entry.CanBuy || current[entry.Id] < entry.PurchaseLimit))
                        cost = MarketGoodsDto.UnavailablePrice;
                    goods.Add(new MarketGoodsDto { GoodId = entry.Id, BasePrice = entry.BasePrice,
                        CurrentPrice = cost, Supply = current[entry.Id] });
                }
                return new MarketSnapshotMsg
                {
                    RequestId = query.RequestId, PortId = query.PortId, PortRevision = rev, Goods = goods.ToArray(),
                    CurrencyRates = new CurrencyRatesDto { Rates = (double[])catalog.Rates.Clone(), FxDay = catalog.PriceGrid?.FxDay ?? 0 },
                    Events = Array.Empty<ActiveEventsDto>(),
                };
            }
        }

        private static CargoTradeReceiptMsg CargoFailure(ulong epoch, Guid request, CargoTxCode code, string detail) =>
            new CargoTradeReceiptMsg { WorldEpoch = epoch, RequestId = request, Code = code, Detail = detail };

        private static string CargoStockKey(int port) => "cargo.v1.stock." + port.ToString(CultureInfo.InvariantCulture);
        private Dictionary<int, float> ReadCargoStock(CargoTradeCatalog.Port port, out uint revision)
        {
            revision = 1;
            var stock = new Dictionary<int, float>(port.Goods.Count);
            foreach (var good in port.Goods.Values) stock.Add(good.Id, good.Production);
            if (!_db.Sidecars.TryGetValue(CargoStockKey(port.Id), out var blob)) return stock;
            using (var r = new BinaryReader(new MemoryStream(blob, false)))
            {
                if (r.ReadInt32() != port.Id) throw new InvalidDataException("Cargo stock belongs to another port.");
                revision = r.ReadUInt32();
                int count = r.ReadUInt16();
                if (revision < 2 || count != stock.Count || r.BaseStream.Length - r.BaseStream.Position != count * 8)
                    throw new InvalidDataException("Invalid cargo stock checkpoint.");
                var recorded = new HashSet<int>();
                for (int i = 0; i < count; i++)
                {
                    int good = r.ReadInt32();
                    float amount = r.ReadSingle();
                    if (!recorded.Add(good) || !stock.ContainsKey(good) || !CargoTradeCatalog.IsFinite(amount))
                        throw new InvalidDataException("Cargo stock does not match the catalog.");
                    stock[good] = amount;
                }
            }
            return stock;
        }

        private byte[] EncodeCargoStock(int port, uint revision, Dictionary<int, float> amounts) =>
            EncodeFacts(w =>
            {
                w.Write(port); w.Write(revision); w.Write((ushort)amounts.Count);
                var goods = new List<int>(amounts.Keys); goods.Sort();
                foreach (int id in goods) { w.Write(id); w.Write(amounts[id]); }
            });

        private static string CargoShardKey(Guid request) =>
            "cargo.v1.receipt." + request.ToByteArray()[0].ToString("x2", CultureInfo.InvariantCulture);
        private static byte[] EncodeCargoReceipt(CargoTradeReceiptMsg receipt)
        {
            var w = new NetDataWriter(); receipt.Serialize(w); return w.CopyData();
        }

        private bool TryReadCargoReceipt(Guid actor, Guid request, out Guid quote, out CargoTradeReceiptMsg receipt)
        {
            quote = default; receipt = null;
            if (!_db.Sidecars.TryGetValue(CargoShardKey(request), out var bytes)) return false;
            using (var r = new BinaryReader(new MemoryStream(bytes, false)))
            while (r.BaseStream.Position < r.BaseStream.Length)
            {
                Guid owner = new Guid(r.ReadBytes(16));
                Guid token = new Guid(r.ReadBytes(16));
                int len = r.ReadUInt16();
                if (len < 48 || len > 1024 || len > r.BaseStream.Length - r.BaseStream.Position)
                    throw new InvalidDataException("Invalid cargo receipt index.");
                if (owner != actor) { r.BaseStream.Seek(len, SeekOrigin.Current); continue; }
                var found = new CargoTradeReceiptMsg();
                found.Deserialize(new NetDataReader(r.ReadBytes(len)));
                if (found.RequestId != request || found.WorldEpoch != _db.WorldEpoch) continue;
                quote = token; receipt = found; return true;
            }
            return false;
        }

        private void ApplyCargoCheckout(Guid actor, ulong op, Guid quote, Guid treasury, byte currency, int port,
            int after, byte[] stock, List<ItemRecord> sold, List<ItemRecord> granted,
            CargoTradeReceiptMsg receipt, byte[] receiptBody, bool priceGrid,
            int principal, int interest, bool creditFacts, uint payoff, bool warehouse = false, List<CreditUnit> batch = null)
        {
            if (receipt.OperationId != op || receipt.WorldEpoch != _db.WorldEpoch)
                throw new InvalidDataException("Cargo receipt does not match the world transaction.");
            byte[] updatedLoans = CreditAfterCheckout(actor, treasury, currency, port, sold, granted, principal, interest, creditFacts, payoff, receipt.NetCost, batch);
            var wallet = treasury == Guid.Empty ? _db.Players[actor].Currencies : _db.Crews[treasury].Treasury;
            if (warehouse && (after < 0 || currency >= wallet.Length ||
                (long)wallet[currency] - receipt.NetCost != after || receipt.PortRevision < 2 ||
                sold.Count + granted.Count != 1 || !ServerModCompatCoordinator.ValidExchangeSnapshot(stock, receipt.PortRevision)))
                throw new InvalidDataException("Invalid vanilla checkout wallet or stock.");
            string shard = CargoShardKey(receipt.RequestId);
            _db.Sidecars.TryGetValue(shard, out var old);
            if ((old?.Length ?? 0) + receiptBody.Length + 34 > CargoReceiptShardMaxBytes)
                throw new InvalidDataException("Cargo receipt exceeds the durable shard limit.");
            byte[] updated = EncodeFacts(w =>
            {
                if (old != null) w.Write(old);
                w.Write(actor.ToByteArray()); w.Write(quote.ToByteArray());
                w.Write((ushort)receiptBody.Length); w.Write(receiptBody);
            });
            if (priceGrid && payoff == 0)
            {
                var paid = ReadPriceGridCargo();
                foreach (var item in sold)
                    if (!paid.Remove(item.ItemId)) throw new InvalidDataException("Pilot sale lacks a paid cargo grant.");
                PruneRetiredPriceGridCargo(paid);
                foreach (var item in granted)
                    if (!paid.Add(item.ItemId)) throw new InvalidDataException("Duplicate paid cargo grant.");
                if (paid.Count > PriceGridCargoLimit) throw new InvalidDataException("Pilot cargo index exceeded its bound.");
                var sorted = new List<uint>(paid); sorted.Sort();
                _db.Sidecars[PriceGridCargoIndex] = EncodeFacts(w => { foreach (uint id in sorted) w.Write(id); });
            }
            if (batch != null)
                _db.Sidecars[DurableWorldLayout.FeatureSidecar] = DurableWorldLayout.Encode(_db.RequiredDurableFeatures | DurableWorldFeatures.CargoBatchCreditV1);
            if (updatedLoans != null) _db.Sidecars[CreditLedgerKey] = updatedLoans;
            wallet[currency] = after;
            foreach (var item in sold) _db.Items[item.ItemId] = item;
            foreach (var item in granted)
            {
                _db.Items[item.ItemId] = item;
                if (_db.NextItemId <= item.ItemId) _db.NextItemId = item.ItemId + 1;
            }
            if (warehouse) _db.Sidecars[ServerModCompatCoordinator.SidecarMarket] = stock;
            else if (payoff == 0) _db.Sidecars[CargoStockKey(port)] = stock;
            _db.Sidecars[shard] = updated;
            AdvanceOp(op);
        }

        private void PruneRetiredPriceGridCargo(HashSet<uint> ids) =>
            ids.RemoveWhere(id => !_db.Items.TryGetValue(id, out var item) || item.Placement == ItemPlacementKind.Tombstone);

        private HashSet<uint> ReadPriceGridCargo()
        {
            var result = new HashSet<uint>();
            if (!_db.Sidecars.TryGetValue(PriceGridCargoIndex, out var raw)) return result;
            if (raw == null || raw.Length % 4 != 0 || raw.Length / 4 > PriceGridCargoLimit)
                throw new InvalidDataException("Invalid paid cargo index.");
            using (var reader = new BinaryReader(new MemoryStream(raw, false)))
                while (reader.BaseStream.Position < reader.BaseStream.Length)
                {
                    uint id = reader.ReadUInt32();
                    if (id == 0 || id > int.MaxValue || !result.Add(id)) throw new InvalidDataException("Invalid paid cargo item ID.");
                }
            return result;
        }

        private void ReplayCargoCheckout(BinaryReader r, WalRecord entry)
        {
            byte version = r.ReadByte();
            bool payoff = version == CreditPayoffFactsVersion;
            bool warehouse = version == WarehouseFactsVersion;
            bool multi = version == CreditBatchFactsVersion;
            if (entry.OpKind != (ushort)WalOpKind.CargoCheckout || (version != CargoCheckoutFactsVersion && version != PriceGridCheckoutFactsVersion && version != CreditCheckoutFactsVersion && !payoff && !warehouse && !multi))
                throw new InvalidDataException("Unsupported cargo checkout WAL record.");
            Guid quote = new Guid(r.ReadBytes(16)), treasury = new Guid(r.ReadBytes(16));
            int after = r.ReadInt32(); byte currency = r.ReadByte(); int port = r.ReadInt32();
            int requestLen = r.ReadUInt16();
            if (requestLen < 23 || requestLen > 256) throw new InvalidDataException("Invalid cargo checkout intent.");
            var intent = new CargoTradeQuoteRequestMsg(); intent.Deserialize(new NetDataReader(r.ReadBytes(requestLen)));
            int stockLen = r.ReadInt32();
            if (payoff ? stockLen != 0 : stockLen < 10 || stockLen > (warehouse ? 2 * 1024 * 1024 + 84 : 4096)) throw new InvalidDataException("Invalid cargo stock length.");
            byte[] stock = r.ReadBytes(stockLen);
            List<ItemRecord> ReadItems()
            {
                int count = r.ReadByte();
                if (count > CargoTxWire.NativeLimit) throw new InvalidDataException("Invalid cargo checkout item count.");
                var items = new List<ItemRecord>(count);
                for (int i = 0; i < count; i++) items.Add(WorldDatabase.ReadItem(r, 7));
                return items;
            }
            var sold = ReadItems(); var granted = ReadItems();
            bool credit = version == CreditCheckoutFactsVersion || payoff || multi;
            List<CreditUnit> batch = null;
            int principal = 0, interest = 0;
            if (multi)
            {
                int count = r.ReadByte();
                bool borrow = intent.Borrow;
                if (count < 2 || count > CargoTxWire.NativeLimit ||
                    (borrow ? granted.Count != count || sold.Count != 0 || intent.Buys.Length != 1 ||
                        intent.Buys[0].Quantity != count || intent.Sales.Length != 0 :
                        sold.Count != count || granted.Count != 0 || intent.Sales.Length != count || intent.Buys.Length != 0))
                    throw new InvalidDataException("Invalid bulk credit checkout.");
                batch = new List<CreditUnit>(count);
                var collateral = borrow ? granted : sold;
                for (int i = 0; i < count; i++)
                {
                    uint id = r.ReadUInt32();
                    var unit = new CreditUnit(r.ReadInt32(), r.ReadInt32());
                    if (id != collateral[i].ItemId || (!borrow && intent.Sales[i].ItemId != id) ||
                        (!unit.Valid && (borrow || unit.Principal != 0 || unit.Interest != 0)))
                        throw new InvalidDataException("Invalid per-crate credit terms.");
                    batch.Add(unit);
                    if (borrow)
                    {
                        if ((long)principal + unit.Principal > int.MaxValue || (long)interest + unit.Interest > int.MaxValue)
                            throw new InvalidDataException("Invalid bulk credit totals.");
                        principal += unit.Principal; interest += unit.Interest;
                    }
                }
            }
            else if (credit) { principal = r.ReadInt32(); interest = r.ReadInt32(); }
            if (payoff != intent.IsStandalonePayoff || intent.Borrow != (credit && principal > 0) || (credit && after < 0))
                throw new InvalidDataException("Invalid cargo credit intent.");
            var receipt = new CargoTradeReceiptMsg(); receipt.Deserialize(new NetDataReader(entry.Receipt));
            if (r.BaseStream.Position != r.BaseStream.Length || quote == Guid.Empty ||
                intent.RequestId != entry.ClientRequestGuid || receipt.RequestId != entry.ClientRequestGuid ||
                receipt.Code != CargoTxCode.Ok || currency > 3 ||
                (payoff ? receipt.PortRevision != 0 : port != intent.PortId || currency != intent.Currency) ||
                stock.Length != stockLen || sold.Count != receipt.SoldIds.Length || granted.Count != receipt.GrantedIds.Length)
                throw new InvalidDataException("Invalid cargo checkout record.");
            for (int i = 0; i < sold.Count; i++)
                if (sold[i].ItemId != receipt.SoldIds[i] || sold[i].Placement != ItemPlacementKind.Tombstone)
                    throw new InvalidDataException("Invalid sold cargo record.");
            for (int i = 0; i < granted.Count; i++)
                if (granted[i].ItemId != receipt.GrantedIds[i] || granted[i].Placement != ItemPlacementKind.WorldShore)
                    throw new InvalidDataException("Invalid granted cargo record.");
            ApplyCargoCheckout(entry.PlayerId, entry.OperationId, quote, treasury, currency, port,
                after, stock, sold, granted, receipt, entry.Receipt, version != CargoCheckoutFactsVersion && !warehouse,
                principal, interest, credit, intent.PayoffItemId, warehouse, batch);
        }
    }
}
