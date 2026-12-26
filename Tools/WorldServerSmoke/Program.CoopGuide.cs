using System;
using System.IO;
using System.Linq;
using LiteNetLib;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestCoopGuideBeltGrant(string tempRoot)
    {
        string folder = Path.Combine(tempRoot, "coop-guide-belt");
        Directory.CreateDirectory(folder);
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var existing = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig
        {
            WorldId = "coop-guide-belt",
            Port = 0,
            UseRealStarterWorld = false,
            ShareMods = false,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };

        uint existingGrant, bFullSlot2;
        string markerA = CoopGuideScrollPolicy.SidecarKey(a.PlayerId);
        string markerB = CoopGuideScrollPolicy.SidecarKey(b.PlayerId);
        string markerExisting = CoopGuideScrollPolicy.SidecarKey(existing.PlayerId);

        using (var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            var eState = host.Database.GetOrCreatePlayer(existing.PlayerId, "Existing", "");
            var bState = host.Database.GetOrCreatePlayer(b.PlayerId, "FullBelt", "");
            eState.HasCompletedInitialSpawn = bState.HasCompletedInitialSpawn = true;
            host.Database.IsNewWorld = false;
            for (byte i = 0; i < 5; i++)
            {
                uint id = host.Database.AllocateItemId();
                host.Database.Items.Add(id, new ItemRecord
                {
                    ItemId = id, PrefabIndex = 80, HolderPlayerId = b.PlayerId,
                    OwnerPlayerId = b.PlayerId, AccessMode = ItemAccessMode.Personal,
                    Placement = ItemPlacementKind.PlayerBelt, SlotKey = i, Health = 1f, Amount = 1f
                });
                bState.BeltItemIds[i] = id;
            }
            bFullSlot2 = bState.BeltItemIds[2];
            Assert(host.WriteEmbeddedCheckpoint() != null, "coop guide baseline checkpoint");

            // Plugins cannot counterfeit or read the reserved guide sidecar prefix.
            Assert(!host.ModCompat.SetCustomSidecar(markerExisting, new byte[4]),
                "plugin cannot counterfeit coop guide sidecar");
            Assert(!host.ModCompat.TryGetSidecarBlob(markerExisting, out _),
                "plugin cannot read coop guide sidecar");
        }

        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, transport, config))
        {
            // Existing character receives guide on first join after update.
            AuthenticateModClient(host, transport, 91, existing, "Existing", Array.Empty<ModRegistrationRecord>(), out bool rejected);
            Assert(!rejected, "existing character joins");
            existingGrant = host.Database.Players[existing.PlayerId].BeltItemIds[0];
            Assert(existingGrant != 0 &&
                CoopGuideScrollPolicy.IsGuide(host.Database.Items[existingGrant].PrefabIndex, host.Database.Items[existingGrant].Amount) &&
                host.Database.Items[existingGrant].Placement == ItemPlacementKind.PlayerBelt &&
                host.Database.Items[existingGrant].AccessMode == ItemAccessMode.Personal &&
                host.Database.Sidecars.ContainsKey(markerExisting),
                "existing character gets Co-op Guide in free belt slot with marker");

            // Full belt leaves belt untouched and defers marker.
            AuthenticateModClient(host, transport, 92, b, "FullBelt", Array.Empty<ModRegistrationRecord>(), out rejected);
            Assert(!rejected &&
                host.Database.Players[b.PlayerId].BeltItemIds[2] == bFullSlot2 &&
                !host.Database.Sidecars.ContainsKey(markerB),
                "full belt is untouched and not falsely marked");

            // Fresh interactive player gets guide only after SpawnSelect completes.
            AuthenticateModClient(host, transport, 93, a, "Fresh", Array.Empty<ModRegistrationRecord>(), out rejected,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    Assert(!host.Database.Sidecars.ContainsKey(markerA),
                        "guide not minted before spawn selection");
                    SendModWireMsg(host, 93, new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                    var p = host.Database.Players[a.PlayerId];
                    Assert(p.HasCompletedInitialSpawn && p.BeltItemIds[0] != 0 &&
                        CoopGuideScrollPolicy.IsGuide(host.Database.Items[p.BeltItemIds[0]].PrefabIndex, host.Database.Items[p.BeltItemIds[0]].Amount),
                        "fresh player receives guide before bootstrap snapshot");
                    SendModWireMsg(host, 93, new ClientBootstrapReadyMsg { SessionId = 93, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transport.Sent.Where(x => x.SessionId == 93).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(host, 93, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected && host.Database.Sidecars.ContainsKey(markerA), "fresh player grant committed");
            host.SimulateCrashDispose();
        }

        // Crash restart replays WAL and preserves grant + marker.
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, transport, config))
        {
            Assert(host.Database.Items.ContainsKey(existingGrant) &&
                host.Database.Players[existing.PlayerId].BeltItemIds[0] == existingGrant &&
                host.Database.Sidecars.ContainsKey(markerExisting),
                "WAL replay restores Co-op Guide item, belt slot and sidecar marker");

            // Simulate losing/dropping the guide: rejoin must NOT grant a second one.
            var lost = host.Database.Items[existingGrant];
            lost.Placement = ItemPlacementKind.WorldShore;
            lost.HolderPlayerId = Guid.Empty;
            host.Database.Players[existing.PlayerId].BeltItemIds[0] = 0;

            // Free slot 2 for full-belt player B: rejoin MUST grant it now.
            var dropped = host.Database.Items[bFullSlot2];
            dropped.Placement = ItemPlacementKind.WorldShore;
            dropped.HolderPlayerId = Guid.Empty;
            host.Database.Players[b.PlayerId].BeltItemIds[2] = 0;
            // No checkpoint between freeing the slot and journaling its new occupant.

            AuthenticateModClient(host, transport, 94, existing, "Existing", Array.Empty<ModRegistrationRecord>(), out bool rejected);
            Assert(!rejected && host.Database.Players[existing.PlayerId].BeltItemIds[0] == 0,
                "lost guide is never reissued on rejoin");

            AuthenticateModClient(host, transport, 95, b, "FullBelt", Array.Empty<ModRegistrationRecord>(), out rejected);
            uint bGrant = host.Database.Players[b.PlayerId].BeltItemIds[2];
            Assert(!rejected && bGrant != 0 &&
                CoopGuideScrollPolicy.IsGuide(host.Database.Items[bGrant].PrefabIndex, host.Database.Items[bGrant].Amount) &&
                host.Database.Sidecars.ContainsKey(markerB),
                "full-belt player receives guide after freeing a slot and rejoining");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            uint id = host.Database.Players[b.PlayerId].BeltItemIds[2];
            Assert(id != bFullSlot2 && host.Database.Items[bFullSlot2].HolderPlayerId == Guid.Empty &&
                host.Database.Items[bFullSlot2].Placement == ItemPlacementKind.WorldShore &&
                BitConverter.ToUInt32(host.Database.Sidecars[markerB], 0) == id &&
                host.Economy.GrantCoopGuideBelt(b.PlayerId, 100) == null,
                "replay restores the displaced item and the one-time Guide entitlement");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint before portable export");
        }

        // Portable transfer exports (both world-only and owner copy) must exclude the Co-op Guide
        // and clear its belt slot in owner metadata so vanilla Solo never loads prefab 91 amount 100.
        string worldOnlyOut = Path.Combine(tempRoot, "coop-guide-portable-world.json");
        string ownerCopyOut = Path.Combine(tempRoot, "coop-guide-portable-owner.json");
        var ownerExportCfg = new ServerConfig
        {
            WorldId = config.WorldId,
            ImportOwnerPlayerId = b.PlayerId,
            UseRealStarterWorld = false,
            ShareMods = false
        };
        SailwindCoop.Server.PortableWorldTransferCli.WriteWorldOnly(folder, worldOnlyOut, config);
        SailwindCoop.Server.PortableWorldTransferCli.WriteCopy(folder, ownerCopyOut, ownerExportCfg, b.PlayerId);
        var worldTransfer = PortableTransferReader.Parse(File.ReadAllBytes(worldOnlyOut));
        var ownerTransfer = PortableTransferReader.Parse(File.ReadAllBytes(ownerCopyOut));
        Assert(!worldTransfer.Bootstrap.Items.Any(i => CoopGuideScrollPolicy.IsGuide(i.PrefabIndex, i.Amount)),
            "world-only portable export excludes Co-op Guide scrolls");
        Assert(!ownerTransfer.Bootstrap.Items.Any(i => CoopGuideScrollPolicy.IsGuide(i.PrefabIndex, i.Amount)) &&
            ownerTransfer.Bootstrap.Player.BeltItemIds[2] == 0,
            "owner portable export excludes Co-op Guide scroll and clears its belt slot");

        TestCoopGuideWithPendingVanillaOwnerImport(tempRoot);
        TestCoopGuideDefersReturningScopedBootstrap(tempRoot);
    }

    private static void TestCoopGuideWithPendingVanillaOwnerImport(string tempRoot)
    {
        // Case 1: pending private owner import with 4 imported belt items ->
        // non-owner gets guide normally; owner claims imported belt AND gets guide in slot 4.
        RunPendingImportCase(tempRoot, "coop-guide-import-4", importedBeltSlots: 4);
        // Case 2: pending private owner import with 5 full belt items ->
        // owner keeps all 5 imported items untouched and guide is deferred (no sidecar marker).
        RunPendingImportCase(tempRoot, "coop-guide-import-5", importedBeltSlots: 5);
    }

    private static void RunPendingImportCase(string tempRoot, string name, int importedBeltSlots)
    {
        string folder = Path.Combine(tempRoot, name);
        Directory.CreateDirectory(folder);
        var owner = IdentityCrypto.GenerateIdentity();
        var guest = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig
        {
            WorldId = name,
            Port = 0,
            UseRealStarterWorld = false,
            ShareMods = false,
            ImportOwnerPlayerId = owner.PlayerId,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice
        };

        var importedIds = new uint[importedBeltSlots];
        using (var seed = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            seed.Database.IsNewWorld = false;
            var importedProfile = new PlayerRecord { PlayerId = owner.PlayerId, Food = 78f };
            for (byte i = 0; i < importedBeltSlots; i++)
            {
                uint id = seed.Database.AllocateItemId();
                importedIds[i] = id;
                importedProfile.BeltItemIds[i] = id;
                seed.Database.Items[id] = new ItemRecord
                {
                    ItemId = id, PrefabIndex = 80, HolderPlayerId = Guid.Empty,
                    OwnerPlayerId = owner.PlayerId, AccessMode = ItemAccessMode.Personal,
                    Placement = ItemPlacementKind.PlayerBelt, SlotKey = i, Health = 1f, Amount = 1f
                };
            }
            VanillaOwnerImport.Capture(seed.Database, importedProfile, Array.Empty<MissionEntry>(), privateWallet: true);
            Assert(seed.WriteEmbeddedCheckpoint() != null, name + " baseline checkpoint");
        }

        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, transport, config))
        {
            // Non-owner joining while owner import is pending still gets their own Co-op Guide.
            AuthenticateModClient(host, transport, 111, guest, "Guest", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    SendModWireMsg(host, 111, new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                    SendModWireMsg(host, 111, new ClientBootstrapReadyMsg { SessionId = 111, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transport.Sent.Where(x => x.SessionId == 111).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(host, 111, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected && VanillaOwnerImport.HasPending(host.Database) &&
                host.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(guest.PlayerId)) &&
                !host.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(owner.PlayerId)),
                name + ": guest gets guide without consuming pending owner import");

            // Owner joins: claims imported belt first, then receives guide only if a slot remains.
            AuthenticateModClient(host, transport, 112, owner, "Owner", Array.Empty<ModRegistrationRecord>(), out rejected,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    SendModWireMsg(host, 112, new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                    SendModWireMsg(host, 112, new ClientBootstrapReadyMsg { SessionId = 112, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transport.Sent.Where(x => x.SessionId == 112).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(host, 112, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected && !VanillaOwnerImport.HasPending(host.Database), name + ": owner claim completes");
            var ownerRec = host.Database.Players[owner.PlayerId];
            for (int i = 0; i < importedBeltSlots; i++)
                Assert(ownerRec.BeltItemIds[i] == importedIds[i],
                    name + ": imported belt item in slot " + i + " is never displaced by Co-op Guide");

            string ownerMarker = CoopGuideScrollPolicy.SidecarKey(owner.PlayerId);
            if (importedBeltSlots < 5)
            {
                uint gId = ownerRec.BeltItemIds[importedBeltSlots];
                Assert(gId != 0 &&
                    CoopGuideScrollPolicy.IsGuide(host.Database.Items[gId].PrefabIndex, host.Database.Items[gId].Amount) &&
                    host.Database.Sidecars.ContainsKey(ownerMarker),
                    name + ": owner gets Co-op Guide in remaining free slot after import");
            }
            else
            {
                Assert(!host.Database.Sidecars.ContainsKey(ownerMarker),
                    name + ": full 5-slot imported belt defers Co-op Guide without falsely setting marker");
            }
        }
    }

    private static void TestCoopGuideDefersReturningScopedBootstrap(string tempRoot)
    {
        var cfg = new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"),
            Port = 0,
            ShareMods = false,
            UseRealStarterWorld = true,
            CatchUpMaxLoadSeconds = 30,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using var udp = new LiteNetLibWorldTransport(10, 10000);
        Assert(udp.Start("127.0.0.1", 0, 4), "bind loopback UDP for Co-op Guide scoped deferral");
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), udp, cfg,
            prelockedCheckpoints: null, standardStandaloneWorlds: true);

        TestUdpClient NewClient() => new TestUdpClient
        {
            SupportsInteractiveSpawn = true,
            PendingCompleteNativeConsumption = true,
            PendingDeckCharts = true,
            PendingCoreFeatures = ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1,
            PendingGameBuild = "1.0.4",
        };
        using var a = NewClient();
        using var c = NewClient();
        var clients = new[] { a, c };

        // Returning player C already finished initial spawn, has no stored boat and no pending import,
        // but does NOT yet have a Co-op Guide marker -> their bootstrap requires a WAL grant.
        var cProfile = host.Database.GetOrCreatePlayerWithOptions(c.Identity.PlayerId, "ReturningGuide",
            "npc:auto|scoped", sharedTreasuryDefault: false, deferStarterGrant: true);
        cProfile.HasCompletedInitialSpawn = true;
        Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint returning player without guide");

        BubbleControlEnvelopeMsg[] Events(TestUdpClient client, ScopedAuthorityOp op) =>
            client.ReceivedAll.OfType<BubbleControlEnvelopeMsg>().Where(e => e.SubType == (ushort)op).ToArray();
        void Wait(Func<bool> done) => PumpUntilAll(done, 5000, host, clients);
        ScopedJoinKey BeginKey(TestUdpClient client)
        {
            Wait(() => client.BootstrapEnds == 1 && Events(client, ScopedAuthorityOp.JoinBegin).Length == 1);
            Assert(ScopedAuthorityWire.TryKey(Events(client, ScopedAuthorityOp.JoinBegin).Single(), out var key), "decode scoped cut");
            return key;
        }
        ScopedJoinFence SceneReady(TestUdpClient client, ScopedJoinKey key)
        {
            client.Send(new ClientBootstrapReadyMsg { SessionId = key.Session, SceneLoadOk = true, AppliedBaselineTick = key.Tick });
            Wait(() => client.CatchUpBarriers == 3 && Events(client, ScopedAuthorityOp.JoinFence).Length == 1);
            Assert(ScopedAuthorityWire.TryFence(Events(client, ScopedAuthorityOp.JoinFence).Single(), out var fence) &&
                key.Equals(fence.Key), "retain exact scoped fence");
            return fence;
        }

        foreach (var client in clients) client.Connect(udp.BoundPort, cfg.WorldId, "GuideDefer");
        Wait(() => clients.All(cl => cl.Peer.ConnectionState == ConnectionState.Connected));

        a.SendHello(cfg.WorldId, "Fresh", host.Checkpoints.TemplateSha256);
        Wait(() => a.ReceivedSpawnOptions.Count == 1);
        var opt = a.ReceivedSpawnOptions.Last().Options.First(o => o.Kind == 0 && o.Region == 0);
        a.Send(new SpawnSelectMsg { OptionId = opt.OptionId, Kind = opt.Kind, Region = opt.Region, VesselId = opt.VesselId });
        var keyA = BeginKey(a);

        // While A is actively loading its scoped cut, returning player C joins and needs a Co-op Guide grant.
        string markerC = CoopGuideScrollPolicy.SidecarKey(c.Identity.PlayerId);
        c.SendHello(cfg.WorldId, "ReturningGuide", host.Checkpoints.TemplateSha256);
        Wait(() => host.Sessions.ById.Values.Any(s => s.PlayerId == c.Identity.PlayerId &&
            s.Stage == PeerJoinStage.WaitingScopedBootstrap));
        PumpAllClients(host, clients, 6);
        Assert(c.BootstrapBegins == 0 && !host.Database.Sidecars.ContainsKey(markerC) &&
            host.Database.LastOperationId == keyA.OpId,
            "returning player needing Co-op Guide defers while another scoped cut is loading");

        // Finish A's cut -> C mints its Co-op Guide once and finishes without resnapshot.
        var fenceA = SceneReady(a, keyA);
        a.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fenceA));
        var keyC = BeginKey(c);
        uint cGrant = host.Database.Players[c.Identity.PlayerId].BeltItemIds[0];
        Assert(cGrant != 0 &&
            CoopGuideScrollPolicy.IsGuide(host.Database.Items[cGrant].PrefabIndex, host.Database.Items[cGrant].Amount) &&
            host.Database.Sidecars.ContainsKey(markerC),
            "returning player receives Co-op Guide once active cut clears");
        var fenceC = SceneReady(c, keyC);
        c.Send(ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, fenceC));
        Wait(() => host.PlayingCount == 2);
        Assert(clients.All(cl => Events(cl, ScopedAuthorityOp.Resnapshot).Length == 0),
            "neither client requires a resnapshot after deferred Co-op Guide grant");
    }
}
