using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using UnityEngine;

namespace SailwindCoop.Sync
{
    public sealed partial class MarketSync
    {
        private static readonly MethodInfo MissionPriceSpread = AccessTools.DeclaredMethod(typeof(IslandMarket), "GetSpread", new[] { typeof(float) });
        private static readonly FieldInfo MissionDestinations = AccessTools.Field(typeof(IslandMissionOffice), "destinationPorts");
        private readonly MissionPriceReadiness<MissionPriceIdentity> _missionPriceReady = new MissionPriceReadiness<MissionPriceIdentity>();
        private readonly Dictionary<int, MissionPriceIdentity> _missionPriceNext = new Dictionary<int, MissionPriceIdentity>();
        private float _missionPriceCheckAt;
        private bool _refreshingMissionPrices;

        private struct MissionPriceIdentity : IEquatable<MissionPriceIdentity>
        {
            internal IslandMarket Market;
            internal float[] Stock;
            internal PriceReport[] Reports;
            public bool Equals(MissionPriceIdentity other) => ReferenceEquals(Market, other.Market) &&
                ReferenceEquals(Stock, other.Stock) && ReferenceEquals(Reports, other.Reports);
        }

        // The global stock is shared by Dedicated and Embedded worlds. Native price rumours
        // and player discoveries are deliberately not shared. Only supply the office's query.
        internal static bool MissionPricesConfigured => SessionGateway.IsGameplayConnected() && !EconomyOverhaulCompat.Present &&
            MissionPriceSpread != null && MarketPatches.MissionPriceReportsBound;
        private static bool MissionPricesEnabled => MissionPricesConfigured && GameState.playing && !GameState.currentlyLoading;

        private bool TryMissionPriceSource(IslandMarket[] markets, int port, int goods, out IslandMarket source, out float[] stock)
        {
            source = Market(markets, port);
            stock = null;
            if (source == null || source.GetPort() == null || source.GetPortIndex() != port || !_hostPorts.TryGetValue(port, out var saved) ||
                saved.Supply == null || saved.Supply.Length != goods || source.currentSupply.Length != goods ||
                _unappliedPorts.Contains(port) || !IsLiveStock(port, source) || source.knownPrices == null ||
                port >= source.knownPrices.Length || PrefabsDirectory.instance == null || DebugMarketTracker.instance == null)
                return false;
            var own = source.knownPrices[port];
            if (own == null || !own.approved || own.buyPrices == null || own.sellPrices == null ||
                own.buyPrices.Length != goods || own.sellPrices.Length != goods) return false;
            foreach (float supply in saved.Supply)
                if (float.IsNaN(supply) || float.IsInfinity(supply)) return false;
            stock = saved.Supply;
            return true;
        }

        private PriceReport CanonicalMissionPrice(IslandMarket[] markets, int port, int goods)
        {
            if (!TryMissionPriceSource(markets, port, goods, out var source, out var stock)) return null;
            try
            {
                var spread = (Func<float, float>)Delegate.CreateDelegate(typeof(Func<float, float>), source, MissionPriceSpread);
                bool Available(int i, float supply)
                {
                    var item = PrefabsDirectory.instance.GetGood(i);
                    var good = item != null ? item.GetComponent<Good>() : null;
                    return good != null && (good.uniqueOriginPort < 0 || good.uniqueOriginPort == port) && supply >= source.supplyPurchaseLimit;
                }
                if (!MissionPriceNumbers.TryBuild(stock, Available, source.GetGoodPriceAtSupply, spread, Mathf.RoundToInt,
                    out var buy, out var sell)) return null;
                return new PriceReport { day = GameState.day, approved = true, buyPrices = buy, sellPrices = sell };
            }
            catch (Exception e)
            {
                Plugin.Logger.LogWarning("[Markets] mission price report unavailable: " + e.Message);
                return null;
            }
        }

        internal IDisposable BeginMissionPriceReports(Port port)
        {
            if (!MissionPricesEnabled || port == null || Port.ports == null) return null;
            int origin = port.portIndex;
            var markets = Markets(retryUnresolved: true);
            var market = Market(markets, origin);
            if (market == null || market.GetPort() != port || market.knownPrices == null) return null;
            int goods = market.currentSupply.Length;
            bool originReady = TryMissionPriceSource(markets, origin, goods, out _, out var originStock);
            return MissionPriceReportScope<PriceReport>.Enter(() => market.knownPrices, rows => market.knownPrices = rows,
                origin, dest => originReady ? CanonicalMissionPrice(markets, dest, goods) : null, enabled: true, originStock: originStock);
        }

        // A remote guest must not receive a definitive empty board just because its
        // current simulator has not yet applied the same world-market snapshot. Wait
        // for expected native sources, never for a port that has no market at all.
        internal bool ShouldDeferMissionBoard(Port port, byte tab)
        {
            if (!MissionPricesConfigured) return false;
            if (!MissionPricesEnabled || port == null) return true;
            var markets = Markets(retryUnresolved: true);
            int origin = port.portIndex;
            var market = Market(markets, origin);
            if (market == null || market.GetPort() != port ||
                !TryMissionPriceSource(markets, origin, market.currentSupply.Length, out _, out _)) return true;
            // Native cargo tabs read only this office's actual destination list.
            // Postal Mail additionally generates vendor destinations; don't guess those.
            if (tab < 2 && MissionDestinations != null)
            {
                var office = port.GetComponent<IslandMissionOffice>();
                if (office != null && MissionDestinations.GetValue(office) is Port[] destinations)
                {
                    foreach (var destination in destinations)
                    {
                        if (destination == null) continue;
                        int i = destination.portIndex;
                        if (i >= 0 && i < markets.Length && (markets[i] != null || _hostPorts.ContainsKey(i)) &&
                            !TryMissionPriceSource(markets, i, market.currentSupply.Length, out _, out _)) return true;
                    }
                    return false;
                }
            }
            for (int i = 0; i < markets.Length; i++)
                if ((markets[i] != null || _hostPorts.ContainsKey(i)) &&
                    !TryMissionPriceSource(markets, i, market.currentSupply.Length, out _, out _)) return true;
            return false;
        }

        // Repaint an already-open board when canonical reports first become available (or
        // objects are replaced), not on every changing price or every frame. Existing office
        // repaint runs before this check; never close details or accept any offer here.
        private void CheckMissionPriceReadiness(float now)
        {
            if (!MissionPricesEnabled || _refreshingMissionPrices || now < _missionPriceCheckAt) return;
            _missionPriceCheckAt = now + ScanSecs;
            int origin = MissionPatches.OpenPortBoardOrigin();
            if (origin < 0) { _missionPriceReady.Reset(); return; }
            var session = CoopBehaviour.Instance?.Dedicated;
            var world = Port.ports;
            var markets = Markets(retryUnresolved: true);
            var market = Market(markets, origin);
            _missionPriceNext.Clear();
            if (market != null && TryMissionPriceSource(markets, origin, market.currentSupply.Length, out _, out _))
                for (int i = 0; i < markets.Length; i++)
                    if (TryMissionPriceSource(markets, i, market.currentSupply.Length, out var source, out _))
                        _missionPriceNext.Add(i, new MissionPriceIdentity { Market = source, Stock = source.currentSupply, Reports = source.knownPrices });
            if (session == null) return;
            ulong sessionId = session.SessionId, worldEpoch = session.WorldEpoch;
            _refreshingMissionPrices = true;
            try
            {
                _missionPriceReady.TryRefresh(origin, world, _missionPriceNext, () =>
                    MissionPatches.RefreshOpenPortBoard(new MissionEntry { OriginPort = origin }, personalReceipt: false,
                    journalStillCurrent: () => MissionPricesEnabled && ReferenceEquals(Port.ports, world) &&
                        ReferenceEquals(CoopBehaviour.Instance?.Dedicated, session) && session.SessionId == sessionId && session.WorldEpoch == worldEpoch));
            }
            finally { _refreshingMissionPrices = false; }
        }

        private void ClearMissionPriceReports()
        {
            _missionPriceReady.Reset();
            _missionPriceNext.Clear();
            _missionPriceCheckAt = 0f;
        }
    }
}
