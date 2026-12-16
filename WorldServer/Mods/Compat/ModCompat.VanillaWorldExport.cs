using System;
using System.IO;
using System.Text;
using LiteNetLib.Utils;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class ServerModCompatCoordinator
    {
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
