using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private static uint AdmitOwnedWorldMod(WorldServerHost host, ModApiSmokeTransport transport, uint sid,
        ClientIdentity identity, ModRegistrationRecord mod, byte extraMode = 0, ModCapabilityEntry[] capabilities = null, string game = "1.0.5")
    {
        void FinishScopedJoin()
        {
            var stage = host.Sessions.ById[sid].Stage;
            if (stage == PeerJoinStage.WaitingSpawnChoice)
            {
                var choices = transport.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<SpawnOptionsMsg>().Single();
                var choice = choices.Options.First(x => x.Kind == 0);
                SendModWireMsg(host, sid, new SpawnSelectMsg
                    { OptionId = choice.OptionId, Kind = choice.Kind, Region = choice.Region, VesselId = choice.VesselId });
            }
            BubbleControlEnvelopeMsg Received(ScopedAuthorityOp op) => transport.Sent.Where(x => x.SessionId == sid)
                .Select(x => x.Msg).OfType<BubbleControlEnvelopeMsg>().Single(x => x.SubType == (ushort)op);
            Assert(ScopedAuthorityWire.TryKey(Received(ScopedAuthorityOp.JoinBegin), out var join) &&
                join.Session == sid && join.WorldEpoch == host.Database.WorldEpoch, "Expected the server's real baseline cut.");
            ScopedSceneReady(host, join);
            var barriers = transport.Sent.Where(x => x.SessionId == sid && x.Msg is CatchUpBarrierMsg).ToArray();
            var spawn = transport.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<SpawnGrantMsg>().Single();
            Assert(ScopedAuthorityWire.TryFence(Received(ScopedAuthorityOp.JoinFence), out var fence) && fence.Key.Equals(join) &&
                barriers.Length == 3 && barriers.All(x => x.Channel == ((CatchUpBarrierMsg)x.Msg).ChannelIndex &&
                    ((CatchUpBarrierMsg)x.Msg).SubscriptionId == join.Subscription) &&
                fence.MatchesSpawn(spawn.BubbleId, spawn.BubbleEpoch, spawn.CatchUpBarrierSeq),
                "The received grant and typed fence agree with all three barrier lanes.");
            ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
            Assert(Received(ScopedAuthorityOp.LiveGranted) != null, "The ordinary join publishes a live grant.");
        }
        var net = AuthenticateModClient(host, transport, sid, identity, "World Pack owner", new[] { mod }, out var refused,
            capabilities, extraMode: extraMode, gameVersion: game, nativeDomains: NativeDomainContract.All, coreFeatures: ScopedTestFeatures |
                HelloExtClientFeatures.NativeConsumptionV1 | HelloExtClientFeatures.AtomicNativeWaterV1 |
                HelloExtClientFeatures.ExactMoneyOffers | HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
            configureSignedHello: (hello, challenge) =>
            {
                hello.DeckCharts = true;
                hello.CompleteNativeConsumption = true;
                hello.NativeWaterReceiptV3 = challenge.HasCurrentNativeWaterContract;
                hello.SupportsInteractiveSpawn = true;
            }, finishScopedBootstrap: FinishScopedJoin);
        Assert(net != 0 && !refused && host.Sessions.ById[sid].Stage == PeerJoinStage.Playing &&
            (V5Ack(transport,sid).EffectiveModApis.Single(x => x.ModId == mod.ModId).NegotiatedFlags & Wire.NegotiatedFlag) != 0,
            "The real owner is admitted for the installed recipe: " +
            string.Join("; ", transport.Disconnects.Select(x => x.Detail)));
        return net;
    }

    private static string TransferOwnedModWorld(string root, string source, string worldId, string fingerprint, string key)
    {
        string dest;
        Guid delivery;
        using (var area = StoppedWorldPackDeliveryArea.CreateUnder(root))
        {
            dest = Path.Combine(area.DirectoryPath, Guid.Parse(worldId).ToString("N"));
            using var prepare = StoppedWorldPackPreparation.CreateVerifiedStage(source, area.CreateEmptyStage(), dest,
                StoppedWorldPackPreparation.TargetShell.Dedicated, fingerprint, key);
            delivery = prepare.DeliverFenced(area, prepare.Preview);
        }
        using (var retire = StoppedWorldPackRetirement.Prepare(source, dest, delivery, fingerprint, key))
            retire.Retire(retire.Preview);
        using (var activate = StoppedWorldPackActivation.Prepare(source, dest, delivery, fingerprint, key))
            activate.Activate(activate.Preview);
        M5StageRefuses(() => M5OrdinaryStartup(source), "retired for transfer");
        return dest;
    }

    private static Wire.Reply ExchangeWorldOperation(WorldServerHost host, ModApiSmokeTransport transport, uint sid,
        uint net, uint modId, Wire.Request request)
    {
        int before = transport.Sent.Count;
        SendModWireMsg(host, sid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToWorldServer,
            PeerNetId = net, BubbleEpoch = request.BubbleEpoch, ModId = modId, MessageId = Wire.RequestId, Payload = Wire.Encode(request) });
        var packet = transport.Sent.Skip(before).Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<ModPacketReliableMsg>()
            .Single(x => x.ModId == modId && x.MessageId == Wire.ResponseId);
        if (!Wire.TryRead(packet.Payload, out Wire.Reply r) || r.Id != request.Id || r.Attempt != request.Attempt)
            throw new InvalidDataException("Expected a correlated world operation reply.");
        return r;
    }

    // Run the two normal shell opens and the physical stopped-world transfer. Only the packet
    // carrier and the installed mod recipe are fixtures; no session stage or receipt is injected.
    private static void TestModWorldOperationWorldPack(string parent)
    {
        string root = Path.Combine(parent, "m57");
        Directory.CreateDirectory(root);
        string key = M4LocalOwner(root, out Guid owner);
        var identity = IdentityCrypto.ReadExistingKeyFile(key);
        var choice = EmbeddedOwnedWorld.SelectNew(Path.Combine(root, "worlds"), key);
        string source = choice.WorldDirectory;
        string worldId = choice.WorldId;
        Guid id = Guid.NewGuid();
        var mod = MakeModRec(V5Guid, ModRequirementPolicy.ClientOptional);
        mod.Flags |= Wire.RegistrationFlag | ModScopeWire.ScopeAwareRegistration;

        Wire.Request Recipe(Guid operation) => new Wire.Request
        {
            Id = operation, ChargeRegion = 0, ChargeAmount = 17,
            Created = new[] { new Wire.Spawn { PrefabIndex = 82, Pos = new Vector3(1, 0, 2), Rot = Quaternion.identity, Amount = 1 } },
            States = new[] { new Wire.State { CreatedIndex = 0, Write = new ModStateWriteOp
                { Scope = ModStateScope.Item, KeyId = 6, WritePolicy = ModWritePolicy.ScopeAuthorityOnly, Value = new byte[] { 9 } } } }
        };
        var proposed = Recipe(id);
        var intent = Wire.IntentHash(proposed);
        uint created = 0;

        Wire.Reply Send(WorldServerHost host, ModApiSmokeTransport transport, uint sid, uint net, Wire.Request request)
        {
            var r = ExchangeWorldOperation(host, transport, sid, net, mod.ModId, request);
            if (r.Id != id ||
                !r.Durable || !r.Intent.SequenceEqual(intent) || r.Status != OperationReceiptStatus.Applied || r.Created.Length != 1)
                throw new InvalidDataException("Expected the original durable mod receipt: " + r?.Status + " " + r?.Error);
            return r;
        }
        void CheckWorld(WorldServerHost host)
        {
            var wallet = host.Economy.ResolveActiveWallet(host.Database.Players[owner], out _);
            Assert(wallet[0] == 83 && host.Database.Items.TryGetValue(created, out var item) &&
                item.PrefabIndex == 82 && item.Amount == 1 && item.Placement == ItemPlacementKind.WorldShore &&
                host.ModApi.TryGetItem(created, mod.ModId, 6, out var state, out _) && state.SequenceEqual(new byte[] { 9 }),
                "World Pack preserves one debit, the canonical item ID and its mod-owned state.");
        }
        try
        {
            var transport = new ModApiSmokeTransport();
            using (var seed = PlayableWorldStartup.PrepareEmbedded(source, PlayableWorldSelection.ForOwnedWorld(choice)).Open(transport))
            using (seed.Economy.RegisterModWorldRecipe(mod.ModId, mod.SchemaVersion, c => Recipe(c.RequestId)))
            {
                uint net = AdmitOwnedWorldMod(seed, transport, 40, identity, mod);
                var player = seed.Database.Players[owner];
                seed.Economy.ResolveActiveWallet(player, out _)[0] = 100;
                seed.StepClustering(500000L, forceRun: true);
                proposed.BubbleEpoch = seed.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(net)).BubbleEpoch;
                created = Send(seed, transport, 40, net, proposed).Created.Single();
                CheckWorld(seed);
                Assert(seed.TryFinalizeShutdown(out var error), "Could not checkpoint the Embedded source: " + error);
            }
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(source, out var snapshot, out _, out var current) &&
                (current.RequiredDurableFeatures & DurableWorldFeatures.ModWorldOperationsV1) != 0 &&
                ModWorldOperationHistory.Find(snapshot, owner, mod.ModId, id, intent)?.Created?.Single() == created,
                "An actual closed checkpoint and durable private receipt exist before delivery.");
            string dest = TransferOwnedModWorld(root, source, worldId, current.DurableFingerprint(), key);
            var targetTransport = new ModApiSmokeTransport();
            using var target = M5OrdinaryStartup(dest).Open(targetTransport);
            Assert(target.Database.WorldId == worldId && target.Database.WorldEpoch == snapshot.WorldEpoch,
                "The activated destination is the same world and epoch.");
            using var provider = target.Economy.RegisterModWorldRecipe(mod.ModId, mod.SchemaVersion, c => Recipe(c.RequestId));
            uint targetNet = AdmitOwnedWorldMod(target, targetTransport, 41, identity, mod);
            CheckWorld(target);
            ulong cut = target.Database.LastOperationId;
            var recovered = Send(target, targetTransport, 41, targetNet, new Wire.Request { Id = id, StatusOnly = true });
            Assert(recovered.Created.Single() == created && target.Database.LastOperationId == cut,
                "The read-only status query returns the same output ID without a new WAL write.");
            CheckWorld(target);
            Assert(target.TryFinalizeShutdown(out var targetError), "Could not stop the Dedicated destination: " + targetError);
        }
        finally { Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length); }
    }
}
