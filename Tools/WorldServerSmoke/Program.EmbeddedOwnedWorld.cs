using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static void RunEmbeddedOwnedWorldTests(string root)
    {
        Test("M3 ordinary loopback accepts only the selected owner across New and cold Continue",
            () => M3OwnerLoopbackRestart(root));
        Test("M4 physical loopback admits guests only after owner publication and saves from that exact owner",
            () => M4EmbeddedGuestLoopback(root));
        Test("Admin free body flight LIVE Embedded exact published owner terminal pose",()=>M4EmbeddedGuestLoopback(root,true));
        Test("Admin free body flight LIVE Embedded exact terminal pose after same-link relocation",()=>M4EmbeddedGuestLoopback(root,true,true));
        foreach (bool menuStop in new[] { true, false })
            Test("M6 signed guests join through the Relay listener; a full world keeps the owner's seat, mod-stage revocation holds and " +
                (menuStop ? "Save and stop" : "a stop without the owner") + " says goodbye", () => M6RelayGuestsLoopback(root, menuStop));
        Test("M6 direct local/remote routes and one Steam friend share an owner, roster, wallet transaction and final drain (loopback / fake Steam)",
            () => M6RelayGuestsLoopback(root, menuStop: true, mixed: true));
        Test("M3 prepared owner access and catalog cannot mutate a denied or obsolete world",
            () => M3PreparedOwnerAccessRules(root));
        Test("M4 owned Embedded New and a fresh disk-selected Continue use one writer and no permanent grant",
            () => M4OwnedRestart(root));
        TestOnWindows("M5 ordinary New competes for the last Owned slot; a full root still permits Continue",
            () => M5OwnedNewCapacityRace(root));
        Test("M5 ordinary New keeps the same slot rules on a volume without directory pins",
            () => M5OwnedNewWithoutDirectoryPins(root));
        TestOnWindows("M5 a second New between the count and the directory cannot take the last Owned slot",
            () => M5OwnedNewOverlap(root));
        TestOnWindows("M5 leftover and contended Owned reservations never block a slot for good",
            () => M5OwnedLeasesSurviveLeftovers(root));
        TestOnWindows("M5 ordinary New does not depend on pinning a busy parent directory",
            () => M5OwnedNewWithBusyParent(root));
        Test("M4 an interrupted New does not advertise an owner-bound Continue",
            () => M4InterruptedOwnedNew(root));
        Test("M4 foreign owner, wrong root or switched local profile cannot reuse an owned world",
            () => M4OwnedOwnerBinding(root));
        Test("M4 owned Continue refuses its exact backup, changed cut at the same generation and a successor",
            () => M4OwnedCurrentOnly(root));
        Test("M4 owned Continue pins exact regular primary configuration and never consumes access from .bak",
            () => M4OwnedPrimaryConfig(root));
        Test("M4 owned Continue only opens private regular journals and still repairs an ordinary torn tail",
            () => M4OwnedWalPaths(root));
        Test("M4 owned Continue rejects numeric WAL aliases but leaves unrelated files alone",
            () => M4OwnedWalNames(root));
    }

    private static void M3OwnerLoopbackRestart(string root)
    {
        string worlds = Path.Combine(root, "owner-loopback");
        string key = M4LocalOwner(root, out Guid player);
        var identity = IdentityCrypto.ReadExistingKeyFile(key);
        string publicKey = IdentityCrypto.ToHex(identity.PublicKey);
        var choice = EmbeddedOwnedWorld.SelectNew(worlds, key);
        Guid id = Guid.Parse(choice.WorldId);
        using var candidates = new EmbeddedStartCandidates();
        EmbeddedStartCandidates.Ticket previous = null;
        try
        {
            foreach (bool newWorld in new[] { true, false })
            {
                string passcode = newWorld ? "" : "inert-owner-passcode";
                if (!newWorld)
                {
                    string persistedConfig = Path.Combine(choice.WorldDirectory, "server.config.json");
                    var config = ServerConfig.FromJson(File.ReadAllText(persistedConfig));
                    config.Passcode = passcode;
                    File.WriteAllText(persistedConfig, config.ToJson());
                    choice = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
                }
                Assert(candidates.TryPrepare(choice.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(choice), out var ticket) &&
                    candidates.CanUseSelectedOwnerAccess(ticket, key, player, publicKey) &&
                    !candidates.CanUseSelectedOwnerAccess(ticket, key + ".other", player, publicKey) &&
                    candidates.TryOpen(ticket) && candidates.HasLiveSelectedOwnerAccess(ticket, player, publicKey),
                    "open only the selected prepared profile under its unchanged ordinary access rules");
                Assert(!candidates.TryPrepareOwnerCatalog(ticket, catalog => SetupM3InertOwnerCatalog(catalog, Path.Combine(root, "no-such-plugin-root"))) &&
                    candidates.TryPrepareOwnerCatalog(ticket, catalog => SetupM3InertOwnerCatalog(catalog, root)),
                    "a provider failure is not an empty-but-valid stock owner catalog");
                M4OwnedRefuses(() => candidates.TryBindOwnerLoopback(ticket, Guid.NewGuid(), publicKey, out _),
                    "matching Embedded origin");
                Assert(candidates.TryBindOwnerLoopback(ticket, player, publicKey, out int port) && port > 0 &&
                    !candidates.TryBindOwnerLoopback(ticket, player, publicKey, out _), "one listener per candidate");
                Assert(!candidates.TryPollOwner(previous, () => throw new Exception("old attempt ran")) &&
                    !candidates.TryCancel(previous), "an earlier ticket cannot pump or retire the new world");
                Assert(candidates.TryPollOwner(ticket, () => !candidates.TryPollOwner(ticket, () => true)),
                    "the network pump cannot nest");

                void Join(ClientIdentity who, bool compareMods, bool accept, string password)
                {
                    using var client = new TestUdpClient(who)
                    {
                        SupportsInteractiveSpawn = true, PendingGameBuild = "1.0.5",
                        PendingNativeDomains = NativeDomainContract.All, PendingDeckCharts = true,
                        PendingCompleteNativeConsumption = true,
                        PendingPasscode = password,
                        AuthRequestedMode = (byte)(1 | (compareMods ? HelloExtMsg.ModeFlagModCheck : 0)),
                        PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                            HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                            HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1
                    };
                    Assert(client.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "client loopback");
                    client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port),
                        LiteNetLibWorldTransport.ConnectionKey);
                    void Wait(Func<bool> done)
                    {
                        var timer = System.Diagnostics.Stopwatch.StartNew();
                        while (!done() && !client.WasDisconnected && timer.ElapsedMilliseconds < 5000)
                        {
                            Assert(candidates.TryPollOwner(ticket, () => true), "owner world still live");
                            client.Net.PollEvents();
                            System.Threading.Thread.Sleep(3);
                        }
                        Assert(done() || client.WasDisconnected, "owner UDP handshake timed out");
                    }
                    Wait(() => client.Peer.ConnectionState == ConnectionState.Connected);
                    Assert(!client.WasDisconnected, "ordinary transport should accept before identity check");
                    client.SendHello(choice.WorldId, "Owner probe", "");
                    Wait(() => client.AssignedNetId != 0);
                    Assert(accept ? client.AssignedNetId != 0 && !client.WasDisconnected :
                        client.WasDisconnected && client.LastRejectReason == RejectReason.SessionLocked &&
                        client.AssignedNetId == 0, "unexpected owner authentication result: " + client.LastRejectReason);
                }

                Join(IdentityCrypto.GenerateIdentity(), true, false, passcode);
                Join(identity, false, false, passcode);
                if (!newWorld) Join(identity, true, false, "");
                Join(identity, true, true, passcode);
                Assert(!candidates.TryPollOwner(ticket, () => candidates.TryCancel(ticket)) && !candidates.HasCandidate,
                    "retiring the candidate during a poll must release its socket and writer");
                previous = ticket;
            }
            Assert(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key).Generation > choice.Generation,
                "reopened world retains the same owner after shutdown");
        }
        finally { Array.Clear(identity.PrivateKey, 0, identity.PrivateKey.Length); }
    }

    private static BubbleControlEnvelopeMsg M4ScopedEvent(TestUdpClient client, ScopedAuthorityOp op) =>
        client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().FirstOrDefault(e => e.SubType == (ushort)op);

    // The ordinary signed join of the fixture client, from the handshake to LiveGranted.
    private static ScopedJoinKey M4SignedLoopbackJoin(TestUdpClient client, string worldId, string modId, string label,
        Action<TestUdpClient, Func<bool>, string> Wait, Action beforeProceed = null)
    {
        Wait(client, () => client.Peer.ConnectionState == ConnectionState.Connected, label + " connection");
        client.SendHello(worldId, label, "", autoCacheBypass: false);
        Wait(client, () => client.ReceivedAll.OfType<ModManifestMsg>().Any(), label + " signed manifest");
        var offer = client.ReceivedAll.OfType<ModManifestMsg>().Single();
        Assert(!offer.FilesOffered && offer.Mods.Single().Plugins.Single().Guid == modId &&
            client.AssignedNetId == 0, "compare the ordinary, file-sharing-disabled catalog before admission");
        beforeProceed?.Invoke();
        client.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        Wait(client, () => client.AssignedNetId != 0, label + " signed acceptance");
        var ack = client.ReceivedAll.OfType<HelloExtAckMsg>().Single(m => m.Mode != 0);
        Assert(ack.PlayerId == client.Identity.PlayerId && ack.AssignedNetId == client.AssignedNetId,
            "stock acceptance belongs to the actual fixture actor");
        client.Send(new TemplateRequestMsg { TemplateSha256 = ack.TemplateSha256, ResumeChunkIndex = -1 });
        Wait(client, () => client.BootstrapEnds == 1 && M4ScopedEvent(client, ScopedAuthorityOp.JoinBegin) != null,
            label + " bootstrap");
        Assert(ScopedAuthorityWire.TryKey(M4ScopedEvent(client, ScopedAuthorityOp.JoinBegin), out var scope) &&
            scope.Session == ack.SessionId &&
            client.ReceivedAll.OfType<JoinBootstrapEndMsg>().Single().SessionId == scope.Session &&
            client.ReceivedAll.OfType<JoinBootstrapEndMsg>().Single().Ok, "managed fixture receives an actual scoped baseline");
        client.Send(new ClientBootstrapReadyMsg { SessionId = scope.Session, AppliedBaselineTick = scope.Tick, SceneLoadOk = true });
        Wait(client, () => client.CatchUpBarriers == 3 && M4ScopedEvent(client, ScopedAuthorityOp.JoinFence) != null,
            label + " three lanes");
        Assert(ScopedAuthorityWire.TryFence(M4ScopedEvent(client, ScopedAuthorityOp.JoinFence), out var fence) &&
            scope.Equals(fence.Key), "applying only the issued exact fence");
        var latch = new ScopedJoinBarrierLatch();
        foreach (var packet in client.ReceivedChannelMessages.Where(p => p.Msg is CatchUpBarrierMsg))
        {
            var barrier = (CatchUpBarrierMsg)packet.Msg;
            Assert(latch.Record(packet.Channel, barrier.SubscriptionId, barrier.ChannelIndex, barrier.Seq), "record the ordinary lane");
        }
        Assert(latch.IsComplete(fence), "no Playing claim before all actual prefixes");
        client.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fence));
        Wait(client, () => M4ScopedEvent(client, ScopedAuthorityOp.LiveGranted) != null, label + " actual server LiveGranted");
        return scope;
    }

    private static void M4EmbeddedGuestLoopback(string root,bool flight=false,bool relocated=false)
    {
        const string modId = "com.test.sailwindcoop.loopback-catalog";
        string aKey = M4LocalOwner(root, out Guid playerA), bKey = M4LocalOwner(root, out Guid playerB);
        var aIdentity = IdentityCrypto.ReadExistingKeyFile(aKey);
        var bIdentity = IdentityCrypto.ReadExistingKeyFile(bKey);
        try
        {
            string aPublic = IdentityCrypto.ToHex(aIdentity.PublicKey);
            string worlds = Path.Combine(root, "pair");
            Guid world = Guid.NewGuid();
            string worldId = world.ToString("N"), directory = Path.Combine(worlds, worldId);
            var db = WorldDatabase.CreateDefault(worldId);
            db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
            EmbeddedWorldOrigin.RecordNew(db, playerA, aPublic);
            var deckBoat = db.Vessels.Values.Single(v => v.PrefabIndex == 101);
            var map = new ItemRecord
            {
                ItemId = db.AllocateItemId(), PrefabIndex = 116, VesselId = deckBoat.VesselId,
                Placement = ItemPlacementKind.VesselDeck, ItemRevision = 1, LocalPos = new Vector3(.4f, 1f, 2f)
            };
            db.Items.Add(map.ItemId, map);
            foreach (Guid actor in new[] { playerA, playerB })
            {
                var profile = db.GetOrCreatePlayer(actor, "Loopback sailor", "npc:auto|scoped");
                profile.SupportKind = SupportAnchorKind.Vessel;
                profile.SupportVesselId = deckBoat.VesselId;
                profile.SupportBoatIndex = deckBoat.BoatIndex;
                profile.SupportPos = Vector3.zero;
                profile.HasCompletedInitialSpawn = true;
            }
            using (var writer = new CheckpointWriter(directory))
            {
                writer.AcquireWorldLock();
                writer.CreateFreshDurableCommandLayout(db.RequiredDurableFeatures);
                writer.EnsureTemplate();
                writer.WriteAdminBaseline(db.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
            }
            var cfg = new ServerConfig { WorldId = worldId, WorldDirectory = ".", Port = 0, MaxClients = 2,
                RequireScopedAuthorityV1 = true, Passcode = "synthetic-pair", ShareMods = false };
            cfg.WhitelistIds.Add(aPublic);
            cfg.WhitelistIds.Add(IdentityCrypto.ToHex(bIdentity.PublicKey));
            File.WriteAllText(Path.Combine(directory, "server.config.json"), cfg.ToJson());

            string plugins = Path.Combine(root, "pair-plugins");
            Directory.CreateDirectory(plugins);
            string inert = Path.Combine(plugins, "Fixture.dll");
            File.WriteAllText(inert, "Inert fixture catalog data; never loaded.");
            using var candidate = new EmbeddedStartCandidates();
            var owned = EmbeddedOwnedWorld.SelectCurrent(worlds, world, aKey);
            Assert(candidate.TryPrepare(directory, PlayableWorldSelection.ForOwnedWorld(owned), out var ticket) &&
                candidate.CanPrepareLocalGuests(ticket) && candidate.CanUseSelectedOwnerAccess(ticket, aKey, playerA, aPublic) &&
                candidate.TryOpen(ticket), "open exactly the approved two-seat owned world");
            Assert(candidate.TryPrepareOwnerCatalog(ticket, catalog => catalog.ConfigureExplicitHostPlugins(plugins,
                () => new List<LoadedPlugin> { new LoadedPlugin { Guid = modId, Version = "1.0", Name = "Inert fixture", Location = inert } },
                () => Array.Empty<string>(), () => false)), "prepare the same normal catalog for both ordinary clients");
            Assert(candidate.TryBindOwnerLoopbackWithLocalGuests(ticket, playerA, aPublic, out int port, out var admission) && port > 0,
                "bind one real ephemeral IPv4 loopback listener with the explicitly selected admission policy");

            TestUdpClient LocalClient(ClientIdentity identity) => new TestUdpClient(identity)
            {
                SupportsInteractiveSpawn = true, PendingGameBuild = "1.0.5",
                PendingNativeDomains = NativeDomainContract.All, PendingDeckCharts = true, PendingCompleteNativeConsumption = true,
                PendingPasscode = cfg.Passcode, AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck),
                PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                    HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                    HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1
            };
            void Open(TestUdpClient client)
            {
                client.Net.IPv6Enabled = false;
                Assert(client.Net.Start(IPAddress.Loopback, IPAddress.IPv6Loopback, 0), "bind only the local test client");
                client.Peer = client.Net.Connect(new IPEndPoint(IPAddress.Loopback, port), LiteNetLibWorldTransport.ConnectionKey);
                Assert(client.Peer != null, "begin the stock local connection");
            }
            void Wait(TestUdpClient client, Func<bool> done, string phase)
            {
                var clock = System.Diagnostics.Stopwatch.StartNew();
                while (!done() && !client.WasDisconnected && clock.ElapsedMilliseconds < 5000)
                {
                    Assert(candidate.TryPollOwner(ticket, () => true), "retain the same exact world");
                    client.Net.PollEvents();
                    System.Threading.Thread.Sleep(3);
                }
                Assert(done(), phase + " did not complete (" + client.LastRejectReason + ").");
            }
            ScopedJoinKey Join(TestUdpClient client, string label) => M4SignedLoopbackJoin(client, worldId, modId, label, Wait);

            using var a = LocalClient(aIdentity);
            a.PendingAdminWorkbench=flight;
            Open(a);
            var ownedLink = new object();
            int aPort = a.Net.LocalPort;
            bool SameOwnerCarrier() => a.Net.IsRunning && a.Net.LocalPort == aPort &&
                !a.WasDisconnected && a.Peer != null && a.Peer.Port == port &&
                IPAddress.Loopback.Equals(a.Peer.Address);
            Assert(admission.TryArmOwner(ticket, ownedLink, 1, aPort, SameOwnerCarrier),
                "reserve the actual outgoing owner port before the first server poll");
            var aScope = Join(a, "Owner A");
            bool PublishedRoute() => SameOwnerCarrier() &&
                candidate.MatchesOwnerRoute(ticket, port, aPort, playerA, worldId, a.AssignedNetId, aScope);
            Assert(PublishedRoute(), "the active real server route proves A's scoped cut before the shell publishes");

            using (var prior = LocalClient(bIdentity))
            {
                Open(prior);
                Wait(prior, () => prior.WasDisconnected, "configured B waits while A is not published");
                Assert(prior.LastRejectReason == RejectReason.SessionLocked && prior.AssignedNetId == 0 &&
                    !prior.ReceivedFinalServerDrain && !prior.ReceivedAll.OfType<HelloExtAckMsg>().Any() && PublishedRoute(),
                    "no provisional guest session before publication, despite a genuine owner already Playing server-side");
            }

            Assert(admission.TryPublishOwner(ticket, ownedLink, 1, a.AssignedNetId, aScope, PublishedRoute),
                "publish only the exact routed ordinary owner without replacing stock authorization");
            using var b = LocalClient(bIdentity);
            Open(b);
            var bScope = Join(b, "Guest B");
            Assert(bScope.Session != aScope.Session && bScope.WorldEpoch == aScope.WorldEpoch &&
                b.AssignedNetId != a.AssignedNetId && PublishedRoute() && !b.WasDisconnected,
                "both distinct scoped actors actually receive Playing on the single bound listener");
            // Ordinary scoped boat readiness, including the latest epoch after B
            // joins. No QA writer flags/legacy Embedded owner ID are assigned.
            bool OfferForCurrentBoat(BubbleControlEnvelopeMsg e) =>
                e.SubType == (ushort)ScopedAuthorityOp.LeasePrepare && ScopedAuthorityWire.TryLease(e, out var issued) &&
                issued.Vessel == deckBoat.VesselId && issued.Holder.Equals(aScope) &&
                issued.Bubble == a.BubbleId && issued.Epoch == a.BubbleEpoch && a.LeaderNetId == a.AssignedNetId;
            // B's arrival moves the bubble to a new epoch, so the offer A already holds may be withdrawn. Like the
            // real client, answer every newer offer; only the current one can be granted.
            ScopedLease lease = default;
            bool answered = false;
            Wait(a, () =>
            {
                var offer = a.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().LastOrDefault(OfferForCurrentBoat);
                if (offer != null && ScopedAuthorityWire.TryLease(offer, out var latest) && !(answered && latest.Equals(lease)) &&
                    a.ReceivedAll.OfType<VesselHandoverSnapshotMsg>().Any(latest.MatchesSnapshot))
                {
                    lease = latest;
                    answered = true;
                    a.Send(ScopedAuthorityWire.Lease(ScopedAuthorityOp.LeaseReady, lease));
                }
                return answered && a.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Any(e =>
                    e.SubType == (ushort)ScopedAuthorityOp.LeaseGranted && ScopedAuthorityWire.TryLease(e, out var granted) &&
                    granted.Equals(lease));
            }, "owner scope grants the vessel");

            if(flight)
            {
                AdminWorkbenchReply Request(AdminWorkbenchRequest req)
                {
                    req.RequestId=Guid.NewGuid();a.Send(AdminWorkbenchWire.PackRequest(req));AdminWorkbenchReply result=null;
                    Wait(a,()=>a.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>AdminWorkbenchWire.TryReadReply(m,out result)&&result.RequestId==req.RequestId),"exact flight "+req.Phase);
                    return result;
                }
                var grant=Request(new AdminWorkbenchRequest{Phase=AdminWorkbenchPhase.Discover});
                Assert(grant.Role==AdminWorkbenchRole.Owner&&grant.Actions.Contains(AdminFreeBodyFlightWire.Fly),"real loopback owner free grant");
                var op=AdminWorkbenchWire.NewOperationId(grant.RunId);
                var preview=Request(new AdminWorkbenchRequest{RunId=grant.RunId,OperationId=op,ActionId=AdminFreeBodyFlightWire.Fly,Phase=AdminWorkbenchPhase.Prepare});
                Assert(Request(new AdminWorkbenchRequest{RunId=grant.RunId,OperationId=op,PreviewId=preview.PreviewId,
                    ActionId=AdminFreeBodyFlightWire.Fly,Phase=AdminWorkbenchPhase.Apply}).Code==AdminWorkbenchCode.Applied,"actual owner starts authorized flight before stop");
            }
            uint poseSequence=100,poseEpoch=0;
            if(relocated)
            {
                var current=(WorldServerHost)typeof(EmbeddedStartCandidates).GetField("_host",
                    System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(candidate);
                var session=current.Sessions.ById[aScope.Session];
                // An ordinary native relocation advances this same admitted
                // actor's epoch without replacing the connection or join scope.
                poseEpoch=session.AdvancePlayerPoseEpoch();
                Assert(session.AdminFreeBodyUsed&&session.SessionId==aScope.Session,"same-link exact final pose requirement survived relocation");
            }
            var chosenFlightPos=deckBoat.RealPos+new Vector3(15,100,20);
            EmbeddedFreeFlightPose TerminalPose()=>flight?new EmbeddedFreeFlightPose(new PlayerStateMsg{NetId=a.AssignedNetId,
                Frame=CoordFrame.World,BoatIndex=ushort.MaxValue,Pos=chosenFlightPos,Rot=Quaternion.identity,HeadRot=Quaternion.identity,
                PoseEpoch=poseEpoch,PoseSequence=++poseSequence},0,0):null;
            var checkpoint = new BubbleCheckpointMsg
            {
                BubbleId = lease.Bubble, BubbleEpoch = lease.Epoch, Tick = lease.SampleTick + 1,
                ScopedStamps = new[] { new ScopedPoseStamp(lease) },
                Vessels = new[] { new VesselCheckpointDto
                {
                    VesselId = lease.Vessel, BoatIndex = lease.Boat, Generation = lease.Generation,
                    RealPos = deckBoat.RealPos, Rot = deckBoat.Rot
                } }
            };
            var retained = new[] { new EmbeddedWallDeckRetention(map.ItemId, map.PrefabIndex, map.VesselId, map.ItemRevision,
                map.LocalPos + new Vector3(.000012f, 0f, 0f), map.LocalRot, map.Health, map.Amount) };
            var character = new PlayerCharacterStateMsg
            {
                Food = 74f, ConsumeEpoch = aScope.WorldEpoch, ConsumeSession = aScope.Session, ConsumeSequence = 1
            };
            var stop = candidate.GetMenuStopTarget(ticket);
            Assert(stop.TryPrepare() && !candidate.TrySaveOwner(ticket, bScope, checkpoint, character, retained, out _, out var foreign) &&
                foreign == EmbeddedOwnerSaveRefusal.OwnerSession && !stop.HasConfirmedDrain,
                "a Playing guest on the same bound listener cannot present the selected owner's retained map");
            stop.Cancel();
            Assert(stop.TryPrepare() && !candidate.TrySaveOwner(ticket, aScope, checkpoint, character, null, out _, out var missing,flightPose:TerminalPose()) &&
                missing == EmbeddedOwnerSaveRefusal.DeckCoverage && !stop.HasConfirmedDrain,
                "the selected owner cannot save without accounting for the canonical map");
            stop.Cancel();
            if(flight)
            {
                var current=(WorldServerHost)typeof(EmbeddedStartCandidates).GetField("_host",
                    System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic).GetValue(candidate);
                var session=current.Sessions.ById[aScope.Session];
                // Model the exact server lease during an explicit admin teleport.
                // No speculative terminal pose may be committed while it owns native motion.
                session.AdminDirectTeleportPending=true;
                var before=current.Database.Players[playerA].SupportPos;
                try{
                    Assert(stop.TryPrepare()&&!candidate.TrySaveOwner(ticket,aScope,checkpoint,character,retained,out _,out var moving,flightPose:TerminalPose())&&
                        moving==EmbeddedOwnerSaveRefusal.PlayingPeer&&!stop.HasConfirmedDrain&&current.Database.Players[playerA].SupportPos==before,
                        "terminal save waits for the pending admin relocation to settle");
                    stop.Cancel();
                }finally{session.AdminDirectTeleportPending=false;}
                Assert(stop.TryPrepare()&&!candidate.TrySaveOwner(ticket,aScope,checkpoint,character,retained,out _,out var missingPose)&&
                    missingPose==EmbeddedOwnerSaveRefusal.CharacterSession&&!stop.HasConfirmedDrain,
                    "cannot claim successful stop/export from a stale position after free flight");
                stop.Cancel();
            }
            Assert(!candidate.TryCaptureOwnerExport(ticket, out _), "a running game is not captured for the owner's slot");
            Assert(stop.TryPrepare(), "prepare a stop that also writes the owner's slot");
            OwnerExportSource captured = null;
            bool recorded = false;
            Assert(!candidate.TrySaveOwner(ticket, aScope, checkpoint, character, retained, out var slotError, out var slotRefusal,
                    () =>
                    {
                        Assert(candidate.TryCaptureOwnerExport(ticket, out captured), "capture after the owner's state was applied");
                        throw new IOException("injected slot failure");
                    }, _ => recorded = true,TerminalPose()) &&
                slotError.Contains("injected slot failure") && slotRefusal == EmbeddedOwnerSaveRefusal.None && !recorded &&
                captured.Owner == playerA && captured.World.Players.ContainsKey(playerB) && captured.World.Players[playerA].Food == 74f &&
                (!flight||captured.World.Players[playerA].SupportPos==chosenFlightPos)&&
                !stop.HasConfirmedDrain && !stop.RequiresRecovery(prepared: true) && PublishedRoute() && !b.WasDisconnected,
                "a slot that cannot be written leaves the owner and the guest playing: " + slotRefusal + " / " + slotError);
            stop.Cancel();
            if(flight&&!relocated)
            {
                a.Net.PollEvents();
                Assert(!a.ReceivedAll.OfType<WorldAdminEnvelopeMsg>().Any(m=>m.SubType==AdminBodyFlightWire.ReturnNotice),
                    "reversible failed slot save does not recall live flight");
            }
            character.ConsumeSequence++; // the client numbers every capture anew
            Assert(stop.TryPrepare(), "prepare the still-current owned stop");
            Assert(candidate.TrySaveOwner(ticket, aScope, checkpoint, character, retained, out var error, out var refusal,flightPose:TerminalPose()) &&
                stop.HasConfirmedDrain, "canonical scoped owner retained the stationary map: " + refusal + " / " + error);
            Assert(candidate.TryCancel(ticket) && !candidate.HasCandidate, "release the exact saved writer and listener once");
            var drainClock = Stopwatch.StartNew();
            while (!(a.ReceivedFinalServerDrain && b.ReceivedFinalServerDrain) && drainClock.ElapsedMilliseconds < 5000)
            {
                a.Net.PollEvents();
                b.Net.PollEvents();
                System.Threading.Thread.Sleep(3);
            }
            Assert(a.ReceivedFinalServerDrain && b.ReceivedFinalServerDrain,
                "after persisted stop both signed Playing peers receive the exact final drain from that listener");
            Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(directory, out var saved, out _, out var cut) &&
                cut.Generation > owned.Generation && saved.Players[playerA].Food == 74f &&
                (!flight||saved.Players[playerA].SupportPos==chosenFlightPos)&&
                saved.Items[map.ItemId].LocalPos.Equals(map.LocalPos) && saved.Items[map.ItemId].LocalRot.Equals(map.LocalRot) &&
                saved.Items[map.ItemId].ItemRevision == map.ItemRevision,
                "confirmed stop persisted the exact actor and unchanged map in a new checkpoint");
        }
        finally
        {
            Array.Clear(aIdentity.PrivateKey, 0, aIdentity.PrivateKey.Length);
            Array.Clear(bIdentity.PrivateKey, 0, bIdentity.PrivateKey.Length);
        }
    }

    private static void M4OwnedRestart(string root)
    {
        string worlds = Path.Combine(root, "restart-worlds");
        string key = M4LocalOwner(root, out Guid owner);
        Guid id;
        ulong epoch;
        long lastGeneration;
        using (var first = M4SeedOwnedWorld(worlds, key, out id))
        {
            epoch = first.Database.WorldEpoch;
            Assert(first.Database.WorldId == id.ToString("N") && first.Config.AdminIds.Count == 0 &&
                first.Config.WhitelistIds.Count == 0 && first.ActiveBubbleCount == 0,
                "Origin is stable; it grants neither permanent operators nor network admission.");
            try
            {
                EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
                throw new Exception("Found an available world behind a live writer lock.");
            }
            catch (IOException) { }
            Assert(first.TryFinalizeShutdown(out var error), "Could not stop the synthetic New world: " + error);
            lastGeneration = first.Checkpoints.CurrentGeneration;
        }

        string directory = Path.Combine(worlds, id.ToString("N"));
        var before = M4FileSnapshot(directory);
        // No New descriptor or in-memory continuation is reused.
        var choice = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        var prepared = M4PrepareOwned(choice);
        Assert(choice.Generation == lastGeneration && M4SameFiles(directory, before),
            "Selecting and preparing against a stopped world only reads its exact published generation.");
        var competing = M4PrepareOwned(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key));
        using (var resumed = prepared.Open(new NullTransport()))
        {
            Assert(resumed.Database.WorldId == id.ToString("N") && resumed.Database.WorldEpoch == epoch &&
                resumed.Checkpoints.CurrentGeneration == lastGeneration && resumed.Config.AdminIds.Count == 0 &&
                resumed.Config.ImportOwnerPlayerId == Guid.Empty &&
                resumed.Database.Sidecars.TryGetValue(EmbeddedWorldOrigin.SidecarKey, out byte[] originBytes) &&
                EmbeddedWorldOrigin.TryDecode(originBytes, out var origin) && origin.OwnerPlayerId == owner,
                "Continue reloads origin, world and epoch, not a synthetic profile or new operator.");
            try
            {
                using var second = competing.Open(new NullTransport());
                throw new Exception("A competing writer opened the owned directory.");
            }
            catch (IOException) { }
            Assert(resumed.TryFinalizeShutdown(out _), "A fresh Continue can save normally.");
        }
        Assert(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key).Generation > lastGeneration,
            "The same registered identity can select the newly saved checkpoint.");
    }

    private static void M4InterruptedOwnedNew(string root)
    {
        string worlds = Path.Combine(root, "interrupted-worlds");
        string key = M4LocalOwner(root, out _);
        var selected = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var prepared = M4PrepareOwned(selected);
        Assert(!Directory.Exists(selected.WorldDirectory), "New preparation must not create even a staging directory.");

        // A pre-existing UUID, even one containing no recognized world state, belongs
        // to somebody else. Do not initialize a baseline or origin in this directory.
        Directory.CreateDirectory(selected.WorldDirectory);
        File.WriteAllText(Path.Combine(selected.WorldDirectory, WorldContentCatalog.FileName), "{invalid");
        var before = M4FileSnapshot(selected.WorldDirectory);
        M4OwnedRefuses(() => { using var failure = prepared.Open(new NullTransport()); }, "no longer an empty Embedded directory");
        Assert(M4SameFiles(selected.WorldDirectory, before), "A failed New must never adopt or write into a competing UUID.");
        try { EmbeddedOwnedWorld.SelectCurrent(worlds, Guid.Parse(selected.WorldId), key); throw new Exception("An unrelated UUID is not a Continue world."); }
        catch (Exception ex) when (ex is IOException || ex is InvalidDataException) { }
        Assert(M4SameFiles(selected.WorldDirectory, before), "A rejected Continue must not initialize or repair the world.");

        var spare = EmbeddedOwnedWorld.SelectNew(worlds, key);
        var pinned = M4PrepareOwned(spare);
        File.Copy(M4LocalOwner(root, out _), key, overwrite: true);
        M4OwnedRefuses(() => { using var wrong = pinned.Open(new NullTransport()); }, "local profile changed");
        Assert(!Directory.Exists(spare.WorldDirectory), "A switched profile before opening New must not create even the world directory.");
    }

    private static void M4OwnedOwnerBinding(string root)
    {
        string worlds = Path.Combine(root, "identity-worlds");
        string key = M4LocalOwner(root, out _);
        string other = M4LocalOwner(root, out Guid otherId);
        Guid world;
        using (var seed = M4SeedOwnedWorld(worlds, key, out world))
            Assert(seed.TryFinalizeShutdown(out _), "Managed seed stopped.");
        string dir = Path.Combine(worlds, world.ToString("N"));
        string configPath = Path.Combine(dir, "server.config.json");
        var config = ServerConfig.FromJson(File.ReadAllText(configPath));
        config.AdminIds.Add(otherId.ToString("D"));
        config.WhitelistIds.Add(otherId.ToString("D"));
        File.WriteAllText(configPath, config.ToJson());
        var before = M4FileSnapshot(dir);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, world, other), "matching Embedded origin");
        var chosen = EmbeddedOwnedWorld.SelectCurrent(worlds, world, key);
        var selectedIdentity = IdentityCrypto.ReadExistingKeyFile(key);
        string selectedKey = IdentityCrypto.ToHex(selectedIdentity.PublicKey);
        Array.Clear(selectedIdentity.PrivateKey, 0, selectedIdentity.PrivateKey.Length);
        Assert(chosen.MatchesSelectedIdentity(key, selectedIdentity.PlayerId, selectedKey) &&
            !chosen.MatchesSelectedIdentity(other, selectedIdentity.PlayerId, selectedKey) &&
            !chosen.MatchesSelectedIdentity(key, otherId, selectedKey) &&
            !chosen.MatchesSelectedIdentity(key, selectedIdentity.PlayerId, selectedKey + " ") &&
            !chosen.MatchesSelectedIdentity(" ", selectedIdentity.PlayerId, selectedKey),
            "Runtime can compare the exact selected key path, actor and public identity without exposing any credentials.");
        M4OwnedRefuses(() => PlayableWorldStartup.PrepareEmbedded(Path.Combine(root, "foreign", world.ToString("N")),
            PlayableWorldSelection.ForOwnedWorld(chosen)), "redirected");
        var prepared = M4PrepareOwned(chosen);
        File.Copy(other, key, overwrite: true);
        M4OwnedRefuses(() => { using var invalid = prepared.Open(new NullTransport()); }, "local profile changed");
        Assert(M4SameFiles(dir, before), "Rejected ownership leaves the config, current, WAL and lock marker unchanged.");
    }

    private static void M4OwnedCurrentOnly(string root)
    {
        string worlds = Path.Combine(root, "manifest-worlds");
        string key = M4LocalOwner(root, out _);
        Guid id;
        using (var seed = M4SeedOwnedWorld(worlds, key, out id))
            Assert(seed.TryFinalizeShutdown(out _), "Managed seed stopped.");
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        var waitingBackup = M4PrepareOwned(selected);
        var waitingSameNumber = M4PrepareOwned(selected);
        var waitingWrongConfig = M4PrepareOwned(selected);
        waitingWrongConfig.Config.WorldId = Guid.NewGuid().ToString("N");
        var beforeConfig = M4FileSnapshot(selected.WorldDirectory);
        M4OwnedRefuses(() => { using var invalid = waitingWrongConfig.Open(new NullTransport()); }, "configuration does not match");
        Assert(M4SameFiles(selected.WorldDirectory, beforeConfig), "The mutable launch configuration cannot change the selected world.");
        string directory = selected.WorldDirectory;
        string pointer = Path.Combine(directory, "current.manifest");
        byte[] current = File.ReadAllBytes(pointer);
        File.Copy(pointer, pointer + ".bak", overwrite: true);
        File.WriteAllText(pointer, "broken");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(directory, out _, out _, out var tolerant) &&
            tolerant.Generation == selected.Generation, "An ordinary recovery reader really can find the exact backup.");
        var before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, id, key), "verified current checkpoint");
        M4OwnedRefuses(() => { using var invalid = waitingBackup.Open(new NullTransport()); }, "verified current checkpoint");
        Assert(M4SameFiles(directory, before), "No automatic fallback or writer marker on a damaged current.");
        File.Delete(pointer);
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => EmbeddedOwnedWorld.SelectCurrent(worlds, id, key), "verified current checkpoint");
        Assert(M4SameFiles(directory, before), "A missing primary never promotes its exact backup.");

        var manifest = GenerationManifest.FromJson(System.Text.Encoding.UTF8.GetString(current));
        string template = CheckpointWriter.TemplatePath(directory);
        byte[] priorTemplate = File.ReadAllBytes(template);
        byte[] different = System.Text.Encoding.UTF8.GetBytes("SYNTHETIC checkpoint template, alternate cut");
        File.WriteAllBytes(template, different);
        manifest.TemplateSha256 = CheckpointWriter.ComputeSha256Hex(different);
        File.WriteAllText(pointer, manifest.ToJson());
        Assert(EmbeddedOwnedWorld.SelectCurrent(worlds, id, key).Generation == selected.Generation,
            "A freshly selected cut can still be valid at exactly the old generation number.");
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = waitingSameNumber.Open(new NullTransport()); }, "Embedded world changed");
        Assert(M4SameFiles(directory, before), "The old selection must not accept changed bytes at the same generation.");

        File.WriteAllBytes(template, priorTemplate);
        File.WriteAllBytes(pointer, current);
        var waitingSuccessor = M4PrepareOwned(selected);
        using (var successful = M4PrepareOwned(selected).Open(new NullTransport()))
            Assert(successful.TryFinalizeShutdown(out _), "New current saved.");
        before = M4FileSnapshot(directory);
        M4OwnedRefuses(() => { using var invalid = waitingSuccessor.Open(new NullTransport()); }, "Embedded world changed");
        Assert(M4SameFiles(directory, before), "An old selection cannot reopen a successor or rewrite its files.");
    }

    private static WorldServerHost M4SeedOwnedWorld(string root, string key, out Guid id)
    {
        var selected = EmbeddedOwnedWorld.SelectNew(root, key);
        id = Guid.Parse(selected.WorldId);
        return M4PrepareOwned(selected).Open(new NullTransport());
    }

    private static PlayableWorldStartup M4PrepareOwned(EmbeddedOwnedWorld owned) =>
        PlayableWorldStartup.PrepareEmbedded(owned.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(owned));

    private static string M4LocalOwner(string root, out Guid id)
    {
        string path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".key");
        var fixture = IdentityCrypto.LoadOrCreateKeyFile(path);
        id = fixture.PlayerId;
        Array.Clear(fixture.PrivateKey, 0, fixture.PrivateKey.Length);
        return path;
    }

    private static void M4OwnedRefuses(Action attempt, string contains = null)
    {
        try { attempt(); }
        catch (InvalidDataException e)
        {
            if (contains != null) Assert(e.Message.Contains(contains), "Unexpected refusal: " + e.Message);
            return;
        }
        throw new Exception("The invalid owned Embedded operation was accepted.");
    }

    private static Dictionary<string, string> M4FileSnapshot(string root) =>
        Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(p => Path.GetRelativePath(root, p), p => CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(p)));

    private static bool M4SameFiles(string root, Dictionary<string, string> before)
    {
        var after = M4FileSnapshot(root);
        return before.Count == after.Count && before.All(p => after.TryGetValue(p.Key, out string hash) && hash == p.Value);
    }
}
