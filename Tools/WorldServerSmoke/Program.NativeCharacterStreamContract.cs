using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // They are independently valid formats, not two halves of one sample.
    // Keep the playable profile and staged adapter separate until a negotiated
    // stream can carry both causal witnesses on the same accepted character update.
    private static void RunNativeCharacterStreamTests(string tempRoot)
    {
        Test("Native periodic envelopes preserve only their own operation witnesses", TestNativeCharacterStreamWire);
        Test("Durable profiles refuse two independent native character streams", TestNativeCharacterStreamLayout);
        Test("Consumption-only profile accepts its periodic lane", () => TestNativeCharacterStreamIngress(tempRoot, rescue: false));
        Test("Staged rescue-only profile accepts its periodic lane", () => TestNativeCharacterStreamIngress(tempRoot, rescue: true));
    }

    private static void TestNativeCharacterStreamWire()
    {
        var both = new PlayerCharacterStateMsg
        {
            Food = 74f, Water = 65f, ReputationGeneration = 11UL,
            RecoveryEpoch = 89UL, RecoverySession = 31UL, RecoveryOperation = 52UL, RecoverySequence = 12u,
            ConsumeEpoch = 89UL, ConsumeSession = 31UL, ConsumeOperation = 53UL, ConsumeSequence = 20u,
            MushroomOperation = 53UL, MushroomRemaining = 7f,
        };
        BubbleControlEnvelopeMsg RoundTrip(BubbleControlEnvelopeMsg source)
            => (BubbleControlEnvelopeMsg)Protocol.ReadBody(source.Type, new NetDataReader(WriteBare(source)));

        var foodWire = RoundTrip(NativeConsumptionWire.EncodeSample(both));
        Assert(foodWire != null && NativeConsumptionWire.TrySample(foodWire.Payload, out var food) &&
            food.ConsumeEpoch == both.ConsumeEpoch && food.ConsumeSession == both.ConsumeSession &&
            food.ConsumeOperation == both.ConsumeOperation && food.ConsumeSequence == both.ConsumeSequence &&
            food.MushroomOperation == both.MushroomOperation && food.MushroomRemaining == both.MushroomRemaining &&
            food.ReputationGeneration == both.ReputationGeneration && food.Food == 74f &&
            food.RecoveryEpoch == 0 && food.RecoverySession == 0 && food.RecoveryOperation == 0 && food.RecoverySequence == 0,
            "the consumption producer and reader retain its private queue and drop every recovery witness");

        var rescueWire = RoundTrip(NativeRescueWire.Sample(both.RecoveryEpoch, both.RecoveryOperation, both.RecoverySequence, both));
        Assert(NativeRescueWire.TryRequest(rescueWire, out var rescue) && rescue.Kind == NativeRescueRequest.Character &&
            rescue.Epoch == both.RecoveryEpoch && rescue.AppliedOperation == both.RecoveryOperation && rescue.Sequence == both.RecoverySequence &&
            rescue.Sample is PlayerCharacterStateMsg needs && needs.ReputationGeneration == both.ReputationGeneration &&
            needs.Food == 74f && needs.ConsumeEpoch == 0 && needs.ConsumeSession == 0 && needs.ConsumeOperation == 0 &&
            needs.ConsumeSequence == 0 && needs.MushroomOperation == 0 && needs.MushroomRemaining == 0,
            "the rescue envelope retains its own causal header, not a consumption receipt or mushroom witness");
    }

    private static void TestNativeCharacterStreamLayout()
    {
        const DurableWorldFeatures rescue = DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1;
        const DurableWorldFeatures food = DurableWorldFeatures.NativeConsumptionV1;
        byte[] rescueMarker = DurableWorldLayout.Encode(rescue), foodMarker = DurableWorldLayout.Encode(food);
        Assert(DurableWorldLayout.Decode(rescueMarker) == rescue && DurableWorldLayout.Decode(foodMarker) == food,
            "each standalone feature marker is valid and round-trips");
        Assert((DedicatedWorldProfile.RequiredFeatures & (food | rescue)) == food,
            "the current playable Dedicated/Embedded profile selects consumption and never selects staged rescue");

        // Join the valid marker lines only at the would-be format boundary,
        // in canonical order, with exactly one WST8 header. No file is written.
        byte[] wrong = rescueMarker.Concat(foodMarker.Skip(DurableWorldLayout.Encode(DurableWorldFeatures.None).Length)).ToArray();
        void RefusesComposition(Action check)
        {
            try { check(); }
            catch (InvalidDataException e)
            {
                Assert(e.Message.Contains("cannot share a character stream"), "the format must reject the feature pair, not a damaged marker");
                return;
            }
            throw new Exception("the existing layout cannot host both independently stamped character streams");
        }

        RefusesComposition(() => DurableWorldLayout.Encode(rescue | food));
        RefusesComposition(() => DurableWorldLayout.Encode(DedicatedWorldProfile.RequiredFeatures | rescue));
        RefusesComposition(() => DurableWorldLayout.Decode(wrong));
    }

    private static void TestNativeCharacterStreamIngress(string tempRoot, bool rescue)
    {
        var cfg = rescue
            ? new ServerConfig { WorldId = "character-stream-rescue", Port = 0, UseRealStarterWorld = false, ShareMods = false }
            : NativeConsumeConfig("character-stream-consumption");
        string world = Path.Combine(tempRoot, cfg.WorldId);
        if (rescue)
        {
            const DurableWorldFeatures features = DurableWorldFeatures.RescueV1 | DurableWorldFeatures.RescueNativeEffectsV1;
            var db = WorldDatabase.CreateDefault(cfg.WorldId);
            db.InitializeDurableCommandWorld(features);
            using (var seed = new CheckpointWriter(world))
            {
                seed.AcquireWorldLock();
                seed.CreateFreshDurableCommandLayout(features);
                seed.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            }
            AssertLayoutRefused(() =>
            {
                using var ordinary = new WorldServerHost(world, new ModApiSmokeTransport(), cfg);
            });
        }

        var transport = new ModApiSmokeTransport(); // no socket, game scene or Steam
        using var host = new WorldServerHost(world, transport, cfg, prelockedCheckpoints: null,
            qualifyStagedRescueLayoutForTests: rescue);
        var id = IdentityCrypto.GenerateIdentity();
        var player = host.Database.GetOrCreatePlayer(id.PlayerId, "Sailor", "");
        player.SupportPos = WorldServerHost.GoldRockHandInCenter;
        const uint sid = 49u;
        uint net = AuthenticateModClient(host, transport, sid, id, player.Name, null, out bool rejected,
            gameVersion: rescue ? NativeRecoveryCatalog.CompatibleGameVersion : "1.0.4",
            coreFeatures: HelloExtClientFeatures.NativeRescueV2 | HelloExtClientFeatures.NativeConsumptionV1,
            nativeRescueGame: rescue ? NativeRecoveryCatalog.GameAssemblyDigest : "",
            nativeRescueScene: rescue ? NativeRecoveryCatalog.GameSceneDigest : "");
        Assert(!rejected && net != 0, "standard in-memory admission for the selected, independently legal world");
        var acks = transport.Sent.Where(p => p.SessionId == sid).Select(p => p.Msg).OfType<HelloExtAckMsg>().ToArray();
        Assert(acks.Length == 2 && acks.Any(a => a.Mode == 0) && acks.Any(a => a.Mode == 1) &&
            acks.All(a => a.NativeRescueV2 == rescue && a.NativeConsumptionV1 == !rescue),
            "challenge and accepted peer advertise only the world's stream, even with both client capability bits offered");

        var session = host.Sessions.ById[sid];
        Assert(session.Stage == PeerJoinStage.Playing && (session.NativeRescue != null) == rescue &&
            session.SupportsNativeConsumption == !rescue, "the route is playing with exactly one native sampler");
        var epoch = host.Database.WorldEpoch;
        BubbleControlEnvelopeMsg Snapshot(bool rescueCodec, float food, uint sequence)
        {
            var sample = ConsumeSample(epoch, sid, 0UL, sequence, food, 51f);
            return rescueCodec ? NativeRescueWire.Sample(epoch, 0UL, sequence, sample) : NativeConsumptionWire.EncodeSample(sample);
        }
        void Send(INetMessage packet, byte channel = PeerExt.InteractiveChannel)
        {
            session.LastCharStateLogicMs = -10000L; // don't let the periodic rate limit hide an ingress failure
            host.OnPacketReceived(sid, channel, DeliveryMethod.ReliableOrdered,
                packet.Type, new ArraySegment<byte>(WriteBare(packet)));
        }

        player.Food = 31f;
        long before = session.CharStatesApplied;
        Send(Snapshot(!rescue, 63f, 1u));
        Send(new PlayerCharacterStateMsg { Food = 64f });
        Send(Snapshot(rescue, 65f, 1u), PeerExt.MarketChannel);
        Assert(player.Food == 31f && session.CharStatesApplied == before,
            "the unnegotiated envelope, bare state, and an unrelated lane cannot substitute for the selected stream");
        Send(Snapshot(rescue, 74f, 1u));
        Assert(player.Food == 74f && player.Water == 51f && session.CharStatesApplied == before + 1,
            "the selected unchanged producer and real consumer apply an ordinary periodic needs sample");
        Send(Snapshot(rescue, 79f, 1u));
        Assert(player.Food == 74f && session.CharStatesApplied == before + 1,
            "the selected route still fences replay of the same sequence");
    }
}
