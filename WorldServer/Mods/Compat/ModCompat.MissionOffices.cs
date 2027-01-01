using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // Saffron Island makes one good only, and its office takes every whole unit until all its places are
        // taken. Offices were not shared before, so old worlds have an empty shelf there. A normal game has
        // about this much for sale.
        private const short SaffronIsland = 33;
        private const int Saffron = 64;
        private const float SaffronForSale = 15f;

        private readonly SortedDictionary<short, MissionOffice> _missionOffices = new SortedDictionary<short, MissionOffice>();

        private static bool ValidMissionOffices(EconomyStateMsg msg)
        {
            if (msg.Offices == null) return true;
            if (!msg.VanillaStock || msg.Offices.Length > EconomyStateMsg.MaxPorts) return false;
            var seen = new HashSet<short>();
            foreach (var office in msg.Offices)
                if (!office.Valid || !seen.Add(office.Port)) return false;
            return true;
        }

        private MissionOffice[] MissionOfficeRows()
        {
            var rows = new MissionOffice[_missionOffices.Count];
            int i = 0;
            foreach (var office in _missionOffices.Values) rows[i++] = office.Clone();
            return rows;
        }

        private void ClearMissionOffices()
        {
            _missionOffices.Clear();
            _db.Sidecars.Remove(SidecarMissionOffices);
        }

        // Called after the stock of the same message was accepted. Adds the restored stock to the relay.
        private void RecordMissionOffices(EconomyStateMsg msg)
        {
            if (!msg.VanillaStock) return;
            if (msg.Offices != null && msg.Offices.Length > 0)
            {
                foreach (var office in msg.Offices)
                {
                    if (_missionOffices.Count >= EconomyStateMsg.MaxPorts && !_missionOffices.ContainsKey(office.Port)) continue;
                    if (office.Port == SaffronIsland && !_missionOffices.ContainsKey(SaffronIsland)) StockSaffronIsland(msg);
                    _missionOffices[office.Port] = office.Clone();
                }
                SaveMissionOffices();
            }
            // Tells the leader of a world without a record that the offices have to be filled.
            else msg.Offices = _missionOffices.Count == 0 ? Array.Empty<MissionOffice>() : null;
        }

        private void StockSaffronIsland(EconomyStateMsg msg)
        {
            if (!_marketPorts.TryGetValue(SaffronIsland, out var port) || port.Supply == null ||
                port.Supply.Length <= Saffron || port.Supply[Saffron] >= SaffronForSale) return;
            port.Supply[Saffron] = SaffronForSale;
            _quotes[SaffronIsland] = new PortQuotes { MinimumRevision = _marketRevision + 1 };
            var relay = new List<MarketPort>(msg.Ports ?? Array.Empty<MarketPort>());
            relay.RemoveAll(p => p.Port == SaffronIsland);
            relay.Add(CloneMarketPort(port));
            msg.Ports = relay.ToArray();
        }

        /// <summary>Returns the offices that changed, or null.</summary>
        private MissionOffice[] TakeFromMissionOffices(MissionOfficeTake[] takes)
        {
            if (takes == null || takes.Length == 0) return null;
            var changed = new SortedSet<short>();
            foreach (var take in takes)
                if (take.Good > 0 && take.Count > 0 && _missionOffices.TryGetValue(take.Port, out var office) &&
                    MissionOffice.Take(office.Goods, take.Good, take.Count) > 0)
                    changed.Add(take.Port);
            if (changed.Count == 0) return null;
            SaveMissionOffices();
            var rows = new List<MissionOffice>(changed.Count);
            foreach (short port in changed) rows.Add(_missionOffices[port].Clone());
            return rows.ToArray();
        }

        // A separate record: an older server ignores it and still reads the market.
        private void SaveMissionOffices() => WriteSidecar(SidecarMissionOffices, w =>
        {
            w.Write(_missionOffices.Count);
            foreach (var office in _missionOffices.Values)
            {
                w.Write(office.Port);
                w.Write(office.Slot);
                w.Write(office.Goods.Length);
                foreach (int good in office.Goods) w.Write(good);
            }
        });

        private void LoadMissionOffices() => ReadSidecar(SidecarMissionOffices, r =>
        {
            var rows = new MissionOffice[ReadBoundedCount(r, EconomyStateMsg.MaxPorts)];
            for (int i = 0; i < rows.Length; i++)
            {
                rows[i] = new MissionOffice { Port = r.ReadInt16(), Slot = r.ReadInt32() };
                rows[i].Goods = new int[ReadBoundedCount(r, MissionOffice.MaxPlaces)];
                for (int g = 0; g < rows[i].Goods.Length; g++) rows[i].Goods[g] = r.ReadInt32();
            }
            if (!_hasMarket || !_marketVanillaStock || !ValidMissionOffices(new EconomyStateMsg { VanillaStock = true, Offices = rows })) return;
            foreach (var row in rows) _missionOffices[row.Port] = row;
        });
    }
}
