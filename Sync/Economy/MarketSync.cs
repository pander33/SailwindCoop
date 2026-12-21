using System;
using System.Collections.Generic;
using LiteNetLib;
using SailwindCoop.Net;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// Mirrors the host’s Economy Overhaul markets on guests. The host checks for changes every second and sends
    /// a full snapshot every 20 seconds. Snapshots carry port supply, capacity bonuses, currency rates and demand events.
    /// <para>A guest applies its trade immediately at the displayed price and sends the difference in an
    /// <see cref="EconomyDeltaMsg"/>. Until the host acknowledges its sequence number, the guest applies the pending
    /// delta on top of incoming snapshots. <see cref="Mirrors"/> gates local market simulation.</para>
    /// <para>Classic EO peers also share cargo price and origin. Trader hulls and price rumours remain local.</para>
    /// </summary>
    public sealed partial class MarketSync
    {
        public static MarketSync Instance { get; private set; }

        private const float ScanSecs = 1f;
        private const float FullSecs = 20f;

        private readonly CoopNet _classicTransport;
        private Runtime.CoopLog.Repeat _failures;

        internal MarketSync() : this(null) { }

        public MarketSync(CoopNet net)
        {
            _classicTransport = net;
            Instance = this;
        }

        private CoopNet ClassicTransport => Runtime.CoopBehaviour.Instance?.HasDedicatedSceneOrTransition != true &&
            _classicTransport?.State == LinkState.Connected ? _classicTransport : null;

        private CoopNet ClassicHost
        {
            get
            {
                var classic = ClassicTransport;
                return CoopNet.IsP2PHost(classic) ? classic : null;
            }
        }

        /// <summary>Client: the host shares its markets, so this machine's own market simulation stays off.</summary>
        public bool Mirrors => _mirrors && SessionGateway.IsGameplayConnected() && !SessionGateway.IsEconomyAuthority();
        internal bool PauseNativeMarketProgress => Mirrors ||
            (_nativeContinuationPending != null && SessionGateway.IsDedicatedPlaying) ||
            ((SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp) &&
             SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124) &&
             (EconomyOverhaulCompat.AwaitingFleetSeed() || !EconomyOverhaulCompat.BoundMarketSettingsReady || !SessionGateway.IsEconomyAuthority() ||
              _unappliedPorts.Count != 0));
        internal bool MirrorsVanilla => Mirrors && !EconomyOverhaulCompat.MarketsOn;
        internal bool TradeInProgress => _tradeDepth != 0;


        // Markets of this world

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

        partial void TickClassicCargo();
        partial void ReceiveClassicCargo(EconomyStateMsg message, ref bool handled);
        partial void ClearClassicCargo();

        public void Tick()
        {
            try
            {
                if (!SessionGateway.IsConnected()) return;
                ExpireStalePending(Time.unscaledTime);
                if (SessionGateway.IsEconomyAuthority())
                {
                    if (_mirrors)
                        _mirrors = false;
                    TickHost();
                }
                else
                {
                    RetryUnloadedMarkets();
                    if (_retryFx && GameState.playing && !GameState.currentlyLoading) ApplyHostFx();
                }
                TryApplyNativeMarketContinuation();
                TickClassicCargo();
            }
            catch (Exception e) { Plugin.Logger.ReportError("[Markets] Tick failed", e, ref _failures); }
        }

        private void ExpireStalePending(float now)
        {
            if (_pending.Count == 0 || _pendingSince < 0f || now - _pendingSince < PendingTimeoutSecs) return;
            Plugin.Logger.LogInfo("[Markets] clearing " + _pending.Count + " unacknowledged pending market trade(s) after timeout");
            _repaint.Clear();
            bool hadRates = false;
            foreach (var p in _pending)
            {
                if (p.Value.Changes != null)
                    foreach (var c in p.Value.Changes) _repaint.Add(c.Port);
                hadRates |= p.Value.Rates != null && p.Value.Rates.Length > 0;
            }
            _pending.Clear();
            _pendingSince = -1f;
            // Rebuild both overlays even on the authority. Cargo trades can still be outstanding.
            CollectPendingTrades();
            if (GameState.playing && !GameState.currentlyLoading)
            {
                if (!SessionGateway.IsEconomyAuthority() && PaintMarkets()) EconomyOverhaulCompat.RefreshTradeBook();
                if (hadRates) ApplyHostFx();
            }
        }

        private void RetryUnloadedMarkets()
        {
            if (_unappliedPorts.Count == 0 || Time.unscaledTime < _retryMissingAt ||
                !GameState.playing || GameState.currentlyLoading) return;
            _repaint.Clear();
            _repaint.UnionWith(_unappliedPorts);
            CollectPendingTrades();
            if (PaintMarkets()) EconomyOverhaulCompat.RefreshTradeBook();
        }

        // Host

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

        private const float PendingTimeoutSecs = 10f;
        private readonly PeerView _dedicatedView = new PeerView();
        private ulong _dedicatedMarketRevision;
        internal ulong ExchangeRevision => _dedicatedMarketRevision;
        private float _pendingSince = -1f;

        private readonly Dictionary<short, MarketQuotesMsg>[] _sentQuotes = {
            new Dictionary<short, MarketQuotesMsg>(), new Dictionary<short, MarketQuotesMsg>(),
            new Dictionary<short, MarketQuotesMsg>(), new Dictionary<short, MarketQuotesMsg>()
        };
        private float _nextQuoteScan;

        // Only quote acknowledged stock. Recheck price-only changes (including modded markets)
        // without feeding telemetry back into gameplay or the market revision.
        private void PublishQuotes(IslandMarket[] markets, float now)
        {
            var fx = CurrencyMarket.instance;
            if (fx == null || fx.currentPrices == null || _retryFx || _hostFx == null) return;
            bool extended = SessionGateway.SupportsTradeBookQuotes;
            bool nativeEo = EconomyOverhaulCompat.MarketsOn;
            if (nativeEo && (!EconomyOverhaulCompat.NativeOrdinaryMarketQuotes || PauseNativeMarketProgress ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124))) return;
            // CurrencyMarket exposes EO's smoothed prices, not its raw rates.
            var acknowledgedRates = nativeEo ? _hostFx.Smooth : _hostFx.Rates;
            if (nativeEo)
            {
                EconomyOverhaulCompat.ReadFx(out int day, out _, out _, out var smooth, out _);
                if (day != _hostFx.FxDay || !Same(smooth, acknowledgedRates)) return;
            }
            bool refresh = now >= _nextQuoteScan;
            if (refresh) _nextQuoteScan = now + 5f;
            foreach (var port in _hostPorts.Values)
            {
                var market = Market(markets, port.Port);
                if (market == null || _unappliedPorts.Contains(port.Port)) continue;
                try
                {
                    int local = nativeEo ? EconomyOverhaulCompat.NativeOrdinaryMarketCurrency(market) : market.GetPortRegion();
                    if (local < 0 || local >= _sentQuotes.Length) continue;
                    for (int offset = 0; offset < (extended ? _sentQuotes.Length : 1); offset++)
                    {
                        int currency = (local + offset) % _sentQuotes.Length;
                        var sent = _sentQuotes[currency];
                        if (sent.TryGetValue(port.Port, out var previous) && !refresh) continue;
                        if (!MarketQuoteBuilder.RateReady(currency, _pendingRates, acknowledgedRates, fx.currentPrices)) continue;
                        bool fee = currency != local;
                        if (nativeEo && fee && !market.allowCurrencyConversion) continue;
                        var quotes = nativeEo
                            ? MarketQuoteBuilder.Capture(port, market.currentSupply, _dedicatedMarketRevision,
                                (byte)currency, previous, i => i > 0 && i != 45 && i != 51 && PrefabsDirectory.instance.GetGood(i) != null,
                                i => market.currentSupply[i] >= market.supplyPurchaseLimit && EconomyOverhaulCompat.NativeOrdinaryPurchaseAllowed(market, i),
                                i => EconomyOverhaulCompat.NativeOrdinaryMarketUnit(market, i, market.currentSupply[i], currency, buy: true),
                                i => EconomyOverhaulCompat.NativeOrdinaryMarketUnit(market, i, market.currentSupply[i], currency, buy: false),
                                price => price, price => price, (byte)local, market.allowCurrencyConversion, market.supplyPurchaseLimit)
                            : MarketQuoteBuilder.Capture(port, market.currentSupply, _dedicatedMarketRevision,
                                (byte)currency, previous, i => PrefabsDirectory.instance.GetGood(i) != null,
                                market.HasGood, market.GetBuyPrice, market.GetSellPrice,
                                raw => fx.GetBuyPriceInCurrency((Currency)currency, raw, fee),
                                raw => fx.GetSellPriceInCurrency((Currency)currency, raw, fee),
                                (byte)local, market.allowCurrencyConversion, market.supplyPurchaseLimit);
                        if (quotes == null) continue;
                        SessionGateway.Send(MarketQuoteBuilder.ForServer(quotes, extended), DeliveryMethod.ReliableOrdered);
                        sent[port.Port] = quotes;
                    }
                }
                catch (Exception ex)
                {
                    Plugin.Logger.ReportError("[Markets] map quotes", ex, ref _quoteFailures);
                }
            }
        }

        private Runtime.CoopLog.Repeat _quoteFailures;

        private void TickHost()
        {
            if (!GameState.playing || GameState.currentlyLoading) return;
            bool dedicated = SessionGateway.IsDedicatedPlaying;
            var classic = dedicated ? null : ClassicHost;
            if (!dedicated && classic == null) return;
            float now = Time.unscaledTime;
            if (now < _scanAt && _owesAck.Count == 0) return;
            _scanAt = now + ScanSecs;

            bool vanilla = !EconomyOverhaulCompat.MarketsOn;
            if (dedicated)
            {
                RetryUnloadedMarkets();
                if (_pending.Count != 0) return; // Local trades publish deltas and wait for their canonical acknowledgement.
                if (_retryFx) ApplyHostFx();
                RestoreGrantedPressure();
                TryApplyNativeMarketContinuation();
                if (PauseNativeMarketProgress)
                {
                    if (!_marketSettingsReported && !EconomyOverhaulCompat.BoundMarketSettingsReady &&
                        SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124))
                    {
                        _marketSettingsReported = true;
                        EconomyOverhaulCompat.ReportMarketSettingsChange();
                    }
                    return;
                }
                double[] dedFx, dedRates, dedBasis, dedSmooth, dedCloses;
                int dedFxDay;
                MarketEvent[] dedEvents;
                double[] dedDemandView;
                if (vanilla)
                {
                    dedFx = dedRates = ReadVanillaFx();
                    dedFxDay = GameState.day;
                    dedBasis = dedSmooth = dedCloses = Array.Empty<double>();
                    dedEvents = null;
                    dedDemandView = null;
                }
                else
                {
                    dedFx = EconomyOverhaulCompat.ReadFx(out dedFxDay, out dedRates, out dedBasis, out dedSmooth, out dedCloses);
                    dedEvents = EconomyOverhaulCompat.ReadDemand(out dedDemandView);
                }
                var dedMarkets = Markets();
                if (!vanilla && SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124))
                {
                    foreach (var known in _hostPorts.Keys)
                        if (!IsLiveStock(known, Market(dedMarkets, known))) return;
                }
                if (!vanilla && _checkDedicatedDemand && dedDemandView != null)
                {
                    _checkDedicatedDemand = false;
                    bool checkedEvent = false;
                    foreach (var ev in dedEvents)
                    {
                        IslandMarket destination = Market(dedMarkets, ev.Demand);
                        if (destination == null || _unappliedPorts.Contains(ev.Demand) ||
                            !_hostPorts.TryGetValue(ev.Demand, out var port) ||
                            _pendingStock.ContainsKey(((long)ev.Demand << 16) | (ushort)ev.Good) ||
                            !DedicatedDemand.Matches(ev, port, destination.currentSupply,
                                EconomyOverhaulCompat.MarketBonus(ev.Demand)))
                        {
                            _checkDedicatedDemand = true;
                            continue;
                        }
                        // Remote Dedicated sales arrive as absolute stock snapshots,
                        // not as Classic deltas. Only EO can end the actual event.
                        EconomyOverhaulCompat.CheckDemand(ev.Demand, ev.Good);
                        checkedEvent = true;
                    }
                    if (checkedEvent)
                    {
                        var before = dedDemandView;
                        dedEvents = EconomyOverhaulCompat.ReadDemand(out dedDemandView);
                        if (!Same(before, dedDemandView)) _dedicatedView.Demand = null;
                    }
                }
                _livePorts.Clear();
                for (int port = 0; port < dedMarkets.Length; port++)
                {
                    var m = Market(dedMarkets, port);
                    if (m != null && !_unappliedPorts.Contains(port))
                        _livePorts.Add(new MarketPort { Port = (short)port, Bonus = vanilla ? float.NaN : EconomyOverhaulCompat.MarketBonus(port), Supply = m.currentSupply });
                }
                _portBuffer.Clear();
                bool retryVanillaSeed = vanilla && UsesVanillaWarehouseStockFence;
                foreach (var port in _livePorts)
                {
                    // The initial vanilla seed cannot depend on a trade. A sent
                    // offer is not an ACK: retry missing ports on each scan.
                    if ((retryVanillaSeed && !_hostPorts.ContainsKey(port.Port)) ||
                        (!vanilla && SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124)
                            ? !MatchesAcknowledgedPort(port)
                            : Changed(_dedicatedView, port.Port, port.Supply, port.Bonus)))
                        _portBuffer.Add(port);
                }
                // EO will not roll back a settled day. Let that newer day reach the server
                // but never overwrite an unapplied snapshot with stale local rates.
                bool dedFxChanged = dedFx != null && (!_retryFx || (!vanilla && dedFxDay > _hostFx.FxDay)) &&
                    !Same(_dedicatedView.Fx, dedFx);
                bool dedDemandChanged = !vanilla && dedDemandView != null && !Same(_dedicatedView.Demand, dedDemandView);
                if (!dedFxChanged) PublishQuotes(dedMarkets, now);
                bool native = !vanilla && SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124);
                // Native clock ticks alone do not justify invalidating all live quote revisions every frame.
                bool continuationDue = native && (now >= _nativeContinuationAt || _hostFx == null || dedFxDay > _hostFx.FxDay);
                if (_portBuffer.Count == 0 && !dedFxChanged && !dedDemandChanged && !continuationDue) return;
                EoMarketContinuation continuation = native ? EconomyOverhaulCompat.ReadMarketContinuation() : null;
                // A previous-day ACK can arrive after this leader settled midnight.
                // WriteFx refuses to roll back. Send the newer complete day instead
                // of waiting forever for an older rate snapshot to apply.
                if (native && (continuation == null || dedFx == null || dedDemandView == null ||
                    (_retryFx && (_hostFx == null || dedFxDay <= _hostFx.FxDay))))
                {
                    _dedicatedView.Ports.Clear();
                    return;
                }
                var dedMsg = new EconomyStateMsg
                {
                    MarketRevision = _dedicatedMarketRevision, Ports = _portBuffer.ToArray(), VanillaStock = vanilla,
                    NativeContinuation = continuation,
                };
                if (dedFxChanged || native)
                {
                    dedMsg.HasFx = true; dedMsg.FxDay = dedFxDay; dedMsg.Rates = dedRates;
                    dedMsg.Basis = dedBasis; dedMsg.Smooth = dedSmooth; dedMsg.Closes = dedCloses;
                }
                if (dedDemandChanged || native)
                {
                    dedMsg.HasDemand = true; dedMsg.Events = dedEvents;
                }
                if (native)
                {
                    if (!continuation.IsValid(dedMsg) || !CoversAllClocks(continuation, dedMsg.Ports) || !EconomyOverhaulCompat.TryPairTraderFleet(dedMsg))
                    {
                        _dedicatedView.Ports.Clear();
                        return;
                    }
                    if (dedMsg.NativeFleet != null)
                        foreach (var port in _portBuffer)
                            if (!_hostPorts.ContainsKey(port.Port)) _paintedStock[port.Port] = port.Supply;
                    _nativeContinuationAt = now + (dedMsg.NativeFleet == null ? FullSecs : 2.5f);
                }
                if (dedMsg.HasFx) _dedicatedView.Fx = dedFx;
                if (dedMsg.HasDemand) _dedicatedView.Demand = dedDemandView;
                if (vanilla)
                    SessionGateway.Send(dedMsg, DeliveryMethod.ReliableOrdered);
                else
                    SessionGateway.SendMod(dedMsg, ModFeatures.SharedMarkets, DeliveryMethod.ReliableOrdered);
                return;
            }

            uint[] ready = vanilla ? classic.ReadyClientIds(ModFeatures.None) : classic.ReadyClientIds(ModFeatures.SharedMarkets);
            // A client that left takes its view and its acknowledgement along: one that comes back
            // starts with everything and a fresh count.
            _gonePeers.Clear();
            foreach (uint id in _peers.Keys) if (Array.IndexOf(ready, id) < 0) _gonePeers.Add(id);
            foreach (uint id in _ackByClient.Keys) if (Array.IndexOf(ready, id) < 0 && !_peers.ContainsKey(id)) _gonePeers.Add(id);
            foreach (uint id in _gonePeers) { _peers.Remove(id); _ackByClient.Remove(id); }
            if (ready.Length == 0) { _owesAck.Clear(); return; }

            double[] fx, rates, basis, smooth, closes;
            int fxDay;
            MarketEvent[] events;
            double[] demandView;
            if (vanilla)
            {
                fx = rates = ReadVanillaFx();
                fxDay = GameState.day;
                basis = smooth = closes = Array.Empty<double>();
                events = null;
                demandView = null;
            }
            else
            {
                fx = EconomyOverhaulCompat.ReadFx(out fxDay, out rates, out basis, out smooth, out closes);
                events = EconomyOverhaulCompat.ReadDemand(out demandView);
            }
            var markets = Markets();
            // Shared across peer comparisons. SendToPlayer serializes inline and copies the bytes.
            _livePorts.Clear();
            for (int port = 0; port < markets.Length; port++)
            {
                var m = Market(markets, port);
                if (m != null)
                    _livePorts.Add(new MarketPort { Port = (short)port, Bonus = vanilla ? float.NaN : EconomyOverhaulCompat.MarketBonus(port), Supply = m.currentSupply });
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
                bool demandChanged = !vanilla && demandView != null && (full || !Same(view.Demand, demandView));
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
                classic.SendToPlayer(id, msg, DeliveryMethod.ReliableOrdered);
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
                bool vanilla = !EconomyOverhaulCompat.MarketsOn;
                if (!SessionGateway.IsEconomyAuthority() || msg == null ||
                    (!vanilla && !SessionGateway.HasPeerModFeature(ModFeatures.SharedMarkets))) return;
                uint from = SessionGateway.SenderNetId();
                if (from == 0) return;
                bool dedicatedFwd = SessionGateway.IsDedicatedPlaying;
                if (!dedicatedFwd)
                {
                    _owesAck.Add(from);
                    if (_ackByClient.TryGetValue(from, out uint applied) && msg.Seq <= applied) return;
                    _ackByClient[from] = msg.Seq;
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
                        if (!vanilla) EconomyOverhaulCompat.CheckDemand(c.Port, c.Good);
                    }
                }
                if (vanilla)
                {
                    foreach (int port in touched)
                    {
                        var m = Market(markets, port);
                        if (m != null) m.UpdateSelfPriceReportForPlayer();
                    }
                    if (touched.Count > 0)
                        EconomyUI.instance?.RefreshPage();
                    if (!dedicatedFwd && msg.Rates != null && msg.Rates.Length > 0)
                        AddVanillaFxDelta(msg.Rates);
                }
                else
                {
                    foreach (int port in touched) EconomyOverhaulCompat.RefreshMarket(Market(markets, port));
                    if (dedicatedFwd && _fxGrant != null) StagePressure(msg);
                    else EconomyOverhaulCompat.AddFx(msg.Cargo, msg.Shops, dedicatedFwd ? null : msg.Rates);
                    EconomyOverhaulCompat.RefreshTradeBook();
                }
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] OnEconomyDelta: " + e.Message); }
        }

        // Client

        private bool _mirrors;
        private uint _seq;
        private readonly List<KeyValuePair<uint, EconomyDeltaMsg>> _pending = new List<KeyValuePair<uint, EconomyDeltaMsg>>();
        private readonly Dictionary<long, float> _pendingStock = new Dictionary<long, float>();
        private readonly Dictionary<int, MarketPort> _hostPorts = new Dictionary<int, MarketPort>();
        private readonly HashSet<int> _repaint = new HashSet<int>();
        private readonly HashSet<int> _unappliedPorts = new HashSet<int>();
        private readonly Dictionary<int, float[]> _paintedStock = new Dictionary<int, float[]>();
        private readonly Dictionary<int, MarketPrices> _prices = new Dictionary<int, MarketPrices>();
        private readonly double[] _pendingRates = new double[4];
        private EconomyStateMsg _hostFx;
        private bool _retryFx, _checkDedicatedDemand;
        private DedicatedFxGrant _fxGrant;
        private EconomyStateMsg _nativeContinuationPending;
        private object _nativeContinuationWorld;
        internal bool HasPendingNativeContinuation => _nativeContinuationPending != null;

        internal bool HasAppliedNativeContinuationTo(object world) =>
            world != null && ReferenceEquals(world, _nativeContinuationWorld) &&
            _nativeContinuationPending == null && !_retryFx && _unappliedPorts.Count == 0;
        private float _nativeContinuationAt;
        private bool _marketSettingsReported;

        // A scene change can replace currentSupply after the clocks are installed
        // and before the next network frame. Stop the very first native step.
        internal bool CanAdvanceLiveMarket(IslandMarket market)
        {
            if (!SessionGateway.IsDedicatedPlaying ||
                !SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124)) return true;
            if (market == null || market.currentSupply == null) return false;
            return IsLiveStock(market.GetPortIndex(), market);
        }

        internal static bool UsesVanillaWarehouseStockFence => SessionGateway.IsDedicatedPlaying &&
            SessionGateway.SupportsVanillaWarehouseStockFence && !EconomyOverhaulCompat.Present && !BetterTradeBookCompat.Present;

        internal bool HasPaintedVanillaWarehouseStock(IslandMarket market, int good)
        {
            if (market == null || good < 0) return false;
            int port = market.GetPortIndex();
            return _hostPorts.TryGetValue(port, out var saved) && IsLiveStock(port, market) &&
                good < saved.Supply.Length && !float.IsNaN(saved.Supply[good]) && !float.IsInfinity(saved.Supply[good]);
        }

        // Ordinary EO purchases still use Unity's native book. Do not let it
        // change cargo or coins while this port has no canonical server stock.
        internal bool CanTradeAtCanonicalPort(IslandMarket market) => market != null &&
            _hostPorts.ContainsKey(market.GetPortIndex()) && IsLiveStock(market.GetPortIndex(), market);

        private bool MatchesAcknowledgedPort(MarketPort current)
        {
            if (!_hostPorts.TryGetValue(current.Port, out var saved) || !SameBits(saved.Bonus, current.Bonus) ||
                saved.Supply == null || current.Supply.Length != saved.Supply.Length) return false;
            for (int i = 0; i < saved.Supply.Length; i++)
                if (!SameBits(saved.Supply[i], current.Supply[i])) return false;
            return true;
        }

        private bool CoversAllClocks(EoMarketContinuation continuation, MarketPort[] offered)
        {
            var known = new HashSet<int>(_hostPorts.Keys);
            foreach (var port in offered) known.Add(port.Port);
            foreach (var clock in continuation.Clocks)
                if (!known.Contains(clock.Port)) return false;
            return true;
        }

        private bool IsLiveStock(int port, IslandMarket market)
        {
            if (!_hostPorts.TryGetValue(port, out var saved)) return true;
            if (market != null && market.currentSupply != null && saved.Supply != null &&
                market.currentSupply.Length == saved.Supply.Length &&
                _paintedStock.TryGetValue(port, out var applied) && ReferenceEquals(applied, market.currentSupply))
                return true;
            _unappliedPorts.Add(port);
            return false;
        }

        private void TryApplyNativeMarketContinuation()
        {
            if (_nativeContinuationPending == null || _retryFx || !GameState.playing || GameState.currentlyLoading) return;
            if (_unappliedPorts.Count != 0) return; // Let the retry path own the component lookup deadline.
            var baseline = _nativeContinuationPending;
            // World.MarketData(port) creates the EO clock even if IslandMarket
            // has not spawned. Only resume a complete, live stock/clock pair.
            // Recheck identity after a scene reload, not merely port presence.
            var markets = Markets();
            foreach (var clock in baseline.NativeContinuation.Clocks)
            {
                if (!_hostPorts.ContainsKey(clock.Port)) return;
                IsLiveStock(clock.Port, Market(markets, clock.Port));
            }
            if (_unappliedPorts.Count != 0) return;
            if (EconomyOverhaulCompat.RestoreMarketContinuation(baseline.NativeContinuation, baseline.FxDay, baseline.Events))
            {
                _nativeContinuationWorld = EconomyOverhaulCompat.NativeFleetWorld;
                _nativeContinuationPending = null;
            }
        }

        internal void ReceiveDedicatedFxGrant(byte[] payload)
        {
            _fxGrant = DedicatedFxGrant.Read(payload);
            if (_fxGrant == null || !EconomyOverhaulCompat.MarketsOn ||
                _hostFx == null || _hostFx.FxDay != _fxGrant.Day || _dedicatedMarketRevision != _fxGrant.Revision)
            {
                _fxGrant = null;
                return;
            }
            // ACKs and the authority grant arrive in MarketChannel order. Only
            // in-flight local deltas are missing from the server's absolute sums.
            foreach (var entry in _pending) StagePressure(entry.Value);
            RestoreGrantedPressure();
        }

        private void StagePressure(EconomyDeltaMsg delta)
        {
            if (_fxGrant != null && !_fxGrant.Overlay(delta.Cargo, delta.Shops))
                Plugin.Logger.LogWarning("[Markets] Invalid pending pressure during economy handoff.");
        }

        private void RestoreGrantedPressure()
        {
            if (_fxGrant == null || _retryFx || !GameState.playing || GameState.currentlyLoading) return;
            if (_hostFx == null || _hostFx.FxDay != _fxGrant.Day ||
                EconomyOverhaulCompat.RestoreGrantedPressure(_fxGrant, out bool expired) || expired)
                _fxGrant = null;
        }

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
                if (!SessionGateway.CanReceiveModState() || msg == null || (msg.VanillaStock
                    ? EconomyOverhaulCompat.MarketsOn
                    : !EconomyOverhaulCompat.MarketsOn || !SessionGateway.HasRemoteModFeature(ModFeatures.SharedMarkets))) return;
                bool handled = false;
                ReceiveClassicCargo(msg, ref handled);
                if (handled) return;
                if (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp)
                {
                    if (msg.MarketRevision < _dedicatedMarketRevision) return;
                    _dedicatedMarketRevision = msg.MarketRevision;
                    if (!msg.VanillaStock && (msg.Ports.Length != 0 || msg.HasDemand))
                        _checkDedicatedDemand = true;
                }
                // The native writer can be several frames ahead by the time its own
                // accepted observation comes back. Record canonical stock but do not
                // repaint it over newer local arrivals. A CAS rebase revokes us first.
                bool writer = SessionGateway.IsDedicatedPlaying && SessionGateway.IsEconomyAuthority() &&
                    EconomyOverhaulCompat.HasFleetWriter();
                bool pairedAck = writer && msg.NativeContinuation != null;
                var arrivals = writer && !pairedAck && !PauseNativeMarketProgress && msg.Ports.Length != 0
                    ? CaptureUnpublishedStock(msg.Ports) : null;
                if (!_mirrors && !SessionGateway.IsEconomyAuthority())
                {
                    _mirrors = true;
                    Plugin.Logger.LogInfo(msg.VanillaStock
                        ? "[Markets] live vanilla markets synced; this machine's local market simulation is off"
                        : "[Markets] the host shares Economy Overhaul's markets; this machine's market simulation is off");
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
                if (_pending.Count == 0) _pendingSince = -1f;
                else if (msg.AckSeq > 0) _pendingSince = Time.unscaledTime;
                foreach (var p in msg.Ports)
                {
                    foreach (var sent in _sentQuotes) sent.Remove(p.Port);
                    _hostPorts[p.Port] = p;
                    if (!pairedAck) _repaint.Add(p.Port);
                }
                if (msg.HasFx)
                {
                    bool resetEo = !msg.VanillaStock && (!Same(_hostFx?.Smooth, msg.Smooth) ||
                        !Same(_hostFx?.Rates, msg.Rates) || _hostFx?.FxDay != msg.FxDay);
                    foreach (var sent in _sentQuotes)
                    {
                        if (resetEo) sent.Clear();
                        else MarketQuoteBuilder.InvalidateChangedRates(sent, _hostFx?.Rates, msg.Rates);
                    }
                    _hostFx = msg;
                    _retryFx = !pairedAck;
                }
                _repaint.UnionWith(_unappliedPorts);
                CollectPendingTrades();

                // Even an ack-only reply can remove a local change from the overlay.
                bool pricesChanged = PaintMarkets(arrivals);
                if (!pairedAck && (msg.HasFx || ratesAcknowledged)) ApplyHostFx();
                if (!pairedAck && msg.HasDemand && EconomyOverhaulCompat.MarketsOn) EconomyOverhaulCompat.WriteDemand(msg.Events);
                if (msg.NativeContinuation != null && !SessionGateway.IsEconomyAuthority() &&
                    (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp) &&
                    SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124))
                {
                    _nativeContinuationWorld = null;
                    _nativeContinuationPending = msg;
                    TryApplyNativeMarketContinuation();
                }
                if (pricesChanged || msg.HasFx || msg.HasDemand || ratesAcknowledged) EconomyOverhaulCompat.RefreshTradeBook();
                // Capture before the next simulation tick can move stock away from this acknowledgement.
                if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsEconomyAuthority() &&
                    GameState.playing && !GameState.currentlyLoading)
                    PublishQuotes(Markets(), Time.unscaledTime);
            }
            catch (Exception e) { Plugin.Logger.LogWarning("[Markets] OnEconomyState: " + e.Message); }
        }

        private void ApplyHostFx()
        {
            if (_hostFx == null) return;
            _retryFx = true;
            if (_hostFx.Rates == null || _hostFx.Rates.Length == 0) return;
            var rates = (double[])_hostFx.Rates.Clone();
            for (int i = 0; i < rates.Length && i < _pendingRates.Length; i++) rates[i] += _pendingRates[i];
            bool authority = SessionGateway.IsEconomyAuthority();
            if (EconomyOverhaulCompat.MarketsOn)
            {
                if (!EconomyOverhaulCompat.WriteFx(_hostFx.FxDay, rates, (double[])_hostFx.Basis.Clone(),
                    (double[])_hostFx.Smooth.Clone(), (double[])_hostFx.Closes.Clone(), preservePressure: authority && _nativeContinuationPending == null)) return;
                if (authority)
                    _dedicatedView.Fx = EconomyOverhaulCompat.ReadFx(out _, out _, out _, out _, out _);
            }
            else
            {
                WriteVanillaFx(rates); // false also means the rates already matched.
                var actual = ReadVanillaFx();
                if (actual == null || actual.Length != rates.Length) return;
                if (authority) _dedicatedView.Fx = actual;
            }
            _retryFx = false;
            RestoreGrantedPressure();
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
            foreach (var trade in ItemSync.Instance?.PendingCargoTradeBatches ?? Array.Empty<TradePurchaseMsg>())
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

        // A remote purchase (or our own receipt) can land between a native delivery
        // and the next paired publication. Keep the unsubmitted production/delivery
        // delta; do not include optimistic trades, which are overlaid separately.
        private Dictionary<long, float> CaptureUnpublishedStock(MarketPort[] changed)
        {
            CollectPendingTrades();
            var markets = Markets();
            var adjustments = new Dictionary<long, float>();
            foreach (var p in changed)
            {
                if (!_hostPorts.TryGetValue(p.Port, out var previous)) continue;
                var live = Market(markets, p.Port);
                if (!IsLiveStock(p.Port, live)) continue;
                for (int i = 0; i < previous.Supply.Length; i++)
                {
                    long key = ((long)p.Port << 16) | (ushort)i;
                    _pendingStock.TryGetValue(key, out float mine);
                    float delta = live.currentSupply[i] - (previous.Supply[i] + mine);
                    if (delta != 0 && !float.IsInfinity(delta) && !float.IsNaN(delta)) adjustments[key] = delta;
                }
            }
            return adjustments;
        }

        private bool PaintMarkets(Dictionary<long, float> arrivals = null)
        {
            if (_repaint.Count == 0) return false;
            var markets = Markets();
            bool pricesChanged = false;
            bool refreshVanillaUi = false;
            foreach (int port in _repaint)
            {
                if (!_hostPorts.TryGetValue(port, out var p) || p.Supply == null) continue;
                var m = Market(markets, port);
                if (m == null || (m.currentSupply.Length != p.Supply.Length &&
                    (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp) &&
                    SessionGateway.HasRemoteModFeature(ModFeatures.EoMarketContinuation124)))
                { _unappliedPorts.Add(port); continue; }
                _paintedStock[port] = m.currentSupply;
                _unappliedPorts.Remove(port);
                bool stockChanged = false;
                int count = Math.Min(m.currentSupply.Length, p.Supply.Length);
                for (int g = 0; g < count; g++)
                {
                    float value = p.Supply[g];
                    if (_pendingStock.Count > 0 && _pendingStock.TryGetValue(((long)p.Port << 16) | (ushort)g, out float mine)) value += mine;
                    if (arrivals != null && arrivals.TryGetValue(((long)p.Port << 16) | (ushort)g, out float arrival) &&
                        !float.IsInfinity(value + arrival)) value += arrival;
                    if (SameBits(m.currentSupply[g], value)) continue;
                    m.currentSupply[g] = value;
                    stockChanged = true;
                }
                bool bonusChanged = !float.IsNaN(p.Bonus) && EconomyOverhaulCompat.SetMarketBonus(port, p.Bonus);
                if (SessionGateway.IsEconomyAuthority() && SessionGateway.IsDedicatedPlaying)
                    Changed(_dedicatedView, port, m.currentSupply, EconomyOverhaulCompat.MarketsOn ? EconomyOverhaulCompat.MarketBonus(port) : float.NaN);
                var inputs = MarketPrices.Capture(m, port);
                _prices.TryGetValue(port, out var seen);
                if (!stockChanged && !bonusChanged && seen.Matches(inputs)) continue;
                if (!EconomyOverhaulCompat.MarketsOn)
                {
                    m.UpdateSelfPriceReportForPlayer();
                    refreshVanillaUi = true;
                    var refreshed = MarketPrices.Capture(m, port);
                    if (refreshed.Report != null && refreshed.Report.approved)
                    {
                        refreshed.SaveStock(seen.Stock);
                        _prices[port] = refreshed;
                    }
                    else _prices.Remove(port);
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
            if (refreshVanillaUi)
                EconomyUI.instance?.RefreshPage();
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
            if (effects == null || effects.Length == 0)
            {
                if (overhaul != null)
                {
                    EconomyOverhaulCompat.AddFx(overhaul.Cargo, overhaul.Shops, overhaul.Rates);
                    _scanAt = 0f;
                }
                return;
            }
            bool dedicatedVanilla = !EconomyOverhaulCompat.MarketsOn && SessionGateway.IsDedicatedPlaying;
            if (dedicatedVanilla && SessionGateway.IsEconomyAuthority() &&
                _dedicatedView.Ports.Count == 0 && _pending.Count == 0)
            {
                _scanAt = 0f;
                TickHost();
            }
            var markets = Markets();
            var vanillaChanges = dedicatedVanilla ? new List<MarketChange>(effects.Length) : null;
            foreach (var effect in effects)
            {
                var market = Market(markets, effect.Port);
                if (market == null || effect.Good < 0 || effect.Good >= market.currentSupply.Length) continue;
                market.currentSupply[effect.Good] += effect.Supply;
                market.debugTotalGoodsTraded += effect.Traded;
                if (dedicatedVanilla && effect.Supply != 0f)
                    vanillaChanges.Add(new MarketChange { Port = effect.Port, Good = effect.Good, Delta = effect.Supply });
            }
            if (dedicatedVanilla)
            {
                var seenPorts = new HashSet<int>();
                foreach (var effect in effects)
                {
                    if (!seenPorts.Add(effect.Port)) continue;
                    var market = Market(markets, effect.Port);
                    if (market == null) continue;
                    try { market.UpdateSelfPriceReportForPlayer(); }
                    catch (Exception error) { Plugin.Logger.LogWarning("[Markets] trade prices: " + error.Message); }
                }
                if (seenPorts.Count > 0)
                    EconomyUI.instance?.RefreshPage();
                if (vanillaChanges.Count > 0)
                {
                    var deltaMsg = new EconomyDeltaMsg { Seq = ++_seq, Changes = vanillaChanges.ToArray() };
                    EnqueuePendingDelta(deltaMsg);
                    SessionGateway.Send(deltaMsg, DeliveryMethod.ReliableOrdered);
                }
                return;
            }
            if (overhaul == null) return;
            foreach (var effect in effects)
            {
                EconomyOverhaulCompat.CheckDemand(effect.Port, effect.Good);
                EconomyOverhaulCompat.RefreshMarket(Market(markets, effect.Port));
            }
            EconomyOverhaulCompat.RefreshTradeBook();
            EconomyOverhaulCompat.AddFx(overhaul.Cargo, overhaul.Shops, overhaul.Rates);
            _scanAt = 0f;
        }

        internal void ResendClassicSnapshot(uint id)
        {
            if (ClassicHost == null || id == 0) return;
            if (_peers.TryGetValue(id, out var view)) view.FullAt = 0f;
            _scanAt = 0f;
        }

        internal void SendCargoTradeMarkets(TradeMarketEffect[] effects)
        {
            if (effects.Length == 0) return;
            var markets = Markets();
            var seen = new HashSet<int>();
            foreach (var effect in effects)
            {
                if (!seen.Add(effect.Port)) continue;
                var market = Market(markets, effect.Port);
                if (market == null) continue;
                try { market.UpdateSelfPriceReportForPlayer(); }
                catch (Exception error) { Plugin.Logger.LogWarning("[Markets] trade prices: " + error.Message); }
            }
            if (EconomyOverhaulCompat.MarketsOn) return;
            if (SessionGateway.IsDedicatedPlaying)
            {
                if (SessionGateway.IsEconomyAuthority() && _dedicatedView.Ports.Count == 0 && _pending.Count == 0)
                {
                    // Server has not been seeded yet: publish the post-trade stock once via TickHost (no duplicate delta).
                    _scanAt = 0f;
                    TickHost();
                    return;
                }
                var changes = new List<MarketChange>(effects.Length);
                foreach (var effect in effects)
                    if (effect.Supply != 0f)
                        changes.Add(new MarketChange { Port = effect.Port, Good = effect.Good, Delta = effect.Supply });
                if (changes.Count == 0) return;
                var deltaMsg = new EconomyDeltaMsg { Seq = ++_seq, Changes = changes.ToArray() };
                EnqueuePendingDelta(deltaMsg);
                SessionGateway.Send(deltaMsg, DeliveryMethod.ReliableOrdered);
                return;
            }
            if (ClassicHost != null)
                _scanAt = 0f;
        }

        // A client's trade: what it changes is measured from before to after. Nested trades (a shop
        // trade inside a book action) count once, at the outermost end.
        private int _tradeDepth;
        private readonly Dictionary<int, float[]> _before = new Dictionary<int, float[]>();
        private double[] _cargoBefore, _shopsBefore, _ratesBefore;

        private bool TracksTrades => Mirrors || (SessionGateway.IsDedicatedPlaying && SessionGateway.IsEconomyAuthority());

        internal void NotifyHostTradeCompleted()
        {
            if (ClassicHost != null)
                _scanAt = 0f;
        }

        internal void BeginTrade()
        {
            if (_tradeDepth > 0) { _tradeDepth++; return; }
            if (!TracksTrades) return;
            if (SessionGateway.IsDedicatedPlaying && SessionGateway.IsEconomyAuthority() &&
                _dedicatedView.Ports.Count == 0 && _pending.Count == 0)
            {
                _scanAt = 0f;
                TickHost();
            }
            var markets = Markets(retryUnresolved: true);
            for (int port = 0; port < markets.Length; port++)
            {
                var m = markets[port];
                if (m == null || m.currentSupply == null) continue;
                if (!_before.TryGetValue(port, out float[] copy) || copy.Length != m.currentSupply.Length)
                    _before[port] = copy = new float[m.currentSupply.Length];
                Array.Copy(m.currentSupply, copy, copy.Length);
            }
            if (EconomyOverhaulCompat.MarketsOn)
                EconomyOverhaulCompat.ReadFxQueues(out _cargoBefore, out _shopsBefore, out _ratesBefore);
            else
            {
                _cargoBefore = Array.Empty<double>();
                _shopsBefore = Array.Empty<double>();
                _ratesBefore = ReadVanillaFx() ?? Array.Empty<double>();
            }
            // Only once everything is copied: a failed start leaves no trade open.
            _tradeDepth = 1;
        }

        private void EnqueuePendingDelta(EconomyDeltaMsg msg)
        {
            if (_pending.Count == 0)
                _pendingSince = Time.unscaledTime;
            _pending.Add(new KeyValuePair<uint, EconomyDeltaMsg>(msg.Seq, msg));
            if (_fxGrant != null) StagePressure(msg);
        }

        internal void EndTrade()
        {
            var msg = FinishTrade();
            if (msg == null) return;
            msg.Seq = ++_seq;
            EnqueuePendingDelta(msg);
            SessionGateway.Send(msg, DeliveryMethod.ReliableOrdered);
        }

        internal EconomyDeltaMsg FinishTrade()
        {
            if (_tradeDepth == 0 || --_tradeDepth > 0) return null;
            if (!TracksTrades) return null;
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
            double[] cargo, shops, rates;
            if (EconomyOverhaulCompat.MarketsOn)
                EconomyOverhaulCompat.ReadFxQueues(out cargo, out shops, out rates);
            else
            {
                cargo = Array.Empty<double>();
                shops = Array.Empty<double>();
                rates = ReadVanillaFx() ?? Array.Empty<double>();
            }
            var msg = new EconomyDeltaMsg
            {
                Changes = changes.ToArray(),
                Cargo = Difference(cargo, _cargoBefore),
                Shops = Difference(shops, _shopsBefore),
                Rates = Difference(rates, _ratesBefore),
            };
            return msg.Changes.Length == 0 && msg.Cargo.Length == 0 && msg.Shops.Length == 0 && msg.Rates.Length == 0 ? null : msg;
        }

        private static double[] ReadVanillaFx()
        {
            var cm = CurrencyMarket.instance;
            float[] prices = cm != null ? cm.currentPrices : null;
            if (prices == null || prices.Length == 0) return null;
            var rates = new double[prices.Length];
            for (int i = 0; i < prices.Length; i++)
            {
                float v = prices[i];
                if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0.0001f) return null;
                rates[i] = v;
            }
            return rates;
        }

        private static bool WriteVanillaFx(double[] rates)
        {
            var cm = CurrencyMarket.instance;
            float[] prices = cm != null ? cm.currentPrices : null;
            if (prices == null || rates == null || rates.Length == 0) return false;
            int count = Math.Min(prices.Length, rates.Length);
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                double r = rates[i];
                if (double.IsNaN(r) || double.IsInfinity(r) || r <= 0.0001) continue;
                float next = (float)r;
                if (SameBits(prices[i], next)) continue;
                prices[i] = next;
                changed = true;
            }
            if (changed)
            {
                try { CurrencyExchangeUI.instance?.RefreshUI(); }
                catch { }
            }
            return changed;
        }

        private static void AddVanillaFxDelta(double[] rateDeltas)
        {
            var cm = CurrencyMarket.instance;
            float[] prices = cm != null ? cm.currentPrices : null;
            if (prices == null || rateDeltas == null || rateDeltas.Length == 0) return;
            int count = Math.Min(prices.Length, rateDeltas.Length);
            bool changed = false;
            for (int i = 0; i < count; i++)
            {
                double d = rateDeltas[i];
                if (double.IsNaN(d) || double.IsInfinity(d) || d == 0.0) continue;
                double next = prices[i] + d;
                if (double.IsNaN(next) || double.IsInfinity(next) || next <= 0.0001) continue;
                prices[i] = (float)next;
                changed = true;
            }
            if (changed)
            {
                try { CurrencyExchangeUI.instance?.RefreshUI(); }
                catch { }
            }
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

        public void OnEconomyAuthorityChanged(bool isAuthority)
        {
            _checkDedicatedDemand = isAuthority;
            _fxGrant = null;
            foreach (var sent in _sentQuotes) sent.Clear();
            _dedicatedView.Ports.Clear();
            _dedicatedView.Fx = null;
            _dedicatedView.Demand = null;
            _scanAt = 0f;
            if (isAuthority)
            {
                _mirrors = false;
            }
            else if (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp)
            {
                _mirrors = true;
            }
        }

        public void Clear()
        {
            _nativeContinuationPending = null;
            _nativeContinuationWorld = null;
            _nativeContinuationAt = 0f;
            _marketSettingsReported = false;
            ClearClassicCargo();
            _peers.Clear();
            foreach (var sent in _sentQuotes) sent.Clear();
            _dedicatedView.Ports.Clear();
            _dedicatedView.Fx = null;
            _dedicatedView.Demand = null;
            _dedicatedMarketRevision = 0;
            _pendingSince = -1f;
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
            _checkDedicatedDemand = false;
            _fxGrant = null;
            _retryFx = false;
            Array.Clear(_pendingRates, 0, _pendingRates.Length);
            _repaint.Clear();
            _unappliedPorts.Clear();
            _paintedStock.Clear();
            _prices.Clear();
            _tradeDepth = 0;
            _before.Clear();
            _portsSeen = null;
            _marketOwners = Array.Empty<Port>();
            _markets = Array.Empty<IslandMarket>();
            _retryMissingAt = 0f;
        }
    }
}
