using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Embedded discovery and the actual WorldServer dispatch path, without Unity, UDP or file transfer.
    private static void TestModManifestParity(string tempRoot)
    {
        const string visible = "com.test.harbour";
        const string hidden = "com.test.personal";
        string plugins = Path.Combine(tempRoot, "manifest-plugins");
        Directory.CreateDirectory(plugins);
        LoadedPlugin Plugin(string guid, string name)
        {
            string path = Path.Combine(plugins, name + ".dll");
            File.WriteAllText(path, "inert comparison fixture " + name);
            return new LoadedPlugin { Guid = guid, Name = name, Version = "1.0", Location = path };
        }

        var loaded = new List<LoadedPlugin> { Plugin(visible, "Harbour"), Plugin(hidden, "Personal") };
        var cfg = new ServerConfig
        {
            WorldId = "metadata-only-world", WorldName = "Harbour Bay", Port = 0,
            UseRealStarterWorld = false, PinFirstClientMods = false,
            RequiredModGuids = new List<string> { visible },
        };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), wire, cfg,
            prelockedCheckpoints: null, deferModSharingScan: true);
        host.ModSharing.ConfigureExplicitHostPlugins(plugins, () => loaded, () => new[] { hidden },
            () => false, () => new List<ModSetting>
            {
                new ModSetting { Guid = visible, Section = "Weather", Key = "Storms", Value = "True" },
            });

        bool Joined(uint sid) => wire.Sent.Any(p => p.SessionId == sid &&
            p.Msg is HelloExtAckMsg ack && ack.Mode != 0 && ack.AssignedNetId != 0);
        ModManifestMsg Check(uint sid)
        {
            var id = IdentityCrypto.GenerateIdentity();
            host.OnPeerConnected(sid, "localhost");
            var hello = new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version, WorldId = cfg.WorldId, RequestedMode = 0,
                IdentityPubKey = id.PublicKey, PlayerName = "Guest" + sid,
            };
            SendModWireMsg(host, sid, hello);
            var challenge = (HelloExtAckMsg)wire.Sent.Single(p => p.SessionId == sid && p.Msg is HelloExtAckMsg).Msg;
            hello.RequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck);
            hello.AuthSignature = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(
                Protocol.Version, cfg.WorldId, id.PublicKey, challenge.ChallengeOrAck));
            SendModWireMsg(host, sid, hello);
            Assert(!Joined(sid), "Final admission must wait for the manifest decision");
            var packet = wire.Sent.Single(p => p.SessionId == sid && p.Msg is ModManifestMsg);
            var bytes = new NetDataWriter();
            packet.Msg.Serialize(bytes);
            var manifest = (ModManifestMsg)Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(bytes.CopyData()));
            Assert(!manifest.FilesOffered && manifest.Mods.Single().Plugins.Single().Guid == visible,
                "Metadata-only host must honor personal exclusions and advertise no files");
            Assert(manifest.Settings.Any(s => s.Guid == DedicatedManifestMeta.MetaGuid && s.Value == cfg.WorldName) &&
                   manifest.Settings.Any(s => s.Guid == visible && s.Key == "Storms" && s.Value == "True"),
                "Host name and simulation metadata should survive the wire round trip");
            return manifest;
        }

        var required = Check(1);
        Assert(ExtractDedicatedBlockingProblem(required).Contains(visible),
            "Required mod mismatch must be visible to the guest");
        SendModWireMsg(host, 1, new ModSyncResultMsg { Decision = ModSyncDecision.Abort, Missing = 1 });
        Assert(!Joined(1) && wire.Disconnects.Any(d => d.SessionId == 1), "Abort should end the pending join");

        cfg.RequiredModGuids.Clear();
        host.ExecuteAdminCommand("reload-config");
        var optional = Check(2);
        Assert(string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(optional)), "Optional mismatch is not a blocker");
        SendModWireMsg(host, 2, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, Missing = 1 });
        Assert(Joined(2), "Proceed should finish an optional metadata-only join");
    }
}
