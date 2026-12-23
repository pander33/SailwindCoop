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
            string Command(uint sid, WorldAdminSubType subtype, string value, string token)
            {
                int before = transport.Sent.Count;
                SendModWireMsg(host, sid, new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)subtype,
                    Payload = Encoding.UTF8.GetBytes("token:" + token + "\n" + value),
                });
                var response = transport.Sent.Skip(before).Where(p => p.SessionId == sid)
                    .Select(p => p.Msg).OfType<WorldAdminEnvelopeMsg>()
                    .Single(m => m.SubType == (ushort)WorldAdminSubType.CommandResult);
                return Encoding.UTF8.GetString(response.Payload);
            }
            string Toggle(string value) => Command(71u, WorldAdminSubType.PauseToggle, value, config.AdminToken);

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
            Assert(Command(73u, WorldAdminSubType.None, "pause", "").StartsWith("Unauthorized") && !host.IsPaused &&
                Command(73u, WorldAdminSubType.PauseToggle, "true", "wrong").StartsWith("Unauthorized") && !host.IsPaused,
                "neither text nor typed form authorizes a guest of this world");
            Assert(Command(71u, WorldAdminSubType.None, " PAuSE   TRUE ", config.AdminToken) == "Paused=True" && host.IsPaused &&
                Toggle("false") == "Paused=False" && !host.IsPaused, "both operator forms use the same boolean grammar");
            Assert(Command(71u, WorldAdminSubType.None, "pause", config.AdminToken) == "Paused=True" &&
                Toggle("") == "Paused=False" && !host.IsPaused, "back-to-back unlabeled toggles read current server state");
            Assert(Toggle("toggle") == "Usage: pause [on|off]" &&
                Command(71u, WorldAdminSubType.None, "pause invalid", config.AdminToken) == "Usage: pause [on|off]" && !host.IsPaused,
                "invalid pause command must explain usage without mutating");
            Assert(Command(71u, WorldAdminSubType.None, "help", config.AdminToken).Contains("pause [on|off]"),
                "unrelated text admin commands and help retain their existing contract");
        }
    }
}
