using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestMissionSceneProfileNegotiation(string root)
    {
        const HelloExtClientFeatures all = HelloExtClientFeatures.PreparedMissionDelivery | HelloExtClientFeatures.CrewPreparedMissionDelivery |
            HelloExtClientFeatures.ReleasedMissionDelivery | HelloExtClientFeatures.PreparedMissionReputationFence | HelloExtClientFeatures.BoundMissionCargo;
        const HelloExtServerFlags optional = HelloExtServerFlags.CrewPreparedMissionDelivery | HelloExtServerFlags.ReleasedMissionDelivery |
            HelloExtServerFlags.PreparedMissionReputationFence | HelloExtServerFlags.BoundMissionCargo;
        var cfg = new ServerConfig { WorldId = "mission-scene-profiles", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var tx = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), tx, cfg);
        uint sid = 69;
        void Expect(string version, HelloExtClientFeatures offered, HelloExtServerFlags expected)
        {
            uint session = sid++;
            uint net = AuthenticateModClient(host, tx, session, IdentityCrypto.GenerateIdentity(), "Sailor", null, out bool rejected,
                gameVersion: version, coreFeatures: offered);
            var ack = tx.Sent.Where(p => p.SessionId == session).Select(p => p.Msg).OfType<HelloExtAckMsg>().Last(x => x.Mode != 0);
            Assert(!rejected && net != 0 && ((HelloExtServerFlags)ack.ServerFlags & optional) == expected,
                "only supported mission dependencies may be acknowledged for game " + version + " (" + offered + ")");
        }

        Expect("1.0.2", all, optional);
        Expect("1.0.3", all, optional);
        Expect("1.0.4", all, HelloExtServerFlags.None);
        Expect("27456040", all, HelloExtServerFlags.None);
        Expect("", all, HelloExtServerFlags.None);
        Expect("1.0.3", HelloExtClientFeatures.None, HelloExtServerFlags.None);
        Expect("1.0.3", all & ~HelloExtClientFeatures.CrewPreparedMissionDelivery, HelloExtServerFlags.PreparedMissionReputationFence);
        Expect("1.0.3", all & ~HelloExtClientFeatures.PreparedMissionDelivery, HelloExtServerFlags.PreparedMissionReputationFence);
        Expect("1.0.3", all & ~HelloExtClientFeatures.PreparedMissionReputationFence,
            HelloExtServerFlags.CrewPreparedMissionDelivery | HelloExtServerFlags.ReleasedMissionDelivery);
    }
}
