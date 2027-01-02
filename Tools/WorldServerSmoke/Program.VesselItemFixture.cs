using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    // Tests the real plugin endpoint and the shared native item lifecycle without shipping
    // any foreign object, art, gameplay script or runtime plugin.
    private sealed class DeckMarkerFixture : ServerPluginBase, IServerModEndpointV4
    {
        internal const string ModGuid = "examples.sailwind.deckmarker";
        internal const int Prefab = 24600;
        internal const ushort IntentId = 1;
        public override PluginMetadata Metadata => new PluginMetadata
        {
            Guid = ModGuid, Version = "1.0.0", DisplayName = "Deck Marker Fixture",
            RequestedPermissions = PluginPermission.WorldRead | PluginPermission.ItemMutate | PluginPermission.ModNetwork
        };
        internal IVesselItemFixtureService Fixtures;
        internal IItemMutationService Items;
        internal uint Marker, Revision;
        internal bool Applied;
        internal VesselItemFixtureScope Captured;

        public override void OnStart(IPluginContext context)
        {
            Items = context.Items;
            Fixtures = context.Items as IVesselItemFixtureService ??
                throw new InvalidOperationException("Vessel item fixture capability not installed.");
            context.ModNet.RegisterEndpoint(ModGuid, 1, this);
        }

        public void OnModPacket(PeerSnapshot sender, ushort messageId, byte[] payload, bool reliable)
        {
            Applied = false;
            if (!reliable || messageId != IntentId || payload.Length != 45) return;
            using var reader = new BinaryReader(new MemoryStream(payload));
            ulong epoch = reader.ReadUInt64();
            uint bubble = reader.ReadUInt32(), bubbleEpoch = reader.ReadUInt32();
            var vessel = new Guid(reader.ReadBytes(16));
            uint generation = reader.ReadUInt32();
            uint item = reader.ReadUInt32(), expected = reader.ReadUInt32();
            bool nailed = reader.ReadBoolean();
            // The provider decides what category of item its endpoint may mutate.
            if (item != Marker || !Fixtures.TryCaptureScope(sender.NetId, epoch, bubble, bubbleEpoch, vessel, generation,
                out Captured, out _)) return;
            Applied = Fixtures.TrySetNailed(Captured, item, expected, nailed, out Revision, out _);
        }
    }

    private static void TestVesselItemFixture(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "item-fixture");
        Directory.CreateDirectory(worldDir);
        File.WriteAllText(Path.Combine(worldDir, ItemCatalogService.OverrideFileName),
            @"{""schemaVersion"":1,""items"":[{""prefabIndex"":24600,""name"":""Deck Marker"",""category"":""misc"",""isContainer"":false}]}");
        var config = new ServerConfig { WorldId = "item-fixture", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        config.RequiredModGuids.Add(DeckMarkerFixture.ModGuid);
        var fixtureCap = new[] { V5Cap(DeckMarkerFixture.ModGuid) };
        var transport = new ModApiSmokeTransport();
        var primary = IdentityCrypto.GenerateIdentity();
        var observer = IdentityCrypto.GenerateIdentity();
        var record = MakeModRec(DeckMarkerFixture.ModGuid, ModRequirementPolicy.WorldCritical, prefabFp: 0x46495831);
        record.ConfigFingerprint = 0x4445434bu;
        uint marker;
        VesselItemFixtureScope lastScope;
        Guid vesselId;

        using (var host = new WorldServerHost(worldDir, transport, config))
        {
            var plugin = new DeckMarkerFixture();
            host.RegisterServerPluginV4(plugin);
            var vessel = host.Database.AddStarterVessel(10, new Vector3(10, 0, 10));
            vesselId = vessel.VesselId;
            foreach (var who in new[] { primary, observer })
            {
                var player = host.Database.GetOrCreatePlayer(who.PlayerId, "Sailor", "");
                player.SupportKind = SupportAnchorKind.Vessel;
                player.SupportVesselId = vesselId;
                player.SupportBoatIndex = vessel.BoatIndex;
                player.SupportPos = Vector3.zero;
            }
            Assert(plugin.Items.SpawnItem(DeckMarkerFixture.Prefab, ContractItemPlacementKind.VesselDeck, vesselId,
                new WorldVec3(1f, 0.1f, 2f), WorldQuat.Identity, Guid.Empty, Guid.Empty,
                out marker, out var spawnError), "spawn inert fixture: " + spawnError);
            plugin.Marker = marker;
            // Do not checkpoint here: TrySetNailed must persist the actual predecessor itself.
            // Model a live placement change which the spawn WAL did not record.
            host.Database.Items[marker].LocalPos.x = 2f;
            void OfferMarker(HelloExtMsg hello, HelloExtAckMsg _) => hello.ClientPrefabGroups = new[] {
                new ClientPrefabGroup { OwnerGuid = DeckMarkerFixture.ModGuid, PrefabIndices = new ushort[] { DeckMarkerFixture.Prefab } } };
            uint first = AuthenticateModClient(host, transport, 91, primary, "Primary", new[] { record }, out bool failed, fixtureCap,
                configureSignedHello: OfferMarker);
            Assert(!failed && first != 0, "primary admitted");
            uint second = AuthenticateModClient(host, transport, 92, observer, "Observer", new[] { record }, out failed, fixtureCap,
                configureSignedHello: OfferMarker);
            Assert(!failed && second != 0, "observer admitted");
            var bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.SimulatedBoatIndices.Contains(vessel.BoatIndex));
            uint leaderSession = bubble.LeaderNetId == first ? 91u : 92u;
            uint followerSession = leaderSession == 91 ? 92u : 91u;

            void Invoke(uint session, uint expected, bool nail, uint epoch, uint generation = 1u)
            {
                using var buffer = new MemoryStream();
                using (var writer = new BinaryWriter(buffer, System.Text.Encoding.UTF8, leaveOpen: true))
                {
                    writer.Write(host.Database.WorldEpoch);
                    writer.Write(bubble.BubbleId);
                    writer.Write(epoch);
                    writer.Write(vesselId.ToByteArray());
                    writer.Write(generation);
                    writer.Write(marker);
                    writer.Write(expected);
                    writer.Write(nail);
                }
                SendModWireMsg(host, session, new ModPacketReliableMsg
                {
                    ModId = record.ModId, MessageId = DeckMarkerFixture.IntentId, RoutingTarget = ModRoutingTarget.ToWorldServer,
                    Payload = buffer.ToArray()
                });
            }

            var item = host.Database.Items[marker];
            uint initial = item.ItemRevision;
            Invoke(followerSession, initial, true, bubble.BubbleEpoch);
            Assert(!plugin.Applied && !item.Nailed && initial == item.ItemRevision, "observer must not mutate");
            Invoke(leaderSession, initial, true, bubble.BubbleEpoch + 1);
            Assert(!plugin.Applied && initial == item.ItemRevision, "stale scope must not mutate");
            Invoke(leaderSession, initial, true, bubble.BubbleEpoch, vessel.Generation + 1);
            Assert(!plugin.Applied && initial == item.ItemRevision, "stale vessel generation must not mutate");
            transport.Sent.Clear();
            Invoke(leaderSession, initial, true, bubble.BubbleEpoch);
            Assert(plugin.Applied && item.Nailed && plugin.Revision == initial + 1, "leader fastens fixture once");
            Assert(plugin.Fixtures.TryReadNailState(plugin.Captured, marker, out var verifiedRevision, out var nailed, out _) &&
                nailed && verifiedRevision == plugin.Revision, "query the canonical item revision and fastening state");
            foreach (uint recipient in new[] { 91u, 92u })
                Assert(transport.Sent.Any(s => s.SessionId == recipient && s.Msg is SpawnObjectMsg snapshot &&
                    snapshot.InstanceId == marker && snapshot.BoatIndex == vessel.BoatIndex &&
                    snapshot.Nailed && snapshot.Revision == initial + 1), "publish scoped native snapshot to " + recipient);
            Invoke(leaderSession, initial, true, bubble.BubbleEpoch);
            Assert(!plugin.Applied && item.ItemRevision == initial + 1, "duplicate revision produces no second transition");
            Invoke(leaderSession, initial + 1, false, bubble.BubbleEpoch);
            Assert(plugin.Applied && !item.Nailed && item.ItemRevision == initial + 2, "leader releases fixture");
            Invoke(leaderSession, initial + 2, true, bubble.BubbleEpoch);
            Assert(plugin.Applied && item.Nailed && item.ItemRevision == initial + 3, "refasten fixture");
            lastScope = plugin.Captured;
            transport.Sent.Clear();
            host.OnPeerDisconnected(leaderSession, "fixture leader left");
            Assert(!plugin.Fixtures.TrySetNailed(lastScope, marker, item.ItemRevision, false, out _, out _) &&
                item.Nailed, "old leader's scope is invalid immediately after leaving");
            host.Tick(host.ClockMs + 500L);
            bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.SimulatedBoatIndices.Contains(vessel.BoatIndex));
            Assert(bubble.LeaderNetId == (followerSession == 91 ? first : second), "remaining player takes leadership");
            if (host.Handovers.HasActiveHandover(vessel.BoatIndex))
            {
                Invoke(followerSession, initial + 3, false, bubble.BubbleEpoch);
                Assert(!plugin.Applied && item.Nailed, "do not mutate before handover commit");
                var handover = transport.Sent.Where(s => s.SessionId == followerSession).Select(s => s.Msg)
                    .OfType<VesselHandoverSnapshotMsg>().Last(s => s.BoatIndex == vessel.BoatIndex);
                SendModWireMsg(host, followerSession, new VesselHandoverCommitMsg
                {
                    HandoverId = handover.HandoverId, BoatIndex = vessel.BoatIndex,
                    NewEpoch = handover.NewEpoch, EngagedAtTick = host.Database.ServerTick
                });
            }
            Invoke(followerSession, initial + 3, false, bubble.BubbleEpoch);
            Assert(plugin.Applied && !item.Nailed && item.ItemRevision == initial + 4,
                "successor can release the fixture with a fresh scope");
            Invoke(followerSession, initial + 4, true, bubble.BubbleEpoch);
            Assert(plugin.Applied && item.Nailed && item.ItemRevision == initial + 5, "successor refastens fixture");
            host.SimulateCrashDispose();
        }
        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(worldDir, out var predecessor, out var checkpointReceipts,
            out var checkpoint), "fixture predecessor is independently readable");
        WalJournal.ScanReadOnly(worldDir, checkpoint.LastOperationId, out var fixtureWal);
        Assert(fixtureWal.Count > 0, "last fixture operation is newer than its predecessor");
        void RejectDamagedBase(WorldDatabase db)
        {
            var receipts = new ReceiptCache(config.ReceiptRetentionCount, config.ReceiptRetentionHours);
            foreach (var row in checkpointReceipts) receipts.Add(row);
            var economy = new EconomyEngine(db, receipts, config.IsSingleCrewMode, readOnlyMode: true);
            var replay = WalTransactionService.CreateStandardReplayRouter(db, null, receipts, economy, null, readOnlyMode: true);
            bool rejected = false;
            try { replay.ReplayAll(fixtureWal); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected && db.LastOperationId == checkpoint.LastOperationId,
                "missing or wrong-deck predecessor cannot be silently acknowledged during replay");
        }
        var absent = predecessor.CloneSnapshot();
        absent.Items.Remove(marker);
        RejectDamagedBase(absent);
        var wrongDeck = predecessor.CloneSnapshot();
        wrongDeck.Items[marker].VesselId = Guid.NewGuid();
        RejectDamagedBase(wrongDeck);

        using (var host = new WorldServerHost(worldDir, new ModApiSmokeTransport(), config))
        {
            var plugin = new DeckMarkerFixture();
            host.RegisterServerPluginV4(plugin);
            Assert(host.ReplayedWalRecords >= 1 && host.Database.Items.TryGetValue(marker, out var saved) &&
                saved.Nailed && saved.ItemRevision == 6 && saved.VesselId == vesselId &&
                saved.LocalPos.x == 2f && saved.LocalPos.z == 2f, "restart retains the final state, stable ID and deck pose");
            Assert(!plugin.Fixtures.TrySetNailed(lastScope, marker, 6, false, out _, out _),
                "scope cannot survive process restart");
        }
    }
}
