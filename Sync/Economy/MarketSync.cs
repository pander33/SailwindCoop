using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// One set of markets for the crew when Economy Overhaul runs on the host and the client (stage 7 of
    /// <c>ECONOMY_OVERHAUL_PLAN.md</c>). Without it every machine runs EO's market simulation with its
    /// own random rolls, so stock, prices, demand events and currency rates drift apart within hours.
    ///
    /// <para>The host's markets are the crew's. The host sends each ready client the stock of every
    /// port's market (<c>IslandMarket.currentSupply</c>, from which the game and EO compute prices),
    /// EO's capacity bonus per port, its currency rates and its demand events: what changed since the
    /// last state sent to that client, checked once a second, and everything every 20 s. A client that
    /// has had one stops EO's market cycle, its demand rolls and its currency day (<see cref="Mirrors"/>)
    /// and shows the host's values.</para>
    ///
    /// <para>A client's own trades (the trade book, shops, the currency booth) change its copy at once,
    /// so the price it pays is the one it saw. What a trade changed is measured around the trade
    /// (<see cref="BeginTrade"/>/<see cref="EndTrade"/>) and sent as <see cref="EconomyDeltaMsg"/>; the
    /// host adds it to its markets and acknowledges it in the next state (<c>AckSeq</c>). Until then the
    /// client keeps showing its change on top of the host's values, as the shared wallet does.</para>
    ///
    /// <para>Left per machine: price reports of other ports (the trade book's rumours), EO's trader
    /// fleet and its visible hulls, cargo condition, mission warehouses. The fleet's own trades on a
    /// client change that client's copy only until the next state.</para>
    /// </summary>
    public sealed class MarketSync
    {
        public static MarketSync Instance { get; private set; }

        private const float ScanSecs = 1f;
        private const float FullSecs = 20f;

        private readonly CoopNet _net;
        private Runtime.CoopLog.Repeat _failures;

        public MarketSync(CoopNet net)
        {
            _net = net;
            Instance = this;
        }

        /// <summary>Client: the host shares its markets, so this machine's own market simulation stays off.</summary>
        public bool Mirrors => _mirrors && SessionGateway.IsP2PClientOrDedicated(_net);
        private bool _dedicatedSeeded;
        private float _dedicatedSeedAt;
        internal bool MirrorsVanilla => Mirrors && BetterTradeBookCompat.Ready;
        internal bool TradeInProgress => _tradeDepth != 0;


        // ---- Markets of this world ------------------------------------------------

        private Port[] _portsSeen;
        private Port[] _marketOwners = Array.Empty<Port>();
        private IslandMarket[] _markets = Array.Empty<IslandMarket>();
        private float _retryMissingAt;

        private IslandMarket[] Markets(bool retryUnresolved = false)
        {
            float now = Time.unscaledTime;
            bool retryMissing = now >= _retryMissingAt;
            if (retryMissing) _retryMissingAt = now + ScanSecs;
            retryMissing |= retryUnresolved;
            var ports = Port.ports;
            if (ports == null) return Array.Empty<IslandMarket>();
            if (!ReferenceEquals(ports, _portsSeen))
            {
                _portsSeen = ports;
                _marketOwners = new Port[ports.Length];
                _markets = new IslandMarket[ports.Length];
            }
            for (int i = 0; i < ports.Length; i++)
            {
                var port = ports[i];
                var market = _markets[i];
                // The registry fills slots in place. Retry a missing component without invalidating
                // other ports, and immediately replace an entry whose Unity object was destroyed.
                if (ReferenceEquals(port, _marketOwners[i]) && port != null &&
                    (market != null || (!retryMissing && ReferenceEquals(market, null)))) continue;
                _marketOwners[i] = port;
                _markets[i] = port != null ? port.GetComponent<IslandMarket>() : null;
            }
            return _markets;
        }

        private static IslandMarket Market(IslandMarket[] markets, int port) =>
            port >= 0 && port < markets.Length && markets[port] != null && markets[port].currentSupply != null ? markets[port] : null;

        public void Tick()
        {
            try
            {
                if (!SessionGateway.IsConnected(_net) ||
                    (!EconomyOverhaulCompat.MarketsOn && !BetterTradeBookCompat.Ready && _unappliedPorts.Count == 0)) return;
                if (SessionGateway.IsEconomyAuthority(_net))
                {
                    if (_mirrors)
                        _mirrors = false;
                    TickHost();
                }
                else
                {
                    if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsBubbleLeader(_net) &&
                        EconomyOverhaulCompat.MarketsOn && !_mirrors && !_dedicatedSeeded &&
                        GameState.playing && !GameState.currentlyLoading)
                    {
                        if (_dedicatedSeedAt == 0f) _dedicatedSeedAt = Time.unscaledTime + 1.5f;
                        else if (Time.unscaledTime >= _dedicatedSeedAt) SeedDedicatedMarket();
                    }
                    if (_unappliedPorts.Count > 0 && Time.unscaledTime >= _retryMissingAt &&
                        GameState.playing && !GameState.currentlyLoading)
                    {
                        _repaint.Clear();
                        _repaint.UnionWith(_unappliedPorts);
                        CollectPendingTrades();
                        if (PaintMarkets()) EconomyOverhaulCompat.RefreshTradeBook();
                    }
                }
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Markets] Tick failed", e, ref _failures); }
        }

        // ---- Host --------------------------------------------------------------------

        private sealed class PeerView
        {
            public readonly Dictionary<int, float[]> Ports = new Dictionary<int, float[]>();
            public double[] Fx;
            public double[] Demand;
            public float FullAt;
        }

        private readonly Dictionary<uint, PeerView> _peers = new Dictionary<uint, PeerView>();
        private readonly Dictionary<uint, uint> _ackByClient = new Dictionary<uint, uint>();
        private readonly HashSet<uint> _owesAck = new HashSet<uint>();
        private readonly List<MarketPort> _portBuffer = new List<MarketPort>();
        private readonly List<MarketPort> _livePorts = new List<MarketPort>();
        private readonly List<uint> _gonePeers = new List<uint>();
        private float _scanAt;

        private readonly PeerView _dedicatedView = new PeerView();

        private void TickHost()
        {
            if (!GameState.playing || GameState.currentlyLoading) return;
            float now = Time.unscaledTime;
            if (now < _scanAt && _owesAck.Count == 0) return;
            _scanAt = now + ScanSecs;

            bool vanilla = !EconomyOverhaulCompat.MarketsOn && BetterTradeBookCompat.Ready;
            if (SessionGateway.IsDedicatedPlaying)
            {
                double[] dedFx = EconomyOverhaulCompat.ReadFx(out int dedFxDay, out double[] dedRates, out double[] dedBasis, out double[] dedSmooth, out double[] dedCloses);
                MarketEvent[] dedEvents = EconomyOverhaulCompat.ReadDemand(out double[] dedDemandView);
                var dedMarkets = Markets();
                _livePorts.Clear();
                for (int port = 0; port < dedMarkets.Length; port++)
                {
                    var m = Market(dedMarkets, port);
                    if (m != null)
                        _livePorts.Add(new MarketPort { Port = (short)port, Bonus = EconomyOverhaulCompat.MarketBonus(port), Supply = m.currentSupply });
                }
                bool dedFull = now >= _dedicatedView.FullAt;
                if (dedFull) _dedicatedView.FullAt = now + FullSecs;
                _portBuffer.Clear();
                foreach (var port in _livePorts)
                {
                    if (Changed(_dedicatedView, port.Port, port.Supply, port.Bonus) || dedFull)
                        _portBuffer.Add(port);
                }
                bool dedFxChanged = dedFx != null && (dedFull || !Same(_dedicatedView.Fx, dedFx));
                bool dedDemandChanged = dedDemandView != null && (dedFull || !Same(_dedicatedView.Demand, dedDemandView));
                if (_portBuffer.Count == 0 && !dedFxChanged && !dedDemandChanged) return;
                var dedMsg = new EconomyStateMsg { AckSeq = 0u, Ports = _portBuffer.ToArray(), VanillaStock = vanilla };
                if (dedFxChanged)
                {
                    dedMsg.HasFx = true; dedMsg.FxDay = dedFxDay; dedMsg.Rates = dedRates;
                    dedMsg.Basis = dedBasis; dedMsg.Smooth = dedSmooth; dedMsg.Closes = dedCloses;
                    _dedicatedView.Fx = dedFx;
                }
                if (dedDemandChanged)
                {
                    dedMsg.HasDemand = true; dedMsg.Events = dedEvents;
                    _dedicatedView.Demand = dedDemandView;
                }
                SessionGateway.SendMod(_net, dedMsg, vanilla ? ModFeatures.BetterTradeBook : ModFeatures.SharedMarkets, DeliveryMethod.ReliableOrdered);
                return;
            }

            uint[] ready = _net.ReadyClientIds(vanilla ? ModFeatures.BetterTradeBook : ModFeatures.SharedMarkets);
            // A client that left takes its view and its acknowledgement along: one that comes back
            // starts with everything and a fresh count.
            _gonePeers.Clear();
            foreach (uint id in _peers.Keys) if (Array.IndexOf(ready, id) < 0) _gonePeers.Add(id);
            foreach (uint id in _ackByClient.Keys) if (Array.IndexOf(ready, id) < 0 && !_peers.ContainsKey(id)) _gonePeers.Add(id);
            foreach (uint id in _gonePeers) { _peers.Remove(id); _ackByClient.Remove(id); }
            if (ready.Length == 0) { _owesAck.Clear(); return; }

            double[] fx = EconomyOverhaulCompat.ReadFx(out int fxDay, out double[] rates, out double[] basis, out double[] smooth, out double[] closes);
            MarketEvent[] events = EconomyOverhaulCompat.ReadDemand(out double[] demandView);
            var markets = Markets();
            // Shared across peer comparisons. SendToPlayer serializes inline and copies the bytes.
            _livePorts.Clear();
            for (int port = 0; port < markets.Length; port++)
            {
                var m = Market(markets, port);
                if (m != null)
                    _livePorts.Add(new MarketPort { Port = (short)port, Bonus = EconomyOverhaulCompat.MarketBonus(port), Supply = m.currentSupply });
            }

            foreach (uint id in ready)
            {
                if (!_peers.TryGetValue(id, out PeerView view)) { view = new PeerView(); _peers[id] = view; }
                bool full = now >= view.FullAt;
                if (full) view.FullAt = now + FullSecs;

                _portBuffer.Clear();
                foreach (var port in _livePorts)
                {
                    if (Changed(view, port.Port, port.Supply, port.Bonus) || full) _portBuffer.Add(port);
                }
                bool fxChanged = fx != null && (full || !Same(view.Fx, fx));
                bool demandChanged = demandView != null && (full || !Same(view.Demand, demandView));
                bool owes = _owesAck.Remove(id);
                if (_portBuffer.Count == 0 && !fxChanged && !demandChanged && !owes) continue;

                _ackByClient.TryGetValue(id, out uint ack);
                var msg = new EconomyStateMsg { AckSeq = ack, Ports = _portBuffer.ToArray(), VanillaStock = vanilla };
                if (fxChanged)
                {
                    msg.HasFx = true; msg.FxDay = fxDay; msg.Rates = rates; msg.Basis = basis; msg.Smooth = smooth; msg.Closes = closes;
                    view.Fx = fx;
                }
                if (demandChanged) { msg.HasDemand = true; msg.Events = events; view.Demand = demandView; }
                _net.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
            }
            _owesAck.Clear();
        }

        /// <summary>Whether the port differs from what this client was last sent; remembers the new value.</summary>
        private static bool Changed(PeerView view, int port, float[] supply, float bonus)
        {
            if (view.Ports.TryGetValue(port, out float[] seen) && seen.Length == supply.Length + 1)
            {
                bool same = SameBits(seen[supply.Length], bonus);
                for (int g = 0; same && g < supply.Length; g++) same = SameBits(seen[g], supply[g]);
                if (same) return false;
            }
            else
            {
                seen = new float[supply.Length + 1];
                view.Ports[port] = seen;
            }
            Array.Copy(supply, seen, supply.Length);
            seen[supply.Length] = bonus;
            return true;
        }

        private static bool SameBits(float a, float b) => a == b || (float.IsNaN(a) && float.IsNaN(b));

        private static bool Same(double[] a, double[] b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++) if (a[i] != b[i]) return false;
            return true;
        }

        public void OnEconomyDelta(EconomyDeltaMsg msg, NetPeer fromPeer)
        {
            try
            {
                if (!SessionGateway.IsEconomyAuthority(_net) || !EconomyOverhaulCompat.MarketsOn || msg == null ||
                    !SessionGateway.HasPeerModFeature(_net, fromPeer, ModFeatures.SharedMarkets)) return;
                uint from = SessionGateway.SenderNetId(_net, fromPeer);
                if (from == 0) return;
                bool dedicatedFwd = SessionGateway.IsDedicatedPlaying;
                if (!dedicatedFwd)
                {
                    _ackByClient[from] = msg.Seq;
                    _owesAck.Add(from);
                }
                var touched = new HashSet<int>();
                var markets = msg.Changes != null && msg.Changes.Length > 0 ? Markets(retryUnresolved: true) : Array.Empty<IslandMarket>();
                if (msg.Changes != null)
                {
                    foreach (var c in msg.Changes)
                    {
                        if (float.IsNaN(c.Delta) || float.IsInfinity(c.Delta)) continue;
                        var m = Market(markets, c.Port);
                        if (m == null || c.Good < 0 || c.Good >= m.currentSupply.Length) continue;
                        float next = m.currentSupply[c.Good] + c.Delta;
                        if (float.IsNaN(next) || float.IsInfinity(next)) continue;
                        m.currentSupply[c.Good] = next;
                        touched.Add(c.Port);
                        EconomyOverhaulCompat.CheckDemand(c.Port, c.Good);
                    }
                }
                foreach (int port in touched) EconomyOverhaulCompat.RefreshMarket(Market(markets, port));
                EconomyOverhaulCompat.AddFx(msg.Cargo, msg.Shops, dedicatedFwd ? null : msg.Rates);
                EconomyOverhaulCompat.RefreshTradeBook();
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] OnEconomyDelta: " + e.Message); }
        }

        // ---- Client -------------------------------------------------------------------

        private bool _mirrors;
        private uint _seq;
        private readonly List<KeyValuePair<uint, EconomyDeltaMsg>> _pending = new List<KeyValuePair<uint, EconomyDeltaMsg>>();
        private readonly Dictionary<long, float> _pendingStock = new Dictionary<long, float>();
        private readonly Dictionary<int, MarketPort> _hostPorts = new Dictionary<int, MarketPort>();
        private readonly HashSet<int> _repaint = new HashSet<int>();
        private readonly HashSet<int> _unappliedPorts = new HashSet<int>();
        private readonly Dictionary<int, MarketPrices> _prices = new Dictionary<int, MarketPrices>();
        private readonly double[] _pendingRates = new double[4];
        private EconomyStateMsg _hostFx;

        private struct MarketPrices
        {
            public IslandMarket Market;
            public PriceReport Report;
            public float Cap, Limit, DefaultCap, Positive, Negative;
            public float[] Stock;

            public static MarketPrices Capture(IslandMarket market, int port)
            {
                var reports = market.knownPrices;
                var tuning = DebugMarketTracker.instance;
                return new MarketPrices
                {
                    Market = market,
                    Report = reports != null && port < reports.Length ? reports[port] : null,
                    Cap = market.goodsSoftCapOverride,
                    Limit = market.supplyPurchaseLimit,
                    DefaultCap = DebugMarketTracker.goodsAmountSoftCap,
                    Positive = tuning != null ? tuning.positivePriceMult : float.NaN,
                    Negative = tuning != null ? tuning.negativePriceMult : float.NaN,
                };
            }

            public bool Matches(MarketPrices current)
            {
                if (!ReferenceEquals(Market, current.Market) || !ReferenceEquals(Report, current.Report) ||
                    Report == null || !Report.approved || Report.day != GameState.day ||
                    Cap != current.Cap || Limit != current.Limit || DefaultCap != current.DefaultCap ||
                    Positive != current.Positive || Negative != current.Negative ||
                    Stock.Length != current.Market.currentSupply.Length) return false;
                for (int i = 0; i < Stock.Length; i++)
                    if (!SameBits(Stock[i], current.Market.currentSupply[i])) return false;
                return true;
            }

            public void SaveStock(float[] buffer)
            {
                var supply = Market.currentSupply;
                Stock = buffer != null && buffer.Length == supply.Length ? buffer : new float[supply.Length];
                Array.Copy(supply, Stock, Stock.Length);
            }
        }

        public void OnEconomyState(EconomyStateMsg msg)
        {
            try
            {
                if ((!SessionGateway.IsDedicatedCatchingUp && SessionGateway.IsEconomyAuthority(_net)) ||
                    !SessionGateway.CanReceiveClientModState(_net) || msg == null || (msg.VanillaStock
                    ? !SessionGateway.HasRemoteModFeature(_net, ModFeatures.VirtualCrewTrade) && !SessionGateway.HasRemoteModFeature(_net, ModFeatures.BetterTradeBook)
                    : !EconomyOverhaulCompat.MarketsOn || !SessionGateway.HasRemoteModFeature(_net, ModFeatures.SharedMarkets))) return;
                if (!_mirrors && (!msg.VanillaStock || BetterTradeBookCompat.Ready))
                {
                    _mirrors = true;
                    Plugin.Logger.LogInfo("[Markets] the host shares Economy Overhaul's markets; this machine's market simulation is off");
                }
                _repaint.Clear();
                bool ratesAcknowledged = false;
                foreach (var p in _pending)
                    if (p.Key <= msg.AckSeq)
                    {
                        foreach (var c in p.Value.Changes) _repaint.Add(c.Port);
                        ratesAcknowledged |= p.Value.Rates.Length > 0;
                    }
                _pending.RemoveAll(p => p.Key <= msg.AckSeq);
                foreach (var p in msg.Ports)
                {
                    _hostPorts[p.Port] = p;
                    _repaint.Add(p.Port);
                }
                if (msg.HasFx) _hostFx = msg;
                _repaint.UnionWith(_unappliedPorts);
                CollectPendingTrades();

                // Even an ack-only reply can remove a local change from the overlay.
                bool pricesChanged = PaintMarkets();
                if (_hostFx != null && (msg.HasFx || ratesAcknowledged))
                {
                    var rates = (double[])_hostFx.Rates.Clone();
                    for (int i = 0; i < rates.Length && i < _pendingRates.Length; i++) rates[i] += _pendingRates[i];
                    EconomyOverhaulCompat.WriteFx(_hostFx.FxDay, rates, (double[])_hostFx.Basis.Clone(),
                        (double[])_hostFx.Smooth.Clone(), (double[])_hostFx.Closes.Clone());
                }
                if (msg.HasDemand) EconomyOverhaulCompat.WriteDemand(msg.Events);
                if (pricesChanged || msg.HasFx || msg.HasDemand || ratesAcknowledged) EconomyOverhaulCompat.RefreshTradeBook();
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] OnEconomyState: " + e.Message); }
        }

        private void CollectPendingTrades()
        {
            _pendingStock.Clear();
            Array.Clear(_pendingRates, 0, _pendingRates.Length);
            foreach (var p in _pending)
            {
                foreach (var c in p.Value.Changes)
                {
                    long key = ((long)c.Port << 16) | (ushort)c.Good;
                    _pendingStock.TryGetValue(key, out float sum);
                    _pendingStock[key] = sum + c.Delta;
                }
                for (int i = 0; i < _pendingRates.Length && i < p.Value.Rates.Length; i++) _pendingRates[i] += p.Value.Rates[i];
            }
            foreach (var trade in CoopProfile.CargoTrades.Pending)
            {
                if (ItemSync.Instance?.OverlayCargoTrade(trade) != true) continue;
                foreach (var effect in trade.Market)
                {
                    long key = ((long)effect.Port << 16) | (ushort)effect.Good;
                    _pendingStock.TryGetValue(key, out float sum);
                    _pendingStock[key] = sum + effect.Supply;
                }
                if (trade.Overhaul != null)
                    for (int i = 0; i < _pendingRates.Length && i < trade.Overhaul.Rates.Length; i++)
                        _pendingRates[i] += trade.Overhaul.Rates[i];
            }
        }

        private bool PaintMarkets()
        {
            if (_repaint.Count == 0) return false;
            var markets = Markets();
            bool pricesChanged = false;
            foreach (int port in _repaint)
            {
                if (!_hostPorts.TryGetValue(port, out var p) || p.Supply == null) continue;
                var m = Market(markets, port);
                if (m == null) { _unappliedPorts.Add(port); continue; }
                _unappliedPorts.Remove(port);
                bool stockChanged = false;
                int count = Math.Min(m.currentSupply.Length, p.Supply.Length);
                for (int g = 0; g < count; g++)
                {
                    float value = p.Supply[g];
                    if (_pendingStock.Count > 0 && _pendingStock.TryGetValue(((long)p.Port << 16) | (ushort)g, out float mine)) value += mine;
                    if (SameBits(m.currentSupply[g], value)) continue;
                    m.currentSupply[g] = value;
                    stockChanged = true;
                }
                bool bonusChanged = !float.IsNaN(p.Bonus) && EconomyOverhaulCompat.SetMarketBonus(port, p.Bonus);
                var inputs = MarketPrices.Capture(m, port);
                _prices.TryGetValue(port, out var seen);
                if (!stockChanged && !bonusChanged && seen.Matches(inputs)) continue;
                if (!EconomyOverhaulCompat.MarketsOn)
                {
                    m.UpdateSelfPriceReportForPlayer();
                    EconomyUI.instance?.RefreshPage();
                }
                else if (EconomyOverhaulCompat.RefreshMarket(m))
                {
                    var refreshed = MarketPrices.Capture(m, port);
                    refreshed.SaveStock(seen.Stock);
                    _prices[port] = refreshed;
                }
                else _prices.Remove(port);
                pricesChanged = true;
            }
            return pricesChanged;
        }

        internal bool TradeMarketsReady(TradeMarketEffect[] effects)
        {
            if (effects.Length == 0) return true;
            var markets = Markets(retryUnresolved: true);
            foreach (var effect in effects)
            {
                var market = Market(markets, effect.Port);
                if (market == null || effect.Good < 0 || effect.Good >= market.currentSupply.Length) return false;
            }
            return true;
        }

        internal void ApplyCargoTrade(TradeMarketEffect[] effects, EconomyDeltaMsg overhaul)
        {
            var markets = Markets();
            foreach (var effect in effects)
            {
                var market = Market(markets, effect.Port);
                market.currentSupply[effect.Good] += effect.Supply;
                market.debugTotalGoodsTraded += effect.Traded;
            }
            if (overhaul == null) return;
            foreach (var effect in effects) EconomyOverhaulCompat.CheckDemand(effect.Port, effect.Good);
            EconomyOverhaulCompat.AddFx(overhaul.Cargo, overhaul.Shops, overhaul.Rates);
            _scanAt = 0f;
        }

        internal void SendCargoTradeMarkets(TradeMarketEffect[] effects)
        {
            if (effects.Length == 0) return;
            var markets = Markets();
            var ports = new List<MarketPort>();
            var seen = new HashSet<int>();
            foreach (var effect in effects)
            {
                if (!seen.Add(effect.Port)) continue;
                var market = Market(markets, effect.Port);
                if (market == null) continue;
                ports.Add(new MarketPort { Port = effect.Port, Supply = market.currentSupply, Bonus = float.NaN });
                try { market.UpdateSelfPriceReportForPlayer(); }
                catch (Exception error) { Plugin.Logger.LogWarning("[Markets] trade prices: " + error.Message); }
            }
            if (EconomyOverhaulCompat.MarketsOn) return;
            SessionGateway.SendMod(_net, new EconomyStateMsg { VanillaStock = true, Ports = ports.ToArray() },
                ModFeatures.VirtualCrewTrade, DeliveryMethod.ReliableOrdered);
        }

        // A client's trade: what it changes is measured from before to after. Nested trades (a shop
        // trade inside a book action) count once, at the outermost end.
        private int _tradeDepth;
        private readonly Dictionary<int, float[]> _before = new Dictionary<int, float[]>();
        private double[] _cargoBefore, _shopsBefore, _ratesBefore;

        internal void BeginTrade()
        {
            if (_tradeDepth > 0) { _tradeDepth++; return; }
            if (!Mirrors) return;
            var markets = Markets(retryUnresolved: true);
            for (int port = 0; port < markets.Length; port++)
            {
                var m = markets[port];
                if (m == null || m.currentSupply == null) continue;
                if (!_before.TryGetValue(port, out float[] copy) || copy.Length != m.currentSupply.Length)
                    _before[port] = copy = new float[m.currentSupply.Length];
                Array.Copy(m.currentSupply, copy, copy.Length);
            }
            EconomyOverhaulCompat.ReadFxQueues(out _cargoBefore, out _shopsBefore, out _ratesBefore);
            // Only once everything is copied: a failed start leaves no trade open.
            _tradeDepth = 1;
        }

        internal void EndTrade()
        {
            var msg = FinishTrade();
            if (msg == null) return;
            msg.Seq = ++_seq;
            _pending.Add(new KeyValuePair<uint, EconomyDeltaMsg>(msg.Seq, msg));
            SessionGateway.Send(_net, msg, DeliveryMethod.ReliableOrdered);
        }

        private void SeedDedicatedMarket()
        {
            _dedicatedSeeded = true;
            double[] fx = EconomyOverhaulCompat.ReadFx(out int fxDay, out double[] rates, out double[] basis, out double[] smooth, out double[] closes);
            MarketEvent[] events = EconomyOverhaulCompat.ReadDemand(out _);
            var markets = Markets(retryUnresolved: true);
            var ports = new List<MarketPort>();
            for (int port = 0; port < markets.Length; port++)
            {
                var m = Market(markets, port);
                if (m != null)
                    ports.Add(new MarketPort { Port = (short)port, Bonus = EconomyOverhaulCompat.MarketBonus(port), Supply = m.currentSupply });
            }
            if (ports.Count == 0 && fx == null && events == null) return;
            var msg = new EconomyStateMsg
            {
                VanillaStock = false,
                HasFx = fx != null,
                FxDay = fxDay,
                Rates = rates ?? Array.Empty<double>(),
                Basis = basis ?? Array.Empty<double>(),
                Smooth = smooth ?? Array.Empty<double>(),
                Closes = closes ?? Array.Empty<double>(),
                HasDemand = events != null,
                Events = events ?? Array.Empty<MarketEvent>(),
                Ports = ports.ToArray(),
            };
            SessionGateway.SendMod(_net, msg, ModFeatures.SharedMarkets, DeliveryMethod.ReliableOrdered);
            _mirrors = true;
        }

        internal EconomyDeltaMsg FinishTrade()
        {
            if (_tradeDepth == 0 || --_tradeDepth > 0) return null;
            if (!Mirrors) return null;
            var changes = new List<MarketChange>();
            var markets = Markets(retryUnresolved: true);
            for (int port = 0; port < markets.Length; port++)
            {
                var m = markets[port];
                if (m == null || m.currentSupply == null || !_before.TryGetValue(port, out float[] before)) continue;
                int count = Math.Min(before.Length, m.currentSupply.Length);
                for (int g = 0; g < count; g++)
                {
                    float delta = m.currentSupply[g] - before[g];
                    if (delta != 0f) changes.Add(new MarketChange { Port = (short)port, Good = (short)g, Delta = delta });
                }
            }
            EconomyOverhaulCompat.ReadFxQueues(out double[] cargo, out double[] shops, out double[] rates);
            var msg = new EconomyDeltaMsg
            {
                Changes = changes.ToArray(),
                Cargo = Difference(cargo, _cargoBefore),
                Shops = Difference(shops, _shopsBefore),
                Rates = Difference(rates, _ratesBefore),
            };
            return msg.Changes.Length == 0 && msg.Cargo.Length == 0 && msg.Shops.Length == 0 && msg.Rates.Length == 0 ? null : msg;
        }

        /// <summary>after − before, or empty when nothing moved.</summary>
        private static double[] Difference(double[] after, double[] before)
        {
            if (after == null || before == null || after.Length != before.Length) return new double[0];
            var delta = new double[after.Length];
            bool any = false;
            for (int i = 0; i < after.Length; i++) { delta[i] = after[i] - before[i]; any |= delta[i] != 0; }
            return any ? delta : new double[0];
        }

        public void Clear()
        {
            _peers.Clear();
            _ackByClient.Clear();
            _owesAck.Clear();
            _scanAt = 0f;
            _livePorts.Clear();
            _portBuffer.Clear();
            _gonePeers.Clear();
            if (_mirrors) Plugin.Logger.LogInfo("[Markets] session over; this machine's market simulation is back on");
            _mirrors = false;
            _seq = 0;
            _pending.Clear();
            _pendingStock.Clear();
            _hostPorts.Clear();
            _hostFx = null;
            _repaint.Clear();
            _unappliedPorts.Clear();
            _prices.Clear();
            _tradeDepth = 0;
            _before.Clear();
            _portsSeen = null;
            _marketOwners = Array.Empty<Port>();
            _markets = Array.Empty<IslandMarket>();
            _retryMissingAt = 0f;
            _dedicatedSeeded = false;
            _dedicatedSeedAt = 0f;
        }
    }
}
