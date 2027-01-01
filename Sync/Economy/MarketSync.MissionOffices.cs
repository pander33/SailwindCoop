using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Runtime;

namespace SailwindCoop.Sync
{
    // A mission office takes goods out of the port's stock for delivery contracts. Only the market leader runs
    // it, and the server keeps the goods. Otherwise every new leader would start with its own half-empty office
    // and take the goods from the shared stock again. Economy Overhaul's markets keep their own behaviour.
    public sealed partial class MarketSync
    {
        private static readonly FieldInfo OfficeSlot = AccessTools.Field(typeof(IslandMissionOffice), "slot");

        private readonly Dictionary<int, MissionOffice> _hostOffices = new Dictionary<int, MissionOffice>();
        private readonly Dictionary<int, MissionOffice> _sentOffices = new Dictionary<int, MissionOffice>();
        // The array the office holds after it took the server's goods. Loading a scene or save replaces it.
        private readonly Dictionary<int, int[]> _paintedOffices = new Dictionary<int, int[]>();
        private readonly List<MissionOffice> _officeBuffer = new List<MissionOffice>();
        private readonly List<int> _unrecordedOffices = new List<int>();
        private float _officeCheckAt;
        private readonly Random _officeRandom = new Random();
        private bool _officesKnown, _refreshingOfficeBoard;

        /// <summary>False when a game update moved the field: the offices then run as in the game.</summary>
        internal static bool OfficesBound => OfficeSlot != null;

        private static bool SharesOffices => OfficesBound && !EconomyOverhaulCompat.MarketsOn &&
            (SessionGateway.IsDedicatedPlaying || SessionGateway.IsDedicatedCatchingUp);

        private static IslandMissionOffice Office(IslandMarket market) =>
            market != null ? market.GetComponent<IslandMissionOffice>() : null;

        /// <summary>Whether the game may let this office exchange goods with the stock on this machine.</summary>
        internal bool CanAdvanceOffice(IslandMissionOffice office)
        {
            if (!_officesKnown || !SharesOffices) return true;
            if (!SessionGateway.IsEconomyAuthority() || office == null || office.GetPort() == null) return false;
            int port = office.GetPort().portIndex;
            return _hostOffices.ContainsKey(port) && IsPaintedOffice(port, office);
        }

        private bool IsPaintedOffice(int port, IslandMissionOffice office) =>
            _paintedOffices.TryGetValue(port, out int[] painted) && ReferenceEquals(painted, office.GetData());

        // The leader's own exchanges since its last message moved goods between an office and the stock. Taking
        // over only one of the two would lose or double those goods, so both go back to the server's record.
        private void RepaintOfficeStock(EconomyStateMsg msg)
        {
            if (msg.Offices == null || !SharesOffices || !SessionGateway.IsEconomyAuthority()) return;
            foreach (var office in msg.Offices) _repaint.Add(office.Port);
        }

        private void ReceiveOffices(EconomyStateMsg msg)
        {
            if (!SharesOffices) return;
            if (SessionGateway.IsEconomyAuthority())
                foreach (var port in msg.Ports) _paintedOffices.Remove(port.Port);
            if (msg.Offices != null) RecordOffices(msg.Offices);
            PaintOffices(Markets());
        }

        private void RecordOffices(MissionOffice[] offices)
        {
            _officesKnown = true;
            foreach (var office in offices)
            {
                if (!office.Valid) continue;
                _hostOffices[office.Port] = office;
                _paintedOffices.Remove(office.Port);
            }
            // An office sent but not recorded was refused together with its stock. Send it again.
            _unrecordedOffices.Clear();
            foreach (int port in _sentOffices.Keys) if (!_hostOffices.ContainsKey(port)) _unrecordedOffices.Add(port);
            foreach (int port in _unrecordedOffices) _sentOffices.Remove(port);
        }

        /// <summary>A machine that stops or starts leading the market drops what the server never recorded.</summary>
        private void RestoreRecordedOffices()
        {
            _paintedOffices.Clear();
            _sentOffices.Clear();
            if (_hostOffices.Count == 0 || !SharesOffices || GameState.currentlyLoading) return;
            // The stock too: an unsent exchange changed both.
            _repaint.Clear();
            _repaint.UnionWith(_hostOffices.Keys);
            CollectPendingTrades();
            PaintMarkets();
            PaintOffices(Markets());
        }

        private void CheckPaintedOffices(float now)
        {
            if (_hostOffices.Count == 0 || now < _officeCheckAt) return;
            _officeCheckAt = now + ScanSecs;
            PaintOffices(Markets());
        }

        internal static bool OfficeGoodsDiffer(int[] previous, int[] current)
        {
            if (ReferenceEquals(previous, current)) return false;
            if (previous == null || current == null || previous.Length != current.Length) return true;
            for (int i = 0; i < previous.Length; i++)
                if (previous[i] != current[i]) return true;
            return false;
        }

        private void PaintOffices(IslandMarket[] markets)
        {
            if (_hostOffices.Count == 0 || !SharesOffices || GameState.currentlyLoading) return;
            var session = CoopBehaviour.Instance?.Dedicated;
            int boardPort = !_refreshingOfficeBoard && SessionGateway.IsDedicatedPlaying && session?.SupportsAtomicMissionOffice == true
                ? MissionPatches.OpenPortBoardOrigin() : -1;
            ulong sessionId = session?.SessionId ?? 0, worldEpoch = session?.WorldEpoch ?? 0;
            IslandMissionOffice changedOffice = null;
            int[] changedGoods = null;
            foreach (var pair in _hostOffices)
            {
                var office = Office(Market(markets, pair.Key));
                if (office == null || IsPaintedOffice(pair.Key, office)) continue;
                var goods = (int[])pair.Value.Goods.Clone();
                // Contracts accepted here that the server has not counted yet.
                foreach (var pending in _pending)
                    foreach (var take in pending.Value.Takes)
                        if (take.Port == pair.Key) MissionOffice.Take(goods, take.Good, take.Count);
                bool refreshBoard = pair.Key == boardPort && OfficeGoodsDiffer(office.GetData(), goods);
                office.LoadData(goods);
                OfficeSlot.SetValue(office, pair.Value.Slot);
                _paintedOffices[pair.Key] = goods;
                _sentOffices[pair.Key] = pair.Value.Clone();
                if (refreshBoard) { changedOffice = office; changedGoods = goods; }
            }
            // The MarketChannel snapshot can arrive after the journal/receipt redraw.
            // Refresh only the changed, still-open origin board after painting its goods.
            // Do not invoke Unity callbacks inside the office collection enumeration.
            if (changedOffice != null)
            {
                _refreshingOfficeBoard = true;
                try
                {
                    MissionPatches.RefreshOpenPortBoard(new MissionEntry { OriginPort = boardPort }, personalReceipt: false,
                        journalStillCurrent: () => SessionGateway.IsDedicatedPlaying && SharesOffices && !GameState.currentlyLoading &&
                            ReferenceEquals(CoopBehaviour.Instance?.Dedicated, session) && session.SessionId == sessionId && session.WorldEpoch == worldEpoch &&
                            _paintedOffices.TryGetValue(boardPort, out int[] current) && ReferenceEquals(current, changedGoods) &&
                            changedOffice != null && ReferenceEquals(changedOffice.GetData(), changedGoods));
                }
                finally { _refreshingOfficeBoard = false; }
            }
        }

        /// <summary>Leader: the offices that differ from what the server was last sent.</summary>
        private void CollectChangedOffices(IslandMarket[] markets)
        {
            _officeBuffer.Clear();
            if (!_officesKnown || !SharesOffices) return;
            for (int port = 0; port < markets.Length; port++)
            {
                var market = Market(markets, port);
                var office = Office(market);
                int[] goods = office != null ? office.GetData() : null;
                if (goods == null || goods.Length == 0 || _unappliedPorts.Contains(port)) continue;
                // The world has no record of this office. Start it full without touching the stock, as a new game does.
                if (!_hostOffices.ContainsKey(port)) FillOffice(port, market, goods);
                else if (!IsPaintedOffice(port, office)) continue;
                var now = new MissionOffice { Port = (short)port, Slot = (int)OfficeSlot.GetValue(office), Goods = goods };
                if (!now.Valid || (_sentOffices.TryGetValue(port, out var sent) && sent.Same(now))) continue;
                now = now.Clone();
                _sentOffices[port] = now;
                _officeBuffer.Add(now);
            }
        }

        private void FillOffice(int port, IslandMarket market, int[] goods)
        {
            if (Array.IndexOf(goods, 0) < 0) return;
            var open = new List<int>();
            var all = new List<int>();
            for (int i = 1; i < market.production.Length; i++)
            {
                if (market.production[i] <= 0f) continue;
                var item = PrefabsDirectory.instance.GetGood(i);
                var good = item != null ? item.GetComponent<Good>() : null;
                if (good == null || (good.uniqueOriginPort > -1 && good.uniqueOriginPort != port)) continue;
                all.Add(i);
                if (good.requiredRepLevel == 0) open.Add(i);
            }
            MissionOffice.FillEmpty(goods, open, all, _officeRandom.Next);
        }

        /// <summary>An accepted contract took its goods from the office on this machine; take them on the server too.</summary>
        internal void ReportContractTaken(Mission mission)
        {
            if (!_officesKnown || !SessionGateway.IsDedicatedPlaying || EconomyOverhaulCompat.MarketsOn ||
                mission == null || mission.originPort == null || mission.goodPrefab == null || mission.goodCount <= 0) return;
            int good = PrefabsDirectory.ItemToGoodIndex(mission.goodPrefab.GetComponent<SaveablePrefab>().prefabIndex);
            if (good <= 0 || good > short.MaxValue || mission.goodCount > short.MaxValue) return;
            var msg = new EconomyDeltaMsg
            {
                Seq = ++_seq,
                Takes = new[] { new MissionOfficeTake { Port = (short)mission.originPort.portIndex, Good = (short)good, Count = (short)mission.goodCount } },
            };
            EnqueuePendingDelta(msg);
            SessionGateway.Send(msg, DeliveryMethod.ReliableOrdered);
        }

        private void ClearOffices()
        {
            _officesKnown = false;
            _officeCheckAt = 0f;
            _hostOffices.Clear();
            _sentOffices.Clear();
            _paintedOffices.Clear();
            _officeBuffer.Clear();
        }
    }
}
