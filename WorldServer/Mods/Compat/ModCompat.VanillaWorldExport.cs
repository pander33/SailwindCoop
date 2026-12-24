using System;
using System.IO;
using System.Text;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
        // The inverse for a new world made from a save: ports keep the source stock.
        // The first market leader supplies the rates; unusable rows are left to it too.
        internal static void SeedVanillaMarket(WorldDatabase db, float[][] supply)
        {
            if (supply == null || supply.Length > EconomyStateMsg.MaxPorts) return;
            var ports = new System.Collections.Generic.List<MarketPort>();
            for (int i = 0; i < supply.Length; i++)
                if (supply[i] != null && supply[i].Length > 0)
                    ports.Add(new MarketPort { Port = (short)i, Bonus = float.NaN, Supply = (float[])supply[i].Clone() });
            var market = new EconomyStateMsg { VanillaStock = true, Ports = ports.ToArray() };
            if (ports.Count == 0 || !ValidateEconomyStateMsg(market)) return;
            using (var stream = new MemoryStream())
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write(SidecarMagic);
                WriteMarketRecord(writer, market, 0UL, null, null, new double[4], new double[4]);
                writer.Flush();
                db.Sidecars[SidecarMarket] = stream.ToArray();
            }
        }

        // Vanilla SaveContainer uses exactly the vanilla market's port + good
        // indices. Economy Overhaul payloads do not have that guarantee.
        internal static EconomyStateMsg ReadVanillaMarketForExport(WorldDatabase db)
        {
            if (!db.Sidecars.TryGetValue(SidecarMarket, out byte[] bytes) ||
                bytes == null || bytes.Length < 8 || bytes.Length > 2 * 1024 * 1024 + 8 + 8 * sizeof(double) + sizeof(uint) + sizeof(ulong))
                return null;
            try
            {
                using (var stream = new MemoryStream(bytes, false))
                using (var reader = new BinaryReader(stream, Encoding.UTF8, true))
                {
                    if (reader.ReadUInt32() != SidecarMagic) return null;
                    int count = reader.ReadInt32();
                    if (count < 1 || count > 2 * 1024 * 1024 || count > stream.Length - stream.Position) return null;
                    var packet = new NetDataReader(reader.ReadBytes(count));
                    var market = new EconomyStateMsg();
                    market.ReadState(packet);
                    return market.VanillaStock && packet.AvailableBytes == 0 && ValidateEconomyStateMsg(market) ? market : null;
                }
            }
            catch (Exception ex) when (ex is IOException || ex is InvalidDataException || ex is ArgumentException ||
                                      ex is IndexOutOfRangeException || ex is InvalidOperationException)
            {
                return null;
            }
        }
    }
}
