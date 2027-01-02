using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using UnityEngine;

namespace ProtocolSmoke
{
    internal static partial class Program
    {
        private static byte[] WriteAndVerifyRoundTrip(INetMessage msg, MsgType expectedType, List<string> failures, string label, out INetMessage decoded)
        {
            decoded = null;
            byte[] encoded = Protocol.Write(msg).CopyData();
            if (encoded.Length < 1 || (MsgType)encoded[0] != expectedType)
            {
                failures.Add(label + ": unexpected MsgType byte " + (encoded.Length > 0 ? encoded[0].ToString() : "empty"));
                return encoded;
            }
            var reader = new NetDataReader(encoded, 1, encoded.Length);
            decoded = Protocol.ReadBody(expectedType, reader);
            if (decoded == null)
            {
                failures.Add(label + ": ReadBody returned null");
                return encoded;
            }
            if (reader.AvailableBytes != 0)
                failures.Add(label + ": reader left " + reader.AvailableBytes + " trailing bytes");
            byte[] reencoded = Protocol.Write(decoded).CopyData();
            if (!encoded.SequenceEqual(reencoded))
                failures.Add(label + ": re-encoded bytes differ (" + encoded.Length + " vs " + reencoded.Length + ")");
            return encoded;
        }

        private static void TestTicket163CartAndAckWire(List<string> failures)
        {
            void Assert(bool cond, string msg) { if (!cond) failures.Add("Ticket163CartAndAckWire: " + msg); }

            // 1. ItemStateMsg with non-zero correlation and CargoPort; no private Guid field on the wire.
            Assert(!typeof(ItemStateMsg).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(f => f.FieldType == typeof(Guid)),
                "ItemStateMsg must not add a private Guid field to the wire");
            Assert(typeof(SpawnObjectMsg).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Where(f => f.FieldType == typeof(Guid))
                .Select(f => f.Name)
                .SequenceEqual(new[] { "FreightId" }),
                "SpawnObjectMsg must not add any private cart owner Guid field to the wire");
            Assert(!typeof(CarrierPlacementMsg).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(f => f.FieldType == typeof(Guid)),
                "CarrierPlacementMsg must not add a private Guid field to the wire");

            var itemState = new ItemStateMsg
            {
                Index = 4, InstanceId = 1042, PrefabIndex = 29, Tick = 5500L, PoseTick = 5490L,
                Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                Pos = new Vector3(12.5f, 3.25f, -44.5f), Rot = Quaternion.identity, Vel = new Vector3(0.5f, 0f, -0.25f),
                HolderNetId = 0u, CrateId = 0, Amount = 3f, Health = 85f, Sold = true, Nailed = false,
                Revision = 17u, Requester = 7u, RequestId = 91u, InventorySlot = -1, CargoPort = 3,
            };
            byte[] itemBytes = WriteAndVerifyRoundTrip(itemState, MsgType.ItemState, failures, "ItemStateMsg(cart+ack)", out var decItemObj);
            var decItem = decItemObj as ItemStateMsg;
            Assert(decItem != null && decItem.Requester == 7u && decItem.RequestId == 91u &&
                decItem.CargoPort == 3 && decItem.Revision == 17u && decItem.InstanceId == 1042 &&
                itemBytes.Length > 1, "ItemStateMsg cart/ack round-trip mismatch");

            // 2. Nested SpawnObjectMsg inside a crate/cart with AuthorRequester/AuthorRequestId.
            var nestedSpawn = new SpawnObjectMsg
            {
                AuthorRequester = 9u, AuthorRequestId = 33u, IsBaselineItem = false, FarLod = false,
                Kind = 1, InstanceId = 2048, PrefabIndex = 55,
                Frame = CoordFrame.World, BoatIndex = ushort.MaxValue,
                Pos = new Vector3(1f, 2f, 3f), Rot = Quaternion.identity,
                HolderNetId = 0u, CrateId = 1042, Amount = 2f, Health = 100f, Sold = true, Nailed = false,
                Revision = 4u, InventorySlot = -1, CargoPort = -1,
            };
            WriteAndVerifyRoundTrip(nestedSpawn, MsgType.SpawnObject, failures, "SpawnObjectMsg(nested)", out var decSpawnObj);
            var decSpawn = decSpawnObj as SpawnObjectMsg;
            Assert(decSpawn != null && decSpawn.CrateId == 1042 && decSpawn.AuthorRequester == 9u && decSpawn.AuthorRequestId == 33u,
                "nested SpawnObjectMsg round-trip mismatch");

            // 3. CarrierPlacementMsg wrapping a paid cart item spawn.
            var carrier = new CarrierPlacementMsg
            {
                WorldEpoch = 77UL,
                ActorNetId = 5u,
                Item = nestedSpawn,
            };
            WriteAndVerifyRoundTrip(carrier, MsgType.CarrierPlacement, failures, "CarrierPlacementMsg", out var decCarrierObj);
            var decCarrier = decCarrierObj as CarrierPlacementMsg;
            Assert(decCarrier != null && decCarrier.WorldEpoch == 77UL && decCarrier.ActorNetId == 5u &&
                decCarrier.Item != null && decCarrier.Item.InstanceId == 2048 && decCarrier.Item.CrateId == 1042,
                "CarrierPlacementMsg round-trip mismatch");

            // 4. DespawnObjectMsg exact 7-byte wire layout ([21][Kind:1][InstanceId:4][WalletTrade:1]).
            var despawn = new DespawnObjectMsg { Kind = 1, InstanceId = 2048, WalletTrade = true };
            byte[] despawnBytes = WriteAndVerifyRoundTrip(despawn, MsgType.DespawnObject, failures, "DespawnObjectMsg", out var decDespawnObj);
            var decDespawn = decDespawnObj as DespawnObjectMsg;
            Assert(despawnBytes.Length == 7 && decDespawn != null && decDespawn.Kind == 1 &&
                decDespawn.InstanceId == 2048 && decDespawn.WalletTrade,
                "DespawnObjectMsg exact wire layout mismatch");

            // 5. VesselLifecycleStateMsg with deck item manifest ID.
            var vesselId = new Guid("11111111-2222-3333-4444-555555555555");
            var vesselLifecycle = new VesselLifecycleStateMsg
            {
                Kind = VesselLifecycleStateMsg.KindSpawnedPurchasedClone,
                PoseEpoch = 4u,
                Succeeded = true,
                ErrorReason = "",
                BoatIndex = 1005,
                VesselId = vesselId,
                RealPos = new Vector3(100f, 0f, -200f),
                Rot = Quaternion.identity,
                Manifest = new VesselManifestDto
                {
                    VesselId = vesselId,
                    BoatIndex = 1005,
                    PrefabIndex = 10,
                    RealPos = new Vector3(100f, 0f, -200f),
                    Rot = Quaternion.identity,
                    Generation = 2u,
                    DeckItems = new[]
                    {
                        new ItemManifestDto
                        {
                            ItemId = 9001u, PrefabIndex = 29, ItemRevision = 3u,
                            LocalPos = new Vector3(0f, 1f, 0f), LocalRot = Quaternion.identity,
                            Health = 100f, Amount = 1f,
                        },
                    },
                },
            };
            WriteAndVerifyRoundTrip(vesselLifecycle, MsgType.VesselLifecycleState, failures, "VesselLifecycleStateMsg(deck)", out var decLifeObj);
            var decLife = decLifeObj as VesselLifecycleStateMsg;
            Assert(decLife != null && decLife.Manifest != null && decLife.Manifest.DeckItems != null &&
                decLife.Manifest.DeckItems.Length == 1 && decLife.Manifest.DeckItems[0].ItemId == 9001u &&
                decLife.BoatIndex == 1005,
                "VesselLifecycleStateMsg deck manifest round-trip mismatch");
        }

        private static void TestTicket163CatalogWire(List<string> failures)
        {
            void Assert(bool cond, string msg) { if (!cond) failures.Add("Ticket163CatalogWire: " + msg); }

            // Local confirmed-non-item decisions must never be serialized into HelloExt or ModManifest.
            Assert(!typeof(HelloExtMsg).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(f => f.Name.IndexOf("NonItem", StringComparison.OrdinalIgnoreCase) >= 0),
                "HelloExtMsg must not carry local non-item confirmation state");
            Assert(!typeof(ModManifestMsg).GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                .Any(f => f.Name.IndexOf("NonItem", StringComparison.OrdinalIgnoreCase) >= 0),
                "ModManifestMsg must not carry local non-item confirmation state");

            // 1. Mode-0 probe omits prefab inventory trailer.
            var mode0 = new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                WorldId = "probe-world",
                PlayerName = "Probe",
                RequestedMode = 0,
            };
            WriteAndVerifyRoundTrip(mode0, MsgType.HelloExt, failures, "HelloExt(mode0)", out var decMode0Obj);
            var decMode0 = decMode0Obj as HelloExtMsg;
            Assert(decMode0 != null && decMode0.RequestedMode == 0 &&
                (decMode0.ClientPrefabGroups == null || decMode0.ClientPrefabGroups.Length == 0),
                "mode-0 HelloExt probe changed");

            // 2. Authenticated HelloExt with absent prefab group vs valid non-empty prefab group.
            var authNoGroup = new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                WorldId = "w1",
                PlayerName = "Alice",
                RequestedMode = 1,
                IdentityPubKey = Enumerable.Repeat((byte)0x11, 32).ToArray(),
                AuthSignature = Enumerable.Repeat((byte)0x22, 64).ToArray(),
                Capabilities = new[] { new ModCapabilityEntry { Guid = "com.test.hud", Version = "1.0.0" } },
                ClientPrefabGroups = Array.Empty<ClientPrefabGroup>(),
            };
            WriteAndVerifyRoundTrip(authNoGroup, MsgType.HelloExt, failures, "HelloExt(auth-no-group)", out var decNoGroupObj);
            var decNoGroup = decNoGroupObj as HelloExtMsg;
            Assert(decNoGroup != null && decNoGroup.ClientPrefabGroups != null && decNoGroup.ClientPrefabGroups.Length == 0,
                "authenticated HelloExt without groups failed round-trip");

            var authWithGroup = new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                WorldId = "w1",
                PlayerName = "Alice",
                RequestedMode = 1,
                IdentityPubKey = Enumerable.Repeat((byte)0x11, 32).ToArray(),
                AuthSignature = Enumerable.Repeat((byte)0x22, 64).ToArray(),
                Capabilities = new[] { new ModCapabilityEntry { Guid = "com.test.crate", Version = "2.1.0" } },
                ClientPrefabGroups = new[]
                {
                    new ClientPrefabGroup { OwnerGuid = "com.test.crate", PrefabIndices = new ushort[] { 501, 502 } },
                },
            };
            WriteAndVerifyRoundTrip(authWithGroup, MsgType.HelloExt, failures, "HelloExt(auth-with-group)", out var decWithGroupObj);
            var decWithGroup = decWithGroupObj as HelloExtMsg;
            Assert(decWithGroup != null && decWithGroup.ClientPrefabGroups != null &&
                decWithGroup.ClientPrefabGroups.Length == 1 &&
                decWithGroup.ClientPrefabGroups[0].OwnerGuid == "com.test.crate" &&
                decWithGroup.ClientPrefabGroups[0].PrefabIndices.SequenceEqual(new ushort[] { 501, 502 }),
                "authenticated HelloExt with valid prefab group failed round-trip");

            // 3. Explicit empty ClientPrefabGroup must fail serialization.
            bool rejectedEmptyGroup = false;
            try
            {
                var badGroup = new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    WorldId = "w1",
                    PlayerName = "Alice",
                    RequestedMode = 1,
                    ClientPrefabGroups = new[]
                    {
                        new ClientPrefabGroup { OwnerGuid = "com.test.empty", PrefabIndices = Array.Empty<ushort>() },
                    },
                };
                Protocol.Write(badGroup);
            }
            catch { rejectedEmptyGroup = true; }
            Assert(rejectedEmptyGroup, "explicit empty ClientPrefabGroup must be refused on write");

            // 4. ModManifestMsg unchanged wire format.
            var manifest = new ModManifestMsg
            {
                FilesOffered = true,
                Mods = new[]
                {
                    new ModEntry
                    {
                        Folder = "TestMod",
                        Complete = true,
                        Plugins = new[] { new ModPlugin { Guid = "com.test.mod", Name = "TestMod", Version = "1.0.0" } },
                        Files = new[] { new ModListFile { Path = "TestMod.dll", Size = 4096, Hash = Enumerable.Repeat((byte)0xAB, 32).ToArray() } },
                    },
                },
                Settings = new[]
                {
                    new ModSetting { Guid = "com.test.mod", Section = "General", Key = "Enabled", Value = "true" },
                },
            };
            WriteAndVerifyRoundTrip(manifest, MsgType.ModManifest, failures, "ModManifestMsg", out var decManifestObj);
            var decManifest = decManifestObj as ModManifestMsg;
            Assert(decManifest != null && decManifest.FilesOffered && decManifest.Mods.Length == 1 &&
                decManifest.Mods[0].Files[0].Size == 4096,
                "ModManifestMsg round-trip mismatch");
        }

        private static void TestTicket163WriterAndWaveWire(List<string> failures)
        {
            void Assert(bool cond, string msg) { if (!cond) failures.Add("Ticket163WriterAndWaveWire: " + msg); }

            // 1. BubbleAssignMsg AnchorTransfers with 0 and non-zero T.
            var assign = new BubbleAssignMsg
            {
                BubbleId = 3u, BubbleEpoch = 11u, LeaderNetId = 2u, Reason = BubbleAssignReason.Merge,
                MemberNetIds = new uint[] { 2u, 4u },
                SimulatedBoatIndices = Array.Empty<ushort>(),
                SlavedBoatIndices = new ushort[] { 10, 1001 },
                PendingHandoverBoatIndices = Array.Empty<ushort>(),
                FencedBoatIndices = new ushort[] { 10 },
                AnchorTransfers = new uint[] { 0u, 77u },
            };
            WriteAndVerifyRoundTrip(assign, MsgType.BubbleAssign, failures, "BubbleAssign(AnchorTransfers 0,T)", out var decAssignObj);
            var decAssign = decAssignObj as BubbleAssignMsg;
            Assert(decAssign != null && decAssign.AnchorTransfers.SequenceEqual(new uint[] { 0u, 77u }),
                "BubbleAssign AnchorTransfers (0 and T) failed round-trip");

            // 2. DeckFenceState via existing BubbleControlEnvelope codec.
            foreach (uint transfer in new uint[] { 0u, 77u })
            {
                var env = DeckFenceWire.EncodeFenceState(new DeckFenceStateFrame(3u, 11u, 1001, 5u, false, transfer));
                WriteAndVerifyRoundTrip(env, MsgType.BubbleControlEnvelope, failures, "DeckFenceState(T=" + transfer + ")", out var decEnvObj);
                Assert(DeckFenceWire.TryReadFenceState(decEnvObj as BubbleControlEnvelopeMsg, out var frame) &&
                    frame.BubbleId == 3u && frame.BubbleEpoch == 11u && frame.BoatIndex == 1001 &&
                    frame.Generation == 5u && !frame.Fenced && frame.AuthorityTransfer == transfer,
                    "DeckFenceState T=" + transfer + " round-trip mismatch");
            }

            // 3. AnchorRequestMsg and AnchorStateMsg with correlation & AuthorityTransfer.
            var anchorReq = new AnchorRequestMsg
            {
                BoatIndex = 1001, LayoutHash = 0x12345678u, Generation = 5u, RequestId = 88u,
                Tick = 9000L, Held = true, Frame = CoordFrame.Boat,
                Pos = new Vector3(0.5f, 1.25f, -2.5f), Rot = Quaternion.identity, Vel = Vector3.zero, RopeLength = 0.4f,
            };
            WriteAndVerifyRoundTrip(anchorReq, MsgType.AnchorRequest, failures, "AnchorRequestMsg", out var decReqObj);
            var decReq = decReqObj as AnchorRequestMsg;
            Assert(decReq != null && decReq.RequestId == 88u && decReq.Generation == 5u && decReq.Held,
                "AnchorRequestMsg round-trip mismatch");

            var anchorState = new AnchorStateMsg
            {
                BoatIndex = 1001, LayoutHash = 0x12345678u, Generation = 5u, Tick = 9010L,
                Frame = CoordFrame.Boat, Pos = new Vector3(0.5f, 1.25f, -2.5f), Rot = Quaternion.identity, Vel = Vector3.zero,
                Set = false, CanPull = true, HolderNetId = 4u, RopeLength = 0.4f,
                Revision = 12u, RequesterNetId = 4u, RequestId = 88u, AuthorityTransfer = 77u, Resistance = 1.5f,
            };
            WriteAndVerifyRoundTrip(anchorState, MsgType.AnchorState, failures, "AnchorStateMsg", out var decStateObj);
            var decState = decStateObj as AnchorStateMsg;
            Assert(decState != null && decState.RequesterNetId == 4u && decState.RequestId == 88u &&
                decState.AuthorityTransfer == 77u && decState.Revision == 12u && decState.Resistance == 1.5f,
                "AnchorStateMsg round-trip mismatch");

            // 4. WavePhasesMsg with BaseId/Tick/source/3 sets and BulkStateChannel routing.
            Assert(PeerExt.ChannelFor(MsgType.WavePhases) == PeerExt.BulkStateChannel,
                "WavePhases must remain on BulkStateChannel");
            var waveBase = NewWavePhasesFixture(6);
            WriteAndVerifyRoundTrip(waveBase, MsgType.WavePhases, failures, "WavePhasesMsg", out var decWaveObj);
            var decWave = decWaveObj as WavePhasesMsg;
            Assert(decWave != null && decWave.BaseId == 4u && decWave.ServerTick == 8000L &&
                decWave.SourceBubble == 1u && decWave.SourceEpoch == 2u && decWave.SourceLeader == 3u &&
                decWave.Sets.Length == 3 && decWave.Sets[0].Length == 6,
                "WavePhasesMsg fields mismatch");

            // 5. EnvStateMsg (reusable pooled instance — compare immediately after reading).
            var envMsg = new EnvStateMsg
            {
                Tick = 8250L, GlobalTime = 1234.5f, LocalTime = 11.5f, Timescale = 1f, Day = 9,
                Wind = new Vector3(4f, 0f, -3f), BaseWind = new Vector3(3f, 0f, -2f), WindRot = Quaternion.identity,
                HasWaves = true, WavesRot = Quaternion.identity, WavesInertia = 15f, WavesMagnitude = 0.8f,
                HasCrest = true, CrestOceanTime = 500.25f, CrestCurrentMult = 0.25f, CrestWavesUp = 1,
                CrestTargetInertiaAngle = 120f, CrestWindWavesWeight = 0.5f, HostTimeScale = 1f,
                PauseRevision = 0u, CrestDistanceToLand = 600f, CrestEyesClosed = false,
                CrestSourceBubble = 1u, CrestSourceEpoch = 2u, CrestSourceLeader = 3u, CrestBaseId = 4u,
                CrestActiveMask = 7, CrestInertia0Weight = 1.5f, CrestInertia1Weight = 3.2f,
                CrestWindDirection = 0f, CrestInertia0Direction = -120f, CrestInertia1Direction = -125f,
            };
            byte[] envRaw = Protocol.Write(envMsg).CopyData();
            var envReader = new NetDataReader(envRaw, 1, envRaw.Length);
            var decEnv = Protocol.ReadBody(MsgType.EnvState, envReader) as EnvStateMsg;
            Assert(decEnv != null && envReader.AvailableBytes == 0 &&
                decEnv.Tick == 8250L && decEnv.HasCrest && decEnv.CrestBaseId == 4u &&
                decEnv.CrestSourceBubble == 1u && decEnv.CrestSourceEpoch == 2u && decEnv.CrestSourceLeader == 3u &&
                decEnv.CrestInertia0Weight == 1.5f && decEnv.CrestInertia1Weight == 3.2f &&
                envRaw.SequenceEqual(Protocol.Write(decEnv).CopyData()),
                "EnvStateMsg immediate round-trip mismatch");
        }

        private static void TestTicket163EconomyWire(List<string> failures)
        {
            void Assert(bool cond, string msg) { if (!cond) failures.Add("Ticket163EconomyWire: " + msg); }

            // 1. Protocol version and exact MsgType numbers remain intact (164 due to sibling FramedDeflate bump; no ticket changes).
            Assert(Protocol.Version == 164, "Protocol.Version expected 164, got " + Protocol.Version);
            Assert((byte)MsgType.SpawnObject == 20 && (byte)MsgType.DespawnObject == 21 &&
                (byte)MsgType.EnvState == 32 && (byte)MsgType.AnchorState == 34 &&
                (byte)MsgType.ItemState == 59 && (byte)MsgType.WavePhases == 81 &&
                (byte)MsgType.AnchorRequest == 88 && (byte)MsgType.ModManifest == 107 &&
                (byte)MsgType.CarrierPlacement == 180 && (byte)MsgType.HelloExt == 200 &&
                (byte)MsgType.BubbleAssign == 212 && (byte)MsgType.ModPacketReliable == 223 &&
                (byte)MsgType.VesselLifecycleState == 242 && (byte)MsgType.BubbleControlEnvelope == 254 &&
                (byte)MsgType.WorldAdminEnvelope == 255,
                "core MsgType numbering drifted");

            // 2. Channels for SwapLure reliable lane and Market order lane.
            Assert(PeerExt.ChannelFor(MsgType.ItemState) == PeerExt.InteractiveChannel &&
                PeerExt.ChannelFor(MsgType.ModPacketReliable) == PeerExt.InteractiveChannel &&
                PeerExt.ChannelFor(MsgType.OperationReceipt) == PeerExt.MarketChannel,
                "SwapLure InteractiveChannel or MarketChannel routing drifted");

            // 3. ShipyardOrderWire quote/confirm/refusal wrappers over WorldAdminEnvelope.
            var orderId = new Guid("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
            var ticketId = new Guid("12345678-1234-5678-1234-567812345678");
            foreach (var step in new[] { ShipyardOrderStep.Quote, ShipyardOrderStep.Confirm, ShipyardOrderStep.Status })
            {
                Guid expectedTicket = step == ShipyardOrderStep.Quote ? Guid.Empty : ticketId;
                var packed = ShipyardOrderWire.Pack(new ShipyardOrderWire.Order
                {
                    Step = step, Epoch = 99UL, Id = orderId, Ticket = expectedTicket,
                    Boat = 10, Generation = 3u, Repair = true, Colors = new[] { 1, -1, 5, 0, 2 },
                });
                WriteAndVerifyRoundTrip(packed, MsgType.WorldAdminEnvelope, failures, "ShipyardOrder(" + step + ")", out var decOrdObj);
                Assert(ShipyardOrderWire.TryOrder(decOrdObj as WorldAdminEnvelopeMsg, out var ord) &&
                    ord.Step == step && ord.Epoch == 99UL && ord.Id == orderId && ord.Ticket == expectedTicket &&
                    ord.Boat == 10 && ord.Generation == 3u && ord.Repair &&
                    ord.Colors.SequenceEqual(new[] { 1, -1, 5, 0, 2 }),
                    "ShipyardOrderWire " + step + " round-trip mismatch");
            }
            foreach (var result in new[] { ShipyardOrderResult.Quote, ShipyardOrderResult.Refused, ShipyardOrderResult.Committed, ShipyardOrderResult.Projection })
            {
                bool hasOp = result == ShipyardOrderResult.Committed || result == ShipyardOrderResult.Projection;
                bool isProjection = result == ShipyardOrderResult.Projection;
                var packed = ShipyardOrderWire.Pack(new ShipyardOrderWire.Reply
                {
                    Result = result, Epoch = 99UL, Op = hasOp ? 123UL : 0UL,
                    Id = isProjection ? Guid.Empty : orderId,
                    Ticket = isProjection ? Guid.Empty : ticketId,
                    Boat = 10, Generation = 3u, Currency = 1, Cost = 160, Repair = true,
                    Colors = new[] { 1, -1, 5, 0, 2 }, Notice = result == ShipyardOrderResult.Refused ? "Unavailable" : "",
                });
                WriteAndVerifyRoundTrip(packed, MsgType.WorldAdminEnvelope, failures, "ShipyardReply(" + result + ")", out var decRepObj);
                Assert(ShipyardOrderWire.TryReply(decRepObj as WorldAdminEnvelopeMsg, out var rep) &&
                    rep.Result == result && rep.Epoch == 99UL && rep.Boat == 10 && rep.Cost == 160,
                    "ShipyardOrderWire reply " + result + " round-trip mismatch");
            }

            // 4. SwapLureWire QueryId, RequestId, StatusId, ProjectionId over ModPacketReliable.
            var swapReq = new SwapLureWire.Request(orderId, 99UL, 500u, 6u, 501u, 3u, 1u);
            byte[] reqPayload = swapReq.Encode();
            Assert(reqPayload.Length == 44 && SwapLureWire.TryRead(reqPayload, out SwapLureWire.Request decSwapReq) &&
                decSwapReq.Id == orderId && decSwapReq.Epoch == 99UL && decSwapReq.Rod == 500u &&
                decSwapReq.RodRevision == 6u && decSwapReq.Incoming == 501u &&
                decSwapReq.IncomingRevision == 3u && decSwapReq.SlotRevision == 1u,
                "SwapLureWire.Request codec mismatch");

            var proj = new SwapLureWire.Projection(99UL, 500u, 7u, 2u, 803, 0.75f, 1f, 1f);
            byte[] projPayload = proj.Encode();
            Assert(projPayload.Length == 36 && SwapLureWire.TryRead(projPayload, out SwapLureWire.Projection decProj) &&
                decProj.Epoch == 99UL && decProj.Rod == 500u && decProj.SlotRevision == 2u &&
                decProj.RodRevision == 7u && decProj.LurePrefab == 803 && decProj.Health == 0.75f && decProj.Amount == 1f,
                "SwapLureWire.Projection codec mismatch");

            var swapOps = new[]
            {
                new KeyValuePair<ushort, byte[]>(SwapLureWire.QueryId, BitConverter.GetBytes(500u)),
                new KeyValuePair<ushort, byte[]>(SwapLureWire.RequestId, reqPayload),
                new KeyValuePair<ushort, byte[]>(SwapLureWire.StatusId, reqPayload),
                new KeyValuePair<ushort, byte[]>(SwapLureWire.ProjectionId, projPayload),
            };
            for (int i = 0; i < swapOps.Length; i++)
            {
                ushort op = swapOps[i].Key;
                byte[] body = swapOps[i].Value;
                var pkt = new ModPacketReliableMsg
                {
                    RoutingTarget = ModRoutingTarget.ToWorldServer,
                    ModId = SwapLureWire.ModId,
                    MessageId = op,
                    PeerNetId = 2u,
                    BubbleEpoch = 11u,
                    Payload = SwapLureWire.WrapIngress(3u, 11u, body),
                };
                WriteAndVerifyRoundTrip(pkt, MsgType.ModPacketReliable, failures, "SwapLure(0x" + op.ToString("X4") + ")", out var decPktObj);
                var decPkt = decPktObj as ModPacketReliableMsg;
                Assert(decPkt != null && decPkt.MessageId == op &&
                    SwapLureWire.TryUnwrapIngress(decPkt.Payload, 3u, 11u, body.Length, out var unwrapped) &&
                    unwrapped.SequenceEqual(body),
                    "SwapLure ModPacketReliable 0x" + op.ToString("X4") + " round-trip mismatch");
            }
        }
    }
}
