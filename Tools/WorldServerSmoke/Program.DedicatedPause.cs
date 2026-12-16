using System.IO;
using System.Linq;
using System.Text;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedAdminTokenPause(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "pause-parity", Port = 0, AdminToken = "pause-test-only" };
        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "pause-parity"), transport, config))
        {
            void Join(uint sid)
            {
                var id = IdentityCrypto.GenerateIdentity();
                var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Operator" + sid, "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = UnityEngine.Vector3.zero;
                uint netId = AuthenticateModClient(host, transport, sid, id, "Operator" + sid, null, out bool rejected);
                Assert(!rejected && netId != 0u, "expected playing client");
            }
            void CheckState(uint sid, uint revision, WorldPauseReason reasons)
            {
                Assert(transport.Sent.Any(p => p.SessionId == sid && p.Method == DeliveryMethod.ReliableOrdered &&
                    p.Msg is PauseStateMsg state && state.Revision == revision && state.Reasons == reasons),
                    "missing reliable pause revision " + revision + " for peer " + sid);
            }
            void Toggle(string value)
            {
                SendModWireMsg(host, 71u, new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.PauseToggle,
                    Payload = Encoding.UTF8.GetBytes("token:" + config.AdminToken + "\n" + value),
                });
            }

            Join(71u);
            Assert(host.Config.AdminIds.Count == 0 && !host.IsPaused, "expected a token-only operator");
            Toggle("on");
            Assert(host.IsPaused, "server did not pause");
            CheckState(71u, 1u, WorldPauseReason.Manual);
            Join(72u);
            CheckState(72u, 1u, WorldPauseReason.Manual);
            Toggle("off");
            Assert(!host.IsPaused && host.Config.AdminIds.Count == 0, "resume must not grant identity privileges");
            CheckState(71u, 2u, WorldPauseReason.None);
            CheckState(72u, 2u, WorldPauseReason.None);
            Join(73u);
            CheckState(73u, 2u, WorldPauseReason.None);
        }
    }
}
