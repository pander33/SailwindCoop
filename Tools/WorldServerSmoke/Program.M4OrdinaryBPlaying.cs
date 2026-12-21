using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Stock server control only: no Unity observation transfer, private
    // membership, carrier activation or actual scene/transport is under test.
    private const uint M4PlayA = 51, M4PlayB = 52, M4PlayBReturn = 53;

    private static int RunM4OrdinaryBPlayingOnly()
    {
        const string prefix = "sailwind-m4-ordinary-b-playing-";
        var root = Directory.CreateTempSubdirectory(prefix);
        try
        {
            RunM4OrdinaryBPlayingTests(root.FullName);
            Console.WriteLine("M4 ordinary B playing: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        finally
        {
            if (root.Exists && root.Name.StartsWith(prefix, StringComparison.Ordinal) &&
                string.Equals(root.Parent?.FullName, Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal) &&
                (root.Attributes & FileAttributes.ReparsePoint) == 0)
                root.Delete(recursive: true);
        }
    }

    private static void RunM4OrdinaryBPlayingTests(string parent)
    {
        Test("M4 stock guest enters the same catalog and fenced world as the already-playing A",
            () => TestM4OrdinaryBPlaying(parent, reconnect: false));
        Test("M4 stock guest reconnects through a fresh cut and keeps its persisted profile beside the same A",
            () => TestM4OrdinaryBPlaying(parent, reconnect: true));
    }

    private static void TestM4OrdinaryBPlaying(string parent, bool reconnect)
    {
        string path = Path.Combine(parent, reconnect ? "m4-b-reconnect" : "m4-b-playing");
        string worldId = Guid.NewGuid().ToString("N");
        string world = Path.Combine(path, "world");
        string plugins = Path.Combine(path, "plugins");
        Directory.CreateDirectory(plugins);
        const string modId = "com.test.sailwindcoop.m4-ordinary-playing";
        const string modVersion = "1.0.0";
        string inert = Path.Combine(plugins, "FixtureM4Playing.dll");
        File.WriteAllText(inert, "Inert M4 comparison fixture; never loaded.");
        byte[] fileHash = SHA256.HashData(File.ReadAllBytes(inert));

        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        string aKey = IdentityCrypto.ToHex(a.PublicKey), bKey = IdentityCrypto.ToHex(b.PublicKey);
        try
        {
            var seed = WorldDatabase.CreateDefault(worldId);
            seed.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            void Seed(ClientIdentity identity, string name, int reputation)
            {
                var player = seed.GetOrCreatePlayer(identity.PlayerId, name, "npc:auto|scoped");
                player.SupportKind = SupportAnchorKind.Shore;
                player.SupportPos = Vector3.zero;
                player.HasCompletedInitialSpawn = true;
                player.Reputation[0] = reputation;
            }
            Seed(a, "Synthetic A", 17);
            Seed(b, "Synthetic B", 38);
            using (var writer = new CheckpointWriter(world))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(seed.RequiredDurableFeatures);
                writer.EnsureTemplate();
                writer.WriteAdminBaseline(seed.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }

            var config = new ServerConfig { WorldId = worldId, Port = 0, MaxClients = 2,
                ShareMods = false, RequireScopedAuthorityV1 = true, PauseWhenEmpty = false };
            config.WhitelistIds.Add(aKey);
            config.WhitelistIds.Add(bKey);
            var transport = new M4PlayingCaptureTransport();
            var wire = transport.Wire;

            using (var host = new WorldServerHost(world, transport, config,
                prelockedCheckpoints: null, standardStandaloneWorlds: true))
            {
                host.ModSharing.ConfigureExplicitHostPlugins(plugins,
                    () => new List<LoadedPlugin> { new LoadedPlugin
                        { Guid = modId, Version = modVersion, Name = "M4 ordinary playing", Location = inert } },
                    () => Array.Empty<string>(), () => false, () => new List<ModSetting>());

                Assert(a.PlayerId != b.PlayerId &&
                    host.Database.Players.Count == 2 && host.Database.Players[a.PlayerId].Reputation[0] == 17 &&
                    host.Database.Players[b.PlayerId].Reputation[0] == 38,
                    "stock host loaded both distinct actors from the saved checkpoint");
                byte[] catalog = null;

                bool IsPublished(WorldClientSession peer, Guid actor, ScopedJoinKey key) =>
                    host.Sessions.TryGetBySessionId(key.Session, out var current) && ReferenceEquals(current, peer) &&
                    current.PlayerId == actor && current.NetId != 0 && current.ScopedJoin.Equals(key) &&
                    host.Sessions.OnlineByPlayerId.TryGetValue(actor, out uint online) && online == key.Session &&
                    host.Sessions.TryGetByNetId(current.NetId, out var routed) && ReferenceEquals(routed, peer) &&
                    current.Stage == PeerJoinStage.Playing && current.Routing.IsPlaying && current.ScopedGrantSent &&
                    ScopedAuthorityWire.TryFence(ScopedSent(wire, key.Session, ScopedAuthorityOp.LiveGranted).Single(),
                        out var granted) && granted.Key.Equals(key);

                (WorldClientSession Peer, ScopedJoinKey Join) Join(
                    uint sid, ClientIdentity identity, string name, string publicKey, Action checkA = null)
                {
                    int prior = host.PlayingCount;
                    checkA?.Invoke();
                    host.OnPeerConnected(sid, "127.0.0.1:" + (25000 + sid));

                    // Use the ordinary serialized Hello, signed challenge and mod offer.
                    T ReadPacket<T>(T msg) where T : class, INetMessage
                    {
                        var reader = new NetDataReader(Protocol.Write(msg).CopyData());
                        var read = Protocol.ReadBody((MsgType)reader.GetByte(), reader) as T;
                        Assert(read != null && reader.AvailableBytes == 0, "the stock server packet decodes completely");
                        return read;
                    }
                    CapturingTransport.CapturedPacket[] ReadSent() =>
                        wire.Sent.Where(p => p.SessionId == sid).ToArray();
                    T Single<T>() where T : class, INetMessage =>
                        ReadPacket(ReadSent().Select(p => p.Msg).OfType<T>().Single());

                    ScopedSend(host, sid, new HelloExtMsg
                        { ProtocolVersion = Protocol.Version, WorldId = worldId, PlayerName = name,
                            IdentityPubKey = identity.PublicKey });
                    var challenge = Single<HelloExtAckMsg>();
                    Assert(challenge.Mode == 0 && challenge.SessionId == sid && challenge.WorldId == worldId &&
                        challenge.ChallengeOrAck?.Length == 32 && challenge.AssignedNetId == 0,
                        "server provides the exact new unassigned session challenge");
                    ScopedSend(host, sid, new HelloExtMsg
                    {
                        ProtocolVersion = Protocol.Version, RequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
                        WorldId = challenge.WorldId, PlayerName = name, Avatar = "npc:auto|scoped",
                        IdentityPubKey = identity.PublicKey,
                        AuthSignature = IdentityCrypto.Sign(identity.PrivateKey,
                            IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, challenge.WorldId,
                                identity.PublicKey, challenge.ChallengeOrAck)),
                        CachedTemplateSha256 = host.Checkpoints.TemplateSha256, GameBuild = "1.0.5",
                        NativeDomains = NativeDomainContract.All, DeckCharts = true, CompleteNativeConsumption = true,
                        NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract, SupportsInteractiveSpawn = true,
                        CoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                            HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                            HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
                    });

                    var peer = host.Sessions.ById[sid];
                    var offered = ReadSent().Single(p => p.Msg is ModManifestMsg);
                    var manifest = ReadPacket((ModManifestMsg)offered.Msg);
                    var mod = manifest.Mods.Single();
                    byte[] encoded = Protocol.Write(manifest).CopyData();
                    catalog ??= encoded;
                    Assert(offered.Channel == PeerExt.InteractiveChannel && offered.Method == DeliveryMethod.ReliableOrdered &&
                        !manifest.FilesOffered && mod.Plugins.Single().Guid == modId && mod.Plugins.Single().Version == modVersion &&
                        mod.Files.Single().Hash.SequenceEqual(fileHash) && encoded.SequenceEqual(catalog),
                        "each client independently compares the same stock inert catalog before Proceed");
                    Assert(peer.Stage == PeerJoinStage.CheckingMods && peer.PendingAuthPlayerId == identity.PlayerId &&
                        peer.PendingAuthPubKeyHex == publicKey && peer.PlayerId == Guid.Empty && peer.NetId == 0 &&
                        !host.Sessions.OnlineByPlayerId.ContainsKey(identity.PlayerId) &&
                        !ReadSent().Any(p => p.Msg is JoinBootstrapBeginMsg || p.Msg is SpawnGrantMsg) &&
                        host.PlayingCount == prior, "stock comparison does not expose a live actor");
                    checkA?.Invoke();

                    ScopedSend(host, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                    var accepted = ReadPacket(ReadSent().Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(h => h.Mode != 0));
                    Assert(accepted.SessionId == sid && accepted.PlayerId == identity.PlayerId &&
                        accepted.AssignedNetId != 0 && accepted.AssignedNetId == peer.NetId &&
                        !peer.Routing.IsPlaying && host.PlayingCount == prior, "accepted Hello is not Playing");
                    ScopedSend(host, sid, new TemplateRequestMsg
                        { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });

                    var start = Single<JoinBootstrapBeginMsg>();
                    var end = Single<JoinBootstrapEndMsg>();
                    Assert(ScopedAuthorityWire.TryKey(ReadPacket(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single()), out var key) &&
                        key.Session == sid && key.WorldEpoch == host.Database.WorldEpoch && key.Equals(peer.ScopedJoin) &&
                        start.SessionId == sid && start.BaselineTick == key.Tick && start.ChunkCount > 0 &&
                        end.Ok && end.SessionId == sid && end.BaselineTick == key.Tick &&
                        !ReadSent().Any(p => p.Msg is SpawnOptionsMsg) && peer.Stage == PeerJoinStage.LoadingBootstrap &&
                        !peer.Routing.IsPlaying && ScopedSent(wire, sid, ScopedAuthorityOp.LiveGranted).Length == 0,
                        "the persisted actor receives its actual baseline and awaits scene readiness");
                    checkA?.Invoke();

                    var bootstrap = ReadSent().Where(p => p.Msg is JoinBootstrapChunkMsg).ToArray();
                    Assert(start.RawBytes > 0 && start.RawBytes <= 4 * 1024 * 1024 &&
                        start.TotalBytes > 0 && start.TotalBytes <= start.RawBytes &&
                        bootstrap.Length == start.ChunkCount, "bounded complete fixture payload");
                    using (var packed = new MemoryStream(start.TotalBytes))
                    {
                        for (int i = 0; i < bootstrap.Length; i++)
                        {
                            var packet = bootstrap[i];
                            var chunk = ReadPacket((JoinBootstrapChunkMsg)packet.Msg);
                            Assert(packet.Channel == PeerExt.BulkStateChannel && packet.Method == DeliveryMethod.ReliableOrdered &&
                                chunk.SessionId == sid && chunk.ChunkIndex == i && chunk.Data.Length > 0 &&
                                chunk.Data.Length <= start.TotalBytes - packed.Length,
                                "each actual ordered chunk belongs to the current session");
                            packed.Write(chunk.Data, 0, chunk.Data.Length);
                        }
                        Assert(packed.Length == start.TotalBytes, "all stock bootstrap bytes were received");
                        byte[] raw = start.RawBytes == start.TotalBytes ? packed.ToArray() :
                            SaveCompression.Unpack(packed.ToArray(), start.RawBytes);
                        Assert(raw != null && raw.Length == start.RawBytes && Crc32.Compute(raw) == start.PayloadCrc32,
                            "the client-facing payload agrees with the real bootstrap checksum");
                        var decoded = JoinBootstrapCodec.Decode(raw);
                        Assert(decoded.WorldId == worldId && decoded.WorldEpoch == key.WorldEpoch &&
                            decoded.BaselineTick == key.Tick && decoded.Player.PlayerId == identity.PlayerId &&
                            decoded.Player.Reputation[0] == (identity.PlayerId == a.PlayerId ? 17 : 38),
                            "the ordinary baseline carries exactly this persisted actor and server cut");
                    }

                    ScopedSceneReady(host, key); // Only this fixture reports that its managed baseline is ready.
                    var fence = ScopedFence(wire, key);
                    var applied = new ScopedJoinBarrierLatch();
                    foreach (var packet in ReadSent().Where(p => p.Msg is CatchUpBarrierMsg))
                    {
                        var marker = ReadPacket((CatchUpBarrierMsg)packet.Msg);
                        Assert(packet.Method == DeliveryMethod.ReliableOrdered &&
                            applied.Record(packet.Channel, marker.SubscriptionId, marker.ChannelIndex, marker.Seq),
                            "the managed fake client consumes each actual reliable lane marker");
                    }
                    Assert(applied.IsComplete(fence) && peer.Stage == PeerJoinStage.WaitingCatchUpAck &&
                        !peer.ScopedGrantSent && !peer.Routing.IsPlaying && host.PlayingCount == prior &&
                        !host.MatchesEmbeddedOwnerSession(identity.PlayerId, publicKey, worldId, peer.NetId, key),
                        "all received prefixes still require the ordinary applied cut");
                    checkA?.Invoke();
                    ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));

                    Assert(IsPublished(peer, identity.PlayerId, key) && host.PlayingCount == prior + 1 &&
                        host.MatchesEmbeddedOwnerSession(identity.PlayerId, publicKey, worldId, peer.NetId, key) &&
                        !host.Identity.IsAdmin(identity.PlayerId, publicKey) &&
                        ScopedSent(wire, sid, ScopedAuthorityOp.Resnapshot).Length == 0,
                        "the original handler grants exactly this published member, with no administrator rights");
                    return (peer, key);
                }

                var first = Join(M4PlayA, a, "Synthetic A", aKey);
                uint fixedNetA = first.Peer.NetId;
                void CheckA() => Assert(IsPublished(first.Peer, a.PlayerId, first.Join) &&
                    first.Peer.NetId == fixedNetA && host.Database.Players[a.PlayerId].Reputation[0] == 17,
                    "the same published A remains while B advances");
                var joined = Join(M4PlayB, b, "Synthetic B", bKey, CheckA);
                CheckA();
                Assert(!host.MatchesEmbeddedOwnerSession(a.PlayerId, bKey, worldId, fixedNetA, first.Join) &&
                    !host.MatchesEmbeddedOwnerSession(a.PlayerId, aKey, worldId, fixedNetA, joined.Join) &&
                    !host.MatchesEmbeddedOwnerSession(a.PlayerId, aKey, worldId, joined.Peer.NetId, first.Join),
                    "a guest key, join or avatar cannot be substituted into the owner session");
                Assert(host.ConnectedPeerCount == 2 && host.PlayingCount == 2 &&
                    joined.Join.Run == first.Join.Run && joined.Join.WorldEpoch == first.Join.WorldEpoch &&
                    joined.Peer.NetId != fixedNetA && host.Database.Players[b.PlayerId].Reputation[0] == 38,
                    "A and B are distinct live actors in the same WorldServer world");

                if (reconnect)
                {
                    uint retiredNet = joined.Peer.NetId;
                    host.OnPeerDisconnected(M4PlayB, "managed fixture disconnect");
                    CheckA();
                    Assert(host.ConnectedPeerCount == 1 && host.PlayingCount == 1 &&
                        !host.Sessions.ById.ContainsKey(M4PlayB) && !host.Sessions.ByNetId.ContainsKey(retiredNet) &&
                        !host.Sessions.OnlineByPlayerId.ContainsKey(b.PlayerId) && !host.Database.Players[b.PlayerId].IsOnline,
                        "ordinary disconnect retires the actor route without dropping its saved profile or A");
                    var returned = Join(M4PlayBReturn, b, "Synthetic B", bKey, CheckA);
                    CheckA();
                    Assert(!host.MatchesEmbeddedOwnerSession(b.PlayerId, bKey, worldId, retiredNet, joined.Join),
                        "the disconnected route never becomes current again");
                    Assert(!ReferenceEquals(joined.Peer, returned.Peer) && returned.Peer.NetId != retiredNet &&
                        returned.Join.Run == joined.Join.Run && returned.Join.WorldEpoch == joined.Join.WorldEpoch &&
                        returned.Join.Session == M4PlayBReturn && !returned.Join.Equals(joined.Join) &&
                        !host.Sessions.ById.ContainsKey(M4PlayB) && !host.Sessions.ByNetId.ContainsKey(retiredNet) &&
                        host.ConnectedPeerCount == 2 && host.PlayingCount == 2 && host.Database.Players.Count == 2 &&
                        host.Database.Players[b.PlayerId].Reputation[0] == 38,
                        "fresh B session and fence resume the exact saved actor without reviving its former route");
                }
            }

            Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out var saved, out _, out _) &&
                saved.WorldId == worldId && saved.Players.Count == 2 && saved.Players[a.PlayerId].Reputation[0] == 17 &&
                saved.Players[b.PlayerId].Reputation[0] == 38, "both saved profiles reopen intact");
        }
        finally
        {
            Array.Clear(a.PrivateKey, 0, a.PrivateKey.Length);
            Array.Clear(b.PrivateKey, 0, b.PrivateKey.Length);
        }
    }

    // Only three sequential session IDs and at most two actual peers, with a
    // bounded capture. There is no network listener or transport pump.
    private sealed class M4PlayingCaptureTransport : IWorldServerTransport
    {
        internal readonly CapturingTransport Wire = new CapturingTransport();

        private void Check(uint peer) =>
            Assert((peer == M4PlayA || peer == M4PlayB || peer == M4PlayBReturn) && Wire.Sent.Count < 4096,
                "stock managed fixture queue stays bounded");

        public void SendToPeer(uint peer, byte channel, DeliveryMethod method, INetMessage message)
        { Check(peer); Wire.SendToPeer(peer, channel, method, message); }

        public void SendRawEnvelope(uint peer, byte channel, DeliveryMethod method, uint bubble, uint epoch,
            uint sender, MsgType inner, ArraySegment<byte> payload)
        { Check(peer); Wire.SendRawEnvelope(peer, channel, method, bubble, epoch, sender, inner, payload); }

        public void SendRawDirect(uint peer, byte channel, DeliveryMethod method, MsgType type, ArraySegment<byte> payload)
        { Check(peer); Wire.SendRawDirect(peer, channel, method, type, payload); }

        public void DisconnectPeer(uint peer, RejectReason reason, string detail) =>
            throw new InvalidOperationException("Unexpected ordinary test-peer refusal at " + peer + ": " + reason + " / " + detail);
    }
}
