using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEmbeddedOwnerResetProtection(string tempRoot)
    {
        var config = new ServerConfig { WorldId = "embedded-owner-reset", Port = 0, AdminToken = "fixture-token" };
        var transport = new ModApiSmokeTransport();
        var owner = IdentityCrypto.GenerateIdentity();
        var @operator = IdentityCrypto.GenerateIdentity();
        var guest = IdentityCrypto.GenerateIdentity();
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "embedded-owner-reset"), transport, config)
        { EmbeddedOwnerPlayerId = owner.PlayerId })
        {
            void Join(uint sid, ClientIdentity identity, string name)
            {
                var player = host.Database.GetOrCreatePlayer(identity.PlayerId, name, "");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = UnityEngine.Vector3.zero;
                uint netId = AuthenticateModClient(host, transport, sid, identity, name, null, out bool rejected);
                Assert(!rejected && netId != 0u, "expected playing fixture client");
            }
            string Reset(ClientIdentity target)
            {
                transport.Sent.Clear();
                SendModWireMsg(host, 82u, new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.None,
                    Payload = Encoding.UTF8.GetBytes("token:" + config.AdminToken + "\nreset-player " + target.PlayerId.ToString("N")),
                });
                var reply = transport.Sent.Last(p => p.SessionId == 82u && p.Msg is WorldAdminEnvelopeMsg msg &&
                    msg.SubType == (ushort)WorldAdminSubType.CommandResult).Msg as WorldAdminEnvelopeMsg;
                return Encoding.UTF8.GetString(reply.Payload);
            }

            Join(81u, owner, "Local owner");
            Join(82u, @operator, "Operator");
            Join(83u, guest, "Guest");
            Assert(host.PlayingCount == 3, "all fixture characters must be playing");
            ulong opBefore = host.Database.LastOperationId;
            Assert(Reset(owner).Contains("active host player"), "active local owner reset was not refused");
            Assert(host.PlayingCount == 3 && transport.Disconnects.Count == 0 &&
                host.Database.Players.ContainsKey(owner.PlayerId) && host.Database.LastOperationId == opBefore,
                "refusing owner reset must leave the session and database intact");

            Reset(guest);
            Assert(!host.Database.Players.ContainsKey(guest.PlayerId) && transport.Disconnects.Any(d => d.SessionId == 83u) &&
                !transport.Disconnects.Any(d => d.SessionId == 81u), "allowed guest reset stopped working");

            host.OnPeerDisconnected(81u, "fixture-owner-left");
            Reset(owner);
            Assert(!host.Database.Players.ContainsKey(owner.PlayerId), "offline owner can still be administratively reset");
        }
    }
}
