using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Server;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private sealed class ModApiSmokeTransport : IWorldServerTransport
    {
        public struct SentPacket
        {
            public uint SessionId;
            public byte Channel;
            public DeliveryMethod Method;
            public INetMessage Msg;
        }

        public struct DisconnectedPeer
        {
            public uint SessionId;
            public RejectReason Reason;
            public string Detail;
        }

        public readonly List<SentPacket> Sent = new List<SentPacket>();
        public readonly List<DisconnectedPeer> Disconnects = new List<DisconnectedPeer>();

        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg)
        {
            Sent.Add(new SentPacket { SessionId = peerSessionId, Channel = channel, Method = method, Msg = msg });
        }

        public void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload)
        {
            Sent.Add(new SentPacket
            {
                SessionId = peerSessionId,
                Channel = channel,
                Method = method,
                Msg = new RelayStampedEnvelopeMsg
                {
                    BubbleId = bubbleId,
                    BubbleEpoch = bubbleEpoch,
                    TrueSenderNetId = senderNetId,
                    InnerMsgType = innerType,
                    InnerPayload = innerPayload.Array != null ? innerPayload.ToArray() : Array.Empty<byte>(),
                },
            });
        }

        public void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload)
        {
            byte[] buf = payload.Array ?? Array.Empty<byte>();
            var r = new NetDataReader(buf, payload.Offset, payload.Offset + payload.Count);
            INetMessage parsed = Protocol.ReadBody(msgType, r);
            Sent.Add(new SentPacket { SessionId = peerSessionId, Channel = channel, Method = method, Msg = parsed });
        }

        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail)
        {
            Disconnects.Add(new DisconnectedPeer { SessionId = peerSessionId, Reason = reason, Detail = detail ?? "" });
        }
    }

    // These high-level fixture helpers emulate successive captures. Tests of ordering
    // and wraparound inject the exact packet via OnPacketReceived instead.
    private static int _fixturePoseSequence;
    private static void StampFixturePose(INetMessage msg)
    {
        if (msg is PlayerStateMsg pose && pose.PoseSequence == 0)
            pose.PoseSequence = unchecked((uint)System.Threading.Interlocked.Increment(ref _fixturePoseSequence));
    }

    private static void SendModWireMsg(WorldServerHost host, uint sid, INetMessage msg)
    {
        StampFixturePose(msg);
        var w = new NetDataWriter();
        msg.Serialize(w);
        byte[] b = w.CopyData();
        host.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg.Type, new ArraySegment<byte>(b, 0, b.Length));
    }

    private static uint AuthenticateModClient(
        WorldServerHost host,
        ModApiSmokeTransport transport,
        uint sid,
        ClientIdentity id,
        string name,
        ModRegistrationRecord[] clientModApis,
        out bool rejected,
        ModCapabilityEntry[] capabilities = null, byte extraMode = 0, string gameVersion = "",
        string cargoAssembly = "", string cargoSettings = "", HelloExtClientFeatures coreFeatures = HelloExtClientFeatures.None,
        string carrierGame = "", string carrierEo = "", string carrierSettings = "", Action beforeCatchUpAck = null,
        string nativeRescueGame = "", string nativeRescueScene = "", string nativeOnsenGame = "", string nativeOnsenScene = "", string nativeCaulkCatalog = "",
        NativeDomainContract nativeDomains = NativeDomainContract.None, Action<HelloExtMsg, HelloExtAckMsg> configureSignedHello = null,
        Action finishScopedBootstrap = null)
    {
        host.OnPeerConnected(sid, "203.0.113." + sid + ":5000");
        SendModWireMsg(host, sid, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 0,
            WorldId = host.Config.WorldId,
            PlayerName = name,
            IdentityPubKey = id.PublicKey,
        });
        var ack0 = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
        Assert(ack0 != null, "Expected Mode 0 HelloExtAck for " + name);
        byte[] sig = IdentityCrypto.Sign(id.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, host.Config.WorldId, id.PublicKey, ack0.ChallengeOrAck));

        var signedHello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = (byte)(1 | extraMode),
            CoreFeatures = coreFeatures,
            CarrierGameAssembly = carrierGame, CarrierEoAssembly = carrierEo, CarrierEoSettings = carrierSettings,
            NativeRescueGameAssembly = nativeRescueGame, NativeRescueSceneDigest = nativeRescueScene,
            NativeOnsenGameAssembly = nativeOnsenGame, NativeOnsenSceneDigest = nativeOnsenScene,
            NativeCaulkCatalogDigest = nativeCaulkCatalog, NativeDomains = nativeDomains,
            WorldId = host.Config.WorldId,
            PlayerName = name,
            GameBuild = gameVersion,
            CargoProviderAssembly = cargoAssembly,
            CargoProviderSettings = cargoSettings,
            IdentityPubKey = id.PublicKey,
            AuthSignature = sig,
            CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            Capabilities = NativeContentAdmission.OfferCatalog(capabilities,clientModApis,ack0.EffectiveModFeatures),
            ClientModApis = clientModApis ?? Array.Empty<ModRegistrationRecord>(),
        };
        configureSignedHello?.Invoke(signedHello, ack0);
        SendModWireMsg(host, sid, signedHello);

        rejected = transport.Disconnects.Any(d => d.SessionId == sid);
        var rej = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is RejectMsg).Msg as RejectMsg;
        if (rej != null || rejected)
        {
            rejected = true;
            return 0u;
        }

        var ack1 = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
        Assert(ack1 != null && ack1.AssignedNetId != 0u, "Expected Mode 1 HelloExtAck with AssignedNetId for " + name);

        SendModWireMsg(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        if (finishScopedBootstrap != null)
        {
            finishScopedBootstrap();
            return ack1.AssignedNetId;
        }
        SendModWireMsg(host, sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
        var barrier = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
        Assert(barrier != null, "Expected CatchUpBarrier for " + name);
        beforeCatchUpAck?.Invoke();
        SendModWireMsg(host, sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
        return ack1.AssignedNetId;
    }

    private static ModRegistrationRecord MakeModRec(
        string guid,
        ModRequirementPolicy policy,
        ushort schema = 1,
        uint prefabFp = 0u,
        string version = "1.0.0")
    {
        return new ModRegistrationRecord
        {
            ModGuid = guid,
            DisplayName = guid,
            ModVersion = version,
            ModId = ModIdHasher.ComputeModId(guid),
            SchemaVersion = schema,
            Requirement = policy,
            PrefabFingerprint = prefabFp,
            Flags = 1u | NativeContentAdmission.CatalogAware, // current client with an explicit author fingerprint
        };
    }

    private static void TestModApiHandshakeAndSmc3Pinning(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "modapi-smc3");
        var cfgNoPinSym = new ServerConfig
        {
            WorldId = "modapi-smc3-world",
            WorldName = "ModApiPinWorld",
            PinFirstClientMods = false,
            Port = 0,
        };

        var wcMod = MakeModRec("com.smoke.worldcrit", ModRequirementPolicy.WorldCritical, schema: 2, prefabFp: 12345u);
        var symMod = MakeModRec("com.smoke.symmetric", ModRequirementPolicy.SessionSymmetric, schema: 1);
        var optMod = MakeModRec("com.smoke.optional", ModRequirementPolicy.ClientOptional, schema: 1);

        var id1 = IdentityCrypto.GenerateIdentity();
        var id2 = IdentityCrypto.GenerateIdentity();
        var id3 = IdentityCrypto.GenerateIdentity();

        // The operator assigns the mod; a client registration alone no longer pins it (Mod API v5).
        cfgNoPinSym.RequiredModGuids.Add(wcMod.ModGuid);
        var wcCap = new[] { V5Cap(wcMod.ModGuid) };

        // 1. The assigned mod is pinned into SMC3 by its first owner; missing or different ones are rejected; the rest coexists
        using (var host = new WorldServerHost(worldDir, new ModApiSmokeTransport(), cfgNoPinSym))
        {
            var t1 = (ModApiSmokeTransport)typeof(WorldServerHost)
                .GetField("_transport", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(host);

            foreach (var cid in new[] { id1, id2, id3 })
            {
                var p = host.Database.GetOrCreatePlayer(cid.PlayerId, "Sailor", "");
                p.SupportKind = SupportAnchorKind.Shore;
                p.SupportPos = Vector3.zero;
            }

            uint net1 = AuthenticateModClient(host, t1, 10u, id1, "FirstPin", new[] { wcMod, symMod, optMod }, out bool rej1, wcCap);
            Assert(!rej1 && net1 != 0u, "First client must authenticate and pin WorldCritical");
            ModRegistrationRecord[] pinned = host.ModCompat.GetPinnedModApisSnapshot();
            Assert(pinned.Length == 1 && pinned[0].ModGuid == wcMod.ModGuid,
                "Expected only WorldCritical mod pinned into SMC3 when PinFirstClientMods=false, got count=" + pinned.Length);

            // Peer 2 missing WorldCritical -> rejected
            AuthenticateModClient(host, t1, 11u, id2, "NoWc", new[] { symMod }, out bool rejNoWc, wcCap);
            Assert(rejNoWc, "Peer missing pinned WorldCritical mod must be rejected");

            // Peer 2 with wrong Requirement policy (ClientOptional instead of WorldCritical) -> rejected
            var badReq = MakeModRec("com.smoke.worldcrit", ModRequirementPolicy.ClientOptional, schema: 2, prefabFp: 12345u);
            AuthenticateModClient(host, t1, 120u, id2, "BadReq", new[] { badReq, symMod }, out bool rejBadReq, wcCap);
            Assert(rejBadReq, "Peer with mismatched WorldCritical Requirement policy must be rejected");

            // Peer 2 with wrong PrefabFingerprint -> rejected
            var badFp = MakeModRec("com.smoke.worldcrit", ModRequirementPolicy.WorldCritical, schema: 2, prefabFp: 99999u);
            AuthenticateModClient(host, t1, 12u, id2, "BadFp", new[] { badFp, symMod }, out bool rejBadFp, wcCap);
            Assert(rejBadFp, "Peer with mismatched WorldCritical PrefabFingerprint must be rejected");

            // Peer 2 missing an unassigned SessionSymmetric mod while Peer 1 runs it -> accepted
            AuthenticateModClient(host, t1, 13u, id2, "NoSym", new[] { wcMod }, out bool rejNoSym, wcCap);
            Assert(!rejNoSym, "An unassigned SessionSymmetric mod must not keep other players out");

            // Peer 2 matching wcMod + symMod without ClientOptional -> accepted!
            uint net2 = AuthenticateModClient(host, t1, 14u, id2, "Match", new[] { wcMod, symMod }, out bool rejMatch, wcCap);
            Assert(!rejMatch && net2 != 0u, "Peer matching WorldCritical+SessionSymmetric without ClientOptional must join");
            var ack2 = t1.Sent.Last(p => p.SessionId == 14u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
            Assert(ack2.EffectiveModApis.Any(e => e.ModId == wcMod.ModId) &&
                   ack2.EffectiveModApis.Any(e => e.ModId == symMod.ModId),
                "Expected EffectiveModApis for peer 2 to include negotiated wcMod and symMod");

            // Disconnect both online peers -> SessionSymmetric cohort resets, so id3 can join with wcMod + DIFFERENT SessionSymmetric
            host.OnPeerDisconnected(10u, "bye1");
            host.OnPeerDisconnected(14u, "bye2");
            var symB = MakeModRec("com.smoke.sym_other", ModRequirementPolicy.SessionSymmetric, schema: 1);
            uint net3 = AuthenticateModClient(host, t1, 15u, id3, "NewCohort", new[] { wcMod, symB }, out bool rej3, wcCap);
            Assert(!rej3 && net3 != 0u, "After active peers leave, SessionSymmetric cohort must reset");

            host.DrainAndSave();
        }

        // 2. Restart from disk verifies SMC3 pin persistence
        var tRestart = new ModApiSmokeTransport();
        using (var host2 = new WorldServerHost(worldDir, tRestart, cfgNoPinSym))
        {
            ModRegistrationRecord[] reloaded = host2.ModCompat.GetPinnedModApisSnapshot();
            Assert(reloaded.Length == 1 && reloaded[0].ModGuid == wcMod.ModGuid && reloaded[0].PrefabFingerprint == 12345u,
                "Expected SMC3 pinned WorldCritical mod to reload after restart");

            AuthenticateModClient(host2, tRestart, 20u, id2, "AfterRestartNoWc", Array.Empty<ModRegistrationRecord>(), out bool rejRestart, wcCap);
            Assert(rejRestart, "Persisted SMC3 WorldCritical pin must reject peer after server restart");
        }

        // 2b. PinFirstClientMods=true also pins SessionSymmetric permanently across cohorts
        var cfgPinSym = new ServerConfig { WorldId = "modapi-pinsym", PinFirstClientMods = true, Port = 0 };
        using (var hostPinSym = new WorldServerHost(Path.Combine(tempRoot, "modapi-pinsym"), new ModApiSmokeTransport(), cfgPinSym))
        {
            var tps = (ModApiSmokeTransport)typeof(WorldServerHost)
                .GetField("_transport", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(hostPinSym);
            hostPinSym.Database.GetOrCreatePlayer(id1.PlayerId, "P1", "");
            hostPinSym.Database.GetOrCreatePlayer(id2.PlayerId, "P2", "");
            AuthenticateModClient(hostPinSym, tps, 21u, id1, "P1", new[] { symMod }, out bool rps1);
            Assert(!rps1 && hostPinSym.ModCompat.GetPinnedModApisSnapshot().Any(m => m.ModGuid == symMod.ModGuid),
                "PinFirstClientMods=true should pin SessionSymmetric into SMC3");
            hostPinSym.OnPeerDisconnected(21u, "bye");
            AuthenticateModClient(hostPinSym, tps, 22u, id2, "P2", Array.Empty<ModRegistrationRecord>(), out bool rps2);
            Assert(rps2, "Pinned SessionSymmetric must reject later client even after first peer disconnects");
        }

        // 3. A later WorldCritical mod joins an unassigned world as inactive, and legacy SMC2 migrates to SMC3
        var cfgUnassigned = new ServerConfig { WorldId = cfgNoPinSym.WorldId, WorldName = cfgNoPinSym.WorldName, Port = 0 };
        string emptyPinDir = Path.Combine(tempRoot, "modapi-empty-pin");
        var emptyT = new ModApiSmokeTransport();
        using (var hostEmpty = new WorldServerHost(emptyPinDir, emptyT, cfgUnassigned))
        {
            hostEmpty.Database.GetOrCreatePlayer(id1.PlayerId, "SoloJoiner", "");
            hostEmpty.Database.GetOrCreatePlayer(id2.PlayerId, "LateWcJoiner", "");
            uint n1 = AuthenticateModClient(hostEmpty, emptyT, 30u, id1, "SoloJoiner", Array.Empty<ModRegistrationRecord>(), out bool rejE1);
            Assert(!rejE1 && n1 != 0u, "First empty-mod join must succeed and pin empty WorldCritical set");
            AuthenticateModClient(hostEmpty, emptyT, 31u, id2, "LateWcJoiner", new[] { wcMod }, out bool rejE2);
            Assert(!rejE2 && V5Negotiated(emptyT, 31u, wcMod.ModGuid) == ModWorldStatus.Inactive &&
                hostEmpty.ModCompat.GetPinnedModApisSnapshot().Length == 0,
                "A new WorldCritical mod must join an unassigned world as inactive and stay unpinned");

            // Check SMC2 sidecar upgrade preserves existing compat caps without losing empty _hasPinnedModApis
            var legacyDb = WorldDatabase.CreateStarterWorld("smc2-mig", 0);
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms, Encoding.UTF8))
            {
                bw.Write(0x534D4332u); // "SMC2"
                bw.Write(1);
                bw.Write("com.legacy.cap");
                bw.Write("1.2.0");
                bw.Write(0UL);
                legacyDb.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps] = ms.ToArray();
            }
            var migCoord = new ServerModCompatCoordinator(legacyDb, cfgNoPinSym);
            ModCapabilityEntry[] migCaps = migCoord.GetPinnedCapabilitiesSnapshot();
            Assert(migCaps.Length == 1 && migCaps[0].Guid == "com.legacy.cap" && migCaps[0].Version == "1.2.0",
                "Migrated SMC2 should preserve existing compat capability entries");
            Assert(migCoord.GetPinnedModApisSnapshot().Length == 0,
                "Migrated SMC2 should not falsely report pinned ModApis yet");
            Assert(migCoord.EvaluateClientModApis(id1.PlayerId, new[] { wcMod }, cfgNoPinSym, null, commitSessionPins: true, out _, out _, out _,
                NativeContentAdmission.OfferCatalog(null,new[]{wcMod},NativeContentAdmission.SdkOffer)),
                "Migrated SMC2 with unset _hasPinnedModApis must allow initial client WorldCritical pin into SMC3");
            Assert(migCoord.GetPinnedModApisSnapshot().Length == 1 && migCoord.GetPinnedCapabilitiesSnapshot().Length == 1,
                "Post-migration pin commit must write SMC3 while preserving migrated compat capabilities");
        }
    }

    private static void TestModApiStoreScopesQuotasWalAndParked(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "modapi-store");
        var cfg = new ServerConfig { WorldId = "modapi-store-world", WorldName = "ModApiStore", Port = 0 };
        var modA = MakeModRec("com.smoke.store.a", ModRequirementPolicy.ClientOptional);
        var modB = MakeModRec("com.smoke.store.b", ModRequirementPolicy.ClientOptional);
        var id1 = IdentityCrypto.GenerateIdentity();
        var id2 = IdentityCrypto.GenerateIdentity();

        Guid vessel1Id;
        uint boat1Idx;
        uint itemOnBoatId;
        uint orphanBoatIdx;

        using (var host = new WorldServerHost(worldDir, new ModApiSmokeTransport(), cfg))
        {
            var t = (ModApiSmokeTransport)typeof(WorldServerHost)
                .GetField("_transport", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(host);

            VesselRecord v1 = host.Database.AddStarterVessel(10, new Vector3(10f, 0f, 10f));
            vessel1Id = v1.VesselId;
            boat1Idx = v1.BoatIndex;

            VesselRecord v2 = host.Database.AddStarterVessel(40, new Vector3(50f, 0f, 50f));
            orphanBoatIdx = v2.BoatIndex;

            itemOnBoatId = host.Database.AllocateItemId();
            host.Database.Items[itemOnBoatId] = new ItemRecord
            {
                ItemId = itemOnBoatId,
                PrefabIndex = 5,
                Placement = ItemPlacementKind.VesselDeck,
                VesselId = vessel1Id,
                LocalPos = new Vector3(1f, 0.5f, 1f),
                Health = 1f,
                Amount = 1f,
            };

            var p1 = host.Database.GetOrCreatePlayer(id1.PlayerId, "Leader", "");
            p1.SupportKind = SupportAnchorKind.Vessel;
            p1.SupportVesselId = vessel1Id;
            p1.SupportPos = Vector3.zero;

            var p2 = host.Database.GetOrCreatePlayer(id2.PlayerId, "CrewBystander", "");
            p2.SupportKind = SupportAnchorKind.Shore;
            p2.SupportPos = new Vector3(5000f, 0f, 5000f);

            host.Database.GameDay = 2;
            host.Database.TimeOfDay = 10f;

            uint net1 = AuthenticateModClient(host, t, 40u, id1, "Leader", new[] { modA, modB }, out bool r1);
            uint net2 = AuthenticateModClient(host, t, 41u, id2, "CrewBystander", new[] { modA, modB }, out bool r2);
            Assert(!r1 && !r2 && net1 != 0u && net2 != 0u, "Expected both clients to join store test");

            var bubble1 = host.Clusterer.CurrentBubbles.Values.First(b => b.SimulatedBoatIndices.Contains((ushort)boat1Idx));
            uint epoch1 = bubble1.BubbleEpoch;

            // 1. Write across all 5 scopes + OwnerOnly / BubbleOnly filtering
            t.Sent.Clear();
            Guid req5Scopes = Guid.NewGuid();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = req5Scopes,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 1, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 10 } },
                    new ModStateWriteOp { Scope = ModStateScope.Vessel, KeyId = 2, EntityUInt = boat1Idx, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.BubbleLeaderOnly, Value = new byte[] { 20 } },
                    new ModStateWriteOp { Scope = ModStateScope.Item, KeyId = 3, EntityUInt = itemOnBoatId, Visibility = ModVisibility.BubbleOnly, WritePolicy = ModWritePolicy.BubbleLeaderOnly, Value = new byte[] { 30 } },
                    new ModStateWriteOp { Scope = ModStateScope.Player, KeyId = 4, EntityGuid = id1.PlayerId, Visibility = ModVisibility.OwnerOnly, WritePolicy = ModWritePolicy.EntityOwnerOnly, Value = new byte[] { 40 } },
                    new ModStateWriteOp { Scope = ModStateScope.Scene, KeyId = 5, EntitySceneKey = "alankh_port", Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 50 } },
                },
            });

            var rec5 = t.Sent.LastOrDefault(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(rec5 != null && rec5.ClientRequestGuid == req5Scopes && rec5.Status == (byte)OperationReceiptStatus.Applied,
                "Expected Applied receipt for 5-scope WAL transaction");

            // Check peer 2 (in different bubble 5 km away) receives Global + Vessel + Scene, but NOT OwnerOnly Player or BubbleOnly Item!
            var peer2Deltas = t.Sent.Where(p => p.SessionId == 41u && p.Msg is ModStateDeltaMsg).Select(p => (ModStateDeltaMsg)p.Msg).SelectMany(d => d.Entries).ToArray();
            Assert(peer2Deltas.Any(e => e.Scope == ModStateScope.Global && e.KeyId == 1), "Peer 2 should see Public Global delta");
            Assert(peer2Deltas.Any(e => e.Scope == ModStateScope.Scene && e.KeyId == 5), "Peer 2 should see Public Scene delta");
            Assert(!peer2Deltas.Any(e => e.Scope == ModStateScope.Item && e.KeyId == 3), "Distant Peer 2 must NOT receive BubbleOnly Item delta");
            Assert(!peer2Deltas.Any(e => e.Scope == ModStateScope.Player && e.KeyId == 4), "Peer 2 must NOT receive OwnerOnly Player delta");

            // 2. CAS conflict + atomic rollback + DuplicateCached idempotency
            Guid reqConflict = Guid.NewGuid();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqConflict,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 99, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 99 } },
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 1, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.TransactionalCasOnly, OpFlags = ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent, ExpectedRevision = 999u, Value = new byte[] { 11 } },
                },
            });
            var conflictRec = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(conflictRec.Status == (byte)OperationReceiptStatus.Conflict, "Expected CAS Conflict receipt");
            Assert(!host.ModApi.TryGetGlobal(modA.ModId, 99, out _, out _), "Failed atomic batch must roll back KeyId=99");

            // Retry with exact ExpectedRevision=1 succeeds; repeating same ClientRequestGuid returns DuplicateCached!
            Guid reqCasOk = Guid.NewGuid();
            var casMsg = new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 1, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.TransactionalCasOnly, OpFlags = ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent, ExpectedRevision = 1u, Value = new byte[] { 77 } },
                },
            };
            SendModWireMsg(host, 40u, casMsg);
            var casApplied = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(casApplied.Status == (byte)OperationReceiptStatus.Applied, "Expected CAS Applied with ExpectedRevision=1");

            t.Sent.Clear();
            SendModWireMsg(host, 40u, casMsg);
            var casDup = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(casDup.Status == (byte)OperationReceiptStatus.DuplicateCached && casDup.OperationId == casApplied.OperationId,
                "Expected DuplicateCached on idempotent ClientRequestGuid retry");

            // M7 §7.2.1: Read-only QueryTransactionStatus (Ops.Length == 0) recovers exact receipt without mutation.
            ulong opBeforeQuery = host.Database.LastOperationId;
            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var statusHit = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(statusHit != null && statusHit.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                statusHit.OperationId == casApplied.OperationId &&
                host.Database.LastOperationId == opBeforeQuery,
                "Read-only status query must return exact cached receipt without mutating WAL");

            // M7 §7.2.1: Unknown or evicted receipt returns UnknownOrArchived and never mutates state.
            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = Guid.NewGuid(),
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var statusMiss = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(statusMiss != null && statusMiss.Status == (byte)OperationReceiptStatus.UnknownOrArchived &&
                statusMiss.OperationId == 0UL && host.Database.LastOperationId == opBeforeQuery,
                "Missing/evicted receipt status query must return UnknownOrArchived with zero mutation");

            // A rate-limited status query says nothing about the receipt: Rejected leaves the client fence as it is.
            var busyQuery = new ModStateWriteMsg
            {
                ClientRequestGuid = Guid.NewGuid(),
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                Ops = Array.Empty<ModStateWriteOp>(),
            };
            OperationReceiptMsg limited = null;
            for (int i = 0; i < 5000 && limited == null; i++)
            {
                t.Sent.Clear();
                SendModWireMsg(host, 41u, busyQuery);
                var reply = t.Sent.Last(p => p.SessionId == 41u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
                if (Encoding.UTF8.GetString(reply.ResultPayload ?? Array.Empty<byte>()).Contains("rate limit")) limited = reply;
            }
            Assert(limited != null && limited.Status == (byte)OperationReceiptStatus.Rejected &&
                host.Database.LastOperationId == opBeforeQuery,
                "A rate-limited status query must return Rejected, not UnknownOrArchived");
            host.ModRouter.OnPeerDisconnected(41u, 0u); // Give the fixture peer a fresh quota.

            // M7 §7.2.1: Reusing the same ClientRequestGuid with different parameters returns Conflict (no mutation).
            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 1, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.TransactionalCasOnly, OpFlags = ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent, ExpectedRevision = 1u, Value = new byte[] { 88 } },
                },
            });
            var paramConflict = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(paramConflict != null && paramConflict.Status == (byte)OperationReceiptStatus.Conflict &&
                host.Database.LastOperationId == opBeforeQuery &&
                host.ModApi.TryGetGlobal(modA.ModId, 1, out byte[] still77, out _) && still77.Length == 1 && still77[0] == 77,
                "Reusing saved ClientRequestGuid with different parameters must return Conflict without mutating state");

            // M7 §7.2.1: Cross-mod status query with another mod's ClientRequestGuid returns UnknownOrArchived (no leak)
            // and cross-mod write reuse returns Conflict.
            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modB.ModId,
                BubbleEpoch = epoch1,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var crossModQuery = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(crossModQuery != null && crossModQuery.Status == (byte)OperationReceiptStatus.UnknownOrArchived,
                "Cross-mod status query must not leak another mod's receipt");

            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modB.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 2, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, OpFlags = ModStateOpFlags.Persistent, Value = new byte[] { 9 } },
                },
            });
            var crossModWrite = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(crossModWrite != null && crossModWrite.Status == (byte)OperationReceiptStatus.Conflict &&
                host.Database.LastOperationId == opBeforeQuery,
                "Cross-mod write reusing another mod's ClientRequestGuid must return Conflict");

            // M7 §7.2.1: Cross-player status query isolation (session 41u querying session 40u's ClientRequestGuid -> UnknownOrArchived).
            t.Sent.Clear();
            SendModWireMsg(host, 41u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var crossPlayerQuery = t.Sent.Last(p => p.SessionId == 41u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(crossPlayerQuery != null && crossPlayerQuery.Status == (byte)OperationReceiptStatus.UnknownOrArchived &&
                host.Database.LastOperationId == opBeforeQuery,
                "Cross-player status query must not leak another player's receipt");

            // M7 §7.2.1: Unnegotiated / reserved ModIds and invalid 0-op combinations return Rejected.
            foreach (uint badModId in new[] { 0u, ModStateStore.SystemPeerDirectoryModId, WorldServerHost.SystemServerEndpointsModId, 0xDEAD1234u })
            {
                t.Sent.Clear();
                SendModWireMsg(host, 40u, new ModStateWriteMsg
                {
                    ClientRequestGuid = reqCasOk,
                    WriteMode = ModStateWriteMode.DurableWalTransaction,
                    ModId = badModId,
                    BubbleEpoch = epoch1,
                    Ops = Array.Empty<ModStateWriteOp>(),
                });
                var badModResp = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
                Assert(badModResp != null && badModResp.Status == (byte)OperationReceiptStatus.Rejected,
                    "Reserved or unnegotiated ModId 0-op query must return Rejected");
            }
            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCasOk,
                WriteMode = ModStateWriteMode.UpsertImmediate,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var badModeResp = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(badModeResp != null && badModeResp.Status == (byte)OperationReceiptStatus.Rejected,
                "UpsertImmediate with 0 ops must return Rejected");

            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = Guid.Empty,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var emptyGuidResp = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(emptyGuidResp != null && emptyGuidResp.Status == (byte)OperationReceiptStatus.Rejected,
                "0-op status query with Guid.Empty must return Rejected");

            // Vessel write with EntityGuid=Guid.Empty and EntityUInt=boat1Idx canonicalizes to real vessel1Id (Cycle 2A #6)
            // AND retrying with resolved EntityGuid=vessel1Id returns DuplicateCached (not spurious Conflict, P1-1)!
            Guid reqVesselRetry = Guid.NewGuid();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqVesselRetry,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp
                    {
                        Scope = ModStateScope.Vessel,
                        KeyId = 202,
                        Visibility = ModVisibility.Public,
                        WritePolicy = ModWritePolicy.BubbleLeaderOnly,
                        OpFlags = ModStateOpFlags.Persistent,
                        EntityGuid = Guid.Empty,
                        EntityUInt = boat1Idx,
                        Value = new byte[] { 0x77 },
                    },
                },
            });
            var vesselApplied = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(vesselApplied != null && vesselApplied.Status == (byte)OperationReceiptStatus.Applied,
                "Initial vessel write with unresolved EntityGuid must apply");

            t.Sent.Clear();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqVesselRetry,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp
                    {
                        Scope = ModStateScope.Vessel,
                        KeyId = 202,
                        Visibility = ModVisibility.Public,
                        WritePolicy = ModWritePolicy.BubbleLeaderOnly,
                        OpFlags = ModStateOpFlags.Persistent,
                        EntityGuid = vessel1Id,
                        EntityUInt = boat1Idx,
                        Value = new byte[] { 0x77 },
                    },
                },
            });
            var vesselRetryDup = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(vesselRetryDup != null && vesselRetryDup.Status == (byte)OperationReceiptStatus.DuplicateCached &&
                vesselRetryDup.OperationId == vesselApplied.OperationId,
                "Vessel saved-key retry after resolving VesselId must return DuplicateCached, not Conflict");
            Assert(host.ModApi.TryGetVessel(vessel1Id, modA.ModId, 202, out byte[] v202, out _) && v202.Length == 1 && v202[0] == 0x77,
                "Expected Guid.Empty + EntityUInt boatIndex vessel write to canonicalize onto real vessel1Id");

            // 3. Multi-op batch reaches MaxKeysPerEntity (64) cleanly, then key #65 is rejected and batch rolls back
            for (int batch = 0; batch < 3; batch++)
            {
                var batchOps = new ModStateWriteOp[16];
                for (ushort k = 0; k < 16; k++)
                    batchOps[k] = new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = (ushort)(1000 + batch * 16 + k), WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 1 } };
                SendModWireMsg(host, 40u, new ModStateWriteMsg { ClientRequestGuid = Guid.NewGuid(), ModId = modA.ModId, Ops = batchOps });
            }
            var fill15 = new ModStateWriteOp[15];
            for (ushort k = 0; k < 15; k++)
                fill15[k] = new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = (ushort)(1048 + k), WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 1 } };
            SendModWireMsg(host, 40u, new ModStateWriteMsg { ClientRequestGuid = Guid.NewGuid(), ModId = modA.ModId, Ops = fill15 });
            Assert(host.ModApi.TryGetGlobal(modA.ModId, 1062, out _, out _), "Key #64 (1062) must fit within MaxKeysPerEntity=64");

            var extraBatch = new[]
            {
                new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 9998, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 2 } },
                new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 9999, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 1 } },
            };
            SendModWireMsg(host, 40u, new ModStateWriteMsg { ClientRequestGuid = Guid.NewGuid(), ModId = modA.ModId, Ops = extraBatch });
            Assert(!host.ModApi.TryGetGlobal(modA.ModId, 9999, out _, out _), "Per-entity key quota (64) must block key #65");

            // 3b. EntityOwnerOnly cross-player overwrite / visibility-downgrade rejection + intra-batch policy lock + BubbleOnly Player/Scene/nested-Item isolation + Deleted tombstone non-exhaustion
            t.Sent.Clear();
            uint chestItemId = host.Database.AllocateItemId();
            uint nestedItemId = host.Database.AllocateItemId();
            host.Database.Items[chestItemId] = new ItemRecord
            {
                ItemId = chestItemId,
                PrefabIndex = 5,
                Placement = ItemPlacementKind.VesselDeck,
                VesselId = vessel1Id,
            };
            host.Database.Items[nestedItemId] = new ItemRecord
            {
                ItemId = nestedItemId,
                PrefabIndex = 6,
                Placement = ItemPlacementKind.Container,
                ParentItemId = chestItemId,
            };

            Guid attackReq = Guid.NewGuid();
            SendModWireMsg(host, 41u, new ModStateWriteMsg
            {
                ClientRequestGuid = attackReq,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modB.ModId,
                Ops = new[]
                {
                    new ModStateWriteOp
                    {
                        Scope = ModStateScope.Player,
                        KeyId = 40,
                        EntityGuid = id1.PlayerId,
                        Visibility = ModVisibility.Public,
                        WritePolicy = ModWritePolicy.EntityOwnerOnly,
                        Value = new byte[] { 0xFA },
                    },
                },
            });
            var atkRec = t.Sent.Last(p => p.SessionId == 41u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(atkRec.Status == (byte)OperationReceiptStatus.Rejected &&
                   !host.ModApi.TryGetPlayer(id1.PlayerId, modB.ModId, 40, out _, out _),
                "EntityOwnerOnly must block remote solo bubble leader from writing/downgrading victim Player key");

            // Intra-batch new-key metadata lock: op0 TransactionalCasOnly cannot be stripped by op1 AnyAuthenticatedPeer in same batch
            Guid batchPolicyReq = Guid.NewGuid();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = batchPolicyReq,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modB.ModId,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 71, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.TransactionalCasOnly, OpFlags = ModStateOpFlags.CheckExpectedRevision | ModStateOpFlags.Persistent, ExpectedRevision = 0u, Value = new byte[] { 1 } },
                    new ModStateWriteOp { Scope = ModStateScope.Global, KeyId = 71, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 2 } },
                },
            });
            var bpRec = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(bpRec.Status == (byte)OperationReceiptStatus.Rejected && !host.ModApi.TryGetGlobal(modB.ModId, 71, out _, out _),
                "Intra-batch second op on new key must not bypass op0 TransactionalCasOnly");

            // BubbleOnly Player / Scene / nested-Container Item must NOT leak to distant Peer 2
            t.Sent.Clear();
            Guid bubScopeReq = Guid.NewGuid();
            SendModWireMsg(host, 40u, new ModStateWriteMsg
            {
                ClientRequestGuid = bubScopeReq,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modB.ModId,
                BubbleEpoch = epoch1,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Player, KeyId = 81, EntityGuid = id1.PlayerId, Visibility = ModVisibility.BubbleOnly, WritePolicy = ModWritePolicy.EntityOwnerOnly, Value = new byte[] { 11 } },
                    new ModStateWriteOp { Scope = ModStateScope.Scene, KeyId = 82, EntitySceneKey = "bub_priv", Visibility = ModVisibility.BubbleOnly, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 22 } },
                    new ModStateWriteOp { Scope = ModStateScope.Item, KeyId = 83, EntityUInt = nestedItemId, Visibility = ModVisibility.BubbleOnly, WritePolicy = ModWritePolicy.BubbleLeaderOnly, Value = new byte[] { 33 } },
                },
            });
            var bScopeRec = t.Sent.Last(p => p.SessionId == 40u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(bScopeRec.Status == (byte)OperationReceiptStatus.Applied, "Expected BubbleOnly Player/Scene/nested-Item batch Applied");
            var leakDeltas = t.Sent.Where(p => p.SessionId == 41u && p.Msg is ModStateDeltaMsg).Select(p => (ModStateDeltaMsg)p.Msg).SelectMany(d => d.Entries).ToArray();
            Assert(!leakDeltas.Any(e => e.ModId == modB.ModId && (e.KeyId == 81 || e.KeyId == 82 || e.KeyId == 83)),
                "Distant Peer 2 must NOT receive BubbleOnly Player, Scene, or nested-container Item deltas");

            // Delete churn must not add tombstones to EntryCount
            int countBeforeDel = host.ModApi.EntryCount;
            for (int d = 0; d < 20; d++)
            {
                host.ModApi.TryWriteState(modB.ModId, ModStateScope.Global, (ushort)(2000 + d), Guid.Empty, 0u, "", Array.Empty<byte>(),
                    ModVisibility.Public, ModWritePolicy.AnyAuthenticatedPeer, true, delete: true, out _);
            }
            Assert(host.ModApi.EntryCount == countBeforeDel, "Deleting absent keys must not allocate EntryCount tombstones");
            host.Database.Items.Remove(nestedItemId);
            host.Database.Items.Remove(chestItemId);

            // Seed orphan boat & modB entry for GC & prune checks, then disconnect peer 1 -> Parked boat, advance game time, reconnect -> ElapsedGameHours!
            host.ModApi.TryWriteState(modB.ModId, ModStateScope.Vessel, 5, v2.VesselId, 0u, "", new byte[] { 5 }, ModVisibility.Public, ModWritePolicy.ServerPluginOnly, true, false, out _);
            host.Database.Vessels.Remove(v2.VesselId);
            host.Database.VesselByBoatIndex.Remove((ushort)orphanBoatIdx);
            host.Database.Items[itemOnBoatId].Placement = ItemPlacementKind.Tombstone;

            host.OnPeerDisconnected(40u, "park-test");
            host.Tick(host.ClockMs + 500L);
            Assert(host.Clusterer.CurrentBubbles.Values.All(b => !b.SimulatedBoatIndices.Contains((ushort)boat1Idx)),
                "Expected vessel1 to park when Peer 1 disconnects");

            // Advance game clock by 12.5 hours while vessel1 is parked
            host.Database.GameDay = 3;
            host.Database.TimeOfDay = 0f; // Day 2 10:00 + 14h? Day 2*24+10 = 58, Day 3*24+0 = 72 => +14.0 game hours!
            // Save checkpoint BEFORE simulated crash test
            host.DrainAndSave();
        }

        // Crash WAL replay check: write another durable WAL ModStateTransaction record (Scene KeyId=777) AFTER checkpoint and crash-dispose!
        Guid reqCrash = Guid.NewGuid();
        using (var hostMid = new WorldServerHost(worldDir, new ModApiSmokeTransport(), cfg))
        {
            var tMid = (ModApiSmokeTransport)typeof(WorldServerHost)
                .GetField("_transport", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)
                .GetValue(hostMid);
            uint nCrash = AuthenticateModClient(hostMid, tMid, 50u, id1, "CrashTester", new[] { modA }, out _);
            Assert(nCrash != 0u, "CrashTester join failed");
            SendModWireMsg(hostMid, 50u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCrash,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Scene, KeyId = 777, EntitySceneKey = "crash_scene", WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 0xAB, 0xCD } },
                },
            });
            var recCrash = tMid.Sent.LastOrDefault(p => p.SessionId == 50u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(recCrash != null && recCrash.Status == (byte)OperationReceiptStatus.Applied,
                "Expected crash-test WAL OpKind=18 write to apply before crash");
            hostMid.SimulateCrashDispose();
        }

        // Restart host -> must replay KeyId=777 from WAL tail, prune Tombstone itemOnBoatId & orphan v2, preserve SMA1 Global KeyId=1 (val=77),
        // and deliver ElapsedGameHours (~14h) when Leader rejoins parked vessel1!
        var tWake = new ModApiSmokeTransport();
        using (var hostWake = new WorldServerHost(worldDir, tWake, cfg))
        {
            Assert(hostWake.ReplayedWalRecords >= 1, "Expected WAL tail replay after SimulateCrashDispose");
            Assert(hostWake.ModApi.TryGetGlobal(modA.ModId, 1, out byte[] g1, out uint rev1) && g1.Length == 1 && g1[0] == 77 && rev1 == 6u,
                "Expected KeyId=1 value=77 rev=6 from SMA1 sidecar (got rev=" + rev1 + ")");
            Assert(hostWake.ModApi.TryGetScene("crash_scene", modA.ModId, 777, out byte[] g777, out _) && g777.SequenceEqual(new byte[] { 0xAB, 0xCD }),
                "Expected WAL OpKind=18 crash replay to recover Scene KeyId=777");
            Assert(!hostWake.ModApi.TryGetItem(itemOnBoatId, modA.ModId, 3, out _, out _),
                "Expected GC on startup to prune Tombstone item state");

            hostWake.Database.GameDay = 3;
            hostWake.Database.TimeOfDay = 0f;
            uint nWake = AuthenticateModClient(hostWake, tWake, 60u, id1, "Leader", new[] { modA, modB }, out bool rejWake);
            Assert(!rejWake && nWake != 0u, "Leader wake rejoin failed");

            var assignIdx = tWake.Sent.FindIndex(p => p.SessionId == 60u && p.Msg is BubbleAssignMsg ba && ba.SimulatedBoatIndices.Contains((ushort)boat1Idx));
            var wakeBaselineIdx = tWake.Sent.FindIndex(p => p.SessionId == 60u && p.Msg is ModStateBaselineMsg mb &&
                mb.Entries != null && mb.Entries.Any(e => e.ModId == modA.ModId && e.Scope == ModStateScope.Vessel && e.KeyId == 2));
            Assert(assignIdx >= 0 && wakeBaselineIdx > assignIdx,
                $"Expected BubbleAssign before ModStateBaseline on wake (assign={assignIdx}, baseline={wakeBaselineIdx})");

            var wakeBaseline = (ModStateBaselineMsg)tWake.Sent[wakeBaselineIdx].Msg;
            Assert(wakeBaseline.ElapsedGameHours >= 13.5, "Expected >= 13.5 ElapsedGameHours on wake, got " + wakeBaseline.ElapsedGameHours);

            // M7 §7.2.1: Verify MTM1 receipt metadata survived crash + WAL replay (reqCrash) for status query, cross-mod isolation, and param conflict!
            tWake.Sent.Clear();
            SendModWireMsg(hostWake, 60u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCrash,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var wakeHit = tWake.Sent.Last(p => p.SessionId == 60u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(wakeHit != null && wakeHit.Status == (byte)OperationReceiptStatus.DuplicateCached && wakeHit.OperationId > 0UL,
                "Post-crash WAL replay must preserve MTM1 receipt for status query hit");

            tWake.Sent.Clear();
            SendModWireMsg(hostWake, 60u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCrash,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modB.ModId,
                Ops = Array.Empty<ModStateWriteOp>(),
            });
            var wakeCrossMod = tWake.Sent.Last(p => p.SessionId == 60u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(wakeCrossMod != null && wakeCrossMod.Status == (byte)OperationReceiptStatus.UnknownOrArchived,
                "Post-crash WAL replay must preserve MTM1 cross-mod isolation");

            tWake.Sent.Clear();
            SendModWireMsg(hostWake, 60u, new ModStateWriteMsg
            {
                ClientRequestGuid = reqCrash,
                WriteMode = ModStateWriteMode.DurableWalTransaction,
                ModId = modA.ModId,
                Ops = new[]
                {
                    new ModStateWriteOp { Scope = ModStateScope.Scene, KeyId = 777, EntitySceneKey = "crash_scene", WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 0x11, 0x22 } },
                },
            });
            var wakeParamConflict = tWake.Sent.Last(p => p.SessionId == 60u && p.Msg is OperationReceiptMsg).Msg as OperationReceiptMsg;
            Assert(wakeParamConflict != null && wakeParamConflict.Status == (byte)OperationReceiptStatus.Conflict,
                "Post-crash WAL replay must reject saved-key reuse with different parameters as Conflict");

            Assert(hostWake.ModApi.TryGetPlayer(id1.PlayerId, modB.ModId, 81, out _, out _) &&
                   hostWake.ModApi.TryGetScene("bub_priv", modB.ModId, 82, out _, out _),
                "Expected modB live entries (Player 81 + Scene 82) before modapi prune");
            int beforeExplain = hostWake.ModApi.EntryCount;
            string explanation = hostWake.ExecuteAdminCommand("modapi explain " + modA.ModGuid);
            Assert(explanation.Contains("Negotiated") && explanation.Contains("negotiated=1/1") &&
                   explanation.Contains("protocol=" + Protocol.Version) && !explanation.Contains("bub_priv") &&
                   !explanation.Contains(id1.PlayerId.ToString()) && hostWake.ModApi.EntryCount == beforeExplain,
                "Expected read-only, scoped modapi explain result, got: " + explanation);
            Assert(hostWake.ExecuteAdminCommand("modapi explain com.smoke.notregistered").Contains("NotRegistered") &&
                   hostWake.ExecuteAdminCommand("modapi explain invalid guid").StartsWith("Usage:"),
                "Expected distinct unknown and invalid Mod API lookups");
            string pruneReply = hostWake.ExecuteAdminCommand("modapi prune " + modB.ModGuid);
            Assert(pruneReply.Contains("Pruned 2 "), "Expected modapi prune admin command to prune 2 entries, got: " + pruneReply);
            Assert(!hostWake.ModApi.TryGetPlayer(id1.PlayerId, modB.ModId, 81, out _, out _) &&
                   !hostWake.ModApi.TryGetScene("bub_priv", modB.ModId, 82, out _, out _),
                "Expected modapi prune to delete modB live entries");

            // 4. Parked -> Prewarming -> Parked -> Simulated preserves parked ElapsedGameHours and clears ParkedAtUtcMs
            VesselRecord vWake = hostWake.Database.Vessels[vessel1Id];
            long stepClock = Math.Max(hostWake.ClockMs, 1000L) + 500L;
            hostWake.OnPeerDisconnected(60u, "repark");
            hostWake.Tick(stepClock);
            Assert(vWake.SimState == VesselSimState.Parked, "Expected vessel parked after disconnect");
            long savedParkMs = vWake.ParkedAtUtcMs;

            // Walk a peer into prewarm range (~1800m from v1 at (10,0,10)), tick -> Prewarming, then walk away -> Parked
            uint nScout = AuthenticateModClient(hostWake, tWake, 61u, id2, "Scout", new[] { modA }, out _);
            SendModWireMsg(hostWake, 61u, new PlayerStateMsg { NetId = nScout, Frame = CoordFrame.World, Pos = new Vector3(1800f, 0f, 10f), Rot = Quaternion.identity });
            stepClock += 500L;
            hostWake.Tick(stepClock);
            Assert(vWake.SimState == VesselSimState.Prewarming, "Expected Prewarming when Scout within 2400m (got " + vWake.SimState + ")");
            SendModWireMsg(hostWake, 61u, new PlayerStateMsg { NetId = nScout, Frame = CoordFrame.World, Pos = new Vector3(4000f, 0f, 10f), Rot = Quaternion.identity });
            stepClock += 500L;
            hostWake.Tick(stepClock);
            Assert(vWake.SimState == VesselSimState.Parked && vWake.ParkedAtUtcMs == savedParkMs,
                "Parked -> Prewarming -> Parked must preserve original ParkedAtUtcMs and parked game hours");

            hostWake.Database.GameDay = 4;
            hostWake.Database.TimeOfDay = 0f; // +24h since Day 3 00:00
            tWake.Sent.Clear();
            SendModWireMsg(hostWake, 61u, new PlayerStateMsg { NetId = nScout, Frame = CoordFrame.World, Pos = new Vector3(10f, 0f, 10f), Rot = Quaternion.identity });
            stepClock += 500L;
            hostWake.Tick(stepClock);
            var postPrewarmBase = tWake.Sent.LastOrDefault(p => p.SessionId == 61u && p.Msg is ModStateBaselineMsg).Msg as ModStateBaselineMsg;
            Assert(postPrewarmBase != null && postPrewarmBase.ElapsedGameHours >= 23.5,
                "Expected >= 23.5 ElapsedGameHours after Parked->Prewarming->Parked->Simulated, got " + (postPrewarmBase?.ElapsedGameHours ?? -1));
            Assert(vWake.ParkedAtUtcMs == 0L, "Expected ClearVesselParked to reset ParkedAtUtcMs to 0");

            // A proximity component straddles the prewarm cut after its player leaves.
            vWake.RealPos = new Vector3(2200, 0, 0);
            var far = hostWake.Database.AddStarterVessel(40, new Vector3(3000, 0, 0));
            ClusterStepResult MoveScout(float x, long advance)
            {
                SendModWireMsg(hostWake, 61u, new PlayerStateMsg { NetId = nScout, Frame = CoordFrame.World,
                    Pos = new Vector3(x, 0, 0), Rot = Quaternion.identity });
                return hostWake.StepClustering(stepClock += advance, forceRun: true);
            }
            MoveScout(2200, 500);
            Assert(far.SimState == VesselSimState.Simulated, "Both boats start simulated");
            MoveScout(0, 500);
            var departed = MoveScout(0, BubbleClusterer.SplitHoldMs + 500);
            Assert(vWake.SimState == VesselSimState.Prewarming && vWake.AssignedBubbleId == 0 &&
                far.SimState == VesselSimState.Parked && far.AssignedBubbleId == 0 &&
                departed.ParkedBoatIndices.Contains(far.BoatIndex) && !departed.BoatToBubbleId.ContainsKey(far.BoatIndex) &&
                hostWake.ModApi.HasParkedVessel(far.VesselId), "Only the far boat parks after the split");
            long parkedAt = far.ParkedAtUtcMs;
            MoveScout(0, 2000);
            Assert(parkedAt > 0 && far.ParkedAtUtcMs == parkedAt, "Parking is idempotent");
            hostWake.Database.GameDay++;
            tWake.Sent.Clear();
            var back = MoveScout(2200, 500);
            Assert(back.BoatToBubbleId[far.BoatIndex] == far.AssignedBubbleId && far.SimState == VesselSimState.Simulated &&
                back.Bubbles.Any(b => b.BubbleId == far.AssignedBubbleId && b.LeaderNetId == nScout &&
                    b.SimulatedBoatIndices.Contains(far.BoatIndex)) && !hostWake.ModApi.HasParkedVessel(far.VesselId) &&
                back.AwakenedBoatIndices.Contains(far.BoatIndex) && !MoveScout(2200, 500).AwakenedBoatIndices.Contains(far.BoatIndex),
                "Returning restores one live assignment and wakes once");
            Assert(tWake.Sent.Count(p => p.SessionId == 61u && p.Msg is ModStateBaselineMsg baseline &&
                baseline.ElapsedGameHours >= 23.5) == 2 && vWake.ParkedAtUtcMs == 0L && far.ParkedAtUtcMs == 0L,
                "Both unsimulated vessels (Prewarming and Parked) receive one elapsed-time baseline each after the return");

            vWake.Moorings.Add(new MooringLinkDto { IsActive = true, IsVesselTarget = true, TargetBoatIndex = far.BoatIndex });
            MoveScout(0, 500);
            var linked = MoveScout(0, BubbleClusterer.SplitHoldMs + 500);
            Assert(linked.Bubbles.Any(b => b.PrewarmBoatIndices.Contains(vWake.BoatIndex) &&
                b.PrewarmBoatIndices.Contains(far.BoatIndex)) && !linked.ParkedBoatIndices.Contains(far.BoatIndex),
                "A moored pair prewarms together");
            var receiver = linked.Bubbles.Single(b => b.LeaderNetId == nScout);
            hostWake.Handovers.BeginHandover(far.BoatIndex, far.VesselId, receiver.BubbleId,
                receiver.BubbleEpoch + 1, 0, nScout, stepClock);
            var pinned = MoveScout(0, 500);
            Assert(pinned.BoatToBubbleId[far.BoatIndex] == pinned.PlayerToBubbleId[nScout] &&
                pinned.BoatToBubbleId[vWake.BoatIndex] == far.AssignedBubbleId && hostWake.Handovers.HasActiveHandover(far.BoatIndex) &&
                far.SimState == VesselSimState.Simulated, "Handover keeps the pair with the receiving leader");

            var waiting = new BubbleClusterer().Step(0,
                new[] { new ClusterPlayerInput { NetId = nScout, CannotLead = true, AboardBoatIndex = far.BoatIndex } },
                new[] { new ClusterVesselInput { BoatIndex = far.BoatIndex, VesselId = far.VesselId } });
            Assert(waiting.BoatToBubbleId.Count == 0 && waiting.Bubbles.Single().SimulatedBoatIndices.Count == 0 &&
                waiting.Bubbles.Single().PrewarmBoatIndices.Single() == far.BoatIndex,
                "A bubble awaiting a leader cannot claim a simulator");

            var rings = new BubbleClusterer();
            long ringTime = 0;
            void CheckRing(float distance, bool warm, bool visible, bool awakened = false)
            {
                var step = rings.Step(ringTime += 500, new[] { new ClusterPlayerInput { NetId = nScout } },
                    new[] { new ClusterVesselInput { BoatIndex = far.BoatIndex, VesselId = far.VesselId,
                        RealPos = new Vector3(distance, 0, 0) } });
                var bubble = step.Bubbles.Single();
                Assert(bubble.PrewarmBoatIndices.Contains(far.BoatIndex) == warm &&
                    bubble.HorizonBoatIndices.Contains(far.BoatIndex) == visible &&
                    step.ParkedBoatIndices.Contains(far.BoatIndex) == !warm &&
                    step.AwakenedBoatIndices.Contains(far.BoatIndex) == awakened,
                    "Ring transition at " + distance);
            }
            CheckRing(6501, false, false);
            CheckRing(6500, false, true);
            CheckRing(2400, true, true, true);
            CheckRing(2800, true, true);
            CheckRing(2801, false, true);
            CheckRing(2401, false, true);
            CheckRing(7500, false, true);
            CheckRing(7501, false, false);
        }
    }

    private static void TestModApiRouterStreamsAndBubbleLeases(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "modapi-router");
        var cfg = new ServerConfig { WorldId = "modapi-router-world", WorldName = "ModApiRouter", Port = 0 };
        var mod = MakeModRec("com.smoke.router", ModRequirementPolicy.ClientOptional);
        var id1 = IdentityCrypto.GenerateIdentity();
        var id2 = IdentityCrypto.GenerateIdentity();
        var id3 = IdentityCrypto.GenerateIdentity();

        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(worldDir, transport, cfg))
        {
            VesselRecord v1 = host.Database.AddStarterVessel(10, new Vector3(0f, 0f, 0f));
            VesselRecord v2 = host.Database.AddStarterVessel(40, new Vector3(2000f, 0f, 0f)); // > 1350m apart initially
            var p1 = host.Database.GetOrCreatePlayer(id1.PlayerId, "NearA", "");
            p1.SupportKind = SupportAnchorKind.Shore;
            p1.SupportPos = new Vector3(0f, 0f, 0f);
            var p2 = host.Database.GetOrCreatePlayer(id2.PlayerId, "NearB", "");
            p2.SupportKind = SupportAnchorKind.Shore;
            p2.SupportPos = new Vector3(25f, 0f, 0f);
            var p3 = host.Database.GetOrCreatePlayer(id3.PlayerId, "FarC", "");
            p3.SupportKind = SupportAnchorKind.Shore;
            p3.SupportPos = new Vector3(2000f, 0f, 0f);

            uint n1 = AuthenticateModClient(host, transport, 70u, id1, "NearA", new[] { mod }, out _);
            uint n2 = AuthenticateModClient(host, transport, 71u, id2, "NearB", new[] { mod }, out _);
            uint n3 = AuthenticateModClient(host, transport, 72u, id3, "FarC", new[] { mod }, out _);

            // Sync Peer 3 far away
            SendModWireMsg(host, 72u, new PlayerStateMsg { NetId = n3, Frame = CoordFrame.World, Pos = new Vector3(2000f, 0f, 0f), Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);

            // 1. Reliable ToNearbyPeers (6) must fail wire Deserialize!
            var badRelWriter = new NetDataWriter();
            new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToNearbyPeers, ModId = mod.ModId, MessageId = 1 }.Serialize(badRelWriter);
            Assert(Protocol.ReadBody(MsgType.ModPacketReliable, new NetDataReader(badRelWriter.CopyData())) == null,
                "ModPacketReliable with RoutingTarget=ToNearbyPeers (6) must be rejected at wire deserialize");

            // 2. Anti-spoof PeerNetId + Unreliable ToNearbyPeers distance filtering
            transport.Sent.Clear();
            SendModWireMsg(host, 70u, new ModPacketUnreliableMsg
            {
                RoutingTarget = ModRoutingTarget.ToNearbyPeers,
                Flags = ModPacketUnreliableMsg.FlagHasProximityRange | ModPacketUnreliableMsg.FlagRequireSchemaMatch,
                ModId = mod.ModId,
                MessageId = 7,
                PeerNetId = 999u, // spoofed!
                ProximityMeters = 100,
                Payload = new byte[] { 1, 2, 3 },
            });
            var nearDelivery = transport.Sent.FirstOrDefault(p => p.SessionId == 71u && p.Msg is ModPacketUnreliableMsg);
            Assert(nearDelivery.Msg is ModPacketUnreliableMsg unrel && unrel.PeerNetId == n1 && nearDelivery.Method == DeliveryMethod.Unreliable,
                "Expected ToNearbyPeers Unreliable relay to overwrite spoofed PeerNetId with true NetId");
            Assert(!transport.Sent.Any(p => p.SessionId == 72u && p.Msg is ModPacketUnreliableMsg),
                "Expected 2000m distant PeerC to be excluded by 100m ToNearbyPeers proximity filter");

            // 3. Media stream: block MZ / PK executable headers on wire & router, reject bad SHA-256 on End, accept valid PNG stream
            byte[] mzData = new byte[] { 0x4D, 0x5A, 0x90, 0x00, 0x03, 0x00, 0x00, 0x00 };
            byte[] mzSha;
            using (var sha = SHA256.Create()) mzSha = sha.ComputeHash(mzData);
            var badStreamWriter = new NetDataWriter();
            new ModStreamChunkMsg
            {
                ModId = mod.ModId,
                StreamId = 1u,
                PeerNetId = n2,
                Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.RawNonExec,
                TotalBytes = (uint)mzData.Length,
                HeaderSha256 = mzSha,
                Data = mzData,
            }.Serialize(badStreamWriter);
            Assert(Protocol.ReadBody(MsgType.ModStreamChunk, new NetDataReader(badStreamWriter.CopyData())) == null,
                "ModStreamChunk with MZ header must be rejected at wire Deserialize");

            byte[] pngData = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0x01, 0x02, 0x03, 0x04 };
            byte[] pngSha;
            using (var sha = SHA256.Create()) pngSha = sha.ComputeHash(pngData);
            byte[] wrongSha = (byte[])pngSha.Clone();
            wrongSha[0] ^= 0xFF;
            transport.Sent.Clear();
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId,
                StreamId = 9u,
                PeerNetId = n2,
                Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.Png,
                TotalBytes = (uint)pngData.Length,
                HeaderSha256 = wrongSha,
                Data = pngData,
            });
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId,
                StreamId = 9u,
                PeerNetId = n2,
                Stage = ModStreamStage.End,
                MediaKind = ModMediaKind.Png,
                TotalBytes = (uint)pngData.Length,
                HeaderSha256 = wrongSha,
            });
            Assert(host.ModRouter.RejectedStreamsCount >= 1 &&
                   transport.Sent.Any(p => p.SessionId == 70u && p.Msg is ModStreamChunkMsg ab && ab.StreamId == 9u && ab.Stage == ModStreamStage.Abort),
                "Expected SHA-256 mismatch stream End to abort and increment RejectedStreamsCount");

            transport.Sent.Clear();
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId,
                StreamId = 2u,
                PeerNetId = n2,
                Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.Png,
                TotalBytes = (uint)pngData.Length,
                HeaderSha256 = pngSha,
                Data = pngData,
            });
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId,
                StreamId = 2u,
                PeerNetId = n2,
                Stage = ModStreamStage.End,
                MediaKind = ModMediaKind.Png,
                TotalBytes = (uint)pngData.Length,
                HeaderSha256 = pngSha,
            });
            Assert(transport.Sent.Any(p => p.SessionId == 71u && p.Msg is ModStreamChunkMsg okBegin && okBegin.Stage == ModStreamStage.Begin) &&
                   transport.Sent.Any(p => p.SessionId == 71u && p.Msg is ModStreamChunkMsg okEnd && okEnd.Stage == ModStreamStage.End),
                "Expected valid PNG stream Begin+End to forward to PeerB");

            // 3b. Chunk-split MZ & TAR (ustar at 257) + NUL/bad-UTF8 Json + CreditAck validation
            // 1-byte Begin split ("MZ") fails wire deserialize
            var splitMzWriter = new NetDataWriter();
            new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 31u, PeerNetId = n2, Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.RawNonExec, TotalBytes = 64u, HeaderSha256 = pngSha, Data = new byte[] { 0x4D },
            }.Serialize(splitMzWriter);
            Assert(Protocol.ReadBody(MsgType.ModStreamChunk, new NetDataReader(splitMzWriter.CopyData())) == null,
                "Expected 1-byte MZ Begin split to fail wire Deserialize");

            // Non-empty CreditAck fails wire deserialize
            var badAckWriter = new NetDataWriter();
            new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 32u, PeerNetId = n2, Stage = ModStreamStage.CreditAck,
                MediaKind = ModMediaKind.RawNonExec, TotalBytes = 64u, Data = new byte[] { 1 },
            }.Serialize(badAckWriter);
            Assert(Protocol.ReadBody(MsgType.ModStreamChunk, new NetDataReader(badAckWriter.CopyData())) == null,
                "Expected non-empty CreditAck to fail wire Deserialize");

            // TAR ("ustar" at offset 257) split across Begin (8 bytes) + Data (292 bytes) must be buffered & aborted before reaching PeerB
            byte[] tarPayload = new byte[300];
            Encoding.ASCII.GetBytes("TARHDR__").CopyTo(tarPayload, 0);
            Encoding.ASCII.GetBytes("ustar").CopyTo(tarPayload, 257);
            byte[] tarSha;
            using (var sha = SHA256.Create()) tarSha = sha.ComputeHash(tarPayload);
            transport.Sent.Clear();
            long rejBeforeTar = host.ModRouter.RejectedStreamsCount;
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 33u, PeerNetId = n2, Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.RawNonExec, TotalBytes = 300u, HeaderSha256 = tarSha,
                Data = tarPayload.Take(8).ToArray(),
            });
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 33u, PeerNetId = n2, Stage = ModStreamStage.Data,
                MediaKind = ModMediaKind.RawNonExec, TotalBytes = 300u, ChunkIndex = 1,
                Data = tarPayload.Skip(8).ToArray(),
            });
            Assert(host.ModRouter.RejectedStreamsCount > rejBeforeTar &&
                   !transport.Sent.Any(p => p.SessionId == 71u && p.Msg is ModStreamChunkMsg sc && sc.StreamId == 33u),
                "Chunk-split TAR stream must be rejected in router before forwarding Begin to PeerB");

            // 3c. Far/unauthorized VesselLinkLease must be rejected (and PeerDirectory entry contains PeerName)
            VesselRecord vFar = host.Database.AddStarterVessel(50, new Vector3(12000f, 0f, 0f));
            byte[] badLease = new byte[12];
            Buffer.BlockCopy(BitConverter.GetBytes(mod.ModId), 0, badLease, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(v1.BoatIndex), 0, badLease, 4, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(vFar.BoatIndex), 0, badLease, 6, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(20000u), 0, badLease, 8, 4);
            long authDropBefore = host.ModRouter.DroppedByAuthorityCount;
            SendModWireMsg(host, 72u, new BubbleControlEnvelopeMsg { SubType = (ushort)ModBubbleControlSubType.VesselLinkLease, Payload = badLease });
            SendModWireMsg(host, 70u, new BubbleControlEnvelopeMsg { SubType = (ushort)ModBubbleControlSubType.VesselLinkLease, Payload = badLease });
            Assert(host.ModRouter.DroppedByAuthorityCount >= authDropBefore + 2,
                "Expected unauthorized/far VesselLinkLease attempts to be dropped");

            // 4. Cross-bubble VesselLinkLease holds v1 and v2 in a single bubble past 1350m until release + 10s hold expiry
            byte[] leasePayload = new byte[12];
            Buffer.BlockCopy(BitConverter.GetBytes(mod.ModId), 0, leasePayload, 0, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(v1.BoatIndex), 0, leasePayload, 4, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(v2.BoatIndex), 0, leasePayload, 6, 2);
            Buffer.BlockCopy(BitConverter.GetBytes(25000u), 0, leasePayload, 8, 4);
            SendModWireMsg(host, 70u, new BubbleControlEnvelopeMsg
            {
                SubType = (ushort)ModBubbleControlSubType.VesselLinkLease,
                Payload = leasePayload,
            });
            // Place v1 at 0 and v2 at 2000m (well past 1350m split threshold), move p3 onto v2
            p1.SupportKind = SupportAnchorKind.Vessel; p1.SupportVesselId = v1.VesselId;
            p3.SupportKind = SupportAnchorKind.Vessel; p3.SupportVesselId = v2.VesselId;
            long tMs = host.ClockMs + 1000L;
            host.Tick(tMs);
            // The test transport does not run Unity's takeover controller. Give the
            // old leader time to fall back to the canonical DB snapshot, then send
            // the actual receiving client's acknowledgment before testing release.
            host.Tick(tMs + 2500L);
            var activeBoats = new[] { v1.BoatIndex, v2.BoatIndex };
            Assert(activeBoats.Any(host.Handovers.HasActiveHandover), "Expected the link to merge two previously simulated ships");
            foreach (ushort boat in activeBoats)
            {
                if (!host.Handovers.TryGetActive(boat, out var transfer)) continue;
                var snapshot = transport.Sent.LastOrDefault(p => p.Msg is VesselHandoverSnapshotMsg snap &&
                    snap.BoatIndex == boat && snap.HandoverId == transfer.HandoverId);
                uint expectedSession = transfer.NewLeaderNetId == n1 ? 70u : transfer.NewLeaderNetId == n2 ? 71u : 72u;
                Assert(snapshot.Msg is VesselHandoverSnapshotMsg && snapshot.SessionId == expectedSession,
                    "Expected the current canonical merge snapshot for the new simulator");
                SendModWireMsg(host, snapshot.SessionId, new VesselHandoverCommitMsg
                {
                    BoatIndex = boat, NewEpoch = transfer.NewEpoch, HandoverId = transfer.HandoverId,
                    EngagedAtTick = host.Database.ServerTick,
                });
                Assert(!host.Handovers.HasActiveHandover(boat), "The authenticated new simulator must commit the merge handover");
            }
            host.Tick(tMs + 15000L); // Past 10s split hysteresis, still within 25s lease!
            Assert(host.Clusterer.CurrentBubbles.Values.Any(b => b.SimulatedBoatIndices.Contains(v1.BoatIndex) && b.SimulatedBoatIndices.Contains(v2.BoatIndex)),
                "Active VesselLinkLease must keep two ships > 1350m apart merged in one bubble");

            // Verify release removes the mod-owned dependency immediately,
            // not just when the lease would naturally expire during split hold.
            var edges = new List<HardDependencyEdge>();
            bool IsLink(HardDependencyEdge e) => e.Kind == HardDependencyKind.TowOrMooring &&
                (e.BoatIndexA == v1.BoatIndex && e.BoatIndexB == v2.BoatIndex ||
                 e.BoatIndexA == v2.BoatIndex && e.BoatIndexB == v1.BoatIndex);
            host.ModRouter.CollectActiveHardEdges(tMs + 15000L, edges);
            Assert(edges.Any(IsLink), "Expected a live mod lease before releasing it");
            byte[] relPayload = new byte[8];
            Buffer.BlockCopy(leasePayload, 0, relPayload, 0, 8);
            SendModWireMsg(host, 70u, new BubbleControlEnvelopeMsg
            {
                SubType = (ushort)ModBubbleControlSubType.VesselLinkRelease,
                Payload = relPayload,
            });
            edges.Clear();
            host.ModRouter.CollectActiveHardEdges(tMs + 15000L, edges);
            Assert(!edges.Any(IsLink), "Release must remove the lease before its scheduled expiration");
            host.Tick(tMs + 16000L);
            host.Tick(tMs + 28000L);
            Assert(!host.Clusterer.CurrentBubbles.Values.Any(b => b.SimulatedBoatIndices.Contains(v1.BoatIndex) && b.SimulatedBoatIndices.Contains(v2.BoatIndex)),
                "Releasing VesselLinkLease must allow >1350m ships to split after hold");

            // 5. Router targets (ToBubbleLeader, ToBubbleMembers, ToBoatSimulators, ToAllSessionPeers, ToSpecificPlayer), rate limits, 512B UTF-8 split, 1MB stream burst & handover gate
            long routerClock = Math.Max(host.ClockMs, tMs + 28000L) + 1000L;
            p2.SupportKind = SupportAnchorKind.Vessel;
            p2.SupportVesselId = v1.VesselId;
            host.Tick(routerClock);

            ActiveBubble v1Bubble = host.Clusterer.CurrentBubbles.Values.First(b =>
                b.SimulatedBoatIndices.Contains(v1.BoatIndex) && b.MemberNetIds.Contains(n1) && b.MemberNetIds.Contains(n2));
            uint ldrNet = v1Bubble.LeaderNetId;
            uint memNet = v1Bubble.MemberNetIds.First(m => m != ldrNet);
            uint ldrSid = ldrNet == n1 ? 70u : 71u;
            uint memSid = memNet == n1 ? 70u : 71u;

            // 5a. ToBubbleLeader (member -> leader AND leader -> self)
            transport.Sent.Clear();
            SendModWireMsg(host, memSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToBubbleLeader, ModId = mod.ModId, MessageId = 101, Payload = new byte[] { 1 } });
            SendModWireMsg(host, ldrSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToBubbleLeader, ModId = mod.ModId, MessageId = 102, Payload = new byte[] { 2 } });
            Assert(transport.Sent.Any(p => p.SessionId == ldrSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 101 && rm.PeerNetId == memNet) &&
                   transport.Sent.Any(p => p.SessionId == ldrSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 102 && rm.PeerNetId == ldrNet),
                "Expected ToBubbleLeader delivery for member->leader and leader->self");

            // 5b. ToBubbleMembers (member denied, leader -> member delivered)
            transport.Sent.Clear();
            long dropAuthBefore = host.ModRouter.DroppedByAuthorityCount;
            SendModWireMsg(host, memSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToBubbleMembers, ModId = mod.ModId, MessageId = 103, Payload = new byte[] { 3 } });
            Assert(host.ModRouter.DroppedByAuthorityCount > dropAuthBefore &&
                   !transport.Sent.Any(p => p.Msg is ModPacketReliableMsg rm && rm.MessageId == 103),
                "Non-leader ToBubbleMembers must be dropped by authority");
            SendModWireMsg(host, ldrSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToBubbleMembers, ModId = mod.ModId, MessageId = 104, Payload = new byte[] { 4 } });
            Assert(transport.Sent.Any(p => p.SessionId == memSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 104 && rm.PeerNetId == ldrNet),
                "Leader ToBubbleMembers must deliver to bubble member");

            // 5c. ToBoatSimulators (member -> leader, leader -> member)
            transport.Sent.Clear();
            SendModWireMsg(host, memSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToBoatSimulators, ScopeRef = v1.BoatIndex, BubbleEpoch = v1Bubble.BubbleEpoch, ModId = mod.ModId, MessageId = 105, Payload = new byte[] { 5 } });
            SendModWireMsg(host, ldrSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToBoatSimulators, ScopeRef = v1.BoatIndex, BubbleEpoch = v1Bubble.BubbleEpoch, ModId = mod.ModId, MessageId = 106, Payload = new byte[] { 6 } });
            Assert(transport.Sent.Any(p => p.SessionId == ldrSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 105 && rm.PeerNetId == memNet) &&
                   transport.Sent.Any(p => p.SessionId == memSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 106 && rm.PeerNetId == ldrNet),
                "Expected ToBoatSimulators bidirectional delivery on simulated vessel");

            // 5d. ToAllSessionPeers & ToSpecificPlayer
            transport.Sent.Clear();
            SendModWireMsg(host, ldrSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToAllSessionPeers, ModId = mod.ModId, MessageId = 107, Payload = new byte[] { 7 } });
            SendModWireMsg(host, ldrSid, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToSpecificPlayer, PeerNetId = n3, ModId = mod.ModId, MessageId = 108, Payload = new byte[] { 8 } });
            Assert(transport.Sent.Any(p => p.SessionId == memSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 107) &&
                   transport.Sent.Any(p => p.SessionId == 72u && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 107) &&
                   transport.Sent.Any(p => p.SessionId == 72u && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 108 && rm.PeerNetId == ldrNet) &&
                   !transport.Sent.Any(p => p.SessionId == memSid && p.Msg is ModPacketReliableMsg rm && rm.MessageId == 108),
                "Expected ToAllSessionPeers (all remote) and ToSpecificPlayer (target-only) routing");

            // 5e. Token-bucket rate limit drops excess reliable packets (>30/s burst 2.0 = 60)
            long dropRateBefore = host.ModRouter.DroppedByRateLimitCount;
            for (int rIdx = 0; rIdx < 65; rIdx++)
                SendModWireMsg(host, 72u, new ModPacketReliableMsg { RoutingTarget = ModRoutingTarget.ToAllSessionPeers, ModId = mod.ModId, MessageId = 109, Payload = new byte[] { 1 } });
            Assert(host.ModRouter.DroppedByRateLimitCount > dropRateBefore,
                "Expected >60 synchronous reliable packets to trigger DroppedByRateLimitCount");

            // 5f. Multi-byte UTF-8 JSON split across 512-byte pre-inspect header boundary (Cycle 2A #2)
            routerClock += 3000L;
            host.Tick(routerClock);
            string splitJson = "{\"msg\":\"" + new string('a', 503) + "\u20AC\"}"; // Byte 511..513 holds 3-byte Euro sign
            byte[] splitJsonBytes = Encoding.UTF8.GetBytes(splitJson);
            byte[] splitJsonSha;
            using (var sha = SHA256.Create()) splitJsonSha = sha.ComputeHash(splitJsonBytes);
            transport.Sent.Clear();
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 40u, PeerNetId = n2, Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.Utf8Json, TotalBytes = (uint)splitJsonBytes.Length, HeaderSha256 = splitJsonSha,
                Data = splitJsonBytes.Take(256).ToArray(),
            });
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 40u, PeerNetId = n2, Stage = ModStreamStage.Data,
                MediaKind = ModMediaKind.Utf8Json, TotalBytes = (uint)splitJsonBytes.Length, ChunkIndex = 1,
                Data = splitJsonBytes.Skip(256).ToArray(),
            });
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 40u, PeerNetId = n2, Stage = ModStreamStage.End,
                MediaKind = ModMediaKind.Utf8Json, TotalBytes = (uint)splitJsonBytes.Length,
            });
            Assert(transport.Sent.Any(p => p.SessionId == 71u && p.Msg is ModStreamChunkMsg sc && sc.StreamId == 40u && sc.Stage == ModStreamStage.End) &&
                   !transport.Sent.Any(p => p.Msg is ModStreamChunkMsg ab && ab.StreamId == 40u && ab.Stage == ModStreamStage.Abort),
                "Multi-byte UTF-8 JSON char straddling 512B pre-inspect boundary must forward without false abort");

            // 5g. Max 1 MiB synchronous stream burst fits within StreamFramesPerSecPerPeer=140 / StreamBytesPerSecPerPeer=540KB (Cycle 2A #3)
            routerClock += 3000L;
            host.Tick(routerClock);
            byte[] bigPng = new byte[ModStreamInspector.MaxStreamTotalBytes];
            new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }.CopyTo(bigPng, 0);
            byte[] bigPngSha;
            using (var sha = SHA256.Create()) bigPngSha = sha.ComputeHash(bigPng);
            transport.Sent.Clear();
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 41u, PeerNetId = n2, Stage = ModStreamStage.Begin,
                MediaKind = ModMediaKind.Png, TotalBytes = (uint)bigPng.Length, HeaderSha256 = bigPngSha,
                Data = bigPng.Take(ModStreamInspector.MaxStreamChunkBytes).ToArray(),
            });
            for (int cIdx = 1; cIdx < 128; cIdx++)
            {
                var slice = new byte[ModStreamInspector.MaxStreamChunkBytes];
                Buffer.BlockCopy(bigPng, cIdx * ModStreamInspector.MaxStreamChunkBytes, slice, 0, ModStreamInspector.MaxStreamChunkBytes);
                SendModWireMsg(host, 70u, new ModStreamChunkMsg
                {
                    ModId = mod.ModId, StreamId = 41u, PeerNetId = n2, Stage = ModStreamStage.Data,
                    MediaKind = ModMediaKind.Png, TotalBytes = (uint)bigPng.Length, ChunkIndex = (ushort)cIdx, Data = slice,
                });
            }
            SendModWireMsg(host, 70u, new ModStreamChunkMsg
            {
                ModId = mod.ModId, StreamId = 41u, PeerNetId = n2, Stage = ModStreamStage.End,
                MediaKind = ModMediaKind.Png, TotalBytes = (uint)bigPng.Length,
            });
            Assert(transport.Sent.Any(p => p.SessionId == 71u && p.Msg is ModStreamChunkMsg sc && sc.StreamId == 41u && sc.Stage == ModStreamStage.Begin) &&
                   transport.Sent.Any(p => p.SessionId == 71u && p.Msg is ModStreamChunkMsg sc && sc.StreamId == 41u && sc.Stage == ModStreamStage.End) &&
                   !transport.Sent.Any(p => p.Msg is ModStreamChunkMsg ab && ab.StreamId == 41u && ab.Stage == ModStreamStage.Abort),
                "1 MiB (MaxStreamTotalBytes) synchronous PNG stream burst must complete without rate-limit abort");

            // 5h. Active 2-hop leader handover holds ModStateBaseline(VesselHandover) in StepClustering until VesselHandoverSnapshotMsg (Cycle 2A #1.2)
            host.ModApi.TryWriteState(mod.ModId, ModStateScope.Vessel, 901, v1.VesselId, 0u, "", new byte[] { 0x5A },
                ModVisibility.Public, ModWritePolicy.BubbleLeaderOnly, persistent: true, delete: false, out _);
            PlayerRecord oldLdrPlayer = ldrSid == 70u ? p1 : p2;
            oldLdrPlayer.SupportKind = SupportAnchorKind.Shore;
            oldLdrPlayer.SupportVesselId = Guid.Empty;
            SendModWireMsg(host, ldrSid, new PlayerStateMsg { NetId = ldrNet, Frame = CoordFrame.World, Pos = new Vector3(6000f, 0f, 0f), Rot = Quaternion.identity });
            routerClock += 500L;
            host.Tick(routerClock);
            transport.Sent.Clear();
            routerClock += 10250L;
            host.Tick(routerClock);
            var freeze = transport.Sent.LastOrDefault(p => p.SessionId == ldrSid && p.Msg is VesselHandoverFreezeMsg).Msg as VesselHandoverFreezeMsg;
            Assert(freeze != null && host.Handovers.HasActiveHandover(v1.BoatIndex),
                "Expected StepClustering to initiate active 2-hop VesselHandoverFreeze for boat " + v1.BoatIndex);
            Assert(!transport.Sent.Any(p => p.SessionId == memSid && p.Msg is ModStateBaselineMsg mb && mb.Reason == ModBaselineReason.VesselHandover),
                "StepClustering must NOT emit premature ModStateBaseline(VesselHandover) while Freeze is awaiting snapshot");
            transport.Sent.Clear();
            SendModWireMsg(host, ldrSid, new VesselHandoverSnapshotMsg
            {
                HandoverId = freeze.HandoverId,
                NewEpoch = freeze.NewEpoch,
                BoatIndex = v1.BoatIndex,
                Generation = 1u,
                Tick = 1L,
            });
            Assert(transport.Sent.Any(p => p.SessionId == memSid && p.Msg is ModStateBaselineMsg mb &&
                                           mb.Reason == ModBaselineReason.VesselHandover &&
                                           mb.Entries.Any(e => e.ModId == mod.ModId && e.Scope == ModStateScope.Vessel && e.KeyId == 901)),
                "VesselHandoverSnapshotMsg must emit ModStateBaseline(VesselHandover) to new bubble leader immediately before snapshot forward");
        }
    }

    private static void TestDynamicNet10ServerPluginLoader(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "server-plugin-world");
        string srcDir = Path.Combine(tempRoot, "server-plugin-src");
        string pluginsDir = Path.Combine(worldDir, "server_plugins");
        Directory.CreateDirectory(srcDir);
        Directory.CreateDirectory(pluginsDir);

        string worldServerDll = typeof(WorldServerHost).Assembly.Location;
        Assert(!string.IsNullOrEmpty(worldServerDll) && File.Exists(worldServerDll), "Could not locate SailwindCoop.Server.dll");

        string pluginCs = @"using System;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

public sealed class SmokeServerPlugin : ISailwindServerPlugin, IServerModEndpoint
{
    public const uint SmokeModId = 0x12345678;
    private ISailwindServerContext _ctx;
    private int _joinedCount;
    private int _leftCount;
    public int TargetServerPluginApiVersion => 1;
    public string PluginGuid => ""com.smoke.serverplugin"";
    public string DisplayName => ""Smoke Server Plugin"";
    public string Version => ""1.0.0"";

    public void Initialize(ISailwindServerContext context)
    {
        _ctx = context;
        _ctx.RegisterModEndpoint(""com.smoke.servermod"", 1, this);
    }

    public void Shutdown() { }
    public void OnServerTick(long serverTick, double deltaSeconds) { }

    public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth)
    {
        if (string.Equals(auth.PlayerName, ""BannedByPlugin"", StringComparison.Ordinal))
            return ModHookVerdict.Deny(""Denied by SmokeServerPlugin"");
        return ModHookVerdict.Allow();
    }

    public void OnPeerJoined(PeerSessionSnapshot peer) { _joinedCount++; }
    public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { _leftCount++; }

    public bool OnConsoleOrAdminCommand(AdminCommandContext cmd)
    {
        if (string.Equals(cmd.Command, ""smoke-counts"", StringComparison.OrdinalIgnoreCase))
        {
            cmd.Reply = _joinedCount + "","" + _leftCount;
            return true;
        }
        if (string.Equals(cmd.Command, ""smoke-fault"", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(""Intentional fault for circuit breaker test"");
        if (string.Equals(cmd.Command, ""smoke-ping"", StringComparison.OrdinalIgnoreCase))
        {
            uint modId = ModIdHasher.ComputeModId(""com.smoke.servermod"");
            _ctx.State.TryWriteState(modId, ModStateScope.Global, 42, Guid.Empty, 0u, """", new byte[] { 0x55, 0xAA },
                ModVisibility.Public, ModWritePolicy.ServerPluginOnly, persistent: true, delete: false, out uint rev);
            cmd.Reply = ""smoke-pong rev="" + rev;
            return true;
        }
        return false;
    }

    public void OnModPacket(PeerSessionSnapshot sender, ushort messageId, byte[] payload, bool reliable)
    {
        uint modId = ModIdHasher.ComputeModId(""com.smoke.servermod"");
        _ctx.SendModPacketToPeer(sender.NetId, modId, (ushort)(messageId + 1), new byte[] { 0x7E }, reliable: true);
    }

    public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op)
    {
        if (op.TotalCostOrDelta >= 12345)
            return ModHookVerdict.Deny(""Vetoed by SmokeServerPlugin net="" + op.ActorNetId);
        return ModHookVerdict.Allow();
    }

    public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
    public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();
}";
        File.WriteAllText(Path.Combine(srcDir, "SmokeServerPlugin.cs"), pluginCs, Encoding.UTF8);

        string csproj = $@"<Project Sdk=""Microsoft.NET.Sdk"">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <EnableDefaultCompileItems>false</EnableDefaultCompileItems>
    <OutDir>{pluginsDir}\</OutDir>
    <AppendTargetFrameworkToOutputPath>false</AppendTargetFrameworkToOutputPath>
  </PropertyGroup>
  <ItemGroup>
    <Compile Include=""SmokeServerPlugin.cs"" />
    <Reference Include=""SailwindCoop.Server"">
      <HintPath>{worldServerDll}</HintPath>
      <Private>false</Private>
    </Reference>
  </ItemGroup>
</Project>";
        File.WriteAllText(Path.Combine(srcDir, "SmokeServerPlugin.csproj"), csproj, Encoding.UTF8);

        var psi = new ProcessStartInfo("dotnet", "build \"" + Path.Combine(srcDir, "SmokeServerPlugin.csproj") + "\" -c Release --nologo -v q")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        using (var proc = Process.Start(psi))
        {
            string outStr = proc.StandardOutput.ReadToEnd();
            string errStr = proc.StandardError.ReadToEnd();
            Assert(proc.WaitForExit(60000) && proc.ExitCode == 0,
                "Failed compiling temporary .NET 10 server plugin: " + outStr + "\n" + errStr);
        }

        // Verify path-traversal & // UNC & rooted outside-root rejection first
        foreach (string badDir in new[] { "..\\..\\escape", "//127.0.0.1/share/plugins", Path.Combine(Path.GetTempPath(), "outside_plugins") })
        {
            var badCfg = new ServerConfig { WorldId = "sp-bad", Port = 0, EnableServerPlugins = true, ServerPluginsDirectory = badDir };
            using (var hostBad = new WorldServerHost(worldDir, new ModApiSmokeTransport(), badCfg))
            using (var badLoader = new ServerPluginLoader())
            {
                int badCount = badLoader.LoadFromConfig(hostBad, worldDir);
                Assert(badCount == 0, "Expected unsafe ServerPluginsDirectory '" + badDir + "' to load 0 plugins");
            }
        }

        // Now load cleanly into real WorldServerHost
        var cfg = new ServerConfig { WorldId = "sp-world", WorldName = "ServerPluginWorld", Port = 0, EnableServerPlugins = true, ServerPluginsDirectory = "server_plugins" };
        var transport = new ModApiSmokeTransport();
        var mod = MakeModRec("com.smoke.servermod", ModRequirementPolicy.ClientOptional);
        var idAllowed = IdentityCrypto.GenerateIdentity();
        var idDenied = IdentityCrypto.GenerateIdentity();

        using (var host = new WorldServerHost(worldDir, transport, cfg))
        using (var loader = new ServerPluginLoader())
        {
            int loaded = loader.LoadFromConfig(host, worldDir);
            Assert(loaded == 1 && host.PluginHost.PluginCount == 1, "Expected 1 dynamic .NET 10 plugin loaded, got " + loaded);

            host.Database.GetOrCreatePlayer(idAllowed.PlayerId, "AllowedSailor", "");
            host.Database.GetOrCreatePlayer(idDenied.PlayerId, "BannedByPlugin", "");

            // 1. OnPeerAuthenticating deny + pre-Playing disconnect must NOT trigger OnPeerLeft
            AuthenticateModClient(host, transport, 80u, idDenied, "BannedByPlugin", new[] { mod }, out bool rejByPlugin);
            Assert(rejByPlugin, "Expected OnPeerAuthenticating to reject BannedByPlugin");
            host.OnPeerConnected(82u, "203.0.113.82:5000");
            SendModWireMsg(host, 82u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = cfg.WorldId,
                PlayerName = "EarlyDrop",
                IdentityPubKey = idAllowed.PublicKey,
            });
            var ackEarly0 = transport.Sent.Last(p => p.SessionId == 82u && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] sigEarly = IdentityCrypto.Sign(idAllowed.PrivateKey,
                IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, idAllowed.PublicKey, ackEarly0.ChallengeOrAck));
            SendModWireMsg(host, 82u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = cfg.WorldId,
                PlayerName = "EarlyDrop",
                IdentityPubKey = idAllowed.PublicKey,
                AuthSignature = sigEarly,
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                Capabilities = Array.Empty<ModCapabilityEntry>(),
                ClientModApis = new[] { mod },
            });
            transport.Sent.Clear();
            host.OnPeerDisconnected(82u, "pre-catchup-abort");
            Assert(host.ExecuteAdminCommand("smoke-counts") == "0,0",
                "Disconnecting before CatchUpAck/Playing must NOT fire OnPeerJoined or OnPeerLeft (got " + host.ExecuteAdminCommand("smoke-counts") + ")");
            Assert(!transport.Sent.Any(p => p.Msg is ModStateDeltaMsg dm && dm.ModId == ModStateStore.SystemPeerDirectoryModId),
                "Disconnecting before Playing must NOT broadcast PeerDirectory delete delta");

            // 2. Join allowed sailor + verify endpoint echo & ServerPluginOnly delta emission
            uint netOk = AuthenticateModClient(host, transport, 81u, idAllowed, "AllowedSailor", new[] { mod }, out bool rejOk);
            Assert(!rejOk && netOk != 0u, "AllowedSailor should join");

            string cmdReply = host.ExecuteAdminCommand("smoke-ping");
            Assert(cmdReply.Contains("smoke-pong rev=1"), "Expected plugin admin command reply, got: " + cmdReply);
            Assert(transport.Sent.Any(p => p.SessionId == 81u && p.Msg is ModStateDeltaMsg dm &&
                                           dm.ModId == mod.ModId && dm.Entries.Any(e => (e.DeltaFlags & ModStateDeltaFlags.FromServerPlugin) != 0 && e.KeyId == 42)),
                "Expected FromServerPlugin state delta pushed to connected peer");

            // 3. ToWorldServer custom packet handled by IServerModEndpoint
            transport.Sent.Clear();
            SendModWireMsg(host, 81u, new ModPacketReliableMsg
            {
                RoutingTarget = ModRoutingTarget.ToWorldServer,
                ModId = mod.ModId,
                MessageId = 10,
                Payload = new byte[] { 1 },
            });
            Assert(transport.Sent.Any(p => p.SessionId == 81u && p.Msg is ModPacketReliableMsg reply && reply.MessageId == 11 && reply.Payload.SequenceEqual(new byte[] { 0x7E })),
                "Expected IServerModEndpoint to reply via SendModPacketToPeer");

            // 4. OnBeforeEconomyOp veto + ActorNetId + TransferWallet validation ordering check
            var ecoVerdict = host.Economy.ApplyBalanceAdjustment(idAllowed.PlayerId, Guid.NewGuid(), 0, 12345, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            string vetoText = ecoVerdict.ResultPayload != null ? Encoding.UTF8.GetString(ecoVerdict.ResultPayload) : "";
            Assert(ecoVerdict.Status != (byte)OperationReceiptStatus.Applied && vetoText.Contains("net=" + netOk),
                "Expected OnBeforeEconomyOp hook to receive ActorNetId=" + netOk + " and veto (got: " + vetoText + ")");
            var transferFundsErr = host.Economy.TransferWallet(idAllowed.PlayerId, idDenied.PlayerId, Guid.NewGuid(), 0, 12345, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            string transferText = transferFundsErr.ResultPayload != null ? Encoding.UTF8.GetString(transferFundsErr.ResultPayload) : "";
            Assert(!transferText.Contains("Vetoed by SmokeServerPlugin"),
                "Expected TransferWallet validation (offline/funds) to run before OnBeforeEconomyOp hook");

            // 5. Fault circuit breaker suspends plugin after > 50 errors in 5s
            for (int f = 0; f < 52; f++)
                host.ExecuteAdminCommand("smoke-fault");
            var infos = host.PluginHost.GetPluginInfos();
            Assert(infos.Length == 1 && infos[0].Suspended && infos[0].ErrorCount == 51,
                $"Expected faulted plugin Suspended after 51 faults (suspended={infos.FirstOrDefault()?.Suspended}, errs={infos.FirstOrDefault()?.ErrorCount})");

            host.PluginHost.ShutdownAll();
            loader.Dispose();
        }
    }

    internal static void TestServerPluginApiV2AndWorldMapPlugin(string tempRoot)
    {
        string repoRoot = null;
        var probeDir = new DirectoryInfo(AppContext.BaseDirectory);
        while (probeDir != null)
        {
            if (File.Exists(Path.Combine(probeDir.FullName, "ServerPlugins", "WorldMap", "SailwindWorldMap.ServerPlugin.csproj")))
            {
                repoRoot = probeDir.FullName;
                break;
            }
            probeDir = probeDir.Parent;
        }
        Assert(!string.IsNullOrEmpty(repoRoot), "Could not locate SailwindWorldMap.ServerPlugin.csproj repository root");

        string pluginProj = Path.Combine(repoRoot, "ServerPlugins", "WorldMap", "SailwindWorldMap.ServerPlugin.csproj");
        string pluginOutDir = Path.Combine(tempRoot, "plugin_build");
        Directory.CreateDirectory(pluginOutDir);
        string builtDll = Path.Combine(pluginOutDir, "SailwindWorldMap.ServerPlugin.dll");
        var buildPsi = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        buildPsi.ArgumentList.Add("build");
        buildPsi.ArgumentList.Add(pluginProj);
        buildPsi.ArgumentList.Add("-c");
        buildPsi.ArgumentList.Add("Release");
        buildPsi.ArgumentList.Add("-p:SailwindServerContractsDllPath=" + typeof(SailwindCoop.Server.Contracts.IServerPlugin).Assembly.Location);
        buildPsi.ArgumentList.Add("-p:OutDir=" + pluginOutDir.Replace('\\', '/') + "/");
        buildPsi.ArgumentList.Add("-p:SkipServerBinCopy=true");
        buildPsi.ArgumentList.Add("--nologo");
        buildPsi.ArgumentList.Add("-v");
        buildPsi.ArgumentList.Add("q");
        using (var proc = Process.Start(buildPsi))
        {
            string outStr = proc.StandardOutput.ReadToEnd();
            string errStr = proc.StandardError.ReadToEnd();
            Assert(proc.WaitForExit(60000) && proc.ExitCode == 0,
                "Failed compiling SailwindWorldMap.ServerPlugin: " + outStr + "\n" + errStr);
        }
        Assert(File.Exists(builtDll), "Missing SailwindWorldMap.ServerPlugin.dll at " + builtDll);

        string worldDir = Path.Combine(tempRoot, "worldmap-plugin-world");
        string pluginsDir = Path.Combine(worldDir, "server_plugins");
        Directory.CreateDirectory(pluginsDir);
        File.Copy(builtDll, Path.Combine(pluginsDir, "SailwindWorldMap.ServerPlugin.dll"), overwrite: true);

        var cfg = new ServerConfig
        {
            WorldId = "wm-world",
            WorldName = "WorldMapSmokeWorld",
            Port = 0,
            EnableServerPlugins = true,
            ServerPluginsDirectory = "server_plugins",
            UseRealStarterWorld = true,
        };
        var transport = new ModApiSmokeTransport();
        var ecoCaps = new[]
        {
            new ModCapabilityEntry
            {
                Guid = "DogEggz.EconomyOverhaul",
                Version = "1.1.0",
                FeatureFlags = (ulong)(ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul),
            },
        };
        var idSailor = IdentityCrypto.GenerateIdentity();

        using (var host = new WorldServerHost(worldDir, transport, cfg))
        using (var loader = new ServerPluginLoader())
        {
            int loaded = loader.LoadFromConfig(host, worldDir);
            Assert(loaded == 1 && host.PluginHost.PluginCount == 1, "Expected WorldMap plugin loaded cleanly");

            Dictionary<string, object> panelStatus = host.BuildPanelStatusObject("running", 7777, 10, "0.13.0");
            Assert((bool)panelStatus["enableServerPlugins"], "Panel status should report enableServerPlugins=true");
            var loadedList = panelStatus["loadedServerPlugins"] as List<object>;
            Assert(loadedList != null && loadedList.Count == 1 &&
                   loadedList[0] is Dictionary<string, object> pi &&
                   Equals(pi["guid"], "com.sailwind.worldmap") &&
                   Equals(pi["apiVersion"], 1) &&
                   Equals(pi["faulted"], false),
                "Panel status should include com.sailwind.worldmap (apiVersion=1, faulted=false) in loadedServerPlugins");

            string dataDir = Path.Combine(worldDir, "plugin_data", "com.sailwind.worldmap");
            string atlasPath = Path.Combine(dataDir, "atlas.json");
            string posPath = Path.Combine(dataDir, "positions.json");
            string ecoPath = Path.Combine(dataDir, "economy.json");
            Assert(File.Exists(atlasPath) && File.Exists(posPath) && File.Exists(ecoPath),
                "WorldMap plugin must write initial atlas.json, positions.json, and economy.json on Initialize");

            using (var atlasDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(atlasPath)))
            {
                Assert(atlasDoc.RootElement.GetProperty("ports").GetArrayLength() == 32,
                    "Expected 32 active vanilla Sailwind ports in atlas.json");
                Assert(atlasDoc.RootElement.GetProperty("goods").GetArrayLength() == 63,
                    "Expected 63 vanilla Sailwind trade goods in atlas.json");
            }

            using (var initEcoDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(ecoPath)))
            {
                string initSrc = initEcoDoc.RootElement.GetProperty("sources").GetString() ?? "";
                Assert(!initSrc.Contains("DatabaseMarkets"), "Unmutated synthetic starter Database.Markets must not leak into initial economy.json, got: " + initSrc);
                Assert(initEcoDoc.RootElement.GetProperty("ports").GetArrayLength() == 0,
                    "Expected 0 synthetic starter ports in initial economy.json");
            }

            // Verify zero-idle-write behavior when viewer.lease does not exist
            string idlePosBefore = File.ReadAllText(posPath, Encoding.UTF8);
            VesselRecord starterVessel = host.Database.Vessels.Values.First();
            float origX = starterVessel.RealPos.x;
            starterVessel.RealPos = new Vector3(origX + 777f, starterVessel.RealPos.y, starterVessel.RealPos.z);
            long tMs = host.ClockMs;
            for (int i = 1; i <= 5; i++)
                host.Tick(tMs + i * 1000L);
            string idlePosAfter = File.ReadAllText(posPath, Encoding.UTF8);
            Assert(string.Equals(idlePosBefore, idlePosAfter, StringComparison.Ordinal),
                "WorldMap plugin must NOT rewrite positions.json while viewer.lease is absent/idle");

            // Now activate viewer.lease + live player + vessel motion + Economy Overhaul + WAL BuyShopItem
            File.WriteAllText(Path.Combine(dataDir, "viewer.lease"), "", Encoding.UTF8);
            uint netSailor = AuthenticateModClient(host, transport, 91u, idSailor, "Navigator", Array.Empty<ModRegistrationRecord>(), out bool rej, ecoCaps);
            Assert(!rej && netSailor != 0u, "Navigator should join cleanly");

            starterVessel.RealPos = new Vector3(12345.5f, 0f, -23456.75f);
            float yaw45 = (float)(Math.PI / 4.0);
            starterVessel.Rot = new Quaternion(0f, (float)Math.Sin(yaw45 * 0.5), 0f, (float)Math.Cos(yaw45 * 0.5));
            starterVessel.LinearVel = new Vector3(3.0f, 0f, 4.0f); // 5 m/s -> ~9.72 knots

            // Move tick >= 250ms first so BubbleClusterer creates a bubble & sets EconomyLeader, then send EconomyStateMsg
            tMs += 6000L;
            host.Tick(tMs);
            SendModWireMsg(host, 91u, new PlayerStateMsg
            {
                NetId = netSailor,
                Tick = host.Database.ServerTick,
                Frame = CoordFrame.World,
                BoatIndex = starterVessel.BoatIndex,
                Pos = starterVessel.RealPos,
                Rot = starterVessel.Rot,
                HeadRot = starterVessel.Rot,
            });
            tMs += 500L;
            host.Tick(tMs);
            SendModWireMsg(host, 91u, new EnvStateMsg
            {
                Tick = host.CurrentLogicMsExternal(),
                Wind = new Vector3(7.5f, 0f, -4.25f),
                BaseWind = new Vector3(7.5f, 0f, -4.25f),
                WindRot = Quaternion.identity,
            });
            SendModWireMsg(host, 91u, new EconomyStateMsg
            {
                AckSeq = 0u,
                VanillaStock = false,
                HasFx = true,
                FxDay = 7,
                Rates = new[] { 1.0, 0.25, 0.5, 2.0 },
                Closes = new[] { 1.0, 0.24, 0.51, 1.95 },
                HasDemand = true,
                Events = new[] { new MarketEvent { Id = 101, Demand = 0, Producer = 15, Good = 28, StartDay = 5, Amount = 12f, Added = 4f } },
                Ports = new[] { new MarketPort { Port = 0, Bonus = 0.2f, Supply = new[] { 0f, 42f, 15.5f } } },
            });

            host.Database.Players[idSailor.PlayerId].Currencies[0] = 500;
            var shopRec = host.Economy.BuyShopItem(idSailor.PlayerId, Guid.NewGuid(), 1, "chandlery", 0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out _);
            Assert(shopRec.Status == (byte)OperationReceiptStatus.Applied, "Expected BuyShopItem to commit in smoke world");
            var wDeltaRec = host.Economy.ApplyBalanceAdjustment(idSailor.PlayerId, Guid.NewGuid(), 0, -25, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), WalOpKind.WalletDelta);
            Assert(wDeltaRec.Status == (byte)OperationReceiptStatus.Applied, "Expected WalletDelta balance adjustment to commit in smoke world");

            for (int i = 1; i <= 6; i++)
                host.Tick(tMs + i * 1000L);

            using (var posDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(posPath)))
            {
                var vesselsArr = posDoc.RootElement.GetProperty("vessels");
                Assert(vesselsArr.GetArrayLength() >= 1, "Expected vessel in positions.json");
                var v0 = vesselsArr[0];
                Assert(Math.Abs(v0.GetProperty("x").GetDouble() - 12345.5) < 1.0, "Expected updated vessel X in positions.json");
                Assert(Math.Abs(v0.GetProperty("headingDeg").GetDouble() - 45.0) < 2.0, "Expected ~45 deg heading in positions.json");
                Assert(v0.GetProperty("speedKnots").GetDouble() > 9.0, "Expected speedKnots > 9 in positions.json");
                Assert(v0.GetProperty("hasWind").GetBoolean(), "Expected hasWind=true on simulated vessel in positions.json");
                Assert(Math.Abs(v0.GetProperty("windX").GetDouble() - 7.5) < 0.01 &&
                       Math.Abs(v0.GetProperty("windZ").GetDouble() - (-4.25)) < 0.01,
                    "Expected vessel live wind vector (7.5, -4.25) in positions.json");

                var bubblesArr = posDoc.RootElement.GetProperty("bubbles");
                Assert(bubblesArr.GetArrayLength() >= 1, "Expected active bubble in positions.json");
                var b0 = bubblesArr[0];
                Assert(b0.GetProperty("hasWind").GetBoolean(), "Expected hasWind=true on active bubble in positions.json");
                Assert(Math.Abs(b0.GetProperty("windX").GetDouble() - 7.5) < 0.01 &&
                       Math.Abs(b0.GetProperty("windZ").GetDouble() - (-4.25)) < 0.01,
                    "Expected bubble live wind vector (7.5, -4.25) in positions.json");

                var playersArr = posDoc.RootElement.GetProperty("players");
                bool foundOnline = false;
                foreach (var pEl in playersArr.EnumerateArray())
                {
                    if (pEl.GetProperty("name").GetString() == "Navigator" && pEl.GetProperty("isOnline").GetBoolean())
                        foundOnline = true;
                }
                Assert(foundOnline, "Expected online player Navigator in positions.json");
            }

            SendModWireMsg(host, 91u, new MarketQuotesMsg
            {
                MarketRevision = 1, Port = 0, CurrencyIndex = 2, Buy = new[] { 0, 112, 80 }, Sell = new[] { 56, 103, 75 },
            });
            // Spoofed/corrupt wind (> 250 m/s) must be rejected without overwriting valid bubble wind
            SendModWireMsg(host, 91u, new EnvStateMsg
            {
                Tick = host.CurrentLogicMsExternal(),
                Wind = new Vector3(1e9f, 0f, 1e9f),
                BaseWind = new Vector3(1e9f, 0f, 1e9f),
                WindRot = Quaternion.identity,
            });
            for (int i = 7; i <= 9; i++)
                host.Tick(tMs + i * 1000L);
            using (var spoofPosDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(posPath)))
            {
                var v0 = spoofPosDoc.RootElement.GetProperty("vessels")[0];
                var b0 = spoofPosDoc.RootElement.GetProperty("bubbles")[0];
                Assert(v0.GetProperty("hasWind").GetBoolean() &&
                       Math.Abs(v0.GetProperty("windX").GetDouble() - 7.5) < 0.01 &&
                       Math.Abs(v0.GetProperty("windZ").GetDouble() - (-4.25)) < 0.01 &&
                       b0.GetProperty("hasWind").GetBoolean() &&
                       Math.Abs(b0.GetProperty("windX").GetDouble() - 7.5) < 0.01 &&
                       Math.Abs(b0.GetProperty("windZ").GetDouble() - (-4.25)) < 0.01,
                    "Out-of-range EnvState wind (1e9) must be rejected without clobbering valid (7.5, -4.25) wind");
            }

            // Advance past 15s LiveWindTtlMs without fresh EnvStateMsg -> live wind expires to false
            File.WriteAllText(Path.Combine(dataDir, "viewer.lease"), "", Encoding.UTF8);
            for (int i = 10; i <= 22; i += 2)
                host.Tick(tMs + i * 1000L);
            using (var expiredPosDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(posPath)))
            {
                var v0 = expiredPosDoc.RootElement.GetProperty("vessels")[0];
                var b0 = expiredPosDoc.RootElement.GetProperty("bubbles")[0];
                Assert(!v0.GetProperty("hasWind").GetBoolean() &&
                       v0.GetProperty("windX").GetDouble() == 0.0 &&
                       v0.GetProperty("windZ").GetDouble() == 0.0 &&
                       !b0.GetProperty("hasWind").GetBoolean() &&
                       b0.GetProperty("windX").GetDouble() == 0.0 &&
                       b0.GetProperty("windZ").GetDouble() == 0.0,
                    "Bubble and vessel live wind must expire to hasWind=false once LiveWindTtlMs (15s) elapses");
            }

            using (var ecoDoc = System.Text.Json.JsonDocument.Parse(File.ReadAllBytes(ecoPath)))
            {
                string srcText = ecoDoc.RootElement.GetProperty("sources").GetString() ?? "";
                Assert(srcText.Contains("EconomyOverhaul"), "Expected EconomyOverhaul in economy.json sources, got: " + srcText);
                foreach (var portEl in ecoDoc.RootElement.GetProperty("ports").EnumerateArray())
                {
                    int pid = portEl.GetProperty("portIndex").GetInt32();
                    Assert(pid != 2 && pid != 3,
                        "Unmutated synthetic starter port " + pid + " must not leak into economy.json");
                }
                var livePort = ecoDoc.RootElement.GetProperty("ports").EnumerateArray().Single(p => p.GetProperty("portIndex").GetInt32() == 0);
                Assert(livePort.GetProperty("quoteUtcMs").GetInt64() > 0 && livePort.GetProperty("quoteCurrencyIndex").GetInt32() == 2 &&
                    livePort.GetProperty("buyPrices")[1].GetInt32() == 112 && livePort.GetProperty("sellPrices")[0].GetInt32() == 56,
                    "WorldMap must export current buy and sell quotes by good index");
                Assert(ecoDoc.RootElement.GetProperty("demandEvents").GetArrayLength() == 1, "Expected 1 demand event in economy.json");
                var tradesArr = ecoDoc.RootElement.GetProperty("recentTrades");
                Assert(tradesArr.GetArrayLength() >= 2 &&
                       tradesArr[0].GetProperty("opKind").GetString() == "ShopBuy" &&
                       tradesArr[1].GetProperty("opKind").GetString() == "WalletDelta" &&
                       tradesArr[1].GetProperty("portId").GetInt32() == -1,
                    "Expected ShopBuy and WalletDelta (portId=-1) recorded in economy.json recentTrades");
            }

            string cmdReply = host.ExecuteAdminCommand("worldmap status");
            Assert(cmdReply.Contains("viewerActive=True", StringComparison.OrdinalIgnoreCase), "Expected worldmap console command reply, got: " + cmdReply);
            string resetReply = host.ExecuteAdminCommand("worldmap reset-atlas");
            Assert(resetReply.Contains("reset", StringComparison.OrdinalIgnoreCase), "Expected worldmap reset-atlas reply, got: " + resetReply);

            host.PluginHost.ShutdownAll();
            loader.Dispose();
        }
    }

    private static void TestSprint1ModPlatformHardening(string tempRoot)
    {
        // 1. ServerConfig JSON round-trip for new Sprint 1 flags
        var cfgRoundTrip = new ServerConfig
        {
            WorldId = "sprint1-cfg",
            AllowUnsupportedDedicatedMods = true,
            AutoRequireSharedClientMods = true,
            EnforceSimulationConfigs = true,
            ClientConfigsDirectory = "client_configs",
        };
        ServerConfig parsedCfg = ServerConfig.FromJson(cfgRoundTrip.ToJson());
        Assert(parsedCfg.AllowUnsupportedDedicatedMods &&
               parsedCfg.AutoRequireSharedClientMods &&
               parsedCfg.EnforceSimulationConfigs &&
               parsedCfg.ClientConfigsDirectory == "client_configs",
            "Expected Sprint 1 ServerConfig fields to survive JSON round-trip");

        // 2. ModApiStore: block 0x53574550, WAL persistence for TryWriteState & PruneMod, delete deltas, SMA1 warning log
        string walWorldDir = Path.Combine(tempRoot, "sprint1-modapi-wal");
        Directory.CreateDirectory(walWorldDir);
        var walCfg = new ServerConfig { WorldId = "sprint1-wal", WorldName = "Sprint1Wal", ShareMods = false };
        var idClient = IdentityCrypto.GenerateIdentity();
        var mod = MakeModRec("com.smoke.sprint1", ModRequirementPolicy.ClientOptional, schema: 1);

        var t1 = new ModApiSmokeTransport();
        using (var host1 = new WorldServerHost(walWorldDir, t1, walCfg))
        {
            uint net1 = AuthenticateModClient(host1, t1, 101u, idClient, "Sprint1Sailor", new[] { mod }, out bool rej1);
            Assert(!rej1 && net1 != 0u, "Client should authenticate cleanly");

            // Public TryWriteState must reject SystemServerEndpointsModId (0x53574550)
            bool sysWrite = host1.ModApi.TryWriteState(
                WorldServerHost.SystemServerEndpointsModId,
                ModStateScope.Global,
                1,
                Guid.Empty,
                0u,
                "",
                new byte[] { 1, 2, 3 },
                ModVisibility.Public,
                ModWritePolicy.ServerPluginOnly,
                persistent: false,
                delete: false,
                out _);
            Assert(!sysWrite, "Public ModStateStore.TryWriteState must reject SystemServerEndpointsModId (0x53574550)");

            // Persistent TryWriteState must persist into WAL (survive crash without checkpoint)
            bool okWrite = host1.ModApi.TryWriteState(
                mod.ModId,
                ModStateScope.Global,
                77,
                Guid.Empty,
                0u,
                "",
                new byte[] { 0xDE, 0xAD, 0xBE, 0xEF },
                ModVisibility.Public,
                ModWritePolicy.ServerPluginOnly,
                persistent: true,
                delete: false,
                out uint writeRev);
            Assert(okWrite && writeRev == 1u, "Expected persistent plugin TryWriteState to succeed with rev=1");

            // Simulate crash without writing a checkpoint
            host1.SimulateCrashDispose();
        }

        // Reopen world -> WAL replay must restore key 77!
        var t2 = new ModApiSmokeTransport();
        using (var host2 = new WorldServerHost(walWorldDir, t2, walCfg))
        {
            Assert(host2.ModApi.TryGetGlobal(mod.ModId, 77, out byte[] restoredVal, out uint restoredRev) &&
                   restoredRev == 1u &&
                   restoredVal.SequenceEqual(new byte[] { 0xDE, 0xAD, 0xBE, 0xEF }),
                "Persistent TryWriteState must survive crash via WAL replay");

            uint net2 = AuthenticateModClient(host2, t2, 102u, idClient, "Sprint1Sailor", new[] { mod }, out bool rej2);
            Assert(!rej2 && net2 != 0u, "Client should reconnect cleanly");
            t2.Sent.Clear();

            // PruneMod must refuse system mod IDs
            Assert(host2.ModApi.PruneMod("0x53574550") == 0, "PruneMod must refuse SystemServerEndpointsModId");

            // PruneMod must remove entry, emit delete delta to online client, AND persist deletion to WAL
            int pruned = host2.ModApi.PruneMod("com.smoke.sprint1");
            Assert(pruned == 1 && !host2.ModApi.TryGetGlobal(mod.ModId, 77, out _, out _),
                "PruneMod should delete key 77 in memory");
            Assert(t2.Sent.Any(p => p.SessionId == 102u && p.Msg is ModStateDeltaMsg dm &&
                                    dm.ModId == mod.ModId &&
                                    dm.Entries.Any(e => e.KeyId == 77 && (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0)),
                "PruneMod must broadcast Deleted delta to online clients");

            // Reserved packet guard on plugin context: 0xFB10/0xFB11 and SystemServerEndpointsModId must be dropped
            t2.Sent.Clear();
            var dummyPlugin = new Sprint1ReservedPacketProbePlugin(mod.ModId, net2);
            host2.RegisterServerPlugin(dummyPlugin);
            dummyPlugin.FireReservedPackets();
            Assert(!t2.Sent.Any(p => p.Msg is ModPacketReliableMsg rm &&
                                     (rm.MessageId == ModConsumable.RequestId ||
                                      rm.MessageId == ModConsumable.ResponseId ||
                                      rm.ModId == WorldServerHost.SystemServerEndpointsModId)),
                "Server plugin SendModPacketToPeer/BroadcastModPacket must block 0xFB10/0xFB11 and 0x53574550");
            Assert(t2.Sent.Any(p => p.Msg is ModPacketReliableMsg rm && rm.ModId == mod.ModId && rm.MessageId == 777),
                "Server plugin SendModPacketToPeer must still deliver normal mod packets");

            host2.SimulateCrashDispose();
        }

        // Reopen again -> WAL replay must keep key 77 pruned!
        var t3 = new ModApiSmokeTransport();
        using (var host3 = new WorldServerHost(walWorldDir, t3, walCfg))
        {
            Assert(!host3.ModApi.TryGetGlobal(mod.ModId, 77, out _, out _),
                "PruneMod deletion must survive crash via WAL replay");
        }

        // Corrupt SMA1 sidecar must log warning instead of silent swallow
        var corruptDb = WorldDatabase.CreateStarterWorld("sprint1-corrupt-sma1", 0);
        corruptDb.Sidecars[ModStateStore.SidecarKey] = new byte[] { 0x31, 0x41, 0x4D, 0x53, 1, 0, 0, 0, 0xFF, 0xFF, 0xFF, 0xFF };
        var smaLogs = new List<string>();
        _ = new ModStateStore(corruptDb, log: msg => smaLogs.Add(msg));
        Assert(smaLogs.Any(m => m.Contains("CRC mismatch", StringComparison.OrdinalIgnoreCase)),
            "Corrupt SMA1 sidecar must emit a warning log (got: " + string.Join("; ", smaLogs) + ")");

        // 3. Unsupported Dedicated mod policy + expanded IsKnownOptionalInventory
        var blockCfg = new ServerConfig { PinFirstClientMods = true, AllowUnsupportedDedicatedMods = false };
        var blockCoord = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("sprint1-unsupported", 0), blockCfg);
        var terraHello = new HelloExtMsg
        {
            Capabilities = new[] { new ModCapabilityEntry { Guid = "com.terraincognita", Version = "1.0.0", FeatureFlags = 0UL } },
        };
        Assert(!blockCoord.EvaluateCapabilities(terraHello, blockCfg, out RejectReason unsupRej, out string unsupDetail, out _, commitPins: false) &&
               unsupRej == RejectReason.ModVersionMismatch &&
               unsupDetail.Contains("Terra Incognita", StringComparison.OrdinalIgnoreCase),
            "Unsupported Dedicated mod Terra Incognita must be rejected by default");

        var allowCfg = new ServerConfig { PinFirstClientMods = false, AllowUnsupportedDedicatedMods = true };
        Assert(blockCoord.EvaluateCapabilities(terraHello, allowCfg, out _, out _, out _, commitPins: false),
            "AllowUnsupportedDedicatedMods=true must allow Terra Incognita");

        var explicitReqCfg = new ServerConfig { PinFirstClientMods = false, AllowUnsupportedDedicatedMods = false };
        explicitReqCfg.RequiredModGuids.Add("com.terraincognita");
        Assert(blockCoord.EvaluateCapabilities(terraHello, explicitReqCfg, out _, out _, out _, commitPins: false),
            "Explicit RequiredModGuids entry must override unsupported Dedicated mod block");

        // Zero-feature local client mods must not be pinned by PinFirstClientMods
        var optDb = WorldDatabase.CreateStarterWorld("sprint1-optional-local", 0);
        var optCoord = new ServerModCompatCoordinator(optDb, blockCfg);
        var localModsHello = new HelloExtMsg
        {
            Capabilities = new[]
            {
                new ModCapabilityEntry { Guid = "com.DogEggz.sailwind.freecameraandcollision", Version = "1.0.0" },
                new ModCapabilityEntry { Guid = "DogEggz.Moorlinefix", Version = "1.0.0" },
                new ModCapabilityEntry { Guid = "com.nandbrew.nandcommand", Version = "1.0.0" },
                new ModCapabilityEntry { Guid = "com.nandbrew.bettertables", Version = "1.0.0" },
                new ModCapabilityEntry { Guid = "com.skeptic043.sailwind.voyagerecorder", Version = "1.0.0" },
                new ModCapabilityEntry { Guid = "com.skeptic043.sailwind.newbeginnings", Version = "1.0.0" },
            },
        };
        Assert(optCoord.EvaluateCapabilities(localModsHello, blockCfg, out _, out _, out var optPinned, commitPins: true) &&
               optPinned.Length == 0,
            "Zero-feature built-in local client mods must not be pinned by PinFirstClientMods (got " + optPinned.Length + ")");

        // 4. Standalone Dedicated SimulationSettings reading from client_configs/
        string cfgRoot = Path.Combine(tempRoot, "sprint1-client-configs");
        string clientConfigsDir = Path.Combine(cfgRoot, "client_configs");
        Directory.CreateDirectory(clientConfigsDir);
        File.WriteAllText(Path.Combine(clientConfigsDir, "com.raddude.climate.cfg"),
            "# Climate config\n[Settings]\nDays In A Year = 365\nEnable Custom Winds = true\n", Encoding.UTF8);
        File.WriteAllText(Path.Combine(clientConfigsDir, ModCatalog.NandFixesGuid + ".cfg"),
            "Recovery Fix = false\n[]\nBoat Collider Fix = true\nTrade Fix = true\nTrade Fix = false\n" +
            "trade fix = true\nmap fix = false\nCrane Fix = false\nCrane Fix = invalid\nSpin Fix = true\n" +
            "Ambient Occlusion fog fix = true\n[Settings]\nTrade Fix = true\n", Encoding.UTF8);
        var simCfg = new ServerConfig
        {
            WorldId = "sprint1-simcfg",
            WorldName = "SimCfgWorld",
            ConfigFilePath = Path.Combine(cfgRoot, "server.config.json"),
            EnforceSimulationConfigs = true,
            ShareMods = false,
        };
        var sharing = new ServerModSharing(simCfg, Path.Combine(cfgRoot, "world"));
        ModSetting[] manifestSettings = sharing.BuildManifestSettings("SimCfgWorld", "");
        Assert(ModCatalog.SettingValue(manifestSettings, DedicatedManifestMeta.MetaGuid, DedicatedManifestMeta.Section, DedicatedManifestMeta.EnforceSettingsKey) == "true",
            "Expected EnforceSimulationConfigs metadata flag in manifest settings");
        Assert(ModCatalog.SettingValue(manifestSettings, ModCatalog.ClimateGuid, "Settings", "Days In A Year") == "365" &&
               ModCatalog.SettingValue(manifestSettings, ModCatalog.ClimateGuid, "Settings", "Enable Custom Winds") == "true",
            "Expected standalone ServerModSharing to read BepInEx .cfg entries from client_configs/");
        Assert(manifestSettings.Count(row => row.Guid == ModCatalog.NandFixesGuid) == 4 &&
               ModCatalog.SettingValue(manifestSettings, ModCatalog.NandFixesGuid, "", "Crane Fix") == "true" &&
               ModCatalog.SettingValue(manifestSettings, ModCatalog.NandFixesGuid, "", "Map Fix") == null &&
               ModCatalog.SettingValue(manifestSettings, ModCatalog.NandFixesGuid, "", "Recovery Fix") == "false" &&
               ModCatalog.SettingValue(manifestSettings, ModCatalog.NandFixesGuid, "", "Boat Collider Fix") == "true" &&
               ModCatalog.SettingValue(manifestSettings, ModCatalog.NandFixesGuid, "", "Trade Fix") == "false" &&
               ModCatalog.CompareSettings(manifestSettings, new[] { new ModSetting
               { Guid = ModCatalog.NandFixesGuid, Section = "", Key = "Trade Fix", Value = "true" } }).Count == 1,
            "NANDFixes should compare only shared keys of the empty section, with or without its [] header, as BepInEx reads them");
        void CheckNandOffer(ServerModSharing source, bool filesOffered)
        {
            var offer = new ModManifestMsg
            {
                Settings = source.BuildManifestSettings("NAND", ""),
                FilesOffered = source.IsShareEnabled,
            };
            Assert(offer.TryGetPages(out var pages), "cannot page NANDFixes offer");
            var writer = new NetDataWriter();
            pages.Last().Serialize(writer);
            var received = (ModManifestMsg)Protocol.ReadBody(MsgType.ModManifest, new NetDataReader(writer.CopyData()));
            Assert(received != null && received.FilesOffered == filesOffered &&
                received.Settings.Any(s => s.Guid == ModCatalog.NandFixesGuid && s.Section == "" && s.Key == "Trade Fix") &&
                ModCatalog.SettingValue(received.Settings, DedicatedManifestMeta.MetaGuid, DedicatedManifestMeta.Section,
                    DedicatedManifestMeta.EnforceSettingsKey) == "true", "NANDFixes offer lost [] or enforcement in transit");
            var local = new ModSetting { Guid = ModCatalog.NandFixesGuid, Section = "", Key = "Trade Fix", Value = "True" };
            var diff = ModCatalog.CompareSettings(received.Settings, new[] { local }).Single();
            string reason = ModCatalog.DescribeSetting(diff);
            Assert(reason.Contains("NANDFixes") && reason.Contains("Trade Fix") && reason.Contains("[]") &&
                reason.Contains("host false, you True"), "missing NANDFixes join diagnostic: " + reason);
            local.Value = "False";
            Assert(ModCatalog.CompareSettings(received.Settings, new[] { local }).Count == 0,
                "BepInEx boolean casing must not cause rejection");
        }
        CheckNandOffer(sharing, false);
        var embedded = new ServerModSharing(simCfg, Path.Combine(cfgRoot, "embedded"));
        embedded.ConfigureExplicitHostPlugins(cfgRoot, () => new List<LoadedPlugin>(), () => Array.Empty<string>(),
            () => true, () => manifestSettings.Where(row => row.Guid == ModCatalog.NandFixesGuid).ToList());
        CheckNandOffer(embedded, true);
        // The shipping server advertises its version even when client_mods is empty.
        // A known optional mod must neither trigger an unknown-mod refusal nor
        // lose the standalone settings in that metadata-only handshake.
        simCfg.ServerModVersion = "0.20.2";
        simCfg.UseRealStarterWorld = false;
        simCfg.ShareMods = true;
        var nandWire = new ModApiSmokeTransport();
        using (var nandHost = new WorldServerHost(Path.Combine(cfgRoot, "optional"), nandWire, simCfg))
        {
            uint sid = 0;
            foreach (string policy in new[] { ServerConfig.UnknownModsAllow, ServerConfig.UnknownModsRefuse })
            {
                simCfg.UnknownModPolicy = policy;
                var offer = ConnectWithMods(nandHost, nandWire, simCfg.WorldId, ++sid, true, null,
                    new[] { ModCatalog.NandFixesGuid });
                Assert(offer != null && offer.FilesOffered && string.IsNullOrEmpty(ExtractDedicatedBlockingProblem(offer)) &&
                    !DedicatedManifestMeta.ReadUnknownMods(offer.Settings).Any() &&
                    ModCatalog.SettingValue(offer.Settings, ModCatalog.NandFixesGuid, "", "Trade Fix") == "false",
                    "optional NANDFixes metadata-only join failed with policy " + policy);
                SendModWireMsg(nandHost, sid, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
                Assert(nandWire.Sent.Any(p => p.SessionId == sid && p.Msg is HelloExtAckMsg ack &&
                    ack.Mode != 0 && ack.AssignedNetId != 0), "optional NANDFixes refused for " + policy);
            }
        }
        var nand = new HelloExtMsg { Capabilities = new[] {
            new ModCapabilityEntry { Guid = ModCatalog.NandFixesGuid, Version = "1.5.0" } } };
        var nandCfg = new ServerConfig { PinFirstClientMods = false };
        Assert(KnownMods.Contains(ModCatalog.NandFixesGuid) && !KnownMods.IsClientOnly(ModCatalog.NandFixesGuid) &&
               blockCoord.EvaluateCapabilities(nand, nandCfg, out _, out _, out _, commitPins: false),
            "NANDFixes is a known shared client mod and needs no unknown-mod override");
        nandCfg.RequiredModGuids.Add(ModCatalog.NandFixesGuid + "@1.5.0");
        Assert(blockCoord.EvaluateCapabilities(nand, nandCfg, out _, out _, out _, commitPins: false) &&
               !blockCoord.EvaluateCapabilities(new HelloExtMsg(), nandCfg, out _, out _, out _, commitPins: false),
            "Required NANDFixes must be present");
        nand.Capabilities[0].Version = "1.4.4";
        Assert(!blockCoord.EvaluateCapabilities(nand, nandCfg, out _, out _, out _, commitPins: false),
            "Required NANDFixes version was ignored");

        // 5. ServerPluginLoader fail-closed on malformed .plugin.json
        string badPlugRoot = Path.Combine(tempRoot, "sprint1-bad-manifest");
        string badPlugDir = Path.Combine(badPlugRoot, "server_plugins");
        Directory.CreateDirectory(badPlugDir);
        // Copy WorldMap plugin DLL alongside a corrupt .plugin.json
        string serverOutDir = Path.GetDirectoryName(typeof(WorldServerHost).Assembly.Location);
        string worldMapDll = Path.Combine(serverOutDir, "SailwindWorldMap.ServerPlugin.dll");
        if (!File.Exists(worldMapDll))
            worldMapDll = Path.Combine(serverOutDir, "server_plugins", "SailwindWorldMap.ServerPlugin.dll");
        if (File.Exists(worldMapDll))
        {
            string dstDll = Path.Combine(badPlugDir, "BadManifestPlugin.dll");
            File.Copy(worldMapDll, dstDll, overwrite: true);
            File.WriteAllText(Path.ChangeExtension(dstDll, ".plugin.json"), "{ invalid json !!!", Encoding.UTF8);
            var badPlugCfg = new ServerConfig
            {
                WorldId = "sprint1-bad-plug",
                EnableServerPlugins = true,
                ServerPluginsDirectory = "server_plugins",
            };
            var loaderLogs = new List<string>();
            using (var badHost = new WorldServerHost(Path.Combine(badPlugRoot, "world"), new ModApiSmokeTransport(), badPlugCfg))
            using (var badLoader = new ServerPluginLoader())
            {
                int loaded = badLoader.LoadFromConfig(badHost, badPlugRoot, msg => loaderLogs.Add(msg));
                Assert(loaded == 0 && badHost.V4PluginCount == 0,
                    "ServerPluginLoader must fail-closed and skip DLL when .plugin.json is malformed (loaded=" + loaded + ")");
                Assert(loaderLogs.Any(m => m.Contains("Rejected invalid manifest", StringComparison.OrdinalIgnoreCase)),
                    "Expected clear rejection log for malformed .plugin.json");
            }
        }
    }

    private sealed class Sprint1ReservedPacketProbePlugin : ISailwindServerPlugin
    {
        private readonly uint _modId;
        private readonly uint _targetNetId;
        private ISailwindServerContext _ctx;

        public Sprint1ReservedPacketProbePlugin(uint modId, uint targetNetId)
        {
            _modId = modId;
            _targetNetId = targetNetId;
        }

        public int TargetServerPluginApiVersion => 3;
        public string PluginGuid => "com.smoke.sprint1.probe";
        public string DisplayName => "Sprint1 Probe";
        public string Version => "1.0.0";
        public void Initialize(ISailwindServerContext context) => _ctx = context;
        public void Shutdown() { }
        public void OnServerTick(long serverTick, double deltaSeconds) { }
        public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
        public void OnPeerJoined(PeerSessionSnapshot peer) { }
        public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }
        public bool OnConsoleOrAdminCommand(AdminCommandContext cmd) => false;
        public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();

        public void FireReservedPackets()
        {
            _ctx.SendModPacketToPeer(_targetNetId, _modId, ModConsumable.RequestId, new byte[] { 1 });
            _ctx.SendModPacketToPeer(_targetNetId, _modId, ModConsumable.ResponseId, new byte[] { 2 });
            _ctx.SendModPacketToPeer(_targetNetId, WorldServerHost.SystemServerEndpointsModId, 1, new byte[] { 3 });
            _ctx.BroadcastModPacket(_modId, ModConsumable.ResponseId, new byte[] { 4 });
            _ctx.BroadcastModPacket(WorldServerHost.SystemServerEndpointsModId, 1, new byte[] { 5 });
            _ctx.SendModPacketToPeer(_targetNetId, _modId, 777, new byte[] { 6 });
        }
    }

    private static void TestSprint2CompatMultiBubbleAndBaselines(string tempRoot)
    {
        var db = WorldDatabase.CreateStarterWorld("sprint2-compat", 0);
        var cfg = new ServerConfig { WorldId = "sprint2-compat" };
        var coord = new ServerModCompatCoordinator(db, cfg);
        var transport = new ModApiSmokeTransport();

        // 1. Fresh world with empty SailCustomization / SailDamage sidecars must NOT emit wiping baselines
        var initialBase = coord.BuildBaselineMessages(ModFeatures.SailCustomization | ModFeatures.SailDamage, Guid.Empty, 1u);
        Assert(!initialBase.Any(b => b.Message is SailPaintMsg || b.Message is SailDamageMsg),
            "Empty SailCustomization/SailDamage sidecars must not emit wiping baselines");

        var leaderA = new ModCompatSenderContext
        {
            SessionId = 1u, NetId = 10u, PlayerId = Guid.NewGuid(), BubbleId = 1u, IsBubbleLeader = true, IsPlaying = true,
            ModFeatures = ModFeatures.SailCustomization | ModFeatures.SailDamage | ModFeatures.Climate |
                          ModFeatures.Leopard | ModFeatures.SailwindRadio | ModFeatures.BetterNpcBoats |
                          ModFeatures.FurstMate | ModFeatures.TentandPlank | ModFeatures.Clothesline | ModFeatures.BetterStoves,
        };
        var leaderB = new ModCompatSenderContext
        {
            SessionId = 2u, NetId = 20u, PlayerId = Guid.NewGuid(), BubbleId = 2u, IsBubbleLeader = true, IsPlaying = true,
            ModFeatures = leaderA.ModFeatures,
        };
        var peers = new[] { leaderA, leaderB };
        var tarpRoutes = new Dictionary<ushort,uint>();
        foreach (var p in peers)
        {
            ushort index = (ushort)(30+p.BubbleId);
            var v = new VesselRecord { VesselId=Guid.NewGuid(), OwnerCrewId=Guid.NewGuid(), BoatIndex=index };
            db.Vessels.Add(v.VesselId,v); db.VesselByBoatIndex[index]=v.VesselId; tarpRoutes[index]=p.BubbleId;
        }
        void Route(ServerModCompatCoordinator compat) => compat.OnActiveBubblesChanged(new uint[]{1,2},
            null,transport,peers,boatRoutes:tarpRoutes);
        Route(coord);

        // Once published, SailPaint & SailDamage baselines DO emit and survive reload
        Assert(coord.HandleModMessage(new SailPaintMsg { Key = "mast:0", Paint = "blue" }, leaderA, transport, peers), "SailPaint accepted");
        Assert(coord.HandleModMessage(new SailDamageMsg { Entries = new[] { new SailDamageEntry { Key = "sail:0", Values = Enumerable.Repeat(0.5f, SailDamageEntry.ValueCount).ToArray() } } }, leaderA, transport, peers), "SailDamage accepted");
        var populatedBase = coord.BuildBaselineMessages(ModFeatures.SailCustomization | ModFeatures.SailDamage, Guid.Empty, 1u);
        Assert(populatedBase.Any(b => b.Message is SailPaintMsg sp && sp.BaselineEnd) &&
               populatedBase.Any(b => b.Message is SailDamageMsg sd && sd.ReplaceAll && sd.Entries.Length == 1),
            "Populated SailPaint/SailDamage must emit baselines");

        // 2. Climate enforces IsEconomyAuthoritySender
        coord.SetPrimaryEconomyLeader(leaderA.NetId);
        var climateMsg = new ClimateStateMsg { Day = db.GameDay, Tick = 100L, Cells = Array.Empty<ClimateCellState>(), PressureSystems = Array.Empty<Vector3>() };
        Assert(!coord.HandleModMessage(climateMsg, leaderB, transport, peers), "Non-economy leaderB must not publish Climate");
        Assert(coord.HandleModMessage(climateMsg, leaderA, transport, peers), "Primary economy leaderA must publish Climate");

        // 3. Leopard CarriageMove/CannonFired/CutterState updates ReadyMask, live cutter pose, and survives reload
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CarriageMove, Index = 3, Flag = true }, leaderA, transport, peers), "CarriageMove ready");
        var leoBase1 = coord.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 1u).Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.Kind == LeopardEventKind.Snapshot);
        Assert((leoBase1.ReadyMask & (1UL << 3)) != 0UL, "CarriageMove must set ReadyMask bit 3");
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CannonFired, Index = 3 }, leaderA, transport, peers), "CannonFired");
        var leoBase2 = coord.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 1u).Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.Kind == LeopardEventKind.Snapshot);
        Assert((leoBase2.ReadyMask & (1UL << 3)) != 0UL, "CannonFired must preserve ReadyMask bit 3 (cannon stays run out after recoil)");
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CarriageMove, Index = 3, Flag = false }, leaderA, transport, peers), "CarriageMove stow");
        var leoBase3 = coord.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 1u).Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.Kind == LeopardEventKind.Snapshot);
        Assert((leoBase3.ReadyMask & (1UL << 3)) == 0UL, "CarriageMove stow must clear ReadyMask bit 3");
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Index = 0, Flag = true, X = 10f, Y = 1f, Z = 20f }, leaderA, transport, peers), "Discrete CutterState launch");
        byte[] sidecarAfterLaunch = db.Sidecars[ServerModCompatCoordinator.SidecarLeopard].ToArray();
        transport.Sent.Clear();
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Index = 1, Flag = true, ReadyMask = 9001UL, X = 15f, Y = 1f, Z = 25f }, leaderA, transport, peers), "Transient CutterState pose");
        var leoBase4 = coord.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 1u).Select(b => b.Message).OfType<LeopardStateMsg>().Single(m => m.Kind == LeopardEventKind.Snapshot);
        Assert(leoBase4.Flag && Math.Abs(leoBase4.X - 15f) < 0.01f && Math.Abs(leoBase4.Z - 25f) < 0.01f && leoBase4.Index == 0,
            "Transient cutter pose must update live baseline position without setting transient flag on snapshot");
        Assert(db.Sidecars[ServerModCompatCoordinator.SidecarLeopard].SequenceEqual(sidecarAfterLaunch),
            "Transient 10 Hz cutter pose must not rewrite SidecarLeopard on disk");

        // 4. BetterNpcBoats per-bubble isolation + no sidecar persistence
        Assert(coord.HandleModMessage(new FishingBoatStateMsg { Boats = new[] { new FishingBoatEntry { SceneIndex = 1, RealPos = new Vector3(1, 0, 1) } } }, leaderA, transport, peers), "FishingBoats A");
        Assert(coord.HandleModMessage(new FishingBoatStateMsg { Boats = new[] { new FishingBoatEntry { SceneIndex = 2, RealPos = new Vector3(9, 0, 9) } } }, leaderB, transport, peers), "FishingBoats B");
        Assert(!db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarFishingBoats), "FishingBoats must not write sidecar at 5 Hz");
        var fbA = coord.BuildBaselineMessages(ModFeatures.BetterNpcBoats, Guid.Empty, 1u).Select(b => b.Message).OfType<FishingBoatStateMsg>().Single();
        var fbB = coord.BuildBaselineMessages(ModFeatures.BetterNpcBoats, Guid.Empty, 2u).Select(b => b.Message).OfType<FishingBoatStateMsg>().Single();
        Assert(fbA.Boats[0].SceneIndex == 1 && fbB.Boats[0].SceneIndex == 2, "FishingBoats must isolate per bubble");

        // 5. Multi-bubble Pet, Tarp, Clothesline + ItemDetails (Hammock & OvenDoor) persistence across reload
        Assert(coord.HandleModMessage(new PetStateMsg { Data = PetWorld(31,65) }, leaderA, transport, peers), "Pet A");
        Assert(coord.HandleModMessage(new PetStateMsg { Data = PetWorld(32,66) }, leaderB, transport, peers), "Pet B");
        Assert(coord.HandleModMessage(new TarpStateMsg { Payload = TarpWorld(TarpShape(31,0,"tarp-bubble-A")) }, leaderA, transport, peers), "Tarp A");
        Assert(coord.HandleModMessage(new TarpStateMsg { Payload = TarpWorld(TarpShape(32,0,"tarp-bubble-B")) }, leaderB, transport, peers), "Tarp B");
        Assert(coord.HandleModMessage(new ClotheslineStateMsg { Lines = new[] { new ClotheslineStateMsg.Line { HookA = 10, HookB = 11, Items = Array.Empty<ClotheslineStateMsg.Hung>() } } }, leaderA, transport, peers), "Clothesline A");
        Assert(coord.HandleModMessage(new ClotheslineStateMsg { Lines = new[] { new ClotheslineStateMsg.Line { HookA = 20, HookB = 21, Items = Array.Empty<ClotheslineStateMsg.Hung>() } } }, leaderB, transport, peers), "Clothesline B");

        db.Items[501u] = new ItemRecord { ItemId = 501u, PrefabIndex = 100, Placement = ItemPlacementKind.WorldShore, LocalPos = new Vector3(5, 1, 5), LocalRot = Quaternion.identity, Health = 1f, Amount = 1f, ItemRevision = 3u, ParentItemId = 99u, ExtraValues = new[] { 42.5f } };
        coord.RecordCompatItemDetails(501u, new ItemDetails { Hammock = "hammock:v1:mast", OvenDoor = 2 });
        coord.RecordCompatItemDetails(999u, new ItemDetails { Hammock = "", OvenDoor = 0 });
        Assert(!coord.TryGetCompatItemDetails(999u, out _, out _), "Unhung empty hammock must not allocate compat item details");

        // Reload coordinator from database sidecars
        var reloaded = new ServerModCompatCoordinator(db, cfg);
        Route(reloaded);
        var petA = reloaded.BuildBaselineMessages(ModFeatures.FurstMate, Guid.Empty, 1u).Select(b => b.Message).OfType<PetStateMsg>().Single();
        var petB = reloaded.BuildBaselineMessages(ModFeatures.FurstMate, Guid.Empty, 2u).Select(b => b.Message).OfType<PetStateMsg>().Single();
        Assert(petA.Data.SequenceEqual(PetWorld(31,65)) && petB.Data.SequenceEqual(PetWorld(32,66)), "Distinct vessel pet snapshots must survive reload");
        var tarpA = reloaded.BuildBaselineMessages(ModFeatures.TentandPlank, Guid.Empty, 1u).Select(b => b.Message).OfType<TarpStateMsg>().Single();
        var tarpB = reloaded.BuildBaselineMessages(ModFeatures.TentandPlank, Guid.Empty, 2u).Select(b => b.Message).OfType<TarpStateMsg>().Single();
        Assert(tarpA.Payload.Contains("tarp-bubble-A") && tarpB.Payload.Contains("tarp-bubble-B"), "Distinct vessel tarp sets must survive reload");
        var clMerged = reloaded.BuildBaselineMessages(ModFeatures.Clothesline, Guid.Empty, 0u).Select(b => b.Message).OfType<ClotheslineStateMsg>().Single();
        Assert(clMerged.Lines.Length == 2, "Merged Clothesline sidecar must preserve lines from both bubbles (got " + clMerged.Lines.Length + ")");
        Assert(!reloaded.BuildBaselineMessages(ModFeatures.BetterNpcBoats, Guid.Empty, 1u).Any(b => b.Message is FishingBoatStateMsg),
            "FishingBoats must not replay stale boats after reload");
        var itemDetMsg = reloaded.BuildBaselineMessages(ModFeatures.BetterStoves, Guid.Empty, 1u).Select(b => b.Message).OfType<ItemStateMsg>().Single(m => m.InstanceId == 501);
        Assert(itemDetMsg.Details.Hammock == "hammock:v1:mast" && itemDetMsg.Details.OvenDoor == 2 &&
               itemDetMsg.CrateId == 99 && itemDetMsg.Extras != null && itemDetMsg.Extras.Length == 1 && itemDetMsg.Extras[0] == 42.5f,
            "Persisted ItemDetails (Hammock + OvenDoor) must survive reload and preserve CrateId/Extras");
    }

    private sealed class Sprint3BProbePlugin : SailwindCoop.Server.Contracts.ServerPluginBase, SailwindCoop.Server.Contracts.IServerModEndpointV4
    {
        public SailwindCoop.Server.Contracts.IPluginContext Ctx { get; private set; }
        public const string ClientGuid = "com.smoke.sprint3b.client";
        public void RegisterClientSchema() => Ctx.ModNet.RegisterEndpoint(ClientGuid, 2, this);
        public void OnModPacket(SailwindCoop.Server.Contracts.PeerSnapshot sender, ushort messageId, byte[] payload, bool reliable) { }

        public readonly List<SailwindCoop.Server.Contracts.ItemSpawnedEvent> Spawned = new List<SailwindCoop.Server.Contracts.ItemSpawnedEvent>();
        public readonly List<SailwindCoop.Server.Contracts.ItemDespawnedEvent> Despawned = new List<SailwindCoop.Server.Contracts.ItemDespawnedEvent>();
        public readonly List<SailwindCoop.Server.Contracts.ItemTransferredEvent> Transferred = new List<SailwindCoop.Server.Contracts.ItemTransferredEvent>();
        public readonly List<SailwindCoop.Server.Contracts.SleepWarpCompletedEvent> SleepWarps = new List<SailwindCoop.Server.Contracts.SleepWarpCompletedEvent>();

        public override SailwindCoop.Server.Contracts.PluginMetadata Metadata => new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.smoke.sprint3b.probe",
            DisplayName = "Sprint3B Probe",
            Version = "1.0.0",
            ApiVersion = 1,
            RequestedPermissions = SailwindCoop.Server.Contracts.PluginPermission.All,
        };

        public override void OnLoad(SailwindCoop.Server.Contracts.IPluginContext context)
        {
            Ctx = context;
            context.Events.Subscribe<SailwindCoop.Server.Contracts.ItemSpawnedEvent>(e => Spawned.Add(e));
            context.Events.Subscribe<SailwindCoop.Server.Contracts.ItemDespawnedEvent>(e => Despawned.Add(e));
            context.Events.Subscribe<SailwindCoop.Server.Contracts.ItemTransferredEvent>(e => Transferred.Add(e));
            context.Events.Subscribe<SailwindCoop.Server.Contracts.SleepWarpCompletedEvent>(e => SleepWarps.Add(e));
        }
    }

    private static void TestSprint3BServerContractsV41(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "sprint3b_v41_" + Guid.NewGuid().ToString("N"));
        var cfg = new ServerConfig { WorldId = "sprint3b-v41", EnableServerPlugins = true };
        var transport = new ModApiSmokeTransport();
        var idA = IdentityCrypto.GenerateIdentity();
        uint probeModId = ModIdHasher.ComputeModId(Sprint3BProbePlugin.ClientGuid);

        using (var host = new WorldServerHost(worldDir, transport, cfg))
        {
            var plugin = new Sprint3BProbePlugin();
            host.RegisterServerPluginV4(plugin);
            var ctx = plugin.Ctx;
            Assert(ctx != null, "V4 plugin must initialize");

            // 1. HasCompatibleClient
            var clientMods = new[]
            {
                new ModRegistrationRecord
                {
                    ModGuid = Sprint3BProbePlugin.ClientGuid,
                    DisplayName = "Sprint3B Client",
                    ModVersion = "1.0.0",
                    ModId = probeModId,
                    SchemaVersion = 2,
                    Requirement = ModRequirementPolicy.ClientOptional,
                }
            };
            uint netA = AuthenticateModClient(host, transport, 701u, idA, "Sailor3B", clientMods, out bool rej);
            Assert(!rej && netA != 0u, "Client should authenticate");
            Assert(ctx.ModNet.HasCompatibleClient(netA, probeModId, 1), "Schema 2 must satisfy minSchema 1");
            Assert(ctx.ModNet.HasCompatibleClient(netA, probeModId, 2), "Schema 2 must satisfy minSchema 2");
            Assert(!ctx.ModNet.HasCompatibleClient(netA, probeModId, 3), "Schema 2 must NOT satisfy minSchema 3");
            Assert(!ctx.ModNet.HasCompatibleClient(netA, ModIdHasher.ComputeModId("com.smoke.missing"), 1), "Missing mod must return false");

            // 2. SubmitTransaction (multi-op atomic CAS + WAL) & EnumerateKeys
            var tx1 = new[]
            {
                new SailwindCoop.Server.Contracts.ModStateWriteOpSpec
                {
                    Scope = SailwindCoop.Server.Contracts.ContractModStateScope.Global,
                    KeyId = 10,
                    Value = new byte[] { 1, 2, 3 },
                    ExpectedRevision = 0u,
                    Persistent = true,
                },
                new SailwindCoop.Server.Contracts.ModStateWriteOpSpec
                {
                    Scope = SailwindCoop.Server.Contracts.ContractModStateScope.Scene,
                    KeyId = 11,
                    SceneKey = "port_alankh",
                    Value = new byte[] { 9, 8 },
                    ExpectedRevision = 0u,
                    Persistent = true,
                },
            };
            // Without a registered endpoint the server writer defaults to schema 1.
            // It must not seize the active schema-2 peer's empty namespace.
            Assert(!ctx.State.SubmitTransaction(probeModId, tx1, out var deniedRevisions, out string schemaError) &&
                   deniedRevisions.Length == 0 && schemaError.Contains("schema") && ctx.State.EnumerateKeys(probeModId).Count == 0,
                "A schema-1 server transaction must not publish into the active schema-2 namespace");
            plugin.RegisterClientSchema();
            Assert(ctx.State.SubmitTransaction(probeModId, tx1, out uint[] revs1, out string txErr1) && revs1.Length == 2,
                "SubmitTransaction must commit 2 ops: " + txErr1);
            var allKeys = ctx.State.EnumerateKeys(probeModId);
            Assert(allKeys.Count == 2, "EnumerateKeys must return 2 keys, got " + allKeys.Count);
            var sceneKeys = ctx.State.EnumerateKeys(probeModId, SailwindCoop.Server.Contracts.ContractModStateScope.Scene);
            Assert(sceneKeys.Count == 1 && sceneKeys[0].SceneKey == "port_alankh" && sceneKeys[0].KeyId == 11,
                "EnumerateKeys(Scene) must filter cleanly");

            // CAS conflict must roll back entire batch (op0 valid, op1 stale)
            var txConflict = new[]
            {
                new SailwindCoop.Server.Contracts.ModStateWriteOpSpec
                {
                    Scope = SailwindCoop.Server.Contracts.ContractModStateScope.Global,
                    KeyId = 10,
                    Value = new byte[] { 7 },
                    ExpectedRevision = revs1[0],
                    Persistent = true,
                },
                new SailwindCoop.Server.Contracts.ModStateWriteOpSpec
                {
                    Scope = SailwindCoop.Server.Contracts.ContractModStateScope.Scene,
                    KeyId = 11,
                    SceneKey = "port_alankh",
                    Value = new byte[] { 7 },
                    ExpectedRevision = 999u,
                    Persistent = true,
                },
            };
            Assert(!ctx.State.SubmitTransaction(probeModId, txConflict, out _, out string conflictErr) && conflictErr.Contains("CAS conflict"),
                "Stale CAS op must fail transaction");
            Assert(ctx.State.TryGetGlobal(probeModId, 10, out byte[] afterConflict, out uint revAfterConflict) &&
                   revAfterConflict == revs1[0] && afterConflict.Length == 3,
                "Failed CAS transaction must not partially mutate op 0");

            // Reserved system ModId must be rejected
            Assert(!ctx.State.SubmitTransaction(WorldServerHost.SystemServerEndpointsModId, tx1, out _, out _),
                "SubmitTransaction must reject SystemServerEndpointsModId");

            // 3. ItemSpawnedEvent, ItemTransferredEvent, ItemDespawnedEvent via IItemMutationService
            Guid ownerB = Guid.NewGuid();
            Assert(ctx.Items.SpawnItem(100, SailwindCoop.Server.Contracts.ContractItemPlacementKind.WorldShore,
                Guid.Empty, new SailwindCoop.Server.Contracts.WorldVec3(1f, 2f, 3f), SailwindCoop.Server.Contracts.WorldQuat.Identity,
                idA.PlayerId, Guid.Empty, out uint spawnedId, out string spErr), "SpawnItem failed: " + spErr);
            Assert(plugin.Spawned.Count == 1 && plugin.Spawned[0].ItemId == spawnedId &&
                   plugin.Spawned[0].SourcePluginGuid == "com.smoke.sprint3b.probe", "ItemSpawnedEvent must fire");

            Assert(ctx.Items.SetItemOwner(spawnedId, ownerB, Guid.Empty, (byte)ItemAccessMode.Personal, out string owErr), "SetItemOwner failed: " + owErr);
            Assert(plugin.Transferred.Count == 1 && plugin.Transferred[0].ItemId == spawnedId &&
                   plugin.Transferred[0].OldOwnerPlayerId == idA.PlayerId && plugin.Transferred[0].NewOwnerPlayerId == ownerB,
                "ItemTransferredEvent must fire with old/new owners");

            Assert(ctx.Items.DespawnItem(spawnedId, out string dsErr), "DespawnItem failed: " + dsErr);
            Assert(plugin.Despawned.Count == 1 && plugin.Despawned[0].ItemId == spawnedId && plugin.Despawned[0].Reason == "PluginDespawn",
                "ItemDespawnedEvent must fire on despawn");

            // Verify HasCompatibleClient rejects non-Playing peer & SendRpcRequest rejects oversized/reserved payloads immediately
            bool threwOversized = false;
            try
            {
                ctx.ModNet.SendRpcRequest(100u, probeModId, 42, new byte[ModPacketReliableMsg.MaxPayloadBytes], _ => { });
            }
            catch (ArgumentException) { threwOversized = true; }
            Assert(threwOversized, "SendRpcRequest must reject oversized payloads before scheduling timers");

            bool threwReserved = false;
            try
            {
                ctx.ModNet.SendRpcRequest(100u, probeModId, ModConsumable.RequestId, new byte[1], _ => { });
            }
            catch (ArgumentException) { threwReserved = true; }
            Assert(threwReserved, "SendRpcRequest must reject reserved ModConsumable message IDs");

            // Deleting a previously persistent key with persistent:false must still log to WAL so it does not resurrect
            Assert(ctx.State.TryWriteState(probeModId, SailwindCoop.Server.Contracts.ContractModStateScope.Global, 12,
                Guid.Empty, 0u, "", new byte[] { 0x55 }, SailwindCoop.Server.Contracts.ContractModVisibility.Public,
                SailwindCoop.Server.Contracts.ContractModWritePolicy.ServerPluginOnly, persistent: true, delete: false, out _),
                "Write persistent key 12");
            Assert(ctx.State.TryWriteState(probeModId, SailwindCoop.Server.Contracts.ContractModStateScope.Global, 12,
                Guid.Empty, 0u, "", Array.Empty<byte>(), SailwindCoop.Server.Contracts.ContractModVisibility.Public,
                SailwindCoop.Server.Contracts.ContractModWritePolicy.ServerPluginOnly, persistent: false, delete: true, out _),
                "Delete persistent key 12 with persistent:false");
        }

        // Reload world and verify WAL durability of SubmitTransaction and persistent:false deletion
        using (var host2 = new WorldServerHost(worldDir, new ModApiSmokeTransport(), cfg))
        {
            // The reloaded WAL still belongs to schema 2; only a matching endpoint can read it.
            Assert(!host2.ModApi.TryGetGlobal(probeModId, 10, out _, out _), "The default schema-1 reader cannot see schema-2 state");
            var reloadedPlugin = new Sprint3BProbePlugin();
            host2.RegisterServerPluginV4(reloadedPlugin);
            reloadedPlugin.RegisterClientSchema();
            Assert(host2.ModApi.TryGetGlobal(probeModId, 10, out byte[] reloadedVal, out uint reloadedRev) &&
                   reloadedVal.Length == 3 && reloadedVal[0] == 1 && reloadedRev > 0u,
                "SubmitTransaction WAL write must survive server restart");
            Assert(!host2.ModApi.TryGetGlobal(probeModId, 12, out _, out _),
                "Deleting a persistent key with persistent:false must not resurrect after WAL replay");
        }
    }

    private sealed class Sprint4AtomicPlugin : SailwindCoop.Server.Contracts.ServerPluginBase
    {
        public SailwindCoop.Server.Contracts.IPluginContext Ctx { get; private set; }
        private readonly SailwindCoop.Server.Contracts.PluginPermission _perms;
        public Sprint4AtomicPlugin(SailwindCoop.Server.Contracts.PluginPermission perms) { _perms = perms; }
        public override SailwindCoop.Server.Contracts.PluginMetadata Metadata => new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.smoke.sprint4.atomic",
            DisplayName = "Sprint4 Atomic",
            Version = "1.0.0",
            ApiVersion = 1,
            RequestedPermissions = _perms,
        };
        public override void OnLoad(SailwindCoop.Server.Contracts.IPluginContext context) => Ctx = context;
    }

    private static void TestSprint4CatalogOverridesAndAtomicRegistrar(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "sprint4_catalog_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worldDir);

        // 1. sails-catalog.override.json + items-catalog.override.json collision detection & combined pin
        File.WriteAllText(Path.Combine(worldDir, "items-catalog.override.json"),
            "{\"items\":[{\"prefabIndex\":25001,\"name\":\"Custom Compass\",\"category\":\"nav\",\"isContainer\":false}]}",
            Encoding.UTF8);
        File.WriteAllText(Path.Combine(worldDir, "sails-catalog.override.json"),
            "{\"sails\":[{\"sailPrefabIndex\":25001,\"name\":\"Colliding Gaff\",\"category\":\"gaff\",\"priceGold\":500,\"region\":0},{\"sailPrefabIndex\":25002,\"name\":\"Clean Gaff\",\"category\":\"gaff\",\"priceGold\":650,\"region\":1}]}",
            Encoding.UTF8);

        var cfg = new ServerConfig { WorldId = "sprint4-catalog", EnableServerPlugins = true };
        string pin1;
        var logs = new List<string>();
        using (var host = new WorldServerHost(worldDir, new ModApiSmokeTransport(), cfg))
        {
            Assert(host.SailCatalog != null && host.SailCatalog.Count == 2, "Expected 2 sails from sails-catalog.override.json");
            Assert(host.SailCatalog.TryGetSail(25002, out var gaff) && gaff.Name == "Clean Gaff" && gaff.PriceGold == 650,
                "Expected Clean Gaff entry in SailCatalog");
            Assert(host.CatalogOverrides != null && host.CatalogOverrides.HasAnyOverride &&
                   !string.IsNullOrEmpty(host.CatalogOverrides.CombinedPinHex) &&
                   !string.IsNullOrEmpty(host.CatalogOverrides.ItemsDigestHex) &&
                   !string.IsNullOrEmpty(host.CatalogOverrides.SailsDigestHex),
                "CatalogOverrides must compute per-catalog and combined SHA-256 digests");
            Assert(host.CatalogOverrides.Issues.Length == 1 && host.CatalogOverrides.Issues[0].Contains("25001"),
                "CatalogOverrideGuard must detect sail/item prefab #25001 collision");
            pin1 = host.CatalogOverrides.CombinedPinHex;
            Assert(host.Database.Sidecars.TryGetValue(CatalogOverrideGuard.SidecarCatalogOverridesPin, out byte[] storedPin) &&
                   Encoding.UTF8.GetString(storedPin) == pin1,
                "Combined catalog override pin must be persisted in world sidecar");
            var manifestSettings = host.ModSharing.BuildManifestSettings("sprint4-catalog", "");
            Assert(manifestSettings.Any(s =>
                string.Equals(s.Guid, DedicatedManifestMeta.MetaGuid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Key, DedicatedManifestMeta.CatalogOverridesPinKey, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(s.Value, pin1, StringComparison.Ordinal)),
                "Manifest settings must advertise CatalogOverridesPinKey matching CombinedPinHex");

            // 2. IPluginContext.AtomicCatalog permission + provider namespace guard
            var deniedPlugin = new Sprint4AtomicPlugin(SailwindCoop.Server.Contracts.PluginPermission.WorldRead);
            host.RegisterServerPluginV4(deniedPlugin);
            bool threwDenied = false;
            try
            {
                deniedPlugin.Ctx.AtomicCatalog.Submit(new SailwindCoop.Server.Contracts.Atomics.AtomicProviderPack(
                    "com.smoke.sprint4.atomic", 1, "1.0.5"));
            }
            catch (UnauthorizedAccessException) { threwDenied = true; }
            Assert(threwDenied, "AtomicCatalog.Submit must require PluginPermission.CatalogAuthoring");
        }

        // Verify valid CatalogAuthoring plugin + foreign ProviderId rejection + override pin change warning
        File.WriteAllText(Path.Combine(worldDir, "sails-catalog.override.json"),
            "{\"sails\":[{\"sailPrefabIndex\":25002,\"name\":\"Clean Gaff v2\",\"category\":\"gaff\",\"priceGold\":700,\"region\":1}]}",
            Encoding.UTF8);
        using (var host2 = new WorldServerHost(worldDir, new ModApiSmokeTransport(), cfg))
        {
            Assert(host2.CatalogOverrides.Issues.Length == 0, "Removing colliding sail must yield 0 issues");
            Assert(host2.CatalogOverrides.CombinedPinHex != pin1, "Changing sails-catalog.override.json must change CombinedPinHex");
            CatalogOverrideGuard.ReconcileWorldPin(host2.Database, new CatalogOverrideSummary { CombinedPinHex = pin1 }, m => logs.Add(m));
            Assert(logs.Any(l => l.Contains("pin changed")), "ReconcileWorldPin must warn when override pin changes");

            var okPlugin = new Sprint4AtomicPlugin(SailwindCoop.Server.Contracts.PluginPermission.WorldRead |
                                                   SailwindCoop.Server.Contracts.PluginPermission.CatalogAuthoring);
            host2.RegisterServerPluginV4(okPlugin);
            bool threwSpoof = false;
            try
            {
                okPlugin.Ctx.AtomicCatalog.Submit(new SailwindCoop.Server.Contracts.Atomics.AtomicProviderPack(
                    "com.other.spoofed", 1, "1.0.5"));
            }
            catch (UnauthorizedAccessException) { threwSpoof = true; }
            Assert(threwSpoof, "AtomicCatalog.Submit must block foreign ProviderId spoofing");

            okPlugin.Ctx.AtomicCatalog.Submit(new SailwindCoop.Server.Contracts.Atomics.AtomicProviderPack(
                "com.smoke.sprint4.atomic", 1, "1.0.5",
                items: new[] { new SailwindCoop.Server.Contracts.Atomics.AtomicItemDefinition("com.smoke.sprint4.atomic:compass", 1, 1, 25003, "com.smoke.sprint4.atomic:projection.generic") }));
            okPlugin.Ctx.AtomicCatalog.Submit(new SailwindCoop.Server.Contracts.Atomics.AtomicProviderPack(
                "com.smoke.sprint4.atomic", 2, "1.0.5",
                items: new[] { new SailwindCoop.Server.Contracts.Atomics.AtomicItemDefinition("com.smoke.sprint4.atomic:compass", 1, 1, 25003, "com.smoke.sprint4.atomic:projection.generic") }));
            Assert(host2.GetSubmittedPluginAtomicPacks().Count == 1 && host2.GetSubmittedPluginAtomicPacks()[0].Revision == 2,
                "Re-submitting same ProviderId from same plugin must replace in place without duplicating");

            // Compile plugin atomic packs through AtomicCatalogRegistryV1 -> immutable AtomicCatalogManifestV1
            var compiledManifest = host2.CompileSubmittedPluginAtomicCatalog("1.0.5", 1);
            Assert(compiledManifest != null && compiledManifest.Pin.Length == 64 &&
                   host2.PluginAtomicCatalogPin == compiledManifest.Pin &&
                   compiledManifest.TryGetItem("com.smoke.sprint4.atomic:compass", out var compiledItem) &&
                   compiledItem.NativePrefab == 25003,
                "CompileSubmittedPluginAtomicCatalog must compile plugin packs into immutable manifest with 64-hex pin");

            host2.ShutdownAllV4Plugins();
            Assert(host2.GetSubmittedPluginAtomicPacks().Count == 0 && host2.PluginAtomicCatalogPin == "",
                "Tearing down a plugin must remove its submitted atomic packs and clear compiled pin");

            // 3. WorldContent v2 schema (SingleItem + Cargo + nativeSite) + projection into AtomicCatalogManifestV1
            var v2ProdRows = new[]
            {
                "brass-sextant:25101:25101:1",
                "spice-crate:25102:25102:4",
            };
            var v2OfferRows = new[]
            {
                "gdc-sextant:brass-sextant:0:0:450:60000",
                "gdc-spices:spice-crate:0:0:900:120000",
            };
            string v2PrefabFp = ModConsumable.WorldContentPrefabFingerprint(v2ProdRows).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
            string v2ConfigFp = ModConsumable.WorldContentFingerprint(v2OfferRows).ToString("x8", System.Globalization.CultureInfo.InvariantCulture);
            Assert(WorldPortCatalog.TryGetPort(0, out var port0), "Port 0 must exist");
            string v2Path = Path.Combine(worldDir, "world-content.v2.test.json");
            File.WriteAllText(v2Path,
                "{\"schema\":2,\"mods\":[{\"guid\":\"com.smoke.wc2\",\"version\":\"1.0.0\",\"schema\":1," +
                "\"prefabFingerprint\":\"" + v2PrefabFp + "\",\"configFingerprint\":\"" + v2ConfigFp + "\"," +
                "\"products\":[" +
                "{\"key\":\"brass-sextant\",\"kind\":\"item\",\"boxPrefab\":25101,\"category\":\"tool\",\"weight\":1.5}," +
                "{\"key\":\"spice-crate\",\"kind\":\"cargo\",\"boxPrefab\":25102,\"capacity\":4,\"category\":\"spices\",\"weight\":18.0}]," +
                "\"offers\":[" +
                "{\"key\":\"gdc-sextant\",\"product\":\"brass-sextant\",\"port\":0,\"currency\":0,\"price\":450,\"restockMs\":60000,\"nativeSite\":7001,\"x\":" +
                port0.X.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"y\":2,\"z\":" +
                port0.Z.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}," +
                "{\"key\":\"gdc-spices\",\"product\":\"spice-crate\",\"port\":0,\"currency\":0,\"price\":900,\"restockMs\":120000,\"nativeSite\":7002,\"x\":" +
                (port0.X + 2f).ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"y\":2,\"z\":" +
                port0.Z.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}]}]}",
                Encoding.UTF8);

            var wc2 = WorldContentCatalog.Read(v2Path, host2.ItemCatalog);
            Assert(wc2.SchemaVersion == 2 && wc2.Offers.Count == 2 && wc2.Prefabs[25101].Kind == WorldContentCatalog.ProductKind.SingleItem &&
                   wc2.Prefabs[25102].Kind == WorldContentCatalog.ProductKind.Cargo && wc2.Prefabs[25102].Weight == 18f,
                "WorldContentCatalog schema 2 must parse SingleItem and Cargo products with weight/category");
            uint wc2ModId = ModIdHasher.ComputeModId("com.smoke.wc2");
            Assert(wc2.TryResolve(wc2ModId, new ModConsumable.Request { Op = 1, OfferKey = "gdc-sextant", PrefabIndex = 25101, ExpectedAmount = 1 }, out _, out _),
                "WorldContent v2 SingleItem must resolve Op=1 buy");
            Assert(!wc2.TryResolve(wc2ModId, new ModConsumable.Request { Op = 2, SourceId = 1, PrefabIndex = 25101, ExpectedAmount = 1 }, out _, out _),
                "WorldContent v2 SingleItem must reject Op=2 consumable unpack");
            var wc2Packs = wc2.ToAtomicProviderPacks("1.0.5");
            Assert(wc2Packs.Count == 1, "Expected 1 atomic pack projected from WorldContent v2");
            var wc2Reg = new AtomicCatalogRegistryV1("1.0.5", 1, new SailwindCoop.Server.Contracts.Atomics.AtomicProviderDependency("com.smoke.wc2", 1));
            wc2Reg.ForProvider("com.smoke.wc2", AtomicCatalogManifestV1.Hash(Encoding.UTF8.GetBytes("wc2-pin"))).Submit(wc2Packs[0]);
            var wc2Manifest = wc2Reg.Freeze();
            Assert(wc2Manifest.Pin.Length == 64 && wc2Manifest.TryGetShelfSite(7001, out var s7001) && s7001.ItemKey == "com.smoke.wc2:item.brass-sextant",
                "WorldContent v2 projected packs must compile cleanly into AtomicCatalogManifestV1 with native shelf sites");

            // Verify synthetic site allocation skips explicit site 50000 and duplicate explicit nativeSite fails closed
            string v2SitePath = Path.Combine(worldDir, "world-content.v2.sites.json");
            File.WriteAllText(v2SitePath,
                "{\"schema\":2,\"mods\":[{\"guid\":\"com.smoke.wc2\",\"version\":\"1.0.0\",\"schema\":1," +
                "\"prefabFingerprint\":\"" + v2PrefabFp + "\",\"configFingerprint\":\"" + v2ConfigFp + "\"," +
                "\"products\":[" +
                "{\"key\":\"brass-sextant\",\"kind\":\"item\",\"boxPrefab\":25101}," +
                "{\"key\":\"spice-crate\",\"kind\":\"cargo\",\"boxPrefab\":25102,\"capacity\":4}]," +
                "\"offers\":[" +
                "{\"key\":\"gdc-sextant\",\"product\":\"brass-sextant\",\"port\":0,\"currency\":0,\"price\":450,\"restockMs\":60000,\"nativeSite\":50000,\"x\":" +
                port0.X.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"y\":2,\"z\":" +
                port0.Z.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}," +
                "{\"key\":\"gdc-spices\",\"product\":\"spice-crate\",\"port\":0,\"currency\":0,\"price\":900,\"restockMs\":120000,\"x\":" +
                (port0.X + 2f).ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"y\":2,\"z\":" +
                port0.Z.ToString(System.Globalization.CultureInfo.InvariantCulture) + "}]}]}",
                Encoding.UTF8);
            var wc2Sites = WorldContentCatalog.Read(v2SitePath, host2.ItemCatalog);
            var wc2SitePacks = wc2Sites.ToAtomicProviderPacks("1.0.5");
            var wc2SiteReg = new AtomicCatalogRegistryV1("1.0.5", 1, new SailwindCoop.Server.Contracts.Atomics.AtomicProviderDependency("com.smoke.wc2", 1));
            wc2SiteReg.ForProvider("com.smoke.wc2", AtomicCatalogManifestV1.Hash(Encoding.UTF8.GetBytes("wc2-site-pin"))).Submit(wc2SitePacks[0]);
            var wc2SiteManifest = wc2SiteReg.Freeze();
            Assert(wc2SiteManifest.TryGetShelfSite(50000, out _) && wc2SiteManifest.TryGetShelfSite(50001, out _),
                "Synthetic shelf site allocation must skip explicit site 50000 without colliding");

            // Verify readOnly ReconcileWorldPin does not mutate sidecars
            string priorPinBeforeReadOnly = host2.Database.Sidecars.TryGetValue(CatalogOverrideGuard.SidecarCatalogOverridesPin, out byte[] roRaw)
                ? Encoding.UTF8.GetString(roRaw) : "";
            CatalogOverrideGuard.ReconcileWorldPin(host2.Database, new CatalogOverrideSummary { CombinedPinHex = "deadbeef" }, readOnly: true);
            string pinAfterReadOnly = host2.Database.Sidecars.TryGetValue(CatalogOverrideGuard.SidecarCatalogOverridesPin, out byte[] roAfter)
                ? Encoding.UTF8.GetString(roAfter) : "";
            Assert(priorPinBeforeReadOnly == pinAfterReadOnly, "ReconcileWorldPin(readOnly: true) must not mutate Database.Sidecars");
        }
    }

    private static void TestLeopardMultiCopyPurchaseAndSailCollisionFix(string tempRoot)
    {
        Assert(KnownMods.Contains("com.nandbrew.sailcollisionfix") && !KnownMods.IsClientOnly("com.nandbrew.sailcollisionfix"),
            "SailCollisionFix must be registered in KnownMods as a shared known mod");
        Assert(ModPlayableAssets.PathFor("com.winter.leopard") == "leopard",
            "HMS Leopard playable asset bundle must be registered in ModPlayableAssets");
        Assert(VesselCatalogService.Default.GetHullAnchorageClearance(207) >= 40f &&
               WorldPortCatalog.DescribeHull(207) == "HMS Leopard",
            "HMS Leopard #207 must be registered in modHulls with large anchorage clearance");

        // Verify backward-compatible optional trailing BoatIndex on LeopardStateMsg.
        var wCanon = new NetDataWriter();
        new LeopardStateMsg { Kind = LeopardEventKind.GunportState, Index = 1, Flag = true, BoatIndex = 0 }.Serialize(wCanon);
        var wClone = new NetDataWriter();
        new LeopardStateMsg { Kind = LeopardEventKind.GunportState, Index = 2, Flag = true, BoatIndex = 10010 }.Serialize(wClone);
        Assert(wClone.Length == wCanon.Length + 2, "Clone LeopardStateMsg must append 2-byte BoatIndex without breaking canonical wire size");
        var decodedCanon = new LeopardStateMsg();
        decodedCanon.Deserialize(new NetDataReader(wCanon.CopyData()));
        var decodedClone = new LeopardStateMsg();
        decodedClone.Deserialize(new NetDataReader(wClone.CopyData()));
        Assert(decodedCanon.BoatIndex == 0 && decodedClone.BoatIndex == 10010 && decodedClone.Index == 2,
            "LeopardStateMsg BoatIndex round-trip failed");

        string dir = Path.Combine(tempRoot, "leopard-multicopy-purchase");
        var cfg = new ServerConfig
        {
            WorldId = "leopard-multicopy-world",
            WorldName = "Leopard Multi-Copy Test",
            Port = 0,
            UseRealStarterWorld = false,
            ShareMods = false,
        };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, transport, cfg);

        var leopardCaps = new[]
        {
            new ModCapabilityEntry { Guid = "com.winter.leopard", Version = "1.6.2", FeatureFlags = (ulong)ModFeatures.Leopard },
            new ModCapabilityEntry { Guid = "com.nandbrew.sailcollisionfix", Version = "1.1.3", FeatureFlags = 0UL },
        };
        void SendMsg(uint sid, INetMessage m)
        {
            var w = new NetDataWriter();
            m.Serialize(w);
            byte[] b = w.CopyData();
            host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
        }

        ClientIdentity id1 = IdentityCrypto.GenerateIdentity();
        ClientIdentity id2 = IdentityCrypto.GenerateIdentity();
        Guid p1 = IdentityCrypto.DerivePlayerId(id1.PublicKey);
        Guid p2 = IdentityCrypto.DerivePlayerId(id2.PublicKey);
        foreach (Guid pid in new[] { p1, p2 })
        {
            var rec = host.Database.GetOrCreatePlayer(pid, "Crew", "");
            rec.SupportKind = SupportAnchorKind.Shore;
            rec.SupportPos = new Vector3(0f, 0f, 0f);
            rec.Currencies[3] = 5000;
        }

        void Auth(uint sid, ClientIdentity cid, string name)
        {
            host.OnPeerConnected(sid, "203.0.113." + sid + ":5000");
            SendMsg(sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = cfg.WorldId,
                PlayerName = name,
                IdentityPubKey = cid.PublicKey,
            });
            var ack0 = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            Assert(ack0 != null, "Expected HelloExt challenge for " + name);
            byte[] sig = IdentityCrypto.Sign(cid.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, cid.PublicKey, ack0.ChallengeOrAck));
            SendMsg(sid, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = cfg.WorldId,
                PlayerName = name,
                IdentityPubKey = cid.PublicKey,
                AuthSignature = sig,
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                Capabilities = leopardCaps,
            });
            var ack1 = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
            Assert(ack1 != null && (ack1.EffectiveModFeatures & (ulong)ModFeatures.Leopard) != 0UL,
                "Expected Leopard capability on " + name);
            SendMsg(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            SendMsg(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
            var barrier = transport.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
            Assert(barrier != null, "Expected CatchUpBarrier for " + name);
            SendMsg(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
        }

        Auth(1u, id1, "CaptainA");
        Auth(2u, id2, "CaptainB");

        Vector3 grcOutsideDock = new Vector3(-43634.7f, 0.5f, -44085.9f);
        Quaternion leopardRot = new Quaternion(0f, 0.38268343f, 0f, 0.9238795f);

        // First crew buys a cloned HMS Leopard copy.
        transport.Sent.Clear();
        SendMsg(1u, new VesselPurchaseOrHouseRequestMsg
        {
            SceneIndex = 207,
            Region = 0,
            ExpectedPrice = 800,
            SpawnPos = grcOutsideDock,
            SpawnRot = leopardRot,
            ClientRequestId = 701u,
        });
        var firstBuy = transport.Sent.Where(p => p.SessionId == 1u).Select(p => p.Msg).OfType<VesselLifecycleStateMsg>()
            .Single(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 701u);
        Assert(firstBuy.Succeeded && firstBuy.BoatIndex >= WorldDatabase.FirstClonedBoatIndex && firstBuy.Manifest != null &&
               firstBuy.Manifest.IsDynamicClone && firstBuy.Manifest.PrefabIndex == 207,
            "First HMS Leopard purchase must spawn a dynamic clone copy: " + firstBuy.ErrorReason);
        Assert(host.Database.TryGetVesselByBoatIndex(firstBuy.BoatIndex, out var leo1) && leo1.PurchasePriceGold == 800 && leo1.AnchorSet,
            "Cloned HMS Leopard must spawn anchored in open water (not squeezed onto a small pier berth)");

        // Second crew ALSO buys its own cloned HMS Leopard copy.
        transport.Sent.Clear();
        SendMsg(2u, new VesselPurchaseOrHouseRequestMsg
        {
            SceneIndex = 207,
            Region = 0,
            ExpectedPrice = 800,
            SpawnPos = grcOutsideDock,
            SpawnRot = leopardRot,
            ClientRequestId = 702u,
        });
        var secondBuy = transport.Sent.Where(p => p.SessionId == 2u).Select(p => p.Msg).OfType<VesselLifecycleStateMsg>()
            .Single(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 702u);
        Assert(secondBuy.Succeeded && secondBuy.BoatIndex >= WorldDatabase.FirstClonedBoatIndex &&
               secondBuy.BoatIndex != firstBuy.BoatIndex && secondBuy.Manifest != null && secondBuy.Manifest.PrefabIndex == 207,
            "Second crew must be able to buy its own HMS Leopard clone copy: " + secondBuy.ErrorReason);
        Assert(host.Database.TryGetVesselByBoatIndex(secondBuy.BoatIndex, out var leo2) &&
               (leo1.RealPos - leo2.RealPos).sqrMagnitude >= 40f * 40f,
            "Two purchased HMS Leopard clones must maintain >= 40m clearance");

        // Per-vessel Leopard state across independent bubbles, bubble retirement safety, v2 reload, and admin prune.
        var db2 = new WorldDatabase();
        var coord = new ServerModCompatCoordinator(db2, cfg);
        var leader1 = new ModCompatSenderContext { SessionId = 1u, NetId = 1u, BubbleId = 1u, IsBubbleLeader = true, IsPlaying = true, ModFeatures = ModFeatures.Leopard };
        var leader2 = new ModCompatSenderContext { SessionId = 2u, NetId = 2u, BubbleId = 2u, IsBubbleLeader = true, IsPlaying = true, ModFeatures = ModFeatures.Leopard };
        var peerList = new[] { leader1, leader2 };
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CarriageMove, Index = 4, Flag = true, BoatIndex = firstBuy.BoatIndex }, leader1, transport, peerList), "Clone 1 carriage in bubble 1");
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.GunportState, Index = 0, Flag = true, BoatIndex = secondBuy.BoatIndex }, leader2, transport, peerList), "Clone 2 gunports in bubble 2");
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.CutterState, Index = 0, Flag = true, X = 123f, Z = 456f, BoatIndex = secondBuy.BoatIndex }, leader2, transport, peerList), "Clone 2 cutter in bubble 2");

        // Retiring bubble 1 while bubble 2 remains active and saves must NOT wipe clone 1's vessel state.
        coord.OnActiveBubblesChanged(new[] { 2u });
        Assert(coord.HandleModMessage(new LeopardStateMsg { Kind = LeopardEventKind.GunportState, Index = 1, Flag = true, BoatIndex = secondBuy.BoatIndex }, leader2, transport, new[] { leader2 }), "Clone 2 upper gunports after bubble 1 retires");

        var reloaded = new ServerModCompatCoordinator(db2, cfg);
        var snaps = reloaded.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 2u).Select(b => b.Message).OfType<LeopardStateMsg>().ToList();
        Assert(snaps.Count == 2, "Reloaded multi-ship SidecarLeopard must preserve both ships across bubble retirement (got " + snaps.Count + ")");
        var snap1 = snaps.Single(s => s.BoatIndex == firstBuy.BoatIndex);
        var snap2 = snaps.Single(s => s.BoatIndex == secondBuy.BoatIndex);
        Assert((snap1.ReadyMask & (1UL << 4)) != 0UL && snap1.Index == 0 && !snap1.Flag, "Clone 1 state must remain isolated");
        Assert(snap2.ReadyMask == 0UL && (snap2.Index & 3) == 3 && snap2.Flag && Math.Abs(snap2.X - 123f) < 0.01f, "Clone 2 state must remain isolated");

        Assert(reloaded.PruneDeletedEntities(firstBuy.BoatIndex, Array.Empty<uint>()) >= 1, "Pruning deleted clone 1 must clean its Leopard state");
        var afterPrune = reloaded.BuildBaselineMessages(ModFeatures.Leopard, Guid.Empty, 2u).Select(b => b.Message).OfType<LeopardStateMsg>().ToList();
        Assert(afterPrune.Count == 1 && afterPrune[0].BoatIndex == secondBuy.BoatIndex, "Pruning clone 1 must preserve clone 2");
    }
}
