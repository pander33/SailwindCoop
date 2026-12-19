using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static readonly Vector3 OnsenTestPosition = new Vector3(45239.56f, 69.91f, -42042.36f);

    private static void SendNativeOnsenIntent(WorldServerHost host, uint sender, OnsenBuyIntent request, byte channel)
    {
        var msg = request.Pack();
        var w = new NetDataWriter();
        msg.Serialize(w);
        host.OnPacketReceived(sender, channel, DeliveryMethod.ReliableOrdered, msg.Type, new ArraySegment<byte>(w.CopyData()));
    }

    private static OnsenBuyReply OnsenTestReply(ModApiSmokeTransport tx, uint sid)
    {
        var reply = tx.Sent.Last(p => p.SessionId == sid && p.Msg is WorldAdminEnvelopeMsg env &&
            env.SubType == (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1);
        Assert(reply.Channel == PeerExt.MarketChannel && reply.Method == DeliveryMethod.ReliableOrdered &&
            OnsenBuyReply.TryRead((WorldAdminEnvelopeMsg)reply.Msg, out _), "typed onsen result follows the reliable wallet lane");
        OnsenBuyReply.TryRead((WorldAdminEnvelopeMsg)reply.Msg, out var decoded);
        return decoded;
    }

    private static uint JoinNativeOnsen(WorldServerHost host, ModApiSmokeTransport tx, uint sid, ClientIdentity identity)
    {
        uint net = AuthenticateModClient(host, tx, sid, identity, "Onsen tester", null, out bool rejected,
            gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeOnsenPurchaseV1,
            nativeOnsenGame: SailwindBuildProfile.Assembly104, nativeOnsenScene: NativeOnsen104.SceneDigest);
        var acks = tx.Sent.Where(p => p.SessionId == sid && p.Msg is HelloExtAckMsg).Select(p => (HelloExtAckMsg)p.Msg).ToArray();
        Assert(net != 0 && !rejected && acks.Length == 2, "native onsen challenge and authenticated ack");
        foreach (var ack in acks)
        {
            var w = new NetDataWriter();
            ack.Serialize(w);
            var decoded = (HelloExtAckMsg)Protocol.ReadBody(MsgType.HelloExtAck, new NetDataReader(w.CopyData()));
            Assert(decoded.NativeOnsenPurchaseV1 && decoded.Mode == ack.Mode, "CAP1 onsen grant survives actual wire framing");
        }
        host.SessionsByIdInternal[sid].Routing.RealPos = OnsenTestPosition;
        return net;
    }

    private static void TestNativeOnsenTransaction(string root, bool shared)
    {
        var cfg = new ServerConfig { WorldId = "atomic-native-onsen-" + shared, ShareMods = false,
            NativeOnsenPurchases = true, CrewMode = shared ? ServerConfig.CrewModeSingleCrew : ServerConfig.CrewModeSoloTeams };
        string world = Path.Combine(root, cfg.WorldId);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var late = IdentityCrypto.GenerateIdentity();
        var tx = new ModApiSmokeTransport();
        OnsenBuyIntent first = default;
        ulong paidOperation = 0;
        var host = new WorldServerHost(world, tx, cfg);
        try
        {
            var unsupported = IdentityCrypto.GenerateIdentity();
            uint denied = AuthenticateModClient(host, tx, 40, unsupported, "Old client", null, out bool rejected, gameVersion: "1.0.4");
            Assert(denied == 0 && rejected && !host.Database.Players.ContainsKey(unsupported.PlayerId),
                "legacy client is refused before it can enter and perform optimistic native spends");
            denied = AuthenticateModClient(host, tx, 41, unsupported, "Modified scene", null, out rejected,
                gameVersion: "1.0.4", coreFeatures: HelloExtClientFeatures.NativeOnsenPurchaseV1,
                nativeOnsenGame: SailwindBuildProfile.Assembly104, nativeOnsenScene: new string('0', 64));
            Assert(denied == 0 && rejected && !host.Database.Players.ContainsKey(unsupported.PlayerId),
                "the capability bit alone cannot admit an unverified scene");

            JoinNativeOnsen(host, tx, 42, a);
            JoinNativeOnsen(host, tx, 43, b);
            int[] walletA = host.Economy.ResolveActiveWallet(host.Database.Players[a.PlayerId], out var treasury);
            int[] walletB = host.Economy.ResolveActiveWallet(host.Database.Players[b.PlayerId], out _);
            Assert((treasury != null) == shared && ReferenceEquals(walletA, walletB) == shared, "fixture selected the intended wallet");
            walletA[1] = 259;
            ulong prior = host.Database.LastOperationId;
            tx.Sent.Clear();
            SendModWireMsg(host, 42, new SleepRequestMsg { RequestId = 1u, Phase = SleepPhase.Awake,
                Address = new SleepAddress { Source = SleepSource.Onsen, Path = NativeOnsen104.SitePath } });
            Assert(!host.Database.Sidecars.ContainsKey("world_onsen") && host.Database.LastOperationId == prior,
                "legacy local-unlock notification cannot open a protected door");
            var poor = new OnsenBuyIntent(Guid.NewGuid(), host.Database.WorldEpoch);
            SendNativeOnsenIntent(host, 42, poor, PeerExt.InteractiveChannel);
            Assert(!tx.Sent.Any(p => p.Msg is WorldAdminEnvelopeMsg env &&
                env.SubType == (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1), "only the market lane accepts payment intents");
            SendNativeOnsenIntent(host, 42, poor, PeerExt.MarketChannel);
            Assert(OnsenTestReply(tx, 42).Status == OnsenBuyStatus.Insufficient && walletA[1] == 259 &&
                host.Database.LastOperationId == prior, "insufficient funds leave both sides unchanged");

            walletA[0] = 900;
            walletA[1] = 600;
            if (!shared) walletB[1] = 700;
            host.WriteEmbeddedCheckpoint();
            ulong beforePurchase = host.Database.LastOperationId;
            host.SessionsByIdInternal[42].Routing.RealPos = Vector3.zero;
            SendNativeOnsenIntent(host, 42, new OnsenBuyIntent(Guid.NewGuid(), host.Database.WorldEpoch), PeerExt.MarketChannel);
            Assert(OnsenTestReply(tx, 42).Status == OnsenBuyStatus.Unavailable && walletA[1] == 600 &&
                host.Database.LastOperationId == beforePurchase, "a server-observed remote position cannot buy the entrance");
            host.SessionsByIdInternal[42].Routing.RealPos = OnsenTestPosition;

            var aSession = host.SessionsByIdInternal[42];
            aSession.NativeRescue = new NativeRescuePeer { HoldingWallet = true };
            tx.Sent.Clear();
            var inFlight = new OnsenBuyIntent(Guid.NewGuid(), host.Database.WorldEpoch);
            SendNativeOnsenIntent(host, 42, inFlight, PeerExt.MarketChannel);
            Assert(OnsenTestReply(tx, 42).Status == OnsenBuyStatus.RecoveryPending &&
                !tx.Sent.Any(p => p.Msg is WalletStateMsg || p.Msg is SleepStateMsg) &&
                !host.Database.Sidecars.ContainsKey(EconomyEngine.NativeOnsenAuditKey) &&
                host.Database.LastOperationId == beforePurchase && walletA[1] == 600,
                "a purchase cannot debit or project a wallet while native recovery holds it");
            aSession.NativeRescue.HoldingWallet = false;
            aSession.NativeRescue.WaitingForShore = true;
            SendNativeOnsenIntent(host, 42, inFlight, PeerExt.MarketChannel);
            Assert(OnsenTestReply(tx, 42).Status == OnsenBuyStatus.RecoveryPending &&
                host.Database.LastOperationId == beforePurchase, "an old position cannot buy while waiting for the recovery shore");
            aSession.NativeRescue.WaitingForShore = false;

            if (shared)
            {
                var member = host.SessionsByIdInternal[43];
                member.NativeRescue = new NativeRescuePeer { WaitingForShore = true };
                tx.Sent.Clear();
                SendNativeOnsenIntent(host, 42, inFlight, PeerExt.MarketChannel);
                Assert(OnsenTestReply(tx, 42).Status == OnsenBuyStatus.RecoveryPending &&
                    !tx.Sent.Any(p => p.Msg is WalletStateMsg || p.Msg is SleepStateMsg) &&
                    host.Database.LastOperationId == beforePurchase && walletA[1] == 600,
                    "a crew member's recovery holds the shared checkout without any debit or projection");
                member.NativeRescue = null;
            }

            first = inFlight;
            var competing = new OnsenBuyIntent(Guid.NewGuid(), host.Database.WorldEpoch);
            tx.Sent.Clear();
            SendNativeOnsenIntent(host, 42, first, PeerExt.MarketChannel);
            var paid = OnsenTestReply(tx, 42);
            Assert(paid.Status == OnsenBuyStatus.Paid && paid.Matches(first) && paid.Charged == 260 &&
                paid.Currency == 1 && paid.Operation == beforePurchase + 1, "verified scene terms persisted in one purchase");
            paidOperation = paid.Operation;
            int walletSnapshot = tx.Sent.FindIndex(p => p.SessionId == 42 && p.Msg is WalletStateMsg balance && balance.Currency[1] == 340);
            int firstAck = tx.Sent.FindIndex(p => p.SessionId == 42 && p.Msg is WorldAdminEnvelopeMsg env &&
                env.SubType == (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1);
            Assert(walletSnapshot >= 0 && walletSnapshot < firstAck, "payer receives canonical wallet before effects receipt");
            Assert(tx.Sent.Any(p => p.SessionId == 43 && p.Msg is SleepStateMsg state && state.EntranceCommitted &&
                state.Entrance.Path == NativeOnsen104.SitePath) && !tx.Sent.Any(p => p.SessionId == 43 &&
                    p.Msg is WorldAdminEnvelopeMsg env && env.SubType == (ushort)WorldAdminSubType.NativeOnsenPurchaseResultV1),
                "observer sees the opening but no private payment receipt");

            SendNativeOnsenIntent(host, 43, competing, PeerExt.MarketChannel);
            var lost = OnsenTestReply(tx, 43);
            SendNativeOnsenIntent(host, 42, first, PeerExt.MarketChannel);
            Assert(lost.Status == OnsenBuyStatus.AlreadyOpen && lost.Charged == 0 && OnsenTestReply(tx, 42).Operation == paidOperation &&
                walletA[0] == 900 && walletA[1] == 340 && walletB[1] == (shared ? 340 : 700) &&
                host.Database.LastOperationId == paidOperation, "simultaneous player intent and payer retry can neither double debit nor re-open");
        }
        finally { host.SimulateCrashDispose(); }

        tx = new ModApiSmokeTransport();
        using (var restarted = new WorldServerHost(world, tx, cfg))
        {
            JoinNativeOnsen(restarted, tx, 44, a);
            JoinNativeOnsen(restarted, tx, 45, late);
            Assert(restarted.Economy.ResolveActiveWallet(restarted.Database.Players[a.PlayerId], out _)[1] == 340 &&
                restarted.Database.Sidecars.ContainsKey(EconomyEngine.NativeOnsenAuditKey) &&
                tx.Sent.Any(p => p.SessionId == 45 && p.Msg is SleepStateMsg state && state.EntranceCommitted &&
                    state.Requester == 0 && state.Entrance.Path == NativeOnsen104.SitePath), "crash replays the debit and late join restores the public opening");
            ulong cut = restarted.Database.LastOperationId;
            SendNativeOnsenIntent(restarted, 44, first, PeerExt.MarketChannel);
            Assert(OnsenTestReply(tx, 44).Operation == paidOperation && restarted.Database.LastOperationId == cut,
                "reconnect keeps the durable original receipt, not a second payment");
        }
        using var cold = new WorldServerHost(world, new NullTransport(), cfg);
        Assert(cold.Economy.ResolveActiveWallet(cold.Database.Players[a.PlayerId], out _)[1] == 340 &&
            cold.Database.Sidecars.ContainsKey(EconomyEngine.NativeOnsenAuditKey), "checkpoint restart preserves audit and wallet");
    }

    private static void TestNativeOnsenLegacyOpening(string root)
    {
        var cfg = new ServerConfig { WorldId = "onsen-legacy-before-protection", ShareMods = false };
        string world = Path.Combine(root, cfg.WorldId);
        var a = IdentityCrypto.GenerateIdentity();
        using (var running = new WorldServerHost(world, new NullTransport(), cfg))
        {
            running.Database.GetOrCreatePlayer(a.PlayerId, "Legacy", "").Currencies[1] = 1000;
            running.WriteEmbeddedCheckpoint();
            Assert(running.Economy.RecordOnsenUnlock(a.PlayerId, NativeOnsen104.SitePath,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), "legacy door uses the historical WAL record");
            running.SimulateCrashDispose();
        }
        cfg.NativeOnsenPurchases = true;
        var tx = new ModApiSmokeTransport();
        using var ready = new WorldServerHost(world, tx, cfg);
        JoinNativeOnsen(ready, tx, 46, a);
        ulong cut = ready.Database.LastOperationId;
        SendNativeOnsenIntent(ready, 46, new OnsenBuyIntent(Guid.NewGuid(), ready.Database.WorldEpoch), PeerExt.MarketChannel);
        Assert(OnsenTestReply(tx, 46).Status == OnsenBuyStatus.AlreadyOpen &&
            ready.Database.Players[a.PlayerId].Currencies[1] == 1000 && ready.Database.LastOperationId == cut &&
            !ready.Database.Sidecars.ContainsKey(EconomyEngine.NativeOnsenAuditKey),
            "legacy opening survives as already open without inventing a historical debit or receipt");
    }

    // Temporary-world generator for cross-binary recovery verification. Stops
    // before checkpoint, leaving a required paid-onsen facts frame for replay.
    private static int MakeNativeOnsenRollbackFixture(string directory)
    {
        if (Directory.Exists(directory) || File.Exists(directory))
            throw new IOException("Choose a fresh disposable world path for the onsen rollback fixture.");
        Directory.CreateDirectory(directory);
        var cfg = new ServerConfig { WorldId = "native-onsen-rollback-cut", UseRealStarterWorld = false, WorldDirectory = ".",
            NativeOnsenPurchases = true, EnableServerPlugins = false, ShareMods = false };
        cfg.Save(Path.Combine(directory, "server.config.json"));
        var actor = Guid.Parse("e759333f-3fce-482c-91b5-c2f64813d7c5");
        using var host = new WorldServerHost(directory, new NullTransport(), cfg);
        host.Database.GetOrCreatePlayer(actor, "Fixture payer", "").Currencies[1] = 1000;
        host.WriteEmbeddedCheckpoint();
        var result = host.Economy.BuyNativeOnsen(actor, new OnsenBuyIntent(Guid.NewGuid(), host.Database.WorldEpoch),
            inReach: true, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out bool opened);
        Assert(opened && result.Status == OnsenBuyStatus.Paid, "seed a paid onsen frame for the real older binary");
        host.SimulateCrashDispose();
        return 0;
    }
}
