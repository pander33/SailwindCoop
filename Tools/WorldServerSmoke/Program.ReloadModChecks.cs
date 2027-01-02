using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestReloadRetiresCheckingMods(string root)
    {
        var cfg = new ServerConfig { WorldId = "", Port = 0, ShareMods = false, ServerModVersion = "0.21.0",
            RequiredModGuids = new List<string> { HudGuid } };
        string dir = Path.Combine(root, "reload-mod-checks");
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, wire, cfg);
        string path = cfg.ResolveSavePath(dir);

        uint playing = AuthenticateModClient(host, wire, 201, IdentityCrypto.GenerateIdentity(), "Playing", null,
            out bool rejected, RadioCaps(HudGuid));
        Assert(!rejected && playing != 0, "a player is already in the world");
        host.SessionsByIdInternal[202] = new WorldClientSession { SessionId = 202, Stage = PeerJoinStage.LoadingBootstrap };

        WorldClientSession Check(uint sid)
        {
            var id = IdentityCrypto.GenerateIdentity();
            host.OnPeerConnected(sid, "localhost");
            var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, WorldId = cfg.WorldId,
                IdentityPubKey = id.PublicKey, PlayerName = "Checking" + sid };
            SendModWireMsg(host, sid, hello);
            var ack = wire.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single();
            hello.RequestedMode = 1 | HelloExtMsg.ModeFlagModCheck;
            hello.Capabilities = RadioCaps(HudGuid);
            hello.AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
                Protocol.Version, cfg.WorldId, id.PublicKey, ack.ChallengeOrAck));
            SendModWireMsg(host, sid, hello);
            var session = host.SessionsByIdInternal[sid];
            Assert(session.Stage == PeerJoinStage.CheckingMods && session.PendingAuthHello != null &&
                wire.Sent.Any(p => p.SessionId == sid && p.Msg is ModManifestMsg), "signed guest waits for a mod decision");
            return session;
        }
        bool Joined(uint sid) => wire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.AssignedNetId != 0);
        void Proceed(uint sid) => SendModWireMsg(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });

        // An unreadable file applies nothing, so the offer on the guest's screen is still correct.
        var waiting = Check(203);
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(path, "{ broken");
        string reply = host.ExecuteAdminCommand("reload-config");
        Assert(!reply.StartsWith("Reloaded", StringComparison.Ordinal) && wire.Disconnects.Count == 0 &&
            ReferenceEquals(host.SessionsByIdInternal[203], waiting) && waiting.Stage == PeerJoinStage.CheckingMods &&
            cfg.RequiredModGuids.Single() == HudGuid, "a failed configuration read keeps every connection: " + reply);
        Proceed(203);
        Assert(Joined(203), "the guest can still finish its original check");
        host.OnPeerDisconnected(203, "done");

        // Two waiting guests also prove that the loop does not enumerate the live session table.
        var stale = new[] { Check(204), Check(205) };
        File.Delete(path);
        var disk = ServerConfig.FromJson(cfg.ToJson());
        disk.RequiredModGuids = new List<string> { HudGuid, RadioGuid };
        disk.Save(path);
        reply = host.ExecuteAdminCommand("reload-config");
        Assert(reply.StartsWith("Reloaded", StringComparison.Ordinal) && cfg.RequiredModGuids.Contains(RadioGuid),
            "new requirements applied: " + reply);
        Assert(wire.Disconnects.Select(d => d.SessionId).OrderBy(i => i).SequenceEqual(new uint[] { 204, 205 }) &&
            wire.Disconnects.All(d => d.Reason == RejectReason.SessionLocked &&
                d.Detail == "Server mod requirements changed. Reconnect to check them."), "only waiting guests are told to reconnect");
        Assert(!host.SessionsByIdInternal.ContainsKey(204) && !host.SessionsByIdInternal.ContainsKey(205) &&
            stale.All(s => s.PendingAuthHello == null && s.PendingAuthPlayerId == Guid.Empty), "stale signed offers are retired");
        Assert(host.SessionsByIdInternal[201].Stage == PeerJoinStage.Playing && host.SessionsByIdInternal[201].NetId == playing &&
            host.SessionsByIdInternal[202].Stage == PeerJoinStage.LoadingBootstrap, "playing and loading peers remain");
        int sent = wire.Sent.Count;
        Proceed(204);
        Proceed(205);
        Assert(!Joined(204) && !Joined(205) && wire.Sent.Count == sent && wire.Disconnects.Count == 2,
            "a late Proceed has no session to admit");
    }
}
