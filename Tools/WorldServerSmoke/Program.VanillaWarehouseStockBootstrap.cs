using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestVanillaWarehouseStockBootstrap(string root)
    {
        var config = new ServerConfig { WorldId = "vanilla-warehouse-seed", Port = 0, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, config.WorldId), transport, config);
        var authority = IdentityCrypto.GenerateIdentity();
        uint first = AuthenticateModClient(host, transport, 69, authority, "First vanilla skipper", null, out bool rejected);
        Assert(!rejected && first != 0 && host.PlayingCount == 1, "cold server must complete the join without any stock");
        var authAck = transport.Sent.Where(p => p.SessionId == 69).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode != 0);
        Assert((authAck.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseStockFence) != 0,
            "modless cold server advertises the optional warehouse stock fence");
        Assert(host.ModCompat.PrimaryEconomyNetId == first && transport.Sent
            .Where(p => p.SessionId == 69).Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
            .Any(m => m.SubType == (ushort)WorldAdminSubType.EconomyAuthority && m.Payload.Length > 0 && m.Payload[0] == 1),
            "first playing bubble leader receives the economy authority notification without a market baseline");
        Assert(!transport.Sent.Any(p => p.Msg is EconomyStateMsg s && s.Ports.Length > 0),
            "a cold server has no acknowledged live stock before the authority publishes it");

        transport.Sent.Clear();
        SendModWireMsg(host, 69, new EconomyStateMsg
        {
            VanillaStock = true,
            Ports = new[] { new MarketPort { Port = 0, Bonus = float.NaN, Supply = new[] { 0f, 4f } } }
        });
        Assert(transport.Sent.Where(p => p.SessionId == 69).Select(p => p.Msg).OfType<EconomyStateMsg>()
            .Any(s => s.VanillaStock && s.MarketRevision > 0 && s.Ports.Single().Supply[1] == 4f),
            "authority's unsolicited economy tick establishes and echoes the spendable native stock");

        transport.Sent.Clear();
        AuthenticateModClient(host, transport, 70, IdentityCrypto.GenerateIdentity(), "Late vanilla skipper", null, out rejected);
        Assert(!rejected && transport.Sent.Where(p => p.SessionId == 70).Select(p => p.Msg).OfType<EconomyStateMsg>()
            .Any(s => s.VanillaStock && s.Ports.Single().Supply[1] == 4f),
            "a late join receives canonical stock without making a native trade");

        var mixedConfig = new ServerConfig { WorldId = "mixed-warehouse-seed", Port = 0, UseRealStarterWorld = false };
        var mixedTransport = new ModApiSmokeTransport();
        using var mixed = new WorldServerHost(Path.Combine(root, mixedConfig.WorldId), mixedTransport, mixedConfig);
        var modded = new ModCapabilityEntry { Guid = CargoPriceGridProvider.EconomyOverhaulGuid, Version = "1.2.4",
            FeatureFlags = (ulong)(ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets) };
        AuthenticateModClient(mixed, mixedTransport, 71, IdentityCrypto.GenerateIdentity(), "EO writer", null, out rejected,
            capabilities: new[] { modded });
        Assert(!rejected, "compatible EO writer fixture must join");
        AuthenticateModClient(mixed, mixedTransport, 72, IdentityCrypto.GenerateIdentity(), "Vanilla in mixed world", null, out rejected);
        Assert(!rejected && mixedTransport.Sent.Where(p => p.SessionId == 71 || p.SessionId == 72)
            .Select(p => p.Msg).OfType<HelloExtAckMsg>().Where(a => a.Mode != 0)
            .All(a => (a.ServerFlags & (uint)HelloExtServerFlags.VanillaWarehouseStockFence) == 0),
            "do not promise a vanilla seed to either peer in a world with an attached EO market producer");
    }
}
