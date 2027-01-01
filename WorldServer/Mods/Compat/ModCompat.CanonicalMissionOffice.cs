using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // Ordinary office observations are checkpointed sidecars, not WAL operations.
        // Include both exact post-accept sidecars so cold replay does not rely on an
        // observation being present in an older checkpoint. No transient peer state
        // and no second debit is needed to reconstruct the committed grant.
        internal sealed class CanonicalMissionOfficeCommit
        {
            private const int MaxMarketBytes = 2 * 1024 * 1024 + 128;
            private const int MaxOfficeBytes = 8 + EconomyStateMsg.MaxPorts * (10 + 4 * MissionOffice.MaxPlaces);
            internal readonly byte[] Market, Offices;
            internal readonly MissionOffice[] Rows;
            internal readonly ulong Revision;

            internal CanonicalMissionOfficeCommit(byte[] market, byte[] offices, MissionOffice[] rows, ulong revision)
            { Market = market; Offices = offices; Rows = rows; Revision = revision; }

            internal void Write(BinaryWriter w)
            {
                w.Write(Market.Length); w.Write(Market);
                w.Write(Offices.Length); w.Write(Offices);
            }

            internal static CanonicalMissionOfficeCommit Read(BinaryReader reader, MissionEntry offer)
            {
                byte[] Blob(int max)
                {
                    int length = ReadBoundedCount(reader, max);
                    byte[] data = reader.ReadBytes(length);
                    if (data.Length != length) throw new InvalidDataException("Short canonical office facts.");
                    return data;
                }
                byte[] market = Blob(MaxMarketBytes), offices = Blob(MaxOfficeBytes);
                ulong revision;
                using (var r = new BinaryReader(new MemoryStream(market, false)))
                {
                    if (r.ReadUInt32() != SidecarMagic) throw new InvalidDataException("Invalid canonical market header.");
                    int length = ReadBoundedCount(r, 2 * 1024 * 1024);
                    byte[] body = r.ReadBytes(length);
                    if (body.Length != length) throw new InvalidDataException("Short canonical market body.");
                    var stateReader = new NetDataReader(body);
                    var state = new EconomyStateMsg();
                    state.ReadState(stateReader);
                    if (stateReader.AvailableBytes != 0 || !state.VanillaStock || state.HasDemand ||
                        !ValidateEconomyStateMsg(state))
                        throw new InvalidDataException("Invalid canonical vanilla market.");
                    for (int i = 0; i < 8; i++)
                        if (!IsFinite(r.ReadDouble())) throw new InvalidDataException("Invalid canonical market scalars.");
                    if (r.ReadUInt32() != MarketRevisionFooter) throw new InvalidDataException("Missing canonical market revision.");
                    revision = r.ReadUInt64();
                    if (revision == 0 || r.BaseStream.Position != r.BaseStream.Length)
                        throw new InvalidDataException("Invalid canonical market trailer.");
                }
                MissionOffice[] rows;
                using (var r = new BinaryReader(new MemoryStream(offices, false)))
                {
                    if (r.ReadUInt32() != SidecarMagic) throw new InvalidDataException("Invalid canonical office header.");
                    rows = new MissionOffice[ReadBoundedCount(r, EconomyStateMsg.MaxPorts)];
                    int last = -1;
                    for (int i = 0; i < rows.Length; i++)
                    {
                        var row = new MissionOffice { Port = r.ReadInt16(), Slot = r.ReadInt32(),
                            Goods = new int[ReadBoundedCount(r, MissionOffice.MaxPlaces)] };
                        for (int g = 0; g < row.Goods.Length; g++) row.Goods[g] = r.ReadInt32();
                        if (!row.Valid || row.Port <= last) throw new InvalidDataException("Invalid canonical office row.");
                        last = row.Port;
                        rows[i] = row;
                    }
                    if (r.BaseStream.Position != r.BaseStream.Length || !rows.Any(row => row.Port == offer.OriginPort) ||
                        !VanillaWarehouse102.TryFreightGoodIndex(offer.GoodPrefabIndex, out _))
                        throw new InvalidDataException("Invalid canonical office trailer.");
                }
                return new CanonicalMissionOfficeCommit(market, offices, rows, revision);
            }

            internal void Apply(WorldDatabase db)
            {
                db.Sidecars[SidecarMarket] = Market;
                db.Sidecars[SidecarMissionOffices] = Offices;
            }
        }

        // Called with the economy transaction lock held; mutate only copies until WAL
        // append succeeds. The exact vanilla prefab -> Good index is surveyed.
        internal CanonicalMissionOfficeCommit StageCanonicalMissionOffice(MissionEntry offer)
        {
            if (!_hasMarket || !_marketVanillaStock || _marketHasDemand || _marketContinuation != null ||
                _eoFleet != null || _marketRevision == 0 || offer.OriginPort < 0 || offer.OriginPort > short.MaxValue ||
                !VanillaWarehouse102.TryFreightGoodIndex(offer.GoodPrefabIndex, out int good) ||
                !_missionOffices.ContainsKey((short)offer.OriginPort)) return null;
            var rows = MissionOfficeRows();
            var origin = rows.Single(row => row.Port == offer.OriginPort);
            // Ordinary freight comes out of the office, but the native mail offer
            // is generated independently of the shelf. Preserve AcceptMission's
            // clamped depletion for Good 51 if present; never invent mail stock.
            int taken = MissionOffice.Take(origin.Goods, good, offer.GoodCount);
            if (taken == 0 && offer.GoodPrefabIndex != VanillaWarehouse102.NativeMailPrefab) return null;
            if (taken != 0 && _marketRevision == ulong.MaxValue) return null;
            ulong revision = taken == 0 ? _marketRevision : _marketRevision + 1;
            byte[] marketBytes, officeBytes;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(SidecarMagic);
                WriteMarketRecord(writer, BuildMarketSnapshotMsg(0u), revision, null, null, _marketFxCargo, _marketFxShops);
                writer.Flush(); marketBytes = stream.ToArray();
            }
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream))
            {
                writer.Write(SidecarMagic);
                writer.Write(rows.Length);
                foreach (var row in rows)
                {
                    writer.Write(row.Port); writer.Write(row.Slot); writer.Write(row.Goods.Length);
                    foreach (int value in row.Goods) writer.Write(value);
                }
                writer.Flush(); officeBytes = stream.ToArray();
            }
            return new CanonicalMissionOfficeCommit(marketBytes, officeBytes, rows, revision);
        }

        // The WAL decoder has installed the durable sidecars. Keep the live coordinator
        // at that exact revision before any leader snapshot or subsequent accept.
        internal void ApplyLiveCanonicalMissionOffice(CanonicalMissionOfficeCommit committed)
        {
            _missionOffices.Clear();
            foreach (var row in committed.Rows) _missionOffices.Add(row.Port, row);
            if (_marketRevision != committed.Revision) _compatEconomyRevision++;
            _marketRevision = committed.Revision;
        }

        internal ulong CanonicalMissionOfficeRevision => _marketRevision;

        internal EconomyStateMsg CanonicalMissionOfficeUpdate(int port) => new EconomyStateMsg
        {
            VanillaStock = true, MarketRevision = _marketRevision,
            Offices = new[] { _missionOffices[(short)port].Clone() },
        };
    }
}
