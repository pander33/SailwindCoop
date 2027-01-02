using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private static int _passed;
    // --shard=i/n runs every n-th test, so independent processes can share one full run. --only=text selects tests by name.
    private static int _shard, _shards = 1, _testIndex;
    private static string _only;
    private static int _failed;

    private static void Assert(bool cond, string message)
    {
        if (!cond) throw new Exception(message);
    }

    private static void Test(string name, Action body)
    {
        if (_testIndex++ % _shards != _shard || _only != null && name.IndexOf(_only, StringComparison.OrdinalIgnoreCase) < 0) return;
        try
        {
            body();
            _passed++;
            Console.WriteLine("PASS " + name);
        }
        catch (Exception ex)
        {
            _failed++;
            Console.Error.WriteLine("FAIL " + name + ": " + ex);
        }
    }

    // For worlds hosted inside the game and fenced World Pack delivery: both exist on Windows only.
    private static void TestOnWindows(string name, Action body)
    {
        if (OperatingSystem.IsWindows()) Test(name, body);
        else if (_testIndex++ % _shards == _shard) Console.WriteLine("SKIP (Windows only) " + name);
    }

    private static void TestBetterPortsDockDeparture()
    {
        var compat = new ServerModCompatCoordinator(new WorldDatabase(), new ServerConfig());
        var tx = new CapturingTransport();
        ModCompatSenderContext Player(uint id) => new ModCompatSenderContext
        {
            NetId = id, SessionId = id, IsPlaying = true, ModFeatures = ModFeatures.BetterPorts
        };
        var first = Player(2);
        var second = Player(3);
        var observer = Player(4);
        var peers = new[] { first, second, observer };
        var writer = new NetDataWriter();
        new BetterPortsDockMsg { Closed = true }.Serialize(writer);
        foreach (var actor in new[] { first, second })
            Assert(compat.HandleModMessage(MsgType.BetterPortsDock, writer.CopyData(), actor, tx, peers),
                "server accepts dock presence from either participant");
        Assert(tx.Sent.Any(p => p.SessionId == observer.SessionId && p.Msg is BetterPortsDockMsg dock && dock.Closed),
            "observer sees occupied dock");
        tx.Sent.Clear();
        compat.OnPeerDisconnected(first.NetId, tx, new[] { second, observer });
        Assert(!tx.Sent.Any(p => p.Msg is BetterPortsDockMsg dock && !dock.Closed), "second occupant keeps dock closed");
        compat.OnPeerDisconnected(second.NetId, tx, new[] { observer });
        compat.OnPeerDisconnected(second.NetId, tx, new[] { observer });
        Assert(tx.Sent.Count(p => p.SessionId == observer.SessionId && p.Msg is BetterPortsDockMsg dock && !dock.Closed) == 1,
            "only the final departure reopens the dock, once");
    }

    private static void TestTradeBookQuotes()
    {
        var compat = new ServerModCompatCoordinator(new WorldDatabase(), new ServerConfig());
        var leader = new ModCompatSenderContext { NetId = 2, SessionId = 1, IsPlaying = true, IsBubbleLeader = true };
        compat.SetPrimaryEconomyLeader(leader.NetId);
        bool Send(INetMessage message)
        {
            var writer = new NetDataWriter();
            message.Serialize(writer);
            return compat.HandleModMessage(message.Type, writer.CopyData(), leader, null, new[] { leader });
        }
        PortMarketWorldSnapshot Port()
        {
            compat.PopulateEconomySnapshot(out _, out _, out _, out _, out var ports, out _, out _);
            return ports.Single();
        }
        Assert(Send(new EconomyStateMsg { VanillaStock = true, HasFx = true, Rates = new[] { 1d, 2d, 3d, 4d },
            Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 25.2f } } } }), "seed stock");
        var local = new TradeBookQuotesMsg { MarketRevision = 1, AllowsConversion = true, Available = new[] { 41 },
            Buy = new[] { 38 }, Sell = new[] { 37 } };
        var foreign = new TradeBookQuotesMsg { MarketRevision = 1, AllowsConversion = true, CurrencyIndex = 1,
            Buy = new[] { 78 }, Sell = new[] { 72 } };
        Assert(Send(foreign) && Send(local), "accept both currencies in either order");
        var port = Port();
        Assert(port.AllowsConversion && port.AvailableToBuy.Single() == 41 && port.BuyPrices.Single() == 38 &&
            port.CurrencySells[1].Single() == 72 && port.CurrencyQuoteTimes[1] > 0, "book snapshot");
        Assert(Send(new EconomyDeltaMsg { Rates = new[] { 0d, 0.1, 0d, 0d } }) && !Send(foreign) &&
            Port().CurrencyBuys[1].Length == 0 && Port().BuyPrices.Single() == 38, "isolate changed currency");
        Assert(Send(new EconomyDeltaMsg { Changes = new[] { new MarketChange { Port = 0, Good = 0, Delta = -1 } } })
            && !Send(local) && Port().AvailableToBuy.Length == 0, "invalidate availability after trade");
        Assert(Send(new MarketQuotesMsg { MarketRevision = 3, Buy = new[] { 40 }, Sell = new[] { 39 } }) &&
            Port().AvailableToBuy.Length == 0 && Port().BuyPrices.Single() == 40, "legacy quote has no quantity");
        compat.SetPrimaryEconomyLeader(0);
        Assert(Port().BuyPrices.Length == 0, "clear prices after leader leaves");
    }

    private static void RunDedicatedParityTests(string tempRoot)
    {
        Test("WorldPrefabAuthority admission, manifest, and write barriers", () => TestPrefabAdmission(tempRoot));
        Test("WorldPrefabAuthority learning, restart, quarantine, and recovery", () => TestPrefabRecovery(tempRoot));
        Test("WorldPrefabAuthority reload, capacity, belt, hand and cargo", () => TestPrefabReload(tempRoot));
        Test("WorldPrefabAuthority asynchronous registration and live removal", () => TestLatePrefabRegistration(tempRoot));
        Test("WorldPrefabAuthority unresolved empty registration survives restart", () => TestPrefabLateRecovery(tempRoot));
        Test("WorldPrefabAuthority incomplete catalog hidden closure", () => TestIncompleteCatalogHiddenClosure(tempRoot));
        Test("WorldPrefabAuthority confirmed non-item and removed catalog", () => TestConfirmedNonItemAndRemovedCatalog(tempRoot));
        Test("WorldPrefabAuthority late catalog across reload", () => TestLateCatalogAcrossReload(tempRoot));
        Test("WorldPrefabAuthority qualified API version differs from plugin version", () => TestQualifiedApiPrefabVersion(tempRoot));
        Test("WorldPrefabAuthority mixed manifest and sidecar budgets", () => TestMixedPrefabManifest(tempRoot));
        Test("WorldPrefabAuthority TestHostedCatalogDedicatedReopen", () => TestHostedCatalogDedicatedReopen(tempRoot));
        Test("TestReloadRetiresCheckingMods", () => TestReloadRetiresCheckingMods(tempRoot));
        Test("TestFilteredOfferTotalsAndIndexes", () => TestFilteredOfferTotalsAndIndexes(tempRoot));
        Test("BetterPorts dock reopens only on the last server departure", TestBetterPortsDockDeparture);
        Test("Playable WST8 startup across Dedicated and embedded configurations", () => TestPlayableWorldStartup(tempRoot));
        Test("Embedded owner start uses exact route, identity and join cuts", TestEmbeddedOwnerAdmission);
        Test("Embedded owner attempt expires and retires only its exact route", TestEmbeddedOwnerAttemptLifetime);
        Test("Embedded owner connect data correlates one exact loopback peer", TestEmbeddedOwnerConnectData);
        Test("Embedded candidate lease releases only its own startup world", () => TestEmbeddedStartCandidate(tempRoot));
        Test("Private Embedded loopback proves signed owner and manifest without publishing", () => TestEmbeddedSignedOwnerProbe(tempRoot));
        Test("Private Embedded owner reaches canonical spawn commit without scene readiness", () => TestEmbeddedOwnerSpawnCut(tempRoot));
        RunEmbeddedWorldOriginTests();
        RunEmbeddedOwnedWorldTests(tempRoot);
        RunLargeWorldBootstrapTests(tempRoot);
        RunStorageRegressionTests(tempRoot);
        RunBackgroundCheckpointTests(tempRoot);
        Test("Dedicated server loop waits 1 ms on Windows instead of a 15 ms timer step", TestWindowsTimerPeriod);
        RunM5OwnedPackStageTests(tempRoot);
        Test("Fresh Dedicated profile admits verified native domains without a hard patch-version gate", () => TestNativeDomainAdmission(tempRoot));
        AtomicCatalogCases.Run(Test, tempRoot);
        RunAtomicCatalogClosureTests(tempRoot);
        RunAtomicCatalogPromotionTests(tempRoot);
        Test("Durable public deck chart snapshot boundary", TestDurableChartSnapshot);
        Test("Durable public deck chart actual checkpoint restart", () => TestDurableChartCheckpoint(tempRoot));
        Test("Dedicated UDP chart edit during join, recovery and same-frame pour to belt for guest and leader", () => TestDeckChartUdp(tempRoot));
        RunM4OrdinaryBPlayingTests(tempRoot);
        RunM4EmbeddedGuestAdmissionTests(tempRoot);
        RunEmbeddedFailureCutTests(tempRoot);
        RunScopedAuthorityTests(tempRoot);
        RunDedicatedCaulkSmoke(tempRoot);
        Test("Atomic vanilla exchange with competing crew expense, legacy observer and crash", () => TestVanillaExchange(tempRoot));
        Test("Vanilla warehouse live FX, competing last unit, stale owner, sale, and crash recovery", () => TestLiveWarehouse(tempRoot));
        Test("Sailwind 1.0.3 checkout spawns above the tilted market without moving saved cargo", () => TestLiveWarehouseNativeSpawn(tempRoot));
        Test("Negotiated vanilla warehouse stock seeds before the first trade", () => TestVanillaWarehouseStockBootstrap(tempRoot));
        Test("Mission office goods keep their wire form and rules", TestMissionOfficeStock);
        Test("Mission offices are shared and survive a change of market leader", () => TestSharedMissionOffices(tempRoot));
        Test("Wallet receipts across restart, duplicate acknowledgements and returned transfers", () => TestWalletRestart(tempRoot));
        Test("Exact hand offers stay private to negotiated players without settling money", () => TestExactHandOfferRelay(tempRoot));
        RunNativeWaterSmoke(tempRoot);
        RunNativeShipyardTests(tempRoot);
        Test("Offline reset uses the selected Dedicated world's config grammar", () => TestDedicatedOfflineResetConfig(tempRoot));
        RunHandTransferTests(tempRoot);
        RunNativeConsumptionTests(tempRoot);
        Test("Verified native compass catalogue maps to 1.0.4 port, pose and price", TestVanillaShelfPilotCatalogue);
        RunNativeShelfCheckoutTests(tempRoot);
        Test("Dedicated wallet transfer revalidates balances and accounts after plugin policy", () => TestWalletTransferAfterPolicy(tempRoot));
        Test("Dedicated native wallet changes and transfers share one reliable UDP stream", () => TestDedicatedWalletTransferOrder(tempRoot));
        Test("Combined vanilla warehouse and shelf protections negotiate independently", () => TestCombinedVanillaTradeAdmission(tempRoot));
        Test("Negotiated native shelf contention, cancellation and recovery", () => TestNativeShelfReservations(tempRoot));
        Test("Native build identity uses exact version, assembly and independent grants", TestSailwindBuildProfiles);
        Test("A native mooring cancel crosses a roster epoch only to the same current simulator", () => TestNativeMooringCancellationRoute(tempRoot));
        Test("Dedicated retained operation excludes retired outputs but keeps siblings", () => TestRetiredOperationProjection(tempRoot));
        Test("Dedicated mission hand-in targets one journal and never a neighboring crew", () => TestMissionDeliveryRoute(tempRoot));
        Test("Mission calendar handles empty servers, postal exclusions and checkpoint reload", () => TestMissionCalendar(tempRoot));
        Test("NoDeadline pays full cash and reputation for overdue cargo", () =>
            TestPreparedMissionLog(tempRoot, shared: true, zero: false, noDeadline: true));
        Test("Bound native freight: partial hand-in, cancellation, crash replay and recycled slot", () => TestBoundFreight(tempRoot));
        Test("Canonical mission office debit survives lost result, retry and cold restart", () => TestCanonicalMissionOfficeAtomic(tempRoot));
        Test("Canonical Dedicated mission accepts all cargo across crews and restarts exactly once",
            () => TestCanonicalMissionAccept(tempRoot));
        Test("Native freight grants share settlement limits and preserve historic WAL facts",
            () => TestCanonicalGrantDomain(tempRoot));
        Test("Concurrent native board selections reserve one active route per crew",
            () => TestCanonicalCrewBoardRace(tempRoot));
        RunPro6ProfileUpgradeTests(tempRoot);
        RunNativeOnsenTests(tempRoot);
        Test("Private freight profiles migrate real legacy checkpoint files and remain bounded after restart",
            () => TestPrivateFreightProfileMigration(tempRoot));
        Test("Exact freight projection distinguishes plain, unknown, foreign and stale cargo", TestExactMissionCargoProjection);
        Test("Salt mission cargo presentation rejects foreign or retired items and waits for exact identity", TestSaltMissionCargoPresentation);
        Test("Mission board retries use the original request after timeout and accept late receipts", TestMissionBoardRetries);
        Test("Legacy mission advertisements never migrate to another item, crew or mission", TestLegacyMissionAdvertisement);
        Test("Closed legacy mission cargo remains physically unchanged and cannot join a recycled slot", () => TestClosedLegacyMissionCargo(tempRoot));
        Test("Vanilla freight uses native Lagoon currency and reputation regions", () => TestPreparedMissionNativeRegions(tempRoot));
        Test("Mission scenes require an exact claimed cohort and each dependency", () => TestMissionSceneProfileNegotiation(tempRoot));
        Test("Mission port policy permits ordinary fallback but not stale prepared settlement", () => TestMissionPortPolicyRouting(tempRoot));
        Test("Missions priced by a mod are handed in through a leader of the same crew", () => TestModMissionHandIn(tempRoot));
        Test("Dedicated mission retry drops stale leader and requester routes", () => TestStaleMissionRouteRetry(tempRoot));
        Test("Foreign bubble leader receives mission cargo ownership on prewarm, deliver, and release",
            () => TestForeignBubbleLeaderMissionOwnershipSync(tempRoot));
        Test("Evicted live cargo returns on boats, shore and in hands before mission use",
            () => TestEvictedLiveCargoRevival(tempRoot));
        Test("Dedicated staged cargo is settled by the server", () => TestStagedMissionDelivery(tempRoot));
        Test("Dedicated released cargo requires a current holder drop and leader trigger", () => TestReleasedMissionDelivery(tempRoot));
        Test("Released mission receipts survive topology, releaser exit and reused connections",
            () => TestReleasedMissionObserverRouteChanges(tempRoot));
        Test("Prepared mission logs only the treasury submitter and retains legitimate zero payouts", () =>
        {
            TestPreparedMissionLog(tempRoot, shared: true, zero: false);
            TestPreparedMissionLog(tempRoot, shared: false, zero: true);
        });
        Test("Prepared mission history is private and survives a crash without replaying payment", () =>
            TestPrivatePreparedMissionHistory(tempRoot));
        Test("Prepared freight logs split the late fee separately across three personal wallets", () =>
        {
            TestPreparedMissionLog(tempRoot, shared: false, zero: false, threeWayPrice: 3);
            TestPreparedMissionLog(tempRoot, shared: false, zero: false, threeWayPrice: 5);
        });
        RunJoinAttemptLimiterTests(tempRoot);
        RunSecureLayerTests();
        RunSecureJoinTests(tempRoot);
        RunSecureClientLoginTests();
        Test("Secure crypto matches reference", TestSecureCryptoReference);
        Test("Dedicated pause and resume by token without AdminIds", () => TestDedicatedAdminTokenPause(tempRoot));
        Test("Access changes commit before permissions, roster and disconnects", () => TestAccessConfigTransaction(tempRoot));
        Test("Live Dedicated admin commands ignore retired config keys without restoring stale operator settings",
            () => TestDedicatedRetiredConfigAdmin(tempRoot));
        Test("Live Dedicated access writes reject rerouted configs and foreign backups",
            () => TestDedicatedAccessConfigEditWhileRunning(tempRoot));
        Test("Dedicated treasury export and retired routes", () => TestDedicatedTreasuryAndRetiredRoutes(tempRoot));
        Test("Embedded metadata-only mod compatibility", () => TestModManifestParity(tempRoot));
        Test("Unknown mod policy config", TestUnknownModConfig);
        Test("Every mod with an adapter is known", TestAdaptedModsAreKnown);
        Test("Unknown mod list fits the manifest", TestUnknownModManifestRows);
        Test("Prohibited mods pack and validate on protocol 156", TestProhibitedModRows);
        Test("Prohibited mods respect the settings budget and protected plugins", TestProhibitedModBudget);
        Test("Prohibited mods identify only rejected extras", () => TestProhibitedModAdmission(tempRoot));
        Test("Unknown mods are reported, asked about or refused", () => TestUnknownModAdmission(tempRoot));
        Test("A pinned unknown mod does not lock the world", () => TestPinnedUnknownMod(tempRoot));
        Test("Dedicated backup rotation, restore and first-launch defaults", () => TestDedicatedBackups(tempRoot));
        Test("Dedicated backup rotation preserves recoverable points with missing entries", () => TestBackupRotationKeepsVerifiedRecoveryPoints(tempRoot, BackupDamage.MissingEntry));
        Test("Dedicated backup rotation preserves recoverable points with modified payloads", () => TestBackupRotationKeepsVerifiedRecoveryPoints(tempRoot, BackupDamage.ModifiedPayload));
        Test("Dedicated backup rotation preserves recoverable points with mismatched manifest cuts", () => TestBackupRotationKeepsVerifiedRecoveryPoints(tempRoot, BackupDamage.ManifestOperation));
        Test("Verified crew backup restores players, treasury, cargo and mission state to a fresh directory", () => TestCrewBackupRestore(tempRoot));
        Test("Author port preflight matches WorldServer and preserves the source", () => TestMapAuthorPortCatalog(tempRoot));
        Test("Pinned catalogs and offline hands survive standalone hot backup", () => TestPinnedBackupRecovery(tempRoot));
        Test("Checkpoint templates require exact baseline on restart", () => TestTemplateRecovery(tempRoot));
        Test("WAL rejects complete corruption and gaps without truncation", () => TestJournalCorruption(tempRoot));
        Test("Leader choice uses live network and checkpoint measurements", TestLeaderLinkTelemetry);
        Test("Bubble leader changes only after a lasting link difference or a lost leader", TestSteadyBubbleLeader);
        Test("Bubble epoch follows the leader, not members or boats", TestBubbleEpochFollowsLeader);
        Test("A newcomer takes the lead only from a poor link", TestNewcomerDoesNotTakeLead);
        Test("A join or departure leaves the leader's vessel lease alone", () => TestJoinKeepsScopedLease(tempRoot));
        Test("A boat entering a bubble is handed over alone", () => TestEnteringBoatHandsOverAlone(tempRoot));
        Test("A loading guest is restarted by a boat change, not by a member change", () => TestJoinFenceFollowsBoats(tempRoot));
        Test("Native lamp baseline skips member joins but updates when a boat enters at the same cut",
            () => TestLampBaselineSkipsMemberChangeButFollowsBoatEntry(tempRoot));
        Test("Equal-epoch member join re-emits active CrestPrewarmVisual to prewarming leader",
            () => TestCrestPrewarmVisualReemitsOnEqualEpochMemberChange(tempRoot));
        Test("SE rig continuity: successful order after requester moved bubble", () => SERefitAfterBubbleChange(tempRoot,false));
        Test("SE rig continuity: cancelled order after requester moved bubble", () => SERefitAfterBubbleChange(tempRoot,true));
        Test("SE rig continuity: world admission", SEAdmission);
        Test("SE rig continuity: incompatible legacy stock never reaches the WAL", () => SERefitStorageMigration(tempRoot));
        Test("SE rig continuity: existing modless observer and per-vessel handover", () => SEInSessionHandover(tempRoot));
        Test("SE rig continuity: failed capture, sail identity and WAL", () => SERefitStorage(tempRoot));
        Test("SE rig continuity: forwarded requests and failure responses", () => SERefitRouting(tempRoot));
        Test("Shipyard preview prevents false DegradedHost demotion and resumes checks on exit",
            () => TestShipyardPreviewPreventsDegradedHostHandover(tempRoot));
        Test("Shipyard preview preserves heartbeat hang failover and multi-boat checkpoint checks",
            () => TestShipyardPreviewLivenessGuards(tempRoot));
        Test("Shipyard preview defers score-only leader churn while preserving immediate failover",
            TestShipyardPreviewDefersScoreOnlyLeaderSwitch);
        Test("Shipyard preview survives ScopedAuthorityV1 epoch turnover on crewmate join",
            () => TestShipyardPreviewSurvivesScopedEpochTurnover(tempRoot));
        Test("Shipyard preview rejects cross-bubble, stored, and unauthorized-crew spoofs and clears on stage drop/disconnect",
            () => TestShipyardPreviewAntiSpoofAndCleanup(tempRoot));
        Test("Shipyard preview survives Confirm Order generation bump under ScopedAuthorityV1",
            () => TestShipyardPreviewConfirmOrderGenBump(tempRoot));
        Test("Shipyard preview resumes checkpoint stall detection after second boat finishes handover",
            () => TestShipyardPreviewTwoBoatHandoverThenStall(tempRoot));
        Test("Items sent by a leader who was just replaced are created exactly once", () => TestFormerLeaderItems(tempRoot));
        Test("Virtual Crew BTB: only a committed native item trade sends its captain a matching WAL receipt", () => TestNativeCrewBookReceipts(tempRoot));
        Test("Virtual Crew BTB: guest native sale survives checkpoint before wallet", () => TestGuestCrewSaleCheckpoint(tempRoot));
        Test("Virtual Crew BTB: abandoned guest sale permits ordinary sale after rejoin", () => TestGuestCrewSaleAfterReconnect(tempRoot));
        Test("A bought or sold item survives a crash before the next checkpoint", () => TestItemsSurviveCrash(tempRoot));
        Test(nameof(TestCommittedCartWalBeforeCheckpoint), () => TestCommittedCartWalBeforeCheckpoint(tempRoot));
        Test("Paid cart trade crew depositor survives WAL-only restart", () => TestPaidCartTradeCrash(tempRoot, shared: true));
        Test("Paid cart trade personal and ordinary items survive WAL-only restart", () => TestPaidCartTradeCrash(tempRoot, shared: false));
        Test("Paid cart trade legacy records recover only proven personal owner", () => TestLegacyPaidCartTradeReplay(tempRoot));
        Test("Trade settlement: bounded evidence preserves a pending purchase", () => TestTradeEvidenceSaturation(tempRoot));
        Test("Trade settlement: all pending evidence retires a purchase before eviction", () => TestAllPendingTradeEvidenceCap(tempRoot));
        Test("Trade settlement: hand return and late rejected/accepted requests", () => TestSaleReturnAndLateRejectedReceipt(tempRoot));
        Test("Trade settlement: missing support retains the exact recovery preimage", () => TestSaleReturnWithoutSupportKeepsEvidence(tempRoot));
        Test("Trade settlement: refused and expired sales restore their live item", () => TestRejectedSaleRestoresLiveItem(tempRoot));
        Test("Trade settlement: ModWorldOperation cannot consume or update an unpaid source", () => TestUnpaidModWorldOperationFence(tempRoot));
        Test("Trade settlement: guest proof cannot be claimed or rejected by another actor or batch", () => TestGuestSaleExactProof(tempRoot, false));
        Test("Trade settlement: previous-world receipt cannot restore a current guest batch", () => TestGuestSaleExactProof(tempRoot, true));
        Test("Trade settlement: protected sale and marked purchase require the legal actor", () => TestOrdinaryTradeOwner(tempRoot));
        Test("Trade settlement: reentrant expiry cannot remove the reciprocal leg of an in-progress item commit", () => TestTradeRetirementReentrancy(tempRoot));
        Test("Trade settlement: ownership request waits until purchase is committed", () => TestTradeOwnershipMutationFence(tempRoot));
        Test("Trade settlement: plugin ownership and despawn wait until purchase is committed", () => TestTradePluginOwnershipMutationFence(tempRoot));
        Test("Purchase recovery: belt replacement preserves both items", () => TestBeltReplacement(tempRoot));
        Test("Purchase recovery: house and vessel recheck plugin spending", () => TestPurchaseAfterPolicy(tempRoot));
        Test("Vessel sale rechecks ownership after nested policy sale", () => TestNestedSale(tempRoot));
        Test("BoatColors sold clone paint is removed live and after WAL replay, retaining stored and sibling paint", () => TestSoldClonePaint(tempRoot));
        Test("BoatColors sold clone paint and damage stay absent across a vacant-slot checkpoint and reuse", () => TestSoldClonePaint(tempRoot, checkpointWhileVacant: true));
        Test("Dedicated vessel motion is ordered across Far, checkpoint and handover", () => TestVesselPoseOrder(tempRoot));
        Test("Dedicated prewarm chooses one wave source across active neighbors", () => TestSingleWavePrewarmSource(tempRoot));
        Test("Dedicated atomic Crest clock reaches only current opted-in followers", () => TestAtomicFollowerCrestRouting(tempRoot));
        Test("Anchor state route proves producer scope and reliable lease on relay", () => TestAnchorRoute(tempRoot));
        Test("Anchor state route also fences the negotiated non-scoped world", () => TestLegacyAnchorRoute(tempRoot));
        Test("Anchor grant before first hull pose gates 0->T requests while keeping deck fenced", () => TestAnchorGrantBeforeFirstHullPose(tempRoot));
        Test("Scoped instrument streams preserve final delivery across negotiated route changes", () => TestScopedItemStreamRouting(tempRoot));
        Test("Dedicated telemetry retains a bounded tick window independent of lifetime peaks", TestTickWindowTelemetry);
        Test("Catch-up mailbox telemetry observes pending messages and oldest backlog age without consuming them", TestCatchUpQueueTelemetry);
        Test("Catch-up enqueue stamps a fresh backlog and its committed status is read only", () => TestRealCatchUpQueueTelemetry(tempRoot));
        Test("Managed carrier fee profile exact native rounding, pin and admission", () => TestCarrierFeeProfile(tempRoot));
        Test("Dedicated carrier ages agree in warm state, cold bootstrap and restart", () => TestCanonicalCargoAge(tempRoot));
        Test("Dedicated carrier ages follow same-bubble routing into the port", () => TestCargoAgeRouteEntry(tempRoot));
        Test("Dedicated carrier ages are replayed after scoped refresh without route echoes", () => TestCargoAgeRouteRefresh(tempRoot));
        Test("Dedicated stale loose-item poses cannot undo a newer anchor", () => TestLooseItemPoseOrder(tempRoot));
        Test("Dedicated public hand identity survives rejoin, merge and belt withdrawal", () => TestDedicatedPublicHands(tempRoot));
        Test("Leaderless shore release self receipt needs the exact native witness", TestLeaderlessShoreWitness);
        Test("Leaderless shore release reaches the elected other simulator once", () => TestLeaderlessShoreRelease(tempRoot, false));
        Test("Leaderless shore release reaches the newly elected holder once", () => TestLeaderlessShoreRelease(tempRoot, true));
        Test("Leaderless shore release from a canonical belt reaches another simulator in order", () => TestLeaderlessShoreRelease(tempRoot, false, true));
        Test("Leaderless shore release from a canonical belt crosses self election in order", () => TestLeaderlessShoreRelease(tempRoot, true, true));
        Test("Scoped public hand baseline is sent after the matching live grant", () => TestScopedPublicHandAfterGrant(tempRoot));
        Test("A split leader and the demoted merge observer receive a stationary companion hand after assignment", () => TestSplitPublicHands(tempRoot));
        Test("Public hand survives bubble departure, stale leader release and role swap", () => TestPublicHandSplitMergeAndRoleSwap(tempRoot));
        Test("Public hand real disconnect publishes authoritative release while preserving belt", () => TestPublicHandDisconnectReleaseAndBelt(tempRoot));
        Test("Item structural ancestry follows the exact container root and rejects broken edges", TestStructuralItemAncestry);
        Test("Native socket plans use exact custody, occupancy and versioned checkpoint facts", TestNativeLampSocketPlans);
        Test("Native wall plans keep exact hull/body placement, custody and lifecycle without writing", TestNativeWallPlacementPlan);
        Test("Typed native wall cut survives interrupted placement and fails closed on identity drift", () => TestNativeWallStorage(tempRoot));
        Test("Native lamp socket WAL, exact recovery, official ZIP and earlier WST8 downgrade fences", () => TestNativeLampSocketStorage(tempRoot));
        Test("Native socket packet ingress requires scope, actor reach and exact lease before commit", () => TestNativeLampSocketIngress(tempRoot));
        Test("Native wall proof and endpoint seeds survive changed interest and hull authority", () => TestNativeLampSocketIngress(tempRoot, true));
        Test("New wall hook retains exact lamp ownership across handover and detach", () => TestNativeLampSocketIngress(tempRoot, true, true));
        Test("Native endpoint seeds stage all dependencies and only recover current identities", TestNativeFittingProjection);
        Test("Dedicated peer manifests cannot resurrect retired items; admin moves publish only after WAL", () => TestItemRetirementAndAdminMove(tempRoot));
        Test("Contents of a despawned crate stay reachable where the crate was", () => TestDespawnedCrateReleasesContents(tempRoot));
        Test("The item repair tool changes only what the deck cache bug damaged", TestWorldItemRepairPlan);
        Test("Diagnostics name why an item disappeared and who simulates a ship", () => TestWorldDiagnostics(tempRoot));
        Test("Dedicated deck manifest relays retain hull pose without masquerading as server body restores", () => TestDedicatedDeckManifestRelay(tempRoot));
        RunModBondTests(tempRoot);
        Test("Vanilla export checkpoint preserves private mod data and authoritative rates", () => TestVanillaExportStateCheckpoint(tempRoot));
        Test("Ephemeral shops, forage and doors survive a checkpoint restart", () => TestEphemeralWorldCheckpoint(tempRoot));
        Test("Legacy forage template migrates only once", () => TestLegacyForageTemplateMigration(tempRoot));
        Test("Full blank checkpoint capacity keeps world usable", () => TestFullForageCheckpointCapacity(tempRoot, false));
        Test("Full legacy checkpoint capacity defers forage migration safely", () => TestFullForageCheckpointCapacity(tempRoot, true));
        Test("WorldServer replays collected forage cooldowns without creating items", () => TestWorldServerForage(tempRoot));
        Test("Sleep clock pacer closed-loop pacing, safety caps and hysteresis", TestSleepClockPacer);
        Test("WorldServer adaptive sea sleep ramps 4x->16x, ignores moored bubble, and drops on proximity", () => TestWorldServerAdaptiveSeaSleep(tempRoot));
        Test("Server Contracts v1 sleep sea-only denial and capped timeskip", () => TestSleepWarpPluginContract(tempRoot, denySea: true));
        Test("Server Contracts v1 sleep observer and explicit cap", () => TestSleepWarpPluginContract(tempRoot, denySea: false));
        Test("Sleep completion events", () => TestSleepCompletionEvents(tempRoot));
        Test("WorldServer owns sleep across awake joins, departures, and pending crew invitations", () => TestWorldServerSleepAdmission(tempRoot));
        Test("Legacy sea sleep completes while a live vessel transfer is still pending", () => TestLegacySleepCompletesDuringHandover(tempRoot));
        Test("Scoped sea sleep counts canonical hours during a 1x live transfer hold", () => TestScopedSleepCountsHeldClock(tempRoot));
        Test("WorldServer preserves absolute house door targets through ordinary scoped join and checkpoint", () => TestWorldServerHouseDoors(tempRoot));
        Test("D4-1 Verified Steam account blacklist is separated from native UDP and passcode", TestVerifiedSteamAdmission);
        Test("WST1вЂ“7 world, PRO5 profiles and epoch/bootstrap migration", TestWorldSchema7Migration);
        Test("Frozen 7f4b868 checkpoint and wallet WAL", () => TestStorageGoldens(tempRoot));
        Test("Fresh durable WST8 layout is sticky and fails closed before publication", () => TestDurableWorldLayout(tempRoot));
        Test("Durable rescue tickets are bound to actor and world and replay one exact decision", () => TestDurableRescueWal(tempRoot));
        Test("Staged native rescue applies fees, needs and shore atomically through a guarded WAL version", () => TestDurableNativeRescueEffects(tempRoot));
        Test("Native rescue qualification, authenticated wire, live receipt fences and restart status", () => TestNativeRescueIngress(tempRoot));
        Test("Native vessel recovery revokes a live scoped lease and rejects stale poses", () => TestNativeRescueLease(tempRoot));
        RunNativeCharacterStreamTests(tempRoot);
        Test("Combined durable rescue and socket flags remain canonical and fail closed", TestDurableLayoutCombination);
        Test("EO 1.2.4 cargo condition authority, legacy framing, restart and late join", TestEoCargoCondition);
        Test("Schema 5 upgrade retains automatic storage and verified backup", () => TestVesselMigration(tempRoot));
        Test("Verified v7 rollback copy preserves fallback and fails before upgrade", () => TestVerifiedV7RollbackCopy(tempRoot));
        Test("Verified Shipyard rig cannot roll a newer checkpoint back to a previous world", () => TestShipyardRigCheckpointSelection(tempRoot));
        Test("Raw single-player save becomes a new playable world in one server launch", () => TestRawSaveImportCli(tempRoot));
        Test("Imported ships and belt go to the configured owner, an operator or the first player", () => TestRawSaveImportClaim(tempRoot));
        RunH09PrivateImportSpawnTests(tempRoot);
        Test("Explicit owner imports private profile, belt and crew mission once through WAL", () => TestVanillaOwnerImportClaim(tempRoot));
        Test("Portable world transfer exact replay and no source writes", () => TestPortableWorldTransfer(tempRoot));
        Test("Vanilla import fresh private wallet and fail-closed raw boot", () => TestPrivateVanillaImportTransfer(tempRoot));
        Test("Interrupted Embedded replacement blocks Dedicated configuration writes", () => TestDedicatedStartupReplacementGuard(tempRoot));
        Test("Embedded manual checkpoint preserves sidecar state", () => TestEmbeddedManualCheckpointSidecar(tempRoot));
        Test("Final drain retries the checkpoint only and verifies persisted state", () => TestFinalDrainCheckpointRetry(tempRoot));
        Test("Persistent final checkpoint failure retains the previous recovery point", () => TestFinalDrainCheckpointFailure(tempRoot));
        Test("Embedded main menu exit verifies persistence before disconnecting any peer", () => TestEmbeddedMainMenuExitSaveBeforeDrain(tempRoot));
        Test("Ordinary checkpoints reject an invalid staged generation before publication", () => TestInvalidStagedCheckpoint(tempRoot));
        Test("Independent manifest fallback survives either pointer update failing", () => TestManifestSwitchFaults(tempRoot));
        Test("Covered and replayed operation receipts keep their exact result and revision", () => TestExactCheckpointReceipts(tempRoot));
        Test("Ambiguous WAL append and failed apply fence later writes and replay one effect", () => TestWalWriteFaultFence(tempRoot));
        Test("Live replay rejects unknown required WAL facts without publishing a checkpoint", () => TestRequiredWalFacts(tempRoot));
        RunDiceMatchStorageTests(tempRoot);
        RunDiceMatchTests(tempRoot);
        RunDiceOldReaderTests(tempRoot);
        Test("Dice escrow survives WAL replays and backup restore", () => TestDiceEscrowCrashRecovery(tempRoot));
        Test("Dice wallet destinations and safe Embedded export", () => TestDiceWalletDestinationsAndVanillaExport(tempRoot));
        Test("Dedicated trade routing checks world epoch", () => TestDedicatedTradeEpochRouting(tempRoot));
        Test("D5 canonical port survey matches all 32 catalog ports", TestDedicatedCanonicalPortSurvey);
        Test("Dedicated rescue planning is pure and keeps legacy shore/boat reply semantics", () => TestVesselRecoveryPlanParity(tempRoot));
        RunContentAdmissionTests(tempRoot);
        Test("Dedicated SignalFlares opt-in world migration", () => TestSignalFlareWorldMigration(tempRoot));
        Test("Dedicated consumable box transactions, replay and restock", () => TestModConsumableTransactions(tempRoot));
        Test("Dedicated consumable two-client packet flow", () => TestModConsumableRoute(tempRoot));
        Test("Dedicated operator F8 consumable debug spawn", () => TestOperatorConsumableDebugSpawn(tempRoot));
        Test("Dedicated non-leader admin F8 debug spawn", () => TestNonLeaderAdminDebugSpawn(tempRoot));
        Test("Dedicated non-leader admin debug commands", () => TestNonLeaderAdminDebugCommands(tempRoot));
        Test("Admin workbench contract authority and replay", () => TestAdminWorkbenchContract(tempRoot));
        Test("Admin workbench operation budget rotation", TestAdminWorkbenchOperationRotation);
        Test("Admin workbench strict inner wire", TestAdminWorkbenchWire);
        Test("Admin V2 contracts target identity", TestAdminV2Contracts);
        Test("Admin V2 contracts native receipt", TestAdminV2NativeReceipt);
        Test("Admin combined move longer bounded native receipt", TestAdminV2LongNativeReceipt);
        Test("Admin body flight bounded ephemeral lease", TestAdminBodyFlightLease);
        Test("Admin body flight real LAB solid", () => TestAdminBodyFlightLabUdp(tempRoot,false));
        Test("Admin body flight real LAB explicit noclip", () => TestAdminBodyFlightLabUdp(tempRoot,true));
        Test("Admin body flight scoped reducers and leadership", () => TestAdminBodyFlightReducers(tempRoot));
        Test("Admin body flight failed transfer preserves remaining candidate", () => TestAdminBodyFlightReducers(tempRoot,true));
        Test("Admin body flight negotiated projection and LIVE denial", () => TestAdminBodyFlightPeerRoute(tempRoot));
        Test("Admin free body flight LIVE Dedicated", () => TestAdminFreeBodyFlight(tempRoot,false));
        Test("Admin free body flight LIVE Embedded", () => TestAdminFreeBodyFlight(tempRoot,true));
        Test("Admin free body flight LIVE Embedded directed first guest from deck", () => TestFreeFlightDirectedGuest(tempRoot,false));
        Test("Admin free body flight LIVE Embedded directed first guest fallback", () => TestFreeFlightDirectedGuest(tempRoot,true));
        Test("Admin free body flight LIVE Embedded unproven airborne departure fallback", () => TestFreeFlightDirectedGuest(tempRoot,false,true));
        Test("Admin free body flight LIVE Embedded Neverdin dry dock fallback", () => TestFreeFlightDirectedGuest(tempRoot,false,true,true));
        Test("Admin free body flight LIVE native rescue exact pose rendezvous",()=>TestFreeFlightNativeRescue(tempRoot));
        Test("Admin workbench negotiated packet authority", () => TestAdminWorkbenchPacketAuthority(tempRoot));
        Test("Admin workbench physical downgrade fence", () => TestAdminWorkbenchDurableFence(tempRoot));
        string oldWorkbenchReader = Environment.GetEnvironmentVariable("SAILWIND_ADMIN_BASELINE_DLL");
        if (!string.IsNullOrEmpty(oldWorkbenchReader)) Test("Admin workbench old reader refusal", () => TestAdminWorkbenchOldReader(tempRoot, oldWorkbenchReader));
        Test("Admin observation read-only live map and exact identity", () => TestAdminObservationReadOnly(tempRoot));
        Test("Admin inspect current state and exact identity", () => TestAdminInspectCurrent(tempRoot));
        RunAdminEnvironmentTests(tempRoot);
        Test("Dedicated disconnected player needs stay frozen", () => TestDisconnectedPlayerNeedsFrozen(tempRoot));
        Test("Dedicated clean disconnect applies the last needs on real UDP", () => TestCharacterDepartureSnapshot(tempRoot));
        Test("Dedicated operator-pinned World Content catalog and transactions", () => TestWorldContentCatalog(tempRoot));
        Test("Dedicated World Content single item purchase and restart", () => TestWorldContentSingleItem(tempRoot));
        Test("Herald mirror: private scope and coalescing", () => TestHeraldMirrorRelay(tempRoot));
        Test("Herald scroll presentation: authoritative open, close and custody", () => TestHeraldScrollPresentation(tempRoot, false));
        Test("Herald scroll presentation: mixed capabilities and handover", () => TestHeraldScrollPresentation(tempRoot, true));
        Test("Dedicated World Content starter belt issuance/replay/capacity", () => TestWorldContentStarterBelt(tempRoot));
        Test("Dedicated built-in Co-op Guide belt grant, replay and full-belt retry", () => TestCoopGuideBeltGrant(tempRoot));
        Test("Admin reset-player reissues the Co-op Guide and starter scrolls", () => TestResetPlayerReissuesStarterScrolls(tempRoot));
        Test("Player reset and AdminPlayerPurge cleanup parity (scrolls, rental, fixtures, freight, credit, compat)", () => TestPlayerResetAndPurgeCleanupParity(tempRoot));
        Test("Dedicated vessel item fixture, authoritative scope and restart", () => TestVesselItemFixture(tempRoot));
        Test("Dedicated cargo quote, settlement and durable restart receipt", () => TestCargoCheckoutRoute(tempRoot));
        Test("BetterTradeBook bulk warehouse: twenty crates, stale second actor, scoped repeat and recovery", () => TestBetterTradeBookWarehouse(tempRoot));
        Test("Dedicated Gold Rock cart withdrawal reaches both nearby observers", () => TestCargoCarrierWithdrawalFanout(tempRoot));
        Test(nameof(TestFormerLeaderMemberCartDeposit), () => TestFormerLeaderMemberCartDeposit(tempRoot));
        Test(nameof(TestNestedCartMoveByStateAndSpawn), () => TestNestedCartMoveByStateAndSpawn(tempRoot));
        Test("Trade " + nameof(TestPrivateCartSaleRollbackAudience), () => TestPrivateCartSaleRollbackAudience(tempRoot));
        Test("Trade " + nameof(TestPrivateCartSaleSnapshotRecovery), () => TestPrivateCartSaleSnapshotRecovery(tempRoot));
        Test("Trade " + nameof(TestPrivateCartSaleSnapshotOrderingAndPayment), () => TestPrivateCartSaleSnapshotOrderingAndPayment(tempRoot));
        Test("Carrier cart " + nameof(TestManagedDepositEvictsManifestCopies), () => TestManagedDepositEvictsManifestCopies(tempRoot));
        Test("Vessel " + nameof(TestLifecycleCartProjectionRoutes), () => TestLifecycleCartProjectionRoutes(tempRoot));
        Test("Cart " + nameof(TestNestedCartResetAndAdminView), () => TestNestedCartResetAndAdminView(tempRoot));
        Test("Dedicated personal port carts isolate storage, bootstrap, age, withdrawal, migration and reset", () => TestPersonalCargoCartsIsolation(tempRoot));
        Test("Dedicated personal port carts revoke stale visible trees across loading and bubbles", () => TestPersonalCartProjection(tempRoot));
        Test("Dedicated personal port carts track restored starter manifests during reconnect", () => TestRestoredCartManifestProjection(tempRoot));
        Test("Dedicated opt-in cargo price grid, strict admission, quote and settlement", () => TestCargoPriceGrid(tempRoot));
        Test("Dedicated managed carrier joins debit, age and placement in durable receipts", () => TestManagedCarrierCheckout(tempRoot));
        Test("Dedicated EO atomic credit, owner-bound collateral, wallet and WAL replay", () => TestAtomicCargoCredit(tempRoot));
        Test("EO 1.2.4 NPC traders: scoped two-client replication, late join and authority handoff", TestEoTraderVisual);
        Test("EO 1.2.4 global fleet: leased market atomicity and crash restart", () => TestEoPairedFleet(tempRoot));
        Test("Vanilla NPC round robin, stamped authority, reliable ready and legacy relay", () => TestNpcRouting(tempRoot));
        Test("Dedicated EO collateral ownership, receipts and restart", () => TestOwnerBoundCargo(tempRoot));
        Test("Dedicated Economy Overhaul native reference bulk checkout", () => TestEoNativeQuotes(tempRoot));
        Test("Dedicated Economy Overhaul 1.0.7 witnessed native reference bulk checkout and restart", () => TestEoNativeQuotes(tempRoot, true));
        Test("EO physical receipt: current market witness, distinct crates, replay and custody", () => TestNativeCargoCredit(tempRoot, true, true, placement:true));
        Test("EO from two single loans to one bulk sale: real packets, first promotion, restart", () => TestNativeCargoCredit(tempRoot, standalone: true, batch: true, viaSingleLoans: true));
        Test("EO batch mixed sale: ordinary crate and exact outstanding debt after cold replay", () => TestNativeCargoCredit(tempRoot, true, true, true, true));
        Test("EO batch collateral sale: exact settlements, no partial surrender, cold replay", () => TestNativeCargoCredit(tempRoot, true, true, true));
        Test("EO batch cargo credit: native per-crate interest, retry, downgrade and crash recovery", () => TestNativeCargoCredit(tempRoot, true, true));
        Test("Dedicated native EO credit with native quotes, authoritative funds and replay", () => TestNativeCargoCredit(tempRoot));
        Test("Dedicated EO standalone repayment, damaged cargo and crash recovery", () => TestNativeCargoCredit(tempRoot, true));
        Test("Dedicated Economy Overhaul adapter admission and market continuity", () => TestDedicatedEconomyOverhaulContinuity(tempRoot));
        Test("Dedicated EO native market restores production, demand history and NPC FX", () => TestEoNativeMarketContinuation(tempRoot));
        Test("Dedicated Economy Overhaul office clear survives late join and restart", () => TestDedicatedEconomyOverhaulOfficeClear(tempRoot));
        Test("Economy Overhaul office wages validate snapshot and route only to native authority", () => TestEconomyOverhaulOfficeWages(tempRoot));
        Test("Dedicated EO clerk wages: canonical snapshot, handover fencing and WAL receipt", () => TestEconomyOverhaulWageReceipt(tempRoot));
        Test("Dedicated pending takeover fences deck routing until commit", () => TestPendingDeckAuthority(tempRoot));
        Test("EO open world rental qualified live FX and stale offers", () => TestOpenWorldRentalLiveFx(tempRoot));
        Test("EO open world rental 1.0.7 two ports and cold restart", () => TestOpenWorldRental107(tempRoot));
        Test("EO open world rental measured return basis, settlement and cold replay", () => TestOpenWorldRentalBill(tempRoot));
        Test("EO open world rental physical downgrade and WorldPack boundaries", () => TestOpenWorldRentalTransfers(tempRoot));
        Test("EO dedicated rental ledger, defaults and replay", () => TestRentalLedger(tempRoot));
        Test("EO dedicated rental offer, confirmation, clock and observer projection", () => TestRentalCheckout(tempRoot));
        Test("Embedded owner reset protection preserves allowed guest resets", () => TestEmbeddedOwnerResetProtection(tempRoot));
    }

    private static void RunNativeShipyardTests(string root)
    {
        RunPaidVesselReadinessTests(root);
        Test("1.0.4 native shipyard prices, capability and bound wire", TestNativeShipyardWire);
        Test("1.0.4 shipyard ingress: two crew quotes, stale/debit/idempotency and observer projection",
            () => TestNativeShipyardIngress(root));
        Test("1.0.4 shipyard pending quote survives a shared-wallet recovery and server drain without charging",
            () => TestNativeShipyardIngress(root, shared: true));
        Test("1.0.4 native shipyard quote uses live vanilla FX rates when present and falls back otherwise",
            () => TestNativeShipyardLiveMarketRate(root));
        Test("Shipyard real starter and imported FX, live override and receipt after reopen",
            () => TestShipyardRealAndImportedFx(root));
        Test("Scoped shipyard pays once and keeps the exact moving vessel lease through paint", () => TestNativeShipyardScopedLease(root));
        Test("Shipyard WAL-only replay and uncertain append keep wallet, paint and repair atomic",
            () => TestNativeShipyardWal(root));
        Test("A structural refit invalidates old rope lengths live and on WAL replay",
            () => TestNativeShipyardRopeReset(root));
    }

    private static void RunNativeOnsenTests(string tempRoot)
    {
        Test("Native onsen handshake, private receipt and exact personal WAL replay", () => TestNativeOnsenTransaction(tempRoot, false));
        Test("Native onsen shared wallet settles one payer and one opening", () => TestNativeOnsenTransaction(tempRoot, true));
        Test("Native onsen opening recorded before upgrade never creates a historical debit", () => TestNativeOnsenLegacyOpening(tempRoot));
    }

    private static void RunPro6ProfileUpgradeTests(string tempRoot)
    {
        Test("PRO6 cold backups exclude only runtime artifacts and retain modes, retry bounds and the reader fence",
            () => TestPro6ColdRollbackAndReaderFence(tempRoot));
        Test("PRO6 saves explicitly configured server JSON inside an otherwise excluded path",
            () => TestPro6PreservesExplicitSkippedConfig(tempRoot));
        Test("PRO6 root and nested offline panel RPC rotation reuses cutover images without hiding operator files", () =>
        {
            TestPro6PanelRpcRotation(tempRoot, nestedConfig: false);
            TestPro6PanelRpcRotation(tempRoot, nestedConfig: true);
        });
        Test("PRO6 preserves an explicitly selected or operator-created RPC lookalike outside the active mailbox",
            () => TestPro6RpcLookingFileIsConfiguration(tempRoot));
        Test("PRO6 startup leaves ordinary WAL recovery in PRO5 without staging a copy",
            () => TestPro6UnrelatedWalDoesNotRestage(tempRoot));
        Test("PRO6 cuts over from a WAL-only prepared delivery with no canonical accept",
            () => TestPro6PreparedHistoryWalOnly(tempRoot));
        Test("PRO6 fences an interim checkpoint that was already written without a reader fence",
            () => TestPro6UnguardedCheckpoint(tempRoot));
        Test("PRO6 offline reset checkpoints private state restored from a raw WAL-only mission",
            () => TestPro6OfflineWalOnly(tempRoot));
        Test("PRO6 never completes an image or fences before semantically valid journal replay",
            () => TestPro6ReplayFailureHasNoCutover(tempRoot));
    }

    private static void RunHandTransferTests(string tempRoot)
    {
        Test("Durable hand transfer capability and wire", TestHandTransferWire);
        Test("Durable hand transfer admission, retry, crash and aged receipt", () => TestDurableHandTransfers(tempRoot));
        Test("Durable hand transfer treasury snapshot and real UDP", () => TestHandTransferWalletRoutes(tempRoot));
    }

    private static int Main(string[] args)
    {
        if (args.Length == 1 && args[0] == "--join-under-load") return RunJoinUnderLoad();
        string shard = args.FirstOrDefault(a => a.StartsWith("--shard=", StringComparison.Ordinal));
        _only = args.FirstOrDefault(a => a.StartsWith("--only=", StringComparison.Ordinal))?.Substring(7);
        args = args.Where(a => !a.StartsWith("--only=", StringComparison.Ordinal)).ToArray();
        if (shard != null)
        {
            var part = shard.Substring(8).Split('/');
            _shard = int.Parse(part[0]);
            _shards = int.Parse(part[1]);
            if (_shards < 1 || _shard < 0 || _shard >= _shards) throw new ArgumentException("Use --shard=0/4 to --shard=3/4.");
            args = args.Where(a => a != shard).ToArray();
        }
        if (args.Contains("--host-this-game-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-host-this-game-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                RunHostThisGameTests(root);
                Test(nameof(TestCarryoverLaterCartOwnership), () => TestCarryoverLaterCartOwnership(root));
                Test(nameof(TestSwapLureOrderedFlushAndDormantQuery), () => TestSwapLureOrderedFlushAndDormantQuery(root));
                Console.WriteLine("WorldServer HostThisGame: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed > 0 ? 0 : 1;
            }
            finally { Directory.Delete(root, true); }
        }
        if (args.Length == 1 && args[0] == "--seal-crate-only") return RunSealCrateOnly();
        if (args.Length == 1 && args[0] == "--canonical-mission-board-only")
            return RunCanonicalMissionBoardOnly();
        if (args.Length == 1 && args[0] == "--m4-ordinary-pair-only")
            return RunM4OrdinaryPairOnly();
        if (args.Length == 1 && args[0] == "--m9-connect-to-playing-only")
            return RunM4OrdinaryPairOnly(verifyTiming: true);
        if (args.Length == 1 && args[0] == "--m4-ordinary-b-playing-only")
            return RunM4OrdinaryBPlayingOnly();
        if (args.Length == 1 && args[0] == "--m4-embedded-guest-admission-only")
            return RunM4EmbeddedGuestAdmissionOnly();
        if (args.Length == 1 && args[0] == "--m5-activation-runtime-bounds-only")
            return RunM5ActivationRuntimeBoundsOnly();
        if (args.Length == 1 && args[0] == "--m5-owner-bound-pack-stage-only")
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-m5-owner-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                RunM5OwnedPackStageTests(root);
                Console.WriteLine("M5 owner-bound pack stage: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            finally { Directory.Delete(root, true); }
        }
        if (args.Length == 1 && args[0] == "--m6-mixed-routes-only")
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-m6-mixed-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Test("M6 direct local/remote and fake Steam share a WorldServer and one economy",
                    () => M6RelayGuestsLoopback(root, menuStop: true, mixed: true));
                Console.WriteLine("M6 mixed routes: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            finally { Directory.Delete(root, true); }
        }
        if (args.Length == 1 && args[0] == "--embedded-owned-world-only")
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-m4-ownership-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                RunEmbeddedWorldOriginTests();
                RunEmbeddedOwnedWorldTests(root);
                Console.WriteLine("Embedded owned world: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            finally { Directory.Delete(root, true); }
        }
        if (args.Length == 1 && args[0] == "--mod-api-v5-only")
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-mod-api-v5-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                RunModApiV5Tests(root);
                Console.WriteLine("Mod API v5: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            finally { Directory.Delete(root, true); }
        }
        if (args.Length == 1 && args[0] == "--dice-storage-only")
            return RunDiceStorageOnly();
        if (args.Length == 1 && args[0] == "--embedded-origin-only")
        {
            RunEmbeddedWorldOriginTests();
            Console.WriteLine("Embedded origin: " + _passed + " passed, " + _failed + " failed");
            return _failed == 0 ? 0 : 1;
        }
        if (args.Length == 2 && args[0] == "--paid-body-local-fixture")
            return RunPaidBodyLocalFixture(args[1]);
        if (args.Length == 2 && args[0] == "--make-native-onsen-fixture")
            return MakeNativeOnsenRollbackFixture(args[1]);
        if (args.Length == 1 && args[0].StartsWith("--lose-mission-crate=", StringComparison.Ordinal))
            return LoseMissionCrate(args[0].Substring("--lose-mission-crate=".Length));
        if (args.Length == 2 && args[0] == "--cargo-catalog-only")
        {
            var catalog = CargoTradeCatalog.Read(args[1]);
            Console.WriteLine("Cargo catalog " + catalog.GameBuild + " / " + catalog.GameVersion + ": " +
                catalog.Ports.Count + " ports, " + catalog.Ports.Values.Sum(p => p.Goods.Count) + " offers");
            return 0;
        }
        if (args.Contains("--native-domain-admission-only"))
        {
            string root = Path.Combine(Path.GetTempPath(), "sailwind-native-domain-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Test("1.0.5, 1.0.6, 1.0.7 and compatible hotfix reach spawn; mismatched or unqualified clients leave no profile", () => TestNativeDomainAdmission(root));
                Test("Exact native and per-feature profiles", TestSailwindBuildProfiles);
                Console.WriteLine("Native domain admission: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            finally { Directory.Delete(root, true); }
        }
        if (args.Contains("--tick-cadence")) return RunTickCadence(args.Contains("--wall"));
        if (args.Length == 1 && args[0] == "--catchup-queue-monitor-only") return RunCatchUpQueueMonitorOnly();
        if (args.Contains("--server-perf")) return RunServerPerf();
        if (args.Length == 1 && args[0] == "--m9-scoped-load") return RunM9ScopedLoad();
        if (args.Length == 1 && args[0] == "--m9-scoped-smoke") return RunM9ScopedLoad(quick: true);
        if (args.Length == 1 && args[0] == "--m9-regressions")
        {
            Test("M9 grid lifecycle", TestM9Grid);
            Test("M9 history compatibility", TestM9History);
            Test("M9 split and merge", TestClusterer);
            return _failed == 0 ? 0 : 1;
        }
        if (args.Length == 1 && args[0] == "--m9-profile") return RunM9Profile();
        if (args.Length == 1 && args[0] == "--m9-udp-load") return RunM9UdpLoad(quick: false);
        if (args.Length == 1 && args[0] == "--m9-udp-smoke") return RunM9UdpLoad(quick: true);
        if (args.Contains("--load-perf-acceptance")) return RunLoadPerf(acceptanceProfile: true);
        if (args.Contains("--load-perf-udp")) return RunLoadPerfUdpOnly();
        if (args.Contains("--load-perf")) return RunLoadPerf(args.Contains("--vps"));
        bool authorExampleOnly = args.Contains("--m7-author-example-only");
        bool modOperationOnly = args.Contains("--m7-mod-operation-only");
        bool atomicIntentOnly = args.Contains("--atomic-intent-only");
        bool atomicBoundMissionOnly = args.Contains("--atomic-bound-mission-only");
        bool vesselPricesOnly = args.Contains("--vessel-prices-only");
        bool nativeConsumptionOnly = args.Contains("--native-consumption-only");
        bool nativeCharacterStreamsOnly = args.Contains("--native-character-streams-only");
        bool networkPerf = args.Contains("--network-perf");
        bool auditOnly = args.Contains("--audit-only");
        bool parityOnly = args.Contains("--dedicated-parity-only");
        bool economyOverhaulOnly = args.Contains("--economy-overhaul-only");
        if (!authorExampleOnly && !modOperationOnly && !atomicIntentOnly && !atomicBoundMissionOnly && !auditOnly && !parityOnly && !networkPerf && !economyOverhaulOnly &&
            !args.Contains("--house-doors-only") && !args.Contains("--worldserver-dice-only") && !args.Contains("--player-pose-routing-only") && !args.Contains("--forage-only") && !args.Contains("--npc-routing-only") && !args.Contains("--worldserver-sleep-only") && !args.Contains("--playable-startup-only") && !args.Contains("--crew-backup-only") && !args.Contains("--backup-size-boundary-only") && !args.Contains("--backup-fork-capacity-only") &&
            !args.Contains("--mod-bonds-only") && !args.Contains("--atomic-catalog-closure-only") && !args.Contains("--atomic-catalog-promotion-only") &&
            !args.Contains("--embedded-menu-exit-only") && !args.Contains("--pro6-only") &&
            !args.Contains("--native-shipyard-only") && !args.Contains("--native-onsen-only") && !args.Contains("--chart-snapshot-only") && !vesselPricesOnly && !nativeConsumptionOnly && !nativeCharacterStreamsOnly) Test("Trade book export, FX, availability and legacy quotes", TestTradeBookQuotes);
        if (!auditOnly && !parityOnly && !networkPerf && args.Contains("--trade-book-only")) return _failed == 0 ? 0 : 1;
        string tempRoot = Path.Combine(Path.GetTempPath(), "sailwind-worldserver-smoke-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            if (args.Contains("--private-cart-return-only"))
            {
                Test(nameof(TestPrivateCartSaleRollbackAudience), () => TestPrivateCartSaleRollbackAudience(tempRoot));
                Test(nameof(TestPrivateCartSaleSnapshotRecovery), () => TestPrivateCartSaleSnapshotRecovery(tempRoot));
                Test(nameof(TestPrivateCartSaleSnapshotOrderingAndPayment), () => TestPrivateCartSaleSnapshotOrderingAndPayment(tempRoot));
                Test("Ordinary sale return and late receipt", () => TestSaleReturnAndLateRejectedReceipt(tempRoot));
                Test("Ordinary item trade survives WAL-only recovery", () => TestItemsSurviveCrash(tempRoot));
                Test("Paid crew cart trade depositor survives WAL-only recovery", () => TestPaidCartTradeCrash(tempRoot, shared: true));
                Console.WriteLine("WorldServer private cart return: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--playable-startup-only"))
            {
                Test("Playable WST8 startup across Dedicated and embedded configurations", () => TestPlayableWorldStartup(tempRoot));
                Test("Embedded owner start uses exact route, identity and join cuts", TestEmbeddedOwnerAdmission);
                Test("Embedded owner attempt expires and retires only its exact route", TestEmbeddedOwnerAttemptLifetime);
                Test("Embedded owner connect data correlates one exact loopback peer", TestEmbeddedOwnerConnectData);
                Test("Embedded candidate lease releases only its own startup world", () => TestEmbeddedStartCandidate(tempRoot));
                Test("Private Embedded loopback proves signed owner and manifest without publishing", () => TestEmbeddedSignedOwnerProbe(tempRoot));
                Test("Private Embedded owner reaches canonical spawn commit without scene readiness", () => TestEmbeddedOwnerSpawnCut(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (authorExampleOnly)
            {
                RunM7AuthorExample(tempRoot);
                Console.WriteLine("M7 author example: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (modOperationOnly)
            {
                RunM7ModOperation(tempRoot);
                Console.WriteLine("M7 mod operations: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (atomicBoundMissionOnly)
            {
                RunAtomicBoundMissionTests(tempRoot);
                Console.WriteLine("Atomic bound missions: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--storage-cut-only"))
            {
                Test("WAL preflight, whole committed cut, isolated receipts, fault fence and restart", () => TestWalWriteFaultFence(tempRoot));
                Test("Unknown required WAL facts preserve checkpoint and journal", () => TestRequiredWalFacts(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (atomicIntentOnly)
            {
                RunAtomicIntentTests(tempRoot);
                Console.WriteLine("Atomic intents: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--dedicated-config-only"))
            {
                Test("Dedicated startup, retired keys, backup isolation and world overrides", () => TestDedicatedStartupReplacementGuard(tempRoot));
                Test("Canonical Dedicated admin config and reload", () => TestDedicatedRetiredConfigAdmin(tempRoot));
                Test("Live config reroute and backup recovery", () => TestDedicatedAccessConfigEditWhileRunning(tempRoot));
                Test("Offline reset uses the selected Dedicated world's config grammar", () => TestDedicatedOfflineResetConfig(tempRoot));
                Test("Current profile versus historical world and Rescue layouts", () => TestStandardStandaloneConsumption(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--native-shelf-checkout-only"))
            {
                Test("Verified native compass catalogue maps to 1.0.4 port, pose and price", TestVanillaShelfPilotCatalogue);
                RunNativeShelfCheckoutTests(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--atomic-catalog-closure-only"))
            {
                RunAtomicCatalogClosureTests(tempRoot);
                Console.WriteLine("Atomic catalog closure: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--atomic-catalog-promotion-only"))
            {
                RunAtomicCatalogPromotionTests(tempRoot);
                Console.WriteLine("Atomic catalog promotion: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--backup-size-boundary-only"))
            {
                Test("Dedicated backups preserve the last restorable ZIP at the 128 MiB boundary", () => TestDedicatedBackupSizeBoundary(tempRoot, false));
                Test("AtomicIntent backups can restore a local historical fork at the 128 MiB archive boundary", () => TestDedicatedBackupSizeBoundary(tempRoot, true));
                Console.WriteLine("Backup size boundary: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed == 2 ? 0 : 1;
            }
            if (args.Contains("--backup-fork-capacity-only"))
            {
                Test("AtomicIntent backups reserve capacity for the historical parent sidecar", () => TestAtomicBackupForkCapacity(tempRoot, false));
                Test("AtomicIntent backups preserve the last restorable ZIP when lineage depth is exhausted", () => TestAtomicBackupForkCapacity(tempRoot, true));
                Console.WriteLine("Backup fork capacity: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 && _passed == 2 ? 0 : 1;
            }
            if (args.Contains("--crew-backup-only"))
            {
                Test("Dedicated backup rotation, restore and first-launch defaults", () => TestDedicatedBackups(tempRoot));
                Test("Dedicated backup rotation preserves recoverable points with missing entries", () => TestBackupRotationKeepsVerifiedRecoveryPoints(tempRoot, BackupDamage.MissingEntry));
                Test("Dedicated backup rotation preserves recoverable points with modified payloads", () => TestBackupRotationKeepsVerifiedRecoveryPoints(tempRoot, BackupDamage.ModifiedPayload));
                Test("Dedicated backup rotation preserves recoverable points with mismatched manifest cuts", () => TestBackupRotationKeepsVerifiedRecoveryPoints(tempRoot, BackupDamage.ManifestOperation));
                Test("Verified crew backup restores players, treasury, cargo and mission state to a fresh directory", () => TestCrewBackupRestore(tempRoot));
                Test("Pinned catalogs and offline hands survive standalone hot backup", () => TestPinnedBackupRecovery(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--chart-snapshot-only"))
            {
                Test("Durable public deck chart snapshot boundary", TestDurableChartSnapshot);
                Test("Durable public deck chart actual checkpoint restart", () => TestDurableChartCheckpoint(tempRoot));
                Test("Dedicated UDP chart edit during join, recovery and same-frame pour to belt for guest and leader", () => TestDeckChartUdp(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--native-water-only"))
            {
                RunNativeWaterSmoke(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--native-shipyard-only"))
            {
                RunNativeShipyardTests(tempRoot);
                Console.WriteLine("Native shipyard: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (nativeCharacterStreamsOnly)
            {
                RunNativeCharacterStreamTests(tempRoot);
                Console.WriteLine("Native character streams: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (nativeConsumptionOnly)
            {
                RunNativeConsumptionTests(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (vesselPricesOnly)
            {
                Test("Pinned vessel and house prices, operator overrides and legacy #252 reservation", () => TestNativeVesselPrices(tempRoot));
                Test("Dedicated purchase and resale use server-authored prices", () => TestDedicatedShipsHousesStarterSetAndRefit(tempRoot));
                Test("Server-priced house and hull charges survive crew-mode change and WAL replay", () => TestCycle1DedicatedGameplayHardening(tempRoot));
                Console.WriteLine("WorldServer vessel prices: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--native-onsen-only"))
            {
                RunNativeOnsenTests(tempRoot);
                Console.WriteLine("Native onsen: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--pro6-only"))
            {
                RunPro6ProfileUpgradeTests(tempRoot);
                Console.WriteLine("PRO6 profile upgrade: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--mod-bonds-only"))
            {
                RunModBondTests(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--storage-regressions-only"))
            {
                RunStorageRegressionTests(tempRoot);
                RunBackgroundCheckpointTests(tempRoot);
                Test("Dedicated server loop waits 1 ms on Windows instead of a 15 ms timer step", TestWindowsTimerPeriod);
                Console.WriteLine("Storage regressions: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--embedded-menu-exit-only"))
            {
                Test("Embedded main menu exit verifies persistence before disconnecting any peer", () => TestEmbeddedMainMenuExitSaveBeforeDrain(tempRoot));
                Test("Embedded terminal recovery holds the writer through unsubscribe and releases it once", () => TestEmbeddedTerminalRecoveryReleasesOwnership(tempRoot));
                if (OperatingSystem.IsWindows())
                    Test("Embedded final save retries only after a real denied rename leaves the exact old primary", () => TestEmbeddedStopKnownPrimaryRetry(tempRoot));
                Test("Embedded final save fences a visible but unconfirmed primary instead of retrying", () => TestEmbeddedStopUncertainPrimaryFence(tempRoot));
                Console.WriteLine("Embedded main menu exit: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--vessel-clock-only"))
            {
                TestVesselClockRegressions(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--hand-transfers-only"))
            {
                RunHandTransferTests(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--native-rescue-only"))
            {
                Test("Recovery ticket and rollback", () => TestDurableRescueWal(tempRoot));
                Test("Native effects replay", () => TestDurableNativeRescueEffects(tempRoot));
                Test("Native rescue ingress", () => TestNativeRescueIngress(tempRoot));
                Test("Native rescue and scoped lease", () => TestNativeRescueLease(tempRoot));
                Test("Character departure", () => TestCharacterDepartureSnapshot(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--native-fixtures-only"))
            {
                Test("Native socket plans", TestNativeLampSocketPlans);
                Test("Native wall plans", TestNativeWallPlacementPlan);
                Test("Native wall WAL and restart", () => TestNativeWallStorage(tempRoot));
                Test("Native lamp WAL and restart", () => TestNativeLampSocketStorage(tempRoot));
                Test("Native fittings ingress", () => TestNativeLampSocketIngress(tempRoot));
                Test("Native wall ingress", () => TestNativeLampSocketIngress(tempRoot, true));
                Test("Native lamp on typed wall", () => TestNativeLampSocketIngress(tempRoot, true, true));
                Test("Native fitting endpoint projection", TestNativeFittingProjection);
                Test("Durable feature combinations", TestDurableLayoutCombination);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--scoped-item-streams-only"))
            {
                Test("Anchor state route proves producer scope and reliable lease on relay", () => TestAnchorRoute(tempRoot));
                Test("Anchor state route also fences the negotiated non-scoped world", () => TestLegacyAnchorRoute(tempRoot));
                Test("Anchor grant before first hull pose gates 0->T requests while keeping deck fenced", () => TestAnchorGrantBeforeFirstHullPose(tempRoot));
                Test("Scoped instrument streams preserve final delivery across negotiated route changes", () => TestScopedItemStreamRouting(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--port-author-only"))
            {
                Test("Author port preflight matches WorldServer and preserves the source", () => TestMapAuthorPortCatalog(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--scoped-authority-only"))
            {
                RunScopedAuthorityTests(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--session-join-only"))
            {
                Test("Dedicated endpoint round trip", TestZeroUnityAndPrimitives);
                Test("Dedicated F8 confirmation", () => TestNonLeaderAdminDebugCommands(tempRoot));
                Test("Cross-bubble join", () => TestCycle1ReviewServerRegressions(tempRoot));
                Test("Short-range join", () => TestCycle2ReviewServerRegressions(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--deck-handover-only"))
            {
                Test("Dedicated pending takeover fences deck routing until commit", () => TestPendingDeckAuthority(tempRoot));
                Test("Dedicated deck manifest relay and direct restore bases", () => TestDedicatedDeckManifestRelay(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--modapi-lease-only"))
            {
                Test("ModApi router and committed vessel-link lease", () => TestModApiRouterStreamsAndBubbleLeases(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--storage-release-only"))
            {
                Test("Authoritative shore withdrawal and storage projection", () => TestPostMergeReviewHardening(tempRoot));
                Test("Starter boat departure and idle storage", () => TestStarterBoatGuestJoinClaimLimitAndIdleStorage(tempRoot));
                Test("Server dispatcher and v4 plugin coverage", () => TestServiceArchitectureAndPluginApiV4(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (networkPerf)
            {
                RunNetworkPerf(tempRoot);
                return 0;
            }
            if (economyOverhaulOnly)
            {
                Test("EO 1.2.4 cargo condition authority, legacy framing, restart and late join", TestEoCargoCondition);
                Test("Dedicated opt-in cargo price grid, strict admission, quote and settlement", () => TestCargoPriceGrid(tempRoot));
                Test("Dedicated EO atomic credit, owner-bound collateral, wallet and WAL replay", () => TestAtomicCargoCredit(tempRoot));
                Test("EO physical receipt: current market witness, distinct crates, replay and custody", () => TestNativeCargoCredit(tempRoot, true, true, placement:true));
                Test("EO from two single loans to one bulk sale: real packets, first promotion, restart", () => TestNativeCargoCredit(tempRoot, standalone: true, batch: true, viaSingleLoans: true));
                Test("EO batch mixed sale: ordinary crate and exact outstanding debt after cold replay", () => TestNativeCargoCredit(tempRoot, true, true, true, true));
                Test("EO batch collateral sale: exact settlements, no partial surrender, cold replay", () => TestNativeCargoCredit(tempRoot, true, true, true));
                Test("EO batch cargo credit: native per-crate interest, retry, downgrade and crash recovery", () => TestNativeCargoCredit(tempRoot, true, true));
                Test("Dedicated native EO credit with native quotes, authoritative funds and replay", () => TestNativeCargoCredit(tempRoot));
                Test("Dedicated EO standalone repayment, damaged cargo and crash recovery", () => TestNativeCargoCredit(tempRoot, true));
                Test("EO 1.2.4 NPC traders: scoped two-client replication, late join and authority handoff", TestEoTraderVisual);
        Test("EO 1.2.4 global fleet: leased market atomicity and crash restart", () => TestEoPairedFleet(tempRoot));
                Test("Vanilla NPC round robin, stamped authority, reliable ready and legacy relay", () => TestNpcRouting(tempRoot));
        Test("Dedicated EO collateral ownership, receipts and restart", () => TestOwnerBoundCargo(tempRoot));
                Test("Dedicated Economy Overhaul adapter admission and market continuity", () => TestDedicatedEconomyOverhaulContinuity(tempRoot));
                Test("Dedicated Economy Overhaul office clear survives late join and restart", () => TestDedicatedEconomyOverhaulOfficeClear(tempRoot));
                Test("Economy Overhaul office wages validate snapshot and route only to native authority", () => TestEconomyOverhaulOfficeWages(tempRoot));
        Test("Dedicated EO clerk wages: canonical snapshot, handover fencing and WAL receipt", () => TestEconomyOverhaulWageReceipt(tempRoot));
        Test("Dedicated pending takeover fences deck routing until commit", () => TestPendingDeckAuthority(tempRoot));
        Test("EO open world rental qualified live FX and stale offers", () => TestOpenWorldRentalLiveFx(tempRoot));
        Test("EO open world rental 1.0.7 two ports and cold restart", () => TestOpenWorldRental107(tempRoot));
        Test("EO open world rental measured return basis, settlement and cold replay", () => TestOpenWorldRentalBill(tempRoot));
        Test("EO open world rental physical downgrade and WorldPack boundaries", () => TestOpenWorldRentalTransfers(tempRoot));
        Test("EO dedicated rental ledger, defaults and replay", () => TestRentalLedger(tempRoot));
        Test("EO dedicated rental offer, confirmation, clock and observer projection", () => TestRentalCheckout(tempRoot));
                Test("Crew-scoped 5-slot missions isolation, cargo reward, and restart persistence", () => TestCrewScopedMissionsPersistenceAndIsolation(tempRoot));
                Console.WriteLine("Economy Overhaul server smoke: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--dedicated-caulk-only"))
            {
                RunDedicatedCaulkSmoke(tempRoot);
                Console.WriteLine("Dedicated caulk: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--forage-only"))
            {
                Test("WorldServer replays collected forage cooldowns without creating items", () => TestWorldServerForage(tempRoot));
                Test("Ephemeral shops, forage and doors survive a checkpoint restart", () => TestEphemeralWorldCheckpoint(tempRoot));
                Test("Legacy forage template migrates only once", () => TestLegacyForageTemplateMigration(tempRoot));
                Test("Full blank checkpoint capacity keeps world usable", () => TestFullForageCheckpointCapacity(tempRoot, false));
                Test("Full legacy checkpoint capacity defers forage migration safely", () => TestFullForageCheckpointCapacity(tempRoot, true));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--worldserver-sleep-only"))
            {
                Test("Vanilla world clock and shared sleep rates", () => TestVanillaWorldClockRate(tempRoot));
                Test("Three sleepers at sea", () => TestThreeSleepersAtSea(tempRoot));
                Test("Sleep clock pacer closed-loop pacing, safety caps and hysteresis", TestSleepClockPacer);
                Test("WorldServer adaptive sea sleep ramps 4x->16x, ignores moored bubble, and drops on proximity", () => TestWorldServerAdaptiveSeaSleep(tempRoot));
                Test("Server Contracts v1 sleep sea-only denial and capped timeskip", () => TestSleepWarpPluginContract(tempRoot, denySea: true));
                Test("Server Contracts v1 sleep observer and explicit cap", () => TestSleepWarpPluginContract(tempRoot, denySea: false));
                Test("Sleep completion events", () => TestSleepCompletionEvents(tempRoot));
                Test("WorldServer owns sleep across awake joins, departures, and pending crew invitations", () => TestWorldServerSleepAdmission(tempRoot));
                Test("Legacy sea sleep completes while a live vessel transfer is still pending", () => TestLegacySleepCompletesDuringHandover(tempRoot));
                Test("Scoped sea sleep counts canonical hours during a 1x live transfer hold", () => TestScopedSleepCountsHeldClock(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--worldserver-dice-only"))
            {
                Test("Dice tables, disconnect, rematch and owner reconnect", TestAuditDiceLifecycle);
                Test("Admitted WorldServer players can play both dice modes with viewer-scoped hands", () => TestWorldServerDiceRoute(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--player-pose-routing-only"))
            {
                Test("Online panel evacuation and player persistence", () => TestStage5HousesPlayersTransferAndDice(tempRoot));
                RunWorldServerPlayerPoseRouting(tempRoot);
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--npc-routing-only"))
            {
                Test("Vanilla NPC round robin, stamped authority, reliable ready and WorldServer direct relay", () => TestNpcRouting(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (args.Contains("--house-doors-only"))
            {
                Test("WorldServer preserves absolute house door targets through ordinary scoped join and checkpoint", () => TestWorldServerHouseDoors(tempRoot));
                return _failed == 0 ? 0 : 1;
            }
            if (parityOnly)
            {
                RunDedicatedParityTests(tempRoot);
                Console.WriteLine("WorldServer dedicated parity: " + _passed + " passed, " + _failed + " failed");
                return _failed == 0 ? 0 : 1;
            }
            if (auditOnly || !args.Contains("--vessel-admin-only"))
            {
                RunDedicatedParityTests(tempRoot);
                RunAtomicIntentTests(tempRoot);
                Test("Dice tables, disconnect, rematch and owner reconnect", TestAuditDiceLifecycle);
                Test("Admitted WorldServer players can play both dice modes with viewer-scoped hands", () => TestWorldServerDiceRoute(tempRoot));
                Test("Keepsake deduplication and pending painting lifecycle", TestAuditModStorage);
                Test("Server config restores backup without losing fields or changing strict reads", () => VerifySaveAudit(tempRoot));
                Test("Item recovery, handover membership and survey geometry", AuditWorldRecovery);
                Test("World clock matches vanilla speed with pause, sleep and midnight", () => TestVanillaWorldClockRate(tempRoot));
                Test("Shared item custody retains economic ownership and private belt storage", AuditSaleOnlyItemOwnership);
                RunNetworkAuditTests();
                Test("Shared fanout preserves recipient order, bytes and filters", () => VerifyNetworkFanout(tempRoot));
                RunWorldServerPlayerPoseRouting(tempRoot);
#if !PERF_BASELINE
                Test("Bootstrap chunks retain order and wire bytes", VerifyBootstrapFrameParity);
#endif
                if (auditOnly)
                {
                    Console.WriteLine("WorldServer audit: " + _passed + " passed, " + _failed + " failed");
                    return _failed == 0 ? 0 : 1;
                }
            }
            if (args.Contains("--vessel-admin-only"))
                Test("Schema 5 upgrade retains automatic storage and verified backup", () => TestVesselMigration(tempRoot));
            Test("Vessel inspector, quarantine WAL, stale preview and offline restore", () => TestVesselAdmin(tempRoot));
            Test("Vessel quarantine: personal containers, stale moorings and fallback WAL", () => TestAdminFallback(tempRoot));
            Test("Manual starter restore restarts idle period through WAL and restart", () => TestManualRestoreIdle(tempRoot));
            Test("Vessel admin regressions: moved crates, GetItems, ResetPlayer, shore fallback, maintenance", () => TestVesselAdminRegressions(tempRoot));
            Test("Certified LAB UDP admin spawn quarantine restore and stopped-pack fence", () => TestAdminQuarantineLabUdp(tempRoot));
            Test("Admin quarantine live, negotiated clients, same-ID restoration, reconnect barrier", () => TestAdminQuarantineLive(tempRoot));
            Test("Admin object editor restore-at-position", () => TestAdminObjectEdit(tempRoot));
            Test("Admin object editor nonidentity dhow deck frames", () => TestAdminEditorDeckFrames(tempRoot));
            Test("Admin quarantine UI retains uncertain operation and original run", TestAdminQuarantineUi);
            Test("Admin quarantine full WorldPack retains vault payload, ID, origin, receipt", () => TestAdminQuarantineFullPack(tempRoot));
            Test("Admin quarantine vault, graph closure, restore, WAL replay and identity", () => TestAdminQuarantineVault(tempRoot));
            Test("Admin quarantine cross-review with A4 deck generation and incoming moorings", () => TestAdminQuarantineDeckAdmin(tempRoot));
            Test("Admin quarantine cross-review strict canonical A4 receipt shapes", () => TestAdminQuarantineReceiptShape(tempRoot));
            Test("Admin LAB presets capability is private and read-only", () => TestAdminLabPresetsCapability(tempRoot));
            Test("Admin LAB presets bounds and shore preview", TestAdminLabPresetsInputAndPreview);
            Test("Admin LAB presets reset uses fresh private identities", () => TestAdminLabPresetsFreshRuns(tempRoot));
            Test("Admin LAB presets canonical single-confirm spawn", () => TestAdminLabPresetsCanonicalSpawn(tempRoot));
            Test("Admin spawn catalog qualified batch and receipts", () => TestAdminSpawnCatalogAndBatch(tempRoot));
            Test("Admin spawn catalog provider admission and defaults", () => TestAdminSpawnCatalogQualifiedProviders(tempRoot));
            Test("Admin spawn native 1.0.7 measured defaults and exact identity", TestAdminSpawnNativeDefaults107);
            Test("Admin spawn host preview, stale support and scoped publication", () => TestAdminSpawnHostPreview(tempRoot));
            Test("Player card move near player", () => TestPlayerMoveNearPlayer(tempRoot));
            Test("Player card money give, take and receipts", () => TestPlayerWallet(tempRoot));
            Test("Player card money stale balance", () => TestPlayerWalletStale(tempRoot));
            Test("Player card money shared treasury", () => TestPlayerWalletShared(tempRoot));
            Test("Player card money receipt capacity", () => TestPlayerWalletReceiptCapacity(tempRoot));
            Test("Player card money wallet downgrade and legacy replay", () => TestPlayerWalletDowngradeFence(tempRoot));
            Test("Player card money after a crash", () => TestPlayerWalletRestart(tempRoot));
            Test("Player card vanilla item catalog", TestVanillaItemCatalog);
            Test("Player card item report", () => TestItemTemplateReport(tempRoot));
            Test("Player card mod items in the catalog", () => TestSharedModItems(tempRoot));
            Test("Player card places for items", TestAdminSpawnLayout);
            Test("Player card grant and receipt", () => TestPlayerGrant(tempRoot));
            Test("Admin selected player gifts", () => TestAdminSelectedPlayerGifts(tempRoot));
            Test("Admin selected player gifts Embedded host alone and guest", () => TestAdminSelectedPlayerGiftsEmbedded(tempRoot));
            Test("Player card movement interlock", () => TestPlayerCardMovementInterlock(tempRoot));
            Test("Player card landing interlock", () => TestPlayerCardLandingInterlock(tempRoot));
            Test("Player card actual deck gift wire frame", () => TestPlayerGiftDeckWireFrame(tempRoot));
            Test("Player card grant blocked and on deck", () => TestPlayerGrantBlocked(tempRoot));
            Test("Player card grant after a crash", () => TestPlayerGrantRestart(tempRoot));
            Test("Player card item catalog", () => TestPlayerItemCatalog(tempRoot));
            Test("Admin workbench A4 pending trade and fallback", () => TestAdminRosterPendingTradeAndFallback(tempRoot));
            Test("Admin workbench A4 native vessel WorldPack", () => TestAdminWorkbenchNativeSpawnWorldPack(tempRoot));
            Test("Admin workbench A4 players & vessels", () => TestAdminWorkbenchPlayersVessels(tempRoot));
            Test("Admin Give boat signed recipient, panel and durable receipt", () => TestAdminGiveBoat(tempRoot));
            Test("Admin selected player and vessel atomic relocation", () => TestAdminPlayerVesselMove(tempRoot));
            Test("Admin selected ship relocation uncertain flush replay", () => TestAdminPlayerVesselMoveCrash(tempRoot));
            Test("Admin selected live ship and passengers scoped relocation", () => TestAdminPlayerVesselMoveLive(tempRoot));
            Test("Admin selected sailing ship never replays old berth", () => TestAdminPlayerVesselMoveLateReplay(tempRoot));
            Test("Admin support malformed codec rejects all bad text and truncation", TestAdminSupportMalformedCodec);
            Test("Admin support technical receipt without new audit history", () => TestAdminSupportReceiptWithoutAudit(tempRoot));
            Test("Admin support expired idle game notice", () => TestAdminSupportIdleExpiry(tempRoot));
            Test("Admin support peer and notices", () => TestAdminSupportPeerAndNotice(tempRoot));
            Test("Admin support detailed tickets and chunked log bundles", () => TestSupportReportTicketsAndLogs(tempRoot));
            Test("Admin support correlated receipt within the control window", () => TestSupportReportControlWindow(tempRoot));
            Test("Admin support basic cancellation preserves an earlier report", () => TestBasicHelpCancellationKeepsPriorReport(tempRoot));
            Test("Admin support ticket replies and resolve delivery", () => TestSupportTicketAdminRepliesAndResolve(tempRoot));
            Test("Admin support player ticket history wire and isolation", () => TestSupportTicketPlayerHistory(tempRoot));
            Test("Admin direct player teleport exact signed current target", () => TestAdminDirectTeleport(tempRoot));
            Test("Admin vessel teleport by ID without passengers", () => TestAdminDeckTeleport(tempRoot, selectVessel:true));
            Test("Admin deck teleport scoped native arrival and run receipt", () => TestAdminDeckTeleport(tempRoot));
            Test("Admin deck teleport signed current bubble authority and drain", () => TestAdminDeckTeleportCurrentScope(tempRoot));
            Test("Admin deck teleport native fitting baseline across staging and return", () => TestAdminDeckTeleportLampScope(tempRoot));
            Test("Admin rescue vessel poses, ports and WAL", () => TestRescueBoats(tempRoot));
            Test("Admin rescue item layouts, nearby filters and deck evacuation", () => TestRescueItems(tempRoot));
            Test("Admin rescue alert hysteresis and Climate diagnostics", () => TestRescueAlerts(tempRoot));
            Test("Admin rescue thinned generation history and legacy timestamp", () => TestRescueHistory(tempRoot));
            Test("Admin rescue bundle preview, conflict, apply and idempotent replay", () => TestRescueBundle(tempRoot));
            Test("Admin rescue bundle: pre-bundle WAL replay", () => TestLegacyRescueReplay(tempRoot));
            Test("Admin rescue port bundle JSON, capacity limits and selected cargo", () => TestRescuePierBundle(tempRoot));
            Test("Admin hide with cargo: stored together only on an explicit choice", () => TestVesselHideWithCargo(tempRoot));
            Test("Admin hide cargo ashore: pier unload, conflict, replay", () => TestVesselHideCargoAshore(tempRoot));
            Test("Admin hide batch cargo choice", () => TestVesselHideBatchCargo(tempRoot));
            Test("Admin hide batch and interrupted unload receipts", () => TestVesselUnloadRetry(tempRoot));
            Test("Admin hide batch: ships share the places of one pier", () => TestVesselHideBatchPierRoom(tempRoot));
            Test("Tent and Plank material is used up by anyone, mission lumber only by its crew", () => TestUsedUpMaterialOwnership(tempRoot));
            Test("Admin hide purge cargo choice", () => TestVesselPurgeCargoChoice(tempRoot));
            Test("Admin oversized lists are rejected before WAL append", () => TestAdminRecordBounds(tempRoot));
            Test("Admin hide unload uses every berth of the port", () => TestVesselUnloadUsesAllBerths(tempRoot));
            Test("Admin workflow: ship table fields and sort", () => TestWorkflowShipTable(tempRoot));
            Test("Admin workflow: ship access switch", () => TestWorkflowAccess(tempRoot));
            Test("Admin workflow: requested checkpoint is not lost", () => TestWorkflowRequestedCheckpoint(tempRoot));
            Test("Admin workflow: attention list, ships", () => TestWorkflowAttentionShips(tempRoot));
            Test("Admin workflow: attention list, items", () => TestWorkflowAttentionItems(tempRoot));
            Test("Admin workflow: attention list, speed", () => TestWorkflowAttentionSpeed(tempRoot));
            Test("Admin item trash: on a running server", () => TestItemTrashLive(tempRoot));
            Test("Admin item trash: crash and stopped server", () => TestItemTrashReplay(tempRoot));
            Test("Admin item trash: what stays", () => TestItemTrashBlocks(tempRoot));
            Test("Admin item trash: way back", () => TestItemTrashRestoreTargets(tempRoot));
            Test("Admin item trash: batches", () => TestItemTrashBatch(tempRoot));
            Test("Admin item trash: delete never expands a damaged tree", () => TestBrokenDeleteBatch(tempRoot));
            Test("Admin item trash: empty", () => TestItemTrashEmpty(tempRoot));
            Test("Admin mission: list", () => TestMissionList(tempRoot));
            Test("Admin mission: attach cargo", () => TestMissionAttach(tempRoot));
            Test("Admin mission: attach cargo, players online", () => TestMissionAttachLive(tempRoot));
            Test("Admin mission: count as delivered", () => TestMissionSettle(tempRoot));
            Test("Admin mission: pays what a delivery pays", () => TestMissionSettleLikeDelivery(tempRoot));
            Test("Admin mission: cancel", () => TestMissionCancel(tempRoot));
            Test("Admin history: ships and players", () => TestAdminHistory(tempRoot));
            Test("Admin history: admin actions", () => TestAdminHistoryActions(tempRoot));
            Test("Admin history: console crew/reset preserves player changes", () => TestAdminHistoryConsoleCrew(tempRoot));
            Test("Admin history: console moderation preserves ordinary departures", () => TestAdminHistoryConsoleDeparture(tempRoot));
            Test("Admin history: file", () => TestAdminHistoryFile(tempRoot));
            Test("World admin stages 3-5: A1-A6, item inspector/move/delete, clone purge, sweep, batch, houses, players, dice", () => TestWorldAdminStages3to5(tempRoot));
            Test("Panel Workbench reset-player deletes trashed Kakham, cargo and personal clone across restart", () => TestPanelResetPlayer(tempRoot));
            Test("Panel Workbench typed local RPC, previews, receipts, restart and offline refusal", () => TestPanelWorkbench(tempRoot));
            Test("Panel Workbench preview expiry, bounded rotation and old-run receipt isolation", () => TestPanelWorkbenchRotation(tempRoot));
            Test("Panel Workbench calendar explicit ABA fences offline freight deadline", () => TestPanelWorkbenchCalendarAba(tempRoot));
            Test("Panel Workbench and signed game calendar stale previews", () => TestPanelGameCalendarSharedPreview(tempRoot));
            Test("Panel Workbench LAB proof drift rejected before queued apply", () => TestPanelWorkbenchLabDrift(tempRoot));
            Test("Panel Workbench V2 exact inspection targets and redacted current state", () => TestPanelWorkbenchV2Inspect(tempRoot));
            Test("Panel Workbench V2 notice exact audience and technical receipt only", () => TestPanelWorkbenchV2Notice(tempRoot));
            Test("Panel Workbench V2 review expired notice released by tick", () => TestPanelWorkbenchV2ExpiredNoticeTick(tempRoot));
            Test("Panel Workbench V2 review map honest freshness", () => TestPanelWorkbenchV2MapFreshness(tempRoot));
            if (args.Contains("--vessel-admin-only")) return _failed == 0 ? 0 : 1;
            Test("Zero-Unity dependency audit and Crc32 / SteamJoinLink sanity", TestZeroUnityAndPrimitives);
            Test("IdentityStore secp256k1 Schnorr auth, tamper rejection, reload, and banlist", () => TestIdentity(tempRoot));
            Test("WalJournal crash tail recovery and idempotent ReceiptCache", () => TestWalRecovery(tempRoot));
            Test("CheckpointWriter corrupt current generation falls back to previous.manifest + WAL replay", () => TestCheckpointFallback(tempRoot));
            Test("M9 grid lifecycle", TestM9Grid);
            Test("M9 history compatibility", TestM9History);
            Test("BubbleClusterer 900/1350 hysteresis, 10s split hold, hard edges, chain merge, rings, Parked", TestClusterer);
            Test("LeaderElection +50 sticky and HandoverCoordinator 1500 ms failover synthesis", TestLeaderAndFailover);
            Test("Economy 50-thread contention, disconnect PlayerHand rollback, and LiarDice hidden hands", () => TestEconomyAndDice(tempRoot));
            Test("Live 3-client LiteNetLib UDP session isolation, VoiceData filter, MarketQuery, and DrainAndSave", () => TestLiveUdpSession(tempRoot));
            Test("JoinBootstrapCodec binary round-trip and corrupt-magic rejection", TestJoinBootstrapCodec);
            Test("EmbeddedWorldServer 2-peer in-process session, bubble relay envelope, and DrainAndSave", () => TestEmbeddedWorldServer(tempRoot));
            Test("Live UDP template cache-miss stream and ResumeChunkIndex=-1 cache-hit bypass", () => TestLiveTemplateTransferAndBypass(tempRoot));
            Test("Security gates: WorldAdmin auth, PlayerState NetId anti-spoof, NaN poison drop, and non-leader broadcast block", () => TestSecurityGates(tempRoot));
            Test("Persistence & Cluster hardening: WAL OpId continuity, sidecars reload, Prewarm emission, handover commit timeout, and Dice turns", () => TestPersistenceAndClusterHardening(tempRoot));
            Test("Cycle 2 hardening: 2-phase challenge HelloExt, oversized unreliable upgrade, PlayerCreate WAL replay, Dice R3 settlement, >2000m cluster hold, NewLeader handover failover", () => TestCycle2Hardening(tempRoot));
            Test("Cycle 3 integration: StreamingTemplate >30s deadline resilience, empty-VesselId deck item preservation, and Prewarm wave state propagation", () => TestCycle3Integration(tempRoot));
            Test("Gameplay sync parity: bubble routing and replay, crew mission rewards, onsen retry, wallets and dice", () => TestGameplaySyncParity(tempRoot));
            Test("Economy compat authority: canonical market changes and Economic Events failover", () => TestEconomyCompatAuthority(tempRoot));
            Test("Vanilla live markets: two modless players trade water, concurrent deltas combine, FX rates sync, and late joiner receives baseline", () => TestVanillaLiveMarkets(tempRoot));
            Test("Review Cycle 1 hardening: leader self-echo guard, dual-role ItemRequest, bubble AvatarChange sync, PauseState broadcast, LiarDice pot winner & all-Ready auto-start, and checkpoint revision continuity", () => TestReviewCycle1Hardening(tempRoot));
            Test("Review Cycles 2-3 hardening: FarBoatState horizon relay, Dice Presence/Paused Remove refund, displaced baseline revision, bubble merge dice baseline, and owner reconnect recovery", () => TestReviewCycle2And3Hardening(tempRoot));
            Test("Blocks 1-4 compat sidecars, pinning/required mods, WorldAdmin token auth, and LAN beacon reply", () => TestBlocks1To4ModSidecarsLanAndAdmin(tempRoot));
            Test("Cycle 1 hardening: ModCapabilityMap clamping, PublicEndpoint, SharedWallet default, ThrowHook/Postal/SailDmg/GameplayNotice unicast, EconomyAuthority failover, and FullWorldExport", () => TestCycle1HardeningAndCompatSecurity(tempRoot));
            Test("Live acceptance regressions: staggered split timers & stale LastCheckpointTick reset on restart", () => TestRestartResetsStaleLastCheckpointTick(tempRoot));
            Test("Valheim-style world lifecycle (starter world regions, broadcast LAN discovery, and refusal of the retired P2P keys)", () => TestStarterWorldAndDedicatedRedirect(tempRoot));
            Test("Adjacent server.config.json 1-click world creation, JSON tolerances, WorldId generation, and ban persistence", () => TestAdjacentConfigAndOneClickWorldCreation(tempRoot));
            Test("Cycle 2 audit hardening: ImportOwner privilege gate, ephemeral CLI config isolation, orphan WAL guard, UDP Drain DisconnectMsg, and house/cargo bootstrap", () => TestCycle2AuditHardening(tempRoot));
            Test("Panel readiness (.NET 10): checkpoint/WAL pruning, panel-snapshot telemetry, --inspect-save-json, and server.status.json", () => TestPanelTelemetryAndPruning(tempRoot));
            Test("Smoothness & visual sync fixes: BubbleControlEnvelope sender exclusion, ServerDiceEngine roll/clock fields, and PollNetwork", () => TestSmoothnessRelayDiceAndNetworkPoll(tempRoot));
            Test("ModApi M1/M2: SMC3 pinning, WorldCritical/SessionSymmetric/ClientOptional matrix, collision guard, and SMC2 migration", () => TestModApiHandshakeAndSmc3Pinning(tempRoot));
            Test("Dedicated first-client pins exclude known optional inventory and preserve explicit and legacy pins", TestOptionalCapabilityInventoryPins);
            Test("ModApi M2: 5 state scopes, OwnerOnly/BubbleOnly privacy, batch quotas/rollback, SMA1 CRC, GC, Parked hours, and WAL OpKind 18", () => TestModApiStoreScopesQuotasWalAndParked(tempRoot));
            Test("ModApi M2/M4: ModApiRouter anti-spoof, proximity filter, quotas, PNG vs MZ/ELF/PK streams, and VesselLinkLease > 1350m", () => TestModApiRouterStreamsAndBubbleLeases(tempRoot));
            Test("ModApi M4 (.NET 10): ServerPluginLoader ALC isolation, traversal guard, endpoint/state/economy hooks, circuit breaker, and unload", () => TestDynamicNet10ServerPluginLoader(tempRoot));
            Test("ModApi v2 + WorldMapPlugin: ISailwindServerWorldView, OnAfterEconomyOpCommitted, viewer.lease idle gate, and Economy Overhaul export", () => TestServerPluginApiV2AndWorldMapPlugin(tempRoot));
            Test("Dedicated Mod Platform Sprint 1: fail-closed manifests, WAL TryWriteState/PruneMod, SMA1 log, reserved packet guard, unsupported mod block, optional inventory, standalone SimulationSettings", () => TestSprint1ModPlatformHardening(tempRoot));
            Test("PM04 retained pet correction reaches its producer", () => TestStableViewsPostMerge(true));
            Test("PM05 legacy concurrent snapshot cannot resurrect a detached tarp", () => TestStableViewsPostMerge(false));
            Test("PM05 preloaded native X first colour adopts scoped row", () => TestPreloadedNativeTarps(false));
            Test("PM05 preloaded native X survives attaching Y", () => TestPreloadedNativeTarps(true));
            Test("PM05 unrelated ABA row cannot gain a fresh revision through another row receipt", TestTarpQueueUnrelatedAba);
            Test("PM05 rapid same-client edits wait for exact coordinator receipt", () => TestTarpMutationQueue("rapid"));
            Test("PM05 initial seed quota refusal preserves native local scene", () => TestTarpMutationQueue("blocked"));
            Test("PM05 legacy no-ACK fallback never freezes next local edit", () => TestTarpMutationQueue("legacy"));
            Test("PM05 witnessed row mutations survive stale neighbours, checkpoint and reattach", () => TestStableTarpMutationWitness(tempRoot,false));
            Test("PM05 tombstone capacity rejects removal without damaging live checkpoint", () => TestStableTarpMutationWitness(tempRoot,true));
            Test("Compat scope C05: pet stable ownership after reverse join", () => TestStableCompatRestart(true));
            Test("Compat scope C05: tarp vessel and shore ownership after reverse join", () => TestStableCompatRestart(false));
            Test("Compat scope C05: quarantine ambiguous old blobs", TestLegacyCompatQuarantine);
            Test("Compat scope C05: one live pet moving between vessels", () => TestScopedProjectionCorrections(1));
            Test("Compat scope C05: empty pet record cannot mask a living pet", () => TestScopedProjectionCorrections(2));
            Test("Compat scope C05: send a clear to a departing pet observer", () => TestScopedProjectionCorrections(3));
            Test("Compat scope C05: reindex a tarp in a live observer view", () => TestScopedProjectionCorrections(4));
            Test("Compat scope C05: clear a living pet after traversing an ambiguous merged bubble", TestAmbiguousPetJourney);
            Test("Compat scope C07: Climate authoritative calendar and revisions", TestClimateCalendarRevision);
            Test("Compat scope C07: delayed previous grant on the same socket", TestClimateWriterFence);
            Test("Compat scope C07: calendar round trip before client tick retires the pending field", TestClimatePendingCalendarRoundTrip);
            Test("Compat scope C07: grant fences a delayed accepted field on another channel", TestClimateLateFieldAfterCalendarGrant);
            Test("Compat scope C07: mixed p149 Climate negotiation and grants", () => TestClimateNegotiation(tempRoot));
            Test("Compat scope C07: Climate same-day restart and authority succession", TestClimateAuthorityRestart);
            Test("Dedicated Mod Compat Sprint 2A/2B: non-wiping sail baselines, Climate economy gate, Leopard ReadyMask, Radio 0u prune, multi-bubble Pet/Tarp/Clothesline/FishingBoats, ItemDetails Hammock/OvenDoor", () => TestSprint2CompatMultiBubbleAndBaselines(tempRoot));
            Test("HMS Leopard multi-copy cloned purchases, per-vessel isolation/reload and SailCollisionFix known-mod registration", () => TestLeopardMultiCopyPurchaseAndSailCollisionFix(tempRoot));
            Test("HMS Leopard cutter lifecycle fences delayed poses, relaunch and cold baseline", TestLeopardCutterLifecycle);
            Test("HMS Leopard cutter promotion retains pending reliable cut until native body projection", TestLeopardCutterPromotionProjection);
            Test("HMS Leopard cutter authority follows the current vessel simulator", () => TestLeopardCutterAuthority(tempRoot));
            Test("HMS Leopard cutter follower keeps output order across producer clocks", TestLeopardCutterOutputOrder);
            Test("Dedicated Mod API Sprint 3B: HasCompatibleClient, EnumerateKeys, SubmitTransaction atomic CAS+WAL, ItemSpawned/Transferred/Despawned events", () => TestSprint3BServerContractsV41(tempRoot));
            Test("Dedicated Mod Platform Sprint 4: SailCatalogService, CatalogOverrideGuard pin/collision, and IAtomicCatalogRegistrarV1 permission+namespace guard", () => TestSprint4CatalogOverridesAndAtomicRegistrar(tempRoot));
            RunModApiV5Tests(tempRoot);
            Test("Dedicated hardening: world.lock FileShare.Read PID readability and CheckpointWriter exclusive write lock", () => TestDedicatedWorldLockShareRead(tempRoot));
            Test("Interactive first-join spawn selection and returning player skip", () => TestInteractiveSpawnAndReconnectSkip(tempRoot));
            Test("Boat slots survive checkpoint with native, legacy and current hulls", TestBoatSlots);
            Test("Starter world pier-first berths, live clone announcements to earlier clients, and harbour anchorage fallback", () => TestFourSoloPlayersCloneStarterBoats(tempRoot));
            Test("SoloTeams invite, shared treasury + protected PersonalReserve, DepositToTreasury, and LeaveToSolo", () => TestSoloTeamsInviteTreasuryReserveAndLeave(tempRoot));
            Test("SingleCrew shared treasury once-only seed and CrewVessel join option", () => TestSingleCrewModeSharedTreasuryAndCrewVesselSpawn(tempRoot));
            Test("Crew-scoped 5-slot missions isolation, cargo reward, and restart persistence", () => TestCrewScopedMissionsPersistenceAndIsolation(tempRoot));
            Test("Deleted crew vessel recovery, WAL replay and capped roster priority", () => TestCrewVesselRecoveryAndRoster(tempRoot));
            TestVesselClockRegressions(tempRoot);
            Test("Cold wake-up mooring TargetRealPos/NeedsInitialDockMooring manifest and 5s SettlingAfterJoin leader penalty", () => TestColdWakeupMooringManifestAndJoinSettlePenalty(tempRoot));
            Test("Cycle 1 review regressions: mode-switch preservation, pre-Playing gates, teleport manifest & pose guard, WalletDelta Shared flag, DeliverCargo empty clear, and CLI", () => TestCycle1ReviewServerRegressions(tempRoot));
            Test("Cycle 2 review regressions: WAL PlayerCreate CrewId determinism, Leave/Join mission cancellation, imported SpawnSelect preservation, and short-range teleport guard", () => TestCycle2ReviewServerRegressions(tempRoot));
            Test("Cycle 3 review regressions: imported server_region 2nd player boat grant & shared-to-personal WalletDelta rejection", () => TestCycle3ReviewServerRegressions(tempRoot));
            Test("ModApi ServerPlugin v3: ItemWorldSnapshot (belt/deck/container/tombstone), IsSingleCrewMode, CrewWorldSnapshot flags, and ISailwindServerCrewObserver live-only notifications", () => TestServerPluginApiV3ItemsAndCrewObserver(tempRoot));
            Test("Separate local client starts across regions, admin reset-player, WAL replay, and same-key respawn", () => TestSeparateLocalClientsAndResetPlayer(tempRoot));
            Test("ResetPlayer hardening: pubKeyHex, remote self-reset, nested belt items, moorings, OriginalOwner clear, SingleCrew treasury, and ModApi player pruning",
                () => TestResetPlayerHardeningAndEdgeCases(tempRoot));
            Test("Panel v2 Wave 1: read-only --inspect-world-json and offline --reset-player CLI + world.lock handling",
                () => TestPanelV2OfflineResetAndWorldInspect(tempRoot));
            Test("Panel v2 Wave 2: WorldMapPlugin v3 cargo aggregation, cycle/belt guards, adaptive tracks.json, crew observer, and API v2 fallback",
                () => TestPanelV2WorldMapV3CargoTracksAndAbiFallback(tempRoot));
            RunNativeShipyardTests(tempRoot);
            Test("Pinned vessel and house prices, operator overrides and legacy #252 reservation", () => TestNativeVesselPrices(tempRoot));
            Test("Dedicated ships, StarterSet, 50% sell, shipyard refit WST3, exclusive houses, and PRO3 needs", () => TestDedicatedShipsHousesStarterSetAndRefit(tempRoot));
            Test("Three unmoored sleepers join from AFK and keep 4x until all are rested",
                () => TestThreeSleepersAtSea(tempRoot));
            Test("Sleep/AFK non-blocking warp, WorldClockState, world_onsen, cross-bubble recovery, fleet/treasury WAL replay, and single_crew rename-boat",
                () => TestSleepAfkClockOnsenRecoveryAndFleetManagement(tempRoot));
            Test("Cycle 1 dedicated hardening: refit lease/bounds, CrewMode WAL replay, shared-harbour starter claim, house crew migration, handover recovery cancel, and item persistence",
                () => TestCycle1DedicatedGameplayHardening(tempRoot));
            Test("Cycle 2 dedicated hardening: stranded import houses, cluster affinity reset, WaitingCatchUpAck recovery, refit baseline/invalidation, checkpoint scope, IsSleeping, PeekNextBoatIndex",
                () => TestCycle2DedicatedGameplayHardening(tempRoot));
            Test("Cycle 3 dedicated hardening: ShouldPreserveImportedSpawn cross-region orphans, ImportedCurrencyClaimed termination, and BubbleCheckpoint stale ItemRevision guard",
                () => TestCycle3DedicatedGameplayHardening(tempRoot));
            Test("Post-merge review hardening: OwnedHouseOriginalBuyers scrub, reset-player contract DespawnObjectMsg, and offline inspect",
                () => TestPostMergeReviewHardening(tempRoot));
            Test("Multi-repo review hardening: NoBoat shore Spawn/ItemState, SettledItems metadata, SellVessel item despawn, and PortId=-1",
                () => TestReviewHardeningFixes(tempRoot));
            Test("Iteration 2 hardening: reset-player moved-crate child preservation, sleep tavern upgrade, and InteractiveChannel ModBaselines",
                () => TestIteration2Regressions(tempRoot));
            Test("Paged mod offer: 300 plugins, final GUID admission and absolute file index over UDP",
                () => TestPagedModOffer(tempRoot));
            Test("Mod sharing: a large folder is rescanned and a moving download is not cut",
                () => TestLargeModFolderAndSlowDownload(tempRoot));
            Test("Dedicated Full-edition mod sharing: panel/flat discovery, PE metadata, live UDP chunk download, PinFirst guard, reload-mods, and legacy compat",
                () => TestDedicatedModSharingAndLiveUdpDownload(tempRoot));
            Test("3D crew menu: boats and money by object, questions with a safe default, one team page", TestCrewMenuPages);
            Test("3D crew menu: players keep their rows; voice, items and removal act on the chosen player only", TestCrewMenuPlayers);
            Test("Crew roster: 250 players and a large fleet arrive over UDP and remain actionable", () => TestFullOnlineRoster(tempRoot));
            Test("3D crew menu: invitations, applications, naming and pages of a former crew", TestCrewMenuTeams);
            Test("3D menu lists keep their rows while open", TestStableList);
            Test("Starter boat plan (Items 1, 4, 5): SoloTeams guest join, ClaimStarterBoat at starter port, 1-per-player limit, idle storage with cargo + berth reuse + auto-restore, and WST4/PRO4 persistence",
                () => TestStarterBoatGuestJoinClaimLimitAndIdleStorage(tempRoot));
            Test("Vessel deck item coordinate contract: hull-local wire <-> body-local DB/SavePrefabData/SettledItems/DeckItems round-trip without +1.55m/270-deg drift",
                () => TestVesselDeckItemCoordinateContract(tempRoot));
            Test("Unified VesselSpawnService: purchased boats share starter pier-first -> anchorage pipeline, WAL replay, and showcase clearance",
                () => TestUnifiedVesselSpawnServiceForPurchasedAndStarterBoats(tempRoot));
            Test("Plugin duplicate service registration preserves owner", TestPluginDuplicateServiceRegistration);
            Test("Plugin separately compiled DI contract diagnostics", () => TestPluginDiLoadContexts(tempRoot));
            Test("Plugin required dependency fault lifecycle", () => TestPluginRequiredDependencyFaultLifecycle(tempRoot));
            Test("Plugin scheduler lifetime during dependency teardown", () => TestPluginSchedulerCascade(tempRoot));
            Test("Plugin scheduler lifetime across registration with the same GUID", () => TestPluginSchedulerReregistration(tempRoot));
            Test("Plugin registries preserve foreign command aliases and panel RPCs on failed registration", () => TestPluginRegistryOwnership(tempRoot));
            Test("Plugin registries keep a healthy panel section through a reentrant dependency fault", () => TestPluginPanelSnapshotLifecycle(tempRoot));
            Test("Plugin registries do not dispatch stopping owners while DI remains available", () => TestPluginRegistryStopLifecycle(tempRoot));
            Test("Plugin sibling dependents lose callback authority before the first cleanup", () => TestPluginSiblingStopLifecycle(tempRoot));
            Test("Plugin ingress and market callbacks do not run during sibling cleanup", () => TestPluginIngressStopLifecycle(tempRoot));
            Test("Plugin market modifier handles own one exact registration", TestPluginMarketModifierReplacementLifetime);
            Test("Plugin market modifier snapshot skips registrations retired before dispatch", TestPluginMarketModifierSnapshotRetirement);
            Test("Plugin full shutdown fences every ingress before the first cleanup", () => TestPluginFullShutdownFence(tempRoot));
            Test("Service architecture & Plugin API v4: DI, permissions, events, scheduler, ports, panel RPC, fault-breaker, and ALC WorldMap v4",
                () => TestServiceArchitectureAndPluginApiV4(tempRoot));
            Test("Extracted domain engines: MarketPriceModifierRegistry, ItemAccessPolicyEngine, and WalFactsCodec",
                TestExtractedDomainEngines);
            Test("Legacy cloned ship slots move above 10000 with every saved link",
                () => TestLegacyCloneSlotsMove(tempRoot));
            Test("Modded ships: ships, launch boats, ropes and anchors never stop an import", TestModdedFleetImports);
            Test("Modded ships: a ship outside the catalogue can be bought", TestUnlistedShipSale);
            RunHostThisGameTests(tempRoot);
            Test(nameof(TestCarryoverLaterCartOwnership), () => TestCarryoverLaterCartOwnership(tempRoot));
            Test(nameof(TestSwapLureOrderedFlushAndDormantQuery), () => TestSwapLureOrderedFlushAndDormantQuery(tempRoot));
        }
        finally
        {
            try { Directory.Delete(tempRoot, true); } catch { }
        }

        Console.WriteLine("WorldServer smoke: " + _passed + " passed, " + _failed + " failed");
        return _failed == 0 ? 0 : 1;
    }

    private static void TestZeroUnityAndPrimitives()
    {
        Assembly asm = typeof(WorldServerHost).Assembly;
        string[] refs = asm.GetReferencedAssemblies().Select(a => a.Name).ToArray();
        foreach (string forbidden in new[] { "UnityEngine", "UnityEngine.CoreModule", "Assembly-CSharp", "Crest", "BepInEx", "0Harmony", "Facepunch.Steamworks.Win64" })
            Assert(!refs.Any(r => string.Equals(r, forbidden, StringComparison.OrdinalIgnoreCase)),
                "Forbidden assembly reference found: " + forbidden);

        uint crc = Crc32.Compute(Encoding.ASCII.GetBytes("123456789"));
        Assert(crc == 0xCBF43926u, "Crc32 standard vector mismatch: " + crc.ToString("X8"));

        foreach (var e in new[] {
            ("play.example", "play.example", 7777), ("play.example:8800", "play.example", 8800),
            ("1.2.3.4:7777", "1.2.3.4", 7777), ("1.2.3.4:9900", "1.2.3.4", 9900),
            ("2001:db8::1", "2001:db8::1", 7777), ("[2001:db8::1]", "2001:db8::1", 7777),
            ("[2001:db8::1]:8000", "2001:db8::1", 8000) })
        {
            string link = SteamJoinLink.FormatServer(e.Item1, 7777);
            Assert(SteamJoinLink.TryParseTarget(link, out var parsed) && parsed.Host == e.Item2 && parsed.Port == e.Item3,
                "Invalid public join link: " + link);
        }
        foreach (string invalid in new[] { "play.example:0", "[play.example]:8080", "1.2.3.4:7777:7777", "1.2.3.4:88888", "bad host", "play.example:1234\n", "steam:76561198012345678", "[steam:76561198012345678]:7788" })
            Assert(!SteamJoinLink.TryFormatServer(invalid, 7777, out var rejected, out _) && rejected == "", "Bad endpoint " + invalid);

        string srv = SteamJoinLink.FormatServer("127.0.0.1", 7777);
        Assert(SteamJoinLink.TryParseTarget(srv, out JoinLinkTarget t) && t.Kind == JoinLinkTargetKind.DedicatedServer && t.Host == "127.0.0.1" && t.Port == 7777,
            "SteamJoinLink srv parse failed");

        Assert(SteamJoinLink.TryParseTarget("  \"" + SteamJoinLink.Token + " 'srv:[2001:db8::1]:7788'\"  ", out JoinLinkTarget quotedIpv6) &&
            quotedIpv6.Kind == JoinLinkTargetKind.DedicatedServer && quotedIpv6.Host == "2001:db8::1" && quotedIpv6.Port == 7788,
            "SteamJoinLink quoted IPv6 Dedicated endpoint parse failed");
        Assert(!SteamJoinLink.TryParseTarget("  \"" + SteamJoinLink.Token + " 'srv:[steam:76561198012345678]:7788'\"  ", out _),
            "SteamJoinLink must reject quoted legacy Steam peer IDs as Dedicated endpoints");
        Assert(!SteamJoinLink.TryParseTarget("+sailwind_coop_join srv:192.168.1:7777", out _),
            "SteamJoinLink should reject malformed 3-octet IPv4 host");

        string longAvatar = "npc:custom|" + new string('a', 2048 - "npc:custom|".Length);
        var hello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 1,
            WorldId = "w",
            PlayerName = "Skipper",
            Avatar = longAvatar,
            GameBuild = "1.0",
        };
        var writer = Protocol.Write(hello);
        var reader = new NetDataReader(writer.Data, 0, writer.Length);
        var msgType = (MsgType)reader.GetByte();
        var decoded = Protocol.ReadBody(msgType, reader) as HelloExtMsg;
        Assert(msgType == MsgType.HelloExt && decoded != null && decoded.Avatar == longAvatar,
            "HelloExtMsg 2048-char avatar round-trip failed");
        Assert(!WorldServerHost.IsReasonablePos(new Vector3(2.89e10f, 0f, 0f)) &&
               WorldServerHost.IsReasonablePos(new Vector3(-50000f, 10f, -30000f)),
            "WorldServerHost.IsReasonablePos must reject astronomical physics-explosion coordinates");
    }

    private static void TestIdentity(string tempRoot)
    {
        string keyPath = Path.Combine(tempRoot, "auth", "coop_identity.key");
        ClientIdentity id1 = IdentityCrypto.LoadOrCreateKeyFile(keyPath);
        Assert(id1.PrivateKey.Length == 32 && id1.PublicKey.Length == 32 && id1.PlayerId != Guid.Empty, "generated identity lengths invalid");

        string missingKeyPath = Path.Combine(tempRoot, "auth", "missing_identity.key");
        Assert(!IdentityCrypto.TryReadKeyFilePlayerId(missingKeyPath, out Guid missingPid) &&
               missingPid == Guid.Empty &&
               !File.Exists(missingKeyPath),
            "TryReadKeyFilePlayerId must return false without creating a file");
        Assert(IdentityCrypto.TryReadKeyFilePlayerId(keyPath, out Guid readPid) && readPid == id1.PlayerId,
            "TryReadKeyFilePlayerId must read existing PlayerId");

        ClientIdentity id2 = IdentityCrypto.LoadOrCreateKeyFile(keyPath);
        Assert(id1.PlayerId == id2.PlayerId && id1.PublicKey.SequenceEqual(id2.PublicKey), "reloaded identity mismatch");

        void MustNotRead(string path, string why)
        {
            try { IdentityCrypto.ReadExistingKeyFile(path); }
            catch (AggregateException) { return; }
            throw new Exception(why);
        }
        MustNotRead(missingKeyPath, "a missing key was replaced by a new identity");
        Assert(!File.Exists(missingKeyPath) && !File.Exists(missingKeyPath + ".bak"), "the key reader wrote to a missing path");
        string brokenKeyPath = Path.Combine(tempRoot, "auth", "broken_identity.key");
        File.Copy(keyPath, brokenKeyPath + ".bak");
        File.WriteAllBytes(brokenKeyPath, new byte[] { 1, 2, 3 });
        Assert(IdentityCrypto.ReadExistingKeyFile(brokenKeyPath).PublicKey.SequenceEqual(id1.PublicKey) &&
            File.ReadAllBytes(brokenKeyPath).Length == 3, "the backup gave another key or the reader rewrote the primary file");
        File.Delete(brokenKeyPath + ".bak");
        MustNotRead(brokenKeyPath, "a corrupt key was replaced by a new identity");

        byte[] challenge = new byte[32];
        for (int i = 0; i < challenge.Length; i++) challenge[i] = (byte)(i + 1);
        byte[] payloadHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, "w1", id1.PublicKey, challenge);
        byte[] sig = IdentityCrypto.Sign(id1.PrivateKey, payloadHash);
        Assert(IdentityCrypto.Verify(id1.PublicKey, payloadHash, sig), "Schnorr verify failed");

        byte[] tamperedSig = (byte[])sig.Clone();
        tamperedSig[10] ^= 0x01;
        Assert(!IdentityCrypto.Verify(id1.PublicKey, payloadHash, tamperedSig), "tampered signature must fail");

        var cfg = new ServerConfig { WorldId = "w1", Passcode = "secret42" };
        var store = new IdentityStore(cfg);
        var hello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 1,
            WorldId = "w1",
            PlayerName = "Cap",
            IdentityPubKey = id1.PublicKey,
            AuthSignature = sig,
            Passcode = "secret42",
        };
        Assert(store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out Guid authedId, out _, out string reason) && authedId == id1.PlayerId,
            "AuthorizeJoin failed: " + reason);

        Assert(!store.AuthorizeJoin(hello, "w1", Protocol.Version, Array.Empty<byte>(), out _, out _, out _),
            "Empty server challenge must be rejected");
        var emptyWorldHello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 1,
            WorldId = "",
            PlayerName = "Cap",
            IdentityPubKey = id1.PublicKey,
            AuthSignature = sig,
            Passcode = "secret42",
        };
        Assert(!store.AuthorizeJoin(emptyWorldHello, "w1", Protocol.Version, challenge, out _, out RejectReason rWorld, out _) && rWorld == RejectReason.WorldMismatch,
            "Empty client WorldId must be rejected with WorldMismatch");

        store.Ban(id1.PlayerId.ToString("N"));
        Assert(!store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out _, out RejectReason rBan, out _) && rBan == RejectReason.SessionLocked,
            "Banned identity must be rejected");
        store.Unban(id1.PlayerId.ToString("N"));

        // 64-hex public key ban must block derived PlayerId GUID, and unban must clear it
        string id1HexKey = IdentityCrypto.ToHex(id1.PublicKey);
        store.Ban(id1HexKey);
        Assert(!store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out _, out RejectReason rHexBan, out _) && rHexBan == RejectReason.SessionLocked,
            "Banned 64-hex key must reject matching PlayerId");
        store.Unban(id1HexKey);
        Assert(store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out _, out _, out _),
            "Unbanning 64-hex key must restore access");

        // Whitelist mode: non-whitelisted rejected, admin bypasses whitelist even if not explicitly whitelisted
        ClientIdentity idAdmin = IdentityCrypto.GenerateIdentity();
        byte[] adminSig = IdentityCrypto.Sign(idAdmin.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, "w1", idAdmin.PublicKey, challenge));
        var adminHello = new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version,
            RequestedMode = 1,
            WorldId = "w1",
            PlayerName = "Adm",
            IdentityPubKey = idAdmin.PublicKey,
            AuthSignature = adminSig,
            Passcode = "secret42",
        };
        ClientIdentity idOther = IdentityCrypto.GenerateIdentity();
        store.AddWhitelist(IdentityCrypto.ToHex(idOther.PublicKey));
        Assert(!store.AuthorizeJoin(hello, "w1", Protocol.Version, challenge, out _, out RejectReason rWl, out _) && rWl == RejectReason.SessionLocked,
            "Non-whitelisted non-admin must be rejected when Whitelist is active");
        store.GrantAdmin(IdentityCrypto.ToHex(idAdmin.PublicKey));
        Assert(store.AuthorizeJoin(adminHello, "w1", Protocol.Version, challenge, out _, out _, out _),
            "Admin must bypass whitelist when Whitelist is active");
    }

    private static void TestWalRecovery(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "wal-world");
        var cfg = new ServerConfig { WorldId = "wal-test", Port = 0 };
        var db = WorldDatabase.CreateDefault(cfg.WorldId);
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        PlayerRecord r1 = db.GetOrCreatePlayer(p1, "Alice", "");
        PlayerRecord r2 = db.GetOrCreatePlayer(p2, "Bob", "");
        r1.Currencies[0] = 50000;
        r2.Currencies[0] = 0;
        r2.IsOnline = true;

        var receipts = new ReceiptCache(16384, 24);
        var lastReq = Guid.Empty;
        using (var wal = new WalJournal(worldDir, 64 * 1024))
        {
            wal.OpenAndScan(0UL, out _);
            var econ = new EconomyEngine(db, wal, receipts);
            for (int i = 0; i < 1000; i++)
            {
                Guid req = Guid.NewGuid();
                if (i == 500) lastReq = req;
                OperationReceiptMsg rec = econ.TransferWallet(p1, p2, req, 0, 10, 1000L + i);
                Assert(rec.Status == (byte)OperationReceiptStatus.Applied, "WAL op " + i + " failed");
            }
            Assert(db.LastOperationId == 1000UL && db.Players[p1].Currencies[0] == 40000 && db.Players[p2].Currencies[0] == 10000,
                "Unexpected balances after 1000 WAL writes");

            // Idempotent receipt lookup before simulated crash
            OperationReceiptMsg cached = econ.TransferWallet(p1, p2, lastReq, 0, 10, 2000L);
            Assert(cached.Status == (byte)OperationReceiptStatus.DuplicateCached && cached.OperationId == 501UL && db.Players[p1].Currencies[0] == 40000,
                "Duplicate request must return cached receipt without double-spend");
        }

        // Corrupt tail: append truncated/garbled bytes onto latest journal segment
        string lastSeg = Directory.GetFiles(Path.Combine(worldDir, "operations"), "*.journal").OrderBy(f => f).Last();
        long originalLength = new FileInfo(lastSeg).Length;
        using (var fs = new FileStream(lastSeg, FileMode.Append, FileAccess.Write))
        {
            byte[] garbage = { 0x50, 0x4F, 0x57, 0x53, 99, 0, 0, 0, 1, 2, 3, 4, 5, 6, 7 };
            fs.Write(garbage, 0, garbage.Length);
            fs.Flush(true);
        }

        // Recover into a fresh WorldDatabase with zero checkpoint (replays all 1000 operations)
        var recoveredDb = WorldDatabase.CreateDefault(cfg.WorldId);
        recoveredDb.GetOrCreatePlayer(p1, "Alice", "").Currencies[0] = 50000;
        var recR2 = recoveredDb.GetOrCreatePlayer(p2, "Bob", "");
        recR2.Currencies[0] = 0;
        recR2.IsOnline = true;
        var recReceipts = new ReceiptCache(16384, 24);

        using (var wal2 = new WalJournal(worldDir, 64 * 1024))
        {
            List<WalRecord> allValid = wal2.OpenAndScan(0UL, out List<WalRecord> replay);
            Assert(wal2.TruncatedTailBytes == 15, "Expected 15 truncated tail bytes, got " + wal2.TruncatedTailBytes);
            Assert(new FileInfo(lastSeg).Length == originalLength, "Journal tail not restored to clean boundary");
            Assert(allValid.Count == 1000 && replay.Count == 1000, "Expected 1000 valid records, got " + allValid.Count);

            var econ2 = new EconomyEngine(recoveredDb, wal2, recReceipts);
            for (int i = 0; i < replay.Count; i++) econ2.ApplyWalReplay(replay[i]);
            Assert(recoveredDb.LastOperationId == 1000UL &&
                   recoveredDb.Players[p1].Currencies[0] == 40000 &&
                   recoveredDb.Players[p2].Currencies[0] == 10000,
                   "Replayed balances mismatch after WAL recovery");
        }
    }

    private static void TestVesselMigration(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "upgrade");
        var db = WorldDatabase.CreateStarterWorld("upgrade");
        var vessel = db.Vessels.Values.Single();
        vessel.IsStored = true;
        using (var cp = new CheckpointWriter(world))
        {
            cp.AcquireWorldLock();
            cp.EnsureTemplate();
            var manifest = cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
            // Build the old WST5 layout explicitly, using the same profile and market formats.
            using var stream = new MemoryStream();
            using var w = new BinaryWriter(stream, Encoding.UTF8, true);
            w.Write(0x57535435u);
            w.Write(5);
            w.Write(db.WorldId);
            w.Write(db.ServerTick);
            w.Write(db.GameDay);
            w.Write(db.TimeOfDay);
            w.Write(db.LastOperationId);
            w.Write(db.DomainRevision);
            w.Write(db.NextItemId);
            w.Write(db.NextBoatIndex);
            w.Write(1);
            WorldDatabase.WriteVessel(w, vessel, 5);
            w.Write(0);
            w.Write(0);
            w.Flush();
            byte[] legacy = stream.ToArray();
            manifest.SchemaVersion = 5;
            manifest.WorldStateSha256 = CheckpointWriter.ComputeSha256Hex(legacy);
            string gen = Path.Combine(world, "generations", "000001");
            File.WriteAllBytes(Path.Combine(gen, "world-state.bin"), legacy);
            File.WriteAllText(Path.Combine(gen, "manifest.json"), manifest.ToJson());
            File.WriteAllText(Path.Combine(world, "current.manifest"), manifest.ToJson());
        }
        using var upgraded = new WorldServerHost(world, new NullTransport(), new ServerConfig { WorldId = "upgrade", Port = 0 });
        Assert(upgraded.Database.Vessels[vessel.VesselId].StorageKind == 1, "idle starter migration");
        string copy = Directory.GetDirectories(tempRoot, "upgrade.before-v7-*").Single();
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(copy, out _, out _, out var saved) && saved.SchemaVersion == 5,
            "missing readable legacy backup");
        Assert(CheckpointWriter.TryLoadLatestValidReadOnly(world, out _, out _, out var current) && current.SchemaVersion == WorldDatabase.CurrentSchemaVersion,
            "migration did not persist the current schema");
        string prevPath = Path.Combine(world, "previous.manifest");
        Assert(File.Exists(prevPath) && GenerationManifest.FromJson(File.ReadAllText(prevPath)).SchemaVersion == WorldDatabase.CurrentSchemaVersion,
            "migration did not rotate previous.manifest to the current schema");
    }

    private static void TestVesselAdminRegressions(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "admin-regressions");
        var cfg = new ServerConfig { WorldId = "admin-reg", Port = 0, CrewMode = "solo_teams" };
        var transport = new CapturingTransport();
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            var plugin = new SmokeV3CrewObserverPlugin();
            host.RegisterServerPlugin(plugin);
            var db = host.Database;
            var target = db.Vessels.Values.First();
            var other = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 1120, PrefabIndex = 10, Generation = 2 };
            db.Vessels[other.VesselId] = other;
            db.VesselByBoatIndex[other.BoatIndex] = other.VesselId;

            // 1. Moved crates (shore & other boat) whose children still carry stale VesselId == target.VesselId.
            db.Items[20000] = new ItemRecord { ItemId = 20000, Placement = ItemPlacementKind.WorldShore, VesselId = Guid.Empty };
            db.Items[20001] = new ItemRecord { ItemId = 20001, ParentItemId = 20000, Placement = ItemPlacementKind.Container, VesselId = target.VesselId };
            db.Items[20010] = new ItemRecord { ItemId = 20010, Placement = ItemPlacementKind.VesselDeck, VesselId = other.VesselId };
            db.Items[20011] = new ItemRecord { ItemId = 20011, ParentItemId = 20010, Placement = ItemPlacementKind.Container, VesselId = target.VesselId };
            // Valid item actually on target.
            db.Items[20020] = new ItemRecord { ItemId = 20020, PrefabIndex = 53, Placement = ItemPlacementKind.VesselDeck, VesselId = target.VesselId };

            var req = new Dictionary<string, object>
            {
                ["mode"] = "preview", ["action"] = "quarantine",
                ["id"] = target.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N"),
                ["confirm"] = target.BoatIndex.ToString()
            };
            var okPreview = host.RunVesselAdmin(req);
            Assert(((string[])okPreview["blocked"]).Length == 0 && (int)okPreview["items"] == 1,
                "moved crates with stale child VesselId must not block original vessel");

            // 2. Genuinely corrupted root (WorldShore with non-empty VesselId, or VesselDeck with empty VesselId) MUST block.
            db.Items[20030] = new ItemRecord { ItemId = 20030, Placement = ItemPlacementKind.WorldShore, VesselId = target.VesselId };
            Assert(((string[])host.RunVesselAdmin(req)["blocked"]).Contains("container"), "corrupted shore root must block");
            db.Items.Remove(20030);
            db.Items[20033] = new ItemRecord { ItemId = 20033, Placement = ItemPlacementKind.VesselDeck, VesselId = Guid.Empty };
            db.Items[20034] = new ItemRecord { ItemId = 20034, ParentItemId = 20033, Placement = ItemPlacementKind.Container, VesselId = target.VesselId };
            Assert(((string[])host.RunVesselAdmin(req)["blocked"]).Contains("container"), "empty-vessel deck root must block");
            db.Items.Remove(20033);
            db.Items.Remove(20034);

            // 2b. Current world-state format rejects trailing garbage after its final field.
            target.LastManualRestoreUtcMs = 123456789L;
            byte[] currentState = db.SerializeWorldState();
            target.LastManualRestoreUtcMs = 0L;
            byte[] withGarbage = new byte[currentState.Length + 4];
            Buffer.BlockCopy(currentState, 0, withGarbage, 0, currentState.Length);
            bool rejectedGarbage = false;
            try { new WorldDatabase().LoadWorldState(withGarbage); }
            catch (InvalidDataException) { rejectedGarbage = true; }
            Assert(rejectedGarbage, "Current world-state trailing bytes must be rejected");

            // 3. Cyclic container chain MUST block.
            db.Items[20031] = new ItemRecord { ItemId = 20031, ParentItemId = 20032, Placement = ItemPlacementKind.Container, VesselId = target.VesselId };
            db.Items[20032] = new ItemRecord { ItemId = 20032, ParentItemId = 20031, Placement = ItemPlacementKind.Container, VesselId = target.VesselId };
            Assert(((string[])host.RunVesselAdmin(req)["blocked"]).Contains("container"), "cyclic container must block");
            db.Items.Remove(20031);
            db.Items.Remove(20032);

            // 4. Live maintenance (repair) must not strip SimulatedBoatIndices or force cold wakeup.
            host.OnPeerConnected(1, "localhost");
            var sessions = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
                .GetField("_sessionsById", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
            var peer = sessions[1];
            peer.Stage = PeerJoinStage.Playing;
            peer.NetId = 33;
            peer.Routing.BubbleId = target.AssignedBubbleId = 9;
            peer.Routing.BubbleEpoch = 1;
            var bubble = new ActiveBubble { BubbleId = 9, BubbleEpoch = 1, LeaderNetId = 33 };
            bubble.SimulatedBoatIndices.Add(target.BoatIndex);
            ((IDictionary<uint, ActiveBubble>)host.Clusterer.CurrentBubbles)[9] = bubble;
            uint prevGen = target.Generation;
            target.HullDamage = 0.4f;
            var repairReq = new Dictionary<string, object>
            {
                ["mode"] = "preview", ["action"] = "repair",
                ["id"] = target.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N")
            };
            repairReq["fingerprint"] = host.RunVesselAdmin(repairReq)["fingerprint"];
            repairReq["mode"] = "apply";
            Assert(host.RunVesselAdmin(repairReq).ContainsKey("applied"), "repair failed");
            Assert(target.HullDamage == 0f && target.Generation == prevGen + 1 && bubble.SimulatedBoatIndices.Contains(target.BoatIndex),
                "repair must preserve bubble simulation and advance generation");
            ((IDictionary<uint, ActiveBubble>)host.Clusterer.CurrentBubbles).Remove(9);
            sessions.Remove(1);

            // 5. Shore fallback when DefaultSpawnPos == Vector3.zero must place offline player at regional dock, not origin.
            var pOwner = db.GetOrCreatePlayer(Guid.NewGuid(), "SoloOwner", "");
            var pMate = db.GetOrCreatePlayer(Guid.NewGuid(), "Teammate", "");
            var team = new CrewRecord { CrewId = Guid.NewGuid(), Name = "Duo", IsExplicitTeam = true };
            team.MemberPlayerIds.Add(pOwner.PlayerId);
            team.MemberPlayerIds.Add(pMate.PlayerId);
            team.OwnedVesselIds.Add(target.VesselId);
            db.Crews[team.CrewId] = team;
            pOwner.CrewId = pMate.CrewId = target.OwnerCrewId = team.CrewId;
            target.OriginalOwnerPlayerId = pOwner.PlayerId;
            pOwner.SupportKind = SupportAnchorKind.Vessel;
            pOwner.SupportVesselId = target.VesselId;
            pOwner.SupportBoatIndex = target.BoatIndex;
            db.DefaultSpawnPos = Vector3.zero;
            req["mode"] = "preview";
            req["operationId"] = Guid.NewGuid().ToString("N");
            req["fingerprint"] = host.RunVesselAdmin(req)["fingerprint"];
            req["mode"] = "apply";
            Assert(host.RunVesselAdmin(req).ContainsKey("applied"), "quarantine with zero DefaultSpawnPos");
            Assert(pOwner.SupportKind == SupportAnchorKind.Shore && pOwner.SupportPos != Vector3.zero,
                "offline passenger moved to origin instead of regional dock");

            // 6. Server Plugin API GetItems() must exclude items anchored to stored vessel.
            Assert(!plugin.Context.World.GetItems().Any(i => i.ItemId == 20020), "GetItems leaked stored vessel item");
            Assert(plugin.Context.World.GetItems().Any(i => i.ItemId == 20001), "GetItems hid shore-moved nested item");

            // 6b. IsItemAnchoredToStoredVessel excludes WorldShore even with stale stored VesselId.
            var shoreWithStaleVessel = new ItemRecord { ItemId = 20030, Placement = ItemPlacementKind.WorldShore, VesselId = target.VesselId };
            Assert(!db.IsItemAnchoredToStoredVessel(shoreWithStaleVessel), "WorldShore item misclassified as anchored to stored vessel");

            // 7. ResetPlayer blocks original owner, allows unrelated teammate in multi-member team.
            Assert(!host.Economy.ResetPlayer(pOwner.PlayerId, 1000, out _, out _), "owner reset must be blocked");
            Assert(host.Economy.ResetPlayer(pMate.PlayerId, 1000, out _, out _), "non-owner teammate reset must succeed");

            // 7b. Live restore uses normalized AnchorLength (0.35f), !AnchorHeld, and scopes restored item snapshots to the waking bubble.
            Vector3 neverdinBerth = db.FindHarbourAnchoragePose(0);
            host.OnPeerConnected(10, "near");
            host.OnPeerConnected(11, "far");
            var nearPeer = sessions[10];
            nearPeer.Stage = PeerJoinStage.Playing;
            nearPeer.NetId = 101;
            nearPeer.PlayerId = pOwner.PlayerId;
            nearPeer.Routing.IsPlaying = true;
            nearPeer.Routing.RealPos = neverdinBerth;
            var farPeer = sessions[11];
            farPeer.Stage = PeerJoinStage.Playing;
            farPeer.NetId = 102;
            farPeer.PlayerId = Guid.NewGuid();
            farPeer.Routing.IsPlaying = true;
            farPeer.Routing.RealPos = new Vector3(120000f, 0f, 80000f);
            var byNetId = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
                .GetField("_sessionsByNetId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
            byNetId[101] = nearPeer;
            byNetId[102] = farPeer;
            transport.Sent.Clear();
            var restoreReq = new Dictionary<string, object>
            {
                ["mode"] = "preview", ["action"] = "restore",
                ["id"] = target.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N"), ["port"] = 2L
            };
            restoreReq["fingerprint"] = host.RunVesselAdmin(restoreReq)["fingerprint"];
            restoreReq["mode"] = "apply";
            Assert(host.RunVesselAdmin(restoreReq).ContainsKey("applied"), "live restore failed");
            Assert(target.AnchorSet && !target.AnchorHeld && Math.Abs(target.AnchorLength - 0.35f) < 0.001f,
                "restore must use normalized harbour anchor length 0.35f");
            Assert(transport.Sent.Any(p => p.SessionId == 10 && p.Msg is SpawnObjectMsg sp && sp.InstanceId == 20020),
                "near bubble peer did not receive restored item snapshot");
            Assert(!transport.Sent.Any(p => p.SessionId == 11 && p.Msg is SpawnObjectMsg sp && sp.InstanceId == 20020),
                "far peer >100km away must not receive stale restored item snapshot");
            // 7c. Parked restore defers item snapshot until the first bubble actually wakes the vessel.
            sessions.Remove(10); byNetId.Remove(101);
            var q2 = new Dictionary<string, object>
            {
                ["mode"] = "preview", ["action"] = "quarantine",
                ["id"] = target.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N"),
                ["confirm"] = target.BoatIndex.ToString()
            };
            q2["fingerprint"] = host.RunVesselAdmin(q2)["fingerprint"];
            q2["mode"] = "apply";
            Assert(host.RunVesselAdmin(q2).ContainsKey("applied"), "second quarantine");
            transport.Sent.Clear();
            var r2 = new Dictionary<string, object>
            {
                ["mode"] = "preview", ["action"] = "restore",
                ["id"] = target.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N"), ["port"] = 2L
            };
            r2["fingerprint"] = host.RunVesselAdmin(r2)["fingerprint"];
            r2["mode"] = "apply";
            Assert(host.RunVesselAdmin(r2).ContainsKey("applied"), "parked restore");
            Assert(!transport.Sent.Any(p => p.SessionId == 11 && p.Msg is SpawnObjectMsg sp && sp.InstanceId == 20020),
                "parked restore must not push items to distant peer");
            farPeer.Routing.RealPos = target.RealPos;
            host.StepClustering(10000L, forceRun: true);
            Assert(transport.Sent.Any(p => p.SessionId == 11 && p.Msg is SpawnObjectMsg sp && sp.InstanceId == 20020),
                "waking parked restored vessel must deliver its nested items to the waking bubble");
            sessions.Remove(11);
            byNetId.Remove(102);
        }

        // 8. single_crew mode: unrelated player can still reset when a shared vessel is quarantined.
        string singleWorld = Path.Combine(tempRoot, "admin-reg-single");
        var singleCfg = new ServerConfig { WorldId = "admin-reg-single", Port = 0, CrewMode = "single_crew" };
        using (var host = new WorldServerHost(singleWorld, new NullTransport(), singleCfg))
        {
            var db = host.Database;
            var globalCrew = db.GetOrCreateGlobalSingleCrew();
            var sharedShip = db.Vessels.Values.First();
            sharedShip.OwnerCrewId = globalCrew.CrewId;
            sharedShip.OriginalOwnerPlayerId = Guid.Empty;
            var player = db.GetOrCreatePlayer(Guid.NewGuid(), "CrewMember", "");
            player.CrewId = globalCrew.CrewId;
            globalCrew.MemberPlayerIds.Add(player.PlayerId);
            var req = new Dictionary<string, object>
            {
                ["mode"] = "preview", ["action"] = "quarantine",
                ["id"] = sharedShip.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N"),
                ["confirm"] = sharedShip.BoatIndex.ToString()
            };
            // Hiding the crew's sole IdleStarter boat must also require last-vessel confirmation.
            sharedShip.StorageKind = 1;
            var idleLastPreview = host.RunVesselAdmin(req);
            Assert((bool)idleLastPreview["last"], "hiding sole IdleStarter must flag last=true");
            req["fingerprint"] = idleLastPreview["fingerprint"];
            req["mode"] = "apply";
            req["confirm"] = "";
            Assert(host.RunVesselAdmin(req).ContainsKey("error"), "sole IdleStarter hide must reject missing confirm");
            req["confirm"] = sharedShip.BoatIndex.ToString();
            Assert(host.RunVesselAdmin(req).ContainsKey("applied"), "single_crew quarantine");
            Assert(host.Economy.ResetPlayer(player.PlayerId, 1000, out _, out _),
                "single_crew player reset must not be blocked by unrelated shared vessel");
        }
    }

    private static void TestManualRestoreIdle(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "manual-restore-idle");
        var cfg = new ServerConfig { WorldId = "restore-idle", Port = 0, StoreIdleStarterBoatAfterDays = 7 };
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        var vessel = host.Database.Vessels.Values.First();
        long restored;
        try
        {
            var owner = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "Offline", "");
            owner.LastSeenUtcMs = DateTimeOffset.UtcNow.AddDays(-10).ToUnixTimeMilliseconds();
            owner.SupportKind = SupportAnchorKind.Shore;
            owner.IsOnline = false;
            var crew = new CrewRecord { CrewId = Guid.NewGuid() };
            crew.MemberPlayerIds.Add(owner.PlayerId);
            crew.OwnedVesselIds.Add(vessel.VesselId);
            host.Database.Crews.Add(crew.CrewId, crew);
            owner.CrewId = vessel.OwnerCrewId = crew.CrewId;
            vessel.OriginalOwnerPlayerId = owner.PlayerId;
            vessel.IsStarterVessel = true;
            vessel.StarterRegion = 0;
            foreach (string action in new[] { "quarantine", "restore" })
            {
                var req = new Dictionary<string, object> { ["mode"] = "preview", ["id"] = vessel.VesselId.ToString("N"),
                    ["action"] = action, ["operationId"] = Guid.NewGuid().ToString("N"), ["port"] = 2L,
                    ["confirm"] = vessel.BoatIndex.ToString() };
                req["fingerprint"] = host.RunVesselAdmin(req)["fingerprint"];
                req["mode"] = "apply";
                Assert(host.RunVesselAdmin(req).ContainsKey("applied"), action);
            }
            restored = vessel.LastManualRestoreUtcMs;
            Assert(restored > owner.LastSeenUtcMs && host.SweepIdleStarterBoats(restored + 1000, 1000) == 0,
                "manual restore immediately undone");
        }
        finally { host.SimulateCrashDispose(); }
        using (var replay = new WorldServerHost(world, new NullTransport(), cfg))
            Assert(replay.Database.Vessels[vessel.VesselId].LastManualRestoreUtcMs == restored, "restore time lost on replay");
        using var restart = new WorldServerHost(world, new NullTransport(), cfg);
        long due = restored + 7L * 86400000;
        Assert(restart.Database.Vessels[vessel.VesselId].LastManualRestoreUtcMs == restored &&
            restart.SweepIdleStarterBoats(due - 1, 2000) == 0 && restart.SweepIdleStarterBoats(due, 3000) == 1,
            "wrong post-restart idle deadline");
    }

    private static void TestAdminFallback(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "admin-fallback");
        var cfg = new ServerConfig { WorldId = "admin-fallback", Port = 0 };
        var transport = new CapturingTransport();
        var host = new WorldServerHost(world, transport, cfg);
        var db = host.Database;
        var target = db.Vessels.Values.First();
        var source = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 1112, PrefabIndex = 10, Generation = 8 };
        var owner = Guid.NewGuid();
        long latest;
        try
        {
            db.Vessels.Add(source.VesselId, source);
            db.VesselByBoatIndex.Add(source.BoatIndex, source.VesselId);
            var line = new MooringLinkDto { IsActive = true, IsVesselTarget = true, TargetBoatIndex = target.BoatIndex };
            var dock = new MooringLinkDto { IsActive = true, MooringIndex = 1, TargetDockId = 25 };
            source.Moorings.AddRange(new[] { line, dock });
            var player = db.GetOrCreatePlayer(owner, "Carrier", "");
            player.SupportKind = SupportAnchorKind.Shore;
            var crate = new ItemRecord { ItemId = 19000, PrefabIndex = 53, VesselId = target.VesselId, Placement = ItemPlacementKind.VesselDeck };
            db.Items[19000] = crate;
            db.Items[19001] = new ItemRecord { ItemId = 19001, PrefabIndex = 53, ParentItemId = 19000, Placement = ItemPlacementKind.Container,
                VesselId = target.VesselId, OwnerPlayerId = owner };
            db.Items[19002] = new ItemRecord { ItemId = 19002, PrefabIndex = 31, Placement = ItemPlacementKind.VesselDeck,
                VesselId = target.VesselId, OwnerPlayerId = owner };
            host.Checkpoints.WriteCheckpoint(db.CloneSnapshot(), host.Receipts.Snapshot());
            crate.Placement = ItemPlacementKind.PlayerBelt;
            crate.HolderPlayerId = owner;
            crate.VesselId = Guid.Empty;
            player.BeltItemIds = new uint[] { 19000, 0, 0, 0, 0 };
            db.Items[19002].Placement = ItemPlacementKind.WorldShore;
            db.Items[19002].VesselId = Guid.Empty;

            host.OnPeerConnected(1, "localhost");
            var sessions = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
                .GetField("_sessionsById", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(host);
            var peer = sessions[1];
            peer.Stage = PeerJoinStage.WaitingCatchUpAck;
            var req = new Dictionary<string, object> { ["mode"] = "preview", ["action"] = "quarantine",
                ["id"] = target.VesselId.ToString("N"), ["operationId"] = Guid.NewGuid().ToString("N"),
                ["confirm"] = target.BoatIndex.ToString() };
            var preview = host.RunVesselAdmin(req);
            Assert((int)preview["items"] == 0 && (int)preview["incomingMoorings"] == 1, "wrong dependencies");
            req["mode"] = "apply";
            req["fingerprint"] = preview["fingerprint"];
            Assert(host.RunVesselAdmin(req).ContainsKey("applied"), "hide with personal container");
            latest = host.Checkpoints.CurrentGeneration;
            Assert(source.Generation == 9 && source.Moorings.Single() == dock, "lost unrelated dock or stale generation");
            var update = transport.Sent.Select(p => p.Msg).OfType<VesselLifecycleStateMsg>().Single(m => m.BoatIndex == 1112);
            Assert(update.ErrorReason == "admin-moorings" && update.Manifest.Generation == 9 &&
                update.Manifest.Moorings.Single().TargetDockId == 25, "missing source notification");
            Assert(!db.IsItemAnchoredToStoredVessel(db.Items[19001]), "belt child hidden");
            crate.Placement = ItemPlacementKind.PlayerHand;
            Assert(!db.IsItemAnchoredToStoredVessel(db.Items[19001]), "hand child hidden");

            peer.Stage = PeerJoinStage.Playing;
            peer.NetId = 22;
            peer.Routing.BubbleId = source.AssignedBubbleId = 5;
            peer.Routing.BubbleEpoch = 7;
            var bubble = new ActiveBubble { BubbleId = 5, BubbleEpoch = 7, LeaderNetId = 22 };
            bubble.SimulatedBoatIndices.Add(source.BoatIndex);
            ((IDictionary<uint, ActiveBubble>)host.Clusterer.CurrentBubbles)[5] = bubble;
            peer.PlayerId = owner;
            peer.Routing.RealPos = target.RealPos;
            peer.Routing.IsBubbleLeader = peer.Routing.IsPlaying = true;
            bubble.MemberNetIds.Add(peer.NetId);
            void Send(INetMessage message)
            {
                var writer = new NetDataWriter();
                message.Serialize(writer);
                host.OnPacketReceived(1, PeerExt.ChannelFor(message.Type), DeliveryMethod.ReliableOrdered,
                    message.Type, new ArraySegment<byte>(writer.CopyData()));
            }
            Send(new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = target.BoatIndex, Rot = Quaternion.identity });
            Assert(peer.AboardBoatIndex == 0 && player.SupportKind == SupportAnchorKind.Shore, "late reattachment");
            Send(new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = source.BoatIndex, Rot = Quaternion.identity });
            Assert(peer.AboardBoatIndex == source.BoatIndex, "valid boarding blocked");
            db.Items[19003] = new ItemRecord { ItemId = 19003, PrefabIndex = 53, Placement = ItemPlacementKind.VesselDeck, VesselId = target.VesselId };
            var shore = db.Items[19002];
            shore.ItemRevision = 9;
            var state = new ItemStateMsg { InstanceId = 19002, PrefabIndex = 31, Sold = true, Frame = CoordFrame.World,
                BoatIndex = ushort.MaxValue, Rot = Quaternion.identity, Revision = 8, Health = 7 };
            Send(state);
            Assert(shore.Health != 7, "accepted stale item");
            state.Revision = 10;
            state.CrateId = 19003;
            Send(state);
            Assert(shore.ItemRevision == 9 && shore.ParentItemId == 0, "accepted hidden crate");
            Send(new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 19004, PrefabIndex = 31, CrateId = 19003,
                Frame = CoordFrame.World, BoatIndex = ushort.MaxValue, Rot = Quaternion.identity, Revision = 1 });
            Assert(!db.Items.ContainsKey(19004), "spawned inside hidden crate");
            state.CrateId = 0;
            state.Details = new ItemDetails { RecipeKind = 1, Water = 8, Energy = 9, UncookedEnergy = 1,
                SoupSpoiled = 2, SoupSalted = 3, Vitamins = 4, Protein = 5 };
            Send(state);
            Assert(shore.ItemRevision == 10 && shore.Health == 8 && shore.Amount == 9 &&
                shore.ExtraValues.SequenceEqual(new float[] { 1, 2, 3, 4, 5 }), "soup data lost");
            state.Details = new ItemDetails { RecipeKind = 2, Water = 6, TeaType = 1, TeaAmount = 3, CookedTeaAmount = 2 };
            Send(state);
            Assert(shore.Health == 6 && shore.Amount == 1 && shore.ExtraValues[0] == 3 && shore.ExtraValues[1] == 2, "tea data lost");
            state.Details = new ItemDetails { HasFood = true, Dried = 4, Smoked = 3, Salted = 2, Spoiled = 1 };
            Send(state);
            Assert(shore.ExtraValues.Take(4).SequenceEqual(new float[] { 4, 3, 2, 1 }), "food data lost");
            var dto = new VesselCheckpointDto { VesselId = source.VesselId, BoatIndex = source.BoatIndex,
                Generation = 8, Moorings = new[] { line, dock } };
            var cp = new BubbleCheckpointMsg { BubbleId = 5, BubbleEpoch = 7, Tick = 123, Vessels = new[] { dto } };
            var apply = typeof(WorldServerHost).GetMethod("HandleBubbleCheckpoint", BindingFlags.NonPublic | BindingFlags.Instance);
            apply.Invoke(host, new object[] { peer, cp });
            Assert(source.LastCheckpointTick != 123 && source.Moorings.Single() == dock, "accepted stale generation");
            dto.Generation = source.Generation;
            apply.Invoke(host, new object[] { peer, cp });
            Assert(source.LastCheckpointTick == 123 && source.Moorings.Single() == dock, "stored target reattached");
        }
        finally { host.SimulateCrashDispose(); }

        File.WriteAllText(Path.Combine(world, "generations", latest.ToString("D6"), "world-state.bin"), "corrupt");
        using var fallback = new WorldServerHost(world, new NullTransport(), cfg);
        var recovered = fallback.Database;
        Assert(fallback.Checkpoints.LoadedFromPreviousFallback && fallback.ReplayedWalRecords == 1 &&
            recovered.Vessels[target.VesselId].AdminStored, "did not replay quarantine from previous generation");
        Assert(recovered.Items[19002].Placement == ItemPlacementKind.WorldShore &&
            recovered.Items[19000].Placement == ItemPlacementKind.PlayerBelt, "fallback lost current placements");
        var join = JoinBootstrapCodec.Decode(recovered.BuildJoinBootstrapRaw(owner, 1));
        Assert(join.Items.Any(i => i.ItemId == 19001 && i.ParentItemId == 19000), "missing personal cargo on rejoin");
        Assert(recovered.Vessels[source.VesselId].Generation == 9 &&
            recovered.Vessels[source.VesselId].Moorings.Single().TargetDockId == 25, "fallback mooring divergence");
    }

    private static void TestVesselAdmin(string tempRoot)
    {
        string world = Path.Combine(tempRoot, "vessel-admin");
        var cfg = new ServerConfig { WorldId = "admin-world", Port = 0 };
        var host = new WorldServerHost(world, new NullTransport(), cfg);
        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var request = new Dictionary<string, object> { ["mode"] = "preview", ["action"] = "quarantine",
            ["id"] = id.ToString("N"), ["note"] = "test", ["operationId"] = Guid.NewGuid().ToString("N"), ["confirm"] = "11110" };
        try
        {
            var db = host.Database;
            db.GetOrCreatePlayer(owner, "Owner", "");
            db.Vessels[id] = new VesselRecord { VesselId = id, BoatIndex = 11110, PrefabIndex = 10,
                OriginalOwnerPlayerId = owner, WaterLevel = 0.6f, HullDamage = 0.5f };
            db.VesselByBoatIndex[11110] = id;
            var other = Guid.NewGuid();
            db.Vessels[other] = new VesselRecord { VesselId = other, BoatIndex = 1112, PrefabIndex = 10 };
            db.VesselByBoatIndex[1112] = other;
            var passenger = db.GetOrCreatePlayer(Guid.NewGuid(), "Passenger", "");
            passenger.SupportKind = SupportAnchorKind.Vessel;
            passenger.SupportVesselId = other;
            passenger.SupportBoatIndex = 11110;
            var conflict = host.RunVesselAdmin(request);
            Assert(((string[])conflict["blocked"]).Contains("support") && ((List<string>)conflict["offline"]).Count == 0,
                "conflicting index must not move unrelated passenger");
            passenger.SupportVesselId = id;
            passenger.SupportBoatIndex = 1112;
            Assert(((string[])host.RunVesselAdmin(request)["blocked"]).Contains("support"), "conflicting GUID");
            passenger.SupportVesselId = other;
            var byIndex = db.GetOrCreatePlayer(Guid.NewGuid(), "Index", "");
            byIndex.SupportKind = SupportAnchorKind.Vessel;
            byIndex.SupportBoatIndex = 11110;
            var byId = db.GetOrCreatePlayer(Guid.NewGuid(), "Guid", "");
            byId.SupportKind = SupportAnchorKind.Vessel;
            byId.SupportVesselId = id;
            var dock = new MooringLinkDto { TargetDockId = 25 };
            var incoming = new MooringLinkDto { IsVesselTarget = true, TargetBoatIndex = 11110 };
            db.Vessels[id].Moorings.Add(dock);
            db.Vessels[other].Moorings.Add(incoming);
            foreach (var change in new Action[] { () => dock.TargetDockId = 51, () => incoming.SpringLength = 9,
                () => byIndex.SupportVesselId = id })
            {
                var before = host.RunVesselAdmin(request);
                Assert((int)before["incomingMoorings"] == 1 && (int)before["outgoingMoorings"] == 1 &&
                    ((List<string>)before["offline"]).Count == 2, "wrong release preview");
                request["fingerprint"] = before["fingerprint"];
                change();
                request["mode"] = "apply";
                Assert(host.RunVesselAdmin(request).ContainsKey("error") && !db.Vessels[id].IsStored, "stale links accepted");
                request["mode"] = "preview";
            }
            byIndex.SupportVesselId = Guid.Empty;
            db.Items[903] = new ItemRecord { ItemId = 903, PrefabIndex = 53, VesselId = id, Placement = ItemPlacementKind.VesselDeck,
                OwnerPlayerId = Guid.NewGuid() };
            host.Checkpoints.WriteCheckpoint(db.CloneSnapshot(), host.Receipts.Snapshot());
            db.Items[903].Placement = ItemPlacementKind.WorldShore;
            db.Items[903].VesselId = Guid.Empty;
            request["fingerprint"] = host.RunVesselAdmin(request)["fingerprint"];
            db.Items[901] = new ItemRecord { ItemId = 901, PrefabIndex = 53, VesselId = id, Placement = ItemPlacementKind.VesselDeck };
            db.Items[902] = new ItemRecord { ItemId = 902, PrefabIndex = 53, ParentItemId = 901, Placement = ItemPlacementKind.Container,
                OwnerPlayerId = Guid.NewGuid() };
            var blocked = host.RunVesselAdmin(request);
            Assert(((string[])blocked["blocked"]).Contains("foreign"), "nested foreign cargo must block");
            db.Items[902].OwnerPlayerId = owner;
            request["mode"] = "apply";
            Assert(host.RunVesselAdmin(request).ContainsKey("error"), "stale preview accepted");
            request["mode"] = "preview";
            var preview = host.RunVesselAdmin(request);
            Assert((int)preview["items"] == 2, "nested cargo missing");
            request["fingerprint"] = preview["fingerprint"];
            request["mode"] = "apply";
            Assert(host.RunVesselAdmin(request).ContainsKey("applied"), "quarantine failed");
            Assert(passenger.SupportVesselId == other && passenger.SupportKind == SupportAnchorKind.Vessel &&
                byId.SupportKind == SupportAnchorKind.Shore && byIndex.SupportKind == SupportAnchorKind.Shore, "wrong passenger moved");
            Assert(db.Vessels[other].Moorings.Count == 0 && db.Vessels[id].Moorings.Count == 0, "mooring left behind");
            ulong op = db.LastOperationId;
            Assert(host.RunVesselAdmin(request).ContainsKey("applied") && db.LastOperationId == op, "duplicate WAL");
            Assert(!host.Economy.RestoreStoredVesselsForPlayer(owner, 1, out _), "automatic release");
        }
        finally { host.SimulateCrashDispose(); }

        var bytes = File.ReadAllBytes(Path.Combine(world, "current.manifest"));
        request["mode"] = "preview";
        request["action"] = "restore";
        request["port"] = 2L;
        var read = WorldServerHost.OfflineVesselAdmin(world, cfg, request);
        Assert(read.ContainsKey("fingerprint") && File.ReadAllBytes(Path.Combine(world, "current.manifest")).SequenceEqual(bytes),
            "read-only WAL replay failed or changed checkpoint");
        request["fingerprint"] = read["fingerprint"];
        request["operationId"] = Guid.NewGuid().ToString("N");
        request["mode"] = "apply";
        var result = WorldServerHost.OfflineVesselAdmin(world, cfg, request);
        Assert(result.ContainsKey("applied"), "offline restore failed " + SimpleJson.SerializeObject(result, false) + SimpleJson.SerializeObject(read, false));
        var transport = new CapturingTransport();
        using var reloaded = new WorldServerHost(world, transport, cfg);
        Assert(reloaded.Database.Items[903].Placement == ItemPlacementKind.WorldShore &&
            reloaded.Database.Items[903].VesselId == Guid.Empty, "WAL replay hid cargo moved ashore");
        var restored = reloaded.Database.Vessels[id];
        Assert(!restored.IsStored && reloaded.Database.Items[902].ParentItemId == 901, "lost vessel or cargo");
        foreach (var action in new[] { "repair", "drain", "level", "recover", "trash" })
        {
            request["action"] = action;
            request["mode"] = "preview";
            request["fingerprint"] = reloaded.RunVesselAdmin(request)["fingerprint"];
            request["operationId"] = Guid.NewGuid().ToString("N");
            request["mode"] = "apply";
            Assert(reloaded.RunVesselAdmin(request).ContainsKey("applied"), action);
        }
        Assert(restored.StorageKind == 3 && restored.WaterLevel == 0 && restored.HullDamage == 0, "trash or repair failed");
        reloaded.Database.Items[900] = new ItemRecord { ItemId = 900, PrefabIndex = 53, ParentItemId = 902,
            ExtraValues = new float[] { 1, 2, 3, 4, 5 }, Placement = ItemPlacementKind.Container, ItemRevision = 42, SceneKey = "inv:105", LocalPos = new Vector3(1,2,3) };
        reloaded.OnPeerConnected(1, "localhost");
        var sessions = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
            .GetField("_sessionsById", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(reloaded);
        var byNet = (Dictionary<uint, WorldClientSession>)typeof(WorldServerHost)
            .GetField("_sessionsByNetId", BindingFlags.NonPublic | BindingFlags.Instance).GetValue(reloaded);
        sessions[1].Stage = PeerJoinStage.WaitingCatchUpAck;
        sessions[1].NetId = 1;
        sessions[1].Routing.RealPos = reloaded.Database.FindHarbourAnchoragePose(0);
        byNet[1] = sessions[1];
        request["mode"] = "preview";
        request["action"] = "restore";
        request["operationId"] = Guid.NewGuid().ToString("N");
        request["fingerprint"] = reloaded.RunVesselAdmin(request)["fingerprint"];
        request["mode"] = "apply";
        Assert(reloaded.RunVesselAdmin(request).ContainsKey("applied"), "online restore");
        var spawns = transport.Sent.Select(p => p.Msg).OfType<SpawnObjectMsg>().ToArray();
        Assert(spawns.Select(s => s.InstanceId).SequenceEqual(new[] {901,902,900}) && spawns[1].CrateId == 901,
            "restore must deliver parents before children");
        var wire = new NetDataWriter();
        spawns[2].Serialize(wire);
        var child = (SpawnObjectMsg)Protocol.ReadBody(MsgType.SpawnObject, new NetDataReader(wire.CopyData()));
        Assert(child.IsSnapshot && child.IsBaselineItem && child.BoatIndex == 11110 && child.CrateId == 902 &&
            child.Extras.SequenceEqual(new float[] { 1, 2, 3, 4, 5 }) && child.CargoPort == 5 && child.Revision == 42 && child.Pos.z == 3, "lost nested state on wire");
    }

    private static void TestCheckpointFallback(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "cp-fallback");
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();

        // Phase 1: create world, Gen 2 checkpoint at OpId=2, commit OpId=3..5, write Gen 3 checkpoint at OpId=5, then simulate crash!
        var crashHost = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "cp-test", Port = 0 });
        try
        {
            var r1 = crashHost.Database.GetOrCreatePlayer(p1, "A", "");
            var r2 = crashHost.Database.GetOrCreatePlayer(p2, "B", "");
            r1.Currencies[0] = 1000;
            r2.Currencies[0] = 0;
            r2.IsOnline = true;

            for (int i = 0; i < 2; i++)
                Assert(crashHost.Economy.TransferWallet(p1, p2, Guid.NewGuid(), 0, 100, 100 + i).Status == (byte)OperationReceiptStatus.Applied, "pre-cp1");
            GenerationManifest m1 = crashHost.Checkpoints.WriteCheckpoint(crashHost.Database.CloneSnapshot(), crashHost.Receipts.Snapshot());
            Assert(m1.Generation == 2 && m1.LastOperationId == 2, "Expected gen 2 at OpId 2, got gen " + m1.Generation + " op " + m1.LastOperationId);

            for (int i = 0; i < 3; i++)
                Assert(crashHost.Economy.TransferWallet(p1, p2, Guid.NewGuid(), 0, 50, 200 + i).Status == (byte)OperationReceiptStatus.Applied, "post-cp1");
            GenerationManifest m2 = crashHost.Checkpoints.WriteCheckpoint(crashHost.Database.CloneSnapshot(), crashHost.Receipts.Snapshot());
            Assert(m2.Generation == 3 && m2.LastOperationId == 5, "Expected gen 3 at OpId 5");
        }
        finally
        {
            crashHost.SimulateCrashDispose();
        }

        // Corrupt Gen 3 world-state.bin
        string gen3File = Path.Combine(worldDir, "generations", "000003", "world-state.bin");
        byte[] bytes = File.ReadAllBytes(gen3File);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(gen3File, bytes);

        using (var recovered = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "cp-test", Port = 0 }))
        {
            Assert(recovered.Checkpoints.LoadedFromPreviousFallback, "Expected automatic fallback to previous.manifest");
            Assert(recovered.ReplayedWalRecords == 3, "Expected 3 WAL records (OpId 3..5) replayed, got " + recovered.ReplayedWalRecords);
            Assert(recovered.Database.LastOperationId == 5UL, "Expected restored OpId=5, got " + recovered.Database.LastOperationId);
            Assert(recovered.Database.Players[p1].Currencies[0] == 650 && recovered.Database.Players[p2].Currencies[0] == 350,
                "Restored balances mismatch: A=" + recovered.Database.Players[p1].Currencies[0] + " B=" + recovered.Database.Players[p2].Currencies[0]);
        }
    }

    private static void TestClusterer()
    {
        var clusterer = new BubbleClusterer();
        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        Guid p3 = Guid.NewGuid();

        var players = new List<ClusterPlayerInput>
        {
            new ClusterPlayerInput { NetId = 2, PlayerId = p1, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
            new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(1050f, 0f, 0f), AboardBoatIndex = 2 },
        };
        var vessels = new List<ClusterVesselInput>
        {
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(1050f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 3, RealPos = new Vector3(5000f, 0f, 0f) }, // parked empty
        };

        ClusterStepResult step0 = clusterer.Step(0, players, vessels);
        Assert(step0.Bubbles.Count == 2, "At 1050m slow speed, expected 2 separate bubbles");
        Assert(step0.ParkedBoatIndices.Contains(3), "Boat 3 at 5000m must stay Parked");

        // Move boat 2 within 880m -> Merge!
        players[1] = new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(880f, 0f, 0f), AboardBoatIndex = 2 };
        vessels[1] = new ClusterVesselInput { VesselId = vessels[1].VesselId, BoatIndex = 2, RealPos = new Vector3(880f, 0f, 0f) };
        ClusterStepResult stepMerge = clusterer.Step(250, players, vessels);
        Assert(stepMerge.Bubbles.Count == 1 && stepMerge.Bubbles[0].SimulatedBoatIndices.Count == 2, "Expected merge at <= 900m");

        // Separate past 1350m to 1450m: held for < 10s, splits at >= 10s
        players[1] = new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(1450f, 0f, 0f), AboardBoatIndex = 2 };
        vessels[1] = new ClusterVesselInput { VesselId = vessels[1].VesselId, BoatIndex = 2, RealPos = new Vector3(1450f, 0f, 0f) };
        ClusterStepResult hold1 = clusterer.Step(5000, players, vessels);
        Assert(hold1.Bubbles.Count == 1, "Must remain merged at t=5s past 1350m");

        // Tow hard dependency edge must keep merged even past 10s
        var tow = new List<HardDependencyEdge> { new HardDependencyEdge { Kind = HardDependencyKind.TowOrMooring, BoatIndexA = 1, BoatIndexB = 2 } };
        ClusterStepResult towHold = clusterer.Step(20000, players, vessels, tow);
        Assert(towHold.Bubbles.Count == 1, "Hard edge (TowOrMooring) must prevent split");

        // Remove hard edge and hold 10s+ -> clean split
        clusterer.Step(21000, players, vessels);
        ClusterStepResult afterSplit = clusterer.Step(31500, players, vessels);
        Assert(afterSplit.Bubbles.Count == 2, "Expected split after 10s > 1350m without hard edges");

        // Staggered cross-cut split timers must NOT ping-pong livelock
        var stagCluster = new BubbleClusterer();
        var stagPlayers = new List<ClusterPlayerInput>
        {
            new ClusterPlayerInput { NetId = 2, PlayerId = p1, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
            new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(200f, 0f, 0f), AboardBoatIndex = 0 },
        };
        var stagVessels = new List<ClusterVesselInput>
        {
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(200f, 0f, 0f) },
        };
        ClusterStepResult stagInit = stagCluster.Step(0, stagPlayers, stagVessels);
        Assert(stagInit.Bubbles.Count == 1, "Staggered test initial merge failed");
        stagVessels[1] = new ClusterVesselInput { VesselId = stagVessels[1].VesselId, BoatIndex = 2, RealPos = new Vector3(-8000f, 0f, 0f) };
        stagCluster.Step(1000, stagPlayers, stagVessels);
        stagPlayers[1] = new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(-8000f, 0f, 0f), AboardBoatIndex = 2 };
        ClusterStepResult stagRes = null;
        for (long t = 1250; t <= 12500; t += 250)
            stagRes = stagCluster.Step(t, stagPlayers, stagVessels);
        Assert(stagRes != null && stagRes.Bubbles.Count == 2,
            "Staggered cross-cut split timers livelocked instead of splitting into 2 bubbles");

        // Prewarm (2400/2800) + Horizon (6500/7500) + Transitive chain A(0)-B(700)-C(1400)
        var chainPlayers = new List<ClusterPlayerInput>
        {
            new ClusterPlayerInput { NetId = 2, PlayerId = p1, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
            new ClusterPlayerInput { NetId = 3, PlayerId = p2, RealPos = new Vector3(700f, 0f, 0f), AboardBoatIndex = 2 },
            new ClusterPlayerInput { NetId = 4, PlayerId = p3, RealPos = new Vector3(1400f, 0f, 0f), AboardBoatIndex = 3 },
        };
        var chainVessels = new List<ClusterVesselInput>
        {
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(700f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 3, RealPos = new Vector3(1400f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 4, RealPos = new Vector3(2600f, 0f, 0f) }, // inside Prewarm without merging (1200m from Boat 3, 1900m from centroid)
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 5, RealPos = new Vector3(6400f, 0f, 0f) }, // inside Horizon
        };
        var chainCluster = new BubbleClusterer();
        ClusterStepResult chainRes = chainCluster.Step(0, chainPlayers, chainVessels);
        Assert(chainRes.Bubbles.Count == 1 && chainRes.Bubbles[0].MemberNetIds.Count == 3, "Transitive chain A-B-C must unite");
        Assert(!chainRes.ParkedBoatIndices.Contains(4), "Boat 4 at 2300m must wake (not Parked)");
        Assert(chainRes.ParkedBoatIndices.Contains(5), "Empty boat 5 at 6400m stays Parked");
        Assert(chainRes.Bubbles[0].PrewarmBoatIndices.Contains(4) && chainRes.Bubbles[0].HorizonBoatIndices.Contains(5),
            "Rings mismatch: Prewarm must contain 4 and Horizon must contain 5");
    }

    private static void TestLeaderAndFailover()
    {
        var cands = new List<LeaderCandidate>
        {
            new LeaderCandidate { NetId = 2, RttP95Ms = 45, JitterMs = 2, LossRate = 0f, IsCurrentLeader = true },
            new LeaderCandidate { NetId = 3, RttP95Ms = 20, JitterMs = 2, LossRate = 0f, IsCurrentLeader = false },
        };
        Assert(LeaderElection.SelectLeader(cands) == 2u, "+50 sticky bonus should retain NetId 2 despite 25ms higher RTT");

        var db = WorldDatabase.CreateDefault("failover");
        VesselRecord v = db.Vessels.Values.First();
        v.RealPos = new Vector3(1234f, 0f, -567f);
        v.RudderInput = 0.42f;
        v.AnchorSet = true;
        v.AnchorLength = 15f;

        var ho = new HandoverCoordinator();
        VesselHandoverFreezeMsg freeze = ho.BeginHandover(v.BoatIndex, v.VesselId, 1, 2, oldLeaderNetId: 2, newLeaderNetId: 3, nowMs: 1000);
        Assert(freeze.NewLeaderNetId == 3 && ho.ActiveCount == 1, "Handover freeze mismatch");

        // Before 1500ms -> no timeout failover
        Assert(ho.PollTimeouts(2000, 1500, db).Count == 0, "Should not failover before 1500ms");
        // At 1500ms -> automatic synthesis from DB / BubbleCheckpoint
        var failovers = ho.PollTimeouts(2500, 1500, db);
        Assert(failovers.Count == 1 && failovers[0].Key == 3u, "Expected failover snapshot for NewLeader 3");
        Assert(failovers[0].Value.Anchor.Set && Math.Abs(failovers[0].Value.RealPos.x - 1234f) < 0.01f, "Failover snapshot lost boat state");

        Assert(ho.OnCommitReceived(3u, new VesselHandoverCommitMsg
        {
            HandoverId = freeze.HandoverId,
            NewEpoch = 2,
            BoatIndex = v.BoatIndex,
            EngagedAtTick = 999,
        }, out _), "Handover commit failed");
        Assert(ho.ActiveCount == 0, "Handover should clear after commit");
    }

    private static void TestEconomyAndDice(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "econ-dice");
        using (var host = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "race", Port = 0 }))
        {
            var players = new Guid[50];
            for (int i = 0; i < 50; i++)
            {
                players[i] = Guid.NewGuid();
                host.Database.GetOrCreatePlayer(players[i], "P" + i, "").Currencies[0] = 5000;
            }

            // 50 concurrent threads buying the exact same shop shelf (Port 1, chandlery, slot 0)
            int wins = 0;
            Parallel.For(0, 50, i =>
            {
                OperationReceiptMsg rec = host.Economy.BuyShopItem(players[i], Guid.NewGuid(), 1, "chandlery", 0, 1000, out _);
                if (rec.Status == (byte)OperationReceiptStatus.Applied)
                    Interlocked.Increment(ref wins);
            });
            Assert(wins == 1, "ShopBuy race must produce strictly 1 winner, got " + wins);

            // 50 concurrent threads buying the exact same boat berth
            int boatWins = 0;
            Parallel.For(0, 50, i =>
            {
                OperationReceiptMsg rec = host.Economy.PurchaseBoat(players[i], Guid.NewGuid(), 1, 0, 1001, out _, out _);
                if (rec.Status == (byte)OperationReceiptStatus.Applied)
                    Interlocked.Increment(ref boatWins);
            });
            Assert(boatWins == 1, "BoatPurchase race must produce strictly 1 winner, got " + boatWins);

            foreach (var p in host.Database.Players.Values)
                Assert(p.Currencies[0] >= 0, "Negative balance detected!");

            // Disconnect PlayerHand rollback
            VesselRecord vessel = host.Database.Vessels.Values.First();
            uint heldItemId = host.Database.AllocateItemId();
            host.Database.Items[heldItemId] = new ItemRecord
            {
                ItemId = heldItemId,
                PrefabIndex = 55,
                Placement = ItemPlacementKind.PlayerHand,
                HolderPlayerId = players[0],
                LastConfirmedKind = SupportAnchorKind.Vessel,
                LastConfirmedVesselId = vessel.VesselId,
                LastConfirmedPos = new Vector3(1f, 2f, 3f),
                ItemRevision = 4,
            };
            var returned = host.Database.ReleaseDisconnectedPlayerHands(players[0]);
            Assert(returned.Count == 1 &&
                   returned[0].Placement == ItemPlacementKind.VesselDeck &&
                   returned[0].VesselId == vessel.VesselId &&
                   returned[0].ItemRevision == 5,
                   "PlayerHand disconnect rollback failed");

            // Liar's Dice server-authoritative hidden hands
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.Place, TableId = 7 }, 100), "dice place");
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.SetMode, TableId = 7, Mask = 1 }, 100), "dice mode");
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.Join, TableId = 7 }, 100), "dice j1");
            Assert(host.Dice.HandleRequest(players[1], 3, "P1", 1, new DiceRequestMsg { Action = DiceAction.Join, TableId = 7 }, 100), "dice j2");
            Assert(host.Dice.HandleRequest(players[0], 2, "P0", 1, new DiceRequestMsg { Action = DiceAction.Start, TableId = 7 }, 100), "dice start");

            DiceStateMsg view0 = host.Dice.BuildStateForViewer(7, players[0]);
            DiceStateMsg view1 = host.Dice.BuildStateForViewer(7, players[1]);
            DiceStateMsg viewSpec = host.Dice.BuildStateForViewer(7, players[2]);
            Assert(view0.LiarHands[0] > 0 && view0.LiarHands[5] == 0, "P0 must see only seat 0 hands");
            Assert(view1.LiarHands[0] == 0 && view1.LiarHands[5] > 0, "P1 must see only seat 1 hands");
            Assert(viewSpec.LiarHands.All(b => b == 0), "Spectator must see 0 hidden hands before reveal");
        }
    }

    private sealed class TestUdpClient : INetEventListener, IDisposable
    {
        public readonly ClientIdentity Identity;
        public NetManager Net;
        public NetPeer Peer;
        public uint AssignedNetId;
        public uint SubscriptionId;
        public uint MaxBarrierSeq;
        public uint BubbleId;
        public uint BubbleEpoch;
        public uint LeaderNetId;
        public long BaselineTick;
        public int SpawnGrants;
        public int CatchUpBarriers;
        public int BootstrapBegins;
        public int BootstrapEnds;
        public int TemplateChunks;
        public int TemplateEnds;
        public bool LastTemplateOk;
        public string LastTemplateSha = "";
        public string PendingWorldId = "";
        public string PendingName = "";
        public string PendingCachedSha = "";
        public string PendingPasscode = "";
        public bool AutoSendCacheBypass;
        public bool AutoCompleteChallenge = true;
        public byte AuthRequestedMode = 1;
        public HelloExtClientFeatures PendingCoreFeatures;
        public bool PendingDeckCharts, PendingCompleteNativeConsumption;
        public bool PendingAdminWorkbench, PendingAdminQuarantine;
        public string PendingCaulkCatalogDigest = "";
        public bool SupportsNativeWaterReceiptV3 = true;
        public string PendingGameBuild = "1.0-beta";
        public NativeDomainContract PendingNativeDomains;
        public bool SupportsInteractiveSpawn;
        public bool WasDisconnected;
        public bool ReceivedFinalServerDrain;
        public RejectReason LastRejectReason;
        public string LastRejectDetail = "";
        public DisconnectReason LastDisconnectReason;
        public SecureTestHandshake Secure;
        public readonly List<byte[]> ReceivedTemplateChunks = new List<byte[]>();
        public readonly List<RelayStampedEnvelopeMsg> StampedEnvelopes = new List<RelayStampedEnvelopeMsg>();
        public readonly List<MsgType> ReceivedTypes = new List<MsgType>();
        public readonly List<VoiceDataMsg> ReceivedVoices = new List<VoiceDataMsg>();
        public readonly List<BeltStateMsg> ReceivedBelts = new List<BeltStateMsg>();
        public readonly List<MarketSnapshotMsg> ReceivedMarkets = new List<MarketSnapshotMsg>();
        public readonly List<OperationReceiptMsg> ReceivedReceipts = new List<OperationReceiptMsg>();
        public readonly List<SpawnOptionsMsg> ReceivedSpawnOptions = new List<SpawnOptionsMsg>();
        public readonly List<WalletStateMsg> ReceivedWallets = new List<WalletStateMsg>();
        public readonly List<CrewRosterStateMsg> ReceivedCrewRosters = new List<CrewRosterStateMsg>();
        public readonly List<CrewMissionStateMsg> ReceivedCrewMissions = new List<CrewMissionStateMsg>();
        public readonly List<BubblePrewarmMsg> ReceivedPrewarms = new List<BubblePrewarmMsg>();
        public readonly List<INetMessage> ReceivedAll = new List<INetMessage>();
        public readonly List<string> ReceivedAdminReplies = new List<string>();
        public readonly List<WorldClockStateMsg> ReceivedWorldClocks = new List<WorldClockStateMsg>();
        public readonly List<VesselLifecycleStateMsg> ReceivedLifecycles = new List<VesselLifecycleStateMsg>();
        public readonly List<SleepStateMsg> ReceivedSleepStates = new List<SleepStateMsg>();
        public readonly List<(MsgType Type, byte Channel, INetMessage Msg)> ReceivedChannelMessages = new List<(MsgType, byte, INetMessage)>();
        public ModCapabilityEntry[] PendingCapabilities = Array.Empty<ModCapabilityEntry>();
        public ModRegistrationRecord[] PendingClientModApis = Array.Empty<ModRegistrationRecord>();

        public TestUdpClient(ClientIdentity existingIdentity = null)
        {
            Identity = existingIdentity ?? IdentityCrypto.GenerateIdentity();
            OpenNet();
        }

        // As in the game: every connection has its own socket and its own encryption.
        private void OpenNet()
        {
            Secure = new SecureTestHandshake();
            Net = new NetManager(this, Secure.Layer)
            {
                ChannelsCount = PeerExt.ChannelCount,
                UpdateTime = 10,
                AutoRecycle = false,
            };
        }

        public void Connect(int port, string worldId, string name)
        {
            if (Peer != null) OpenNet();
            Assert(Net.Start(), "client net start failed");
            Peer = Net.Connect("127.0.0.1", port, LiteNetLibWorldTransport.ConnectionKey);
        }

        public void SendHello(string worldId, string name, string cachedSha, bool autoCacheBypass = true, ModCapabilityEntry[] capabilities = null)
        {
            PendingWorldId = worldId ?? "";
            PendingName = name ?? "";
            PendingCachedSha = cachedSha ?? "";
            AutoSendCacheBypass = autoCacheBypass && !string.IsNullOrEmpty(cachedSha);
            if (capabilities != null)
                PendingCapabilities = capabilities;
            Send(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = PendingWorldId,
            });
        }

        private uint _poseSequence, _poseEpoch;
        public void Send(INetMessage msg, DeliveryMethod method = DeliveryMethod.ReliableOrdered)
        {
            if (msg is PlayerStateMsg pose)
            {
                pose.PoseSequence = ++_poseSequence;
                pose.PoseEpoch = _poseEpoch;
            }
            PeerExt.Send(Peer, msg, method);
        }

        void INetEventListener.OnPeerConnected(NetPeer peer) => Peer = peer;
        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo info)
        {
            WasDisconnected = true;
            LastDisconnectReason = info.Reason;
            try
            {
                if (info.AdditionalData != null && !info.AdditionalData.EndOfData)
                {
                    MsgType dt = Protocol.PeekType(info.AdditionalData);
                    if (dt == MsgType.Reject && Protocol.ReadBody(dt, info.AdditionalData) is RejectMsg rj)
                    {
                        ReceivedTypes.Add(dt);
                        ReceivedAll.Add(rj);
                        LastRejectReason = rj.Reason;
                        LastRejectDetail = rj.Detail ?? "";
                    }
                    else if (dt == MsgType.Disconnect && Protocol.ReadBody(dt, info.AdditionalData) is DisconnectMsg stop &&
                        info.Reason == DisconnectReason.RemoteConnectionClose && info.AdditionalData.EndOfData &&
                        stop.Reason == DisconnectMsg.WorldServerDrainReason)
                        ReceivedFinalServerDrain = true;
                }
            }
            catch { }
        }
        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType) => reader.Recycle();

        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod)
        {
            try
            {
                MsgType type = Protocol.PeekType(reader);
                INetMessage msg = Protocol.ReadBody(type, reader);
                if (Secure.TryHandle(peer, msg)) return;
                ReceivedTypes.Add(type);
                if (msg != null)
                {
                    ReceivedAll.Add(msg);
                    ReceivedChannelMessages.Add((type, channelNumber, msg));
                }
                if (msg is DisconnectMsg stop && reader.EndOfData && stop.Reason == DisconnectMsg.WorldServerDrainReason &&
                    channelNumber == PeerExt.InteractiveChannel && deliveryMethod == DeliveryMethod.ReliableOrdered)
                    ReceivedFinalServerDrain = true;
                if (msg is HelloExtAckMsg ack)
                {
                    if (ack.Mode == 0 && AutoCompleteChallenge)
                    {
                        byte[] payloadHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, ack.WorldId, Identity.PublicKey, ack.ChallengeOrAck);
                        byte[] sig = IdentityCrypto.Sign(Identity.PrivateKey, payloadHash);
                        Send(new HelloExtMsg
                        {
                            ProtocolVersion = Protocol.Version,
                            RequestedMode = AuthRequestedMode,
                            CoreFeatures = PendingCoreFeatures,
                            DeckCharts = ack.DeckCharts && PendingDeckCharts,
                            AdminWorkbenchV1 = ack.AdminWorkbenchV1 && PendingAdminWorkbench,
                            AdminQuarantineV1 = ack.AdminQuarantineV1 && PendingAdminWorkbench && PendingAdminQuarantine,
                            NativeCaulkCatalogDigest = PendingCaulkCatalogDigest,
                            CompleteNativeConsumption = ack.CompleteNativeConsumption && PendingCompleteNativeConsumption,
                            NativeWaterReceiptV3 = ack.HasCurrentNativeWaterContract && SupportsNativeWaterReceiptV3,
                            NativeDomains = ack.NativeDomainContracts ? PendingNativeDomains : NativeDomainContract.None,
                            WorldId = ack.WorldId,
                            PlayerName = PendingName,
                            IdentityPubKey = Identity.PublicKey,
                            AuthSignature = sig,
                            CachedTemplateSha256 = PendingCachedSha,
                            Passcode = PendingPasscode,
                            Capabilities = PendingCapabilities ?? Array.Empty<ModCapabilityEntry>(),
                            ClientModApis = PendingClientModApis ?? Array.Empty<ModRegistrationRecord>(),
                            GameBuild = PendingGameBuild,
                            SupportsInteractiveSpawn = SupportsInteractiveSpawn || PendingCompleteNativeConsumption,
                        });
                    }
                    else if (ack.Mode != 0)
                    {
                        AssignedNetId = ack.AssignedNetId;
                        if (AutoSendCacheBypass && !string.IsNullOrEmpty(ack.TemplateSha256))
                            Send(new TemplateRequestMsg { TemplateSha256 = ack.TemplateSha256, ResumeChunkIndex = -1 });
                    }
                }
                else if (msg is TemplateChunkMsg tc) { TemplateChunks++; ReceivedTemplateChunks.Add(tc.Data ?? Array.Empty<byte>()); }
                else if (msg is TemplateEndMsg te) { TemplateEnds++; LastTemplateOk = te.Ok; LastTemplateSha = te.TemplateSha256 ?? ""; }
                else if (msg is JoinBootstrapBeginMsg) { BootstrapBegins++; }
                else if (msg is JoinBootstrapEndMsg jb) { BootstrapEnds++; BaselineTick = jb.BaselineTick; }
                else if (msg is CatchUpBarrierMsg cb) { CatchUpBarriers++; SubscriptionId = cb.SubscriptionId; if (cb.Seq > MaxBarrierSeq) MaxBarrierSeq = cb.Seq; }
                else if (msg is SpawnGrantMsg sg) { _poseEpoch = sg.PoseEpoch; SpawnGrants++; BubbleId = sg.BubbleId; BubbleEpoch = sg.BubbleEpoch; LeaderNetId = sg.LeaderNetId; }
                else if (msg is BubbleAssignMsg ba) { BubbleId = ba.BubbleId; BubbleEpoch = ba.BubbleEpoch; LeaderNetId = ba.LeaderNetId; }
                else if (msg is RelayStampedEnvelopeMsg env) StampedEnvelopes.Add(env);
                else if (msg is VoiceDataMsg vm) ReceivedVoices.Add(vm);
                else if (msg is BeltStateMsg bm) ReceivedBelts.Add(bm);
                else if (msg is MarketSnapshotMsg ms) ReceivedMarkets.Add(ms);
                else if (msg is OperationReceiptMsg or) ReceivedReceipts.Add(or);
                else if (msg is SpawnOptionsMsg so) ReceivedSpawnOptions.Add(so);
                else if (msg is WalletStateMsg ws) ReceivedWallets.Add(ws);
                else if (msg is CrewRosterStateMsg cr) ReceivedCrewRosters.Add(cr);
                else if (msg is CrewMissionStateMsg cm) ReceivedCrewMissions.Add(cm);
                else if (msg is BubblePrewarmMsg bp) ReceivedPrewarms.Add(bp);
                else if (msg is WorldClockStateMsg wc) ReceivedWorldClocks.Add(wc);
                else if (msg is VesselLifecycleStateMsg vl)
                {
                    if (vl.PoseEpoch != 0) _poseEpoch = vl.PoseEpoch;
                    ReceivedLifecycles.Add(vl);
                }
                else if (msg is SleepStateMsg ss) ReceivedSleepStates.Add(ss);
                else if (msg is WorldAdminEnvelopeMsg adminEnv && adminEnv.SubType == (ushort)WorldAdminSubType.CommandResult)
                    ReceivedAdminReplies.Add(Encoding.UTF8.GetString(adminEnv.Payload ?? Array.Empty<byte>()));
                else if (msg is RejectMsg rj) LastRejectReason = rj.Reason;
            }
            finally { reader.Recycle(); }
        }

        public void Dispose()
        {
            if (Net.IsRunning) Net.Stop();
        }
    }

    private static void TestLiveUdpSession(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "live-udp");
        var cfg = new ServerConfig { WorldId = "live-world", Port = 0, CheckpointIntervalSeconds = 120 };
        int boundPort;
        uint purchasedItemId = 0u;

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "UDP server bind failed");
            boundPort = transport.BoundPort;
            Assert(boundPort > 0, "Expected ephemeral UDP port > 0");

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            using (var c3 = new TestUdpClient())
            {
                // Place C1 & C2 at Al'Ankh (20m apart), C3 at Emerald Lagoon (140km away)
                PlayerRecord p1 = host.Database.GetOrCreatePlayer(c1.Identity.PlayerId, "Leader1", "");
                p1.SupportKind = SupportAnchorKind.Shore;
                p1.SupportPos = new Vector3(10f, 0f, 10f);
                p1.Currencies[0] = 1000;

                PlayerRecord p2 = host.Database.GetOrCreatePlayer(c2.Identity.PlayerId, "Member2", "");
                p2.SupportKind = SupportAnchorKind.Shore;
                p2.SupportPos = new Vector3(30f, 0f, 10f);

                PlayerRecord p3 = host.Database.GetOrCreatePlayer(c3.Identity.PlayerId, "Remote3", "");
                p3.SupportKind = SupportAnchorKind.Shore;
                p3.SupportPos = new Vector3(120025f, 0f, 80015f);

                c1.Connect(boundPort, cfg.WorldId, "Leader1");
                c2.Connect(boundPort, cfg.WorldId, "Member2");
                c3.Connect(boundPort, cfg.WorldId, "Remote3");

                PumpUntil(() => c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected &&
                                c2.Peer != null && c2.Peer.ConnectionState == ConnectionState.Connected &&
                                c3.Peer != null && c3.Peer.ConnectionState == ConnectionState.Connected,
                          5000, host, c1, c2, c3);

                c1.SendHello(cfg.WorldId, "Leader1", host.Checkpoints.TemplateSha256);
                c2.SendHello(cfg.WorldId, "Member2", host.Checkpoints.TemplateSha256);
                c3.SendHello(cfg.WorldId, "Remote3", host.Checkpoints.TemplateSha256);

                PumpUntil(() => c1.BootstrapEnds == 1 && c2.BootstrapEnds == 1 && c3.BootstrapEnds == 1,
                          5000, host, c1, c2, c3);

                c1.Send(new ClientBootstrapReadyMsg { SessionId = 1, AppliedBaselineTick = c1.BaselineTick, SceneLoadOk = true });
                c2.Send(new ClientBootstrapReadyMsg { SessionId = 2, AppliedBaselineTick = c2.BaselineTick, SceneLoadOk = true });
                c3.Send(new ClientBootstrapReadyMsg { SessionId = 3, AppliedBaselineTick = c3.BaselineTick, SceneLoadOk = true });

                PumpUntil(() => c1.SpawnGrants == 1 && c2.SpawnGrants == 1 && c3.SpawnGrants == 1 &&
                                c1.CatchUpBarriers == 3 && c2.CatchUpBarriers == 3 && c3.CatchUpBarriers == 3,
                          5000, host, c1, c2, c3);

                c1.Send(new CatchUpAckMsg { SubscriptionId = c1.SubscriptionId, LastSeq = 3 });
                c2.Send(new CatchUpAckMsg { SubscriptionId = c2.SubscriptionId, LastSeq = 3 });
                c3.Send(new CatchUpAckMsg { SubscriptionId = c3.SubscriptionId, LastSeq = 3 });

                PumpUntil(() => host.PlayingCount == 3 && host.ActiveBubbleCount == 2 &&
                                c1.BubbleId != 0 && c1.BubbleId == c2.BubbleId &&
                                c1.LeaderNetId != 0 && c1.LeaderNetId == c2.LeaderNetId &&
                                host.Clusterer.CurrentBubbles.TryGetValue(c1.BubbleId, out var settledB1) &&
                                settledB1.LeaderNetId == c1.LeaderNetId &&
                                c3.BubbleId != 0 && c3.BubbleId != c1.BubbleId && c3.LeaderNetId == c3.AssignedNetId,
                          5000, host, c1, c2, c3);

                uint b1LeaderNetId = c1.LeaderNetId;
                TestUdpClient leader = c1.AssignedNetId == b1LeaderNetId ? c1 : c2;
                TestUdpClient member = ReferenceEquals(leader, c1) ? c2 : c1;

                c1.ReceivedTypes.Clear();
                c2.ReceivedTypes.Clear();
                c3.ReceivedTypes.Clear();

                // 1. Member sends SteerRequest -> wrapped in RelayStampedEnvelope ONLY to Bubble 1 Leader!
                member.Send(new SteerRequestMsg { BoatIndex = 1, Generation = 1, Input = 0.3f });
                // 2. Leader sends BoatState & Normal Voice (<70m) -> relayed to Bubble 1 Member, ZERO packets to Remote3!
                leader.Send(new BoatStateMsg { NetId = leader.AssignedNetId, BoatIndex = 1, Tick = 100 });
                leader.Send(new VoiceDataMsg { SpeakerNetId = 999999u, Sequence = 1, Flags = (byte)VoiceFlags.None, Length = 8, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);

                // 3. C3 queries Port 1 market remotely
                c3.Send(new MarketQueryMsg { RequestId = 77, PortId = 1, LastKnownPortRevision = 0 });

                // 4. Retired ShopRequest must not change stock, wallet or item state.
                var shopPort = host.Database.Markets[1];
                var shelf = shopPort.Shelves.Single(x => x.MerchantKey == "chandlery" && x.SlotKey == 0);
                uint portRevisionBefore = shopPort.PortRevision;
                int itemCountBefore = host.Database.Items.Count;
                int walletBefore = p1.Currencies[shelf.CurrencyIndex];
                c1.Send(new ShopRequestMsg { Kind = ShopKind.Buy, KeeperIndex = 0, PrefabIndex = 88 });

                PumpUntil(() => leader.StampedEnvelopes.Count >= 1 &&
                                member.ReceivedTypes.Contains(MsgType.BoatState) &&
                                member.ReceivedVoices.Count >= 1 &&
                                c3.ReceivedMarkets.Count >= 1 &&
                                c1.ReceivedReceipts.Count >= 1,
                          5000, host, c1, c2, c3,
                          () => "env=" + leader.StampedEnvelopes.Count +
                                " boat=" + member.ReceivedTypes.Contains(MsgType.BoatState) +
                                " voice=" + member.ReceivedVoices.Count +
                                " mkt=" + c3.ReceivedMarkets.Count +
                                " rcpt=" + c1.ReceivedReceipts.Count +
                                " leader=" + leader.AssignedNetId + "/" + c1.LeaderNetId + "/" + c2.LeaderNetId +
                                " realLeader=" + (host.Clusterer.CurrentBubbles.TryGetValue(c1.BubbleId, out var ab) ? ab.LeaderNetId : 0u));

                Assert(leader.StampedEnvelopes[0].TrueSenderNetId == member.AssignedNetId &&
                       leader.StampedEnvelopes[0].InnerMsgType == MsgType.SteerRequest,
                       "RelayStampedEnvelope must stamp genuine TrueSenderNetId");
                Assert(member.ReceivedVoices[0].SpeakerNetId == leader.AssignedNetId,
                       "VoiceData SpeakerNetId must be stamped by server against spoofing");
                Assert(!c3.ReceivedTypes.Contains(MsgType.BoatState) &&
                       !c3.ReceivedTypes.Contains(MsgType.VoiceData) &&
                       !c3.ReceivedTypes.Contains(MsgType.RelayStampedEnvelope),
                       "Remote Bubble 2 client C3 received cross-bubble leaked packets!");
                Assert(c3.ReceivedMarkets[0].PortId == 1 && c3.ReceivedMarkets[0].Goods.Length > 0, "Remote MarketQuery failed");
                Assert(c1.ReceivedReceipts[0].Status == (byte)OperationReceiptStatus.Rejected, "Retired UDP ShopRequest must be rejected");
                Assert(!shelf.Sold && shopPort.PortRevision == portRevisionBefore && host.Database.Items.Count == itemCountBefore &&
                       p1.Currencies[shelf.CurrencyIndex] == walletBefore, "Retired UDP ShopRequest mutated shop state");
                var purchase = host.Economy.BuyShopItem(p1.PlayerId, Guid.NewGuid(), 1, "chandlery", 0, 1000, out purchasedItemId);
                Assert(purchase.Status == (byte)OperationReceiptStatus.Applied && purchasedItemId != 0, "Failed to seed the persistence fixture");

                // Voice 70m vs 135m Shout distance test inside same bubble
                leader.ReceivedVoices.Clear();
                member.ReceivedVoices.Clear();
                float leaderX = ReferenceEquals(leader, c1) ? 10f : 30f;
                member.Send(new PlayerStateMsg { NetId = member.AssignedNetId, Frame = CoordFrame.World, Pos = new Vector3(leaderX + 100f, 0f, 10f) });
                PumpUntil(() => Math.Abs(host.Database.Players[member.Identity.PlayerId].SupportPos.x - (leaderX + 100f)) < 0.1f, 5000, host, c1, c2, c3);
                // Distance is 100m (> 70m normal, <= 135m shout)
                leader.Send(new VoiceDataMsg { Sequence = 2, Flags = (byte)VoiceFlags.None, Length = 4, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);
                leader.Send(new VoiceDataMsg { Sequence = 3, Flags = (byte)VoiceFlags.Shout, Length = 4, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);
                leader.Send(new VoiceDataMsg { Sequence = 4, Flags = (byte)(VoiceFlags.Shout | VoiceFlags.EndOfBurst), Length = 0, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);

                PumpUntil(() => member.ReceivedVoices.Count >= 2, 5000, host, c1, c2, c3);
                Assert(member.ReceivedVoices.Count == 2 &&
                       member.ReceivedVoices[0].Sequence == 3 &&
                       member.ReceivedVoices[1].Sequence == 4 &&
                       member.ReceivedVoices[1].Length == 0 &&
                       (member.ReceivedVoices[1].Flags & (byte)VoiceFlags.EndOfBurst) != 0,
                    "Expected Shout voice (seq 3) and 0-byte EndOfBurst (seq 4) across 100m, got count=" + member.ReceivedVoices.Count);

                // Distance 142m (> 135m Shout audio cutoff, <= 150m Shout EOB margin): audio filtered out, 0-byte EndOfBurst still delivered.
                member.ReceivedVoices.Clear();
                member.Send(new PlayerStateMsg { NetId = member.AssignedNetId, Frame = CoordFrame.World, Pos = new Vector3(leaderX + 142f, 0f, 10f) });
                PumpUntil(() => Math.Abs(host.Database.Players[member.Identity.PlayerId].SupportPos.x - (leaderX + 142f)) < 0.1f, 5000, host, c1, c2, c3);
                leader.Send(new VoiceDataMsg { Sequence = 5, Flags = (byte)VoiceFlags.Shout, Length = 4, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);
                leader.Send(new VoiceDataMsg { Sequence = 6, Flags = (byte)(VoiceFlags.Shout | VoiceFlags.EndOfBurst), Length = 0, Buffer = new byte[VoiceDataMsg.MaxPayloadBytes] }, DeliveryMethod.Unreliable);

                PumpUntil(() => member.ReceivedVoices.Count >= 1, 5000, host, c1, c2, c3);
                Assert(member.ReceivedVoices.Count == 1 &&
                       member.ReceivedVoices[0].Sequence == 6 &&
                       member.ReceivedVoices[0].Length == 0 &&
                       (member.ReceivedVoices[0].Flags & (byte)VoiceFlags.EndOfBurst) != 0,
                    "Expected only Shout EndOfBurst (seq 6) inside +15m EOB margin at 142m, got count=" + member.ReceivedVoices.Count);

                host.DrainAndSave();
            }
        }

        // Reload world cleanly and confirm shop sale & eternal ItemId survived
        using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), new ServerConfig { WorldId = "live-world", Port = 0 }))
        {
            Assert(hostReloaded.Database.LastOperationId >= 1UL, "Expected persisted OperationId >= 1");
            Assert(hostReloaded.Database.Markets[1].Shelves.First(s => s.SlotKey == 0).Sold, "Expected sold shelf to persist after DrainAndSave");
            Assert(hostReloaded.Database.Items.ContainsKey(purchasedItemId), "Expected eternal ItemId to persist after DrainAndSave");
        }
    }

    private static void TestJoinBootstrapCodec()
    {
        Guid playerId = Guid.NewGuid();
        Guid vesselId = Guid.NewGuid();
        var input = new JoinBootstrapData
        {
            WorldId = "codec-world",
            SchemaVersion = WorldDatabase.CurrentSchemaVersion,
            BaselineTick = 123456L,
            GameDay = 19,
            TimeOfDay = 0.72f,
            DomainRevision = 88u,
            Player = new PlayerRecord
            {
                PlayerId = playerId,
                Name = "Navigator",
                Avatar = "cap.bundle",
                SupportKind = SupportAnchorKind.Vessel,
                SupportVesselId = vesselId,
                SupportBoatIndex = 1,
                SupportPos = new Vector3(1f, 2f, 3f),
                Currencies = new[] { 400, 12, 99, 5 },
                CurrentCurrency = 1,
                Reputation = new[] { 10, 20, 30, 40, 50, 60, 70, 80 },
                Food = 0.91f,
                Water = 0.82f,
                Sleep = 0.73f,
                Vitamins = 0.64f,
                Protein = 0.55f,
                Alcohol = 0.05f,
            },
            Vessels = new List<VesselRecord>
            {
                new VesselRecord
                {
                    VesselId = vesselId,
                    BoatIndex = 1,
                    Generation = 2,
                    PrefabIndex = 0,
                    RealPos = new Vector3(500f, 0f, -400f),
                    Rot = Quaternion.identity,
                    RudderInput = -0.25f,
                    WheelLocked = true,
                },
            },
            Items = new List<ItemRecord>
            {
                new ItemRecord
                {
                    ItemId = 9001u,
                    PrefabIndex = 42,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = vesselId,
                    LocalPos = new Vector3(0.4f, 1.1f, -0.8f),
                    LocalRot = Quaternion.identity,
                    Nailed = true,
                    ItemRevision = 7,
                    Health = 88f,
                    Amount = 2.5f,
                },
            },
        };

        byte[] raw = JoinBootstrapCodec.Encode(input);
        JoinBootstrapData decoded = JoinBootstrapCodec.Decode(raw);
        Assert(decoded.WorldId == "codec-world" && decoded.BaselineTick == 123456L && decoded.GameDay == 19, "header mismatch");
        Assert(decoded.Player.PlayerId == playerId && decoded.Player.Currencies[2] == 99 && Math.Abs(decoded.Player.Food - 0.91f) < 1e-4f, "player mismatch");
        Assert(decoded.Vessels.Count == 1 && decoded.Vessels[0].VesselId == vesselId && decoded.Vessels[0].WheelLocked, "vessel mismatch");
        Assert(decoded.Items.Count == 1 && decoded.Items[0].ItemId == 9001u && decoded.Items[0].Nailed, "item mismatch");

        byte[] corrupt = (byte[])raw.Clone();
        corrupt[0] ^= 0xFF;
        bool threw = false;
        try { JoinBootstrapCodec.Decode(corrupt); }
        catch (InvalidDataException) { threw = true; }
        Assert(threw, "Expected corrupt magic to throw InvalidDataException");
    }

    private static void TestEmbeddedWorldServer(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "embedded-world");
        var cfg = new ServerConfig { WorldId = "embedded-world", Port = 0 };
        ClientIdentity id1 = IdentityCrypto.GenerateIdentity();
        ClientIdentity id2 = IdentityCrypto.GenerateIdentity();

        using (var server = new EmbeddedWorldServer(worldDir, cfg))
        {
            PlayerRecord r1 = server.Host.Database.GetOrCreatePlayer(id1.PlayerId, "InProc1", "");
            r1.SupportKind = SupportAnchorKind.Shore;
            r1.SupportPos = new Vector3(0f, 0f, 0f);
            PlayerRecord r2 = server.Host.Database.GetOrCreatePlayer(id2.PlayerId, "InProc2", "");
            r2.SupportKind = SupportAnchorKind.Shore;
            r2.SupportPos = new Vector3(25f, 0f, 5f);

            uint s1 = server.ConnectLocalPeer("inproc:1");
            uint s2 = server.ConnectLocalPeer("inproc:2");

            void SendHello(uint sid, ClientIdentity cid, string name)
            {
                server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                });
                byte[] challenge = Array.Empty<byte>();
                while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p0))
                {
                    if (p0.ReadMessage() is HelloExtAckMsg ack0 && ack0.Mode == 0)
                        challenge = ack0.ChallengeOrAck;
                }
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, cid.PublicKey, challenge);
                server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                    CachedTemplateSha256 = server.Host.Checkpoints.TemplateSha256,
                });
                server.DeliverFromPeer(sid, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateRequestMsg
                {
                    TemplateSha256 = server.Host.Checkpoints.TemplateSha256,
                    ResumeChunkIndex = -1,
                });
            }

            SendHello(s1, id1, "InProc1");
            SendHello(s2, id2, "InProc2");

            void DrainPeer(uint sid, out uint assignedNetId, out ulong bootstrapBaseline, out uint subId, out uint leaderNetId, List<RelayStampedEnvelopeMsg> envelopes)
            {
                assignedNetId = 0;
                bootstrapBaseline = 0;
                subId = 0;
                leaderNetId = 0;
                while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket pkt))
                {
                    INetMessage msg = pkt.ReadMessage();
                    if (msg is HelloExtAckMsg ack) assignedNetId = ack.AssignedNetId;
                    else if (msg is JoinBootstrapEndMsg jb) bootstrapBaseline = (ulong)jb.BaselineTick;
                    else if (msg is CatchUpBarrierMsg cb) subId = cb.SubscriptionId;
                    else if (msg is SpawnGrantMsg sg) leaderNetId = sg.LeaderNetId;
                    else if (msg is RelayStampedEnvelopeMsg env) envelopes?.Add(env);
                }
            }

            var env1 = new List<RelayStampedEnvelopeMsg>();
            var env2 = new List<RelayStampedEnvelopeMsg>();
            DrainPeer(s1, out uint net1, out ulong base1, out _, out _, env1);
            DrainPeer(s2, out uint net2, out ulong base2, out _, out _, env2);
            Assert(net1 > 0 && net2 > 0, "Expected assigned NetIds from EmbeddedWorldServer");

            server.DeliverFromPeer(s1, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ClientBootstrapReadyMsg { SessionId = s1, AppliedBaselineTick = (long)base1, SceneLoadOk = true });
            server.DeliverFromPeer(s2, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new ClientBootstrapReadyMsg { SessionId = s2, AppliedBaselineTick = (long)base2, SceneLoadOk = true });

            DrainPeer(s1, out _, out _, out uint sub1, out uint leader1, env1);
            DrainPeer(s2, out _, out _, out uint sub2, out _, env2);

            server.DeliverFromPeer(s1, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpAckMsg { SubscriptionId = sub1, LastSeq = 3 });
            server.DeliverFromPeer(s2, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new CatchUpAckMsg { SubscriptionId = sub2, LastSeq = 3 });
            server.Tick(server.Host.ClockMs);

            uint memberSid = leader1 == net1 ? s2 : s1;
            uint memberNet = leader1 == net1 ? net2 : net1;
            uint leaderSid = leader1 == net1 ? s1 : s2;
            List<RelayStampedEnvelopeMsg> leaderEnvs = leaderSid == s1 ? env1 : env2;
            leaderEnvs.Clear();

            server.DeliverFromPeer(memberSid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new SteerRequestMsg { BoatIndex = 1, Generation = 1, Input = 0.45f });
            DrainPeer(leaderSid, out _, out _, out _, out _, leaderEnvs);
            Assert(leaderEnvs.Count == 1 && leaderEnvs[0].TrueSenderNetId == memberNet && leaderEnvs[0].InnerMsgType == MsgType.SteerRequest,
                "Expected EmbeddedWorldServer to stamp RelayStampedEnvelope from member to leader");

            server.DrainAndSave();
            Assert(server.Host.IsDraining && File.Exists(Path.Combine(worldDir, "current.manifest")), "Expected EmbeddedWorldServer DrainAndSave checkpoint");
        }
    }

    private static void TestLiveTemplateTransferAndBypass(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "tpl-udp");
        var cfg = new ServerConfig { WorldId = "tpl-world", Port = 0, TemplateChunkBytes = 2048, TemplateChunksPerTickPerClient = 4 };
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 8), "UDP bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            {
                // Populate template with multi-chunk payload (> 5 KB) so multiple TemplateChunkMsg arrive
                byte[] customTemplate = new byte[5120];
                new System.Random(42).NextBytes(customTemplate);
                File.WriteAllBytes(Path.Combine(worldDir, "template.save"), customTemplate);
                host.Checkpoints.EnsureTemplate();
                string expectedSha = host.Checkpoints.TemplateSha256;

                using (var missClient = new TestUdpClient())
                using (var bypassClient = new TestUdpClient())
                {
                    missClient.Connect(port, cfg.WorldId, "Miss");
                    bypassClient.Connect(port, cfg.WorldId, "Bypass");

                    PumpUntil(() => missClient.Peer != null && missClient.Peer.ConnectionState == ConnectionState.Connected &&
                                    bypassClient.Peer != null && bypassClient.Peer.ConnectionState == ConnectionState.Connected,
                              5000, host, missClient, bypassClient, bypassClient);

                    // Cache miss path: empty CachedTemplateSha256 -> TemplateRequest(0) -> multi-chunk TemplateChunk -> TemplateEnd -> client confirms (-1) -> JoinBootstrap
                    missClient.SendHello(cfg.WorldId, "Miss", "");
                    PumpUntil(() => missClient.AssignedNetId > 0, 5000, host, missClient, bypassClient, bypassClient);
                    missClient.Send(new TemplateRequestMsg { TemplateSha256 = expectedSha, ResumeChunkIndex = 0 });
                    PumpUntil(() => missClient.TemplateEnds == 1, 5000, host, missClient, bypassClient, bypassClient);
                    PumpTicks(host, missClient, bypassClient, bypassClient, 5);
                    Assert(missClient.LastTemplateOk && missClient.TemplateChunks >= 3 && missClient.LastTemplateSha == expectedSha,
                        "Expected multi-chunk template stream on cache miss");
                    Assert(missClient.BootstrapBegins == 0 && missClient.BootstrapEnds == 0,
                        "Server must defer JoinBootstrap until client sends TemplateRequest(ResumeChunkIndex=-1)");

                    missClient.Send(new TemplateRequestMsg { TemplateSha256 = expectedSha, ResumeChunkIndex = -1 });
                    PumpUntil(() => missClient.BootstrapEnds == 1, 5000, host, missClient, bypassClient, bypassClient);

                    // Cache-hit bypass path: empty hello sha, then ResumeChunkIndex = -1 triggers JoinBootstrap with 0 template chunks
                    bypassClient.SendHello(cfg.WorldId, "Bypass", "");
                    PumpUntil(() => bypassClient.AssignedNetId > 0, 5000, host, missClient, bypassClient, bypassClient);
                    bypassClient.Send(new TemplateRequestMsg { TemplateSha256 = expectedSha, ResumeChunkIndex = -1 });
                    PumpUntil(() => bypassClient.BootstrapEnds == 1, 5000, host, missClient, bypassClient, bypassClient);
                    Assert(bypassClient.TemplateChunks == 0 && bypassClient.TemplateEnds == 0,
                        "Expected zero template chunks on ResumeChunkIndex=-1 cache-hit bypass");
                }
            }
        }
    }

    private static void TestSecurityGates(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "security-gates");
        ClientIdentity nonAdminId = IdentityCrypto.GenerateIdentity();
        ClientIdentity adminId = IdentityCrypto.GenerateIdentity();
        var cfg = new ServerConfig
        {
            WorldId = "sec-world",
            Port = 0,
            AdminIds = new List<string> { adminId.PlayerId.ToString("N") },
        };

        using (var server = new EmbeddedWorldServer(worldDir, cfg))
        {
            // Connect non-admin via non-inproc endpoint so Remote auth gate triggers, and admin via AdminIds allowlist
            uint uSess = 500u;
            uint aSess = 501u;
            server.Host.OnPeerConnected(uSess, "192.0.2.10:12345");
            server.Host.OnPeerConnected(aSess, "192.0.2.11:12346");

            // Use EmbeddedWorldServer queues by connecting local peers and checking IsAdmin / Relay / PlayerState via EmbeddedWorldServer,
            // plus directly testing WorldServerHost with a capturing transport for remote-endpoint peers:
            server.Host.OnPeerDisconnected(uSess, "cleanup");
            server.Host.OnPeerDisconnected(aSess, "cleanup");
        }

        // Dedicated CapturingTransport test for remote endpoints, NetId anti-spoof, NaN drop, and non-leader broadcast block
        var cap = new CapturingTransport();
        var cfg2 = new ServerConfig
        {
            WorldId = "sec-world-2",
            Port = 0,
            AdminIds = new List<string> { adminId.PlayerId.ToString("N") },
        };
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "sec-world-2"), cap, cfg2))
        {
            PlayerRecord pAdmin = host.Database.GetOrCreatePlayer(adminId.PlayerId, "Admin", "");
            pAdmin.SupportKind = SupportAnchorKind.Shore;
            pAdmin.SupportPos = new Vector3(0f, 0f, 0f);
            PlayerRecord pUser = host.Database.GetOrCreatePlayer(nonAdminId.PlayerId, "User", "");
            pUser.SupportKind = SupportAnchorKind.Shore;
            pUser.SupportPos = new Vector3(15f, 0f, 0f);

            host.OnPeerConnected(10u, "203.0.113.10:5000");
            host.OnPeerConnected(11u, "203.0.113.11:5001");

            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            void Auth(uint sid, ClientIdentity cid, string name)
            {
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = cfg2.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                });
                var ack0 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                Assert(ack0 != null && ack0.ChallengeOrAck.Length == 32, "Expected 32-byte server challenge in Mode 0 HelloExtAck");
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg2.WorldId, cid.PublicKey, ack0.ChallengeOrAck);
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg2.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                    CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                });
                SendMsg(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            }

            Auth(10u, adminId, "Admin");
            Auth(11u, nonAdminId, "User");

            SendMsg(10u, new ClientBootstrapReadyMsg { SessionId = 10u, AppliedBaselineTick = 0, SceneLoadOk = true });
            SendMsg(11u, new ClientBootstrapReadyMsg { SessionId = 11u, AppliedBaselineTick = 0, SceneLoadOk = true });

            uint subA = cap.Sent.Last(p => p.SessionId == 10u && p.Msg is CatchUpBarrierMsg).Msg is CatchUpBarrierMsg ca ? ca.SubscriptionId : 1u;
            uint subU = cap.Sent.Last(p => p.SessionId == 11u && p.Msg is CatchUpBarrierMsg).Msg is CatchUpBarrierMsg cu ? cu.SubscriptionId : 2u;
            uint netAdmin = (cap.Sent.First(p => p.SessionId == 10u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg).AssignedNetId;
            uint netUser = (cap.Sent.First(p => p.SessionId == 11u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg).AssignedNetId;

            SendMsg(10u, new CatchUpAckMsg { SubscriptionId = subA, LastSeq = 3 });
            SendMsg(11u, new CatchUpAckMsg { SubscriptionId = subU, LastSeq = 3 });

            // 1. Unauthorized admin command must be refused without pausing server
            cap.Sent.Clear();
            SendMsg(11u, new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.PauseToggle, Payload = Encoding.UTF8.GetBytes("on") });
            var unauthReply = cap.Sent.FirstOrDefault(p => p.SessionId == 11u && p.Msg is WorldAdminEnvelopeMsg).Msg as WorldAdminEnvelopeMsg;
            Assert(unauthReply != null && Encoding.UTF8.GetString(unauthReply.Payload).StartsWith("Unauthorized"), "Expected unauthorized admin rejection");
            Assert(!host.IsPaused, "Unauthorized user must not pause server");

            // 2. Authorized admin command succeeds
            SendMsg(10u, new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.PauseToggle, Payload = Encoding.UTF8.GetBytes("on") });
            Assert(host.IsPaused, "Authorized admin must be able to pause server");
            SendMsg(10u, new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.PauseToggle, Payload = Encoding.UTF8.GetBytes("off") });

            // 3. PlayerStateMsg spoofing NetId or injecting NaN must fail/overwrite
            cap.Sent.Clear();
            SendMsg(11u, new PlayerStateMsg { NetId = 999999u, Frame = CoordFrame.World, Pos = new Vector3(12f, 0f, 0f), Rot = Quaternion.identity });
            var relayedPose = cap.Sent.FirstOrDefault(p => p.SessionId == 10u && p.Msg is PlayerStateMsg).Msg as PlayerStateMsg;
            Assert(relayedPose != null && relayedPose.NetId == netUser, "Server must overwrite spoofed PlayerStateMsg.NetId");

            cap.Sent.Clear();
            SendMsg(11u, new PlayerStateMsg { NetId = netUser, Frame = CoordFrame.World, Pos = new Vector3(float.NaN, 0f, 0f), Rot = Quaternion.identity });
            Assert(!cap.Sent.Any(p => p.Msg is PlayerStateMsg), "Server must drop NaN PlayerStateMsg");

            // 4. Non-leader cannot inject EnvState (rejected at direction gate) or BubbleControlEnvelope (rejected at RelayRouter)
            uint leaderNet = (cap.Sent.FirstOrDefault(p => p.Msg is BubbleAssignMsg).Msg as BubbleAssignMsg)?.LeaderNetId
                             ?? (host.Clusterer.CurrentBubbles.Values.First().LeaderNetId);
            uint nonLeaderSid = leaderNet == netAdmin ? 11u : 10u;
            long prevGateDrops = host.RejectedByDirectionGateCount;
            cap.Sent.Clear();
            SendMsg(nonLeaderSid, new EnvStateMsg());
            Assert(host.RejectedByDirectionGateCount > prevGateDrops && !cap.Sent.Any(p => p.Msg is EnvStateMsg),
                "Non-leader EnvState injection must be dropped at direction gate");

            long prevRouterDrops = host.Router.DroppedInvalidAuthority;
            SendMsg(nonLeaderSid, new BubbleControlEnvelopeMsg { SubType = 1 });
            Assert(host.Router.DroppedInvalidAuthority > prevRouterDrops && !cap.Sent.Any(p => p.Msg is BubbleControlEnvelopeMsg),
                "Non-leader BubbleControlEnvelope injection must be dropped at RelayRouter");

            // 5. TimeSync reply carries IsReply=true and monotonic ClockMs
            cap.Sent.Clear();
            SendMsg(11u, new TimeSyncMsg { IsReply = false, ClientSendTick = 777L });
            var tReply = cap.Sent.FirstOrDefault(p => p.SessionId == 11u && p.Msg is TimeSyncMsg).Msg as TimeSyncMsg;
            Assert(tReply != null && tReply.IsReply && tReply.ClientSendTick == 777L, "TimeSync reply must set IsReply=true");
        }
    }

    private static void TestPersistenceAndClusterHardening(string tempRoot)
    {
        // 1. WAL empty journal preserves LastOperationId from checkpoint
        string walDir = Path.Combine(tempRoot, "wal-seed");
        using (var wal = new WalJournal(walDir, 64 * 1024))
        {
            wal.OpenAndScan(500UL, out _);
            Assert(wal.LastOperationId == 500UL, "Expected OpenAndScan to seed LastOperationId from checkpoint");
            ulong next = wal.Append(new WalRecord { OpKind = 1, PlayerId = Guid.NewGuid(), ClientRequestGuid = Guid.NewGuid(), UtcMs = 100L });
            Assert(next == 501UL, "Expected next WAL OperationId == 501, got " + next);
        }

        // 2. CheckpointWriter losslessly persists and verifies Sidecars across reload
        string cpDir = Path.Combine(tempRoot, "cp-sidecars");
        byte[] customSidecar = { 0x10, 0x20, 0x30, 0x40 };
        using (var cp = new CheckpointWriter(cpDir))
        {
            cp.AcquireWorldLock();
            cp.EnsureTemplate();
            var db = WorldDatabase.CreateDefault("sidecar-world");
            db.Sidecars["Custom.Mod/Key:1"] = customSidecar;
            cp.WriteCheckpoint(db, Array.Empty<OperationReceiptRecord>());
        }
        using (var cp2 = new CheckpointWriter(cpDir))
        {
            Assert(cp2.TryLoadLatestValid(out WorldDatabase loaded, out _, out GenerationManifest man), "Expected sidecar checkpoint reload to succeed");
            Assert(!string.IsNullOrEmpty(man.SidecarsSha256) &&
                   loaded.Sidecars.TryGetValue("Custom.Mod/Key:1", out byte[] restored) &&
                   restored.SequenceEqual(customSidecar),
                "Expected Sidecars dictionary to survive checkpoint reload");
        }

        // 3. HandoverCoordinator retries commit timeout without releasing authority
        var hc = new HandoverCoordinator();
        Guid vId = Guid.NewGuid();
        var freeze = hc.BeginHandover(7, vId, 1, 2, 10u, 11u, 1000L);
        hc.OnSnapshotReceived(10u, new VesselHandoverSnapshotMsg { HandoverId = freeze.HandoverId, NewEpoch = 2, BoatIndex = 7 }, 1100L, out _, out _);
        Assert(hc.ActiveCount == 1, "Expected 1 active handover after SnapshotForwarded");
        var offerRetry = hc.PollTimeouts(5000L, 1500, null).Single();
        Assert(hc.ActiveCount == 1 && offerRetry.Value.HandoverId == freeze.HandoverId,
            "Expected SnapshotForwarded commit timeout to retry the same transfer");

        var rebasedOffer = hc.PollTimeouts(8500L, 1500, null).Single().Value;
        Assert(hc.ActiveCount == 1 && rebasedOffer.HandoverId != freeze.HandoverId &&
            rebasedOffer.BoatIndex == freeze.BoatIndices[0] &&
            !hc.OnCommitReceived(11u, new VesselHandoverCommitMsg
            { BoatIndex = rebasedOffer.BoatIndex, NewEpoch = freeze.NewEpoch, HandoverId = freeze.HandoverId }, out _),
            "stalled transfer did not rebase or a retired offer accepted a late commit");

        // 4. BubbleClusterer min-node Prewarm check: player at x=4500 in large bubble reaches foreign ship at x=6500 even if centroid is at x=0
        var clusterer = new BubbleClusterer();
        var res = clusterer.Step(1000L,
            new[]
            {
                new ClusterPlayerInput { NetId = 2, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
                new ClusterPlayerInput { NetId = 3, RealPos = new Vector3(4500f, 0f, 0f), AboardBoatIndex = 2 },
            },
            new[]
            {
                new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
                new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(4500f, 0f, 0f) },
                new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 3, RealPos = new Vector3(6500f, 0f, 0f) },
            },
            new[]
            {
                new HardDependencyEdge { Kind = HardDependencyKind.TowOrMooring, BoatIndexA = 1, BoatIndexB = 2 },
            });
        Assert(res.Bubbles.Count == 1 && res.Bubbles[0].PrewarmBoatIndices.Contains(3),
            "Expected Prewarm ring to measure min distance to bubble nodes rather than centroid alone");

        // 5. ServerDiceEngine turn enforcement + split-pot remainder conservation
        var dbDice = WorldDatabase.CreateDefault("dice-world");
        Guid dp1 = Guid.NewGuid(), dp2 = Guid.NewGuid(), dp3 = Guid.NewGuid();
        dbDice.GetOrCreatePlayer(dp1, "D1", "").Currencies[0] = 100;
        dbDice.GetOrCreatePlayer(dp2, "D2", "").Currencies[0] = 100;
        using (var wDice = new WalJournal(Path.Combine(tempRoot, "dice-wal")))
        {
            wDice.OpenAndScan(0UL, out _);
            var econ = new EconomyEngine(dbDice, wDice, new ReceiptCache());
            var dice = new ServerDiceEngine(econ, seed: 42);
            Assert(dice.HandleRequest(dp1, 2, "D1", 1, new DiceRequestMsg { BoatIndex = 1, Action = DiceAction.Place }, 99, out uint firstId)
                && firstId == 1, "Place allocates the first table");
            Assert(dice.HandleRequest(dp1, 2, "D1", 1, new DiceRequestMsg { TableId = firstId, BoatIndex = 1, Action = DiceAction.Join }, 100), "Seat owner before checking turn rules");
            Assert(!dice.HandleRequest(dp3, 9, "Outsider", 1, new DiceRequestMsg { TableId = 1, BoatIndex = 1, Action = DiceAction.SetStake, Stake = 50 }, 101),
                "Non-seated outsider must not mutate dice table");
            Assert(!dice.HandleRequest(dp2, 3, "D2", 1, new DiceRequestMsg { TableId = 1, BoatIndex = 1, Action = DiceAction.Roll }, 102),
                "Out-of-turn player must not roll");
        }
    }

    private static void TestCycle2Hardening(string tempRoot)
    {
        // 1. Replay/empty-challenge rejection, legacy Hello drop, BeltState NetId anti-spoofing, and oversized Unreliable auto-upgrade
        string worldDir = Path.Combine(tempRoot, "c2-live");
        var cfg = new ServerConfig { WorldId = "c2-world", Port = 0, CheckpointIntervalSeconds = 120 };
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "UDP bind failed");
            int port = transport.BoundPort;
            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var badClient = new TestUdpClient())
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            {
                // Pre-create positions in same bubble
                host.Database.GetOrCreatePlayer(c1.Identity.PlayerId, "A", "").SupportPos = new Vector3(10f, 0f, 10f);
                host.Database.GetOrCreatePlayer(c2.Identity.PlayerId, "B", "").SupportPos = new Vector3(25f, 0f, 10f);

                // Bad client attempts direct Mode 1 without Mode 0 challenge -> rejected & disconnected
                badClient.Connect(port, cfg.WorldId, "Attacker");
                c1.Connect(port, cfg.WorldId, "A");
                c2.Connect(port, cfg.WorldId, "B");
                PumpUntil(() => badClient.Peer != null && badClient.Peer.ConnectionState == ConnectionState.Connected &&
                                c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected &&
                                c2.Peer != null && c2.Peer.ConnectionState == ConnectionState.Connected,
                          5000, host, badClient, c1, c2);

                byte[] staleHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, badClient.Identity.PublicKey, Array.Empty<byte>());
                badClient.Send(new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = "Attacker",
                    IdentityPubKey = badClient.Identity.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(badClient.Identity.PrivateKey, staleHash),
                });
                PumpUntil(() => badClient.WasDisconnected || badClient.LastRejectReason != RejectReason.None, 5000, host, badClient, c1, c2);
                Assert(badClient.AssignedNetId == 0u, "Mode 1 without Mode 0 challenge must fail");

                c1.SendHello(cfg.WorldId, "A", host.Checkpoints.TemplateSha256);
                c2.SendHello(cfg.WorldId, "B", host.Checkpoints.TemplateSha256);
                PumpUntil(() => c1.BootstrapEnds == 1 && c2.BootstrapEnds == 1, 5000, host, c1, c2, c2);

                c1.Send(new ClientBootstrapReadyMsg { SessionId = 1, AppliedBaselineTick = c1.BaselineTick, SceneLoadOk = true });
                c2.Send(new ClientBootstrapReadyMsg { SessionId = 2, AppliedBaselineTick = c2.BaselineTick, SceneLoadOk = true });
                PumpUntil(() => c1.SpawnGrants == 1 && c2.SpawnGrants == 1, 5000, host, c1, c2, c2);

                c1.Send(new CatchUpAckMsg { SubscriptionId = c1.SubscriptionId, LastSeq = c1.MaxBarrierSeq });
                c2.Send(new CatchUpAckMsg { SubscriptionId = c2.SubscriptionId, LastSeq = c2.MaxBarrierSeq });
                PumpUntil(() => host.PlayingCount == 2, 5000, host, c1, c2, c2);

                // BeltState spoofed NetId must be stamped with true sender NetId
                c1.Send(new BeltStateMsg { NetId = 999999u, Prefabs = new[] { 11, 22, 0, 0, 0 }, Lit = 1 }, DeliveryMethod.Unreliable);
                PumpUntil(() => c2.ReceivedBelts.Count >= 1, 5000, host, c1, c2, c2);
                Assert(c2.ReceivedBelts[0].NetId == c1.AssignedNetId && c2.ReceivedBelts[0].Prefabs[0] == 11,
                    "Server must rewrite spoofed BeltStateMsg.NetId");

                // Oversized Unreliable relay (> MTU) from client and direct from LiteNetLibWorldTransport must auto-upgrade cleanly
                TestUdpClient leader = c1.AssignedNetId == c1.LeaderNetId ? c1 : c2;
                TestUdpClient member = ReferenceEquals(leader, c1) ? c2 : c1;
                float[] bigPhases = new float[112];
                for (int i = 0; i < bigPhases.Length; i++) bigPhases[i] = (i * 0.5f) % 6.28f;
                var leaderBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.LeaderNetId == leader.AssignedNetId);
                leader.Send(new WavePhasesMsg
                {
                    SourceBubble = leaderBubble.BubbleId, SourceEpoch = leaderBubble.BubbleEpoch, SourceLeader = leader.AssignedNetId,
                    BaseId = 1u, ServerTick = host.CurrentLogicMsExternal(), OceanTime = 50f, Rate = 1f, ActiveMask = 7, WavesInertia = 10f,
                    Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, 0f, 0f }, Weights = new float[] { 0.5f, 1.5f, 0.5f },
                    Sets = new[] { bigPhases, (float[])bigPhases.Clone(), (float[])bigPhases.Clone() },
                }, DeliveryMethod.Unreliable);
                PumpUntil(() => member.ReceivedAll.Any(m => m is RelayStampedEnvelopeMsg e && e.InnerMsgType == MsgType.WavePhases),
                    5000, host, c1, c2, c2);

                byte[] bigPayload = new byte[4096];
                for (int i = 0; i < bigPayload.Length; i++) bigPayload[i] = (byte)(i & 0x7F);

                member.ReceivedTypes.Clear();
                uint srvSess = 0u;
                for (uint candSess = 1u; candSess <= 4u; candSess++)
                {
                    if (candSess == 1u) continue; // session 1 was badClient
                    transport.SendToPeer(candSess, PeerExt.InteractiveChannel, DeliveryMethod.Unreliable, new BubbleControlEnvelopeMsg { SubType = 10, Payload = bigPayload });
                    srvSess = candSess;
                }
                Assert(srvSess != 0u, "server oversized unreliable probe sent");
                PumpUntil(() => c1.ReceivedTypes.Contains(MsgType.BubbleControlEnvelope) || member.ReceivedTypes.Contains(MsgType.BubbleControlEnvelope),
                          5000, host, c1, c2, c2);
                using var observed = JsonDocument.Parse(host.ExecuteAdminCommand("status --json"));
                var stats = observed.RootElement.GetProperty("serverPerformance");
                var counters = Enumerable.Range(0, 256).Select(i => transport.GetTraffic((MsgType)i)).ToArray();
                Assert(counters.Sum(t => t.SentBytes) > 0 && counters.Sum(t => t.ReceivedBytes) > 0 &&
                    stats.GetProperty("appSentBytes").GetInt64() == counters.Sum(t => t.SentBytes) &&
                    stats.GetProperty("appReceivedBytes").GetInt64() == counters.Sum(t => t.ReceivedBytes) &&
                    stats.GetProperty("appSentPackets").GetInt64() == counters.Sum(t => t.SentPackets) &&
                    stats.GetProperty("appReceivedPackets").GetInt64() == counters.Sum(t => t.ReceivedPackets),
                    "loopback telemetry must account for each application frame exactly once");

                // Wire totals cover what really goes through the socket: protocol headers, encryption and resends.
                Assert(stats.GetProperty("netSentBytes").GetInt64() > counters.Sum(t => t.SentBytes) &&
                    stats.GetProperty("netReceivedBytes").GetInt64() > counters.Sum(t => t.ReceivedBytes) &&
                    stats.GetProperty("netSentPackets").GetInt64() > 0 &&
                    stats.GetProperty("netReceivedPackets").GetInt64() > 0 &&
                    stats.GetProperty("netResentPackets").GetInt64() >= 0,
                    "wire telemetry must report socket totals above the application bytes");
            }
        }

        // 2. WAL PlayerCreate crash recovery before any post-join checkpoint
        string crashDir = Path.Combine(tempRoot, "c2-wal-player");
        ClientIdentity newPlayer = IdentityCrypto.GenerateIdentity();
        uint boughtItemId = 0u;
        var capCrash = new CapturingTransport();
        var hostCrash = new WorldServerHost(crashDir, capCrash, new ServerConfig { WorldId = "walp-world", Port = 0 });
        try
        {
            hostCrash.OnPeerConnected(1u, "198.51.100.5:4000");
            void Deliver(INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] bytes = w.CopyData();
                hostCrash.OnPacketReceived(1u, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(bytes, 0, bytes.Length));
            }
            Deliver(new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = "walp-world", PlayerName = "BrandNew", IdentityPubKey = newPlayer.PublicKey });
            var a0 = capCrash.Sent.Last(p => p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] h1 = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, "walp-world", newPlayer.PublicKey, a0.ChallengeOrAck);
            Deliver(new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 1, WorldId = "walp-world", PlayerName = "BrandNew", IdentityPubKey = newPlayer.PublicKey, AuthSignature = IdentityCrypto.Sign(newPlayer.PrivateKey, h1) });
            OperationReceiptMsg buyRcpt = hostCrash.Economy.BuyShopItem(newPlayer.PlayerId, Guid.NewGuid(), 1, "chandlery", 0, 5000, out boughtItemId);
            Assert(buyRcpt.Status == (byte)OperationReceiptStatus.Applied && boughtItemId > 0, "Expected shop buy by brand-new player to succeed");
        }
        finally
        {
            hostCrash.SimulateCrashDispose();
        }
        using (var hostReplayed = new WorldServerHost(crashDir, new NullTransport(), new ServerConfig { WorldId = "walp-world", Port = 0 }))
        {
            Assert(hostReplayed.Database.Players.TryGetValue(newPlayer.PlayerId, out PlayerRecord restoredPlayer),
                "Brand-new PlayerRecord must survive uncheckpointed crash via PlayerCreate WAL");
            Assert(restoredPlayer.Currencies[0] < 500 && hostReplayed.Database.Items.ContainsKey(boughtItemId),
                "Expected balance deduction and purchased item to survive WAL replay on new player");
        }

        // 3. ServerDiceEngine Round-3 3rd-roll settlement + owner Start check
        var dbDice = WorldDatabase.CreateDefault("dice-r3");
        Guid dp1 = Guid.NewGuid(), dp2 = Guid.NewGuid();
        dbDice.GetOrCreatePlayer(dp1, "Owner", "").Currencies[0] = 200;
        dbDice.GetOrCreatePlayer(dp2, "Guest", "").Currencies[0] = 200;
        using (var wDice = new WalJournal(Path.Combine(tempRoot, "dice-r3-wal")))
        {
            wDice.OpenAndScan(0UL, out _);
            var econ = new EconomyEngine(dbDice, wDice, new ReceiptCache());
            var dice = new ServerDiceEngine(econ, seed: 7);
            Assert(dice.HandleRequest(dp1, 2, "Owner", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Place }, 10), "place");
            Assert(dice.HandleRequest(dp1, 2, "Owner", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Join }, 11), "j1");
            Assert(dice.HandleRequest(dp2, 3, "Guest", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Join }, 12), "j2");
            Assert(dice.HandleRequest(dp1, 2, "Owner", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.SetStake, Stake = 25, Mask = 0 }, 13), "stake");
            Assert(!dice.HandleRequest(dp2, 3, "Guest", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Start }, 14), "Non-owner must not start");
            Assert(!dice.HandleRequest(dp1, 2, "Owner", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Start }, 15), "Staked Start requires non-owner Ready");
            Assert(dice.HandleRequest(dp2, 3, "Guest", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Ready, Flag = true }, 16), "ready");
            Assert(dice.HandleRequest(dp1, 2, "Owner", 1, new DiceRequestMsg { TableId = 9, BoatIndex = 1, Action = DiceAction.Start }, 17), "start");

            long t = 100;
            for (int step = 0; step < 30; step++)
            {
                DiceStateMsg st = dice.BuildStateForViewer(9, dp1);
                if ((DicePhase)st.Phase == DicePhase.Completed) break;
                int seat = st.Seat;
                Guid actor = seat == 0 ? dp1 : dp2;
                uint actorNet = seat == 0 ? 2u : 3u;
                string actorName = seat == 0 ? "Owner" : "Guest";
                if ((DicePhase)st.Phase == DicePhase.AwaitRoll)
                    dice.HandleRequest(actor, actorNet, actorName, 1, new DiceRequestMsg { TableId = 9, Action = DiceAction.Roll }, t += 2000);
                else if ((DicePhase)st.Phase == DicePhase.Selecting)
                    dice.HandleRequest(actor, actorNet, actorName, 1, new DiceRequestMsg { TableId = 9, Action = DiceAction.Roll }, t += 2000);
            }
            DiceStateMsg endState = dice.BuildStateForViewer(9, dp1);
            Assert((DicePhase)endState.Phase == DicePhase.Completed, "Expected Dice game to complete after Round 3 rerolls");
            int sumAfter = dbDice.Players[dp1].Currencies[0] + dbDice.Players[dp2].Currencies[0];
            Assert(sumAfter == 400, "Round-3 roll completion must settle stakes (expected sum 400, got " + sumAfter + ")");
            Assert(dice.HandlePlayerDisconnected(dp2, ++t, out var refunds).Count == 1 && refunds.Count == 0,
                "Completed table updates one seat without refunding settled stakes");
            Assert(dice.HandlePlayerDisconnected(dp2, ++t).Count == 0, "Disconnect is idempotent");
            Assert(dice.HandleRequest(dp1, 2, "Owner", 1, new DiceRequestMsg { TableId = 9, Action = DiceAction.Rematch }, ++t)
                && dice.BuildStateForViewer(9, dp1).Players.Length == 1, "Rematch excludes the disconnected guest");
            dice.HandlePlayerDisconnected(dp1, ++t);
            Assert(dice.AdvanceTables(t, t + 500) == null, "Keep idle table during owner reconnect");
            var expired = dice.AdvanceTables(t, t + 120000);
            Assert(expired != null && expired.Count == 1 && expired[0].Removed && dice.GetBubbleTableIds(1).Length == 0,
                "Reclaim abandoned table after owner reconnect grace");
        }

        // 4. BubbleClusterer >2000m jump preserves 10s SplitHoldMs hysteresis
        var farJumpCluster = new BubbleClusterer();
        Guid jp1 = Guid.NewGuid(), jp2 = Guid.NewGuid();
        var fjPlayers = new[]
        {
            new ClusterPlayerInput { NetId = 2, PlayerId = jp1, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 1 },
            new ClusterPlayerInput { NetId = 3, PlayerId = jp2, RealPos = new Vector3(200f, 0f, 0f), AboardBoatIndex = 2 },
        };
        var fjVessels = new[]
        {
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 1, RealPos = new Vector3(0f, 0f, 0f) },
            new ClusterVesselInput { VesselId = Guid.NewGuid(), BoatIndex = 2, RealPos = new Vector3(200f, 0f, 0f) },
        };
        Assert(farJumpCluster.Step(0L, fjPlayers, fjVessels).Bubbles.Count == 1, "Expected initial merge");
        fjPlayers[1] = new ClusterPlayerInput { NetId = 3, PlayerId = jp2, RealPos = new Vector3(3000f, 0f, 0f), AboardBoatIndex = 2 };
        fjVessels[1] = new ClusterVesselInput { VesselId = fjVessels[1].VesselId, BoatIndex = 2, RealPos = new Vector3(3000f, 0f, 0f) };
        Assert(farJumpCluster.Step(4000L, fjPlayers, fjVessels).Bubbles.Count == 1, ">2000m separation must hold before 10s SplitHoldMs");
        Assert(farJumpCluster.Step(15000L, fjPlayers, fjVessels).Bubbles.Count == 2, ">2000m separation must split after 10s SplitHoldMs");

        // 5. HandoverCoordinator NewLeader disconnect mid-SnapshotForwarded re-targets replacement leader
        var hc2 = new HandoverCoordinator();
        var dbH = WorldDatabase.CreateDefault("hc-db");
        VesselRecord vrH = dbH.AddStarterVessel(0, new Vector3(10f, 0f, 10f));
        var freeze2 = hc2.BeginHandover(vrH.BoatIndex, vrH.VesselId, 1, 2, 10u, 11u, 1000L);
        Assert(hc2.OnSnapshotReceived(10u, new VesselHandoverSnapshotMsg { HandoverId = freeze2.HandoverId, NewEpoch = 2, BoatIndex = vrH.BoatIndex }, 1100L, out _, out _),
            "Expected SnapshotReceived in FreezeSent");
        Assert(!hc2.OnSnapshotReceived(10u, new VesselHandoverSnapshotMsg { HandoverId = freeze2.HandoverId, NewEpoch = 2, BoatIndex = vrH.BoatIndex }, 1150L, out _, out _),
            "Duplicate SnapshotReceived after FreezeSent must be ignored");
        var repSnaps = hc2.HandleLeaderDisconnected(11u, 1200L, dbH,
            _ => new ActiveBubble { BubbleId = 3u, BubbleEpoch = 5u, LeaderNetId = 12u });
        Assert(repSnaps.Count == 1 && repSnaps[0].Key == 12u && repSnaps[0].Value.NewEpoch == 5u,
            "Replacement leader must receive a snapshot for the current assignment epoch");
        Assert(hc2.OnCommitReceived(12u, new VesselHandoverCommitMsg
        {
            HandoverId = freeze2.HandoverId, BoatIndex = vrH.BoatIndex, NewEpoch = 5u
        }, out PendingHandover recovered) && recovered.NewBubbleId == 3u,
            "Commit must use the replacement bubble and epoch");
    }

    private static void TestCycle3Integration(string tempRoot)
    {
        // 1. StreamingTemplate respects CatchUpMaxLoadSeconds (90s) rather than 30s handshake timeout
        string streamDir = Path.Combine(tempRoot, "c3-stream-deadline");
        Directory.CreateDirectory(streamDir);
        byte[] tmplBytes = new byte[4096];
        new System.Random(7).NextBytes(tmplBytes);
        File.WriteAllBytes(Path.Combine(streamDir, "template.save"), tmplBytes);

        var streamCfg = new ServerConfig
        {
            WorldId = "c3-stream-world",
            Port = 0,
            TemplateChunkBytes = 1024,
            CatchUpMaxLoadSeconds = 90,
            CheckpointIntervalSeconds = 120,
        };
        var capStream = new CapturingTransport();
        using (var host = new WorldServerHost(streamDir, capStream, streamCfg))
        {
            void SendStreamMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            ClientIdentity streamId = IdentityCrypto.GenerateIdentity();
            host.Tick(1000L);
            host.OnPeerConnected(10u, "203.0.113.20:5000");
            SendStreamMsg(10u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = streamCfg.WorldId,
                PlayerName = "SlowLink",
                IdentityPubKey = streamId.PublicKey,
            });
            var ack0 = capStream.Sent.Last(p => p.SessionId == 10u && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] sigHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, streamCfg.WorldId, streamId.PublicKey, ack0.ChallengeOrAck);
            SendStreamMsg(10u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = streamCfg.WorldId,
                PlayerName = "SlowLink",
                IdentityPubKey = streamId.PublicKey,
                AuthSignature = IdentityCrypto.Sign(streamId.PrivateKey, sigHash),
                CachedTemplateSha256 = "",
            });

            host.Tick(10000L);
            SendStreamMsg(10u, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = 0 });
            host.Tick(10000L);
            Assert(capStream.Sent.Any(p => p.SessionId == 10u && p.Msg is TemplateEndMsg), "Expected TemplateEndMsg after streaming chunks");
            Assert(!capStream.Sent.Any(p => p.SessionId == 10u && p.Msg is JoinBootstrapBeginMsg), "Bootstrap must wait for ResumeChunkIndex=-1");

            // At t=45_000 (44s since connect, 35s since template chunk progress), StreamingTemplate must stay alive (< 90s CatchUpMaxLoadSeconds)
            host.Tick(45000L);
            Assert(host.ConnectedPeerCount == 1, "StreamingTemplate session must not be killed by 30s handshake deadline");

            // At t=110_000 (100s since template activity > 90s CatchUpMaxLoadSeconds), session must time out
            host.Tick(110000L);
            Assert(host.ConnectedPeerCount == 0, "Stalled StreamingTemplate session must time out past CatchUpMaxLoadSeconds");
        }

        // 2 & 3. Empty VesselId in SettledItemPoseDto preserves simulated VesselDeck item & Prewarm attaches EnvState/WavePhases
        string bubbleDir = Path.Combine(tempRoot, "c3-bubble-prewarm");
        var bubbleCfg = new ServerConfig { WorldId = "c3-bubble-world", Port = 0, CheckpointIntervalSeconds = 120 };
        var cap = new CapturingTransport();
        using (var host = new WorldServerHost(bubbleDir, cap, bubbleCfg))
        {
            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            ClientIdentity leaderId = IdentityCrypto.GenerateIdentity();
            PlayerRecord lp = host.Database.GetOrCreatePlayer(leaderId.PlayerId, "Skipper", "");
            VesselRecord homeVessel = host.Database.AddStarterVessel(101, new Vector3(1000f, 0f, -2000f));
            lp.SupportKind = SupportAnchorKind.Vessel;
            lp.SupportVesselId = homeVessel.VesselId;
            lp.SupportBoatIndex = homeVessel.BoatIndex;
            lp.SupportPos = Vector3.zero;

            // Remote vessels start out of range so initial join Prewarm isn't emitted before EnvState/WavePhases arrive
            VesselRecord approachVessel = host.Database.AddStarterVessel(202, new Vector3(8000f, 0f, -2000f));
            VesselRecord remoteActiveVessel = host.Database.AddStarterVessel(203, new Vector3(8000f, 0f, -2000f));

            uint deckItemId = host.Database.AllocateItemId();
            host.Database.Items[deckItemId] = new ItemRecord
            {
                ItemId = deckItemId,
                PrefabIndex = 55,
                Placement = ItemPlacementKind.VesselDeck,
                VesselId = homeVessel.VesselId,
                LocalPos = new Vector3(1f, 2f, 3f),
                LocalRot = Quaternion.identity,
                Nailed = true,
                ItemRevision = 1u,
                Health = 1f,
                Amount = 1f,
            };

            host.Tick(1000L);
            host.OnPeerConnected(20u, "203.0.113.21:5000");
            SendMsg(20u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = bubbleCfg.WorldId,
                PlayerName = "Skipper",
                IdentityPubKey = leaderId.PublicKey,
            });
            var ack0 = cap.Sent.Last(p => p.SessionId == 20u && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] h = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, bubbleCfg.WorldId, leaderId.PublicKey, ack0.ChallengeOrAck);
            SendMsg(20u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = bubbleCfg.WorldId,
                PlayerName = "Skipper",
                IdentityPubKey = leaderId.PublicKey,
                AuthSignature = IdentityCrypto.Sign(leaderId.PrivateKey, h),
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            });
            SendMsg(20u, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            SendMsg(20u, new ClientBootstrapReadyMsg { SessionId = 20u, AppliedBaselineTick = 0, SceneLoadOk = true });

            var barrier = cap.Sent.Last(p => p.SessionId == 20u && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
            Assert(barrier != null, "Expected CatchUpBarrier");
            SendMsg(20u, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            Assert(host.PlayingCount == 1, "Leader should now be Playing");
            var assignMsg = cap.Sent.Last(p => p.SessionId == 20u && p.Msg is BubbleAssignMsg).Msg as BubbleAssignMsg;
            Assert(assignMsg != null && assignMsg.SimulatedBoatIndices.Contains(homeVessel.BoatIndex), "Expected latest BubbleAssign containing homeVessel");

            // Check empty VesselId on SettledItemPoseDto preserves VesselDeck + VesselId
            SendMsg(20u, new BubbleCheckpointMsg
            {
                BubbleId = assignMsg.BubbleId,
                BubbleEpoch = assignMsg.BubbleEpoch,
                Tick = host.Database.ServerTick + 5,
                Vessels = new[]
                {
                    new VesselCheckpointDto
                    {
                        VesselId = homeVessel.VesselId,
                        BoatIndex = homeVessel.BoatIndex,
                        Generation = homeVessel.Generation,
                        RealPos = homeVessel.RealPos,
                        Rot = Quaternion.identity,
                    },
                },
                SettledItems = new[]
                {
                    new SettledItemPoseDto
                    {
                        ItemId = deckItemId,
                        VesselId = Guid.Empty,
                        LocalPos = new Vector3(2f, 3f, 4f),
                        LocalRot = Quaternion.identity,
                        Nailed = true,
                        ItemRevision = 2u,
                        Health = 0.9f,
                        Amount = 1f,
                    },
                },
            });
            ItemRecord afterEmpty = host.Database.Items[deckItemId];
            Assert(afterEmpty.Placement == ItemPlacementKind.VesselDeck && afterEmpty.VesselId == homeVessel.VesselId,
                "SettledItemPoseDto with Guid.Empty must not demote existing simulated VesselDeck item to WorldShore");
            Assert(Math.Abs(afterEmpty.LocalPos.x - 2f) < 0.01f && afterEmpty.ItemRevision == 2u,
                "Expected LocalPos and ItemRevision to update while preserving VesselId");

            SendMsg(20u, new BubbleCheckpointMsg
            {
                BubbleId = assignMsg.BubbleId,
                BubbleEpoch = assignMsg.BubbleEpoch,
                Tick = host.Database.ServerTick + 6,
                Vessels = new[]
                {
                    new VesselCheckpointDto
                    {
                        VesselId = homeVessel.VesselId,
                        BoatIndex = homeVessel.BoatIndex,
                        Generation = homeVessel.Generation,
                        RealPos = homeVessel.RealPos,
                        Rot = Quaternion.identity,
                    },
                },
                SettledItems = new[]
                {
                    new SettledItemPoseDto
                    {
                        ItemId = deckItemId,
                        VesselId = homeVessel.VesselId,
                        LocalPos = new Vector3(5f, 6f, 7f),
                        LocalRot = Quaternion.identity,
                        Nailed = true,
                        ItemRevision = 3u,
                        Health = 0.8f,
                        Amount = 1f,
                    },
                },
            });
            Assert(host.Database.Items[deckItemId].ItemRevision == 3u && Math.Abs(host.Database.Items[deckItemId].LocalPos.z - 7f) < 0.01f,
                "Explicit valid VesselId must also update VesselDeck item");

            // Send EnvStateMsg + WavePhasesMsg as bubble leader 20u (distinct values), then move uncrewed approachVessel into Prewarm ring (1600m away)
            var s20 = host.Sessions.ById[20u];
            SendMsg(20u, new EnvStateMsg
            {
                Tick = host.CurrentLogicMsExternal(),
                Wind = new Vector3(1f, 0f, 2f),
                WindRot = Quaternion.identity,
                WavesRot = Quaternion.identity,
                GlobalTime = 10f,
                LocalTime = 10f,
                Timescale = 1f,
                HasCrest = true,
                CrestOceanTime = 55.0f,
                CrestCurrentMult = 0.4f,
                CrestWavesUp = 1,
                CrestTargetInertiaAngle = 15f,
                CrestWindWavesWeight = 0.5f,
                HostTimeScale = 1f,
                CrestDistanceToLand = 250f,
                CrestSourceBubble = s20.Routing.BubbleId,
                CrestSourceEpoch = s20.Routing.BubbleEpoch,
                CrestSourceLeader = s20.NetId,
                CrestBaseId = 1u,
                CrestActiveMask = 7,
            });
            SendMsg(20u, new WavePhasesMsg
            {
                SourceBubble = s20.Routing.BubbleId, SourceEpoch = s20.Routing.BubbleEpoch, SourceLeader = s20.NetId,
                BaseId = 1u, ServerTick = host.CurrentLogicMsExternal(), OceanTime = 55.0f, Rate = 1f, ActiveMask = 7, WavesInertia = 10f,
                Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, 0f, 0f }, Weights = new float[] { 0.5f, 0.5f, 0.5f },
                Sets = new[] { new[] { 9.0f }, new[] { 1.0f }, new[] { 2.0f } },
            });

            cap.Sent.Clear();
            approachVessel.RealPos = new Vector3(2600f, 0f, -2000f);
            host.Tick(20000L);

            var prewarmUncrewed = cap.Sent.LastOrDefault(p => p.SessionId == 20u && p.Msg is BubblePrewarmMsg).Msg as BubblePrewarmMsg;
            Assert(prewarmUncrewed != null && prewarmUncrewed.IncomingVessels.Length == 1 && prewarmUncrewed.IncomingVessels[0].BoatIndex == approachVessel.BoatIndex,
                "Expected BubblePrewarmMsg for approaching uncrewed vessel");
            Assert(prewarmUncrewed.TargetLeaderNetId == 0u &&
                   prewarmUncrewed.Cycle.CurrentTime < 0f &&
                   prewarmUncrewed.PhasesWindAndInertia.Length == 0,
                "Uncrewed approaching vessel (AssignedBubbleId == 0) must emit TargetLeaderNetId=0, CurrentTime < 0, and empty Phases");

            // Connect & authenticate peer 21u seated aboard remoteActiveVessel (separate Bubble 2)
            ClientIdentity remoteLeaderId = IdentityCrypto.GenerateIdentity();
            PlayerRecord rp = host.Database.GetOrCreatePlayer(remoteLeaderId.PlayerId, "RemoteSkipper", "");
            rp.SupportKind = SupportAnchorKind.Vessel;
            rp.SupportVesselId = remoteActiveVessel.VesselId;
            rp.SupportBoatIndex = remoteActiveVessel.BoatIndex;
            rp.SupportPos = Vector3.zero;

            host.OnPeerConnected(21u, "203.0.113.22:5000");
            SendMsg(21u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = bubbleCfg.WorldId,
                PlayerName = "RemoteSkipper",
                IdentityPubKey = remoteLeaderId.PublicKey,
            });
            var ack21_0 = cap.Sent.Last(p => p.SessionId == 21u && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] h21 = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, bubbleCfg.WorldId, remoteLeaderId.PublicKey, ack21_0.ChallengeOrAck);
            SendMsg(21u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = bubbleCfg.WorldId,
                PlayerName = "RemoteSkipper",
                IdentityPubKey = remoteLeaderId.PublicKey,
                AuthSignature = IdentityCrypto.Sign(remoteLeaderId.PrivateKey, h21),
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            });
            var ack21_1 = cap.Sent.Last(p => p.SessionId == 21u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
            Assert(ack21_1 != null && ack21_1.AssignedNetId != 0u, "RemoteSkipper should receive AssignedNetId");
            uint peer21NetId = ack21_1.AssignedNetId;
            SendMsg(21u, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            SendMsg(21u, new ClientBootstrapReadyMsg { SessionId = 21u, AppliedBaselineTick = 0, SceneLoadOk = true });
            var barrier21 = cap.Sent.Last(p => p.SessionId == 21u && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
            Assert(barrier21 != null, "Expected CatchUpBarrier for peer 21u");
            SendMsg(21u, new CatchUpAckMsg { SubscriptionId = barrier21.SubscriptionId, LastSeq = barrier21.Seq });
            Assert(host.PlayingCount == 2 && host.Clusterer.CurrentBubbles.Count == 2,
                "Expected 2 Playing peers in 2 separate bubbles");

            var s21 = host.Sessions.ById[21u];
            SendMsg(21u, new EnvStateMsg
            {
                Tick = host.CurrentLogicMsExternal(),
                Wind = new Vector3(1f, 0f, 2f),
                WindRot = Quaternion.identity,
                WavesRot = Quaternion.identity,
                GlobalTime = 10f,
                LocalTime = 10f,
                Timescale = 1f,
                HasCrest = true,
                CrestOceanTime = 123.5f,
                CrestCurrentMult = 0.4f,
                CrestWavesUp = 1,
                CrestTargetInertiaAngle = 15f,
                CrestWindWavesWeight = 0.75f,
                HostTimeScale = 1f,
                CrestDistanceToLand = 420f,
                CrestSourceBubble = s21.Routing.BubbleId,
                CrestSourceEpoch = s21.Routing.BubbleEpoch,
                CrestSourceLeader = s21.NetId,
                CrestBaseId = 1u,
                CrestActiveMask = 7,
            });
            SendMsg(21u, new WavePhasesMsg
            {
                SourceBubble = s21.Routing.BubbleId, SourceEpoch = s21.Routing.BubbleEpoch, SourceLeader = s21.NetId,
                BaseId = 1u, ServerTick = host.CurrentLogicMsExternal(), OceanTime = 123.5f, Rate = 1f, ActiveMask = 7, WavesInertia = 10f,
                Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, 0f, 0f }, Weights = new float[] { 0.75f, 0.5f, 0.5f },
                Sets = new[] { new[] { 0.25f }, new[] { 0.5f }, new[] { 1.25f } },
            });

            cap.Sent.Clear();
            remoteActiveVessel.RealPos = new Vector3(2600f, 0f, -2000f);
            SendMsg(21u, new PlayerStateMsg
            {
                Frame = CoordFrame.Boat,
                BoatIndex = remoteActiveVessel.BoatIndex,
                Pos = Vector3.zero,
                Rot = Quaternion.identity,
                Vel = Vector3.zero,
            });
            host.Tick(21000L);

            var prewarm = cap.Sent.LastOrDefault(p => p.SessionId == 20u && p.Msg is BubblePrewarmMsg).Msg as BubblePrewarmMsg;
            Assert(prewarm != null && prewarm.IncomingVessels.Length == 1 && prewarm.IncomingVessels[0].BoatIndex == remoteActiveVessel.BoatIndex,
                "Expected BubblePrewarmMsg for approaching remoteActiveVessel");
            Assert(prewarm.TargetLeaderNetId == peer21NetId,
                "Expected BubblePrewarmMsg.TargetLeaderNetId == peer21NetId, got " + prewarm.TargetLeaderNetId);
            Assert(prewarm.PhasesWindAndInertia.Length == 3 &&
                   Math.Abs(prewarm.PhasesWindAndInertia[0] - 0.25f) < 0.001f &&
                   Math.Abs(prewarm.PhasesWindAndInertia[1] - 0.5f) < 0.001f &&
                   Math.Abs(prewarm.PhasesWindAndInertia[2] - 1.25f) < 0.001f,
                "Expected BubblePrewarmMsg to attach Bubble 2 leader WavePhases");
            Assert(Math.Abs(prewarm.Cycle.CurrentTime - 123.5f) < 0.01f &&
                   Math.Abs(prewarm.Cycle.WindWeight - 0.75f) < 0.01f &&
                   Math.Abs(prewarm.Cycle.DistanceToLand - 420f) < 0.01f,
                "Expected BubblePrewarmMsg.Cycle to attach Bubble 2 leader Crest wave cycle");
            Assert(prewarm.LeaderOriginStepsX == -5 && prewarm.LeaderOriginStepsZ == 4,
                "Expected LeaderOriginStepsX=-5, LeaderOriginStepsZ=4 (512m FloatingOriginManager step), got " + prewarm.LeaderOriginStepsX + "," + prewarm.LeaderOriginStepsZ);
        }
    }

    private static void TestGameplaySyncParity(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "gp-parity");
        ClientIdentity id1 = IdentityCrypto.GenerateIdentity();
        ClientIdentity id2 = IdentityCrypto.GenerateIdentity();
        ClientIdentity id3 = IdentityCrypto.GenerateIdentity();
        var cap = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "gp-world", Port = 0 };
        Guid player1Id = id1.PlayerId;
        Guid player2Id = id2.PlayerId;
        Guid leaderPlayerId;
        Guid memberPlayerId;
        int l0;
        int m0;
        int remoteBefore;

        using (var host = new WorldServerHost(worldDir, cap, cfg))
        {
            PlayerRecord p1 = host.Database.GetOrCreatePlayer(player1Id, "LeaderCandidate", "");
            p1.SupportKind = SupportAnchorKind.Shore;
            p1.SupportPos = new Vector3(0f, 0f, 0f);
            p1.Currencies[0] = 100;
            PlayerRecord p2 = host.Database.GetOrCreatePlayer(player2Id, "MemberCandidate", "");
            p2.SupportKind = SupportAnchorKind.Shore;
            p2.SupportPos = new Vector3(15f, 0f, 0f);
            p2.Currencies[0] = 100;

            host.OnPeerConnected(30u, "203.0.113.30:5000");
            host.OnPeerConnected(31u, "203.0.113.31:5001");

            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            void Auth(uint sid, ClientIdentity cid, string name)
            {
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                });
                var ack0 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                Assert(ack0 != null && ack0.ChallengeOrAck.Length == 32, "Expected 32-byte challenge in HelloExtAck");
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, cid.PublicKey, ack0.ChallengeOrAck);
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = cid.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                    CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                    Capabilities = new[]
                    {
                        new ModCapabilityEntry { Guid = "com.raddude.economicevents", Version = "1.0", FeatureFlags = (ulong)ModFeatures.EconomicEvents },
                    },
                });
                SendMsg(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendMsg(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                Assert(barrier != null, "Expected CatchUpBarrier for session " + sid);
                SendMsg(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            }

            Auth(30u, id1, "LeaderCandidate");
            Auth(31u, id2, "MemberCandidate");
            Assert(host.PlayingCount == 2 && host.Clusterer.CurrentBubbles.Count == 1,
                "Expected 2 Playing peers in 1 bubble");

            uint net30 = (cap.Sent.First(p => p.SessionId == 30u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg).AssignedNetId;
            uint net31 = (cap.Sent.First(p => p.SessionId == 31u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg).AssignedNetId;
            uint leaderNetId = host.Clusterer.CurrentBubbles.Values.First().LeaderNetId;
            bool thirtyIsLeader = leaderNetId == net30;
            uint leaderSid = thirtyIsLeader ? 30u : 31u;
            uint memberSid = thirtyIsLeader ? 31u : 30u;
            uint memberNetId = thirtyIsLeader ? net31 : net30;
            leaderPlayerId = thirtyIsLeader ? player1Id : player2Id;
            memberPlayerId = thirtyIsLeader ? player2Id : player1Id;

            // (a) Member -> Leader RelayStampedEnvelopeMsg forwarding
            cap.Sent.Clear();
            SendMsg(memberSid, new ItemOperationRequestMsg { OperationId = 1u });
            SendMsg(memberSid, new ChartRequestMsg { InstanceId = 201, PrefabIndex = 1, RequestId = 2u, Action = ChartAction.Baseline });
            SendMsg(memberSid, new ResyncRequestMsg { BoatIndex = 0, Domain = ResyncDomain.World });
            SendMsg(memberSid, new ControlEventMsg { BoatIndex = 0, LayoutHash = 1u, Generation = 1u, Index = 2, Kind = InteractKind.Activate });
            SendMsg(memberSid, new PumpStrokeMsg { BoatIndex = 0, Generation = 1u, PumpIndex = 0, Rotation = 1.25f, Effort = 0.5f });

            foreach (MsgType expectedType in new[]
            {
                MsgType.ItemOperationRequest,
                MsgType.ChartRequest,
                MsgType.ResyncRequest,
                MsgType.ControlEvent,
                MsgType.PumpStroke,
            })
            {
                Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env &&
                                         env.InnerMsgType == expectedType && env.TrueSenderNetId == memberNetId),
                    "Expected leader to receive RelayStampedEnvelope for " + expectedType);
                Assert(!cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is RelayStampedEnvelopeMsg env &&
                                          env.InnerMsgType == expectedType),
                    "Member must not receive echoed RelayStampedEnvelope for " + expectedType);
            }

            // (b) Leader -> Member bubble broadcasts & non-leader broadcast block
            cap.Sent.Clear();
            SendMsg(leaderSid, new ControlEventMsg { BoatIndex = 0, LayoutHash = 1u, Generation = 1u, Index = 3, Kind = InteractKind.HatchState, HatchOpen = true });
            SendMsg(leaderSid, new PumpStrokeMsg { BoatIndex = 0, Generation = 1u, PumpIndex = 1, Rotation = 2.0f, Effort = 0.75f });
            SendMsg(leaderSid, new SpawnObjectMsg { InstanceId = 101, PrefabIndex = 5, Frame = CoordFrame.Boat, BoatIndex = 0, Pos = new Vector3(1f, 2f, 3f), Rot = Quaternion.identity, Vel = Vector3.zero });
            SendMsg(leaderSid, new DespawnObjectMsg { Kind = 0, InstanceId = 101 });
            SendMsg(leaderSid, new ChartStateMsg { InstanceId = 201, PrefabIndex = 1, Revision = 1u, Requester = leaderNetId, RequestId = 2u, Chunk = 0, Chunks = 1, Marks = Array.Empty<ChartMark>() });
            SendMsg(leaderSid, new StormStateMsg { Pos = new[] { new Vector3(10f, 0f, 20f) }, Active = new[] { true }, Distance = 100f, Revision = 1u, Tick = 10L });

            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is ControlEventMsg ce && ce.Index == 3 && ce.HatchOpen), "Expected member to receive ControlEventMsg");
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is PumpStrokeMsg ps && ps.PumpIndex == 1 && Math.Abs(ps.Effort - 0.75f) < 0.001f), "Expected member to receive PumpStrokeMsg");
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is SpawnObjectMsg so && so.InstanceId == 101), "Expected member to receive SpawnObjectMsg");
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is DespawnObjectMsg dso && dso.InstanceId == 101), "Expected member to receive DespawnObjectMsg");
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is ChartStateMsg cs && cs.InstanceId == 201), "Expected member to receive ChartStateMsg");
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is StormStateMsg ss && ss.Tick == 10L), "Expected member to receive StormStateMsg");
            Assert(!cap.Sent.Any(p => p.SessionId == leaderSid), "Leader must not receive self-echoed bubble broadcasts");

            long prevDrops = host.RejectedByDirectionGateCount;
            cap.Sent.Clear();
            SendMsg(memberSid, new SpawnObjectMsg { InstanceId = 102, PrefabIndex = 5, Frame = CoordFrame.Boat, BoatIndex = 0, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            Assert(host.RejectedByDirectionGateCount > prevDrops && !cap.Sent.Any(p => p.Msg is SpawnObjectMsg),
                "Non-leader SpawnObjectMsg must be blocked at direction gate");

            // (c) World / social bubble relays
            cap.Sent.Clear();
            SendMsg(memberSid, new HouseDoorMsg { Door = 42, Open = true });
            SendMsg(memberSid, new ShopTakenMsg { PrefabIndex = 7, Pos = new Vector3(10f, 1f, 20f) });
            SendMsg(memberSid, new ForageTakenMsg { Spawner = 3, Cooldown = 12f });
            SendMsg(memberSid, new AvatarChangeMsg { NetId = 99999u, BundleFile = "sailor_a" });

            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is HouseDoorMsg hd && hd.Door == 42 && hd.Open), "Expected leader to receive HouseDoorMsg");
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ShopTakenMsg st && st.PrefabIndex == 7), "Expected leader to receive ShopTakenMsg");
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is ShopTakenMsg st &&
                st.PrefabIndex == 7 && st.RemainingMs == ShopTakenMsg.RespawnMs),
                "Expected the ordinary shelf buyer to receive the same cooldown, not rely on the local scaled timer");
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is ForageTakenMsg ft && ft.Spawner == 3 && Math.Abs(ft.Cooldown - 12f) < 0.001f), "Expected leader to receive ForageTakenMsg");
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is AvatarChangeMsg ac && ac.NetId == memberNetId && ac.BundleFile == "sailor_a"),
                "Expected leader to receive AvatarChangeMsg with stamped NetId");
            Assert(host.Database.Players[memberPlayerId].Avatar == "sailor_a", "Expected member PlayerRecord.Avatar to persist");

            // (d) WalletDeltaMsg + MoneyTransferMsg WAL persistence
            l0 = host.Database.Players[leaderPlayerId].Currencies[0];
            m0 = host.Database.Players[memberPlayerId].Currencies[0];
            SendMsg(memberSid, new WalletDeltaMsg { Seq = 1, Delta = new[] { 200, 0, 0, 0 } });
            SendMsg(memberSid, new WalletDeltaMsg { Seq = 1, Delta = new[] { 200, 0, 0, 0 } });
            Assert(host.Database.Players[memberPlayerId].Currencies[0] == m0 + 200,
                "Expected WalletDeltaMsg idempotence to apply Seq=1 once");

            cap.Sent.Clear();
            SendMsg(memberSid, new MoneyTransferMsg { FromNetId = 12345u, ToNetId = leaderNetId, Currency = 0, Amount = 60 });
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is MoneyTransferMsg mt && mt.FromNetId == memberNetId && !mt.Returned && mt.Amount == 60),
                "Expected leader to receive non-returned MoneyTransferMsg");
            Assert(host.Database.Players[memberPlayerId].Currencies[0] == m0 + 140 &&
                   host.Database.Players[leaderPlayerId].Currencies[0] == l0 + 60,
                "Expected MoneyTransferMsg balances m0+140 and l0+60");

            // (e) DiceRequestMsg Place/Join/Start/Leave + checkpoint durability
            cap.Sent.Clear();
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.Place, TableId = 0, BoatIndex = 0, X = 1f, Y = 2f, Z = 3f, Yaw = 45f });
            var placedState = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            var memberPlacedState = cap.Sent.LastOrDefault(p => p.SessionId == memberSid && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            var leaderBase = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is DiceBaselineMsg).Msg as DiceBaselineMsg;
            var memberBase = cap.Sent.LastOrDefault(p => p.SessionId == memberSid && p.Msg is DiceBaselineMsg).Msg as DiceBaselineMsg;
            Assert(placedState != null && placedState.TableId > 0 && placedState.OwnerNetId == leaderNetId, "Expected auto-allocated Dice TableId > 0");
            Assert(memberPlacedState != null && memberPlacedState.TableId == placedState.TableId, "Expected member to receive placed DiceStateMsg");
            uint tid = placedState.TableId;
            Assert(leaderBase != null && leaderBase.Tables.Contains(tid) && memberBase != null && memberBase.Tables.Contains(tid),
                "Expected both peers to receive DiceBaseline containing tid");

            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid, BoatIndex = 0 });
            SendMsg(memberSid, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid, BoatIndex = 0 });
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.SetMode, TableId = tid, Mask = 1 });
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.SetStake, TableId = tid, Stake = 25, Mask = 0 });
            SendMsg(memberSid, new DiceRequestMsg { Action = DiceAction.Ready, TableId = tid, Flag = true });

            cap.Sent.Clear();
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.Start, TableId = tid });
            Assert(host.Database.Players[leaderPlayerId].Currencies[0] == l0 + 35 &&
                   host.Database.Players[memberPlayerId].Currencies[0] == m0 + 115,
                "Expected Start to debit 25 stake from both players");

            var lWalletStart = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is WalletStateMsg).Msg as WalletStateMsg;
            var mWalletStart = cap.Sent.LastOrDefault(p => p.SessionId == memberSid && p.Msg is WalletStateMsg).Msg as WalletStateMsg;
            Assert(lWalletStart != null && !lWalletStart.Shared && lWalletStart.Currency[0] == l0 + 35, "Expected leader WalletState after Start");
            Assert(mWalletStart != null && !mWalletStart.Shared && mWalletStart.Currency[0] == m0 + 115, "Expected member WalletState after Start");

            var lDiceStart = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            var mDiceStart = cap.Sent.LastOrDefault(p => p.SessionId == memberSid && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(lDiceStart != null &&
                   lDiceStart.LiarHands.Take(5).All(f => f >= 1 && f <= 6) &&
                   lDiceStart.LiarHands.Skip(5).Take(5).All(f => f == 0),
                "Expected leader viewer DiceState to expose only seat 0 hands");
            Assert(mDiceStart != null &&
                   mDiceStart.LiarHands.Take(5).All(f => f == 0) &&
                   mDiceStart.LiarHands.Skip(5).Take(5).All(f => f >= 1 && f <= 6),
                "Expected member viewer DiceState to expose only seat 1 hands");

            cap.Sent.Clear();
            SendMsg(memberSid, new DiceRequestMsg { Action = DiceAction.Leave, TableId = tid });
            Assert(host.Database.Players[leaderPlayerId].Currencies[0] == l0 + 60 &&
                   host.Database.Players[memberPlayerId].Currencies[0] == m0 + 140,
                "Expected active Leave to refund stakes to l0+60 and m0+140");
            var lWalletRefund = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is WalletStateMsg).Msg as WalletStateMsg;
            var mWalletRefund = cap.Sent.LastOrDefault(p => p.SessionId == memberSid && p.Msg is WalletStateMsg).Msg as WalletStateMsg;
            Assert(lWalletRefund != null && lWalletRefund.Currency[0] == l0 + 60 &&
                   mWalletRefund != null && mWalletRefund.Currency[0] == m0 + 140,
                "Expected both peers to receive refunded WalletStateMsg");

            // A retry gets its acknowledgement without opening the entrance for the crew again.
            var entrance = new SleepRequestMsg
            {
                RequestId = 7u,
                Phase = SleepPhase.Awake,
                Address = new SleepAddress { Source = SleepSource.Onsen, Path = "Emerald/Onsen_1" },
            };
            SendMsg(memberSid, entrance);
            cap.Sent.Clear();
            SendMsg(memberSid, entrance);
            Assert(cap.Sent.Count(p => p.Msg is SleepStateMsg sleep && sleep.EntranceCommitted) == 1 &&
                   cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is SleepStateMsg sleep && sleep.RequestId == 7u),
                "Only the requester should receive the duplicate onsen acknowledgement");
            entrance.Address.Path = "Emerald/Onsen_2";
            cap.Sent.Clear();
            SendMsg(memberSid, entrance);
            Assert(!cap.Sent.Any(p => p.Msg is SleepStateMsg sleep && sleep.EntranceCommitted),
                "A reused request ID must not unlock a different entrance");

            uint eventAuthoritySid = host.ModCompat.PrimaryEconomyNetId == net30 ? 30u : 31u;
            SendMsg(eventAuthoritySid, new EconomicEventsStateMsg
            {
                Full = true, Revision = 1u,
                Entries = new[] { new EconomicEventEntry { Port = 1, Event = 2, StartDay = 1, EndDay = 5 } },
            });
            cap.Sent.Clear();
            SendMsg(memberSid, new ResyncRequestMsg { Domain = ResyncDomain.World });
            Assert(cap.Sent.Any(p => p.SessionId == memberSid &&
                p.Msg is EconomicEventsStateMsg ev && ev.Full && ev.Revision == 1u),
                "The world server must replay Economic Events directly on a world resync");

            PlayerRecord p3 = host.Database.GetOrCreatePlayer(id3.PlayerId, "RemoteCrewmate", "");
            p3.SupportKind = SupportAnchorKind.Shore;
            p3.SupportPos = new Vector3(4000f, 0f, 0f);
            host.OnPeerConnected(32u, "203.0.113.32:5002");
            cap.Sent.Clear();
            Auth(32u, id3, "RemoteCrewmate");
            Assert(host.Clusterer.CurrentBubbles.Count == 2, "Expected the third peer to start in a different bubble");
            Assert(cap.Sent.Any(p => p.SessionId == 32u && p.Msg is HouseDoorMsg door && door.Door == 42 && door.Open) &&
                   cap.Sent.Any(p => p.SessionId == 32u && p.Msg is ForageTakenMsg forage && forage.Spawner == 3 && forage.Cooldown > 0) &&
                   !cap.Sent.Any(p => p.SessionId == 32u && p.Msg is ShopTakenMsg),
                "A distant join should receive door and forage state while shelf updates stay local");

            Assert(host.Economy.JoinCrew(id3.PlayerId, host.Database.Players[leaderPlayerId].CrewId,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out string crewError), "Expected remote crewmate to join: " + crewError);
            remoteBefore = p3.Currencies[0];
            host.Checkpoints.WriteCheckpoint(host.Database.CloneSnapshot(), host.Receipts.Snapshot());
            cap.Sent.Clear();
            SendMsg(leaderSid, new MissionRewardMsg { Region = 0, Amount = 25 });
            Assert(host.Database.Players[leaderPlayerId].Currencies[0] == l0 + 73 &&
                   p3.Currencies[0] == remoteBefore + 12 &&
                   host.Database.Players[memberPlayerId].Currencies[0] == m0 + 140,
                "The server should credit both crew wallets immediately and preserve the remainder for the delivering player");
            int walletIndex = cap.Sent.FindIndex(p => p.SessionId == 32u && p.Msg is WalletStateMsg);
            int rewardIndex = cap.Sent.FindIndex(p => p.SessionId == 32u && p.Channel == PeerExt.MarketChannel &&
                p.Msg is MissionRewardMsg reward && reward.Amount == 12);
            Assert(walletIndex >= 0 && rewardIndex > walletIndex &&
                   !cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is MissionRewardMsg),
                "The remote crewmate gets their committed balance before the notification, and other crews get neither");

            host.Database.TimeOfDay += 1f;
            cap.Sent.Clear();
            SendMsg(32u, new PlayerStateMsg { Frame = CoordFrame.World, Pos = new Vector3(20f, 0f, 0f), Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            Assert(host.Clusterer.CurrentBubbles.Count == 1, "Expected the third peer to merge into the original bubble");
            Assert(cap.Sent.Any(p => p.SessionId == 32u && p.Msg is ShopTakenMsg shelf && shelf.PrefabIndex == 7 &&
                       shelf.RemainingMs > 0 && shelf.RemainingMs < ShopTakenMsg.RespawnMs) &&
                   cap.Sent.Any(p => p.SessionId == 32u && p.Msg is ForageTakenMsg forage && forage.Spawner == 3 &&
                       forage.Cooldown > 10f && forage.Cooldown < 11.1f),
                "Expected shelf replay and the remaining forage cooldown after a bubble merge");

            host.OnPeerDisconnected(32u, "leave-before-reward");
            SendMsg(leaderSid, new MissionRewardMsg { Region = 0, Amount = 9 });
            Assert(host.Database.Players[leaderPlayerId].Currencies[0] == l0 + 82 && p3.Currencies[0] == remoteBefore + 12,
                "If the teammate disconnects, their paid share stays in the server and the next reward goes entirely to the delivering player");

            host.SimulateCrashDispose();
        }

        using (var restarted = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            WorldDatabase reloaded = restarted.Database;
            Assert(reloaded.Players[leaderPlayerId].Currencies[0] == l0 + 82 &&
                   reloaded.Players[memberPlayerId].Currencies[0] == m0 + 140 &&
                   reloaded.Players[id3.PlayerId].Currencies[0] == remoteBefore + 12,
                "Both mission rewards must survive WAL replay from a checkpoint taken before the payouts");
        }
    }

    private static void TestEconomyCompatAuthority(string tempRoot)
    {
        var transport = new CapturingTransport();
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "economy-authority"), transport,
            new ServerConfig { WorldId = "economy-authority", Port = 0 }))
        {
            const ModFeatures features = ModFeatures.SharedMarkets | ModFeatures.EconomicEvents;
            var first = new ModCompatSenderContext
            {
                SessionId = 40, NetId = 2, BubbleId = 1, BubbleEpoch = 1, ModFeatures = features,
                IsPlaying = true, IsBubbleLeader = true,
            };
            var second = new ModCompatSenderContext
            {
                SessionId = 41, NetId = 3, BubbleId = 2, BubbleEpoch = 1, ModFeatures = features,
                IsPlaying = true, IsBubbleLeader = true,
            };
            var peers = new[] { first, second };
            bool Send(ModCompatSenderContext sender, INetMessage msg)
            {
                var writer = new NetDataWriter();
                msg.Serialize(writer);
                return host.ModCompat.HandleModMessage(msg.Type, writer.CopyData(), sender, transport, peers);
            }

            host.ModCompat.SetPrimaryEconomyLeader(first.NetId);
            Assert(Send(first, new EconomyStateMsg
            {
                HasFx = true,
                Rates = new[] { 1.0, 1.0, 1.0, 1.0 },
                Ports = new[] { new MarketPort { Port = 1, Supply = new[] { 20f } } },
            }), "Expected primary to seed the canonical market");
            ulong originalRevision = transport.Sent.Where(p => p.SessionId == first.SessionId)
                .Select(p => p.Msg).OfType<EconomyStateMsg>().Single().MarketRevision;
            transport.Sent.Clear();
            Assert(Send(second, new EconomyDeltaMsg
            {
                Seq = 1,
                Changes = new[] { new MarketChange { Port = 1, Good = 0, Delta = -4f } },
                Rates = new[] { 0.25, 0.0, 0.0, 0.0 },
            }), "Expected a remote bubble's trade to update the market");
            Assert(transport.Sent.Any(p => p.SessionId == first.SessionId && p.Msg is EconomyStateMsg market &&
                       market.Ports.Single().Supply[0] == 16f && market.Rates[0] == 1.25) &&
                   !transport.Sent.Any(p => p.SessionId == first.SessionId &&
                       p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.EconomyDelta),
                "Primary should receive canonical stock and rates once, without the same stock/FX delta");
            transport.Sent.Clear();
            Assert(!Send(first, new EconomyStateMsg
            {
                MarketRevision = originalRevision, Ports = new[] { new MarketPort { Port = 1, Supply = new[] { 20f } } },
            }), "A stale leader snapshot must not replace a committed remote trade");
            Assert(transport.Sent.Any(p => p.SessionId == first.SessionId && p.Msg is EconomyStateMsg market &&
                       market.Ports.Single().Supply[0] == 16f && market.MarketRevision > originalRevision),
                "The leader should receive the current snapshot when its revision is stale");
            transport.Sent.Clear();
            Assert(Send(first, new EconomyDeltaMsg
            {
                Seq = 1,
                Changes = new[] { new MarketChange { Port = 1, Good = 0, Delta = -3f } },
                Rates = new[] { 0.125, 0.0, 0.0, 0.0 },
            }) && transport.Sent.Any(p => p.SessionId == first.SessionId && p.Msg is EconomyStateMsg market &&
                market.AckSeq == 1 && market.Ports.Single().Supply[0] == 13f && market.Rates[0] == 1.375),
                "A trade from the economy authority combines with the remote one");

            var events = new EconomicEventsStateMsg
            {
                Full = true,
                Revision = 1,
                Entries = new[] { new EconomicEventEntry { Port = 1, Event = 2, StartDay = 1, EndDay = 5 } },
            };
            Assert(Send(first, events) && !Send(second, events), "Only the global economy authority should publish events");
            host.ModCompat.SetPrimaryEconomyLeader(second.NetId);
            var baseline = host.ModCompat.BuildBaselineMessages(features).Select(item => item.Message)
                .OfType<EconomicEventsStateMsg>().Single();
            Assert(baseline.Full && baseline.Revision == 1 && baseline.Entries[0].Event == 2,
                "A promoted leader must inherit the existing event revision");
            events.Full = false;
            events.BaseRevision = baseline.Revision;
            events.Revision = baseline.Revision + 1;
            events.Entries[0].EndDay = 6;
            Assert(Send(second, events) && !Send(first, events), "Promoted leader should continue the event stream");
        }
    }

    private static void TestVanillaLiveMarkets(string tempRoot)
    {
        var transport = new CapturingTransport();
        using (var host = new WorldServerHost(Path.Combine(tempRoot, "vanilla-live-markets"), transport,
            new ServerConfig { WorldId = "vanilla-live-markets", Port = 0 }))
        {
            var p1 = new ModCompatSenderContext
            {
                SessionId = 60, NetId = 2, BubbleId = 1, BubbleEpoch = 1, ModFeatures = ModFeatures.None,
                IsPlaying = true, IsBubbleLeader = true,
            };
            var p2 = new ModCompatSenderContext
            {
                SessionId = 61, NetId = 3, BubbleId = 1, BubbleEpoch = 1, ModFeatures = ModFeatures.None,
                IsPlaying = true, IsBubbleLeader = false,
            };
            var peers = new[] { p1, p2 };
            bool Send(ModCompatSenderContext sender, INetMessage msg)
            {
                var writer = new NetDataWriter();
                msg.Serialize(writer);
                return host.ModCompat.HandleModMessage(msg.Type, writer.CopyData(), sender, transport, peers);
            }

            host.ModCompat.SetPrimaryEconomyLeader(p1.NetId);
            // A vanilla delta sent before the first seed must fail safely AND still return an ack-only EconomyStateMsg so client _pending never deadlocks.
            Assert(!Send(p2, new EconomyDeltaMsg
            {
                Seq = 7,
                Changes = new[] { new MarketChange { Port = 0, Good = 1, Delta = -1f } },
            }), "Vanilla delta before initial market seed should not mutate empty state");
            Assert(transport.Sent.Any(x => x.SessionId == p2.SessionId && x.Msg is EconomyStateMsg ack &&
                ack.VanillaStock && ack.AckSeq == 7 && ack.Ports.Length == 0),
                "Rejected pre-seed vanilla delta must still acknowledge Seq so client pending queue does not stick");
            transport.Sent.Clear();

            Assert(Send(p1, new EconomyStateMsg
            {
                VanillaStock = true,
                HasFx = true,
                FxDay = 1,
                Rates = new[] { 1.0, 0.5, 0.5, 2.0 },
                Ports = new[] { new MarketPort { Port = 0, Bonus = float.NaN, Supply = new[] { 0f, 15f } } },
            }), "Modless economy authority should seed vanilla markets and FX rates");
            ulong rev1 = transport.Sent.Where(x => x.SessionId == p1.SessionId)
                .Select(x => x.Msg).OfType<EconomyStateMsg>().Single().MarketRevision;
            PortMarketWorldSnapshot Quotes()
            {
                host.ModCompat.PopulateEconomySnapshot(out _, out _, out _, out _, out var ports, out _, out _);
                return ports.Single();
            }
            var prices = new MarketQuotesMsg { Port = 0, MarketRevision = rev1, Buy = new[] { 0, 112 }, Sell = new[] { 56, 103 } };
            Assert(!Send(p2, prices) && Send(p1, prices) && Quotes().BuyPrices[1] == 112 && Quotes().SellPrices[0] == 56,
                "Only the economy authority can publish live purchase and sale prices");
            Assert(transport.Sent.Any(x => x.SessionId == p2.SessionId && x.Msg is EconomyStateMsg m &&
                m.VanillaStock && m.Ports.Single().Supply[1] == 15f && m.HasFx && m.Rates[0] == 1.0),
                "Second modless player on the same island should receive seeded vanilla stock and FX rates");
            transport.Sent.Clear();

            // Player 1 buys 3 Water -> Player 2 sees supply drop 15 -> 12 immediately.
            Assert(Send(p1, new EconomyDeltaMsg
            {
                Seq = 1,
                Changes = new[] { new MarketChange { Port = 0, Good = 1, Delta = -3f } },
            }), "Vanilla authority Water purchase should commit as delta");
            Assert(transport.Sent.Any(x => x.SessionId == p2.SessionId && x.Msg is EconomyStateMsg m &&
                m.VanillaStock && m.Ports.Single().Supply[1] == 12f),
                "Second player must receive live Water supply drop (15 -> 12) immediately");
            transport.Sent.Clear();

            Assert(Quotes().BuyPrices.Length == 0 && !Send(p1, prices),
                "A trade must invalidate quotes and reject delayed prices from the old revision");

            // Player 2 buys 2 Water and exchanges currency -> Player 1 sees supply 12 -> 10 and rate change.
            Assert(Send(p2, new EconomyDeltaMsg
            {
                Seq = 1,
                Changes = new[] { new MarketChange { Port = 0, Good = 1, Delta = -2f } },
                Rates = new[] { 0.05, 0.0, 0.0, 0.0 },
            }), "Non-authority modless player Water purchase should commit on server");
            Assert(transport.Sent.Any(x => x.SessionId == p1.SessionId && x.Msg is EconomyStateMsg m &&
                m.VanillaStock && m.Ports.Single().Supply[1] == 10f && m.HasFx && Math.Abs(m.Rates[0] - 1.05) < 0.0001),
                "Economy authority must receive second player's Water purchase (12 -> 10) and FX rate update");
            Assert(transport.Sent.Any(x => x.SessionId == p2.SessionId && x.Msg is EconomyStateMsg ack &&
                ack.VanillaStock && ack.AckSeq == 1 && ack.Ports.Single().Supply[1] == 10f),
                "Second player must receive acknowledgement with canonical Water supply 10");
            transport.Sent.Clear();

            // Stale vanilla snapshot from authority must NOT overwrite committed Water purchases.
            Assert(!Send(p1, new EconomyStateMsg
            {
                VanillaStock = true,
                MarketRevision = rev1,
                Ports = new[] { new MarketPort { Port = 0, Bonus = float.NaN, Supply = new[] { 0f, 15f } } },
            }), "Stale vanilla authority snapshot must be rejected");
            Assert(transport.Sent.Any(x => x.SessionId == p1.SessionId && x.Msg is EconomyStateMsg snap &&
                snap.VanillaStock && snap.Ports.Single().Supply[1] == 10f && snap.MarketRevision > rev1),
                "Stale vanilla authority must receive canonical snapshot with supply 10");

            // A newly joining modless player receives the live vanilla market baseline.
            var lateBaseline = host.ModCompat.BuildBaselineMessages(ModFeatures.None)
                .Select(item => item.Message).OfType<EconomyStateMsg>().Single();
            Assert(lateBaseline.VanillaStock && lateBaseline.Ports.Single().Supply[1] == 10f &&
                lateBaseline.HasFx && Math.Abs(lateBaseline.Rates[0] - 1.05) < 0.0001,
                "Late-joining modless player must receive persisted live vanilla market baseline");

            // The quote for port 0 can cross a stock update for another port.
            prices.MarketRevision = lateBaseline.MarketRevision;
            Assert(Send(p1, new EconomyStateMsg
            {
                VanillaStock = true, MarketRevision = prices.MarketRevision,
                Ports = new[] { new MarketPort { Port = 1, Bonus = float.NaN, Supply = new[] { 1f } } },
            }) && Send(p1, prices), "Unrelated ports must not force a full quote retransmission");
            var other = new MarketQuotesMsg { Port = 1, CurrencyIndex = 1, MarketRevision = prices.MarketRevision + 1,
                Buy = new[] { 70 }, Sell = new[] { 65 } };
            Assert(Send(p1, other), "Second currency must have an initial price");
            PortMarketWorldSnapshot PortQuotes(int index)
            {
                host.ModCompat.PopulateEconomySnapshot(out _, out _, out _, out _, out var ports, out _, out _);
                return ports.Single(port => port.PortIndex == index);
            }
            long otherTime = PortQuotes(1).QuoteUtcMs;
            Assert(Send(p2, new EconomyDeltaMsg { Seq = 2, Rates = new[] { 0.1, 0.0, 0.0, 0.0 } }) &&
                PortQuotes(0).QuoteUtcMs == 0 && PortQuotes(0).BuyPrices.Length == 0 && !Send(p1, prices) &&
                PortQuotes(1).QuoteUtcMs == otherTime && PortQuotes(1).BuyPrices[0] == 70,
                "FX delta must expire only the affected currency and preserve unrelated timestamps");
            prices.MarketRevision = other.MarketRevision + 1;
            Assert(Send(p1, prices) && Send(p1, new EconomyStateMsg
            {
                VanillaStock = true, MarketRevision = prices.MarketRevision, HasFx = true,
                Rates = new[] { 1.05 + 0.1, 0.6, 0.5, 2.0 },
            }) && PortQuotes(0).BuyPrices[1] == 112 && PortQuotes(1).QuoteUtcMs == 0 &&
                !Send(p1, other), "Full FX snapshot must also invalidate by currency");
            var beforeHandover = host.ModCompat.CompatEconomyRevision;
            host.ModCompat.SetPrimaryEconomyLeader(p2.NetId);
            host.ModCompat.PopulateEconomySnapshot(out _, out _, out _, out _, out var afterHandover, out _, out _);
            Assert(host.ModCompat.CompatEconomyRevision > beforeHandover && !Send(p1, prices) &&
                afterHandover.All(p => p.QuoteUtcMs == 0 && p.BuyPrices.Length == 0 && p.SellPrices.Length == 0),
                "Changing authority must invalidate map prices and timestamps");
            host.ModCompat.SetPrimaryEconomyLeader(0);
            Assert(!Send(p1, prices), "No leader means no live quote publisher");

            // World previously running EO can transition cleanly to vanilla once no EO peers are online (and rejects non-authority).
            var eoHostDir = Path.Combine(tempRoot, "eo-to-vanilla-market");
            var eoTransport = new CapturingTransport();
            using (var eoHost = new WorldServerHost(eoHostDir, eoTransport, new ServerConfig { WorldId = "eo-to-vanilla", Port = 0 }))
            {
                var eoLeader = new ModCompatSenderContext
                {
                    SessionId = 70, NetId = 2, BubbleId = 1, BubbleEpoch = 1, ModFeatures = ModFeatures.SharedMarkets,
                    IsPlaying = true, IsBubbleLeader = true,
                };
                var vanillaPeer = new ModCompatSenderContext
                {
                    SessionId = 71, NetId = 3, BubbleId = 1, BubbleEpoch = 1, ModFeatures = ModFeatures.None,
                    IsPlaying = true, IsBubbleLeader = true,
                };
                bool SendEo(ModCompatSenderContext s, INetMessage m, ModCompatSenderContext[] list)
                {
                    var w = new NetDataWriter();
                    m.Serialize(w);
                    return eoHost.ModCompat.HandleModMessage(m.Type, w.CopyData(), s, eoTransport, list);
                }
                eoHost.ModCompat.SetPrimaryEconomyLeader(eoLeader.NetId);
                Assert(SendEo(eoLeader, new EconomyStateMsg
                {
                    VanillaStock = false,
                    HasFx = true,
                    Rates = new[] { 1.0, 1.0, 1.0, 1.0 },
                    Basis = new[] { 1.0, 1.0, 1.0, 1.0 },
                    Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 12f } } },
                }, new[] { eoLeader }), "EO leader seeds EO market");
                ulong eoRev = eoTransport.Sent.Select(x => x.Msg).OfType<EconomyStateMsg>().Single().MarketRevision;
                Assert(!SendEo(vanillaPeer, new EconomyStateMsg
                {
                    VanillaStock = true,
                    MarketRevision = eoRev,
                    Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 11f } } },
                }, new[] { eoLeader, vanillaPeer }), "Vanilla snapshot must be rejected while an EO peer is active");
                eoHost.ModCompat.SetPrimaryEconomyLeader(vanillaPeer.NetId);
                Assert(SendEo(vanillaPeer, new EconomyStateMsg
                {
                    VanillaStock = true,
                    MarketRevision = eoRev,
                    Ports = new[] { new MarketPort { Port = 0, Bonus = float.NaN, Supply = new[] { 11f } } },
                }, new[] { vanillaPeer }), "Vanilla authority can take over when no EO peers remain");
                var migrated = eoHost.ModCompat.BuildBaselineMessages(ModFeatures.None)
                    .Select(item => item.Message).OfType<EconomyStateMsg>().Single();
                Assert(migrated.VanillaStock && migrated.Ports.Single().Supply[0] == 11f && migrated.Basis.Length == 0,
                    "Migrated market baseline must be clean vanilla stock without stale EO curves");
            }
        }
    }

    private static void TestReviewCycle1Hardening(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "rc1-hardening");
        ClientIdentity idA = IdentityCrypto.GenerateIdentity();
        ClientIdentity idB = IdentityCrypto.GenerateIdentity();
        var cap = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "rc1-world", Port = 0 };

        using (var host = new WorldServerHost(worldDir, cap, cfg))
        {
            VesselRecord vessel = host.Database.AddStarterVessel(101, new Vector3(0f, 0f, 0f));
            PlayerRecord pA = host.Database.GetOrCreatePlayer(idA.PlayerId, "PeerA", "npc:auto|seedA");
            pA.SupportKind = SupportAnchorKind.Vessel;
            pA.SupportVesselId = vessel.VesselId;
            pA.SupportBoatIndex = vessel.BoatIndex;
            pA.SupportPos = Vector3.zero;
            pA.Currencies[0] = 200;

            PlayerRecord pB = host.Database.GetOrCreatePlayer(idB.PlayerId, "PeerB", "npc:auto|seedB");
            pB.SupportKind = SupportAnchorKind.Vessel;
            pB.SupportVesselId = vessel.VesselId;
            pB.SupportBoatIndex = vessel.BoatIndex;
            pB.SupportPos = Vector3.zero;
            pB.Currencies[0] = 200;

            uint deckItemId = host.Database.AllocateItemId();
            host.Database.Items[deckItemId] = new ItemRecord
            {
                ItemId = deckItemId,
                PrefabIndex = 55,
                Placement = ItemPlacementKind.VesselDeck,
                VesselId = vessel.VesselId,
                LocalPos = Vector3.zero,
                LocalRot = Quaternion.identity,
                Nailed = true,
                ItemRevision = 3u,
                Health = 1f,
                Amount = 1f,
            };

            host.OnPeerConnected(40u, "203.0.113.40:5000");
            host.OnPeerConnected(41u, "203.0.113.41:5001");

            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            void Auth(uint sid, ClientIdentity cid, string name, string avatar)
            {
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    Avatar = avatar,
                    IdentityPubKey = cid.PublicKey,
                });
                var ack0 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                Assert(ack0 != null && ack0.ChallengeOrAck.Length == 32, "Expected challenge for " + sid);
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, cid.PublicKey, ack0.ChallengeOrAck);
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    Avatar = avatar,
                    IdentityPubKey = cid.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                    CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                });
                SendMsg(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendMsg(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                Assert(barrier != null, "Expected CatchUpBarrier for " + sid);
                SendMsg(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            }

            Auth(40u, idA, "PeerA", "npc:auto|seedA");
            Auth(41u, idB, "PeerB", "npc:auto|seedB");
            Assert(host.PlayingCount == 2 && host.Clusterer.CurrentBubbles.Count == 1, "Expected 2 Playing peers in 1 bubble");

            uint netA = (cap.Sent.First(p => p.SessionId == 40u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg).AssignedNetId;
            uint netB = (cap.Sent.First(p => p.SessionId == 41u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg).AssignedNetId;

            // 1. Bubble AvatarChangeMsg propagation on join / bubble merge
            Assert(cap.Sent.Any(p => p.SessionId == 40u && p.Msg is AvatarChangeMsg av && av.NetId == netB && av.BundleFile == "npc:auto|seedB"),
                "Expected Peer 40 to receive Peer 41 AvatarChangeMsg on bubble merge");
            Assert(cap.Sent.Any(p => p.SessionId == 41u && p.Msg is AvatarChangeMsg av && av.NetId == netA && av.BundleFile == "npc:auto|seedA"),
                "Expected Peer 41 to receive Peer 40 AvatarChangeMsg on bubble merge");

            ActiveBubble activeBubble = host.Clusterer.CurrentBubbles.Values.First();
            uint leaderNetId = activeBubble.LeaderNetId;
            uint leaderSid = leaderNetId == netA ? 40u : 41u;
            uint memberSid = leaderNetId == netA ? 41u : 40u;
            uint memberNetId = leaderNetId == netA ? netB : netA;

            // 2. Leader self-echo guard & dual-role ItemRequest
            long prevRouterDrops = host.Router.DroppedInvalidAuthority;
            cap.Sent.Clear();
            SendMsg(leaderSid, new AnchorRequestMsg { BoatIndex = vessel.BoatIndex, Generation = vessel.Generation, RequestId = 1u, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            Assert(host.Router.DroppedInvalidAuthority > prevRouterDrops && !cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg),
                "Leader AnchorRequestMsg must increment DroppedInvalidAuthority and never self-echo RelayStampedEnvelope");

            cap.Sent.Clear();
            SendMsg(leaderSid, new ItemRequestMsg { Action = ItemAction.AltActivate, InstanceId = 50, PrefabIndex = 2, Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            Assert(cap.Sent.Any(p => p.SessionId == memberSid && p.Msg is ItemRequestMsg ir && ir.Action == ItemAction.AltActivate && ir.InstanceId == 50),
                "Expected member to receive leader AltActivate ItemRequestMsg");
            Assert(!cap.Sent.Any(p => p.SessionId == leaderSid), "Leader must not receive self-echoed ItemRequestMsg");

            cap.Sent.Clear();
            SendMsg(memberSid, new ItemRequestMsg { Action = ItemAction.AltActivate, InstanceId = 50, PrefabIndex = 2, Frame = CoordFrame.Boat, BoatIndex = vessel.BoatIndex, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ItemRequest && env.TrueSenderNetId == memberNetId),
                "Expected leader to receive RelayStampedEnvelope for member ItemRequest");

            // 3. Admin PauseStateMsg broadcast
            cap.Sent.Clear();
            host.ExecuteAdminCommand("pause on");
            Assert(cap.Sent.Any(p => p.SessionId == 40u && p.Msg is PauseStateMsg ps && ps.Reasons == WorldPauseReason.Manual && Math.Abs(ps.HostTimeScale) < 0.001f) &&
                   cap.Sent.Any(p => p.SessionId == 41u && p.Msg is PauseStateMsg ps2 && ps2.Reasons == WorldPauseReason.Manual && Math.Abs(ps2.HostTimeScale) < 0.001f),
                "Expected admin pause on to broadcast PauseStateMsg to all Playing peers");

            cap.Sent.Clear();
            host.ExecuteAdminCommand("pause off");
            Assert(cap.Sent.Any(p => p.SessionId == 40u && p.Msg is PauseStateMsg ps && ps.Reasons == WorldPauseReason.None && Math.Abs(ps.HostTimeScale - 1f) < 0.001f) &&
                   cap.Sent.Any(p => p.SessionId == 41u && p.Msg is PauseStateMsg ps2 && ps2.Reasons == WorldPauseReason.None && Math.Abs(ps2.HostTimeScale - 1f) < 0.001f),
                "Expected admin pause off to broadcast PauseStateMsg resume to all Playing peers");

            // 4. Liar's Dice all-Ready auto-start + pot winner payout (g.Liar.Winner) + cross-bubble isolation
            cap.Sent.Clear();
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.Place, TableId = 0, BoatIndex = vessel.BoatIndex, X = 0f, Y = 1f, Z = 0f, Yaw = 0f });
            var placed = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(placed != null && placed.TableId > 0, "Expected Dice TableId");
            uint tid = placed.TableId;

            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid, BoatIndex = vessel.BoatIndex });
            SendMsg(memberSid, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid, BoatIndex = vessel.BoatIndex });
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.SetMode, TableId = tid, Mask = 1 });
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.SetStake, TableId = tid, Stake = 40, Mask = 0 });

            cap.Sent.Clear();
            SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.Ready, TableId = tid, Flag = true });
            SendMsg(memberSid, new DiceRequestMsg { Action = DiceAction.Ready, TableId = tid, Flag = true });

            var afterReady = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(afterReady != null && afterReady.Phase == (byte)DicePhase.LiarBidding, "Expected all-Ready to auto-start Liar's Dice match");
            Assert(host.Database.Players[idA.PlayerId].Currencies[0] == 160 &&
                   host.Database.Players[idB.PlayerId].Currencies[0] == 160,
                "Expected all-Ready auto-start to collect 40 stake from both players");
            Assert(cap.Sent.Any(p => p.SessionId == 40u && p.Msg is WalletStateMsg ws && ws.Currency[0] == 160) &&
                   cap.Sent.Any(p => p.SessionId == 41u && p.Msg is WalletStateMsg ws2 && ws2.Currency[0] == 160),
                "Expected both peers to receive WalletStateMsg after Ready auto-start");

            Assert(!host.Dice.HandleRequest(Guid.NewGuid(), 999u, "Outsider", bubbleId: 999u,
                new DiceRequestMsg { TableId = tid, Action = DiceAction.Pause }, 1000L),
                "Expected cross-bubble Dice request to be rejected");

            DiceStateMsg cur = afterReady;
            uint SidForNet(uint nid) => nid == netA ? 40u : 41u;
            for (int step = 0; step < 32 && cur.Phase != (byte)DicePhase.Completed; step++)
            {
                if (cur.Phase == (byte)DicePhase.LiarBidding)
                {
                    uint bidderNet = cur.Players[cur.Seat].NetId;
                    SendMsg(SidForNet(bidderNet), new DiceRequestMsg { Action = DiceAction.LiarBid, TableId = tid, Stake = 1, Mask = 6 });
                    cur = cap.Sent.Last(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
                    if (cur.Phase == (byte)DicePhase.LiarBidding)
                    {
                        uint challengerNet = cur.Players[cur.Seat].NetId;
                        SendMsg(SidForNet(challengerNet), new DiceRequestMsg { Action = DiceAction.LiarChallenge, TableId = tid });
                        cur = cap.Sent.Last(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
                    }
                }
                else if (cur.Phase == (byte)DicePhase.LiarReveal)
                {
                    SendMsg(leaderSid, new DiceRequestMsg { Action = DiceAction.LiarNext, TableId = tid });
                    cur = cap.Sent.Last(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
                }
                else
                {
                    break;
                }
            }

            Assert(cur.Phase == (byte)DicePhase.Completed, "Expected Liar's Dice match to reach Completed");
            int winIdx = cur.DiceLeft[0] > 0 ? 0 : 1;
            int loseIdx = 1 - winIdx;
            Guid winnerPlayerId = cur.Players[winIdx].NetId == netA ? idA.PlayerId : idB.PlayerId;
            Guid loserPlayerId = cur.Players[loseIdx].NetId == netA ? idA.PlayerId : idB.PlayerId;
            Assert(host.Database.Players[winnerPlayerId].Currencies[0] == 240,
                "Expected surviving Liar winner balance 240, got " + host.Database.Players[winnerPlayerId].Currencies[0]);
            Assert(host.Database.Players[loserPlayerId].Currencies[0] == 160,
                "Expected eliminated Liar loser balance 160, got " + host.Database.Players[loserPlayerId].Currencies[0]);

            // 5. BubbleCheckpointMsg rejects stale si.ItemRevision=1u when ir.ItemRevision=3u, and updates on current revision 3u.
            SendMsg(leaderSid, new BubbleCheckpointMsg
            {
                BubbleId = activeBubble.BubbleId,
                BubbleEpoch = activeBubble.BubbleEpoch,
                Tick = host.Database.ServerTick + 10,
                Vessels = new[]
                {
                    new VesselCheckpointDto
                    {
                        VesselId = vessel.VesselId,
                        BoatIndex = vessel.BoatIndex,
                        Generation = vessel.Generation,
                        RealPos = vessel.RealPos,
                        Rot = Quaternion.identity,
                    },
                },
                SettledItems = new[]
                {
                    new SettledItemPoseDto
                    {
                        ItemId = deckItemId,
                        VesselId = vessel.VesselId,
                        LocalPos = new Vector3(4f, 1f, 2f),
                        LocalRot = Quaternion.identity,
                        Nailed = true,
                        ItemRevision = 1u,
                        Health = 0.75f,
                        Amount = 1f,
                    },
                },
            });

            ItemRecord rejectedDeck = host.Database.Items[deckItemId];
            Assert(Math.Abs(rejectedDeck.LocalPos.x) < 0.01f &&
                   Math.Abs(rejectedDeck.Health - 1f) < 0.01f &&
                   rejectedDeck.ItemRevision == 3u,
                "Expected BubbleCheckpointMsg with stale si.ItemRevision=1 to be rejected when ir.ItemRevision=3");

            SendMsg(leaderSid, new BubbleCheckpointMsg
            {
                BubbleId = activeBubble.BubbleId,
                BubbleEpoch = activeBubble.BubbleEpoch,
                Tick = host.Database.ServerTick + 11,
                Vessels = new[]
                {
                    new VesselCheckpointDto
                    {
                        VesselId = vessel.VesselId,
                        BoatIndex = vessel.BoatIndex,
                        Generation = vessel.Generation,
                        RealPos = vessel.RealPos,
                        Rot = Quaternion.identity,
                    },
                },
                SettledItems = new[]
                {
                    new SettledItemPoseDto
                    {
                        ItemId = deckItemId,
                        VesselId = vessel.VesselId,
                        LocalPos = new Vector3(4f, 1f, 2f),
                        LocalRot = Quaternion.identity,
                        Nailed = true,
                        ItemRevision = 3u,
                        Health = 0.75f,
                        Amount = 1f,
                    },
                },
            });

            ItemRecord updatedDeck = host.Database.Items[deckItemId];
            Assert(Math.Abs(updatedDeck.LocalPos.x - 4f) < 0.01f &&
                   Math.Abs(updatedDeck.Health - 0.75f) < 0.01f &&
                   updatedDeck.ItemRevision == 3u,
                "Expected BubbleCheckpointMsg with current si.ItemRevision=3 to update pose/health while preserving ItemRevision=3");
        }
    }

    private static void TestReviewCycle2And3Hardening(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "rc23-world");
        ClientIdentity idA = IdentityCrypto.GenerateIdentity();
        ClientIdentity idB = IdentityCrypto.GenerateIdentity();
        ClientIdentity idC = IdentityCrypto.GenerateIdentity();
        var cap = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "rc23-world", Port = 0 };

        using (var host = new WorldServerHost(worldDir, cap, cfg))
        {
            VesselRecord vessel1 = host.Database.AddStarterVessel(101, Vector3.zero);
            VesselRecord vessel2 = host.Database.AddStarterVessel(102, new Vector3(3500f, 0f, 0f));

            PlayerRecord recA = host.Database.GetOrCreatePlayer(idA.PlayerId, "SkipperA", "npc:auto|a");
            recA.SupportKind = SupportAnchorKind.Shore;
            recA.SupportPos = Vector3.zero;
            recA.Currencies[0] = 200;

            PlayerRecord recC = host.Database.GetOrCreatePlayer(idC.PlayerId, "CrewC", "npc:auto|c");
            recC.SupportKind = SupportAnchorKind.Shore;
            recC.SupportPos = new Vector3(10f, 0f, 0f);
            recC.Currencies[0] = 200;

            PlayerRecord recB = host.Database.GetOrCreatePlayer(idB.PlayerId, "SkipperB", "npc:auto|b");
            recB.SupportKind = SupportAnchorKind.Shore;
            recB.SupportPos = new Vector3(3500f, 0f, 0f);
            recB.Currencies[0] = 200;

            long logicMs = 1000L;
            host.Tick(logicMs);

            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            uint Auth(uint sid, ClientIdentity cid, string name, string avatar)
            {
                host.OnPeerConnected(sid, "203.0.113." + sid + ":5000");
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    Avatar = avatar,
                    IdentityPubKey = cid.PublicKey,
                });
                var ack0 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                Assert(ack0 != null && ack0.ChallengeOrAck.Length == 32, "Expected HelloExt challenge for " + sid);
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, cid.PublicKey, ack0.ChallengeOrAck);
                SendMsg(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    Avatar = avatar,
                    IdentityPubKey = cid.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                    CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                });
                var ack1 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
                Assert(ack1 != null && ack1.AssignedNetId != 0u, "Expected HelloExtAck AssignedNetId for " + sid);
                SendMsg(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendMsg(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                Assert(barrier != null, "Expected CatchUpBarrier for " + sid);
                SendMsg(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                return ack1.AssignedNetId;
            }

            uint netA = Auth(50u, idA, "SkipperA", "npc:auto|a");
            uint netC = Auth(51u, idC, "CrewC", "npc:auto|c");
            uint netB = Auth(52u, idB, "SkipperB", "npc:auto|b");
            Assert(host.PlayingCount == 3 && host.Clusterer.CurrentBubbles.Count == 2,
                "Expected 3 Playing peers across 2 bubbles, got bubbles=" + host.Clusterer.CurrentBubbles.Count);

            ActiveBubble bubble1 = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(netA));
            uint b1LeaderNet = bubble1.LeaderNetId;
            uint b1LeaderSid = b1LeaderNet == netA ? 50u : 51u;

            // 1. FarBoatState cross-bubble horizon relay & non-owner rejection
            cap.Sent.Clear();
            SendMsg(52u, new FarBoatStateMsg
            {
                BoatIndex = vessel1.BoatIndex,
                Generation = vessel1.Generation,
                Tick = 100L,
                RealPos = new Vector3(999f, 0f, 999f),
                Rot = Quaternion.identity,
                RealVel = Vector3.zero,
                SailUnrollCompact = new byte[] { 10 },
            });
            Assert(!cap.Sent.Any(p => p.Msg is FarBoatStateMsg),
                "Non-simulating Bubble 2 leader must not relay FarBoatState for Bubble 1 vessel");

            SendMsg(b1LeaderSid, new FarBoatStateMsg
            {
                BoatIndex = vessel1.BoatIndex,
                Generation = vessel1.Generation,
                Tick = 101L,
                RealPos = new Vector3(42f, 0f, 18f),
                Rot = Quaternion.identity,
                RealVel = new Vector3(2.5f, 0f, -1.5f),
                SailUnrollCompact = new byte[] { 128, 255 },
            });
            Assert(host.Database.TryGetVesselByBoatIndex(vessel1.BoatIndex, out VesselRecord v1After) &&
                   Math.Abs(v1After.RealPos.x - 42f) < 0.01f &&
                   Math.Abs(v1After.LinearVel.x - 2.5f) < 0.01f,
                "FarBoatState from simulating bubble leader must update DB pose & velocity");
            var bFar = cap.Sent.LastOrDefault(p => p.SessionId == 52u && p.Msg is FarBoatStateMsg).Msg as FarBoatStateMsg;
            Assert(bFar != null && bFar.BoatIndex == vessel1.BoatIndex &&
                   bFar.SailUnrollCompact.Length == 2 && bFar.SailUnrollCompact[0] == 128 && bFar.SailUnrollCompact[1] == 255,
                "Expected Bubble 2 peer to receive FarBoatState with SailUnrollCompact");
            Assert(!cap.Sent.Any(p => (p.SessionId == 50u || p.SessionId == 51u) && p.Msg is FarBoatStateMsg),
                "FarBoatState must not echo back into emitting bubble");

            // 2. Dice Presence pause & Paused Remove stake refund
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Place, TableId = 0, BoatIndex = vessel1.BoatIndex, X = 0f, Y = 1f, Z = 0f, Yaw = 0f });
            uint tid1 = (cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg).TableId;
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid1, BoatIndex = vessel1.BoatIndex });
            SendMsg(51u, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid1, BoatIndex = vessel1.BoatIndex });
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.SetStake, TableId = tid1, Stake = 30, Mask = 0 });
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Ready, TableId = tid1, Flag = true });
            SendMsg(51u, new DiceRequestMsg { Action = DiceAction.Ready, TableId = tid1, Flag = true });
            var activeState = cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(activeState.Phase == (byte)DicePhase.AwaitRoll && host.Database.Players[idA.PlayerId].Currencies[0] == 170,
                "Expected staked Three Rounds match in AwaitRoll");

            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Presence, TableId = tid1, Flag = false });
            var pausedState = cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(pausedState.Phase == (byte)DicePhase.Paused, "Expected DiceAction.Presence(false) to pause active table");

            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Remove, TableId = tid1 });
            var foldingState = cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(foldingState.Phase == (byte)DicePhase.Folding &&
                   host.Database.Players[idA.PlayerId].Currencies[0] == 200 &&
                   host.Database.Players[idC.PlayerId].Currencies[0] == 200,
                "Expected owner Remove on Paused table to enter Folding and refund both stakes immediately");

            cap.Sent.Clear();
            logicMs = Math.Max(logicMs, foldingState.AnchorTick + foldingState.PresentationAtMs) + DiceGame.FoldDurationMs + 50L;
            host.Tick(logicMs);
            var removedState = cap.Sent.LastOrDefault(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            var removedBaseline = cap.Sent.LastOrDefault(p => p.SessionId == 50u && p.Msg is DiceBaselineMsg).Msg as DiceBaselineMsg;
            Assert(removedState != null && removedState.TableId == tid1 && removedState.Phase == (byte)DicePhase.Removed &&
                   removedBaseline != null && !removedBaseline.Tables.Contains(tid1),
                "Expected Tick after FoldDurationMs to advance Folding table to Removed and broadcast updated DiceBaseline");

            // 3. Advance tid2 Revision >= 4, merge B into Bubble 1 -> B gets DiceState + DiceBaseline
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Place, TableId = 0, BoatIndex = vessel1.BoatIndex, X = 1f, Y = 1f, Z = 0f, Yaw = 0f });
            uint tid2 = (cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg).TableId;
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid2, BoatIndex = vessel1.BoatIndex });
            SendMsg(51u, new DiceRequestMsg { Action = DiceAction.Join, TableId = tid2, BoatIndex = vessel1.BoatIndex });
            SendMsg(51u, new DiceRequestMsg { Action = DiceAction.Leave, TableId = tid2 });
            var rev4State = cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(rev4State.Revision >= 4u, "Expected tid2 Revision >= 4, got " + rev4State.Revision);

            cap.Sent.Clear();
            SendMsg(52u, new PlayerStateMsg { Frame = CoordFrame.World, Pos = new Vector3(15f, 0f, 0f), Rot = Quaternion.identity, Vel = Vector3.zero });
            host.Tick(logicMs += 500L);
            Assert(host.Clusterer.CurrentBubbles.Count == 1, "Expected B moving near Bubble 1 to merge into 1 bubble, got " + host.Clusterer.CurrentBubbles.Count);
            Assert(cap.Sent.Any(p => p.SessionId == 52u && p.Msg is DiceStateMsg ds && ds.TableId == tid2) &&
                   cap.Sent.Any(p => p.SessionId == 52u && p.Msg is DiceBaselineMsg db && db.Tables.Contains(tid2) && db.Revision >= 4u),
                "Expected merging peer B to receive active DiceStateMsg and DiceBaselineMsg for tid2");

            // 4. Split A > 1350m after SplitHoldMs, place tid3 in new bubble -> displaced Bubble 1 receives DiceBaseline with Revision >= 4 without tid2
            SendMsg(50u, new PlayerStateMsg { Frame = CoordFrame.World, Pos = new Vector3(2500f, 0f, 0f), Rot = Quaternion.identity, Vel = Vector3.zero });
            host.Tick(logicMs += 500L);
            host.Tick(logicMs += BubbleClusterer.SplitHoldMs + 500L);
            Assert(host.Clusterer.CurrentBubbles.Count == 2, "Expected A to split into second bubble after SplitHoldMs, got " + host.Clusterer.CurrentBubbles.Count);

            cap.Sent.Clear();
            SendMsg(50u, new DiceRequestMsg { Action = DiceAction.Place, TableId = 0, BoatIndex = ushort.MaxValue, X = 2500f, Y = 1f, Z = 0f, Yaw = 0f });
            uint tid3 = (cap.Sent.Last(p => p.SessionId == 50u && p.Msg is DiceStateMsg).Msg as DiceStateMsg).TableId;
            Assert(tid3 != tid2, "Expected new table tid3 in second bubble");
            var displacedB = cap.Sent.LastOrDefault(p => p.SessionId == 52u && p.Msg is DiceBaselineMsg).Msg as DiceBaselineMsg;
            Assert(displacedB != null && !displacedB.Tables.Contains(tid2) && displacedB.Revision >= 4u,
                "Expected displaced bubble peer to receive DiceBaselineMsg with Revision >= 4 dropping tid2");

            // 5. Disconnect and reconnect owner A -> OwnerNetId updates to newNetA in DiceStateMsg
            host.OnPeerDisconnected(50u, "reconnect-test");
            host.Tick(logicMs += 500L);
            cap.Sent.Clear();
            uint newNetA = Auth(53u, idA, "SkipperA", "npc:auto|a");
            Assert(newNetA != netA, "Expected new AssignedNetId on reconnect");
            var reowned = cap.Sent.LastOrDefault(p => p.SessionId == 53u && p.Msg is DiceStateMsg ds && ds.TableId == tid3).Msg as DiceStateMsg;
            Assert(reowned != null && reowned.OwnerNetId == newNetA,
                "Expected reconnected owner A to receive tid3 DiceStateMsg with updated OwnerNetId=" + newNetA);
        }
    }

    private sealed class LanQueryProbe : INetEventListener, IDisposable
    {
        public readonly NetManager Net;
        public LanHost Reply;

        public LanQueryProbe()
        {
            Net = new NetManager(this) { UnconnectedMessagesEnabled = true, AutoRecycle = false };
        }

        public bool Start() => Net.Start();
        public void SendQuery(int port)
        {
            var w = new NetDataWriter();
            LanBeacon.WriteQuery(w);
            Net.SendUnconnectedMessage(w, new IPEndPoint(IPAddress.Loopback, port));
        }

        void INetEventListener.OnNetworkReceiveUnconnected(IPEndPoint remoteEndPoint, NetPacketReader reader, UnconnectedMessageType messageType)
        {
            try
            {
                if (LanBeacon.TryReadReply(reader, out LanHost host))
                    Reply = host;
            }
            finally { reader.Recycle(); }
        }

        void INetEventListener.OnPeerConnected(NetPeer peer) { }
        void INetEventListener.OnPeerDisconnected(NetPeer peer, DisconnectInfo disconnectInfo) { }
        void INetEventListener.OnNetworkError(IPEndPoint endPoint, SocketError socketError) { }
        void INetEventListener.OnNetworkReceive(NetPeer peer, NetPacketReader reader, byte channelNumber, DeliveryMethod deliveryMethod) => reader.Recycle();
        void INetEventListener.OnNetworkLatencyUpdate(NetPeer peer, int latency) { }
        void INetEventListener.OnConnectionRequest(ConnectionRequest request) => request.Reject();
        public void Dispose() { if (Net.IsRunning) Net.Stop(); }
    }

    private static void TestBlocks1To4ModSidecarsLanAndAdmin(string tempRoot)
    {
        // 1. ServerConfig JSON round-trip for RequiredModGuids & PinFirstClientMods
        var cfgModel = new ServerConfig
        {
            WorldId = "compat-world",
            WorldName = "CompatTest",
            Port = 0,
            AdminToken = "secret-admin-42",
            PinFirstClientMods = true,
            RequiredModGuids = new List<string> { "com.nandbrew.boatcolors@1.0.0", "com.raddude.hookshangmore" },
        };
        ServerConfig parsedCfg = ServerConfig.FromJson(cfgModel.ToJson());
        Assert(parsedCfg.PinFirstClientMods, "Expected PinFirstClientMods=true after JSON round-trip");
        Assert(parsedCfg.RequiredModGuids.Count == 2 &&
               parsedCfg.RequiredModGuids[0] == "com.nandbrew.boatcolors@1.0.0" &&
               parsedCfg.RequiredModGuids[1] == "com.raddude.hookshangmore",
            "Expected RequiredModGuids round-trip");

        ModCapabilityEntry[] fullCaps = new[]
        {
            new ModCapabilityEntry { Guid = "com.nandbrew.boatcolors", Version = "1.0.0", FeatureFlags = (ulong)ModFeatures.BoatColors },
            new ModCapabilityEntry { Guid = "fluffyjesus.sailwind.sailemblems", Version = "1.2.0", FeatureFlags = (ulong)ModFeatures.SailCustomization },
            new ModCapabilityEntry { Guid = "com.vikingdmike.adornosmod", Version = "1.0.0", FeatureFlags = (ulong)ModFeatures.SailorsKeepsakes },
            new ModCapabilityEntry { Guid = "com.raddude.hookshangmore", Version = "2.0.0", FeatureFlags = (ulong)ModFeatures.HooksHangMore },
            new ModCapabilityEntry { Guid = "DogEggz.EconomyOverhaul", Version = "1.1.0", FeatureFlags = (ulong)ModFeatures.EconomyOverhaul },
            new ModCapabilityEntry { Guid = "local.sailwind.radio", Version = "1.7.3", FeatureFlags = (ulong)ModFeatures.SailwindRadio },
            new ModCapabilityEntry { Guid = "com.skeptic043.sailwind.custompaintings", Version = "0.2.4", FeatureFlags = (ulong)ModFeatures.CustomPaintings },
        };
        ModCapabilityEntry[] mismatchCaps = new[]
        {
            new ModCapabilityEntry { Guid = "com.nandbrew.boatcolors", Version = "1.0.0", FeatureFlags = (ulong)ModFeatures.BoatColors },
        };

        // HooksHangMore is explicitly required: use the same two-step manifest/proof
        // flow as the game, including for the peer whose changed inventory must be rejected.
        void SendCheckedHello(WorldServerHost host, TestUdpClient client, TestUdpClient other, string name, ModCapabilityEntry[] caps)
        {
            client.AuthRequestedMode = (byte)(1 | HelloExtMsg.ModeFlagModCheck);
            client.SendHello(cfgModel.WorldId, name, host.Checkpoints.TemplateSha256, capabilities: caps);
            PumpUntil(() => client.ReceivedAll.OfType<ModManifestMsg>().Any() || client.WasDisconnected,
                5000, host, client, other, client);
            var offer = client.ReceivedAll.OfType<ModManifestMsg>().SingleOrDefault();
            Assert(offer != null, "Expected HooksHangMore rule profile offer, got: " + client.LastRejectDetail);
            var localSettings = new[] { new ModSetting { Guid = DedicatedManifestMeta.HooksGuid,
                Section = "Settings", Key = "Knife hangs down", Value = "True" } };
            var proof = ModSyncResultMsg.BuildRuleProof(offer.Settings, guid => ModCatalog.RuleDigest(guid, localSettings), out string problem);
            Assert(problem == null && proof?.Length == 1 && proof[0].ModGuid == ModSyncResultMsg.RuleProofPrefix + DedicatedManifestMeta.HooksGuid,
                "The peer must prove its actual HooksHangMore rule before continuing: " + problem);
            client.Send(new ModSyncResultMsg { Decision = ModSyncDecision.Proceed, ClientModApis = proof });
        }

        string worldDir = Path.Combine(tempRoot, "compat-sidecars-world");
        using (var t1 = new LiteNetLibWorldTransport(10, 10000))
        {
            t1.LanHostProvider = () => new LanHost
            {
                SessionId = 999UL,
                ProtocolVersion = Protocol.Version,
                ModVersion = "test",
                HostName = "EmbeddedBubble",
                Players = 1,
                MaxPlayers = 8,
                Accepting = true,
                Port = t1.BoundPort,
                IsDedicated = true,
            };
            Assert(t1.Start("127.0.0.1", 0, 16), "t1 bind failed");
            int port1 = t1.BoundPort;

            using (var host1 = new WorldServerHost(worldDir, t1, ServerConfig.FromJson(cfgModel.ToJson())))
            using (var cBad = new TestUdpClient())
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            using (var probe = new LanQueryProbe())
            {
                // Verify LAN Beacon responder on LiteNetLibWorldTransport
                Assert(probe.Start(), "LAN query probe failed to start");
                probe.SendQuery(port1);
                var swLan = Stopwatch.StartNew();
                while (probe.Reply == null && swLan.ElapsedMilliseconds < 2000)
                {
                    host1.Tick(host1.ClockMs);
                    probe.Net.PollEvents();
                    Thread.Sleep(10);
                }
                Assert(probe.Reply != null && probe.Reply.HostName == "EmbeddedBubble" && probe.Reply.ProtocolVersion == Protocol.Version && probe.Reply.IsDedicated,
                    "Expected valid dedicated LAN beacon reply from LiteNetLibWorldTransport");

                // RequiredModGuids rejects peer missing required mod
                cBad.Connect(port1, cfgModel.WorldId, "MissingReq");
                PumpUntil(() => cBad.Peer != null && cBad.Peer.ConnectionState == ConnectionState.Connected, 3000, host1, cBad, c1, c2);
                cBad.SendHello(cfgModel.WorldId, "MissingReq", host1.Checkpoints.TemplateSha256, capabilities: mismatchCaps);
                PumpUntil(() => cBad.WasDisconnected, 3000, host1, cBad, c1, c2);
                Assert(cBad.AssignedNetId == 0u && cBad.LastRejectReason == RejectReason.ModVersionMismatch &&
                       cBad.LastRejectDetail.Contains(DedicatedManifestMeta.HooksGuid), "Peer must be rejected for the missing required mod: " + cBad.LastRejectDetail);

                // Client 1 pins capabilities
                c1.Connect(port1, cfgModel.WorldId, "ModHost");
                PumpUntil(() => c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected, 3000, host1, c1, c2, c1);
                SendCheckedHello(host1, c1, c2, "ModHost", fullCaps);
                PumpUntil(() => c1.BootstrapEnds == 1, 5000, host1, c1, c2, c1);
                c1.Send(new ClientBootstrapReadyMsg { SessionId = 1, AppliedBaselineTick = c1.BaselineTick, SceneLoadOk = true });
                PumpUntil(() => c1.SpawnGrants == 1 && c1.CatchUpBarriers == 3, 5000, host1, c1, c2, c1);
                c1.Send(new CatchUpAckMsg { SubscriptionId = c1.SubscriptionId, LastSeq = 3 });
                PumpUntil(() => host1.PlayingCount == 1, 5000, host1, c1, c2, c1);
                Assert(host1.ModCompat.TryGetPinnedCapabilities(out var pinned) && pinned.Length == 7,
                    "Expected PinFirstClientMods to capture all 7 capabilities");
                Assert((host1.ModCompat.GetEffectiveModFeatures() & (ModFeatures.SailwindRadio | ModFeatures.CustomPaintings)) ==
                       (ModFeatures.SailwindRadio | ModFeatures.CustomPaintings),
                    "Expected pinned EffectiveModFeatures to retain 64-bit SailwindRadio and CustomPaintings bits");

                // Client 2 with matching capabilities joins cleanly
                c2.Connect(port1, cfgModel.WorldId, "ModJoiner");
                PumpUntil(() => c2.Peer != null && c2.Peer.ConnectionState == ConnectionState.Connected, 3000, host1, c1, c2, c1);
                SendCheckedHello(host1, c2, c1, "ModJoiner", fullCaps);
                PumpUntil(() => c2.BootstrapEnds == 1, 5000, host1, c1, c2, c2);
                c2.Send(new ClientBootstrapReadyMsg { SessionId = 2, AppliedBaselineTick = c2.BaselineTick, SceneLoadOk = true });
                PumpUntil(() => c2.SpawnGrants == 1 && c2.CatchUpBarriers == 3, 5000, host1, c1, c2, c2);
                c2.Send(new CatchUpAckMsg { SubscriptionId = c2.SubscriptionId, LastSeq = 3 });
                PumpUntil(() => host1.PlayingCount == 2, 5000, host1, c1, c2, c2);

                // Client 1 sends compat mod state updates -> replicated to c2 & stored in sidecars
                byte[] sampleImage = Encoding.UTF8.GetBytes("PNG-FAKE-PAYLOAD-64BIT-TEST-" + new string('A', 200));
                byte[] sampleImageHash;
                using (var sha = System.Security.Cryptography.SHA256.Create())
                    sampleImageHash = sha.ComputeHash(sampleImage);

                c1.Send(new BoatColorStateMsg { Key = "boat:1", R = 0.25f, G = 0.5f, B = 0.75f, A = 1f });
                c1.Send(new SailPaintMsg { BaselineEnd = false, Key = "mast:0", Paint = "crimson_sun" });
                c1.Send(new KeepsakeStateMsg { Kind = KeepsakeKind.RackAttach, HolderInstanceId = 55, ItemInstanceId = 66, Slot = 1, Flag = true });
                c1.Send(new HookAttachmentMsg { Kind = HookAttachmentKind.Item, Attached = true, BoatIndex = 1, HookId = 77, HookPrefab = 88, ItemId = 99, ItemPrefab = 100 });
                c1.Send(new FinancedCargoMsg { Enabled = true, InstanceIds = new[] { 42, 43 } });
                c1.Send(new OfficeStateMsg { Data = new byte[] { 7, 8, 9, 10 } });
                c1.Send(new RadioStateMsg
                {
                    ActiveRadioId = 42,
                    Title = "High Seas",
                    Artist = "Crew",
                    Album = "Live",
                    Devices = new[] { new RadioDeviceEntry { InstanceId = 42, Flags = RadioDeviceFlags.Powered | RadioDeviceFlags.SpeakerEnabled, Volume = 0.8f, LocalVolume = 0.6f, Bass = 0.5f, StackedKinds = Array.Empty<byte>() } },
                });
                c1.Send(new PaintingStateMsg
                {
                    InstanceId = 808,
                    PrefabIndex = 310,
                    HasPicture = true,
                    ImageHash = sampleImageHash,
                    Format = PaintingImageFormat.Png,
                    FitMode = 1,
                    Background = "#102030",
                    Rotation = 90,
                    Filter = 1,
                });

                PumpUntil(() => c1.ReceivedAll.OfType<PaintingImageRequestMsg>().Any(r => r.ImageHash != null && r.ImageHash.SequenceEqual(sampleImageHash)),
                    5000, host1, c1, c2, c2);
                c1.Send(new PaintingImageChunkMsg
                {
                    ImageHash = sampleImageHash,
                    Format = PaintingImageFormat.Png,
                    TotalBytes = sampleImage.Length,
                    ChunkIndex = 0,
                    ChunkCount = 1,
                    Data = sampleImage,
                });

                PumpUntil(() =>
                    c2.ReceivedAll.OfType<BoatColorStateMsg>().Any(m => m.Key == "boat:1") &&
                    c2.ReceivedAll.OfType<SailPaintMsg>().Any(m => !m.BaselineEnd && m.Key == "mast:0") &&
                    c2.ReceivedAll.OfType<KeepsakeStateMsg>().Any(m => m.HolderInstanceId == 55) &&
                    c2.ReceivedAll.OfType<HookAttachmentMsg>().Any(m => m.HookId == 77) &&
                    c2.ReceivedAll.OfType<FinancedCargoMsg>().Any(m => m.Enabled && m.InstanceIds.Length == 2) &&
                    c2.ReceivedAll.OfType<OfficeStateMsg>().Any(m => m.Data.Length == 4) &&
                    c2.ReceivedAll.OfType<RadioStateMsg>().Any(m => m.ActiveRadioId == 42) &&
                    c2.ReceivedAll.OfType<PaintingStateMsg>().Any(m => m.InstanceId == 808 && m.HasPicture),
                    5000, host1, c1, c2, c2);

                c2.Send(new PaintingImageRequestMsg { ImageHash = sampleImageHash });
                PumpUntil(() => c2.ReceivedAll.OfType<PaintingImageChunkMsg>().Any(c => c.ChunkIndex == 0 && c.Data != null && c.Data.SequenceEqual(sampleImage)),
                    5000, host1, c1, c2, c2);

                // Verify remote WorldAdmin auth token gate over UDP
                c1.ReceivedAdminReplies.Clear();
                c1.Send(new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.StatusQuery, Payload = Encoding.UTF8.GetBytes("badtoken") });
                PumpUntil(() => c1.ReceivedAdminReplies.Count == 1, 3000, host1, c1, c2, c1);
                Assert(c1.ReceivedAdminReplies[0].Contains("Unauthorized"), "Expected unauthenticated admin rejection: " + c1.ReceivedAdminReplies[0]);

                c1.Send(new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.StatusQuery, Payload = Encoding.UTF8.GetBytes("token:secret-admin-42\n") });
                PumpUntil(() => c1.ReceivedAdminReplies.Count == 2, 3000, host1, c1, c2, c1);
                Assert(c1.ReceivedAdminReplies[1].Contains("Playing=2"), "Expected valid admin token reply with Playing=2, got: " + c1.ReceivedAdminReplies[1]);

                host1.DrainAndSave();
            }
        }

        // 2. Restart WorldServerHost from disk -> pinned caps & persisted mod sidecars survive reload,
        // mismatched client still rejected, matching client receives full baseline BEFORE SpawnGrant!
        using (var t2 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t2.Start("127.0.0.1", 0, 16), "t2 bind failed");
            int port2 = t2.BoundPort;

            using (var host2 = new WorldServerHost(worldDir, t2, ServerConfig.FromJson(cfgModel.ToJson())))
            using (var cLateMismatch = new TestUdpClient())
            using (var cLateMatch = new TestUdpClient())
            using (var dummy = new TestUdpClient())
            {
                Assert(host2.ModCompat.TryGetPinnedCapabilities(out var reloadedPinned) && reloadedPinned.Length == 7,
                    "Expected pinned capabilities to survive server restart");
                Assert((host2.ModCompat.GetEffectiveModFeatures() & (ModFeatures.SailwindRadio | ModFeatures.CustomPaintings)) ==
                       (ModFeatures.SailwindRadio | ModFeatures.CustomPaintings),
                    "Expected 64-bit CustomPaintings & SailwindRadio pinned flags to survive SMC2 restart");

                cLateMismatch.Connect(port2, cfgModel.WorldId, "LateMismatch");
                PumpUntil(() => cLateMismatch.Peer != null && cLateMismatch.Peer.ConnectionState == ConnectionState.Connected,
                    3000, host2, cLateMismatch, cLateMatch, dummy);
                var extraCaps = fullCaps.Concat(new[] { new ModCapabilityEntry { Guid = "com.raddude.climate", Version = "1.0.0", FeatureFlags = (ulong)ModFeatures.Climate } }).ToArray();
                SendCheckedHello(host2, cLateMismatch, dummy, "LateMismatch", extraCaps);
                PumpUntil(() => cLateMismatch.WasDisconnected, 3000, host2, cLateMismatch, cLateMatch, dummy);
                Assert(cLateMismatch.AssignedNetId == 0u && cLateMismatch.LastRejectReason == RejectReason.ModVersionMismatch &&
                       cLateMismatch.LastRejectDetail.Contains("com.raddude.climate"), "Extra pinned-mode mod must be rejected after restart: " + cLateMismatch.LastRejectDetail);

                cLateMatch.Connect(port2, cfgModel.WorldId, "LateMatch");
                PumpUntil(() => cLateMatch.Peer != null && cLateMatch.Peer.ConnectionState == ConnectionState.Connected,
                    3000, host2, cLateMatch, dummy, cLateMatch);
                SendCheckedHello(host2, cLateMatch, dummy, "LateMatch", fullCaps);
                PumpUntil(() => cLateMatch.BootstrapEnds == 1, 5000, host2, cLateMatch, dummy, cLateMatch);

                cLateMatch.Send(new ClientBootstrapReadyMsg { SessionId = 1, AppliedBaselineTick = cLateMatch.BaselineTick, SceneLoadOk = true });
                PumpUntil(() => cLateMatch.SpawnGrants == 1 && cLateMatch.CatchUpBarriers == 3,
                    5000, host2, cLateMatch, dummy, cLateMatch);

                int spawnIdx = cLateMatch.ReceivedTypes.IndexOf(MsgType.SpawnGrant);
                int lastBarrierIdx = cLateMatch.ReceivedTypes.LastIndexOf(MsgType.CatchUpBarrier);
                int boatColorIdx = cLateMatch.ReceivedTypes.IndexOf(MsgType.BoatColorState);
                int sailPaintDataIdx = cLateMatch.ReceivedAll.FindIndex(m => m is SailPaintMsg sp && !sp.BaselineEnd && sp.Key == "mast:0");
                int sailPaintEndIdx = cLateMatch.ReceivedAll.FindIndex(m => m is SailPaintMsg sp && sp.BaselineEnd);
                int keepsakeIdx = cLateMatch.ReceivedTypes.IndexOf(MsgType.KeepsakeState);
                int financedIdx = cLateMatch.ReceivedTypes.IndexOf(MsgType.FinancedCargo);
                int officeIdx = cLateMatch.ReceivedTypes.IndexOf(MsgType.OfficeState);
                int paintingIdx = cLateMatch.ReceivedTypes.IndexOf(MsgType.PaintingState);
                int maxIdx = Math.Max(spawnIdx, lastBarrierIdx);

                Assert(spawnIdx > 0 && lastBarrierIdx > 0 &&
                       boatColorIdx >= 0 && boatColorIdx < spawnIdx &&
                       sailPaintDataIdx >= 0 && sailPaintEndIdx > sailPaintDataIdx &&
                       keepsakeIdx >= 0 && keepsakeIdx < spawnIdx &&
                       financedIdx >= 0 && financedIdx < maxIdx &&
                       officeIdx >= 0 && officeIdx < maxIdx &&
                       paintingIdx >= 0 && paintingIdx < spawnIdx,
                    $"Expected persisted sidecars and SailPaint BaselineEnd before CatchUpBarriers/SpawnGrant (spawn={spawnIdx}, barrier={lastBarrierIdx}, color={boatColorIdx}, sp={sailPaintDataIdx}..{sailPaintEndIdx}, keep={keepsakeIdx}, fin={financedIdx}, off={officeIdx}, paint={paintingIdx})");

                host2.DrainAndSave();
            }
        }
    }

    private static void TestCycle1HardeningAndCompatSecurity(string tempRoot)
    {
        // 1. Empty capabilities -> no gameplay features (transport offer only); spoofed GUID flags -> clamped; PublicEndpoint & SharedCrewWalletDefault
        string emptyWorldDir = Path.Combine(tempRoot, "cycle1-empty-caps");
        var emptyCfg = new ServerConfig
        {
            WorldId = "cycle1-empty-world",
            WorldName = "Cycle1Empty",
            Port = 0,
            PublicEndpoint = "play.example.com",
            SharedCrewWalletDefault = true,
        };
        var capEmpty = new CapturingTransport();
        using (var hostEmpty = new WorldServerHost(emptyWorldDir, capEmpty, emptyCfg))
        {
            hostEmpty.OnPeerConnected(10u, "203.0.113.10:5000");
            void SendEmptyHost(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                hostEmpty.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }
            var cidEmpty = IdentityCrypto.GenerateIdentity();
            Guid pidEmpty = IdentityCrypto.DerivePlayerId(cidEmpty.PublicKey);
            SendEmptyHost(10u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = emptyCfg.WorldId,
                PlayerName = "EmptyCapPlayer",
                IdentityPubKey = cidEmpty.PublicKey,
            });
            var ack0 = capEmpty.Sent.LastOrDefault(p => p.SessionId == 10u && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            Assert(ack0 != null, "Expected Mode 0 HelloExtAck");
            byte[] h = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, emptyCfg.WorldId, cidEmpty.PublicKey, ack0.ChallengeOrAck);
            SendEmptyHost(10u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = emptyCfg.WorldId,
                PlayerName = "EmptyCapPlayer",
                IdentityPubKey = cidEmpty.PublicKey,
                AuthSignature = IdentityCrypto.Sign(cidEmpty.PrivateKey, h),
                CachedTemplateSha256 = hostEmpty.Checkpoints.TemplateSha256,
                Capabilities = Array.Empty<ModCapabilityEntry>(),
            });
            var ack1 = capEmpty.Sent.LastOrDefault(p => p.SessionId == 10u && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
            Assert(ack1 != null && ack1.EffectiveModFeatures == HelloExtMsg.LegacyRefitReceiptOffer &&
                hostEmpty.SessionsByIdInternal[10u].ModFeatures == ModFeatures.None,
                "Expected empty capabilities to yield only the transport offer and no gameplay features, got " + (ack1?.EffectiveModFeatures.ToString() ?? "null"));
            Assert(ack1.PublicEndpoint == "play.example.com",
                "Expected HelloExtAck.PublicEndpoint='play.example.com', got '" + ack1.PublicEndpoint + "'");
            Assert(hostEmpty.Database.Players.TryGetValue(pidEmpty, out var emptyPr) &&
                   hostEmpty.Database.Crews.TryGetValue(emptyPr.CrewId, out var emptyCrew) &&
                   emptyCrew.UseSharedTreasury,
                "Expected new player's crew to inherit SharedCrewWalletDefault=true");

            // BuildJoinBootstrapRaw(fullWorldExport: true) preserves distant (>15 km) world items
            uint farItemId = hostEmpty.Database.AllocateItemId();
            hostEmpty.Database.Items[farItemId] = new ItemRecord
            {
                ItemId = farItemId,
                PrefabIndex = 5,
                Placement = ItemPlacementKind.WorldShore,
                LocalPos = new Vector3(50000f, 1f, 50000f),
                Health = 1f,
                Amount = 1f,
            };
            JoinBootstrapData filtered = JoinBootstrapCodec.Decode(hostEmpty.Database.BuildJoinBootstrapRaw(pidEmpty, hostEmpty.Database.ServerTick, fullWorldExport: false));
            JoinBootstrapData fullExport = JoinBootstrapCodec.Decode(hostEmpty.Database.BuildJoinBootstrapRaw(pidEmpty, hostEmpty.Database.ServerTick, fullWorldExport: true));
            Assert(!filtered.Items.Any(i => i.ItemId == farItemId), "Normal join bootstrap must filter >15km world item");
            Assert(fullExport.Items.Any(i => i.ItemId == farItemId), "fullWorldExport=true bootstrap must keep >15km world item");
        }

        // 2. 3-peer bubble hardening: ModCapabilityMap clamp, ThrowHook lease release, Postal/SailDmg unicast,
        // GameplayNotice unicast, BubbleEpoch mismatch drop, Leopard scoped sidecar before BubbleAssign, EconomyAuthority failover
        string worldDir = Path.Combine(tempRoot, "cycle1-bubble-hardening");
        var cfg = new ServerConfig
        {
            WorldId = "cycle1-bubble-world",
            WorldName = "Cycle1Bubble",
            Port = 0,
        };
        var cap = new CapturingTransport();
        using (var host = new WorldServerHost(worldDir, cap, cfg))
        {
            var id1 = IdentityCrypto.GenerateIdentity();
            var id2 = IdentityCrypto.GenerateIdentity();
            var id3 = IdentityCrypto.GenerateIdentity();
            Guid p1Id = IdentityCrypto.DerivePlayerId(id1.PublicKey);
            Guid p2Id = IdentityCrypto.DerivePlayerId(id2.PublicKey);
            Guid p3Id = IdentityCrypto.DerivePlayerId(id3.PublicKey);

            foreach (Guid pid in new[] { p1Id, p2Id, p3Id })
            {
                var rec = host.Database.GetOrCreatePlayer(pid, "Crew", "");
                rec.SupportKind = SupportAnchorKind.Shore;
                rec.SupportPos = new Vector3(0f, 0f, 0f);
            }

            ModCapabilityEntry[] caps = new[]
            {
                new ModCapabilityEntry { Guid = "com.example.spoofed", FeatureFlags = 0xFFFFFFFFFFFFFFFFUL },
                new ModCapabilityEntry { Guid = "com.nandbrew.boatcolors", FeatureFlags = 0xFFFFFFFFFFFFFFFFUL },
                new ModCapabilityEntry { Guid = "vikingdmike.grapplinghook", FeatureFlags = (ulong)ModFeatures.ThrowingHooks },
                new ModCapabilityEntry { Guid = "kap.saildamage", FeatureFlags = (ulong)ModFeatures.SailDamage },
                new ModCapabilityEntry { Guid = "com.DogEggz.postalexpansion", FeatureFlags = (ulong)ModFeatures.PostalExpansion },
                new ModCapabilityEntry { Guid = "com.winter.leopard", FeatureFlags = (ulong)ModFeatures.Leopard },
                new ModCapabilityEntry { Guid = "local.sailwind.radio", FeatureFlags = (ulong)ModFeatures.SailwindRadio },
                new ModCapabilityEntry { Guid = "com.skeptic043.sailwind.custompaintings", FeatureFlags = (ulong)ModFeatures.CustomPaintings },
            };
            ModFeatures expectedMask = ModFeatures.BoatColors | ModFeatures.ThrowingHooks | ModFeatures.SailDamage |
                                      ModFeatures.PostalExpansion | ModFeatures.Leopard |
                                      ModFeatures.SailwindRadio | ModFeatures.CustomPaintings;

            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            uint Auth(uint sid, ClientIdentity cid, string name)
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
                var ack0 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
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
                    Capabilities = caps,
                });
                var ack1 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
                Assert(ack1 != null && ack1.EffectiveModFeatures == ((ulong)expectedMask | HelloExtMsg.LegacyRefitReceiptOffer) &&
                    host.SessionsByIdInternal[sid].ModFeatures == expectedMask,
                    "Expected ModCapabilityMap clamp to yield only the transport offer and exact gameplay mask " + expectedMask + ", got " + (ModFeatures)(ack1?.EffectiveModFeatures ?? 0UL));
                SendMsg(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendMsg(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                Assert(barrier != null, "Expected CatchUpBarrier for " + sid);
                SendMsg(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                return ack1.AssignedNetId;
            }

            // Leopard state is vessel-scoped. The leader must actually simulate the named hull.
            var leopard = host.Database.AddStarterVessel(207, Vector3.zero);
            uint net1 = Auth(50u, id1, "PeerA");
            uint net2 = Auth(51u, id2, "PeerB");
            var bubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.MemberNetIds.Contains(net1));
            Assert(bubble.SimulatedBoatIndices.Contains(leopard.BoatIndex), "Fixture leader must simulate the Leopard");
            uint leaderNet = bubble.LeaderNetId;
            uint leaderSid = leaderNet == net1 ? 50u : 51u;
            uint requesterSid = leaderSid == 50u ? 51u : 50u;
            uint requesterNet = leaderSid == 50u ? net2 : net1;

            // Seed bubble-scoped LeopardState from leader BEFORE third peer joins, then verify 3rd peer receives it before BubbleAssign
            SendMsg(leaderSid, new LeopardStateMsg { BoatIndex = leopard.BoatIndex, Kind = LeopardEventKind.GunportState, Flag = true, Index = 1 });
            uint net3 = Auth(52u, id3, "PeerC");
            uint bystanderSid = 52u;
            uint bystanderNet = net3;

            int thirdLeopardIdx = cap.Sent.FindLastIndex(p => p.SessionId == bystanderSid && p.Msg is LeopardStateMsg lm &&
                                                             lm.BoatIndex == leopard.BoatIndex && lm.Kind == LeopardEventKind.Snapshot && (lm.Index & 2) != 0);
            int thirdSpawnIdx = cap.Sent.FindLastIndex(p => p.SessionId == bystanderSid && p.Msg is SpawnGrantMsg);
            Assert(thirdLeopardIdx >= 0 && thirdSpawnIdx >= 0 && thirdLeopardIdx < thirdSpawnIdx,
                $"Expected Leopard baseline before SpawnGrant on join (leopard={thirdLeopardIdx}, spawn={thirdSpawnIdx})");

            // Check EconomyAuthority was pushed on join (before clearing cap.Sent for runtime merge test)
            uint ecoNet = host.ModCompat.PrimaryEconomyNetId;
            Assert(ecoNet != 0u, "Expected PrimaryEconomyNetId elected");
            uint ecoSid = ecoNet == net1 ? 50u : (ecoNet == net2 ? 51u : 52u);
            Assert(cap.Sent.Any(p => p.SessionId == ecoSid && p.Msg is WorldAdminEnvelopeMsg a &&
                                     a.SubType == (ushort)WorldAdminSubType.EconomyAuthority &&
                                     a.Payload != null && a.Payload.Length == 1 && a.Payload[0] == 1),
                "Expected EconomyAuthority=[1] notification for primary economy session");

            // Also verify runtime bubble merge while Playing delivers BubbleAssignMsg BEFORE SendBubbleScopedSidecars
            // so client OnLeaderChanged/Reset() runs first and does not wipe fresh sidecars.
            var id4 = IdentityCrypto.GenerateIdentity();
            Guid p4Id = IdentityCrypto.DerivePlayerId(id4.PublicKey);
            var rec4 = host.Database.GetOrCreatePlayer(p4Id, "PeerD", "");
            rec4.SupportKind = SupportAnchorKind.Shore;
            rec4.SupportPos = new Vector3(4000f, 0f, 0f);
            uint net4 = Auth(53u, id4, "PeerD");
            Assert(host.Sessions.ById[53u].Routing.BubbleId != host.Sessions.ById[leaderSid].Routing.BubbleId,
                "The fourth peer must start in a different bubble before the merge");
            cap.Sent.Clear();
            SendMsg(53u, new PlayerStateMsg { NetId = net4, Frame = CoordFrame.World, Pos = new Vector3(5f, 0f, 0f), Rot = Quaternion.identity, Vel = Vector3.zero });
            long mergeMs = host.ClockMs + 500L;
            host.Tick(mergeMs);
            host.Tick(mergeMs + 500L);
            int mergeAssignIdx = cap.Sent.FindLastIndex(p => p.SessionId == 53u && p.Msg is BubbleAssignMsg);
            int mergeLeopardIdx = cap.Sent.FindLastIndex(p => p.SessionId == 53u && p.Msg is LeopardStateMsg lm &&
                                                             lm.BoatIndex == leopard.BoatIndex && lm.Kind == LeopardEventKind.Snapshot && (lm.Index & 2) != 0);
            Assert(mergeAssignIdx >= 0 && mergeLeopardIdx > mergeAssignIdx,
                $"Expected BubbleAssign before SendBubbleScopedSidecars LeopardState on runtime merge (assign={mergeAssignIdx}, leopard={mergeLeopardIdx})");
            host.OnPeerDisconnected(53u, "merge-check-done");
            host.Tick(mergeMs + 1000L);

            // Spoofed RelayStampedEnvelope from client rejected at direction gate
            var staleWriter = new NetDataWriter();
            new ControlEventMsg { BoatIndex = 0, LayoutHash = 1u, Generation = 1u, Index = 1, Kind = InteractKind.Activate }.Serialize(staleWriter);
            long dropsBefore = host.RejectedByDirectionGateCount;
            cap.Sent.Clear();
            SendMsg(requesterSid, new RelayStampedEnvelopeMsg
            {
                BubbleId = bubble.BubbleId,
                BubbleEpoch = bubble.BubbleEpoch + 77u,
                TrueSenderNetId = requesterNet,
                InnerMsgType = MsgType.ControlEvent,
                InnerPayload = staleWriter.CopyData(),
            });
            Assert(host.RejectedByDirectionGateCount > dropsBefore && !cap.Sent.Any(p => p.SessionId == leaderSid),
                "Spoofed RelayStampedEnvelope must be rejected at direction gate");

            // GameplayNotice unicast to target NetId
            cap.Sent.Clear();
            SendMsg(leaderSid, new GameplayNoticeMsg { Kind = GameplayNoticeKind.SleepStarted, ActorNetId = requesterNet, Detail = "nap" });
            Assert(cap.Sent.Any(p => p.SessionId == requesterSid && p.Msg is GameplayNoticeMsg gn && gn.Detail == "nap"),
                "Expected requester to receive GameplayNotice unicast");
            Assert(!cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is GameplayNoticeMsg),
                "Bystander must not receive unicast GameplayNotice");

            // PostalBoardRequest & reply unicast ONLY to requester
            cap.Sent.Clear();
            SendMsg(requesterSid, new PostalBoardRequestMsg { Request = 99u, Port = 1, Page = 0, Tab = 0 });
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.PostalBoardRequest),
                "Expected leader to receive PostalBoardRequest");
            SendMsg(leaderSid, new PostalBoardMsg
            {
                Address = new PostalBoardRequestMsg { Request = 99u, Port = 1, Page = 0, Tab = 0 },
                Total = 2,
                Offers = new MissionJournalMsg { Missions = Array.Empty<MissionEntry>() },
            });
            Assert(cap.Sent.Any(p => p.SessionId == requesterSid && p.Msg is PostalBoardMsg pb && pb.Total == 2),
                "Expected requester to receive PostalBoard reply");
            Assert(!cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is PostalBoardMsg),
                "Bystander must not receive PostalBoard unicast reply");

            // Concurrent PostalBoardRequest with identical per-client request ID must route FIFO to both callers
            cap.Sent.Clear();
            SendMsg(requesterSid, new PostalBoardRequestMsg { Request = 77u, Port = 1, Page = 0, Tab = 0 });
            SendMsg(bystanderSid, new PostalBoardRequestMsg { Request = 77u, Port = 2, Page = 0, Tab = 0 });
            SendMsg(leaderSid, new PostalBoardMsg
            {
                Address = new PostalBoardRequestMsg { Request = 77u, Port = 1, Page = 0, Tab = 0 },
                Total = 11,
                Offers = new MissionJournalMsg { Missions = Array.Empty<MissionEntry>() },
            });
            SendMsg(leaderSid, new PostalBoardMsg
            {
                Address = new PostalBoardRequestMsg { Request = 77u, Port = 2, Page = 0, Tab = 0 },
                Total = 22,
                Offers = new MissionJournalMsg { Missions = Array.Empty<MissionEntry>() },
            });
            Assert(cap.Sent.Any(p => p.SessionId == requesterSid && p.Msg is PostalBoardMsg pb1 && pb1.Total == 11) &&
                   cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is PostalBoardMsg pb2 && pb2.Total == 22),
                "Expected colliding Request IDs in same bubble to deliver FIFO to both requester and bystander");

            // SailDamage RepairAck unicast ONLY to requester
            cap.Sent.Clear();
            float[] dmgVals = new float[] { 0.1f, 0f, 0f, 0f, 0f, 0f };
            SendMsg(requesterSid, new SailDamageMsg
            {
                ReplaceAll = false,
                Entries = new[] { new SailDamageEntry { Key = "sail0", Values = dmgVals } },
            });
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.SailDamage),
                "Expected leader to receive SailDamage delta from requester");
            SendMsg(leaderSid, new SailDamageMsg
            {
                ReplaceAll = false,
                RepairAck = true,
                Entries = new[] { new SailDamageEntry { Key = "sail0", Values = dmgVals } },
            });
            Assert(cap.Sent.Any(p => p.SessionId == requesterSid && p.Msg is SailDamageMsg sd && sd.RepairAck),
                "Expected requester to receive SailDamage RepairAck unicast");
            Assert(!cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is SailDamageMsg),
                "Bystander must not receive requester's SailDamage RepairAck unicast");

            // ThrowingHookPull lease update + release synthesis on disconnect
            cap.Sent.Clear();
            SendMsg(requesterSid, new ThrowingHookPullMsg
            {
                Kind = ThrowingHookPullKind.Update,
                InstanceId = 700,
                PrefabIndex = 12,
                HandReal = new Vector3(1f, 2f, 3f),
                RopeLength = 3.5f,
            });
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ThrowingHookPull),
                "Expected leader to receive ThrowingHookPull Update envelope");
            Assert(!cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is ThrowingHookPullMsg),
                "Bystander must not receive requester's ThrowingHookPull Update");

            // Foreign contender on same (InstanceId, PrefabIndex) receives Release directly while requester's lease stays alive
            cap.Sent.Clear();
            SendMsg(bystanderSid, new ThrowingHookPullMsg
            {
                Kind = ThrowingHookPullKind.Update,
                InstanceId = 700,
                PrefabIndex = 12,
                HandReal = new Vector3(4f, 5f, 6f),
                RopeLength = 2.0f,
            });
            Assert(cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is ThrowingHookPullMsg rel && rel.Kind == ThrowingHookPullKind.Release && rel.InstanceId == 700),
                "Expected contender to be bounced with Release");
            Assert(!cap.Sent.Any(p => p.SessionId == requesterSid && p.Msg is ThrowingHookPullMsg),
                "Active hook lease holder must not be released when a contender tries the same hook");
            Assert(!cap.Sent.Any(p => p.SessionId == leaderSid),
                "Contender rejection must not forward foreign Update to leader");
            AssertThrowingHookLeaderRelease(cap, SendMsg, leaderSid, requesterSid, bystanderSid);

            cap.Sent.Clear();
            host.OnPeerDisconnected(requesterSid, "throw-disconnect");
            host.Tick(host.ClockMs);
            Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env && env.InnerMsgType == MsgType.ThrowingHookPull),
                "Expected leader to receive synthesized ThrowingHookPull Release on requester disconnect");

            // EconomyAuthority failover when primary economy peer disconnects
            if (ecoSid == requesterSid) ecoSid = leaderSid;
            cap.Sent.Clear();
            host.OnPeerDisconnected(ecoSid, "eco-disconnect");
            host.Tick(host.ClockMs);
            uint newEcoNet = host.ModCompat.PrimaryEconomyNetId;
            Assert(newEcoNet != 0u && newEcoNet != ecoNet, "Expected PrimaryEconomyNetId failover to remaining peer");
            uint newEcoSid = newEcoNet == net1 ? 50u : (newEcoNet == net2 ? 51u : 52u);
            Assert(cap.Sent.Any(p => p.SessionId == newEcoSid && p.Msg is WorldAdminEnvelopeMsg a &&
                                     a.SubType == (ushort)WorldAdminSubType.EconomyAuthority &&
                                     a.Payload != null && a.Payload.Length == 1 && a.Payload[0] == 1),
                "Expected remaining peer to receive EconomyAuthority=[1] on failover");
        }
    }

    private sealed class CapturingTransport : IWorldServerTransport, IInMemoryPaidVesselFixtureTransport
    {
        public bool AllowsPaidVesselFixture { get; set; }
        public Action<uint, RejectReason, string> ObserveRefusal;
        public bool CaptureEnvelopePayload { get; set; }
        public struct CapturedPacket { public uint SessionId; public byte Channel; public DeliveryMethod Method; public INetMessage Msg; }
        public readonly List<CapturedPacket> Sent = new List<CapturedPacket>();

        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg)
            => Sent.Add(new CapturedPacket { SessionId = peerSessionId, Channel = channel, Method = method, Msg = msg });

        public void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload)
            => Sent.Add(new CapturedPacket { SessionId = peerSessionId, Channel = channel, Method = method, Msg = new RelayStampedEnvelopeMsg { BubbleId = bubbleId, BubbleEpoch = bubbleEpoch, TrueSenderNetId = senderNetId, InnerMsgType = innerType, InnerPayload = CaptureEnvelopePayload ? innerPayload.ToArray() : Array.Empty<byte>() } });

        public void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload)
            => Sent.Add(new CapturedPacket { SessionId = peerSessionId, Channel = channel, Method = method, Msg = Protocol.ReadBody(msgType, new NetDataReader(payload.Array ?? Array.Empty<byte>(), payload.Offset, payload.Offset + payload.Count)) });

        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail) => ObserveRefusal?.Invoke(peerSessionId, reason, detail);
    }

    private static void PumpTicks(WorldServerHost host, TestUdpClient c1, TestUdpClient c2, TestUdpClient c3, int ticks)
    {
        for (int i = 0; i < ticks; i++)
        {
            host.Tick(host.ClockMs);
            c1.Net.PollEvents();
            c2.Net.PollEvents();
            c3.Net.PollEvents();
            Thread.Sleep(15);
        }
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs, WorldServerHost host, TestUdpClient c1, TestUdpClient c2, TestUdpClient c3, Func<string> diag = null)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Timed out waiting for live UDP condition" + (diag != null ? " (" + diag() + ")" : "") + ".");
            PumpTicks(host, c1, c2, c3, 1);
        }
    }

    private sealed class NullTransport : IWorldServerTransport
    {
        public void SendToPeer(uint peerSessionId, byte channel, DeliveryMethod method, INetMessage msg) { }
        public void SendRawEnvelope(uint peerSessionId, byte channel, DeliveryMethod method, uint bubbleId, uint bubbleEpoch, uint senderNetId, MsgType innerType, ArraySegment<byte> innerPayload) { }
        public void SendRawDirect(uint peerSessionId, byte channel, DeliveryMethod method, MsgType msgType, ArraySegment<byte> payload) { }
        public void DisconnectPeer(uint peerSessionId, RejectReason reason, string detail) { }
    }

    private static void TestRestartResetsStaleLastCheckpointTick(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "restart-tick-world");
        ClientIdentity id = IdentityCrypto.GenerateIdentity();
        var cfg = new ServerConfig { WorldId = "restart-tick-world", Port = 0 };

        ushort targetBoatIdx;
        using (var host1 = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            VesselRecord v = host1.Database.AddStarterVessel(101, new Vector3(10f, 0f, 10f));
            targetBoatIdx = v.BoatIndex;
            v.LastCheckpointTick = 60000L;
            PlayerRecord p = host1.Database.GetOrCreatePlayer(id.PlayerId, "RestartSkipper", "npc:auto|r");
            p.SupportKind = SupportAnchorKind.Shore;
            p.SupportPos = new Vector3(10f, 0f, 10f);
            host1.DrainAndSave();
        }

        var cap = new CapturingTransport();
        using (var host2 = new WorldServerHost(worldDir, cap, cfg))
        {
            Assert(host2.Database.TryGetVesselByBoatIndex(targetBoatIdx, out VesselRecord loadedVessel), "Expected vessel " + targetBoatIdx + " after restart");
            Assert(loadedVessel.LastCheckpointTick == 0L,
                "Expected LastCheckpointTick to reset to 0 on restart, got " + loadedVessel.LastCheckpointTick);

            void SendMsg(uint sid, INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host2.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            host2.Tick(50L);
            host2.OnPeerConnected(70u, "203.0.113.70:5000");
            SendMsg(70u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = cfg.WorldId,
                PlayerName = "RestartSkipper",
                Avatar = "npc:auto|r",
                IdentityPubKey = id.PublicKey,
            });
            var ack0 = cap.Sent.Last(p => p.SessionId == 70u && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, id.PublicKey, ack0.ChallengeOrAck);
            SendMsg(70u, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = cfg.WorldId,
                PlayerName = "RestartSkipper",
                Avatar = "npc:auto|r",
                IdentityPubKey = id.PublicKey,
                AuthSignature = IdentityCrypto.Sign(id.PrivateKey, hash),
                CachedTemplateSha256 = host2.Checkpoints.TemplateSha256,
            });
            SendMsg(70u, new TemplateRequestMsg { TemplateSha256 = host2.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            SendMsg(70u, new ClientBootstrapReadyMsg { SessionId = 70u, AppliedBaselineTick = 0, SceneLoadOk = true });
            var barrier = cap.Sent.Last(p => p.SessionId == 70u && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
            SendMsg(70u, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });

            ActiveBubble bubble = host2.Clusterer.CurrentBubbles.Values.Single();
            Assert(bubble.SimulatedBoatIndices.Contains(targetBoatIdx), "Expected vessel " + targetBoatIdx + " simulated in bubble after restart");

            SendMsg(70u, new BubbleCheckpointMsg
            {
                BubbleId = bubble.BubbleId,
                BubbleEpoch = bubble.BubbleEpoch,
                Tick = 500L,
                Vessels = new[]
                {
                    new VesselCheckpointDto
                    {
                        VesselId = loadedVessel.VesselId,
                        BoatIndex = targetBoatIdx,
                        Generation = loadedVessel.Generation,
                        RealPos = new Vector3(123f, 1.5f, -456f),
                        Rot = Quaternion.identity,
                    }
                },
                SettledItems = Array.Empty<SettledItemPoseDto>(),
            });

            Assert(Math.Abs(loadedVessel.RealPos.x - 123f) < 0.01f && loadedVessel.LastCheckpointTick == 500L,
                "Expected post-restart BubbleCheckpoint (Tick=500) to be accepted instead of dropped by stale LastCheckpointTick");
        }
    }

    private static void TestStarterWorldAndDedicatedRedirect(string tempRoot)
    {
        // 1. Starter worlds seed real Sailwind boat sceneIndices (10 Al'Ankh, 90 Emerald, 40 Aestrin) and persist spawn sidecar
        string starterDir = Path.Combine(tempRoot, "starter-emerald");
        var cfg = new ServerConfig
        {
            WorldId = "starter-emerald-id",
            WorldName = "Emerald Starter",
            StartRegion = 1,
            UseRealStarterWorld = true,
            Port = 0,
        };
        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            t.LanHostProvider = () => new LanHost
            {
                SessionId = LanBeacon.StableSessionId(cfg.WorldId),
                ProtocolVersion = Protocol.Version,
                ModVersion = "0.13.0",
                HostName = cfg.WorldName,
                Players = 0,
                MaxPlayers = 16,
                Accepting = true,
                Port = t.BoundPort,
                IsDedicated = true,
            };
            Assert(t.Start("127.0.0.1", 0, 16), "starter transport bind failed");
            int port = t.BoundPort;

            using (var host = new WorldServerHost(starterDir, t, cfg))
            {
                Assert(host.WorldBootstrapOrigin == "new-world", "Expected new-world origin, got " + host.WorldBootstrapOrigin);
                Assert(host.Database.Vessels.Count == 1 && host.Database.VesselByBoatIndex.ContainsKey(90),
                    "Expected Emerald Kakham (sceneIndex 90) in starter world");
                Assert(Math.Abs(host.Database.TimeOfDay - 10.0f) < 0.01f, "Expected sunny 10:00 TimeOfDay");
                PlayerRecord p = host.Database.GetOrCreatePlayer(Guid.NewGuid(), "EmeraldSailor", "");
                Assert(p.Currencies[1] == 500 && p.CurrentCurrency == 1 && Math.Abs(p.SupportPos.x - 43997.3f) < 1f,
                    "Expected Emerald Crab Beach dock spawn and regional currency");

                // 2. The retired P2P keys get the ordinary refusal: no payload, no session, no redirect
                string rejectMarker = null;
                bool disconnected = false;
                var p2pListener = new EventBasedNetListener();
                p2pListener.PeerDisconnectedEvent += (peer, info) =>
                {
                    disconnected = true;
                    if (info.AdditionalData != null && info.AdditionalData.AvailableBytes >= 2)
                    {
                        MsgType mt = (MsgType)info.AdditionalData.GetByte();
                        if (mt == MsgType.Reject)
                        {
                            var rej = new RejectMsg();
                            rej.Deserialize(info.AdditionalData);
                            rejectMarker = rej.Detail;
                        }
                    }
                };
                var p2pClient = new NetManager(p2pListener) { AutoRecycle = true, IPv6Enabled = false };
                Assert(p2pClient.Start(), "p2pClient start failed");
                try
                {
                    p2pClient.Connect("127.0.0.1", port, "SailwindCoop:142");
                    var sw = Stopwatch.StartNew();
                    while (!disconnected && sw.ElapsedMilliseconds < 3000)
                    {
                        host.Tick(host.ClockMs);
                        p2pClient.PollEvents();
                        Thread.Sleep(10);
                    }
                    Assert(disconnected && rejectMarker == null && host.Sessions.ById.Count == 0,
                        "The retired P2P key must be refused without a payload or a session, got '" + (rejectMarker ?? "<null>") + "'");
                }
                finally
                {
                    p2pClient.Stop();
                }

                // The older lowercase prefix is refused the same way
                rejectMarker = null;
                disconnected = false;
                var legacyClient = new NetManager(p2pListener) { AutoRecycle = true, IPv6Enabled = false };
                Assert(legacyClient.Start(), "legacyClient start failed");
                try
                {
                    legacyClient.Connect("127.0.0.1", port, "sailwind_coop_" + Protocol.Version);
                    var sw = Stopwatch.StartNew();
                    while (!disconnected && sw.ElapsedMilliseconds < 3000)
                    {
                        host.Tick(host.ClockMs);
                        legacyClient.PollEvents();
                        Thread.Sleep(10);
                    }
                    Assert(disconnected && rejectMarker == null && host.Sessions.ById.Count == 0,
                        "The older P2P key must be refused without a payload or a session, got '" + (rejectMarker ?? "<null>") + "'");
                }
                finally
                {
                    legacyClient.Stop();
                }

                host.DrainAndSave();
            }
        }

        // 3. Real UDP passcode rejection delivers RejectReason.SessionLocked in DisconnectInfo.AdditionalData
        string passDir = Path.Combine(tempRoot, "passcode-udp-test");
        var passCfg = new ServerConfig
        {
            WorldId = "passcode-udp-id",
            WorldName = "Passcode Server",
            Passcode = "opensesame",
            UseRealStarterWorld = true,
            Port = 0,
        };
        using (var pt = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(pt.Start("127.0.0.1", 0, 10), "passcode transport start failed");
            using (var passHost = new WorldServerHost(passDir, pt, passCfg))
            {
                RejectReason gotReason = RejectReason.None;
                string gotDetail = "";
                bool passDisc = false;
                ClientIdentity cid = IdentityCrypto.GenerateIdentity();
                var secure = new SecureTestHandshake();
                var cListener = new EventBasedNetListener();
                cListener.PeerConnectedEvent += p =>
                {
                    p.Send(Protocol.Write(new HelloExtMsg
                    {
                        ProtocolVersion = Protocol.Version,
                        RequestedMode = 0,
                        WorldId = passCfg.WorldId,
                        PlayerName = "NoPass",
                        IdentityPubKey = cid.PublicKey,
                    }), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
                };
                cListener.NetworkReceiveEvent += (p, reader, chNum, method) =>
                {
                    try
                    {
                        if (reader.AvailableBytes < 1) return;
                        MsgType mt = Protocol.PeekType(reader);
                        INetMessage message = Protocol.ReadBody(mt, reader);
                        if (!secure.TryHandle(p, message) && message is HelloExtAckMsg ack && ack.Mode == 0)
                        {
                            byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, passCfg.WorldId, cid.PublicKey, ack.ChallengeOrAck);
                            p.Send(Protocol.Write(new HelloExtMsg
                            {
                                ProtocolVersion = Protocol.Version,
                                RequestedMode = 1,
                                WorldId = passCfg.WorldId,
                                PlayerName = "NoPass",
                                IdentityPubKey = cid.PublicKey,
                                AuthSignature = IdentityCrypto.Sign(cid.PrivateKey, hash),
                            }), PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered);
                        }
                    }
                    finally { reader.Recycle(); }
                };
                cListener.PeerDisconnectedEvent += (peer, info) =>
                {
                    passDisc = true;
                    if (info.AdditionalData != null && info.AdditionalData.AvailableBytes >= 2)
                    {
                        if ((MsgType)info.AdditionalData.GetByte() == MsgType.Reject)
                        {
                            var rej = new RejectMsg();
                            rej.Deserialize(info.AdditionalData);
                            gotReason = rej.Reason;
                            gotDetail = rej.Detail ?? "";
                        }
                    }
                };
                var udpClient = new NetManager(cListener, secure.Layer) { AutoRecycle = true, ChannelsCount = PeerExt.ChannelCount, IPv6Enabled = false };
                Assert(udpClient.Start(), "udpClient start failed");
                try
                {
                    udpClient.Connect("127.0.0.1", pt.BoundPort, LiteNetLibWorldTransport.ConnectionKey);
                    var sw = Stopwatch.StartNew();
                    while (!passDisc && sw.ElapsedMilliseconds < 4000)
                    {
                        passHost.Tick(passHost.ClockMs);
                        udpClient.PollEvents();
                        Thread.Sleep(10);
                    }
                    Assert(passDisc && gotReason == RejectReason.SessionLocked &&
                           gotDetail.IndexOf("passcode", StringComparison.OrdinalIgnoreCase) >= 0,
                        "Expected DisconnectInfo.AdditionalData RejectReason.SessionLocked passcode prompt, got reason=" + gotReason + " detail=" + gotDetail);
                }
                finally
                {
                    udpClient.Stop();
                }
            }
        }

        // Reload starter world and confirm world_spawn sidecar restored StartRegion and DefaultSpawnPos
        using (var hostReloaded = new WorldServerHost(starterDir, new NullTransport(), cfg))
        {
            Assert(hostReloaded.Database.StartRegion == 1 && Math.Abs(hostReloaded.Database.DefaultSpawnPos.x - 43997.3f) < 1f,
                "Expected world_spawn sidecar to restore StartRegion=1 and DefaultSpawnPos after server restart");
        }
    }

    private static void TestAdjacentConfigAndOneClickWorldCreation(string tempRoot)
    {
        // 0. Minecraft-style first-launch compact config creation (15 essential fields, no internal clutter)
        string freshRoot = Path.Combine(tempRoot, "fresh-first-launch");
        string freshConfigPath = Path.Combine(freshRoot, "server.config.json");
        ServerConfig freshCfg = ServerConfig.LoadOrCreateFromFile(freshConfigPath, out bool createdNew);
        Assert(createdNew, "Expected createdNew=true on first-launch LoadOrCreateFromFile");
        Assert(File.Exists(freshConfigPath), "Expected server.config.json to be created on first launch");
        Assert(Guid.TryParseExact(freshCfg.WorldId, "N", out _), "Expected valid auto-generated WorldId on first launch");
        string freshRaw = File.ReadAllText(freshConfigPath, Encoding.UTF8);
        Assert(freshRaw.Contains("\"WorldName\"") && freshRaw.Contains("\"WorldDirectory\"") && freshRaw.Contains("\"StartRegion\""),
            "Expected essential world keys in generated config");
        Assert(!freshRaw.Contains("\"TemplateChunkBytes\"") && !freshRaw.Contains("\"WalSegmentRotateBytes\"") && !freshRaw.Contains("\"CatchUpMaxPendingDeltas\""),
            "Did not expect internal tuning clutter in default generated server.config.json");

        ServerConfig secondLoad = ServerConfig.LoadOrCreateFromFile(freshConfigPath, out bool createdSecond);
        Assert(!createdSecond && secondLoad.WorldId == freshCfg.WorldId, "Expected createdNew=false when loading existing config");

        var customAdv = new ServerConfig { TicksPerSecond = 30 };
        customAdv.RequiredModGuids.Add("com.example.mod");
        string customAdvJson = customAdv.ToJson();
        Assert(customAdvJson.Contains("\"TicksPerSecond\": 30") && customAdvJson.Contains("\"com.example.mod\""),
            "Expected non-default advanced fields to serialize when overridden");
        ServerConfig parsedAdv = ServerConfig.FromJson(customAdvJson);
        Assert(parsedAdv.TicksPerSecond == 30 && parsedAdv.RequiredModGuids.Contains("com.example.mod"),
            "Expected non-default advanced fields to round-trip cleanly");

        string serverRoot = Path.Combine(tempRoot, "one-click-server");
        Directory.CreateDirectory(serverRoot);
        string configPath = Path.Combine(serverRoot, "server.config.json");

        string handEditedJson =
            "\uFEFF{\n" +
            "  // Hand-edited VPS configuration with comment and trailing comma\n" +
            "  \"WorldId\": \"replace-with-unique-world-id\",\n" +
            "  \"WorldName\": \"VPS Aestrin World\",\n" +
            "  \"WorldDirectory\": \"worlds/aestrin-1\",\n" +
            "  /* Named region instead of integer */\n" +
            "  \"StartRegion\": \"aestrin\",\n" +
            "  \"Port\": 7788,\n" +
            "}\n";
        File.WriteAllText(configPath, handEditedJson, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));

        ServerConfig cfg = ServerConfig.LoadOrCreateFromFile(configPath);
        Assert(!ServerConfig.IsPlaceholderOrEmptyWorldId(cfg.WorldId) && Guid.TryParseExact(cfg.WorldId, "N", out _),
            "Expected placeholder WorldId to auto-generate a 32-hex GUID, got '" + cfg.WorldId + "'");
        Assert(cfg.StartRegion == 2, "Expected StartRegion='aestrin' to parse as 2, got " + cfg.StartRegion);
        Assert(cfg.WorldName == "VPS Aestrin World" && cfg.Port == 7788, "Expected config values preserved");

        string expectedWorldDir = Path.GetFullPath(Path.Combine(serverRoot, "worlds", "aestrin-1"));
        Assert(string.Equals(cfg.ResolveWorldDirectory(serverRoot), expectedWorldDir, StringComparison.OrdinalIgnoreCase),
            "Expected ResolveWorldDirectory to resolve relative to server root");

        // Confirm generated WorldId was persisted back and integer StartRegion still parses
        ServerConfig reloaded = ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8));
        Assert(reloaded.WorldId == cfg.WorldId && reloaded.StartRegion == 2 && reloaded.WorldDirectory == "worlds/aestrin-1",
            "Expected adjacent config reload to keep generated WorldId, directory, and region");
        Assert(cfg.ToJson().Contains("\"StartRegion\": \"aestrin\""), "Expected formatted StartRegion in serialized JSON");
        Assert(ServerConfig.FromJson("{\"StartRegion\": 1}").StartRegion == 1, "Expected integer StartRegion=1 backward compat");

        cfg.SecondarySaveSearchDir = serverRoot;
        using (var host = new WorldServerHost(expectedWorldDir, new NullTransport(), cfg))
        {
            Assert(host.WorldBootstrapOrigin == "new-world", "Expected new-world origin, got " + host.WorldBootstrapOrigin);
            Assert(host.Database.VesselByBoatIndex.ContainsKey(40), "Expected Aestrin Cog (sceneIndex 40) in new world");

            Assert(host.ExecuteAdminCommand("help").Contains("players"), "Expected help command to list players");

            const string testPubKey = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
            Assert(host.ExecuteAdminCommand("op " + testPubKey).Contains("Granted admin"), "Expected op confirmation");
            Assert(host.ExecuteAdminCommand("ops").Contains(testPubKey), "Expected ops list to include testPubKey");
            Assert(ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8)).AdminIds.Contains(testPubKey),
                "Expected op to persist AdminIds to adjacent server.config.json");
            Assert(host.ExecuteAdminCommand("deop " + testPubKey).Contains("Revoked admin"), "Expected deop confirmation");
            Assert(!ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8)).AdminIds.Contains(testPubKey),
                "Expected deop to persist removal from AdminIds");

            Assert(host.ExecuteAdminCommand("whitelist add " + testPubKey).Contains("Added to whitelist"), "Expected whitelist add");
            Assert(host.ExecuteAdminCommand("whitelist add Jack").Contains("Unknown identifier"),
                "Expected invalid name whitelist add to be rejected rather than storing raw 'Jack'");
            Assert(!ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8)).WhitelistIds.Contains("Jack"),
                "Did not expect raw 'Jack' in WhitelistIds");
            Assert(host.ExecuteAdminCommand("whitelist list").Contains(testPubKey), "Expected whitelist list");
            Assert(ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8)).WhitelistIds.Contains(testPubKey),
                "Expected whitelist add persisted");
            Assert(host.ExecuteAdminCommand("whitelist remove " + testPubKey).Contains("Removed from whitelist"), "Expected whitelist remove");

            // Legacy/corrupt raw entries in WhitelistIds/AdminIds can still be purged via remove/deop
            host.Config.WhitelistIds.Add("LegacyRawEntry");
            host.Identity.AddWhitelist("LegacyRawEntry");
            Assert(host.ExecuteAdminCommand("whitelist remove LegacyRawEntry").Contains("Removed from whitelist"),
                "Expected whitelist remove to clean legacy raw entry");
            Assert(!host.Config.WhitelistIds.Contains("LegacyRawEntry"), "Expected LegacyRawEntry removed from WhitelistIds");
            host.Config.AdminIds.Add("LegacyAdminEntry");
            host.Identity.GrantAdmin("LegacyAdminEntry");
            Assert(host.ExecuteAdminCommand("deop LegacyAdminEntry").Contains("Revoked admin"),
                "Expected deop to clean legacy raw entry");
            Assert(!host.Config.AdminIds.Contains("LegacyAdminEntry"), "Expected LegacyAdminEntry removed from AdminIds");

            host.ExecuteAdminCommand("ban " + testPubKey);
            ServerConfig afterBan = ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8));
            Assert(afterBan.BlacklistIds.Contains(testPubKey), "Expected ban to persist to adjacent server.config.json");
            Assert(host.ExecuteAdminCommand("bans").Contains(testPubKey), "Expected bans command to show banned id");
            Assert(host.ExecuteAdminCommand("unban " + testPubKey).Contains("Unbanned"), "Expected unban confirmation");
            ServerConfig afterUnban = ServerConfig.FromJson(File.ReadAllText(configPath, Encoding.UTF8));
            Assert(!afterUnban.BlacklistIds.Contains(testPubKey), "Expected unban to remove id from adjacent server.config.json");

            Assert(!File.Exists(Path.Combine(expectedWorldDir, "server.config.json")),
                "Did not expect duplicate server.config.json inside custom WorldDirectory when launched via adjacent config");
            host.DrainAndSave();
        }

        // Live join/leave LogSink, players list, and kick-by-name
        string logWorldDir = Path.Combine(tempRoot, "live-log-world");
        var logCfg = new ServerConfig { WorldId = "live-log-world-id", Port = 0, UseRealStarterWorld = true };
        ClientIdentity joiner = IdentityCrypto.GenerateIdentity();
        var capturedLogs = new List<string>();
        using (var server = new EmbeddedWorldServer(logWorldDir, logCfg))
        {
            server.Host.LogSink = capturedLogs.Add;
            uint sid = server.ConnectLocalPeer("inproc:logtest");
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = logCfg.WorldId,
                PlayerName = "LogTester",
                IdentityPubKey = joiner.PublicKey,
            });
            byte[] ch = Array.Empty<byte>();
            while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p0))
            {
                if (p0.ReadMessage() is HelloExtAckMsg a0 && a0.Mode == 0)
                    ch = a0.ChallengeOrAck;
            }
            byte[] sigHash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, logCfg.WorldId, joiner.PublicKey, ch);
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = logCfg.WorldId,
                PlayerName = "LogTester",
                IdentityPubKey = joiner.PublicKey,
                AuthSignature = IdentityCrypto.Sign(joiner.PrivateKey, sigHash),
                CachedTemplateSha256 = server.Host.Checkpoints.TemplateSha256,
            });
            server.DeliverFromPeer(sid, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateRequestMsg
            {
                TemplateSha256 = server.Host.Checkpoints.TemplateSha256,
                ResumeChunkIndex = -1,
            });
            ulong baseTick = 0;
            uint netId = 0;
            while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p1))
            {
                INetMessage m1 = p1.ReadMessage();
                if (m1 is HelloExtAckMsg a1) netId = a1.AssignedNetId;
                else if (m1 is JoinBootstrapEndMsg jb) baseTick = (ulong)jb.BaselineTick;
            }
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = (long)baseTick, SceneLoadOk = true });
            uint subId = 0;
            while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p2))
            {
                if (p2.ReadMessage() is CatchUpBarrierMsg cb) subId = cb.SubscriptionId;
            }
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new CatchUpAckMsg { SubscriptionId = subId, LastSeq = 3 });

            string playersText = server.Host.ExecuteAdminCommand("players");
            Assert(playersText.Contains("LogTester") && playersText.Contains("NetId=" + netId),
                "Expected players command to display LogTester and NetId, got: " + playersText);

            string kickReply = server.Host.ExecuteAdminCommand("kick LogTester");
            Assert(kickReply.Contains("Kicked NetId " + netId), "Expected kick-by-name to succeed, got: " + kickReply);
            Assert(capturedLogs.Any(l => l.Contains("authenticated") && l.Contains("LogTester")), "Expected authenticated log");
            Assert(capturedLogs.Any(l => l.Contains("joined the world") && l.Contains("LogTester")), "Expected joined log");
            Assert(capturedLogs.Any(l => l.Contains("left the world") && l.Contains("LogTester")), "Expected left log");
            server.DrainAndSave();
        }

        // Secondary dropped-save search picks up slot*.save sitting next to server.config.json
        string emptyWorldDir = Path.Combine(serverRoot, "empty-world");
        Directory.CreateDirectory(emptyWorldDir);
        string adjacentSave = Path.Combine(serverRoot, "slot0.save");
        byte[] dummyNrbf = new byte[24];
        dummyNrbf[0] = 0;
        dummyNrbf[5] = 0xFF; dummyNrbf[6] = 0xFF; dummyNrbf[7] = 0xFF; dummyNrbf[8] = 0xFF;
        dummyNrbf[9] = 1;
        File.WriteAllBytes(adjacentSave, dummyNrbf);

        Assert(VanillaSaveImporter.FindDroppedSaveFile(emptyWorldDir, null, null) == null,
            "Expected null when secondarySearchDir is omitted");
        Assert(string.Equals(VanillaSaveImporter.FindDroppedSaveFile(emptyWorldDir, null, serverRoot), adjacentSave, StringComparison.OrdinalIgnoreCase),
            "Expected FindDroppedSaveFile to locate adjacent slot0.save via secondarySearchDir");

        // ServerConfig / SimpleJson hardening: Unicode \uXXXX escapes, floats, unknown nested objects, Port clamp, and LoadOrCreate WorldDirectory="."
        ServerConfig jsonHardCfg = ServerConfig.FromJson("{\"WorldName\": \"\\u041C\\u0438\\u0440 \\\"Sail\\\"\", \"Port\": 99999, \"TicksPerSecond\": 120, \"UnknownBlock\": {\"arr\": [1, 2.5, true, {\"x\": 3}]}}");
        Assert(jsonHardCfg.WorldName == "\u041C\u0438\u0440 \"Sail\"", "SimpleJson \\uXXXX or escaped quote failed: " + jsonHardCfg.WorldName);
        Assert(jsonHardCfg.Port == 7777 && jsonHardCfg.TicksPerSecond == 60 && jsonHardCfg.UseRealStarterWorld,
            "Expected invalid port fallback 7777, TPS clamp 60, and UseRealStarterWorld=true from FromJson");
        string dotWorldDir = Path.Combine(tempRoot, "dot-world-dir");
        ServerConfig dotCfg = ServerConfig.LoadOrCreate(dotWorldDir);
        Assert(dotCfg.WorldDirectory == "." && dotCfg.UseRealStarterWorld, "LoadOrCreate(worldDir) must use WorldDirectory='.' and UseRealStarterWorld=true");

        // WorldServerHost must abort (InvalidDataException) on corrupt current.manifest rather than wiping world data
        string corruptDir = Path.Combine(tempRoot, "corrupt-checkpoint");
        Directory.CreateDirectory(corruptDir);
        File.WriteAllText(Path.Combine(corruptDir, "current.manifest"), "corrupt-not-a-manifest");
        bool threwCorrupt = false;
        try
        {
            using (new WorldServerHost(corruptDir, new NullTransport(), new ServerConfig { WorldId = "corrupt-id", Port = 0 })) { }
        }
        catch (InvalidDataException)
        {
            threwCorrupt = true;
        }
        Assert(threwCorrupt, "Expected WorldServerHost to throw InvalidDataException instead of overwriting corrupt current.manifest");

        // WorldServerHost must abort on failed explicit ImportSavePath
        string badImportDir = Path.Combine(tempRoot, "bad-import");
        string badSavePath = Path.Combine(tempRoot, "bad.save");
        File.WriteAllBytes(badSavePath, new byte[] { 1, 2, 3, 4 });
        bool threwImport = false;
        try
        {
            using (new WorldServerHost(badImportDir, new NullTransport(), new ServerConfig { WorldId = "bad-imp", ImportSavePath = badSavePath, Port = 0 })) { }
        }
        catch (InvalidDataException)
        {
            threwImport = true;
        }
        Assert(threwImport, "Expected WorldServerHost to throw InvalidDataException on corrupt explicit ImportSavePath");

        // DrainAndSave must refund active dice bets before persisting world state
        string diceRefundDir = Path.Combine(tempRoot, "dice-refund-world");
        var diceRefundCfg = new ServerConfig { WorldId = "dice-refund-id", Port = 0, UseRealStarterWorld = true };
        ClientIdentity roller = IdentityCrypto.GenerateIdentity();
        using (var server = new EmbeddedWorldServer(diceRefundDir, diceRefundCfg))
        {
            uint sid = server.ConnectLocalPeer("inproc:dicerefund");
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 0,
                WorldId = diceRefundCfg.WorldId,
                PlayerName = "BetRefund",
                IdentityPubKey = roller.PublicKey,
            });
            byte[] ch = Array.Empty<byte>();
            while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p0))
                if (p0.ReadMessage() is HelloExtAckMsg a0 && a0.Mode == 0) ch = a0.ChallengeOrAck;
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = diceRefundCfg.WorldId,
                PlayerName = "BetRefund",
                IdentityPubKey = roller.PublicKey,
                AuthSignature = IdentityCrypto.Sign(roller.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, diceRefundCfg.WorldId, roller.PublicKey, ch)),
                CachedTemplateSha256 = server.Host.Checkpoints.TemplateSha256,
            });
            server.DeliverFromPeer(sid, PeerExt.FileTransferChannel, DeliveryMethod.ReliableOrdered, new TemplateRequestMsg
            {
                TemplateSha256 = server.Host.Checkpoints.TemplateSha256,
                ResumeChunkIndex = -1,
            });
            ulong baseTick = 0;
            uint betNetId = 0;
            while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p1))
            {
                INetMessage m1 = p1.ReadMessage();
                if (m1 is HelloExtAckMsg a1) betNetId = a1.AssignedNetId;
                else if (m1 is JoinBootstrapEndMsg jb) baseTick = (ulong)jb.BaselineTick;
            }
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = (long)baseTick, SceneLoadOk = true });
            uint subId = 0;
            while (server.TryDequeueToPeer(sid, out EmbeddedServerPacket p2))
                if (p2.ReadMessage() is CatchUpBarrierMsg cb) subId = cb.SubscriptionId;
            server.DeliverFromPeer(sid, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered,
                new CatchUpAckMsg { SubscriptionId = subId, LastSeq = 1 });

            Assert(server.Host.Database.Players.TryGetValue(roller.PlayerId, out PlayerRecord pr), "Expected BetRefund PlayerRecord");
            pr.Currencies[0] = 500;
            int startGold = pr.Currencies[0];
            Guid dp2 = Guid.NewGuid();
            PlayerRecord pr2 = server.Host.Database.GetOrCreatePlayer(dp2, "DiceMate", "");
            pr2.Currencies[0] = 1000;
            Assert(server.Host.Dice.HandleRequest(roller.PlayerId, betNetId, "BetRefund", 1, new DiceRequestMsg { TableId = 99, BoatIndex = 1, Action = DiceAction.Place }, 10), "dice place");
            Assert(server.Host.Dice.HandleRequest(roller.PlayerId, betNetId, "BetRefund", 1, new DiceRequestMsg { TableId = 99, BoatIndex = 1, Action = DiceAction.Join }, 11), "dice join 1");
            Assert(server.Host.Dice.HandleRequest(dp2, 99u, "DiceMate", 1, new DiceRequestMsg { TableId = 99, BoatIndex = 1, Action = DiceAction.Join }, 12), "dice join 2");
            Assert(server.Host.Dice.HandleRequest(roller.PlayerId, betNetId, "BetRefund", 1, new DiceRequestMsg { TableId = 99, BoatIndex = 1, Action = DiceAction.SetStake, Stake = 250, Mask = 0 }, 13), "dice stake");
            Assert(server.Host.Dice.HandleRequest(dp2, 99u, "DiceMate", 1, new DiceRequestMsg { TableId = 99, BoatIndex = 1, Action = DiceAction.Ready, Flag = true }, 14), "dice ready");
            Assert(server.Host.Dice.HandleRequest(roller.PlayerId, betNetId, "BetRefund", 1, new DiceRequestMsg { TableId = 99, BoatIndex = 1, Action = DiceAction.Start }, 15), "dice start");
            Assert(pr.Currencies[0] == startGold - 250, "Expected 250 stake deducted before DrainAndSave");
            server.DrainAndSave();
            Assert(pr.Currencies[0] == startGold && pr2.Currencies[0] == 1000 && !pr.IsOnline,
                "Expected DrainAndSave to refund dice stake and mark player offline, got " + pr.Currencies[0] + " vs " + startGold);
        }
    }

    private static void TestCycle2AuditHardening(string tempRoot)
    {
        // 1. SteamJoinLink separately quoted tokens & SimpleJson invalid \uXXXX + large StartRegion clamp
        Assert(SteamJoinLink.TryParseTarget("\"" + SteamJoinLink.Token + "\" \"srv:127.0.0.1:7777\"", out JoinLinkTarget qt) &&
            qt.Kind == JoinLinkTargetKind.DedicatedServer && qt.Host == "127.0.0.1" && qt.Port == 7777,
            "SteamJoinLink failed on separately-quoted tokens");

        bool invalidHexThrew = false;
        try { ServerConfig.FromJson("{\"WorldName\": \"\\u 041\"}"); }
        catch (InvalidDataException) { invalidHexThrew = true; }
        Assert(invalidHexThrew, "SimpleJson should reject whitespace inside \\uXXXX escape");

        ServerConfig regClamp = ServerConfig.FromJson("{\"StartRegion\": 4294967297}");
        Assert(regClamp.StartRegion == 2, "Expected 64-bit StartRegion overflow clamp to 2 without int wrap, got " + regClamp.StartRegion);

        // 2. ImportOwner privilege escalation gate (AdminToken alone cannot promote itself via ImportOwner)
        string privDir = Path.Combine(tempRoot, "priv-gate");
        var privCfg = new ServerConfig { WorldId = "priv-gate-id", AdminToken = "tok-secret", Port = 0, UseRealStarterWorld = true };
        var cap = new CapturingTransport();
        using (var host = new WorldServerHost(privDir, cap, privCfg))
        {
            ClientIdentity tokenCaller = IdentityCrypto.GenerateIdentity();
            uint sid = 77u;
            host.OnPeerConnected(sid, "198.51.100.4:7777");
            void SendCap(INetMessage m)
            {
                var w = new NetDataWriter();
                m.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(m.Type), DeliveryMethod.ReliableOrdered, m.Type, new ArraySegment<byte>(b, 0, b.Length));
            }
            SendCap(new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 0, WorldId = privCfg.WorldId, PlayerName = "TokenOnly", IdentityPubKey = tokenCaller.PublicKey });
            var ack0 = cap.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
            byte[] sig = IdentityCrypto.Sign(tokenCaller.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, privCfg.WorldId, tokenCaller.PublicKey, ack0.ChallengeOrAck));
            SendCap(new HelloExtMsg
            {
                ProtocolVersion = Protocol.Version,
                RequestedMode = 1,
                WorldId = privCfg.WorldId,
                PlayerName = "TokenOnly",
                IdentityPubKey = tokenCaller.PublicKey,
                AuthSignature = sig,
                CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
            });
            SendCap(new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
            var ack1 = cap.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 1).Msg as HelloExtAckMsg;
            var jbEnd = cap.Sent.Last(p => p.SessionId == sid && p.Msg is JoinBootstrapEndMsg).Msg as JoinBootstrapEndMsg;
            SendCap(new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = jbEnd.BaselineTick, SceneLoadOk = true });
            var barrier = cap.Sent.Last(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
            SendCap(new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = 1 });

            cap.Sent.Clear();
            byte[] tokenPayload = Encoding.UTF8.GetBytes("token:tok-secret\n");
            SendCap(new WorldAdminEnvelopeMsg { SubType = (ushort)WorldAdminSubType.ImportOwner, Payload = tokenPayload });
            var replyEnv = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is WorldAdminEnvelopeMsg).Msg as WorldAdminEnvelopeMsg;
            string replyText = replyEnv != null ? Encoding.UTF8.GetString(replyEnv.Payload ?? Array.Empty<byte>()) : "";
            Assert(replyText.StartsWith("Denied:", StringComparison.Ordinal),
                "Expected AdminToken-only ImportOwner to be denied, got: " + replyText);
            Assert(!IdentityStore.ContainsMatchingIdentifier(host.Config.AdminIds, tokenCaller.PlayerId.ToString("N")),
                "Token-only caller must not be added to AdminIds");
            Assert(host.ExecuteAdminCommand("stop").Contains("Draining"), "Expected stop admin command to drain cleanly");
        }

        // 3. SaveConfigSafe must preserve on-disk Port/Passcode when ephemeral CLI overrides are applied in memory
        string isoRoot = Path.Combine(tempRoot, "cli-override-iso");
        Directory.CreateDirectory(isoRoot);
        string isoCfgPath = Path.Combine(isoRoot, "server.config.json");
        var baseDiskCfg = new ServerConfig { WorldId = "cli-iso-id", WorldName = "DiskName", Port = 8888, Passcode = "diskpass", UseRealStarterWorld = true };
        baseDiskCfg.Save(isoCfgPath);
        ServerConfig runtimeCfg = ServerConfig.LoadOrCreateFromFile(isoCfgPath);
        runtimeCfg.Port = 9999;
        runtimeCfg.Passcode = "cli-temp-pass";
        runtimeCfg.WorldName = "TempCliName";
        ClientIdentity newOp = IdentityCrypto.GenerateIdentity();
        using (var host = new WorldServerHost(runtimeCfg.ResolveWorldDirectory(isoRoot), new NullTransport(), runtimeCfg))
        {
            Assert(host.ExecuteAdminCommand("op " + IdentityCrypto.ToHex(newOp.PublicKey)).Contains("Granted"), "op failed");
        }
        ServerConfig afterSave = ServerConfig.FromJson(File.ReadAllText(isoCfgPath, Encoding.UTF8));
        Assert(afterSave.Port == 8888 && afterSave.Passcode == "diskpass" && afterSave.WorldName == "DiskName" &&
               IdentityStore.ContainsMatchingIdentifier(afterSave.AdminIds, newOp.PlayerId.ToString("N")),
            "Expected SaveConfigSafe to persist AdminIds without clobbering disk Port/Passcode/WorldName with ephemeral CLI overrides");

        // 4. Orphaned WAL journal without manifests aborts startup
        string orphanDir = Path.Combine(tempRoot, "orphan-wal");
        Directory.CreateDirectory(Path.Combine(orphanDir, "operations"));
        File.WriteAllBytes(Path.Combine(orphanDir, "operations", "000001.journal"), new byte[16]);
        bool threwOrphan = false;
        try { using (new WorldServerHost(orphanDir, new NullTransport(), new ServerConfig { WorldId = "orphan-id", Port = 0 })) { } }
        catch (InvalidDataException) { threwOrphan = true; }
        Assert(threwOrphan, "Expected WorldServerHost to abort when orphaned WAL journal exists without manifests");

        // 5. Real UDP DisconnectPeer with RejectReason.None + detail delivers DisconnectMsg in AdditionalData
        string drainDir = Path.Combine(tempRoot, "drain-udp-msg");
        var drainCfg = new ServerConfig { WorldId = "drain-udp-id", UseRealStarterWorld = true, Port = 0 };
        using (var dt = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(dt.Start("127.0.0.1", 0, 10), "loopback transport start failed");
            using (var drainHost = new WorldServerHost(drainDir, dt, drainCfg))
            {
                string discDetail = "";
                bool gotDisc = false;
                bool connected = false;
                var cl = new EventBasedNetListener();
                cl.PeerConnectedEvent += _ => connected = true;
                cl.PeerDisconnectedEvent += (_, info) =>
                {
                    gotDisc = true;
                    if (info.AdditionalData != null && info.AdditionalData.AvailableBytes >= 2)
                    {
                        MsgType mt = Protocol.PeekType(info.AdditionalData);
                        if (mt == MsgType.Disconnect && Protocol.ReadBody(mt, info.AdditionalData) is DisconnectMsg dm)
                            discDetail = dm.Reason ?? "";
                    }
                };
                var client = new NetManager(cl) { AutoRecycle = true, ChannelsCount = PeerExt.ChannelCount, IPv6Enabled = false };
                Assert(client.Start(), "client start failed");
                try
                {
                    client.Connect("127.0.0.1", dt.BoundPort, LiteNetLibWorldTransport.ConnectionKey);
                    var sw = Stopwatch.StartNew();
                    while ((!connected || drainHost.ConnectedPeerCount == 0) && sw.ElapsedMilliseconds < 3000)
                    {
                        drainHost.Tick(drainHost.ClockMs);
                        client.PollEvents();
                        Thread.Sleep(10);
                    }
                    Assert(connected && drainHost.ConnectedPeerCount == 1, "UDP client did not connect");
                    drainHost.DrainAndSave();
                    sw.Restart();
                    while (!gotDisc && sw.ElapsedMilliseconds < 3000)
                    {
                        dt.PollEvents();
                        client.PollEvents();
                        Thread.Sleep(10);
                    }
                    Assert(gotDisc && discDetail == "Server draining",
                        "Expected DrainAndSave to deliver 'Server draining' via DisconnectInfo.AdditionalData, got '" + discDetail + "'");
                }
                finally { client.Stop(); }
            }
        }

        // 6. House item (parent:) and CargoCarrier (inv:) at house-local/distant coordinates stay relevant in join bootstrap,
        //    and fullWorldExport preserves another player's PlayerHand item via LastConfirmedPose
        WorldDatabase db = WorldDatabase.CreateStarterWorld("house-cargo-world", 1); // Emerald spawn ~(42990, 3, -20)
        Guid pOwner = Guid.NewGuid();
        Guid pHolder = Guid.NewGuid();
        db.GetOrCreatePlayer(pOwner, "Owner", "");
        db.GetOrCreatePlayer(pHolder, "Holder", "");
        uint houseItem = db.AllocateItemId();
        uint cargoItem = db.AllocateItemId();
        uint heldItem = db.AllocateItemId();
        db.Items[houseItem] = new ItemRecord
        {
            ItemId = houseItem, PrefabIndex = 34, Placement = ItemPlacementKind.WorldShore,
            SceneKey = "parent:900", LocalPos = new Vector3(0.5f, 1.0f, -0.5f), Health = 1f, Amount = 1f,
        };
        db.Items[cargoItem] = new ItemRecord
        {
            ItemId = cargoItem, PrefabIndex = 35, Placement = ItemPlacementKind.WorldShore,
            SceneKey = "inv:105", LocalPos = new Vector3(10f, 1f, 10f), Health = 1f, Amount = 1f,
        };
        db.Items[heldItem] = new ItemRecord
        {
            ItemId = heldItem, PrefabIndex = 36, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = pHolder,
            LastConfirmedKind = SupportAnchorKind.Shore, LastConfirmedPos = new Vector3(42991f, 2f, -19f), Health = 1f, Amount = 1f,
        };
        JoinBootstrapData joinView = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(pOwner, 1L, fullWorldExport: false));
        Assert(joinView.Items.Any(i => i.ItemId == houseItem) && joinView.Items.Any(i => i.ItemId == cargoItem),
            "Expected parent: house item and inv: CargoCarrier item to survive 3000m relevance filter");
        Assert(!joinView.Items.Any(i => i.ItemId == heldItem), "Other player's PlayerHand item should not appear in joiner's world bootstrap");

        JoinBootstrapData fullView = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(pOwner, 1L, fullWorldExport: true));
        ItemRecord exportedHeld = fullView.Items.FirstOrDefault(i => i.ItemId == heldItem);
        Assert(exportedHeld != null && exportedHeld.Placement == ItemPlacementKind.WorldShore &&
               exportedHeld.HolderPlayerId == Guid.Empty && Math.Abs(exportedHeld.LocalPos.x - 42991f) < 0.01f,
            "Expected fullWorldExport to restore other player's held item using LastConfirmedPos");
    }

    private static void TestTickWindowTelemetry()
    {
        var meter = new ServerPerformance();
        var empty = meter.ToStatus();
        Assert((int)empty["tickWindowCount"] == 0 && (double)empty["tickP99Ms"] == 0, "empty window is explicit");
        int capacity = (int)empty["tickWindowCapacity"];
        Assert(capacity == 1024, "unexpected tick retention budget");
        meter.RecordTick(Stopwatch.Frequency * 2L, 50, 0, false);
        var first = meter.ToStatus();
        Assert(Math.Abs((double)first["tickP50Ms"] - 2000d) < .001 && (int)first["tickWindowCount"] == 1,
            "single tick must not average in empty slots");
        long before = GC.GetAllocatedBytesForCurrentThread();
        for (int i = capacity; i > 0; i--)
            meter.RecordTick(i * Stopwatch.Frequency / 1000L, 50, 0, false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert(allocated == 0, "sampling the tick window must not allocate on the simulation thread");
        var rolled = meter.ToStatus();
        Assert((int)rolled["tickWindowCount"] == capacity && (long)rolled["tickCount"] == capacity + 1 &&
            Math.Abs((double)rolled["maxTickMs"] - 2000d) < .001 &&
            Math.Abs((double)rolled["tickP50Ms"] - 512d) < .001 &&
            Math.Abs((double)rolled["tickP95Ms"] - 973d) < .001 &&
            Math.Abs((double)rolled["tickP99Ms"] - 1014d) < .001,
            "bounded nearest-rank percentiles must not retain old spikes or reset lifetime counters");
        meter.RecordTick(0L, 50, 0, false);
        Assert(Math.Abs((double)meter.ToStatus()["tickP50Ms"] - 511d) < .001,
            "status sorting must not reorder the live ring");
    }

    private static void TestPanelTelemetryAndPruning(string tempRoot)
    {
        // 1. ServerConfig CheckpointKeepGenerations default omission and clamping
        var defaultCfg = new ServerConfig { WorldId = "cfg-keep-default" };
        Assert(!defaultCfg.ToJson().Contains("CheckpointKeepGenerations"), "Default CheckpointKeepGenerations should be omitted from minimal JSON");
        var customCfg = ServerConfig.FromJson("{\"WorldId\":\"cfg-keep-custom\",\"CheckpointKeepGenerations\":1}");
        Assert(customCfg.CheckpointKeepGenerations == 3, "Positive CheckpointKeepGenerations should clamp to >= 3");
        Assert(ServerConfig.FromJson("{\"CheckpointKeepGenerations\":0}").CheckpointKeepGenerations == 0, "Zero CheckpointKeepGenerations disables pruning");
        Assert(customCfg.ToJson().Contains("\"CheckpointKeepGenerations\": 3"), "Non-default CheckpointKeepGenerations should serialize");

        // 2. CheckpointWriter + WalJournal pruning retains current, previous, and KeepGenerations newest
        string pruneDir = Path.Combine(tempRoot, "prune-world");
        var cp = new CheckpointWriter(pruneDir);
        cp.AcquireWorldLock();
        using (cp)
        using (var wal = new WalJournal(pruneDir, rotateBytes: 4096))
        {
            wal.OpenAndScan(0UL, out _);
            var snap = WorldDatabase.CreateStarterWorld("prune-id", 0);
            var receipts = new List<OperationReceiptRecord>();
            byte[] pad = new byte[1500];
            for (int gen = 1; gen <= 6; gen++)
            {
                for (int r = 0; r < 3; r++)
                {
                    ulong opId = wal.Append(new WalRecord
                    {
                        OpKind = (ushort)WalOpKind.WalletTransfer,
                        PlayerId = Guid.NewGuid(),
                        ClientRequestGuid = Guid.NewGuid(),
                        UtcMs = 1000L + r,
                        Facts = pad,
                    });
                    snap.LastOperationId = opId;
                }
                cp.WriteCheckpoint(snap, receipts);
            }

            int oldSegCountBefore = Directory.GetFiles(Path.Combine(pruneDir, "operations"), "*.journal").Length;
            Assert(oldSegCountBefore >= 3, "Expected multiple WAL segments before pruning, got " + oldSegCountBefore);

            int prunedGens = cp.PruneOldGenerations(3, out ulong minRetainedOpId);
            Assert(prunedGens == 3, "Expected oldest 3 generations (1..3) pruned, got " + prunedGens);
            Assert(minRetainedOpId > 0UL, "Expected positive minRetainedOpId");
            int prunedWals = wal.PruneCoveredSegments(minRetainedOpId);
            Assert(prunedWals >= 1, "Expected at least 1 closed covered WAL segment pruned");

            string[] remainingGenDirs = Directory.GetDirectories(Path.Combine(pruneDir, "generations"));
            Assert(remainingGenDirs.Length == 3, "Expected exactly 3 generation directories retained");
            Assert(Directory.Exists(Path.Combine(pruneDir, "generations", "000004")) &&
                   Directory.Exists(Path.Combine(pruneDir, "generations", "000005")) &&
                   Directory.Exists(Path.Combine(pruneDir, "generations", "000006")),
                "Expected newest 3 generations (000004..000006) preserved");
        }

        // 3. BuildPanelStatusObject + panel-snapshot + status --json
        string snapDir = Path.Combine(tempRoot, "snap-world");
        const string extraBanKey = "abcdef0123456789abcdef0123456789abcdef0123456789abcdef0123456789";
        var snapCfg = new ServerConfig
        {
            WorldId = "snap-world-id",
            WorldName = "Panel Telemetry World",
            UseRealStarterWorld = true,
            Port = 7799,
            PublicEndpoint = "sail.example.org",
            Passcode = "secret",
            BlacklistIds = new List<string> { extraBanKey },
        };
        using (var host = new WorldServerHost(snapDir, new NullTransport(), snapCfg))
        {
            Guid pid = Guid.NewGuid();
            host.Database.GetOrCreatePlayer(pid, "Capn", "");
            string panelJson = host.ExecuteAdminCommand("panel-snapshot");
            string statusJson = host.ExecuteAdminCommand("status --json");
            using (var doc = System.Text.Json.JsonDocument.Parse(panelJson))
            using (var docStatus = System.Text.Json.JsonDocument.Parse(statusJson))
            {
                Assert(doc.RootElement.GetProperty("worldId").GetString() == docStatus.RootElement.GetProperty("worldId").GetString() &&
                       doc.RootElement.GetProperty("serverTick").GetInt64() == docStatus.RootElement.GetProperty("serverTick").GetInt64() &&
                       doc.RootElement.GetProperty("vessels").GetArrayLength() == docStatus.RootElement.GetProperty("vessels").GetArrayLength(),
                    "Expected status --json and panel-snapshot to match structurally");
                var root = doc.RootElement;
                Assert(root.GetProperty("worldName").GetString() == "Panel Telemetry World", "worldName mismatch");
                Assert(root.GetProperty("protocolVersion").GetInt32() == Protocol.Version, "protocolVersion mismatch");
                Assert(root.GetProperty("hasPasscode").GetBoolean(), "Expected hasPasscode true");
                Assert(root.GetProperty("vessels").GetArrayLength() >= 1 &&
                       root.GetProperty("vessels")[0].GetProperty("hullName").GetString() == "Dhow",
                    "Expected Dhow vessel hullName");
                var known = root.GetProperty("knownPlayers");
                bool foundCapn = false;
                bool foundBan = false;
                foreach (var kp in known.EnumerateArray())
                {
                    if (kp.GetProperty("name").GetString() == "Capn")
                    {
                        foundCapn = true;
                        Assert(!kp.GetProperty("isWhitelisted").GetBoolean(),
                            "Expected isWhitelisted=false in panel telemetry when WhitelistIds is empty");
                    }
                    if (kp.GetProperty("playerId").GetString() == extraBanKey && kp.GetProperty("isBanned").GetBoolean())
                        foundBan = true;
                }
                Assert(foundCapn && foundBan, "Expected Database player and extra BlacklistIds entry in knownPlayers");
            }

            host.ExecuteAdminCommand("whitelist add " + pid.ToString("N"));
            using (var docWl = System.Text.Json.JsonDocument.Parse(host.ExecuteAdminCommand("panel-snapshot")))
            {
                bool capnWhitelisted = false;
                foreach (var kp in docWl.RootElement.GetProperty("knownPlayers").EnumerateArray())
                {
                    if (kp.GetProperty("name").GetString() == "Capn" && kp.GetProperty("isWhitelisted").GetBoolean())
                        capnWhitelisted = true;
                }
                Assert(capnWhitelisted, "Expected isWhitelisted=true after whitelist add");
            }
            host.ExecuteAdminCommand("whitelist remove " + pid.ToString("N"));
            using (var docUnwl = System.Text.Json.JsonDocument.Parse(host.ExecuteAdminCommand("panel-snapshot")))
            {
                foreach (var kp in docUnwl.RootElement.GetProperty("knownPlayers").EnumerateArray())
                {
                    if (kp.GetProperty("name").GetString() == "Capn")
                        Assert(!kp.GetProperty("isWhitelisted").GetBoolean(),
                            "Expected isWhitelisted=false after removing last whitelist entry");
                }
            }

            // Quoted / all-digit / offline-known-player name resolution + 64-hex PubKey deduplication + drain/Dispose persistence
            ClientIdentity idOffline = IdentityCrypto.GenerateIdentity();
            string offPubHex = IdentityCrypto.ToHex(idOffline.PublicKey);
            string offPidHex = idOffline.PlayerId.ToString("N");
            host.Database.GetOrCreatePlayer(idOffline.PlayerId, "12345", "");
            Assert(host.ExecuteAdminCommand("ban \"12345\"").Contains(offPidHex),
                "Expected quoted all-digit offline known player name to resolve for ban");
            Assert(host.ExecuteAdminCommand("whitelist add " + offPubHex).Contains(offPubHex),
                "Expected whitelist add by 64-hex PubKey");
            using (var docDedup = System.Text.Json.JsonDocument.Parse(host.ExecuteAdminCommand("panel-snapshot")))
            {
                int matchingRows = 0;
                foreach (var kp in docDedup.RootElement.GetProperty("knownPlayers").EnumerateArray())
                {
                    string kpId = kp.GetProperty("playerId").GetString();
                    if (string.Equals(kpId, offPidHex, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(kpId, offPubHex, StringComparison.OrdinalIgnoreCase))
                    {
                        matchingRows++;
                        Assert(kp.GetProperty("isBanned").GetBoolean() && kp.GetProperty("isWhitelisted").GetBoolean(),
                            "Expected offline known player to reflect both ban and 64-hex PubKey whitelist");
                    }
                }
                Assert(matchingRows == 1, "Expected exactly 1 knownPlayers row when 64-hex PubKey maps to known player, got " + matchingRows);
            }

            Assert(host.ExecuteAdminCommand("drain").Contains("Draining"), "Expected drain command confirmation");
            Assert(host.IsDraining, "Expected host.IsDraining true after drain");
            Assert(host.ExecuteAdminCommand("drain off").Contains("cancelled"), "Expected drain off confirmation");
            Assert(!host.IsDraining, "Expected host.IsDraining false after drain off");
            Assert(host.ExecuteAdminCommand("drain").Contains("Draining"), "Expected drain re-enabled");
            host.Tick(host.ClockMs + 50);
            long expectedTick = host.Database.ServerTick;
            host.Dispose();
            using (var reloadedHost = new WorldServerHost(snapDir, new NullTransport(), snapCfg))
            {
                Assert(reloadedHost.Database.ServerTick >= expectedTick && reloadedHost.Checkpoints.CurrentGeneration >= 2,
                    "Expected Dispose() after drain command to still run DrainAndSave() checkpoint");
            }
        }

        // 4. Live SailwindCoop.Server CLI --inspect-save-json & --smoke-boot status file
        string serverDll = Path.Combine(AppContext.BaseDirectory, "SailwindCoop.Server.dll");
        Assert(File.Exists(serverDll), "Expected SailwindCoop.Server.dll next to test assembly");

        string syntheticSave = Path.Combine(tempRoot, "synthetic.save");
        File.WriteAllBytes(syntheticSave, BuildSyntheticNrbfSave(day: 7, timeOfDay: 14.5f, boatSceneIndex: 40));

        var psiInspect = new ProcessStartInfo("dotnet", "\"" + serverDll + "\" --inspect-save-json \"" + syntheticSave + "\"")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using (Process p = Process.Start(psiInspect))
        {
            string outJson = p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert(p.ExitCode == 0, "--inspect-save-json exit code expected 0, got " + p.ExitCode);
            using (var doc = System.Text.Json.JsonDocument.Parse(outJson))
            {
                var r = doc.RootElement;
                Assert(r.GetProperty("valid").GetBoolean(), "Expected valid=true from --inspect-save-json");
                Assert(r.GetProperty("gameDay").GetInt32() == 7, "Expected gameDay=7");
                Assert(r.GetProperty("itemCount").GetInt32() == 1, "Expected 1 non-belt item, got " + r.GetProperty("itemCount").GetInt32());
                Assert(r.GetProperty("ownedBoats").GetArrayLength() == 1 &&
                       r.GetProperty("ownedBoats")[0].GetProperty("hullName").GetString() == "Cog",
                    "Expected Cog boat in --inspect-save-json");
            }
        }

        string cliServerDir = Path.Combine(tempRoot, "cli-status-server");
        Directory.CreateDirectory(cliServerDir);
        string statusOut = Path.Combine(cliServerDir, "custom.status.json");
        var psiSmoke = new ProcessStartInfo("dotnet",
            "\"" + serverDll + "\" --config \"" + Path.Combine(cliServerDir, "server.config.json") +
            "\" --status-file \"" + statusOut + "\" --smoke-boot")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        using (Process p = Process.Start(psiSmoke))
        {
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            Assert(p.ExitCode == 0, "--smoke-boot exit code expected 0, got " + p.ExitCode);
        }
        Assert(File.Exists(statusOut), "Expected --status-file output JSON");
        using (var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(statusOut)))
        {
            var r = doc.RootElement;
            Assert(r.GetProperty("state").GetString() == "stopped", "Expected final smoke state=stopped");
            Assert(r.GetProperty("protocolVersion").GetInt32() == Protocol.Version, "Expected matching protocolVersion");
        }
    }

    private static void TestSmoothnessRelayDiceAndNetworkPoll(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "smoothness-relay-dice");
        ClientIdentity idLeader = IdentityCrypto.GenerateIdentity();
        ClientIdentity idSender = IdentityCrypto.GenerateIdentity();
        ClientIdentity idBystander = IdentityCrypto.GenerateIdentity();
        var cap = new CapturingTransport();
        var cfg = new ServerConfig { WorldId = "smooth-world", Port = 0 };

        using (var host = new WorldServerHost(worldDir, cap, cfg))
        {
            PlayerRecord pLeader = host.Database.GetOrCreatePlayer(idLeader.PlayerId, "Skipper", "");
            pLeader.SupportKind = SupportAnchorKind.Shore;
            pLeader.SupportPos = new Vector3(0f, 0f, 0f);
            PlayerRecord pSender = host.Database.GetOrCreatePlayer(idSender.PlayerId, "Mate", "");
            pSender.SupportKind = SupportAnchorKind.Shore;
            pSender.SupportPos = new Vector3(5f, 0f, 0f);
            PlayerRecord pBystander = host.Database.GetOrCreatePlayer(idBystander.PlayerId, "Bosun", "");
            pBystander.SupportKind = SupportAnchorKind.Shore;
            pBystander.SupportPos = new Vector3(10f, 0f, 0f);

            // PollNetwork must pump without mutating simulation Database.ServerTick.
            long tickBeforePoll = host.Database.ServerTick;
            host.PollNetwork();
            Assert(host.Database.ServerTick == tickBeforePoll, "PollNetwork must not increment Database.ServerTick");

            void SendFrom(uint sid, INetMessage msg)
            {
                var w = new NetDataWriter();
                msg.Serialize(w);
                byte[] b = w.CopyData();
                host.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            uint AuthPeer(uint sid, ClientIdentity id, string name)
            {
                host.OnPeerConnected(sid, "203.0.113." + sid + ":" + (36000 + sid));
                SendFrom(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = id.PublicKey,
                });
                var ack0 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                Assert(ack0 != null && ack0.ChallengeOrAck.Length == 32, "Challenge missing for " + name);
                byte[] hash = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, cfg.WorldId, id.PublicKey, ack0.ChallengeOrAck);
                SendFrom(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = cfg.WorldId,
                    PlayerName = name,
                    Avatar = "",
                    IdentityPubKey = id.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(id.PrivateKey, hash),
                    CachedTemplateSha256 = host.Checkpoints.TemplateSha256,
                    Capabilities = new[]
                    {
                        new ModCapabilityEntry
                        {
                            Guid = "com.roy.furstmate",
                            Version = "0.9.6",
                            FeatureFlags = (ulong)ModFeatures.FurstMate,
                        },
                    },
                });
                var ack1 = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
                Assert(ack1 != null && ack1.AssignedNetId != 0, "Auth failed for " + name);
                SendFrom(sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendFrom(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = cap.Sent.LastOrDefault(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                Assert(barrier != null, "CatchUpBarrier missing for " + name);
                SendFrom(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                return ack1.AssignedNetId;
            }

            uint net1 = AuthPeer(60u, idLeader, "Skipper");
            uint net2 = AuthPeer(61u, idSender, "Mate");
            uint net3 = AuthPeer(62u, idBystander, "Bosun");
            var bubble = host.Clusterer.CurrentBubbles.Values.First();
            uint leaderNet = bubble.LeaderNetId;
            uint leaderSid = leaderNet == net1 ? 60u : (leaderNet == net2 ? 61u : 62u);
            uint senderSid = leaderSid == 60u ? 61u : 60u;
            uint senderNet = senderSid == 60u ? net1 : net2;
            uint bystanderSid = leaderSid != 62u && senderSid != 62u ? 62u : (leaderSid != 61u && senderSid != 61u ? 61u : 60u);
            uint bystanderNet = bystanderSid == 60u ? net1 : (bystanderSid == 61u ? net2 : net3);

            // 1. BubbleControlEnvelope (0x5201) from BubbleLeader excludes both BubbleLeader and original sender
            var innerMsg = new PumpStrokeMsg { BoatIndex = 0, Generation = 0, PumpIndex = 1, Rotation = 14.5f, Effort = 0f };
            var envWriter = new NetDataWriter();
            envWriter.Put(senderNet);
            envWriter.Put((byte)innerMsg.Type);
            innerMsg.Serialize(envWriter);

            cap.Sent.Clear();
            SendFrom(leaderSid, new BubbleControlEnvelopeMsg
            {
                SubType = WorldServerHost.BubbleRelayExcludeSenderSubType,
                Payload = envWriter.CopyData(),
            });
            Assert(!cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is PumpStrokeMsg),
                "Leader must not receive self-relayed PumpStroke");
            Assert(!cap.Sent.Any(p => p.SessionId == senderSid && p.Msg is PumpStrokeMsg),
                "Original sender must be excluded by BubbleRelayExcludeSenderSubType");
            Assert(cap.Sent.Any(p => p.SessionId == bystanderSid && p.Msg is PumpStrokeMsg ps && Math.Abs(ps.Rotation - 14.5f) < 1e-4f),
                "Bystander must receive unwrapped PumpStroke");

            // Invalid inner type inside 0x5201 must increment RejectedByDirectionGateCount and broadcast nothing
            var badWriter = new NetDataWriter();
            badWriter.Put(senderNet);
            badWriter.Put((byte)MsgType.BoatState);
            new BoatStateMsg().Serialize(badWriter);
            long dropsBefore = host.RejectedByDirectionGateCount;
            cap.Sent.Clear();
            SendFrom(leaderSid, new BubbleControlEnvelopeMsg
            {
                SubType = WorldServerHost.BubbleRelayExcludeSenderSubType,
                Payload = badWriter.CopyData(),
            });
            Assert(host.RejectedByDirectionGateCount > dropsBefore && cap.Sent.Count == 0,
                "Non-DualRole inner message inside 0x5201 envelope must be rejected");

            // Invalid/truncated inner body inside 0x5201 must also be rejected without relaying
            var truncatedInner = new NetDataWriter();
            truncatedInner.Put(senderNet);
            truncatedInner.Put((byte)MsgType.PumpStroke);
            truncatedInner.Put((byte)0xFF);
            dropsBefore = host.RejectedByDirectionGateCount;
            cap.Sent.Clear();
            SendFrom(leaderSid, new BubbleControlEnvelopeMsg
            {
                SubType = WorldServerHost.BubbleRelayExcludeSenderSubType,
                Payload = truncatedInner.CopyData(),
            });
            Assert(host.RejectedByDirectionGateCount > dropsBefore && cap.Sent.Count == 0,
                "Truncated/invalid inner body inside 0x5201 envelope must be rejected");

            // Unknown SubType inside BubbleControlEnvelope must be rejected rather than falling through to relay
            dropsBefore = host.RejectedByDirectionGateCount;
            cap.Sent.Clear();
            SendFrom(leaderSid, new BubbleControlEnvelopeMsg
            {
                SubType = 0x52FF,
                Payload = new byte[] { 1, 2, 3, 4, 5, 6 },
            });
            Assert(host.RejectedByDirectionGateCount > dropsBefore && cap.Sent.Count == 0,
                "Unknown BubbleControlEnvelope SubType must be rejected without relaying");

            // 2. ServerDiceEngine via WorldServerHost populates Running/AnchorTick/PresentationAtMs and advances delayed roll
            cap.Sent.Clear();
            SendFrom(leaderSid, new DiceRequestMsg { TableId = 0, BoatIndex = 0, Action = DiceAction.Place, X = 1f, Y = 1f, Z = 1f });
            DiceStateMsg placed = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(placed != null && placed.Running && (DicePhase)placed.Phase == DicePhase.Lobby,
                "Placed dedicated Dice table must be Running=true in Lobby");

            SendFrom(leaderSid, new DiceRequestMsg { TableId = placed.TableId, BoatIndex = 0, Action = DiceAction.Join });
            SendFrom(senderSid, new DiceRequestMsg { TableId = placed.TableId, BoatIndex = 0, Action = DiceAction.Join });
            SendFrom(leaderSid, new DiceRequestMsg { TableId = placed.TableId, BoatIndex = 0, Action = DiceAction.Start });
            DiceStateMsg started = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(started != null && started.Running, "Started dedicated Dice table must remain Running=true");
            uint activeSeatSid = started.Seat == 0 ? leaderSid : senderSid;
            cap.Sent.Clear();
            SendFrom(activeSeatSid, new DiceRequestMsg { TableId = placed.TableId, BoatIndex = 0, Action = DiceAction.Roll });
            DiceStateMsg rolling = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(rolling != null && rolling.Running && rolling.PresentationAtMs >= 0 &&
                   ((DicePhase)rolling.Phase == DicePhase.RollingInitial || (DicePhase)rolling.Phase == DicePhase.RollingReroll),
                "Dedicated Roll must enter Rolling phase with non-negative PresentationAtMs");

            cap.Sent.Clear();
            host.Tick(host.ClockMs + DiceGame.RollDurationMs + 250L);
            DiceStateMsg settled = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(settled != null && (DicePhase)settled.Phase != DicePhase.RollingInitial && (DicePhase)settled.Phase != DicePhase.RollingReroll,
                "Host.Tick after RollDurationMs must advance Dice table out of Rolling phase");

            // 2b. Dice monotonic Revision on Place replacement, Paused staked wallet snapshot refund, TableId==0 & removed-table Join rejection
            Guid PlayerIdForSid(uint sid) => sid == leaderSid
                ? (leaderNet == net1 ? idLeader.PlayerId : (leaderNet == net2 ? idSender.PlayerId : idBystander.PlayerId))
                : (sid == senderSid
                    ? (senderNet == net1 ? idLeader.PlayerId : (senderNet == net2 ? idSender.PlayerId : idBystander.PlayerId))
                    : (bystanderNet == net1 ? idLeader.PlayerId : (bystanderNet == net2 ? idSender.PlayerId : idBystander.PlayerId)));

            Guid leaderPlayerGuid = PlayerIdForSid(leaderSid);
            Guid senderPlayerGuid = PlayerIdForSid(senderSid);
            host.Database.Players[leaderPlayerGuid].Currencies[0] = 200;
            host.Database.Players[senderPlayerGuid].Currencies[0] = 200;

            cap.Sent.Clear();
            SendFrom(senderSid, new DiceRequestMsg { TableId = 0, BoatIndex = 0, Action = DiceAction.Join });
            var zeroJoinRes = cap.Sent.LastOrDefault(p => p.SessionId == senderSid && p.Msg is DiceResultMsg).Msg as DiceResultMsg;
            Assert(zeroJoinRes != null && zeroJoinRes.Result == DiceResultKind.ResyncNeeded &&
                   !host.Dice.GetBubbleTableIds(bubble.BubbleId).Contains(0u),
                "Non-Place DiceAction with TableId=0 must be rejected without creating a ghost table");

            // Finish/remove prior table before testing Place replacement & stale Join rejection
            SendFrom(leaderSid, new DiceRequestMsg { TableId = placed.TableId, BoatIndex = 0, Action = DiceAction.Presence, Flag = false });
            SendFrom(leaderSid, new DiceRequestMsg { TableId = placed.TableId, BoatIndex = 0, Action = DiceAction.Remove });
            host.Tick(host.ClockMs + DiceGame.FoldDurationMs + 100L);

            cap.Sent.Clear();
            SendFrom(leaderSid, new DiceRequestMsg { TableId = 0, BoatIndex = 0, Action = DiceAction.Place, X = 2f, Y = 1f, Z = 2f });
            DiceStateMsg tableA = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            Assert(tableA != null && tableA.TableId != 0u, "Expected new staked Dice table A");
            SendFrom(leaderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.Join });
            SendFrom(senderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.Join });
            SendFrom(leaderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.SetStake, Stake = 40, Mask = 0 });
            SendFrom(leaderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.Ready, Flag = true });
            SendFrom(senderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.Ready, Flag = true });
            SendFrom(leaderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.Presence, Flag = false });
            DiceStateMsg pausedA = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg ds && ds.TableId == tableA.TableId).Msg as DiceStateMsg;
            Assert(pausedA != null && (DicePhase)pausedA.Phase == DicePhase.Paused &&
                   host.Database.Players[leaderPlayerGuid].Currencies[0] == 160 &&
                   host.Database.Players[senderPlayerGuid].Currencies[0] == 160,
                "Expected staked Dice table A to enter Paused after deducting 40 coins from each seat");

            cap.Sent.Clear();
            SendFrom(leaderSid, new DiceRequestMsg { TableId = 0, BoatIndex = 0, Action = DiceAction.Place, X = 3f, Y = 1f, Z = 4f });
            DiceStateMsg replacedB = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg).Msg as DiceStateMsg;
            DiceBaselineMsg replacedBase = cap.Sent.LastOrDefault(p => p.Msg is DiceBaselineMsg).Msg as DiceBaselineMsg;
            WalletStateMsg leaderWalletRefund = cap.Sent.LastOrDefault(p => p.SessionId == leaderSid && p.Msg is WalletStateMsg w && !w.Shared).Msg as WalletStateMsg;
            WalletStateMsg senderWalletRefund = cap.Sent.LastOrDefault(p => p.SessionId == senderSid && p.Msg is WalletStateMsg w && !w.Shared).Msg as WalletStateMsg;
            Assert(replacedB != null && replacedB.TableId != tableA.TableId && replacedB.Revision > pausedA.Revision,
                $"Expected Place replacement revision > pausedA.Revision ({pausedA.Revision}), got {replacedB?.Revision}");
            Assert(replacedBase != null && replacedBase.Revision == host.Dice.MaxRevision &&
                   replacedBase.Tables.Contains(replacedB.TableId) && !replacedBase.Tables.Contains(tableA.TableId),
                "Expected Place replacement DiceBaselineMsg to use Dice.MaxRevision and drop replaced TableId");
            Assert(leaderWalletRefund != null && leaderWalletRefund.Currency[0] == 200 &&
                   senderWalletRefund != null && senderWalletRefund.Currency[0] == 200,
                "Expected Place replacing Paused staked table to send personal WalletStateMsg refunds to both seated players");

            cap.Sent.Clear();
            SendFrom(senderSid, new DiceRequestMsg { TableId = tableA.TableId, BoatIndex = 0, Action = DiceAction.Join });
            var staleReplacedJoin = cap.Sent.LastOrDefault(p => p.SessionId == senderSid && p.Msg is DiceResultMsg).Msg as DiceResultMsg;
            Assert(staleReplacedJoin != null && staleReplacedJoin.Result == DiceResultKind.ResyncNeeded &&
                   host.Dice.BuildStateForViewer(tableA.TableId, senderPlayerGuid) == null,
                "Stale Join targeting replaced Dice table must be rejected");

            cap.Sent.Clear();
            SendFrom(leaderSid, new DiceRequestMsg { TableId = replacedB.TableId, BoatIndex = 0, Action = DiceAction.Remove });
            DiceStateMsg foldingB = cap.Sent.LastOrDefault(p => p.Msg is DiceStateMsg ds && ds.TableId == replacedB.TableId).Msg as DiceStateMsg;
            Assert(foldingB != null && (DicePhase)foldingB.Phase == DicePhase.Folding, "Expected replacedB to enter Folding on Remove");
            host.Tick(foldingB.AnchorTick + foldingB.PresentationAtMs + DiceGame.FoldDurationMs + 200L);
            Assert(!host.Dice.GetBubbleTableIds(bubble.BubbleId).Contains(replacedB.TableId),
                "Removed Dice table must be purged after FoldDurationMs");
            cap.Sent.Clear();
            SendFrom(senderSid, new DiceRequestMsg { TableId = replacedB.TableId, BoatIndex = 0, Action = DiceAction.Join });
            var staleRemovedJoin = cap.Sent.LastOrDefault(p => p.SessionId == senderSid && p.Msg is DiceResultMsg).Msg as DiceResultMsg;
            Assert(staleRemovedJoin != null && staleRemovedJoin.Result == DiceResultKind.ResyncNeeded &&
                   host.Dice.BuildStateForViewer(replacedB.TableId, senderPlayerGuid) == null &&
                   host.Dice.GetBubbleTableIds(bubble.BubbleId).Length == 0,
                "Stale Join after Folding -> Removed -> PurgeIfRemoved must be rejected without creating a ghost (0,0,0) table");

            // 3. Monotonic CurrentLogicMs() and TimeSyncMsg after Tick(futureMs)
            long futureMs = Math.Max(host.ClockMs, 60000L) + 5000L;
            host.Tick(futureMs);
            host.Tick(futureMs - 1000L);
            cap.Sent.Clear();
            SendFrom(senderSid, new TimeSyncMsg { IsReply = false, ClientSendTick = 98765L });
            TimeSyncMsg timeReply = cap.Sent.LastOrDefault(p => p.SessionId == senderSid && p.Msg is TimeSyncMsg).Msg as TimeSyncMsg;
            Assert(timeReply != null && timeReply.IsReply && timeReply.ClientSendTick == 98765L && timeReply.ServerTick >= futureMs,
                "TimeSyncMsg reply must report monotonic CurrentLogicMs >= max Tick(futureMs)");

            cap.Sent.Clear();
            SendFrom(bystanderSid, new TimeSyncMsg { IsReply = false, ClientSendTick = 98766L });
            TimeSyncMsg timeReply2 = cap.Sent.LastOrDefault(p => p.SessionId == bystanderSid && p.Msg is TimeSyncMsg).Msg as TimeSyncMsg;
            Assert(timeReply2 != null && timeReply2.ServerTick >= timeReply.ServerTick,
                "TimeSyncMsg ServerTick must stay monotonic across subsequent requests");

            // 4. FurstMate PetRequestMsg tags 15/18 and PetStateMsg tag 6 offset-25 purchase Guid unicast routing
            byte[] BuildPetPayload(byte tag, Guid worldId, Guid purchaseId, byte[] tail = null)
            {
                using (var ms = new MemoryStream())
                using (var bw = new BinaryWriter(ms))
                {
                    bw.Write(tag);
                    bw.Write(42L);
                    bw.Write(worldId.ToByteArray());
                    bw.Write(purchaseId.ToByteArray());
                    if (tail != null && tail.Length > 0) bw.Write(tail);
                    bw.Flush();
                    return ms.ToArray();
                }
            }

            Guid petWorld = Guid.NewGuid();
            byte[] tokenFrame = BuildPetPayload(7, petWorld, Guid.Empty).Take(25).ToArray();
            SendFrom(leaderSid, new PetStateMsg { Data = tokenFrame });
            foreach (byte reqTag in new byte[] { 15, 18 })
            {
                Guid purchaseId = Guid.NewGuid();
                uint requesterSid = reqTag == 15 ? senderSid : bystanderSid;
                uint requesterNet = reqTag == 15 ? senderNet : bystanderNet;
                uint otherFollowerSid = reqTag == 15 ? bystanderSid : senderSid;
                byte[] buyTail = new byte[] { 1, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 100, 0, 0, 0, 1 };
                byte[] reqTail = reqTag == 15 ? buyTail : null;
                if (reqTag == 18)
                    SendFrom(requesterSid, new PetRequestMsg { Data = BuildPetPayload(15, petWorld, purchaseId, buyTail) });

                cap.Sent.Clear();
                SendFrom(requesterSid, new PetRequestMsg
                {
                    Data = BuildPetPayload(reqTag, petWorld, purchaseId, reqTail),
                });
                Assert(cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is RelayStampedEnvelopeMsg env &&
                        env.InnerMsgType == MsgType.PetRequest && env.TrueSenderNetId == requesterNet),
                    $"FurstMate PetRequestMsg tag {reqTag} must forward to BubbleLeader");

                cap.Sent.Clear();
                SendFrom(leaderSid, new PetStateMsg
                {
                    Data = BuildPetPayload(6, petWorld, purchaseId, new byte[] { 1, 2, (byte)'o', (byte)'k' }),
                });
                Assert(cap.Sent.Any(p => p.SessionId == requesterSid && p.Msg is PetStateMsg ps && ps.Data[0] == 6),
                    $"FurstMate PetStateMsg tag 6 must unicast back to requester for tag {reqTag}");
                Assert(!cap.Sent.Any(p => p.SessionId == otherFollowerSid && p.Msg is PetStateMsg),
                    $"FurstMate PetStateMsg tag 6 must not leak to non-requesting peer for tag {reqTag}");
                Assert(!cap.Sent.Any(p => p.SessionId == leaderSid && p.Msg is PetStateMsg),
                    $"FurstMate PetStateMsg tag 6 must not echo back to BubbleLeader for tag {reqTag}");
            }
        }

        // 5. Prewarm regression: parked vessel does not clobber active wave prewarm, promotion & remote-leader change re-emit, explicit clear when last active remote-leader leaves
        string prewarmDir = Path.Combine(tempRoot, "prewarm-reg");
        var prewarmCap = new CapturingTransport();
        var prewarmCfg = new ServerConfig { WorldId = "pw-reg-world", Port = 0, CheckpointIntervalSeconds = 120 };
        using (var pwHost = new WorldServerHost(prewarmDir, prewarmCap, prewarmCfg))
        {
            void SendPw(uint sid, INetMessage msg)
            {
                var w = new NetDataWriter();
                msg.Serialize(w);
                byte[] b = w.CopyData();
                pwHost.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            uint AuthPw(uint sid, ClientIdentity id, string name, VesselRecord vessel, int pingMs)
            {
                PlayerRecord pr = pwHost.Database.GetOrCreatePlayer(id.PlayerId, name, "");
                pr.SupportKind = SupportAnchorKind.Vessel;
                pr.SupportVesselId = vessel.VesselId;
                pr.SupportBoatIndex = vessel.BoatIndex;
                pr.SupportPos = Vector3.zero;
                pwHost.OnPeerConnected(sid, "203.0.113." + sid + ":5000");
                pwHost.OnPeerLatencyUpdated(sid, pingMs);
                SendPw(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = prewarmCfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = id.PublicKey,
                });
                var ack0 = prewarmCap.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                byte[] h = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, prewarmCfg.WorldId, id.PublicKey, ack0.ChallengeOrAck);
                SendPw(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = prewarmCfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = id.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(id.PrivateKey, h),
                    CachedTemplateSha256 = pwHost.Checkpoints.TemplateSha256,
                });
                var ack1 = prewarmCap.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
                SendPw(sid, new TemplateRequestMsg { TemplateSha256 = pwHost.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendPw(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = prewarmCap.Sent.Last(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                SendPw(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                return ack1.AssignedNetId;
            }

            VesselRecord homeVessel = pwHost.Database.AddStarterVessel(10, new Vector3(0f, 0f, 0f));
            VesselRecord remoteVessel = pwHost.Database.AddStarterVessel(20, new Vector3(8000f, 0f, 0f));
            VesselRecord parkedVessel = pwHost.Database.AddStarterVessel(30, new Vector3(-8000f, 0f, 0f));

            ClientIdentity idA = IdentityCrypto.GenerateIdentity();
            ClientIdentity idB = IdentityCrypto.GenerateIdentity();
            ClientIdentity idC = IdentityCrypto.GenerateIdentity();
            ClientIdentity idD = IdentityCrypto.GenerateIdentity();

            pwHost.Tick(1000L);
            uint netA = AuthPw(70u, idA, "LeaderA", homeVessel, 10);
            uint netB = AuthPw(71u, idB, "FollowerB", homeVessel, 100);
            uint netC = AuthPw(72u, idC, "RemoteLeaderC", remoteVessel, 10);
            uint netD = AuthPw(73u, idD, "RemoteFollowerD", remoteVessel, 100);

            var s72 = pwHost.Sessions.ById[72u];
            SendPw(72u, new EnvStateMsg
            {
                Tick = pwHost.CurrentLogicMsExternal(),
                Wind = new Vector3(1f, 0f, 0f),
                WindRot = Quaternion.identity,
                WavesRot = Quaternion.identity,
                GlobalTime = 12f,
                LocalTime = 12f,
                Timescale = 1f,
                HasCrest = true,
                CrestOceanTime = 77.5f,
                CrestCurrentMult = 0.4f,
                CrestWavesUp = 1,
                CrestTargetInertiaAngle = 10f,
                CrestWindWavesWeight = 0.6f,
                HostTimeScale = 1f,
                CrestDistanceToLand = 300f,
                CrestSourceBubble = s72.Routing.BubbleId,
                CrestSourceEpoch = s72.Routing.BubbleEpoch,
                CrestSourceLeader = s72.NetId,
                CrestBaseId = 1u,
                CrestActiveMask = 7,
            });
            SendPw(72u, new WavePhasesMsg
            {
                SourceBubble = s72.Routing.BubbleId, SourceEpoch = s72.Routing.BubbleEpoch, SourceLeader = s72.NetId,
                BaseId = 1u, ServerTick = pwHost.CurrentLogicMsExternal(), OceanTime = 77.5f, Rate = 1f, ActiveMask = 7, WavesInertia = 10f,
                Layouts = new uint[] { 10u, 11u, 12u }, Directions = new float[] { 0f, 0f, 0f }, Weights = new float[] { 0.6f, 0.5f, 0.5f },
                Sets = new[] { new[] { 0.4f }, new[] { 0.8f }, new[] { 0.9f } },
            });

            long pwTick = 2000L;
            prewarmCap.Sent.Clear();
            remoteVessel.RealPos = new Vector3(1600f, 0f, 0f);
            SendPw(72u, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = remoteVessel.BoatIndex, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            SendPw(73u, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = remoteVessel.BoatIndex, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            pwHost.Tick(pwTick += 500L);

            var activePrewarm = prewarmCap.Sent.LastOrDefault(p => p.SessionId == 70u && p.Msg is BubblePrewarmMsg).Msg as BubblePrewarmMsg;
            Assert(activePrewarm != null && activePrewarm.TargetLeaderNetId == netC &&
                   activePrewarm.IncomingVessels.Any(v => v.BoatIndex == remoteVessel.BoatIndex),
                "Expected LeaderA to receive active BubblePrewarmMsg targeting RemoteLeaderC");

            // Parked vessel enters prewarm AFTER active remote-leader prewarm (on opposite side so it stays uncrewed, AssignedBubbleId == 0): must emit parked manifest without explicit wave-clear
            prewarmCap.Sent.Clear();
            parkedVessel.RealPos = new Vector3(-1800f, 0f, 0f);
            pwHost.Tick(pwTick += 500L);
            var parkedMsgs = prewarmCap.Sent.Where(p => p.SessionId == 70u && p.Msg is BubblePrewarmMsg).Select(p => (BubblePrewarmMsg)p.Msg).ToList();
            Assert(parkedMsgs.Count == 1 &&
                   parkedMsgs[0].TargetLeaderNetId == 0u &&
                   parkedMsgs[0].IncomingVessels.Length == 1 &&
                   parkedMsgs[0].IncomingVessels[0].BoatIndex == parkedVessel.BoatIndex,
                "Expected parked vessel arrival to send only parked manifest without explicit empty wave-clear");

            // Promote FollowerB -> Leader while remoteVessel + parkedVessel remain in prewarm
            prewarmCap.Sent.Clear();
            pwHost.OnPeerDisconnected(70u, "promote-test");
            pwHost.Tick(pwTick += 500L);
            int bAssignIdx = prewarmCap.Sent.FindLastIndex(p => p.SessionId == 71u && p.Msg is BubbleAssignMsg ba && ba.LeaderNetId == netB);
            int bPrewarmIdx = prewarmCap.Sent.FindLastIndex(p => p.SessionId == 71u && p.Msg is BubblePrewarmMsg bp && bp.TargetLeaderNetId == netC && bp.IncomingVessels.Length > 0);
            Assert(bAssignIdx >= 0 && bPrewarmIdx > bAssignIdx,
                $"Expected promoted FollowerB to receive active BubblePrewarmMsg after BubbleAssignMsg (assign={bAssignIdx}, prewarm={bPrewarmIdx})");

            // Remote bubble leader failover (C -> D) while remoteVessel remains in prewarm: B must receive updated TargetLeaderNetId == netD
            prewarmCap.Sent.Clear();
            pwHost.OnPeerDisconnected(72u, "remote-failover");
            pwHost.Tick(pwTick += 500L);
            var updatedLeaderPrewarm = prewarmCap.Sent.LastOrDefault(p => p.SessionId == 71u && p.Msg is BubblePrewarmMsg bp && bp.TargetLeaderNetId == netD && bp.IncomingVessels.Length > 0).Msg as BubblePrewarmMsg;
            Assert(updatedLeaderPrewarm != null && updatedLeaderPrewarm.IncomingVessels.Any(v => v.BoatIndex == remoteVessel.BoatIndex),
                "Expected BubblePrewarmMsg re-emission with updated TargetLeaderNetId when remote prewarm leader changes");

            // Remote vessel leaves prewarm while parkedVessel REMAINS in prewarm -> explicit wave-clear must be emitted
            prewarmCap.Sent.Clear();
            remoteVessel.RealPos = new Vector3(8000f, 0f, 0f);
            SendPw(73u, new PlayerStateMsg { Frame = CoordFrame.Boat, BoatIndex = remoteVessel.BoatIndex, Pos = Vector3.zero, Rot = Quaternion.identity, Vel = Vector3.zero });
            pwHost.Tick(pwTick += 500L);
            var clearMsg = prewarmCap.Sent.LastOrDefault(p => p.SessionId == 71u && p.Msg is BubblePrewarmMsg).Msg as BubblePrewarmMsg;
            Assert(clearMsg != null &&
                   clearMsg.IncomingVessels.Length == 0 &&
                   clearMsg.TargetLeaderNetId == 0u &&
                   clearMsg.Cycle.CurrentTime < 0f,
                "Expected explicit wave-clear BubblePrewarmMsg when last active remote-leader vessel leaves prewarm even if parked vessel remains");
        }

        // 6. SeaLife bubble-merge migration when OwnerNetId wins merged bubble leadership
        string slDir = Path.Combine(tempRoot, "sealife-merge-reg");
        var slCap = new CapturingTransport();
        var slCfg = new ServerConfig { WorldId = "sl-merge-world", Port = 0, CheckpointIntervalSeconds = 120 };
        using (var slHost = new WorldServerHost(slDir, slCap, slCfg))
        {
            void SendSl(uint sid, INetMessage msg)
            {
                var w = new NetDataWriter();
                msg.Serialize(w);
                byte[] b = w.CopyData();
                slHost.OnPacketReceived(sid, PeerExt.ChannelFor(msg.Type), DeliveryMethod.ReliableOrdered, msg.Type, new ArraySegment<byte>(b, 0, b.Length));
            }

            uint AuthSl(uint sid, ClientIdentity id, string name, Vector3 pos, int pingMs)
            {
                PlayerRecord pr = slHost.Database.GetOrCreatePlayer(id.PlayerId, name, "");
                pr.SupportKind = SupportAnchorKind.Shore;
                pr.SupportPos = pos;
                slHost.OnPeerConnected(sid, "203.0.113." + sid + ":5000");
                slHost.OnPeerLatencyUpdated(sid, pingMs);
                SendSl(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 0,
                    WorldId = slCfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = id.PublicKey,
                });
                var ack0 = slCap.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode == 0).Msg as HelloExtAckMsg;
                byte[] h = IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version, slCfg.WorldId, id.PublicKey, ack0.ChallengeOrAck);
                SendSl(sid, new HelloExtMsg
                {
                    ProtocolVersion = Protocol.Version,
                    RequestedMode = 1,
                    WorldId = slCfg.WorldId,
                    PlayerName = name,
                    IdentityPubKey = id.PublicKey,
                    AuthSignature = IdentityCrypto.Sign(id.PrivateKey, h),
                    CachedTemplateSha256 = slHost.Checkpoints.TemplateSha256,
                    Capabilities = new[]
                    {
                        new ModCapabilityEntry
                        {
                            Guid = "com.yourname.sailwind.sealifeplugin",
                            Version = "0.1.20",
                            FeatureFlags = (ulong)ModFeatures.SeaLife,
                        },
                    },
                });
                var ack1 = slCap.Sent.Last(p => p.SessionId == sid && p.Msg is HelloExtAckMsg a && a.Mode != 0).Msg as HelloExtAckMsg;
                SendSl(sid, new TemplateRequestMsg { TemplateSha256 = slHost.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
                SendSl(sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = slCap.Sent.Last(p => p.SessionId == sid && p.Msg is CatchUpBarrierMsg).Msg as CatchUpBarrierMsg;
                SendSl(sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                return ack1.AssignedNetId;
            }

            ClientIdentity slA = IdentityCrypto.GenerateIdentity();
            ClientIdentity slF = IdentityCrypto.GenerateIdentity();
            ClientIdentity slB = IdentityCrypto.GenerateIdentity();

            uint netA = AuthSl(80u, slA, "LeaderA", new Vector3(0f, 0f, 0f), 200);
            uint netF = AuthSl(81u, slF, "FollowerF", new Vector3(5f, 0f, 0f), 200);
            uint netB = AuthSl(82u, slB, "WinnerB", new Vector3(4000f, 0f, 0f), 20);
            Assert(slHost.Clusterer.CurrentBubbles.Count == 2, "Expected 2 isolated bubbles before SeaLife merge");

            // Bubble 1 (LeaderA) spawns FinWhale (srvId 1); Bubble 2 (WinnerB) spawns Orca (srvId 2)
            SendSl(80u, new SeaLifeMsg
            {
                Action = SeaLifeAction.Spawn,
                Tick = 10L,
                Prefab = "FinWhale",
                Scale = Vector3.one,
                Spawn = new SeaLifePose { Id = 201u, Position = new Vector3(10f, 0f, 0f), Rotation = Quaternion.identity, Velocity = Vector3.forward, Swim = 1f },
            });
            SendSl(82u, new SeaLifeMsg
            {
                Action = SeaLifeAction.Spawn,
                Tick = 11L,
                Prefab = "Orca",
                Scale = Vector3.one,
                Spawn = new SeaLifePose { Id = 101u, Position = new Vector3(15f, 0f, 0f), Rotation = Quaternion.identity, Velocity = Vector3.forward, Swim = 1f },
            });

            // WinnerB approaches Bubble 1 -> merges into Bubble 1 with WinnerB winning leadership (RTT 20ms vs 200ms)
            slCap.Sent.Clear();
            SendSl(82u, new PlayerStateMsg { Frame = CoordFrame.World, Pos = new Vector3(10f, 0f, 0f), Rot = Quaternion.identity, Vel = Vector3.zero });
            slHost.Tick(slHost.ClockMs + 500L);
            Assert(slHost.Clusterer.CurrentBubbles.Count == 1, "Expected bubbles to merge into 1");
            ActiveBubble merged = slHost.Clusterer.CurrentBubbles.Values.First();
            Assert(merged.LeaderNetId == netB, "Expected WinnerB to win merged bubble leadership");

            // A and F must receive BubbleAssign BEFORE WinnerB's migrated Orca Spawn, and NO Despawn for Orca (srvId 2)
            int assignAIdx = slCap.Sent.FindLastIndex(p => p.SessionId == 80u && p.Msg is BubbleAssignMsg ba && ba.LeaderNetId == netB);
            int spawnAIdx = slCap.Sent.FindIndex(p => p.SessionId == 80u && p.Msg is SeaLifeMsg sm && sm.Action == SeaLifeAction.Spawn && sm.Prefab == "Orca");
            int assignFIdx = slCap.Sent.FindLastIndex(p => p.SessionId == 81u && p.Msg is BubbleAssignMsg ba && ba.LeaderNetId == netB);
            int spawnFIdx = slCap.Sent.FindIndex(p => p.SessionId == 81u && p.Msg is SeaLifeMsg sm && sm.Action == SeaLifeAction.Spawn && sm.Prefab == "Orca");
            Assert(assignAIdx >= 0 && spawnAIdx > assignAIdx, $"Expected BubbleAssign before migrated SeaLife Spawn for A (assign={assignAIdx}, spawn={spawnAIdx})");
            Assert(assignFIdx >= 0 && spawnFIdx > assignFIdx, $"Expected BubbleAssign before migrated SeaLife Spawn for F (assign={assignFIdx}, spawn={spawnFIdx})");
            uint orcaSrvId = ((SeaLifeMsg)slCap.Sent[spawnAIdx].Msg).Spawn.Id;
            Assert(!slCap.Sent.Any(p => p.Msg is SeaLifeMsg sm && sm.Action == SeaLifeAction.Despawn && sm.DespawnId == orcaSrvId),
                "Migrated SeaLife owned by new merged bubble leader must NOT be despawned");
            Assert(slCap.Sent.Any(p => p.SessionId == 81u && p.Msg is SeaLifeMsg sm && sm.Action == SeaLifeAction.Despawn && sm.DespawnId != orcaSrvId),
                "Demoted former leader's SeaLife must be despawned to former follower");

            // Subsequent Pose update from WinnerB must still remap RawId=101 -> orcaSrvId and reach merged peers
            slCap.Sent.Clear();
            SendSl(82u, new SeaLifeMsg
            {
                Action = SeaLifeAction.Poses,
                Tick = 20L,
                Poses = new[] { new SeaLifePose { Id = 101u, Position = new Vector3(20f, 0f, 0f), Rotation = Quaternion.identity, Velocity = Vector3.forward, Swim = 1f } },
            });
            Assert(slCap.Sent.Any(p => p.SessionId == 80u && p.Msg is SeaLifeMsg sm && sm.Action == SeaLifeAction.Poses && sm.Poses[0].Id == orcaSrvId) &&
                   slCap.Sent.Any(p => p.SessionId == 81u && p.Msg is SeaLifeMsg sm && sm.Action == SeaLifeAction.Poses && sm.Poses[0].Id == orcaSrvId),
                "Expected subsequent SeaLife Poses from merged leader to route with preserved server ID");
        }
    }

    private static byte[] BuildSyntheticNrbfSave(int day, float timeOfDay, int boatSceneIndex)
    {
        using (var ms = new MemoryStream())
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            // SerializedStreamHeader: recordType=0, rootId=1, headerId=-1, major=1, minor=0
            bw.Write((byte)0);
            bw.Write(1);
            bw.Write(-1);
            bw.Write(1);
            bw.Write(0);

            // BinaryLibrary id=2
            bw.Write((byte)12);
            bw.Write(2);
            bw.Write("Assembly-CSharp");

            // ClassWithMembersAndTypes id=1: SaveContainer
            bw.Write((byte)5);
            bw.Write(1);
            bw.Write("SaveContainer");
            bw.Write(5); // memberCount
            bw.Write("day");
            bw.Write("time");
            bw.Write("lastVisitedPort");
            bw.Write("savedObjects");
            bw.Write("savedPrefabs");
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0); // Primitives
            bw.Write((byte)4); bw.Write((byte)4); // Class
            bw.Write((byte)8); // Int32
            bw.Write((byte)11); // Single
            bw.Write((byte)8); // Int32
            bw.Write("SaveObjectData[]"); bw.Write(2);
            bw.Write("SavePrefabData[]"); bw.Write(2);
            bw.Write(2); // libraryId

            bw.Write(day);
            bw.Write(timeOfDay);
            bw.Write(0);
            bw.Write((byte)9); bw.Write(10); // ref savedObjects
            bw.Write((byte)9); bw.Write(20); // ref savedPrefabs

            // ArraySingleObject id=10 length=1
            bw.Write((byte)16);
            bw.Write(10);
            bw.Write(1);
            bw.Write((byte)9); bw.Write(11);

            // SaveObjectData id=11
            bw.Write((byte)5);
            bw.Write(11);
            bw.Write("SaveObjectData");
            bw.Write(3);
            bw.Write("sceneIndex");
            bw.Write("extraSetting");
            bw.Write("customization");
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)2); // Int32, Bool, Object
            bw.Write((byte)8);
            bw.Write((byte)1);
            bw.Write(2);
            bw.Write(boatSceneIndex);
            bw.Write(true);
            bw.Write((byte)9); bw.Write(12); // non-null customization ref

            // Dummy SaveBoatCustomizationData id=12 (zero fields ->HasCustomization=true)
            bw.Write((byte)5);
            bw.Write(12);
            bw.Write("SaveBoatCustomizationData");
            bw.Write(0);
            bw.Write(2);

            // ArraySingleObject id=20 length=2 (1 belt slot=0 skipped, 1 world item slot=-1 counted)
            bw.Write((byte)16);
            bw.Write(20);
            bw.Write(2);
            bw.Write((byte)9); bw.Write(21);
            bw.Write((byte)9); bw.Write(22);

            // SavePrefabData id=21 (belt slot 0)
            bw.Write((byte)5);
            bw.Write(21);
            bw.Write("SavePrefabData");
            bw.Write(3);
            bw.Write("prefabIndex");
            bw.Write("inventorySlot");
            bw.Write("instanceId");
            bw.Write((byte)0); bw.Write((byte)0); bw.Write((byte)0);
            bw.Write((byte)8); bw.Write((byte)8); bw.Write((byte)8);
            bw.Write(2);
            bw.Write(1);
            bw.Write(0);
            bw.Write(1001);

            // SavePrefabData id=22 (world item slot -1)
            bw.Write((byte)1); // ClassWithId referencing metadata id=21
            bw.Write(22);
            bw.Write(21);
            bw.Write(2);
            bw.Write(-1);
            bw.Write(1002);

            bw.Write((byte)11); // MessageEnd
            return ms.ToArray();
        }
    }

    private static void TestDedicatedWorldLockShareRead(string tempRoot)
    {
        string lockWorldDir = Path.Combine(tempRoot, "world-lock-share");
        Directory.CreateDirectory(lockWorldDir);
        using (var writer = new CheckpointWriter(lockWorldDir))
        {
            writer.AcquireWorldLock();
            string lockPath = Path.Combine(lockWorldDir, "world.lock");
            Assert(File.Exists(lockPath), "Expected AcquireWorldLock to create world.lock");

            bool writeProbeThrew = false;
            try
            {
                using (var exclusive = new FileStream(lockPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                {
                }
            }
            catch (IOException)
            {
                writeProbeThrew = true;
            }
            Assert(writeProbeThrew, "Expected FileShare.None write probe to fail while world.lock is held");

            bool secondWriterThrew = false;
            try { using (var second = new CheckpointWriter(lockWorldDir)) second.AcquireWorldLock(); }
            catch (IOException) { secondWriterThrew = true; }
            Assert(secondWriterThrew, "A second server must not open the same world");

            // Off Windows the lock is exclusive for .NET readers too (CheckpointWriter.OpenWriterLock).
            if (!OperatingSystem.IsWindows()) return;

            using (var readerStream = new FileStream(lockPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(readerStream, Encoding.UTF8))
            {
                string lockText = sr.ReadToEnd();
                Assert(lockText.Contains("pid=" + Process.GetCurrentProcess().Id, StringComparison.Ordinal),
                    "Expected world.lock to remain readable with PID while held: " + lockText);
            }
        }
    }

    private static void PumpAllClients(WorldServerHost host, IReadOnlyList<TestUdpClient> clients, int ticks)
    {
        for (int i = 0; i < ticks; i++)
        {
            host.Tick(host.ClockMs);
            for (int c = 0; c < clients.Count; c++)
                clients[c].Net.PollEvents();
            Thread.Sleep(15);
        }
    }

    private static void PumpUntilAll(Func<bool> condition, int timeoutMs, WorldServerHost host, params TestUdpClient[] clients)
    {
        var sw = Stopwatch.StartNew();
        while (!condition())
        {
            if (sw.ElapsedMilliseconds > timeoutMs)
                throw new TimeoutException("Timed out waiting for multi-client condition.");
            PumpAllClients(host, clients, 1);
        }
    }

    private static void JoinInteractiveClient(
        WorldServerHost host,
        int port,
        ServerConfig cfg,
        TestUdpClient client,
        string name,
        Func<SpawnOptionsMsg, SpawnSelectMsg> pickSpawn,
        params TestUdpClient[] existingClients)
    {
        var all = new List<TestUdpClient>(existingClients) { client }.ToArray();
        client.SupportsInteractiveSpawn = true;
        client.Connect(port, cfg.WorldId, name);
        PumpUntilAll(() => client.Peer != null && client.Peer.ConnectionState == ConnectionState.Connected, 5000, host, all);

        int prevOpts = client.ReceivedSpawnOptions.Count;
        client.SendHello(cfg.WorldId, name, host.Checkpoints.TemplateSha256);
        PumpUntilAll(() => client.ReceivedSpawnOptions.Count > prevOpts, 5000, host, all);
        Assert(client.BootstrapBegins == 0, "Expected interactive spawn selection to gate JoinBootstrapBegin");

        SpawnOptionsMsg opts = client.ReceivedSpawnOptions[client.ReceivedSpawnOptions.Count - 1];
        SpawnSelectMsg choice = pickSpawn(opts);
        int prevEnds = client.BootstrapEnds;
        client.Send(choice);
        PumpUntilAll(() => client.BootstrapEnds > prevEnds, 5000, host, all);

        int prevGrants = client.SpawnGrants;
        // Grant shares only the interactive channel. ACK requires the final sequence across all three.
        int prevBarriers = client.CatchUpBarriers;
        client.Send(new ClientBootstrapReadyMsg
        {
            SessionId = client.AssignedNetId,
            AppliedBaselineTick = client.BaselineTick,
            SceneLoadOk = true,
        });
        PumpUntilAll(() => client.SpawnGrants > prevGrants && client.CatchUpBarriers >= prevBarriers + 3, 5000, host, all);
        client.Send(new CatchUpAckMsg { SubscriptionId = client.SubscriptionId, LastSeq = client.MaxBarrierSeq });
    }

    private static void JoinReturningClient(
        WorldServerHost host,
        int port,
        ServerConfig cfg,
        TestUdpClient client,
        string name,
        params TestUdpClient[] existingClients)
    {
        var all = new List<TestUdpClient>(existingClients) { client }.ToArray();
        client.SupportsInteractiveSpawn = true;
        client.Connect(port, cfg.WorldId, name);
        PumpUntilAll(() => client.Peer != null && client.Peer.ConnectionState == ConnectionState.Connected, 5000, host, all);

        int prevEnds = client.BootstrapEnds;
        client.SendHello(cfg.WorldId, name, host.Checkpoints.TemplateSha256);
        PumpUntilAll(() => client.BootstrapEnds > prevEnds, 5000, host, all);
        Assert(client.ReceivedSpawnOptions.Count == 0, "Expected returning player to skip SpawnOptionsMsg");

        int prevGrants = client.SpawnGrants;
        // Grant shares only the interactive channel. ACK requires the final sequence across all three.
        int prevBarriers = client.CatchUpBarriers;
        client.Send(new ClientBootstrapReadyMsg
        {
            SessionId = client.AssignedNetId,
            AppliedBaselineTick = client.BaselineTick,
            SceneLoadOk = true,
        });
        PumpUntilAll(() => client.SpawnGrants > prevGrants && client.CatchUpBarriers >= prevBarriers + 3, 5000, host, all);
        client.Send(new CatchUpAckMsg { SubscriptionId = client.SubscriptionId, LastSeq = client.MaxBarrierSeq });
    }

    private static void TestInteractiveSpawnAndReconnectSkip(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "spawn-choice-world");
        var cfg = new ServerConfig
        {
            WorldId = "spawn-choice-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        ClientIdentity savedIdentity;
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "spawn test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            {
                savedIdentity = c1.Identity;
                SpawnOptionsMsg capturedOpts = null;
                JoinInteractiveClient(host, port, cfg, c1, "Explorer", opts =>
                {
                    capturedOpts = opts;
                    Assert(opts.CrewMode == 0, "Expected solo_teams CrewMode=0");
                    Assert(opts.Options.Length == 3, "Expected 3 starter region options in solo_teams, got " + opts.Options.Length);
                    SpawnOptionDto emerald = opts.Options.First(o => o.Region == 1);
                    return new SpawnSelectMsg { OptionId = emerald.OptionId, Kind = emerald.Kind, Region = 1, VesselId = emerald.VesselId };
                });

                PumpUntilAll(() => host.PlayingCount == 1 && c1.ReceivedCrewRosters.Count >= 1, 5000, host, c1);
                Assert(host.Database.Players.TryGetValue(c1.Identity.PlayerId, out PlayerRecord pr), "Expected player record");
                Assert(pr.HasCompletedInitialSpawn, "Expected HasCompletedInitialSpawn=true after selection");
                Assert(pr.Currencies[1] > 0, "Expected Emerald starter currency seeded");
                Assert(pr.SupportKind == SupportAnchorKind.Shore,
                    "Expected primary Emerald starter spawn on dock shore, got " + pr.SupportKind);
                Assert(host.Database.Vessels.Values.Any(v => v.BoatIndex == 90 && v.OwnerCrewId == pr.CrewId),
                    "Expected Emerald Kakham (#90) owned by player's crew");
                Assert(c1.ReceivedCrewRosters.Any(r => r.CrewBoatIndices.Contains((ushort)90)),
                    "Expected CrewRosterState with owned boat #90");

                // Reconnect same identity with SupportsInteractiveSpawn=true -> must skip SpawnOptions
                c1.Net.Stop();
                PumpUntilAll(() => host.PlayingCount == 0, 5000, host);

                var c1b = new TestUdpClient();
                typeof(TestUdpClient).GetField("Identity").SetValue(c1b, savedIdentity);
                try
                {
                    c1b.SupportsInteractiveSpawn = true;
                    c1b.Connect(port, cfg.WorldId, "Explorer");
                    PumpUntilAll(() => c1b.Peer != null && c1b.Peer.ConnectionState == ConnectionState.Connected, 5000, host, c1b);
                    c1b.SendHello(cfg.WorldId, "Explorer", host.Checkpoints.TemplateSha256);
                    PumpUntilAll(() => c1b.BootstrapEnds == 1, 5000, host, c1b);
                    Assert(c1b.ReceivedSpawnOptions.Count == 0, "Expected returning player to skip SpawnOptionsMsg");
                }
                finally
                {
                    c1b.Dispose();
                }
            }
        }
    }

    private static void TestBoatSlots()
    {
        var db = new WorldDatabase();
        void Add(ushort slot, int prefab)
        {
            var v = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = slot, PrefabIndex = prefab };
            db.Vessels.Add(v.VesselId, v);
            db.VesselByBoatIndex.Add(slot, v.VesselId);
        }
        foreach (ushort slot in new ushort[] { 44, 255, 256, 300, 322, 999, 1000, 9999 }) Add(slot, slot);
        Add(1010, 10);
        Assert(db.AllocateClonedBoatIndex() == 10000, "first new clone must leave 1..9999 for scene objects");
        Add(10000, 300);
        var loaded = new WorldDatabase();
        loaded.LoadWorldState(db.SerializeWorldState());
        foreach (var v in db.Vessels.Values)
        {
            Assert(loaded.TryGetVesselByBoatIndex(v.BoatIndex, out var saved) && saved.VesselId == v.VesselId &&
                saved.PrefabIndex == v.PrefabIndex && saved.IsDynamicClone == (v.BoatIndex == 1010 || v.BoatIndex == 10000),
                "boat identity changed during reload at " + v.BoatIndex);
        }
        Assert(loaded.AllocateClonedBoatIndex() == 10010, "new clone must skip occupied block");
        loaded.NextBoatIndex = 1000;
        var extra = loaded.AddStarterVessel(10, Vector3.zero);
        Assert(!extra.IsDynamicClone && extra.BoatIndex < 1000, "anonymous ID mistaken for a legacy clone");
        loaded.VesselByBoatIndex[10011] = Guid.NewGuid();
        loaded.VesselByBoatIndex[10029] = Guid.NewGuid();
        Assert(loaded.AllocateClonedBoatIndex() == 10030, "occupied children and anchors reserve their entire blocks");
        var reserved = new HashSet<ushort>(Enumerable.Range(1, 999).Select(i => (ushort)i)) { 10031 };
        Assert(loaded.PeekNextBoatIndex(reserved) == 10040 && loaded.AllocateBoatIndex(reserved) == 10040,
            "a full anonymous pool must fall back to a complete free clone block");
        for (int i = 10010; i <= 65400; i += 10) loaded.VesselByBoatIndex[(ushort)i] = Guid.NewGuid();
        Assert(loaded.AllocateClonedBoatIndex() == 0, "a full registry must not reuse a child or anchor slot");
        var old = new WorldDatabase();
        var last = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 9998, PrefabIndex = 10 };
        old.Vessels.Add(last.VesselId, last);
        old.VesselByBoatIndex.Add(last.BoatIndex, last.VesselId);
        Assert(old.AllocateClonedBoatIndex() == 10010, "an old unaligned clone can straddle the new boundary");
    }

    private static void TestFourSoloPlayersCloneStarterBoats(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "clone-4-solo");
        var cfg = new ServerConfig
        {
            WorldId = "clone-4-solo-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "clone test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            using (var c3 = new TestUdpClient())
            using (var c4 = new TestUdpClient())
            {
                SpawnSelectMsg PickAlAnkh(SpawnOptionsMsg opts) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };

                JoinInteractiveClient(host, port, cfg, c1, "Solo1", PickAlAnkh);
                var mod = new SmokeV4ProviderPlugin();
                host.RegisterServerPluginV4(mod);
                JoinInteractiveClient(host, port, cfg, c2, "Solo2", PickAlAnkh, c1);
                JoinInteractiveClient(host, port, cfg, c3, "Solo3", PickAlAnkh, c1, c2);
                JoinInteractiveClient(host, port, cfg, c4, "Solo4", PickAlAnkh, c1, c2, c3);
                bool ReceivedStarter(TestUdpClient client, ushort boatIndex, bool needsDock) =>
                    client.ReceivedLifecycles.Any(msg => msg.Succeeded && msg.ErrorReason == "initial-starter" &&
                        msg.BoatIndex == boatIndex && msg.Manifest != null &&
                        msg.Manifest.VesselId == msg.VesselId && msg.Manifest.PrefabIndex == 10 &&
                        msg.Manifest.NeedsInitialDockMooring == needsDock && msg.Manifest.Anchor.Set != needsDock);
                PumpUntilAll(() => host.PlayingCount == 4 &&
                    ReceivedStarter(c1, 10000, true) && ReceivedStarter(c1, 10010, true) &&
                    ReceivedStarter(c2, 10010, true) && ReceivedStarter(c1, 10020, false) &&
                    ReceivedStarter(c2, 10020, false) && ReceivedStarter(c3, 10020, false),
                    5000, host, c1, c2, c3, c4);

                List<VesselRecord> dhows = host.Database.Vessels.Values
                    .Where(v => v.PrefabIndex == 10)
                    .OrderBy(v => v.BoatIndex)
                    .ToList();
                foreach (var client in new[] { c1, c2, c3 })
                {
                    var player = host.Database.Players[client.Identity.PlayerId];
                    var ship = dhows.Single(v => v.OwnerCrewId == player.CrewId);
                    var grant = client.ReceivedAll.OfType<SpawnGrantMsg>().Last();
                    Assert(WorldDatabase.TryIdentifyStarterPierBerth(ship.RealPos, out var dock) &&
                           grant.SupportKind == (byte)SupportAnchorKind.Shore &&
                           (grant.PosePos - dock.PlayerDockPos).sqrMagnitude < 0.0001f &&
                           (player.SupportPos - dock.PlayerDockPos).sqrMagnitude < 0.0001f &&
                           grant.PoseRot == dock.PlayerDockRot, "Wrong pier pose for #" + ship.BoatIndex);
                }
                // Existing peers receive an ordered update. New peers receive the same catalog on join.
                var liveDock = c1.ReceivedAll.OfType<ModStateDeltaMsg>()
                    .Where(m => m.ModId == WorldServerHost.SystemServerEndpointsModId)
                    .SelectMany(m => m.Entries).Last(e => e.KeyId == WorldServerHost.SystemBerthKeyId);
                var joinDock = c2.ReceivedAll.OfType<ModStateBaselineMsg>().SelectMany(m => m.Entries)
                    .Last(e => e.ModId == WorldServerHost.SystemServerEndpointsModId && e.KeyId == WorldServerHost.SystemBerthKeyId);
                var custom = VesselSpawnService.PierBerthSpec.DecodeDock(joinDock.Value);
                Assert(liveDock.Value.SequenceEqual(joinDock.Value) &&
                       VesselSpawnService.TryIdentifyPierBerth(new Vector3(12365f, -0.5f, -6790f), out var dockMatch, new[] { custom }) &&
                       dockMatch.FirstBollard == "mod_b1" && dockMatch.SecondBollard == "mod_b2", "Custom docks lost on wire");

                var deckPos = new SailwindCoop.Server.Contracts.WorldVec3(1f, 2f, 3f);
                Assert(mod.Ctx.Items.SpawnItem(12, SailwindCoop.Server.Contracts.ContractItemPlacementKind.VesselDeck,
                    dhows[0].VesselId, deckPos, SailwindCoop.Server.Contracts.WorldQuat.Identity,
                    c1.Identity.PlayerId, dhows[0].OwnerCrewId, out uint itemId, out string itemError), itemError);
                PumpUntilAll(() => c1.ReceivedAll.OfType<ItemOwnershipMsg>().Any(m => m.ItemId == itemId && m.Owner == dhows[0].OwnerCrewId),
                    5000, host, c1, c2, c3, c4);
                var spawn = c1.ReceivedAll.OfType<SpawnObjectMsg>().Last(m => m.InstanceId == itemId);
                Assert(spawn.IsSnapshot && spawn.IsBaselineItem && spawn.Frame == CoordFrame.Boat &&
                       spawn.BoatIndex == dhows[0].BoatIndex && spawn.Pos == host.Database.Items[itemId].LocalPos &&
                       spawn.CargoPort == -1, "Plugin item must use the dedicated body-local snapshot path");

                Assert(dhows.Count == 4, "Expected 4 Al'Ankh dhows, got " + dhows.Count);
                Assert(dhows.Select(v => (int)v.BoatIndex).SequenceEqual(new[] { 10, 10000, 10010, 10020 }),
                    "Unexpected cloned boat indices: " + string.Join(",", dhows.Select(v => v.BoatIndex)));
                Assert(dhows.Select(v => v.OwnerCrewId).Distinct().Count() == 4 && dhows.All(v => v.OwnerCrewId != Guid.Empty),
                    "Expected 4 distinct non-empty OwnerCrewIds");
                // Neverdin has 3 pier berths (#10, #10000, #10010 moored at pier; #10020 anchored in deep harbour)
                Assert(dhows.Take(3).All(v => v.NeedsInitialDockMooring && !v.AnchorSet),
                    "Expected first 3 Neverdin starter boats moored at pier (NeedsInitialDockMooring=true, AnchorSet=false)");
                Assert(!dhows[3].NeedsInitialDockMooring && dhows[3].AnchorSet,
                    "Expected 4th Neverdin starter boat anchored in harbour (AnchorSet=true)");
                var reservedBollards = new HashSet<string>();
                for (int region = 0; region < 3; region++)
                    foreach (var berth in WorldDatabase.GetRegionStarterBerths(region))
                    {
                        Assert(WorldDatabase.TryIdentifyStarterPierBerth(berth.BoatPos, out var identified) &&
                            identified.FirstBollard == berth.FirstBollard && identified.SecondBollard == berth.SecondBollard &&
                            reservedBollards.Add(berth.FirstBollard) && reservedBollards.Add(berth.SecondBollard),
                            "Every pier berth must have its own disjoint pair of named bollards");
                    }
                Assert(!WorldDatabase.TryIdentifyStarterPierBerth(dhows[3].RealPos, out _),
                    "Harbour anchorage must not resolve to a pier berth");
                Assert(host.Database.Players[c2.Identity.PlayerId].SupportKind == SupportAnchorKind.Shore &&
                       host.Database.Players[c3.Identity.PlayerId].SupportKind == SupportAnchorKind.Shore,
                    "Expected pier-berthed players 2 and 3 to spawn on Neverdin pier");
                Assert(host.Database.Players[c4.Identity.PlayerId].SupportKind == SupportAnchorKind.Vessel &&
                       host.Database.Players[c4.Identity.PlayerId].SupportBoatIndex == 10020,
                    "Expected anchored 4th player to spawn aboard boat #10020");

                for (int i = 0; i < dhows.Count; i++)
                {
                    for (int j = i + 1; j < dhows.Count; j++)
                    {
                        float dx = dhows[i].RealPos.x - dhows[j].RealPos.x;
                        float dz = dhows[i].RealPos.z - dhows[j].RealPos.z;
                        double dist = Math.Sqrt(dx * dx + dz * dz);
                        double minDist = (i < 3 && j < 3) ? WorldDatabase.StarterPierBerthOccupancyRadius : 18.0;
                        Assert(dist >= minDist, "Starter berths too close (" + dist.ToString("F2") + "m) between #" + dhows[i].BoatIndex + " and #" + dhows[j].BoatIndex);
                    }
                }

                // Also verify Emerald (2 pier berths: #90 + 1 cloned pier, 3rd anchored) and Aestrin (3 pier berths: #40 + 2 cloned pier, 4th anchored)
                WorldDatabase dbEmerald = WorldDatabase.CreateStarterWorld("berth-check-emerald", 1);
                Assert(dbEmerald.TryFindFreeStarterPierBerth(1, out WorldDatabase.StarterPierBerth emBerth1),
                    "Expected 2nd pier berth free at Crab Beach");
                dbEmerald.Vessels[Guid.NewGuid()] = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 10000, PrefabIndex = 90, RealPos = emBerth1.BoatPos };
                Assert(!dbEmerald.TryFindFreeStarterPierBerth(1, out _),
                    "Expected Crab Beach pier full after 2 boats");
                Vector3 emAnchor = dbEmerald.FindHarbourAnchoragePose(1);
                Assert(dbEmerald.Vessels.Values.All(v => Math.Sqrt((v.RealPos.x - emAnchor.x) * (v.RealPos.x - emAnchor.x) + (v.RealPos.z - emAnchor.z) * (v.RealPos.z - emAnchor.z)) >= 18.0),
                    "Expected Crab Beach anchorage >= 18m from all pier boats");

                WorldDatabase dbAestrin = WorldDatabase.CreateStarterWorld("berth-check-aestrin", 2);
                Assert(dbAestrin.TryFindFreeStarterPierBerth(2, out WorldDatabase.StarterPierBerth aeBerth1),
                    "Expected 2nd pier berth free at Siren Song");
                dbAestrin.Vessels[Guid.NewGuid()] = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 10000, PrefabIndex = 40, RealPos = aeBerth1.BoatPos };
                Assert(dbAestrin.TryFindFreeStarterPierBerth(2, out WorldDatabase.StarterPierBerth aeBerth2),
                    "Expected 3rd pier berth free at Siren Song");
                dbAestrin.Vessels[Guid.NewGuid()] = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 10010, PrefabIndex = 40, RealPos = aeBerth2.BoatPos };
                Assert(!dbAestrin.TryFindFreeStarterPierBerth(2, out _),
                    "Expected Siren Song pier full after 3 boats");
                Vector3 aeAnchor = dbAestrin.FindHarbourAnchoragePose(2);
                Assert(dbAestrin.Vessels.Values.All(v => Math.Sqrt((v.RealPos.x - aeAnchor.x) * (v.RealPos.x - aeAnchor.x) + (v.RealPos.z - aeAnchor.z) * (v.RealPos.z - aeAnchor.z)) >= 18.0),
                    "Expected Siren Song anchorage >= 18m from all pier boats");
            }
        }
    }

    private static void TestSoloTeamsInviteTreasuryReserveAndLeave(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "solo-teams-treasury");
        var cfg = new ServerConfig
        {
            WorldId = "solo-teams-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "treasury test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient())
            using (var cB = new TestUdpClient())
            {
                SpawnSelectMsg PickAlAnkh(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
                JoinInteractiveClient(host, port, cfg, cA, "Alice", PickAlAnkh);
                JoinInteractiveClient(host, port, cfg, cB, "Bob", PickAlAnkh, cA);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cA, cB);

                PlayerRecord prA = host.Database.Players[cA.Identity.PlayerId];
                PlayerRecord prB = host.Database.Players[cB.Identity.PlayerId];
                CrewRecord soloCrewA = host.Database.Crews[prA.CrewId];
                int preTreasuryA = soloCrewA.Treasury[0];
                int preWalletB = prB.Currencies[0];
                Assert(preWalletB > 0 && host.Database.Vessels[host.Database.VesselByBoatIndex[10000]].OwnerCrewId == prB.CrewId,
                    "Expected Bob personal starter funds and boat #10000");

                // 1. Alice forms explicit crew with shared treasury and invites Bob
                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "StarCrew", BoolArg = true });
                PumpUntilAll(() => host.Database.Crews[prA.CrewId].UseSharedTreasury && host.Database.Crews[prA.CrewId].Name == "StarCrew", 5000, host, cA, cB);

                int prevInvitesB = cB.ReceivedCrewRosters.Count(r => r.PendingInvites.Length > 0);
                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = prB.PlayerId });
                PumpUntilAll(() => cB.ReceivedCrewRosters.Count(r => r.PendingInvites.Length > 0) > prevInvitesB, 5000, host, cA, cB);
                CrewInviteDto invite = cB.ReceivedCrewRosters.Last(r => r.PendingInvites.Length > 0).PendingInvites[0];
                Assert(invite.CrewName == "StarCrew" && invite.UseSharedTreasury, "Invite metadata mismatch");

                // 2. Bob accepts -> pre-team wallet freezes into PersonalReserve; shared treasury untouched
                int preWalletsB = cB.ReceivedWallets.Count;
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = invite.InviteId });
                PumpUntilAll(() => prB.CrewId == prA.CrewId && cB.ReceivedWallets.Count > preWalletsB, 5000, host, cA, cB);

                Assert(prB.PersonalReserve[0] == preWalletB, "Expected Bob's pre-team wallet frozen into PersonalReserve");
                Assert(soloCrewA.Treasury[0] == preTreasuryA, "Shared treasury must not absorb joiner's PersonalReserve");
                WalletStateMsg latestWb = cB.ReceivedWallets[cB.ReceivedWallets.Count - 1];
                Assert(latestWb.Shared && latestWb.Currency[0] == preTreasuryA, "Expected Bob to view shared treasury");

                // 3. Bob deposits part of PersonalReserve into Treasury
                int depositAmt = Math.Min(100, preWalletB);
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.DepositToTreasury, CurrencyRegion = 0, Amount = depositAmt });
                PumpUntilAll(() => prB.PersonalReserve[0] == preWalletB - depositAmt && soloCrewA.Treasury[0] == preTreasuryA + depositAmt, 5000, host, cA, cB);

                // 4. Bob leaves to solo -> remaining PersonalReserve restored & boat #10000 returned
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo });
                PumpUntilAll(() => prB.CrewId != prA.CrewId, 5000, host, cA, cB);
                Assert(prB.PersonalReserve.All(v => v == 0), "Expected PersonalReserve cleared on LeaveToSolo");
                Assert(prB.Currencies[0] == preWalletB - depositAmt, "Expected remaining PersonalReserve restored to Bob's wallet");
                Assert(host.Database.Vessels.Values.First(v => v.BoatIndex == 10000).OwnerCrewId == prB.CrewId,
                    "Expected boat #10000 returned to Bob's solo crew");
            }
        }
    }

    private static void TestSingleCrewModeSharedTreasuryAndCrewVesselSpawn(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "single-crew-world");
        var cfg = new ServerConfig
        {
            WorldId = "single-crew-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "single_crew test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            {
                JoinInteractiveClient(host, port, cfg, c1, "Skipper1", opts =>
                {
                    Assert(opts.CrewMode == 1, "Expected single_crew mode=1");
                    return new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 1 };
                });
                PumpUntilAll(() => host.PlayingCount == 1 && c1.ReceivedCrewRosters.Count >= 1, 5000, host, c1);

                PlayerRecord p1 = host.Database.Players[c1.Identity.PlayerId];
                CrewRecord globalCrew = host.Database.Crews[p1.CrewId];
                int[] seededTreasury = (int[])globalCrew.Treasury.Clone();
                Assert(globalCrew.IsGlobalSingleCrew && seededTreasury[1] > 0, "Expected seeded global crew treasury in region 1");

                // Second player sees CrewVessel spawn option onto crew boat #90
                bool sawCrewVesselOpt = false;
                JoinInteractiveClient(host, port, cfg, c2, "Mate2", opts =>
                {
                    SpawnOptionDto crewVessel = opts.Options.FirstOrDefault(o => o.Kind == 1 && o.BoatIndex == 90);
                    Assert(crewVessel != null, "Expected CrewVessel option for boat #90 in single_crew mode");
                    sawCrewVesselOpt = true;
                    return new SpawnSelectMsg { OptionId = crewVessel.OptionId, Kind = 1, Region = crewVessel.Region, VesselId = crewVessel.VesselId };
                }, c1);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, c1, c2);

                Assert(sawCrewVesselOpt, "CrewVessel option check");
                PlayerRecord p2 = host.Database.Players[c2.Identity.PlayerId];
                Assert(p2.CrewId == globalCrew.CrewId, "Expected both players in same global crew");
                Assert(globalCrew.Treasury.SequenceEqual(seededTreasury), "Second player spawn must NOT overwrite or double-seed treasury");
                Assert(p2.SupportKind == SupportAnchorKind.Vessel && p2.SupportBoatIndex == 90, "Expected second player aboard crew vessel #90");
                Assert(!host.Database.Vessels.Values.Any(v => v.BoatIndex >= 10000), "SingleCrew spawn onto CrewVessel must not clone extra boats");
            }
        }
    }

    private static void TestCrewVesselRecoveryAndRoster(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "crew-vessel-recovery");
        var config = new ServerConfig { WorldId = "crew-vessel-recovery", LockVesselsToCrew = true };
        var seed = WorldDatabase.CreateDefault(config.WorldId);
        var owner = seed.GetOrCreatePlayer(Guid.NewGuid(), "Owner", "");
        var other = seed.GetOrCreatePlayer(Guid.NewGuid(), "Other", "");
        Guid missingCrew = Guid.NewGuid();
        VesselRecord tracked = null;
        VesselRecord requested = null;
        VesselRecord intentionallyUnowned = null;
        for (int i = 0; i < CrewRosterStateMsg.MaxBoats + 3; i++)
        {
            var boat = new VesselRecord
            {
                VesselId = Guid.NewGuid(), BoatIndex = (ushort)(10000 + 10 * i), PrefabIndex = 10,
                OwnerCrewId = other.CrewId, OriginalOwnerPlayerId = other.PlayerId,
            };
            seed.Vessels.Add(boat.VesselId, boat);
            seed.VesselByBoatIndex.Add(boat.BoatIndex, boat.VesselId);
            if (i == CrewRosterStateMsg.MaxBoats)
            {
                tracked = boat;
                boat.OwnerCrewId = missingCrew;
                boat.OriginalOwnerPlayerId = owner.PlayerId;
                boat.PrivateControls = true;
            }
            else if (i == CrewRosterStateMsg.MaxBoats + 1)
            {
                intentionallyUnowned = boat;
                boat.OwnerCrewId = Guid.Empty;
                boat.OriginalOwnerPlayerId = owner.PlayerId;
            }
            else if (i == CrewRosterStateMsg.MaxBoats + 2)
            {
                requested = boat;
                // A valid assignment to a different crew must survive startup.
                boat.OriginalOwnerPlayerId = owner.PlayerId;
            }
        }
        using (var checkpoints = new CheckpointWriter(worldDir))
            checkpoints.WriteCheckpoint(seed, Array.Empty<OperationReceiptRecord>());

        string replayDir = Path.Combine(tempRoot, "crew-vessel-recovery-replay");
        using (var checkpoints = new CheckpointWriter(replayDir))
            checkpoints.WriteCheckpoint(seed, Array.Empty<OperationReceiptRecord>());
        using (var host = new WorldServerHost(worldDir, new NullTransport(), config))
        {
            var recovered = host.Database.Vessels[tracked.VesselId];
            Assert(recovered.OwnerCrewId == owner.CrewId && recovered.PrivateControls &&
                   host.Database.Crews[owner.CrewId].OwnedVesselIds.Contains(tracked.VesselId),
                   "Startup restores the orphaned boat with its original owner's privacy");
            Assert(host.Database.Vessels[intentionallyUnowned.VesselId].OwnerCrewId == Guid.Empty &&
                   host.Database.Vessels[requested.VesselId].OwnerCrewId == other.CrewId,
                   "Recovery respects an unassigned boat or an existing crew");
            var roster = host.BuildCrewRosterStateMsg(owner.PlayerId);
            Assert(roster.BoatOwners.Length == CrewRosterStateMsg.MaxBoats &&
                   roster.CrewBoatIndices.Contains(tracked.BoatIndex) &&
                   roster.BoatOwners.Any(x => x.VesselId == tracked.VesselId && x.IsPersonalOwner) &&
                   roster.BoatOwners.All(x => x.VesselId != requested.VesselId),
                   "Own boats must fit before distant boats in an overflow roster");
            roster = host.BuildCrewRosterStateMsg(owner.PlayerId, requested.BoatIndex);
            Assert(roster.BoatOwners.Length == CrewRosterStateMsg.MaxBoats &&
                   roster.BoatOwners.Any(x => x.VesselId == requested.VesselId && x.OwnerCrewId == other.CrewId) &&
                   roster.BoatOwners.Any(x => x.VesselId == tracked.VesselId),
                   "A requested boat fits without evicting the player's fleet");
            var previousOwners = host.Database.Vessels.Values.ToDictionary(v => v, v => v.OwnerCrewId);
            foreach (var boat in previousOwners.Keys) boat.OwnerCrewId = owner.CrewId;
            roster = host.BuildCrewRosterStateMsg(owner.PlayerId);
            foreach (var saved in previousOwners) saved.Key.OwnerCrewId = saved.Value;
            byte[] wire = Protocol.Write(roster).CopyData();
            var fleet = Protocol.ReadBody(MsgType.CrewRosterState, new NetDataReader(wire, 1, wire.Length)) as CrewRosterStateMsg;
            Assert(previousOwners.Count > CrewRosterStateMsg.MaxBoats && wire.Length <= CrewRosterStateMsg.MaxWireBytes &&
                   fleet != null && fleet.BoatOwners.Length == previousOwners.Count && fleet.CrewBoatIndices.Length == previousOwners.Count,
                   "A crew must see its whole fleet, however large");
            string replayOps = Path.Combine(replayDir, "operations");
            Directory.CreateDirectory(replayOps);
            foreach (string journal in Directory.GetFiles(Path.Combine(worldDir, "operations"), "*.journal"))
                File.Copy(journal, Path.Combine(replayOps, Path.GetFileName(journal)));
        }
        using (var replay = new WorldServerHost(replayDir, new NullTransport(), config, prelockedCheckpoints: null, offlineMaintenanceMode: true))
            Assert(replay.ReplayedWalRecords > 0 && replay.Database.Vessels[tracked.VesselId].OwnerCrewId == owner.CrewId &&
                   replay.Database.Crews[owner.CrewId].OwnedVesselIds.Contains(tracked.VesselId),
                   "Recovery must survive replay without running the startup repair again");
    }

    private static void TestCrewScopedMissionsPersistenceAndIsolation(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "crew-missions-world");
        var cfg = new ServerConfig
        {
            WorldId = "crew-missions-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        Guid crewAId;
        Guid crewBId;
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "mission test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA1 = new TestUdpClient())
            using (var cA2 = new TestUdpClient())
            using (var cB = new TestUdpClient())
            {
                SpawnSelectMsg PickAlAnkh(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
                JoinInteractiveClient(host, port, cfg, cA1, "MerchantA1", PickAlAnkh);
                JoinInteractiveClient(host, port, cfg, cA2, "MerchantA2", PickAlAnkh, cA1);
                JoinInteractiveClient(host, port, cfg, cB, "MerchantB", PickAlAnkh, cA1, cA2);
                PumpUntilAll(() => host.PlayingCount == 3, 5000, host, cA1, cA2, cB);

                PlayerRecord prA1 = host.Database.Players[cA1.Identity.PlayerId];
                PlayerRecord prA2 = host.Database.Players[cA2.Identity.PlayerId];
                crewAId = prA1.CrewId;
                crewBId = host.Database.Players[cB.Identity.PlayerId].CrewId;

                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = prA2.PlayerId });
                PumpUntilAll(() => cA2.ReceivedCrewRosters.Last().PendingInvites.Length == 1 &&
                    cA1.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.CrewInviteSent),
                    5000, host, cA1, cA2, cB);
                uint expiredInvite = cA2.ReceivedCrewRosters.Last().PendingInvites[0].InviteId;
                Assert(!host.Database.Crews[crewAId].IsExplicitTeam, "Sending an invite leaves its founder solo");
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = prA2.PlayerId });
                PumpUntilAll(() => cA1.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.CrewInviteSent &&
                    n.Detail.StartsWith("Invitation renewed", StringComparison.Ordinal)), 5000, host, cA1, cA2, cB);
                Assert(cA2.ReceivedCrewRosters.Last().PendingInvites.Single().InviteId == expiredInvite, "Renewal keeps a single invitation");
                host.RefreshPendingCrewInvites(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 180001);
                PumpUntilAll(() => cA2.ReceivedCrewRosters.Last().PendingInvites.Length == 0, 5000, host, cA1, cA2, cB);
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = expiredInvite });
                PumpUntilAll(() => cA2.ReceivedAll.OfType<GameplayNoticeMsg>().Any(m =>
                    m.Detail == "This invitation is no longer available."), 5000, host, cA1, cA2, cB);
                Assert(prA2.CrewId != crewAId, "An expired invitation cannot change a player's team");

                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "MerchantCrew", BoolArg = true });
                PumpUntilAll(() => cA2.ReceivedCrewRosters.Any(r => r.Teams.Any(team => team.CrewId == crewAId && team.JoinPolicy == (byte)CrewJoinPolicy.Open)),
                    5000, host, cA1, cA2, cB);
                Assert(host.Database.Crews[crewAId].JoinPolicy == CrewJoinPolicy.Open, "Newly created teams must be open by default");
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.SetJoinPolicy, TargetCrewId = crewAId, CurrencyRegion = (byte)CrewJoinPolicy.InviteOnly });
                PumpUntilAll(() => host.Database.Crews[crewAId].JoinPolicy == CrewJoinPolicy.InviteOnly, 5000, host, cA1, cA2, cB);
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "MerchantCrewRenamed", BoolArg = true });
                PumpUntilAll(() => host.Database.Crews[crewAId].Name == "MerchantCrewRenamed", 5000, host, cA1, cA2, cB);
                Assert(host.Database.Crews[crewAId].JoinPolicy == CrewJoinPolicy.InviteOnly, "Renaming an existing team must preserve its join policy");
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "MerchantCrew", BoolArg = true });
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.SetJoinPolicy, TargetCrewId = crewAId, CurrencyRegion = 2 });
                PumpUntilAll(() => cA2.ReceivedCrewRosters.Any(r => r.Teams.Any(team => team.CrewId == crewAId && team.JoinPolicy == 2)),
                    5000, host, cA1, cA2, cB);
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.RequestJoinTeam, TargetCrewId = crewAId });
                PumpUntilAll(() => cA1.ReceivedCrewRosters.Any(r => r.Applications.Any(a => a.PlayerId == prA2.PlayerId)),
                    5000, host, cA1, cA2, cB);
                Assert(prA2.CrewId != crewAId, "Applying must not join immediately");
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.ApproveJoinRequest,
                    TargetCrewId = crewAId, TargetPlayerId = prA2.PlayerId });
                PumpUntilAll(() => prA2.CrewId == crewAId, 5000, host, cA1, cA2, cB);
                Assert(host.Database.Crews[crewAId].PendingJoinRequests.Count == 0, "Approval clears the join request");
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo });
                PumpUntilAll(() => prA2.CrewId != crewAId, 5000, host, cA1, cA2, cB);
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.SetJoinPolicy, TargetCrewId = crewAId, CurrencyRegion = 1 });
                PumpUntilAll(() => host.Database.Crews[crewAId].JoinPolicy == CrewJoinPolicy.Open, 5000, host, cA1, cA2, cB);
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.JoinOpenTeam, TargetCrewId = crewAId });
                PumpUntilAll(() => prA2.CrewId == crewAId, 5000, host, cA1, cA2, cB);
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo });
                PumpUntilAll(() => prA2.CrewId != crewAId, 5000, host, cA1, cA2, cB);
                var joiningFleet = host.Database.Crews[prA2.CrewId].OwnedVesselIds;
                var joiningBoat = host.Database.Vessels.Values.Single(v => v.OwnerCrewId == prA2.CrewId);
                var otherBoat = host.Database.Vessels.Values.Single(v => v.OwnerCrewId == crewBId);
                joiningFleet.Remove(joiningBoat.VesselId);
                joiningFleet.Add(otherBoat.VesselId);
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = prA2.PlayerId });
                cA1.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = prA2.PlayerId });
                PumpUntilAll(() => cA2.ReceivedCrewRosters.Last().PendingInvites.Length == 2, 5000, host, cA1, cA2, cB);
                uint invId = cA2.ReceivedCrewRosters.Last().PendingInvites.Single(i => i.CrewId == crewAId).InviteId;
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = invId });
                PumpUntilAll(() => prA2.CrewId == crewAId && cA2.ReceivedCrewRosters.Last().CrewId == crewAId,
                    5000, host, cA1, cA2, cB);
                Assert(cA2.ReceivedCrewRosters.Last().PendingInvites.Length == 0, "Joining clears the other invitation");
                Assert(joiningBoat.OwnerCrewId == crewAId && otherBoat.OwnerCrewId == crewBId &&
                       cA2.ReceivedCrewRosters.Last().BoatOwners.Any(b => b.VesselId == joiningBoat.VesselId && b.OwnerCrewId == crewAId),
                       "The joining player's own boat moves despite stale lists, and another player's boat stays put");
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = prA2.PlayerId });
                PumpUntilAll(() => cB.ReceivedAll.OfType<GameplayNoticeMsg>().Any(m =>
                    m.Detail == "This player already belongs to a team."), 5000, host, cA1, cA2, cB);
                Assert(!host.Database.Crews[crewBId].IsExplicitTeam, "An invalid invite cannot create a team");

                int prevMissionMsgsA2 = cA2.ReceivedCrewMissions.Count;
                cA1.Send(new CrewMissionRequestMsg
                {
                    SourceCrewId = crewAId,
                    // Legacy native leaders mirror the accepted journal with SyncSnapshot.
                    Op = CrewMissionOp.SyncSnapshot,
                    Slot = 0,
                    Missions = new[]
                    {
                        new MissionEntry { MissionIndex = 0, OriginPort = 1, DestinationPort = 2, GoodPrefabIndex = 210, GoodCount = 6, TotalPrice = 600, DueDay = 15 },
                    },
                });
                PumpUntilAll(() => cA2.ReceivedCrewMissions.Count > prevMissionMsgsA2 &&
                                   cA2.ReceivedCrewMissions.Any(cm => cm.Missions.Any(m => m.GoodPrefabIndex == 210 && m.TotalPrice == 600)),
                    5000, host, cA1, cA2, cB);
                Assert(host.Database.Crews[crewBId].SavedMissions.Count == 0 && cB.ReceivedCrewMissions.All(cm => cm.Missions.Length == 0),
                    "Expected Crew B mission journal isolated and empty");

                var missionCargo = new ItemRecord { PrefabIndex = 210, MissionIndex = 0, AccessMode = ItemAccessMode.Crew, OwnerCrewId = crewAId };
                Assert(host.Economy.CanDeliverCargo(prA2, missionCargo, 210, 2) &&
                       !host.Economy.CanDeliverCargo(prA2, missionCargo, 210, 3) &&
                       !host.Economy.CanDeliverCargo(prA2, missionCargo, 211, 2) &&
                       !host.Economy.CanDeliverCargo(host.Database.Players[cB.Identity.PlayerId], missionCargo, 210, 2),
                       "Only matching crew, cargo and destination may deliver");
                // A second leader accepted a different mission from the same empty baseline.
                var second = new MissionEntry { MissionIndex = 2, GoodPrefabIndex = 90, GoodCount = 1, DestinationPort = 5 };
                cA2.Send(new CrewMissionRequestMsg { SourceCrewId = crewAId, Op = CrewMissionOp.SyncSnapshot, Missions = new[] { second } });
                PumpUntilAll(() => cA2.ReceivedCrewMissions.Last().Missions.Length == 2, 5000, host, cA1, cA2, cB);
                var first = host.Database.Crews[crewAId].SavedMissions.Single(x => x.MissionIndex == 0);
                int seen = cA2.ReceivedCrewMissions.Count;
                var conflict = first;
                conflict.GoodPrefabIndex = 99;
                cA2.Send(new CrewMissionRequestMsg { SourceCrewId = crewAId, Op = CrewMissionOp.SyncSnapshot, Missions = new[] { conflict } });
                PumpUntilAll(() => cA2.ReceivedCrewMissions.Count > seen, 5000, host, cA1, cA2, cB);
                Assert(cA2.ReceivedCrewMissions.Last().Missions.Any(x => x.GoodPrefabIndex == 210), "A stale accept cannot replace a live slot");
                int prevDelivered = cA2.ReceivedCrewMissions.Count;
                cA1.Send(new CrewMissionRequestMsg
                {
                    SourceCrewId = crewAId,
                    Op = CrewMissionOp.DeliverCargo,
                    Slot = 0,
                    BaseMissions = new[] { first },
                    DeliveredIncrement = 6,
                    RewardAmount = 600,
                    CurrencyRegion = 0,
                    RepRegion = 0,
                    RepAmount = 50,
                    MissionCompleted = true,
                });
                PumpUntilAll(() => cA2.ReceivedCrewMissions.Count > prevDelivered &&
                                   cA2.ReceivedCrewMissions.Any(cm => cm.HasRewardNotice && cm.MissionCompleted && cm.RewardAmount == 600 && cm.RepAmount == 50),
                    5000, host, cA1, cA2, cB);
                Assert(host.Database.Crews[crewAId].SavedMissions.Single().MissionIndex == 2, "Unseen mission survives delivery of slot zero");
                Assert(!host.Economy.CanDeliverCargo(prA2, missionCargo, 210, 2), "Completed cargo cannot be delivered again");
                int replies = cA1.ReceivedCrewMissions.Count;
                cA1.Send(new CrewMissionRequestMsg { SourceCrewId = crewBId, Op = CrewMissionOp.SyncSnapshot, BaseMissions = new[] { second } });
                PumpUntilAll(() => cA1.ReceivedCrewMissions.Skip(replies).Any(x => x.Missions.Length == 1 && x.Missions[0].MissionIndex == 2),
                    5000, host, cA1, cA2, cB);
                Assert(host.Database.Crews[crewAId].SavedMissions.Single().MissionIndex == 2, "Stale team messages cannot clear current missions");
                Assert(!host.Database.Crews[crewAId].SavedMissions.Any(m => m.MissionIndex == 0),
                    "Expected completed slot-0 mission cleared from Crew A journal");

                cA1.Send(new CrewMissionRequestMsg
                {
                    SourceCrewId = crewAId,
                    Op = CrewMissionOp.SyncSnapshot,
                    Slot = 1,
                    Missions = new[]
                    {
                        new MissionEntry { MissionIndex = 1, OriginPort = 2, DestinationPort = 3, GoodPrefabIndex = 133, GoodCount = 3, TotalPrice = 999, DueDay = 25,
                            DeliveredGoods = 1, ModModifiers = 9, ModFlags = 43, ModOffered = 8 },
                    },
                });
                PumpUntilAll(() => cA2.ReceivedCrewMissions.Any(cm => cm.Missions.Any(m => m.TotalPrice == 999 &&
                    m.DeliveredGoods == 1 && m.ModFlags == 43 && m.ModModifiers == 9 && m.ModOffered == 8)), 5000, host, cA1, cA2, cB);
                host.DrainAndSave();
            }
        }

        // Restart from disk checkpoint + WAL -> verify crew-scoped mission survival
        using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            Assert(hostReloaded.Database.Crews[crewAId].SavedMissions.Any(m => m.TotalPrice == 999 &&
                    m.DeliveredGoods == 1 && m.ModFlags == 43 && m.ModModifiers == 9 && m.ModOffered == 8),
                "Crew A's partial EO world offer must keep its category, modifiers and original crate count across restart");
            Assert(hostReloaded.Database.Crews[crewBId].SavedMissions.Count == 0,
                "Expected Crew B missions still empty after restart");
        }
    }

    private static void TestColdWakeupMooringManifestAndJoinSettlePenalty(string tempRoot)
    {
        // Part A: LeaderElection SettlingAfterJoin penalty (-5000) prevents stealing leadership from settled host
        var established = new LeaderCandidate
        {
            NetId = 2u,
            RttP95Ms = 35f,
            IsCurrentLeader = true,
            SettlingAfterJoin = false,
        };
        var newlyJoined = new LeaderCandidate
        {
            NetId = 3u,
            RttP95Ms = 5f,
            IsCurrentLeader = false,
            SettlingAfterJoin = true,
        };
        Assert(LeaderElection.ScoreCandidate(in established) > LeaderElection.ScoreCandidate(in newlyJoined) + 400.0,
            "Expected SettlingAfterJoin penalty (-500) to protect established leader");
        Assert(LeaderElection.SelectLeader(new[] { established, newlyJoined }) == 2u,
            "Expected established leader #2 selected while joiner #3 is settling");

        // Part B: Cold wake-up emits BubblePrewarmMsg with Moorings[0].TargetRealPos and NeedsInitialDockMooring
        string worldDir = Path.Combine(tempRoot, "cold-wakeup-mooring");
        var cfg = new ServerConfig { WorldId = "cold-wakeup-id", Port = 0, UseRealStarterWorld = false };
        var expectedDockPos = new Vector3(1005f, 1f, -2002f);

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "cold wakeup test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            {
                VesselRecord v = host.Database.AddStarterVessel(10, new Vector3(1000f, 0f, -2000f));
                v.SimState = VesselSimState.Parked;
                v.AnchorSet = true;
                v.NeedsInitialDockMooring = true;
                v.Moorings.Add(new MooringLinkDto
                {
                    MooringIndex = 0,
                    IsVesselTarget = false,
                    TargetDockId = 7,
                    SpringLength = 4.25f,
                    IsActive = true,
                    TargetRealPos = expectedDockPos,
                });

                PlayerRecord p1 = host.Database.GetOrCreatePlayer(c1.Identity.PlayerId, "WakeSkipper", "");
                p1.HasCompletedInitialSpawn = true;
                p1.SupportKind = SupportAnchorKind.Vessel;
                p1.SupportVesselId = v.VesselId;
                p1.SupportBoatIndex = v.BoatIndex;
                p1.SupportPos = v.RealPos;

                c1.Connect(port, cfg.WorldId, "WakeSkipper");
                PumpUntilAll(() => c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected, 5000, host, c1);
                c1.SendHello(cfg.WorldId, "WakeSkipper", host.Checkpoints.TemplateSha256);
                PumpUntilAll(() => c1.BootstrapEnds == 1, 5000, host, c1);

                c1.Send(new ClientBootstrapReadyMsg { SessionId = c1.AssignedNetId, AppliedBaselineTick = c1.BaselineTick, SceneLoadOk = true });
                PumpUntilAll(() => c1.ReceivedPrewarms.Count >= 1 && c1.SpawnGrants >= 1 && c1.CatchUpBarriers >= 3, 5000, host, c1);

                BubblePrewarmMsg wake = c1.ReceivedPrewarms.FirstOrDefault(pw => pw.IncomingVessels.Any(iv => iv.BoatIndex == v.BoatIndex));
                Assert(wake != null, "Expected cold-wakeup BubblePrewarmMsg for vessel #" + v.BoatIndex);
                VesselManifestDto dto = wake.IncomingVessels.First(iv => iv.BoatIndex == v.BoatIndex);
                Assert(dto.NeedsInitialDockMooring, "Expected NeedsInitialDockMooring=true in wakeup manifest");
                Assert(dto.Anchor.Set, "Expected Anchor.Set=true in wakeup manifest");
                Assert(dto.Moorings.Length == 1 && dto.Moorings[0].IsActive, "Expected 1 active mooring link in wakeup manifest");
                Assert((dto.Moorings[0].TargetRealPos - expectedDockPos).sqrMagnitude < 0.01f,
                    "Expected Moorings[0].TargetRealPos preserved in wakeup manifest");
            }
        }
    }

    private static void TestCycle1ReviewServerRegressions(string tempRoot)
    {
        // 1. Pre-Playing stage rejection & deferred starter wallet + WalletDelta bit-31 Shared tag + DeliverCargo clear
        string stageDir = Path.Combine(tempRoot, "c1-stage-wallet");
        var stageCfg = new ServerConfig
        {
            WorldId = "c1-stage-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using (var t1 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t1.Start("127.0.0.1", 0, 16), "c1 stage bind failed");
            int port = t1.BoundPort;
            using (var host = new WorldServerHost(stageDir, t1, stageCfg))
            using (var c1 = new TestUdpClient())
            {
                c1.SupportsInteractiveSpawn = true;
                c1.Connect(port, stageCfg.WorldId, "EarlyBird");
                PumpUntilAll(() => c1.Peer != null && c1.Peer.ConnectionState == ConnectionState.Connected, 5000, host, c1);
                c1.SendHello(stageCfg.WorldId, "EarlyBird", host.Checkpoints.TemplateSha256);
                PumpUntilAll(() => c1.ReceivedSpawnOptions.Count == 1, 5000, host, c1);

                PlayerRecord earlyPr = host.Database.Players[c1.Identity.PlayerId];
                Assert(earlyPr.Currencies.All(v => v == 0), "Starter currency must not pre-populate while WaitingSpawnChoice");

                c1.Send(new ShopRequestMsg { Kind = ShopKind.Buy, KeeperIndex = 0, PrefabIndex = 88 });
                c1.Send(new MarketQueryMsg { RequestId = 77, PortId = 1, LastKnownPortRevision = 0 });
                PumpAllClients(host, new[] { c1 }, 10);
                Assert(c1.ReceivedReceipts.Count == 0 && c1.ReceivedMarkets.Count == 0,
                    "Pre-Playing ShopRequestMsg and MarketQueryMsg must be rejected before spawn completion");

                // Complete spawn at Al'Ankh, form explicit crew, then verify bit-31 Shared tag handling on WalletDelta
                c1.Send(new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                PumpUntilAll(() => c1.BootstrapEnds == 1, 5000, host, c1);
                c1.Send(new ClientBootstrapReadyMsg { SessionId = c1.AssignedNetId, AppliedBaselineTick = c1.BaselineTick, SceneLoadOk = true });
                PumpUntilAll(() => c1.SpawnGrants == 1 && c1.CatchUpBarriers >= 3, 5000, host, c1);
                c1.Send(new CatchUpAckMsg { SubscriptionId = c1.SubscriptionId, LastSeq = c1.MaxBarrierSeq });
                PumpUntilAll(() => host.PlayingCount == 1, 5000, host, c1);

                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "TagCrew", BoolArg = true });
                PumpUntilAll(() => host.Database.Crews[earlyPr.CrewId].UseSharedTreasury, 5000, host, c1);
                int reserveBefore = earlyPr.PersonalReserve[0];
                int treasuryBefore = host.Database.Crews[earlyPr.CrewId].Treasury[0];

                // Unshared in-flight delta (bit 31 = 0) debits PersonalReserve rather than shared Treasury
                c1.Send(new WalletDeltaMsg { Seq = 1u, Delta = new[] { -25, 0, 0, 0 } });
                PumpUntilAll(() => earlyPr.PersonalReserve[0] == reserveBefore - 25 &&
                    c1.ReceivedCrewRosters.Last().PersonalReserve[0] == reserveBefore - 25, 5000, host, c1);
                Assert(host.Database.Crews[earlyPr.CrewId].Treasury[0] == treasuryBefore, "Unshared bit-31=0 delta must not touch crew treasury");

                // Shared delta (bit 31 = 1) updates crew Treasury rather than PersonalReserve
                c1.Send(new WalletDeltaMsg { Seq = 0x80000002u, Delta = new[] { 40, 0, 0, 0 } });
                PumpUntilAll(() => host.Database.Crews[earlyPr.CrewId].Treasury[0] == treasuryBefore + 40, 5000, host, c1);
                Assert(earlyPr.PersonalReserve[0] == reserveBefore - 25, "Shared bit-31=1 delta must not alter PersonalReserve");

                // DeliverCargo with empty post-completion Missions[] & DeliveredIncrement=0 clears SavedMissions
                c1.Send(new CrewMissionRequestMsg
                {
                    SourceCrewId = earlyPr.CrewId,
                    Op = CrewMissionOp.SyncSnapshot,
                    Missions = new[] { new MissionEntry { MissionIndex = 0, OriginPort = 1, DestinationPort = 2, GoodPrefabIndex = 10, GoodCount = 1, TotalPrice = 50 } },
                });
                PumpUntilAll(() => host.Database.Crews[earlyPr.CrewId].SavedMissions.Count == 1, 5000, host, c1);
                c1.Send(new CrewMissionRequestMsg
                {
                    SourceCrewId = earlyPr.CrewId,
                    BaseMissions = host.Database.Crews[earlyPr.CrewId].SavedMissions.ToArray(),
                    Op = CrewMissionOp.DeliverCargo,
                    Missions = Array.Empty<MissionEntry>(),
                    Slot = 0,
                    DeliveredIncrement = 0,
                    MissionCompleted = true,
                    RewardAmount = 50,
                });
                PumpUntilAll(() => host.Database.Crews[earlyPr.CrewId].SavedMissions.Count == 0, 5000, host, c1);

                // CLI SplitQuotedTokens "" test
                string cliRes = host.ExecuteAdminCommand("crew create EarlyBird \"\" off");
                Assert(!host.Database.Crews[earlyPr.CrewId].UseSharedTreasury && cliRes.Contains("EarlyBird"),
                    "Expected CLI empty-quoted name with explicit 'off' to disable treasury: " + cliRes);
            }
        }

        // 2. Mode switch solo_teams -> single_crew preserves team treasury/missions, then single_crew -> solo_teams clears IsGlobalSingleCrew
        string switchDir = Path.Combine(tempRoot, "c1-mode-switch");
        var soloCfg = new ServerConfig { WorldId = "c1-switch-id", Port = 0, UseRealStarterWorld = true, CrewMode = ServerConfig.CrewModeSoloTeams };
        var singleCfg = new ServerConfig { WorldId = "c1-switch-id", Port = 0, UseRealStarterWorld = true, CrewMode = ServerConfig.CrewModeSingleCrew };
        Guid pidA, pidB;
        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "mode switch step 1 bind failed");
            using (var host = new WorldServerHost(switchDir, t, soloCfg))
            using (var cA = new TestUdpClient())
            using (var cB = new TestUdpClient())
            {
                JoinInteractiveClient(host, t.BoundPort, soloCfg, cA, "Alpha", _ => new SpawnSelectMsg { Kind = 0, Region = 0 });
                JoinInteractiveClient(host, t.BoundPort, soloCfg, cB, "Beta", _ => new SpawnSelectMsg { Kind = 1, Region = 1 }, cA);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cA, cB);
                pidA = cA.Identity.PlayerId;
                pidB = cB.Identity.PlayerId;

                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "SwitchTeam", BoolArg = true });
                PumpUntilAll(() => host.Database.Crews[host.Database.Players[pidA].CrewId].UseSharedTreasury, 5000, host, cA, cB);
                CrewRecord team = host.Database.Crews[host.Database.Players[pidA].CrewId];
                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.DepositToTreasury, CurrencyRegion = 0, Amount = 50 });
                cA.Send(new CrewMissionRequestMsg { SourceCrewId = team.CrewId, Op = CrewMissionOp.SyncSnapshot, Missions = new[] { new MissionEntry { MissionIndex = 0, GoodPrefabIndex = 42, GoodCount = 2 } } });
                PumpUntilAll(() => team.Treasury[0] >= 50 && team.SavedMissions.Count == 1, 5000, host, cA, cB);
                host.DrainAndSave();
            }
        }
        using (var t2 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t2.Start("127.0.0.1", 0, 16), "mode switch step 2 bind failed");
            using (var host2 = new WorldServerHost(switchDir, t2, singleCfg))
            {
                CrewRecord global = host2.Database.Crews[host2.Database.Players[pidA].CrewId];
                Assert(global.IsGlobalSingleCrew && global.UseSharedTreasury, "Expected reconciled global shared crew");
                Assert(global.Treasury[0] >= 60, "Expected solo/team funds folded into global treasury");
                Assert(global.SavedMissions.Count == 1 && global.SavedMissions[0].GoodPrefabIndex == 42, "Expected team missions preserved on switch to single_crew");
                Assert(host2.ExecuteAdminCommand("crew leave Alpha").Contains("disabled in single_crew"), "Expected admin crew mutations blocked in single_crew");
                host2.DrainAndSave();
            }
        }
        using (var t3 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t3.Start("127.0.0.1", 0, 16), "mode switch step 3 bind failed");
            using (var host3 = new WorldServerHost(switchDir, t3, soloCfg))
            {
                Assert(!host3.Database.Crews.Values.Any(c => c.IsGlobalSingleCrew), "Expected IsGlobalSingleCrew cleared when switching back to solo_teams");
            }
        }

        // 3. Cross-bubble TeleportToCrewVessel delivers cloned boat manifest & resists stale PlayerStateMsg + immediate split
        string tpDir = Path.Combine(tempRoot, "c1-teleport");
        var tpCfg = new ServerConfig { WorldId = "c1-tp-id", Port = 0, UseRealStarterWorld = true, CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice };
        using (var tTp = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tTp.Start("127.0.0.1", 0, 16), "teleport test bind failed");
            int port = tTp.BoundPort;
            using (var host = new WorldServerHost(tpDir, tTp, tpCfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            {
                JoinInteractiveClient(host, port, tpCfg, c1, "Skip1", _ => new SpawnSelectMsg { Kind = 0, Region = 0 });
                JoinInteractiveClient(host, port, tpCfg, c2, "Skip2", _ => new SpawnSelectMsg { Kind = 0, Region = 0 }, c1);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, c1, c2);

                VesselRecord clone1000 = host.Database.Vessels.Values.First(v => v.BoatIndex == 10000);
                // Move Skip2 + boat 10000 >15 km away and advance past SplitHoldMs so 2 separate bubbles form cleanly
                Vector3 farPos = clone1000.RealPos + new Vector3(15000f, 0f, 0f);
                clone1000.RealPos = farPos;
                c2.Send(new PlayerStateMsg { NetId = c2.AssignedNetId, Frame = CoordFrame.World, Pos = farPos, Rot = Quaternion.identity });
                PumpUntilAll(() => (host.Database.Players[c2.Identity.PlayerId].SupportPos - farPos).sqrMagnitude < 1f, 3000, host, c1, c2);
                long tpClk = Math.Max(host.ClockMs, 20000L);
                host.Tick(tpClk);
                host.Tick(tpClk + 11000L);
                PumpUntilAll(() => host.ActiveBubbleCount == 2 &&
                                   host.Database.Vessels[clone1000.VesselId].AssignedBubbleId != 0u &&
                                   host.Clusterer.CurrentBubbles[host.Database.Vessels[clone1000.VesselId].AssignedBubbleId].LeaderNetId == c2.AssignedNetId,
                    3000, host, c1, c2);

                // Now form team with Skip2 owning #10000 far away and Skip1 teleports to Skip2's vessel #10000 while sending stale AlAnkh pose
                c2.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "FarCrew", BoolArg = true });
                PumpUntilAll(() => host.Database.Crews[host.Database.Players[c2.Identity.PlayerId].CrewId].IsExplicitTeam, 5000, host, c1, c2);
                c2.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = c1.Identity.PlayerId });
                PumpUntilAll(() => c1.ReceivedCrewRosters.Any(r => r.PendingInvites.Length > 0), 5000, host, c1, c2);
                uint invId = c1.ReceivedCrewRosters.Last(r => r.PendingInvites.Length > 0).PendingInvites[0].InviteId;
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = invId });
                PumpUntilAll(() => host.Database.Players[c1.Identity.PlayerId].CrewId == host.Database.Players[c2.Identity.PlayerId].CrewId, 5000, host, c1, c2);

                var joinSource = host.Database.Players[c1.Identity.PlayerId];
                var beforeJoinBoat = joinSource.SupportBoatIndex;
                var beforeJoinPos = joinSource.SupportPos;
                int grantsBefore = c1.SpawnGrants;
                c1.ReceivedPrewarms.Clear();
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel, TargetVesselId = clone1000.VesselId });
                // Fire stale old-island PlayerStateMsg right after teleport request!
                c1.Send(new PlayerStateMsg { NetId = c1.AssignedNetId, Frame = CoordFrame.World, Pos = Vector3.zero, Rot = Quaternion.identity });
                PumpUntilAll(() => c1.SpawnGrants > grantsBefore && c1.ReceivedPrewarms.Any(pw => pw.IncomingVessels.Any(v => v.BoatIndex == 10000)), 5000, host, c1, c2);
                Assert(joinSource.SupportBoatIndex == beforeJoinBoat && joinSource.SupportPos == beforeJoinPos,
                    "Prewarming a far vessel must not alter the durable source anchor");
                ActiveBubble postTeleportBubble = host.Clusterer.CurrentBubbles.Values.SingleOrDefault();
                VesselRecord dock10 = host.Database.Vessels.Values.First(v => v.BoatIndex == 10);
                Assert(postTeleportBubble != null &&
                       postTeleportBubble.MemberNetIds.Contains(c1.AssignedNetId) &&
                       postTeleportBubble.MemberNetIds.Contains(c2.AssignedNetId) &&
                       postTeleportBubble.SimulatedBoatIndices.Contains(10000) &&
                       !postTeleportBubble.SimulatedBoatIndices.Contains(10) &&
                       dock10.SimState == VesselSimState.Parked,
                    "Teleporting player must move immediately into #10000 bubble and leave distant #10 parked without 10s hysteresis");
                Assert(host.Sessions.TryGetByNetId(c1.AssignedNetId, out var transfer) &&
                    transfer.PendingTeleportVesselId == clone1000.VesselId, "missing pending join");

                host.StepClustering(transfer.PendingTeleportGuardUntilMs + 1L, forceRun: true);
                Assert(transfer.PendingTeleportVesselId == Guid.Empty && transfer.Routing.RealPos != clone1000.RealPos &&
                    joinSource.SupportBoatIndex == beforeJoinBoat && joinSource.SupportPos == beforeJoinPos,
                    "Timeout without pose traffic must restore original routing and keep original support");

                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel, TargetVesselId = clone1000.VesselId });
                PumpUntilAll(() => transfer.PendingTeleportVesselId == clone1000.VesselId, 3000, host, c1, c2);
                c1.Peer.Disconnect();
                PumpUntilAll(() => host.PlayingCount == 1, 3000, host, c1, c2);
                using var returning = new TestUdpClient(c1.Identity);
                JoinReturningClient(host, port, tpCfg, returning, "Skip1", c2);
                PumpUntilAll(() => host.PlayingCount == 2, 3000, host, returning, c2);
                Assert(joinSource.SupportBoatIndex == beforeJoinBoat && joinSource.SupportPos == beforeJoinPos &&
                    returning.ReceivedAll.OfType<SpawnGrantMsg>().All(g => g.VesselId != clone1000.VesselId),
                    "Reconnect during transfer must not grant an unconfirmed target vessel");
            }
        }
    }

    private static void TestCycle2ReviewServerRegressions(string tempRoot)
    {
        // 1. WAL PlayerCreate CrewId determinism across crash + LeaveCrewToSolo / JoinCrew mission preservation
        string walDir = Path.Combine(tempRoot, "c2-wal-crewid");
        var walCfg = new ServerConfig
        {
            WorldId = "c2-wal-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        Guid pid1, expectedCrewId;
        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "c2 wal bind failed");
            int port = t.BoundPort;
            var host = new WorldServerHost(walDir, t, walCfg);
            try
            {
                using (var c1 = new TestUdpClient())
                {
                    JoinInteractiveClient(host, port, walCfg, c1, "WalSkipper", _ => new SpawnSelectMsg { Kind = 0, Region = 0 });
                    PumpUntilAll(() => host.PlayingCount == 1, 5000, host, c1);
                    pid1 = c1.Identity.PlayerId;

                    c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "DurableWalTeam", BoolArg = true });
                    c1.Send(new CrewMissionRequestMsg
                    {
                        SourceCrewId = host.Database.Players[pid1].CrewId,
                        Op = CrewMissionOp.SyncSnapshot,
                        Slot = 0,
                        Missions = new[] { new MissionEntry { MissionIndex = 0, OriginPort = 1, DestinationPort = 2, GoodPrefabIndex = 77, GoodCount = 2, TotalPrice = 320 } },
                    });
                    PumpUntilAll(() =>
                    {
                        PlayerRecord pr = host.Database.Players[pid1];
                        return host.Database.Crews.TryGetValue(pr.CrewId, out CrewRecord cr) &&
                               cr.Name == "DurableWalTeam" &&
                               cr.UseSharedTreasury &&
                               cr.SavedMissions.Count == 1;
                    }, 5000, host, c1);

                    expectedCrewId = host.Database.Players[pid1].CrewId;
                }
            }
            finally
            {
                host.SimulateCrashDispose();
            }
        }

        using (var hostReplayed = new WorldServerHost(walDir, new NullTransport(), walCfg))
        {
            Assert(hostReplayed.Database.Players.TryGetValue(pid1, out PlayerRecord rPr), "Expected replayed PlayerRecord");
            Assert(rPr.CrewId == expectedCrewId, "WAL PlayerCreate must deterministically preserve CrewId across replay");
            Assert(hostReplayed.Database.Crews.TryGetValue(expectedCrewId, out CrewRecord rCrew) &&
                   rCrew.Name == "DurableWalTeam" &&
                   rCrew.UseSharedTreasury &&
                   rCrew.SavedMissions.Count == 1 &&
                   rCrew.SavedMissions[0].GoodPrefabIndex == 77,
                "Expected team name, treasury, and crew missions to survive crash WAL replay");

            // Disbanding the last member's team starts a fresh solo journal.
            Assert(hostReplayed.Economy.LeaveCrewToSolo(pid1, pid1, false, 999999L, out string leaveErr), "Expected LeaveCrewToSolo to succeed: " + leaveErr);
            Guid soloCrewId = hostReplayed.Database.Players[pid1].CrewId;
            Assert(soloCrewId != expectedCrewId && hostReplayed.Database.Crews[soloCrewId].SavedMissions.Count == 0,
                "LeaveCrewToSolo must start with an empty solo journal");

            // A new solo contract and its cargo must disappear together on join.
            hostReplayed.Database.Crews[soloCrewId].SavedMissions.Add(new MissionEntry { MissionIndex = 0, GoodPrefabIndex = 77, GoodCount = 1 });
            var personal = new ItemRecord { ItemId = 800001, OwnerPlayerId = pid1, AccessMode = ItemAccessMode.Personal, PrefabIndex = 77 };
            var cargo = new ItemRecord { ItemId = 800002, OwnerPlayerId = pid1, AccessMode = ItemAccessMode.Personal, MissionIndex = 0, PrefabIndex = 77 };
            hostReplayed.Database.Items[personal.ItemId] = personal;
            hostReplayed.Database.Items[cargo.ItemId] = cargo;
            PlayerRecord partner = hostReplayed.Database.GetOrCreatePlayer(Guid.NewGuid(), "Partner", "");
            Guid partnerCrewId = partner.CrewId;
            Assert(hostReplayed.Economy.JoinCrew(pid1, partnerCrewId, 1000000L, out string joinErr), "Expected JoinCrew to succeed: " + joinErr);
            Assert(hostReplayed.Database.Crews[partnerCrewId].SavedMissions.Count == 0 &&
                   cargo.Placement == ItemPlacementKind.Tombstone && personal.Placement != ItemPlacementKind.Tombstone,
                "Join must cancel only solo mission cargo");
            var denied = hostReplayed.Economy.SellTradeCargo(partner.PlayerId, Guid.NewGuid(), 1, 0,
                new[] { personal.ItemId }, 10, 1000001L);
            Assert(denied.Status == (byte)OperationReceiptStatus.Rejected, "Personal cargo stays private even within a team");
            var roundTrip = WorldDatabase.CreateDefault("teams");
            var team = hostReplayed.Database.Crews[partnerCrewId];
            team.JoinPolicy = CrewJoinPolicy.ByRequest;
            team.PendingJoinRequests.Add(Guid.NewGuid());
            roundTrip.LoadWorldState(hostReplayed.Database.SerializeWorldState());
            roundTrip.LoadProfiles(hostReplayed.Database.SerializeProfiles(Array.Empty<OperationReceiptRecord>()));
            Assert(roundTrip.Items[personal.ItemId].OwnerPlayerId == pid1 &&
                   roundTrip.Items[cargo.ItemId].MissionIndex == 0 &&
                   roundTrip.Crews[partnerCrewId].JoinPolicy == CrewJoinPolicy.ByRequest &&
                   roundTrip.Crews[partnerCrewId].PendingJoinRequests.SequenceEqual(team.PendingJoinRequests),
                "Schema v5 must preserve ownership, mission binding, team access and requests");
            var legacy = new JoinBootstrapData { SchemaVersion = 4, Items = { personal } };
            var oldItem = JoinBootstrapCodec.Decode(JoinBootstrapCodec.Encode(legacy)).Items.Single();
            Assert(oldItem.AccessMode == ItemAccessMode.Public && oldItem.MissionIndex == -1, "v4 bootstrap defaults");
            var owner = hostReplayed.Database.Players[pid1];
            var engine = hostReplayed.Economy;
            var box = new ItemRecord { ItemId = 800003 };
            hostReplayed.Database.Items[box.ItemId] = box;
            personal.ParentItemId = box.ItemId;
            personal.Placement = ItemPlacementKind.Container;
            Assert(!engine.CanSellCargo(partner, box) && engine.CanSellCargo(owner, box), "Container sale respects personal contents");
            engine.OwnershipPolicy = ItemOwnershipPolicy.Open;
            Assert(engine.CanSellCargo(partner, personal) && !engine.CanSellCargo(partner, cargo), "Open excludes missions");
            engine.OwnershipPolicy = ItemOwnershipPolicy.StrictPersonal;
            Assert(!engine.CanUse(partner, personal) && !engine.CanSellCargo(partner, personal), "Strict protects personal cargo");
            Assert(!engine.ChangeAccess(partner, personal.ItemId, ItemAccessMode.Public, Guid.Empty, 1000002L), "Foreign release denied");
            Assert(engine.ChangeAccess(owner, personal.ItemId, ItemAccessMode.Personal, partner.PlayerId, 1000003L) &&
                   engine.CanSellCargo(partner, personal) && !engine.CanSellCargo(owner, personal), "Gift switches rights");
            Assert(engine.ChangeAccess(partner, personal.ItemId, ItemAccessMode.Crew, Guid.Empty, 1000004L) &&
                   engine.CanSellCargo(owner, personal), "Team sharing enables teammate sale");
            Assert(!engine.ChangeAccess(partner, personal.ItemId, ItemAccessMode.Crew, Guid.Empty, 10000045L),
                   "No-op access change must be rejected");
            // Recursive container transfer: transferring a personal crate transfers its contained personal items too.
            var giftBox = new ItemRecord { ItemId = 800004, AccessMode = ItemAccessMode.Personal, OwnerPlayerId = owner.PlayerId };
            var giftInside = new ItemRecord
            {
                ItemId = 800005,
                AccessMode = ItemAccessMode.Personal,
                OwnerPlayerId = owner.PlayerId,
                ParentItemId = giftBox.ItemId,
                Placement = ItemPlacementKind.Container,
            };
            hostReplayed.Database.Items[giftBox.ItemId] = giftBox;
            hostReplayed.Database.Items[giftInside.ItemId] = giftInside;
            engine.ReassignedCargo.Clear();
            Assert(engine.ChangeAccess(owner, giftBox.ItemId, ItemAccessMode.Personal, partner.PlayerId, 10000046L) &&
                   giftBox.OwnerPlayerId == partner.PlayerId && giftInside.OwnerPlayerId == partner.PlayerId &&
                   engine.CanSellCargo(partner, giftBox) && engine.ReassignedCargo.Count == 2,
                   "Container transfer must reassign contained items so recipient can sell the crate");
            // Postal missions with PostalKind != 0 and GoodCount/GoodPrefabIndex == 0 must merge cleanly.
            var postal = new MissionEntry { MissionIndex = 2, PostalKind = 1, PostalLetterId = "letter-1", GoodCount = 0, GoodPrefabIndex = 0 };
            Assert(WorldServerHost.TryMergeJournal(
                       Array.Empty<MissionEntry>(),
                       new CrewMissionRequestMsg { BaseMissions = Array.Empty<MissionEntry>(), Missions = new[] { postal } },
                       out var mergedPostal, out _) && mergedPostal.Length == 1 && mergedPostal[0].PostalKind == 1,
                   "TryMergeJournal must accept postal missions with zero good fields");
            Assert(engine.LeaveCrewToSolo(pid1, pid1, false, 1000005L, out _) &&
                   engine.LeaveCrewToSolo(partner.PlayerId, partner.PlayerId, false, 1000006L, out _) &&
                   personal.AccessMode == ItemAccessMode.Personal && personal.OwnerPlayerId == partner.PlayerId,
                   "Last member inherits team cargo");
        }

        // 2. Imported save with interactive SpawnSelect in home region preserves ImportedPlayerCurrency, ImportedPlayerReputation, DefaultSpawnPos, and fleet
        string impDir = Path.Combine(tempRoot, "c2-import-interactive");
        Directory.CreateDirectory(impDir);
        string impCfgPath = Path.Combine(impDir, "server.config.json");
        File.WriteAllText(impCfgPath, "{\"WorldId\":\"c2-imp-id\",\"CrewMode\":\"solo_teams\",\"SpawnPolicy\":\"player_choice\"}", Encoding.UTF8);
        WorldDatabase impSeed = WorldDatabase.CreateDefault("c2-imp-id");
        impSeed.IsNewWorld = false;
        impSeed.StartRegion = 1;
        impSeed.DefaultSpawnPos = new Vector3(120111f, 3f, 80111f);
        impSeed.DefaultSpawnRot = Quaternion.identity;
        impSeed.ImportedPlayerCurrency = new[] { 10, 777, 20, 30 };
        impSeed.ImportedPlayerReputation = new[] { 5, 45, 0, 0 };
        impSeed.PersistSpawnSidecar();
        using (var cp = new CheckpointWriter(impDir))
        {
            cp.EnsureTemplate(Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n"), overwrite: true);
            cp.WriteCheckpoint(impSeed, Array.Empty<OperationReceiptRecord>());
        }
        ServerConfig impCfg = ServerConfig.LoadOrCreate(impDir);
        using (var tImp = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tImp.Start("127.0.0.1", 0, 16), "c2 imported interactive bind failed");
            using (var hostImp = new WorldServerHost(impDir, tImp, impCfg))
            using (var cImp = new TestUdpClient())
            {
                JoinInteractiveClient(hostImp, tImp.BoundPort, impCfg, cImp, "ImporterHero", _ => new SpawnSelectMsg { Kind = 0, Region = 1 });
                PumpUntilAll(() => hostImp.PlayingCount == 1, 5000, hostImp, cImp);
                PlayerRecord hero = hostImp.Database.Players[cImp.Identity.PlayerId];
                Assert(hero.Currencies[1] == 777 && hero.Reputation[1] == 45,
                    "Interactive SpawnSelect in home region on fresh imported world must preserve imported currency & reputation");
                Assert((hero.SupportPos - impSeed.DefaultSpawnPos).sqrMagnitude < 1f,
                    "Expected imported DefaultSpawnPos preserved for first interactive player");
                Assert(hostImp.Database.Vessels.Values.All(v => v.OwnerCrewId == hero.CrewId),
                    "Expected imported unowned fleet claimed by first interactive player");
            }
        }

        // 3. Same-bubble (<= 400m) TeleportToCrewVessel guard blocks stale oldBoat Boat-frame and preserves vessel during World-frame wait
        string nearTpDir = Path.Combine(tempRoot, "c2-near-teleport");
        var nearTpCfg = new ServerConfig { WorldId = "c2-near-tp", Port = 0, UseRealStarterWorld = true, CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice };
        using (var tNear = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tNear.Start("127.0.0.1", 0, 16), "near teleport bind failed");
            int port = tNear.BoundPort;
            using (var hostNear = new WorldServerHost(nearTpDir, tNear, nearTpCfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            {
                JoinInteractiveClient(hostNear, port, nearTpCfg, c1, "Near1", _ => new SpawnSelectMsg { Kind = 0, Region = 0 });
                JoinInteractiveClient(hostNear, port, nearTpCfg, c2, "Near2", _ => new SpawnSelectMsg { Kind = 0, Region = 0 }, c1);
                PumpUntilAll(() => hostNear.PlayingCount == 2, 5000, hostNear, c1, c2);

                VesselRecord v10 = hostNear.Database.Vessels.Values.First(v => v.BoatIndex == 10);
                VesselRecord v1000 = hostNear.Database.Vessels.Values.First(v => v.BoatIndex == 10000);
                Assert((v10.RealPos - v1000.RealPos).magnitude < 400f, "Expected cloned starter boat in harbour within 400m of pier starter");

                var founder = hostNear.Database.Players[c2.Identity.PlayerId];
                var founderCrew = hostNear.Database.Crews[founder.CrewId];
                founderCrew.SavedMissions.Add(new MissionEntry { MissionIndex = 0, GoodPrefabIndex = 77, GoodCount = 1 });
                var founderCargo = new ItemRecord { ItemId = 88001, PrefabIndex = 77, MissionIndex = 0,
                    AccessMode = ItemAccessMode.Personal, OwnerPlayerId = founder.PlayerId };
                hostNear.Database.Items.Add(founderCargo.ItemId, founderCargo);
                c2.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = c1.Identity.PlayerId });
                PumpUntilAll(() => c1.ReceivedCrewRosters.Any(r => r.PendingInvites.Length > 0), 5000, hostNear, c1, c2);
                Assert(!founderCrew.IsExplicitTeam && founderCargo.AccessMode == ItemAccessMode.Personal,
                    "Sending an invite leaves the founder's cargo personal");
                uint inv = c1.ReceivedCrewRosters.Last(r => r.PendingInvites.Length > 0).PendingInvites[0].InviteId;
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = inv });
                PumpUntilAll(() => hostNear.Database.Players[c1.Identity.PlayerId].CrewId == hostNear.Database.Players[c2.Identity.PlayerId].CrewId, 5000, hostNear, c1, c2);
                Assert(founderCrew.IsExplicitTeam && founderCrew.SavedMissions.Count == 1 &&
                       founderCargo.AccessMode == ItemAccessMode.Crew && founderCargo.OwnerCrewId == founderCrew.CrewId,
                    "Accepting the first invitation creates the team and preserves the founder's mission and cargo");

                var c1Pr = hostNear.Database.Players[c1.Identity.PlayerId];
                var sourceBoat = c1Pr.SupportBoatIndex;
                var sourcePos = c1Pr.SupportPos;
                int gBefore = c1.SpawnGrants;
                void RejectJoin(Guid id)
                {
                    int notices = c1.ReceivedAll.OfType<GameplayNoticeMsg>().Count(n => n.Kind == GameplayNoticeKind.ActionUnavailable);
                    c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel, TargetVesselId = id });
                    PumpUntilAll(() => c1.ReceivedAll.OfType<GameplayNoticeMsg>().Count(n => n.Kind == GameplayNoticeKind.ActionUnavailable) > notices, 3000, hostNear, c1, c2);
                    Assert(c1.SpawnGrants == gBefore, "invalid join must report failure without a grant");
                }
                RejectJoin(Guid.NewGuid());
                var oldOwner = v1000.OriginalOwnerPlayerId;
                v1000.OriginalOwnerPlayerId = founder.PlayerId;
                v1000.PrivateControls = true;
                RejectJoin(v1000.VesselId);
                v1000.PrivateControls = false;
                v1000.OriginalOwnerPlayerId = oldOwner;
                v1000.IsStored = true;
                RejectJoin(v1000.VesselId);
                v1000.IsStored = false;
                hostNear.Config.AllowCrewVesselTeleport = false;
                RejectJoin(v1000.VesselId);
                hostNear.Config.AllowCrewVesselTeleport = true;
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel, TargetVesselId = v1000.VesselId });
                // Send stale <=400m CoordFrame.Boat packet referencing #10, and intermediate TickTargetBoat World hold at v1000.RealPos
                c1.Send(new PlayerStateMsg { NetId = c1.AssignedNetId, Frame = CoordFrame.Boat, BoatIndex = 10, Pos = Vector3.zero, Rot = Quaternion.identity });
                c1.Send(new PlayerStateMsg { NetId = c1.AssignedNetId, Frame = CoordFrame.World, Pos = v1000.RealPos, Rot = Quaternion.identity });
                PumpUntilAll(() => c1.SpawnGrants > gBefore, 5000, hostNear, c1, c2);
                PumpAllClients(hostNear, new[] { c1, c2 }, 5);

                Assert(c1Pr.SupportBoatIndex == sourceBoat && c1Pr.SupportPos == sourcePos,
                    "Short-range teleport guard must reject stale or interim pose and retain source");
                Assert(hostNear.Sessions.TryGetByNetId(c1.AssignedNetId, out var transfer) &&
                    transfer.PendingTeleportGuardUntilMs > hostNear.ClockMs + 15000L, "guard shorter than client wait");
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CancelVesselTeleport, TargetVesselId = v1000.VesselId });
                PumpUntilAll(() => transfer.PendingTeleportVesselId == Guid.Empty, 3000, hostNear, c1, c2);
                Assert(c1Pr.SupportBoatIndex == sourceBoat && c1Pr.SupportPos == sourcePos, "cancel lost original support");
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.TeleportToCrewVessel, TargetVesselId = v1000.VesselId });
                PumpUntilAll(() => c1.SpawnGrants > gBefore + 1, 3000, hostNear, c1, c2);

                // Confirming arrival on target boat #10000 releases the guard cleanly
                c1.Send(new PlayerStateMsg { NetId = c1.AssignedNetId, Frame = CoordFrame.Boat, BoatIndex = 10000, Pos = new Vector3(0.5f, 1.5f, 0f), Rot = Quaternion.identity });
                PumpUntilAll(() => c1Pr.SupportBoatIndex == 10000 && transfer.PendingTeleportVesselId == Guid.Empty && Math.Abs(c1Pr.SupportPos.x - 0.5f) < 0.05f, 3000, hostNear, c1, c2);
            }
        }
    }

    private static void TestCycle3ReviewServerRegressions(string tempRoot)
    {
        // 1. Imported save + SpawnPolicy=server_region in solo_teams: Player 1 inherits imported world, Player 2 gets a starter/cloned boat
        string impRegionDir = Path.Combine(tempRoot, "c3-import-server-region");
        Directory.CreateDirectory(impRegionDir);
        File.WriteAllText(
            Path.Combine(impRegionDir, "server.config.json"),
            "{\"WorldId\":\"c3-srv-reg-id\",\"CrewMode\":\"solo_teams\",\"SpawnPolicy\":\"server_region\"}",
            Encoding.UTF8);
        WorldDatabase impSeed = WorldDatabase.CreateDefault("c3-srv-reg-id");
        impSeed.IsNewWorld = false;
        impSeed.StartRegion = 1;
        impSeed.DefaultSpawnPos = new Vector3(120222f, 3f, 80222f);
        impSeed.DefaultSpawnRot = Quaternion.identity;
        impSeed.ImportedPlayerCurrency = new[] { 0, 888, 0, 0 };
        impSeed.ImportedPlayerReputation = new[] { 0, 60, 0, 0 };
        impSeed.PersistSpawnSidecar();
        using (var cp = new CheckpointWriter(impRegionDir))
        {
            cp.EnsureTemplate(Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n"), overwrite: true);
            cp.WriteCheckpoint(impSeed, Array.Empty<OperationReceiptRecord>());
        }
        ServerConfig impCfg = ServerConfig.LoadOrCreate(impRegionDir);
        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "c3 server_region bind failed");
            using (var host = new WorldServerHost(impRegionDir, t, impCfg))
            using (var c1 = new TestUdpClient())
            using (var c2 = new TestUdpClient())
            {
                void JoinServerRegion(TestUdpClient cl, string playerName, params TestUdpClient[] existing)
                {
                    var all = new List<TestUdpClient>(existing) { cl }.ToArray();
                    cl.SupportsInteractiveSpawn = true;
                    cl.Connect(t.BoundPort, impCfg.WorldId, playerName);
                    PumpUntilAll(() => cl.Peer != null && cl.Peer.ConnectionState == ConnectionState.Connected, 5000, host, all);
                    cl.SendHello(impCfg.WorldId, playerName, host.Checkpoints.TemplateSha256);
                    PumpUntilAll(() => cl.BootstrapEnds == 1, 5000, host, all);
                    cl.Send(new ClientBootstrapReadyMsg { SessionId = cl.AssignedNetId, AppliedBaselineTick = cl.BaselineTick, SceneLoadOk = true });
                    PumpUntilAll(() => cl.SpawnGrants == 1 && cl.CatchUpBarriers >= 3, 5000, host, all);
                    cl.Send(new CatchUpAckMsg { SubscriptionId = cl.SubscriptionId, LastSeq = cl.MaxBarrierSeq });
                }

                JoinServerRegion(c1, "FirstImporter");
                PumpUntilAll(() => host.PlayingCount == 1, 5000, host, c1);
                PlayerRecord p1 = host.Database.Players[c1.Identity.PlayerId];
                Assert(p1.Currencies[1] == 888 && p1.Reputation[1] == 60,
                    "Expected Player 1 in server_region imported world to claim imported currency/rep");

                JoinServerRegion(c2, "SecondRegionJoiner", c1);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, c1, c2);
                PlayerRecord p2 = host.Database.Players[c2.Identity.PlayerId];
                CrewRecord crew2 = host.Database.Crews[p2.CrewId];
                Assert(crew2.OwnedVesselIds.Count >= 1 && host.Database.Vessels.TryGetValue(crew2.OwnedVesselIds[0], out VesselRecord v2) && v2.PrefabIndex == 90,
                    "Player 2 joining imported solo_teams server under SpawnPolicy=server_region must receive a region #1 starter/cloned vessel");
            }
        }

        // 2. Shared-to-personal WalletDelta race: stale bit-31=1 delta after LeaveCrewToSolo is rejected cleanly & resynced to sender
        string raceDir = Path.Combine(tempRoot, "c3-wallet-race");
        var raceCfg = new ServerConfig
        {
            WorldId = "c3-race-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using (var tRace = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tRace.Start("127.0.0.1", 0, 16), "c3 wallet race bind failed");
            using (var host = new WorldServerHost(raceDir, tRace, raceCfg))
            using (var c1 = new TestUdpClient())
            {
                JoinInteractiveClient(host, tRace.BoundPort, raceCfg, c1, "Racer", _ => new SpawnSelectMsg { Kind = 0, Region = 0 });
                PumpUntilAll(() => host.PlayingCount == 1, 5000, host, c1);

                PlayerRecord pr = host.Database.Players[c1.Identity.PlayerId];
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "TempShared", BoolArg = true });
                PumpUntilAll(() => host.Database.Crews[pr.CrewId].UseSharedTreasury, 5000, host, c1);
                int reserveBefore = pr.PersonalReserve[0];
                Assert(reserveBefore >= 60, "Expected starter gold frozen into PersonalReserve");

                // Leave team back to personal wallet, then send a late in-flight shared WalletDelta (bit 31 = 1)
                c1.Send(new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo });
                PumpUntilAll(() => !host.Database.Crews[pr.CrewId].UseSharedTreasury && pr.Currencies[0] == reserveBefore, 5000, host, c1);

                c1.ReceivedWallets.Clear();
                c1.Send(new WalletDeltaMsg { Seq = 0x80000007u, Delta = new[] { -50, 0, 0, 0 } });
                PumpUntilAll(() => c1.ReceivedWallets.Any(w => !w.Shared && (w.AckSeq & 0x7FFFFFFFu) == 7u), 5000, host, c1);
                Assert(pr.Currencies[0] == reserveBefore,
                    "Stale bit-31 shared WalletDelta after LeaveToSolo must NOT deduct personal wallet (got " + pr.Currencies[0] + ", expected " + reserveBefore + ")");
                WalletStateMsg resync = c1.ReceivedWallets.Last(w => !w.Shared && (w.AckSeq & 0x7FFFFFFFu) == 7u);
                Assert(resync.Currency[0] == reserveBefore,
                    "Expected rejected shared delta to resync sender's authoritative personal balance");
            }
        }
    }

    private sealed class SmokeV3CrewObserverPlugin : ISailwindServerPlugin, ISailwindServerCrewObserver
    {
        public ISailwindServerContext Context;
        public readonly List<PlayerCrewChangedContext> CrewChanges = new List<PlayerCrewChangedContext>();

        public int TargetServerPluginApiVersion => 3;
        public string PluginGuid => "com.smoke.v3observer";
        public string DisplayName => "Smoke V3 Observer";
        public string Version => "1.0.0";

        public void Initialize(ISailwindServerContext context) { Context = context; }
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

        public void OnPlayerCrewChanged(PlayerCrewChangedContext change)
        {
            // Verify calling World view inside observer does not deadlock EconomyEngine._txLock
            _ = Context.World.GetPlayers(includeOffline: true);
            _ = Context.World.GetEconomySnapshot();
            CrewChanges.Add(change);
        }
    }

    private static void TestServerPluginApiV3ItemsAndCrewObserver(string tempRoot)
    {
        Assert(ServerPluginHost.LatestServerPluginApiVersion == 3,
            "Expected LatestServerPluginApiVersion=3, got " + ServerPluginHost.LatestServerPluginApiVersion);

        string worldDir = Path.Combine(tempRoot, "v3-plugin-solo-teams");
        var cfg = new ServerConfig
        {
            WorldId = "v3-solo-teams",
            Port = 0,
            CrewMode = ServerConfig.CrewModeSoloTeams,
        };

        Guid p1 = Guid.NewGuid();
        Guid p2 = Guid.NewGuid();
        Guid v1Id = Guid.NewGuid();

        using (var host = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            var plugin = new SmokeV3CrewObserverPlugin();
            host.RegisterServerPlugin(plugin);

            Assert(!plugin.Context.World.IsSingleCrewMode, "solo_teams must report IsSingleCrewMode=false");

            PlayerRecord pr1 = host.Database.GetOrCreatePlayer(p1, "Alice", "");
            PlayerRecord pr2 = host.Database.GetOrCreatePlayer(p2, "Bob", "");
            pr1.SupportKind = SupportAnchorKind.Vessel;
            pr1.SupportVesselId = v1Id;
            pr1.SupportBoatIndex = 1;
            pr1.SupportPos = new Vector3(0f, 1.5f, 0f);

            var vessel = new VesselRecord
            {
                VesselId = v1Id,
                BoatIndex = 1,
                PrefabIndex = 50,
                OwnerCrewId = pr1.CrewId,
                RealPos = new Vector3(1000f, 0f, 2000f),
                Rot = Quaternion.identity,
            };
            host.Database.Vessels[v1Id] = vessel;
            host.Database.VesselByBoatIndex[1] = v1Id;

            // Populate items across belt, vessel deck, nested container on deck, shore (far), and tombstone
            host.Database.Items[101u] = new ItemRecord
            {
                ItemId = 101u, PrefabIndex = 200, Placement = ItemPlacementKind.PlayerBelt,
                HolderPlayerId = p1, SlotKey = 2, Health = 1f, Amount = 1f,
            };
            host.Database.Items[102u] = new ItemRecord
            {
                ItemId = 102u, PrefabIndex = 201, Placement = ItemPlacementKind.VesselDeck,
                VesselId = v1Id, LocalPos = new Vector3(2f, 1f, 3f), Health = 0.75f, Amount = 1f,
            };
            host.Database.Items[103u] = new ItemRecord
            {
                ItemId = 103u, PrefabIndex = 202, Placement = ItemPlacementKind.Container,
                ParentItemId = 102u, Health = 0.5f, Amount = 1f,
            };
            host.Database.Items[104u] = new ItemRecord
            {
                ItemId = 104u, PrefabIndex = 203, Placement = ItemPlacementKind.WorldShore,
                LocalPos = new Vector3(5000f, 0f, 5000f), Health = 1f, Amount = 1f,
            };
            host.Database.Items[105u] = new ItemRecord
            {
                ItemId = 105u, PrefabIndex = 204, Placement = ItemPlacementKind.Tombstone,
                HolderPlayerId = p1, Health = -1f, Amount = 0f,
            };
            // Item inside a tombstoned container with stale VesselId must be excluded from live/nearby snapshots
            host.Database.Items[106u] = new ItemRecord
            {
                ItemId = 106u, PrefabIndex = 205, Placement = ItemPlacementKind.Container,
                ParentItemId = 105u, VesselId = v1Id, Health = 1f, Amount = 1f,
            };
            // Child inside a WorldShore parent with stale VesselId must NOT retain stale VesselId
            host.Database.Items[107u] = new ItemRecord
            {
                ItemId = 107u, PrefabIndex = 206, Placement = ItemPlacementKind.Container,
                ParentItemId = 104u, VesselId = v1Id, Health = 1f, Amount = 1f,
            };
            // Deck item with NaN LocalPos must NOT leak into GetNearbyItems via vessel fallback
            host.Database.Items[108u] = new ItemRecord
            {
                ItemId = 108u, PrefabIndex = 207, Placement = ItemPlacementKind.VesselDeck,
                VesselId = v1Id, LocalPos = new Vector3(float.NaN, 0f, 0f), Health = 1f, Amount = 1f,
            };

            IReadOnlyList<ItemWorldSnapshot> liveItems = plugin.Context.World.GetItems(includeTombstones: false);
            Assert(liveItems.Count == 6, "Expected 6 non-tombstone items (excluding tombstone #105 and child #106), got " + liveItems.Count);
            IReadOnlyList<ItemWorldSnapshot> allItems = plugin.Context.World.GetItems(includeTombstones: true);
            Assert(allItems.Count == 8, "Expected 8 total items with tombstones, got " + allItems.Count);

            Assert(plugin.Context.World.TryGetItem(103u, out ItemWorldSnapshot nested) && nested != null, "TryGetItem(103) failed");
            Assert(nested.HasRealPos && nested.VesselId == v1Id && nested.BoatIndex == 1 && Math.Abs(nested.RealX - 1002f) < 0.01f,
                "Nested container item must inherit parent deck VesselId/BoatIndex and real position");

            Assert(plugin.Context.World.TryGetItem(107u, out ItemWorldSnapshot shoreChild) && shoreChild != null &&
                   shoreChild.VesselId == Guid.Empty && shoreChild.BoatIndex == 0 && shoreChild.HasRealPos &&
                   Math.Abs(shoreChild.RealX - 5000f) < 0.01f,
                "Container child whose parent is on WorldShore must clear stale VesselId/BoatIndex");

            IReadOnlyList<ItemWorldSnapshot> nearby = plugin.Context.World.GetNearbyItems(p1, 12f);
            Assert(nearby.Count == 3 &&
                   nearby.Any(i => i.ItemId == 101u) &&
                   nearby.Any(i => i.ItemId == 102u) &&
                   nearby.Any(i => i.ItemId == 103u) &&
                   !nearby.Any(i => i.ItemId == 104u || i.ItemId == 105u || i.ItemId == 106u || i.ItemId == 107u || i.ItemId == 108u),
                "GetNearbyItems(12m) must include belt, deck, and nested deck container, excluding shore, tombstones/children, and NaN deck items");

            // EnsurePlayerCreated emits player_created, and admin leave (actor=Guid.Empty) emits admin_leave
            Guid p3 = Guid.NewGuid();
            host.Economy.EnsurePlayerCreated(p3, "Cara", "", 999L);
            Assert(plugin.CrewChanges.Count == 1 && plugin.CrewChanges[0].PlayerId == p3 && plugin.CrewChanges[0].Reason == "player_created",
                "Expected player_created observer event on EnsurePlayerCreated");
            plugin.CrewChanges.Clear();

            // Crew observer live notifications: JoinCrew -> LeaveCrewToSolo (leave) -> JoinCrew -> LeaveCrewToSolo (kick) -> admin_leave
            Guid crew1 = pr1.CrewId;
            Guid bobInitialCrew = pr2.CrewId;
            Assert(host.Economy.JoinCrew(p2, crew1, 1000L, out string joinErr), "JoinCrew failed: " + joinErr);
            Assert(plugin.CrewChanges.Count == 1 &&
                   plugin.CrewChanges[0].PlayerId == p2 &&
                   plugin.CrewChanges[0].PreviousCrewId == bobInitialCrew &&
                   plugin.CrewChanges[0].NewCrewId == crew1 &&
                   plugin.CrewChanges[0].Reason == "join_crew",
                "Expected immediate join_crew observer event");

            EconomyWorldSnapshot econ = plugin.Context.World.GetEconomySnapshot();
            CrewWorldSnapshot crew1Snap = econ.Crews.FirstOrDefault(c => c.CrewId == crew1);
            Assert(crew1Snap != null && crew1Snap.IsExplicitTeam && !crew1Snap.IsGlobalSingleCrew,
                "Expected CrewWorldSnapshot.IsExplicitTeam=true and IsGlobalSingleCrew=false");

            Assert(host.Economy.LeaveCrewToSolo(p2, p2, false, 1001L, out string leaveErr), "Leave failed: " + leaveErr);
            Assert(plugin.CrewChanges.Count == 2 &&
                   plugin.CrewChanges[1].PlayerId == p2 &&
                   plugin.CrewChanges[1].PreviousCrewId == crew1 &&
                   plugin.CrewChanges[1].Reason == "leave_crew",
                "Expected immediate leave_crew observer event");

            Assert(host.Economy.JoinCrew(p2, crew1, 1002L, out _), "Re-join failed");
            Assert(host.Economy.LeaveCrewToSolo(p1, p2, false, 1003L, out string kickErr), "Kick failed: " + kickErr);
            Assert(plugin.CrewChanges.Count == 4 &&
                   plugin.CrewChanges[3].Reason == "kick_crew",
                "Expected immediate kick_crew observer event");

            Assert(host.Economy.JoinCrew(p2, crew1, 1004L, out _), "Re-join for admin leave failed");
            Assert(host.Economy.LeaveCrewToSolo(Guid.Empty, p2, true, 1005L, out string adminErr), "Admin leave failed: " + adminErr);
            Assert(plugin.CrewChanges.Count == 6 &&
                   plugin.CrewChanges[5].Reason == "admin_leave",
                "Expected admin_leave observer event when actorPlayerId is Guid.Empty");
        }

        // Verify WAL replay on restart does NOT spuriously fire OnPlayerCrewChanged, and single_crew reports IsSingleCrewMode=true + IsGlobalSingleCrew=true
        using (var restarted = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            var replayPlugin = new SmokeV3CrewObserverPlugin();
            restarted.RegisterServerPlugin(replayPlugin);
            Assert(replayPlugin.CrewChanges.Count == 0,
                "WAL replay must not spuriously trigger OnPlayerCrewChanged");
        }

        string singleDir = Path.Combine(tempRoot, "v3-plugin-single-crew");
        var singleCfg = new ServerConfig
        {
            WorldId = "v3-single-crew",
            Port = 0,
            CrewMode = ServerConfig.CrewModeSingleCrew,
        };
        using (var singleHost = new WorldServerHost(singleDir, new NullTransport(), singleCfg))
        {
            var singlePlugin = new SmokeV3CrewObserverPlugin();
            singleHost.RegisterServerPlugin(singlePlugin);
            Assert(singlePlugin.Context.World.IsSingleCrewMode, "single_crew must report IsSingleCrewMode=true");

            Guid sp1 = Guid.NewGuid();
            singleHost.Database.GetOrCreatePlayer(sp1, "SoloToGlobal", "");
            Assert(singleHost.Economy.ReconcilePlayerForSingleCrewMode(sp1, 2000L), "ReconcilePlayerForSingleCrewMode failed");
            Assert(singlePlugin.CrewChanges.Count == 1 && singlePlugin.CrewChanges[0].Reason == "reconcile_single_crew",
                "Expected reconcile_single_crew observer event");

            EconomyWorldSnapshot sEcon = singlePlugin.Context.World.GetEconomySnapshot();
            Assert(sEcon.Crews.Any(c => c.IsGlobalSingleCrew), "Expected IsGlobalSingleCrew=true in single_crew mode");
        }
    }

    private static void TestSeparateLocalClientsAndResetPlayer(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "separate-starts-reset-world");
        var cfg = new ServerConfig
        {
            WorldId = "separate-starts-reset-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        ClientIdentity idAlice;
        ClientIdentity idBob;
        ClientIdentity idCharlie;
        ClientIdentity idDave;
        ushort daveBoatIndex = 0;

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "separate starts test bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient())
            using (var cB = new TestUdpClient())
            using (var cC = new TestUdpClient())
            using (var cD = new TestUdpClient())
            {
                idAlice = cA.Identity;
                idBob = cB.Identity;
                idCharlie = cC.Identity;
                idDave = cD.Identity;

                JoinInteractiveClient(host, port, cfg, cA, "Alice",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                JoinInteractiveClient(host, port, cfg, cB, "Bob",
                    _ => new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 1 }, cA);
                JoinInteractiveClient(host, port, cfg, cC, "Charlie",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, cA, cB);
                PumpUntilAll(() => host.PlayingCount == 3 && cA.BubbleId != 0 && cB.BubbleId != 0 && cC.BubbleId != 0,
                    5000, host, cA, cB, cC);

                PlayerRecord prA = host.Database.Players[idAlice.PlayerId];
                PlayerRecord prB = host.Database.Players[idBob.PlayerId];
                PlayerRecord prC = host.Database.Players[idCharlie.PlayerId];

                Assert(host.Database.Vessels[host.Database.VesselByBoatIndex[10]].OwnerCrewId == prA.CrewId && prA.SupportSceneKey == "AlAnkh",
                    "Expected Alice in Al'Ankh owning #10");
                Assert(host.Database.Vessels[host.Database.VesselByBoatIndex[90]].OwnerCrewId == prB.CrewId && prB.SupportSceneKey == "Emerald",
                    "Expected Bob in Emerald owning #90");
                Assert(host.Database.Vessels[host.Database.VesselByBoatIndex[10000]].OwnerCrewId == prC.CrewId &&
                       prC.SupportKind == SupportAnchorKind.Shore && prC.SupportSceneKey == "AlAnkh",
                    "Expected Charlie spawned on Neverdin pier owning cloned Al'Ankh boat #10000");
                Assert(cA.BubbleId != cB.BubbleId && cA.BubbleId == cC.BubbleId,
                    "Expected Alice & Charlie together in Al'Ankh bubble (" + cA.BubbleId + ") and Bob in separate Emerald bubble (" + cB.BubbleId + ")");

                // While Alice is still online in Al'Ankh, #10000 is simulated in Alice's active bubble:
                // a nearby player does not own or occupy Charlie's boat.
                uint beltIdC = host.Database.AllocateItemId();
                host.Database.Items[beltIdC] = new ItemRecord
                {
                    ItemId = beltIdC,
                    PrefabIndex = 55,
                    Placement = ItemPlacementKind.PlayerBelt,
                    HolderPlayerId = idCharlie.PlayerId,
                    SlotKey = 0,
                };
                string resetCharlieReply = host.ExecuteAdminCommand("reset-player \"Charlie\"");
                Assert(resetCharlieReply.IndexOf("removedClonedBoats=1", StringComparison.Ordinal) >= 0,
                    "Expected simulated clone #10000 to be removed, got: " + resetCharlieReply);
                PumpUntilAll(() => host.PlayingCount == 2 && cC.WasDisconnected, 5000, host, cA, cB, cC);
                Assert(!host.Database.Players.ContainsKey(idCharlie.PlayerId), "Charlie record must be deleted");
                Assert(!host.Database.Items.ContainsKey(beltIdC), "Charlie's belt item must be deleted");
                Assert(!host.Database.VesselByBoatIndex.ContainsKey(10000), "Simulated clone must be removed");

                // Now let Dave join in Al'Ankh (gets cloned boat #10010), then Alice leaves Al'Ankh so #10010 parks on reset.
                JoinInteractiveClient(host, port, cfg, cD, "Dave",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, cA, cB);
                PumpUntilAll(() => host.PlayingCount == 3, 5000, host, cA, cB, cD);
                PlayerRecord prD = host.Database.Players[idDave.PlayerId];
                CrewRecord crewD = host.Database.Crews[prD.CrewId];
                VesselRecord vDave = null;
                Assert(crewD.OwnedVesselIds.Count == 1 && host.Database.Vessels.TryGetValue(crewD.OwnedVesselIds[0], out vDave),
                    "Expected Dave to own a cloned boat");
                daveBoatIndex = vDave.BoatIndex;
                Assert(daveBoatIndex >= WorldDatabase.FirstClonedBoatIndex,
                    "Expected Dave owning cloned boat >= 10000, got " + daveBoatIndex);

                uint beltIdD = host.Database.AllocateItemId();
                host.Database.Items[beltIdD] = new ItemRecord
                {
                    ItemId = beltIdD,
                    PrefabIndex = 56,
                    Placement = ItemPlacementKind.PlayerBelt,
                    HolderPlayerId = idDave.PlayerId,
                    SlotKey = 1,
                };

                cA.Net.Stop();
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cB, cD);

                string resetDaveReply = host.ExecuteAdminCommand("reset-player \"Dave\"");
                Assert(resetDaveReply.IndexOf("removedClonedBoats=1", StringComparison.Ordinal) >= 0,
                    "Expected parked cloned boat #" + daveBoatIndex + " to be removed, got: " + resetDaveReply);

                PumpUntilAll(() => host.PlayingCount == 1 && cD.WasDisconnected, 5000, host, cB, cD);
                Assert(!host.Database.Players.ContainsKey(idDave.PlayerId), "Dave record must be deleted");
                Assert(!host.Database.VesselByBoatIndex.ContainsKey(daveBoatIndex), "Dave's cloned boat #" + daveBoatIndex + " must be deleted");
                Assert(!host.Database.Items.ContainsKey(beltIdD), "Dave's belt item must be deleted");
                Assert(host.Database.Players.ContainsKey(idAlice.PlayerId) && host.Database.Players.ContainsKey(idBob.PlayerId),
                    "Alice and Bob must stay intact");

                // Simulate unclean restart WITHOUT writing checkpoint so WAL replay of CrewMutationSubOp.ResetPlayer is exercised.
                host.SimulateCrashDispose();
            }
        }

        using (var transport2 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport2.Start("127.0.0.1", 0, 16), "separate starts restart bind failed");
            int port2 = transport2.BoundPort;

            using (var host2 = new WorldServerHost(worldDir, transport2, cfg))
            using (var cA2 = new TestUdpClient())
            using (var cB2 = new TestUdpClient())
            using (var cC2 = new TestUdpClient())
            {
                typeof(TestUdpClient).GetField("Identity").SetValue(cA2, idAlice);
                typeof(TestUdpClient).GetField("Identity").SetValue(cB2, idBob);
                typeof(TestUdpClient).GetField("Identity").SetValue(cC2, idCharlie);

                Assert(!host2.Database.Players.ContainsKey(idCharlie.PlayerId) && !host2.Database.Players.ContainsKey(idDave.PlayerId),
                    "Reset players must remain deleted after ResetPlayer WAL replay");
                Assert(!host2.Database.VesselByBoatIndex.ContainsKey(daveBoatIndex),
                    "Parked cloned boat #" + daveBoatIndex + " must remain deleted after ResetPlayer WAL replay");

                // Reconnect Charlie with the EXACT SAME identity -> must receive SpawnOptionsMsg again and start fresh in Aestrin!
                bool charlieSawSpawnOptions = false;
                JoinInteractiveClient(host2, port2, cfg, cC2, "CharlieReborn", opts =>
                {
                    charlieSawSpawnOptions = true;
                    return new SpawnSelectMsg { OptionId = 2, Kind = 0, Region = 2 };
                });
                PumpUntilAll(() => host2.PlayingCount == 1, 5000, host2, cC2);
                Assert(charlieSawSpawnOptions, "Reset player reconnecting with same identity must enter WaitingSpawnChoice");
                PlayerRecord rebornC = host2.Database.Players[idCharlie.PlayerId];
                Assert(rebornC.HasCompletedInitialSpawn && rebornC.Currencies[2] == 150 &&
                       host2.Database.Vessels[host2.Database.VesselByBoatIndex[40]].OwnerCrewId == rebornC.CrewId,
                    "Expected Charlie to start fresh in Aestrin with Cog #40 and 150 Crowns");

                // Connect Alice & Bob, put them in one explicit team, then reset Alice -> Bob promoted, #10 stays with team.
                JoinReturningClient(host2, port2, cfg, cA2, "Alice", cC2);
                JoinReturningClient(host2, port2, cfg, cB2, "Bob", cC2, cA2);
                PumpUntilAll(() => host2.PlayingCount == 3, 5000, host2, cA2, cB2, cC2);

                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "PairCrew", BoolArg = true });
                cA2.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = idBob.PlayerId });
                PumpUntilAll(() => cB2.ReceivedCrewRosters.Any(r => r.PendingInvites.Length > 0), 5000, host2, cA2, cB2, cC2);
                uint inv = cB2.ReceivedCrewRosters.Last(r => r.PendingInvites.Length > 0).PendingInvites[0].InviteId;
                cB2.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = inv });
                PumpUntilAll(() => host2.Database.Players[idBob.PlayerId].CrewId == host2.Database.Players[idAlice.PlayerId].CrewId, 5000, host2, cA2, cB2, cC2);

                Guid teamCrewId = host2.Database.Players[idAlice.PlayerId].CrewId;
                host2.ExecuteAdminCommand("reset-player \"Alice\"");
                PumpUntilAll(() => host2.PlayingCount == 2 && cA2.WasDisconnected, 5000, host2, cA2, cB2, cC2);
                Assert(!host2.Database.Players.ContainsKey(idAlice.PlayerId), "Alice must be removed");
                Assert(host2.Database.Crews[teamCrewId].LeaderPlayerId == idBob.PlayerId,
                    "Expected Bob promoted to crew leader when Alice was reset");
                Assert(host2.Database.Vessels[host2.Database.VesselByBoatIndex[10]].OwnerCrewId == teamCrewId,
                    "Expected #10 to stay owned by team crew while Bob remains");

                // Reset Bob (now sole member owning scene vessels #10 and #90) -> both boats deleted.
                string bobReply = host2.ExecuteAdminCommand("reset-player \"Bob\"");
                Assert(bobReply.IndexOf("removedBoats=2", StringComparison.Ordinal) >= 0,
                    "Expected primary scene boats removed on sole member reset, got: " + bobReply);
                PumpUntilAll(() => host2.PlayingCount == 1 && cB2.WasDisconnected, 5000, host2, cB2, cC2);
                Assert(!host2.Database.Crews.ContainsKey(teamCrewId), "Empty team crew must be deleted");
                Assert(!host2.Database.VesselByBoatIndex.ContainsKey(10) &&
                       !host2.Database.VesselByBoatIndex.ContainsKey(90),
                    "Expected primary scene boats #10 and #90 removed");
            }
        }
    }

    private static void TestResetPlayerHardeningAndEdgeCases(string tempRoot)
    {
        // 1. PubKeyHex target resolution, remote admin self-reset CommandResult before disconnect,
        //    nested belt child items (even with removeVessels=0), PlayerHand release, contract cargo cleanup,
        //    mooring TargetBoatIndex cleanup on parked cloned boat removal, MultiCrew OriginalOwnerPlayerId clear,
        //    and live + WAL-replayed ModApiScope.Player pruning.
        string worldDir = Path.Combine(tempRoot, "reset-hardening-solo");
        var cfg = new ServerConfig
        {
            WorldId = "reset-hardening-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        ClientIdentity idAdmin, idPartner, idModVictim;
        var optResetMod = MakeModRec("com.smoke.resetmod", ModRequirementPolicy.ClientOptional, schema: 1);
        uint modId = optResetMod.ModId;

        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "reset hardening bind failed");
            int port = t.BoundPort;

            using (var host = new WorldServerHost(worldDir, t, cfg))
            using (var cAdmin = new TestUdpClient())
            using (var cPartner = new TestUdpClient())
            using (var cVictim = new TestUdpClient())
            {
                idAdmin = cAdmin.Identity;
                idPartner = cPartner.Identity;
                idModVictim = cVictim.Identity;

                cPartner.PendingClientModApis = new[] { optResetMod };
                cVictim.PendingClientModApis = new[] { optResetMod };

                JoinInteractiveClient(host, port, cfg, cPartner, "Partner",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                JoinInteractiveClient(host, port, cfg, cVictim, "Victim",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, cPartner);
                JoinInteractiveClient(host, port, cfg, cAdmin, "AdminSelf",
                    _ => new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 1 }, cPartner, cVictim);
                PumpUntilAll(() => host.PlayingCount == 3, 5000, host, cPartner, cVictim, cAdmin);

                // Verify 64-char pubKeyHex resolves cleanly on reset-player AND remote self-reset delivers CommandResult before disconnect.
                host.Identity.GrantAdmin(IdentityCrypto.ToHex(idAdmin.PublicKey));
                cAdmin.ReceivedAdminReplies.Clear();
                cAdmin.Send(new WorldAdminEnvelopeMsg
                {
                    SubType = (ushort)WorldAdminSubType.None,
                    Payload = Encoding.UTF8.GetBytes("\nreset-player " + IdentityCrypto.ToHex(idAdmin.PublicKey)),
                });
                PumpUntilAll(() => cAdmin.ReceivedAdminReplies.Count >= 1 && cAdmin.WasDisconnected, 5000, host, cPartner, cVictim, cAdmin);
                Assert(cAdmin.ReceivedAdminReplies[0].IndexOf("Reset character", StringComparison.Ordinal) >= 0,
                    "Expected remote self-reset to deliver CommandResult before disconnect, got: " + cAdmin.ReceivedAdminReplies[0]);
                Assert(!host.Database.Players.ContainsKey(idAdmin.PlayerId), "AdminSelf must be removed via pubKeyHex reset");

                // Add vessel-to-vessel mooring from Partner's boat #10 targeting Victim's cloned boat, then disconnect Partner so Victim's clone parks.
                VesselRecord boat10 = host.Database.Vessels[host.Database.VesselByBoatIndex[10]];
                CrewRecord victimCrew = host.Database.Crews[host.Database.Players[idModVictim.PlayerId].CrewId];
                VesselRecord victimVessel = null;
                Assert(victimCrew.OwnedVesselIds.Count >= 1 && host.Database.Vessels.TryGetValue(victimCrew.OwnedVesselIds[0], out victimVessel),
                    "Expected Victim to own a cloned boat");
                ushort victimBoatIdx = victimVessel.BoatIndex;
                Assert(victimBoatIdx >= WorldDatabase.FirstClonedBoatIndex, "Expected Victim owning cloned boat");
                boat10.Moorings.Add(new MooringLinkDto
                {
                    MooringIndex = 0,
                    IsVesselTarget = true,
                    TargetBoatIndex = victimBoatIdx,
                    TargetCleatIndex = 0,
                    SpringLength = 3.5f,
                    IsActive = true,
                });

                // Add ModApi Player state (Public & OwnerOnly) for Victim via durable WAL ModStateWriteMsg.
                var bVictim = host.Clusterer.CurrentBubbles[host.Database.Vessels[host.Database.VesselByBoatIndex[victimBoatIdx]].AssignedBubbleId];
                cVictim.Send(new ModStateWriteMsg
                {
                    ClientRequestGuid = Guid.NewGuid(),
                    WriteMode = ModStateWriteMode.DurableWalTransaction,
                    ModId = modId,
                    BubbleEpoch = bVictim.BubbleEpoch,
                    Ops = new[]
                    {
                        new ModStateWriteOp { Scope = ModStateScope.Player, KeyId = 1, EntityGuid = idModVictim.PlayerId, Visibility = ModVisibility.Public, WritePolicy = ModWritePolicy.AnyAuthenticatedPeer, Value = new byte[] { 7, 8 } },
                        new ModStateWriteOp { Scope = ModStateScope.Player, KeyId = 2, EntityGuid = idModVictim.PlayerId, Visibility = ModVisibility.OwnerOnly, WritePolicy = ModWritePolicy.EntityOwnerOnly, Value = new byte[] { 9 } },
                    },
                });
                PumpUntilAll(() => host.ModApi.TryGetPlayer(idModVictim.PlayerId, modId, 1, out _, out _), 5000, host, cPartner, cVictim);

                // Disconnect Victim -> Victim's cloned boat stays simulated ONLY while Partner is there; leave Partner temporarily?
                // Wait: test BOTH removeVessels>0 (Victim parked) and removeVessels==0 (nested belt items + Partner hand/cargo).
                cPartner.Net.Stop();
                cVictim.Net.Stop();
                PumpUntilAll(() => host.PlayingCount == 0, 5000, host, cPartner, cVictim);
                // Reconnect Partner FAR away (Emerald) so Al'Ankh cloned boat #10000 is Parked AND Partner receives live ModApi delete deltas!
                using (var cPartnerFar = new TestUdpClient())
                {
                    cPartnerFar.PendingClientModApis = new[] { optResetMod };
                    JoinInteractiveClient(host, port, cfg, cPartnerFar, "FarObserver",
                        _ => new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 1 });
                    PumpUntilAll(() => host.PlayingCount == 1, 5000, host, cPartnerFar);

                    // Park Victim's clone via clustering step
                    long parkClk = Math.Max(host.ClockMs, 20000L);
                    host.Tick(parkClk);
                    host.Tick(parkClk + 12000L);
                    VesselRecord victimClone = host.Database.Vessels[host.Database.VesselByBoatIndex[victimBoatIdx]];
                    Assert(victimClone.SimState == VesselSimState.Parked && victimClone.AssignedBubbleId == 0u,
                        "Expected Victim clone parked before reset");

                    // Reset Victim: must delete parked cloned boat, strip dangling mooring from #10, and prune+broadcast ModApi Player delete delta.
                    cPartnerFar.ReceivedAll.Clear();
                    string victimReply = host.ExecuteAdminCommand("reset-player " + IdentityCrypto.ToHex(idModVictim.PublicKey));
                    Assert(victimReply.IndexOf("removedClonedBoats=1", StringComparison.Ordinal) >= 0,
                        "Expected Victim cloned boat removed: " + victimReply);
                    Assert(!boat10.Moorings.Any(m => m.IsVesselTarget && m.TargetBoatIndex == victimBoatIdx),
                        "Dangling IsVesselTarget mooring pointing to deleted clone must be stripped from #10");
                    Assert(!host.ModApi.TryGetPlayer(idModVictim.PlayerId, modId, 1, out _, out _) &&
                           !host.ModApi.TryGetPlayer(idModVictim.PlayerId, modId, 2, out _, out _),
                        "Reset player's ModApi Player state must be pruned on reset-player");
                    PumpAllClients(host, new[] { cPartnerFar }, 8);
                    Assert(cPartnerFar.ReceivedAll.OfType<ModStateDeltaMsg>().Any(m => m.ModId == modId &&
                           m.Entries.Any(e => e.Scope == ModStateScope.Player && e.EntityGuid == idModVictim.PlayerId &&
                                              (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0)),
                        "Expected ModStateDeltaFlags.Deleted broadcast for Public Player mod entry");

                    // Now give FarObserver nested container child inside PlayerBelt, a PlayerHand item, and personal contract cargo,
                    // while owning a primary scene boat.
                    uint beltBag = host.Database.AllocateItemId();
                    uint beltCoin = host.Database.AllocateItemId();
                    uint handItem = host.Database.AllocateItemId();
                    uint contractCargo = host.Database.AllocateItemId();
                    uint observerIdItem = cPartnerFar.Identity.PlayerId == Guid.Empty ? Guid.NewGuid().GetHashCode() > 0 ? 0u : 0u : 0u;
                    _ = observerIdItem;
                    Guid obsPid = cPartnerFar.Identity.PlayerId;
                    Guid b80Id = host.Database.VesselByBoatIndex[90];

                    host.Database.Items[beltBag] = new ItemRecord
                    {
                        ItemId = beltBag, PrefabIndex = 50, Placement = ItemPlacementKind.PlayerBelt, HolderPlayerId = obsPid, SlotKey = 0,
                    };
                    host.Database.Items[beltCoin] = new ItemRecord
                    {
                        ItemId = beltCoin, PrefabIndex = 51, Placement = ItemPlacementKind.Container, ParentItemId = beltBag, VesselId = Guid.Empty,
                    };
                    host.Database.Items[handItem] = new ItemRecord
                    {
                        ItemId = handItem, PrefabIndex = 52, Placement = ItemPlacementKind.PlayerHand, HolderPlayerId = obsPid,
                        LastConfirmedKind = SupportAnchorKind.Vessel, LastConfirmedVesselId = b80Id,
                    };
                    host.Database.Items[contractCargo] = new ItemRecord
                    {
                        ItemId = contractCargo, PrefabIndex = 53, Placement = ItemPlacementKind.VesselDeck, VesselId = b80Id,
                    };
                    Guid contractId = Guid.NewGuid();
                    host.Database.Contracts[contractId] = new ContractRecord
                    {
                        ContractId = contractId, OwnerPlayerId = obsPid, CrewId = host.Database.Players[obsPid].CrewId,
                        IsCrewContract = false, CargoItemIds = new List<uint> { contractCargo },
                    };

                    // Also give Partner +Victim multi-member crew setup: put Partner & FarObserver in one explicit crew where Partner owns #10 (OriginalOwnerPlayerId == idPartner.PlayerId).
                    host.ExecuteAdminCommand("crew create \"" + host.Database.Players[idPartner.PlayerId].Name + "\" TempPair on");
                    host.ExecuteAdminCommand("crew join \"FarObserver\" TempPair");
                    Guid pairCrewId = host.Database.Players[idPartner.PlayerId].CrewId;
                    Assert(boat10.OriginalOwnerPlayerId == idPartner.PlayerId, "Expected #10 OriginalOwnerPlayerId == Partner");

                    // Reset Partner (multi-member crew) -> clears OriginalOwnerPlayerId on #10 without unclaiming #10!
                    host.ExecuteAdminCommand("reset-player \"" + host.Database.Players[idPartner.PlayerId].Name + "\"");
                    Assert(boat10.OwnerCrewId == pairCrewId && boat10.OriginalOwnerPlayerId == Guid.Empty,
                        "Resetting multi-member crew owner must keep #10 in team AND clear OriginalOwnerPlayerId");

                    // Reset FarObserver (now sole member of TempPair owning two scene boats):
                    // must still delete beltBag + nested beltCoin + personal ContractRecord + contractCargo, and clear handItem returned to the deck.
                    string obsReply = host.ExecuteAdminCommand("reset-player \"FarObserver\"");
                    Assert(obsReply.IndexOf("removedClonedBoats=0", StringComparison.Ordinal) >= 0,
                        "Expected no clones on primary boats reset: " + obsReply);
                    Assert(!host.Database.Items.ContainsKey(beltBag) && !host.Database.Items.ContainsKey(beltCoin),
                        "Nested container child inside PlayerBelt must be removed on scene boat reset");
                    Assert(!host.Database.Contracts.ContainsKey(contractId) && !host.Database.Items.ContainsKey(contractCargo),
                        "Reset player's personal ContractRecord and CargoItemIds must be cleaned up");
                    Assert(!host.Database.Items.ContainsKey(handItem),
                        "A hand item returned to the deleted deck must be removed with the boat");
                }

                // Reconnect idModVictim BEFORE crash WITHOUT writing new mod state so WAL replay covers ModStateTransaction -> ResetPlayer -> PlayerCreate.
                using (var cVictimReborn = new TestUdpClient())
                {
                    typeof(TestUdpClient).GetField("Identity").SetValue(cVictimReborn, idModVictim);
                    cVictimReborn.PendingClientModApis = new[] { optResetMod };
                    JoinInteractiveClient(host, port, cfg, cVictimReborn, "VictimReborn",
                        _ => new SpawnSelectMsg { OptionId = 2, Kind = 0, Region = 2 });
                    PumpUntilAll(() => host.PlayingCount == 1, 5000, host, cVictimReborn);
                    cVictimReborn.Net.Stop();
                    PumpUntilAll(() => host.PlayingCount == 0, 5000, host, cVictimReborn);
                }
                host.SimulateCrashDispose();
            }
        }

        // Replay WAL without checkpoint: ModStateScope.Player written before ResetPlayer must remain pruned, AND Partner same-key rejoin+LeaveToSolo cannot hijack #10!
        using (var t2 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t2.Start("127.0.0.1", 0, 16), "reset hardening WAL replay bind failed");
            using (var host2 = new WorldServerHost(worldDir, t2, cfg))
            {
                Assert(!host2.ModApi.TryGetPlayer(idModVictim.PlayerId, modId, 1, out _, out _),
                    "WAL replay after CrewMutation ResetPlayer must prune ModApi Player entries");

                using (var cPartnerReborn = new TestUdpClient())
                using (var cThird = new TestUdpClient())
                {
                    typeof(TestUdpClient).GetField("Identity").SetValue(cPartnerReborn, idPartner);
                    JoinInteractiveClient(host2, t2.BoundPort, cfg, cThird, "ThirdMate",
                        _ => new SpawnSelectMsg { OptionId = 2, Kind = 0, Region = 2 });
                    JoinInteractiveClient(host2, t2.BoundPort, cfg, cPartnerReborn, "PartnerReborn",
                        _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 }, cThird);
                    PumpUntilAll(() => host2.PlayingCount == 2, 5000, host2, cThird, cPartnerReborn);

                    // Give ThirdMate ownership of #10 via crew assign-boat, invite PartnerReborn, then PartnerReborn leaves to solo -> must NOT steal #10!
                    VesselRecord b10Re = host2.Database.Vessels[host2.Database.VesselByBoatIndex[10]];
                    Guid thirdCrew = host2.Database.Players[cThird.Identity.PlayerId].CrewId;
                    host2.ExecuteAdminCommand("crew create ThirdMate ThirdCrew on");
                    host2.ExecuteAdminCommand("crew assign-boat 10 ThirdCrew");
                    host2.ExecuteAdminCommand("crew join PartnerReborn ThirdCrew");
                    Assert(host2.Database.Players[idPartner.PlayerId].CrewId == thirdCrew, "PartnerReborn joined ThirdCrew");
                    cPartnerReborn.Send(new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo });
                    PumpUntilAll(() => host2.Database.Players[idPartner.PlayerId].CrewId != thirdCrew, 5000, host2, cThird, cPartnerReborn);
                    Assert(b10Re.OwnerCrewId == thirdCrew,
                        "Rejoined same-key player leaving team must NOT hijack team boat after OriginalOwnerPlayerId was cleared");
                }
            }
        }

        // 2. SingleCrew treasury preservation across reset-player when earned treasury/fleet exists.
        string singleDir = Path.Combine(tempRoot, "reset-hardening-single");
        var singleCfg = new ServerConfig
        {
            WorldId = "reset-single-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using (var ts = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(ts.Start("127.0.0.1", 0, 16), "single crew reset bind failed");
            using (var hostS = new WorldServerHost(singleDir, ts, singleCfg))
            using (var cSingle = new TestUdpClient())
            {
                ClientIdentity singleId = cSingle.Identity;
                JoinInteractiveClient(hostS, ts.BoundPort, singleCfg, cSingle, "SoleSailor",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                PumpUntilAll(() => hostS.PlayingCount == 1, 5000, hostS, cSingle);

                CrewRecord global = hostS.Database.GetOrCreateGlobalSingleCrew();
                global.Treasury[0] += 1234;
                int expectedGold = global.Treasury[0];

                hostS.ExecuteAdminCommand("reset-player \"SoleSailor\"");
                PumpUntilAll(() => hostS.PlayingCount == 0 && cSingle.WasDisconnected, 5000, hostS, cSingle);
                Assert(global.Treasury[0] == expectedGold && global.StarterGrantClaimed,
                    "Resetting last player in single_crew must preserve GlobalSingleCrew treasury & StarterGrantClaimed when fleet/treasury exist");

                using (var cSingleReborn = new TestUdpClient())
                {
                    typeof(TestUdpClient).GetField("Identity").SetValue(cSingleReborn, singleId);
                    JoinInteractiveClient(hostS, ts.BoundPort, singleCfg, cSingleReborn, "SoleReborn",
                        _ => new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 1 });
                    PumpUntilAll(() => hostS.PlayingCount == 1, 5000, hostS, cSingleReborn);
                    Assert(global.Treasury[0] == expectedGold,
                        "Respawning into single_crew after last-player reset must preserve earned treasury (" + expectedGold + "), got " + global.Treasury[0]);
                }

                // Reset SoleReborn so GlobalSingleCrew is empty while owning #10, then switch to solo_teams and verify DemoteGlobalSingleCrew unclaims #10 cleanly.
                hostS.ExecuteAdminCommand("reset-player \"SoleReborn\"");
                Assert(hostS.Database.Crews[global.CrewId].MemberPlayerIds.Count == 0 &&
                       hostS.Database.Vessels[hostS.Database.VesselByBoatIndex[10]].OwnerCrewId == global.CrewId,
                    "Expected empty GlobalSingleCrew holding #10 prior to mode switch");
                hostS.DrainAndSave();
            }
        }

        var soloSwitchCfg = new ServerConfig
        {
            WorldId = "reset-single-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using (var tsSolo = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tsSolo.Start("127.0.0.1", 0, 16), "single->solo mode switch bind failed");
            using (var hostSolo = new WorldServerHost(singleDir, tsSolo, soloSwitchCfg))
            using (var cSoloAfter = new TestUdpClient())
            {
                VesselRecord boat10After = hostSolo.Database.Vessels[hostSolo.Database.VesselByBoatIndex[10]];
                Assert(boat10After.OwnerCrewId == Guid.Empty && !hostSolo.Database.Crews.Values.Any(c => c.IsGlobalSingleCrew),
                    "Switching empty-member single_crew world to solo_teams must unclaim boats and remove empty global crew");
                JoinInteractiveClient(hostSolo, tsSolo.BoundPort, soloSwitchCfg, cSoloAfter, "SoloClaimer",
                    _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                PumpUntilAll(() => hostSolo.PlayingCount == 1, 5000, hostSolo, cSoloAfter);
                Assert(boat10After.OwnerCrewId == hostSolo.Database.Players[cSoloAfter.Identity.PlayerId].CrewId,
                    "Expected newly joined solo player to claim unclaimed #10 after mode switch");
            }
        }
    }

    private static void TestNativeVesselPrices(string tempRoot)
    {
        var stock = VesselCatalogService.Default;
        // Exact active PurchasableBoat fields in the installed 1.0.3 level24,
        // extracted independently of the server JSON and matched by SaveableObject.sceneIndex.
        var ships = new Dictionary<ushort, int> { [10] = 42, [20] = 75, [30] = 260, [40] = 50,
            [50] = 110, [70] = 333, [80] = 88, [90] = 44 };
        var houses = new Dictionary<ushort, int> { [201] = 300, [202] = 444, [203] = 1300,
            [204] = 170, [205] = 280, [206] = 800 };
        var entries = stock.GetAllVessels();
        Assert(entries.Count == 15 &&
               entries.Count(e => stock.CanBuyShipSceneIndex((ushort)e.SceneIndex)) == ships.Count &&
               entries.Count(e => e.IsHouse) == houses.Count, "Unexpected native seller coverage");
        foreach (var ship in ships)
            Assert(stock.CanBuyShipSceneIndex(ship.Key) && stock.GetShipGoldPrice(ship.Key, int.MaxValue) == ship.Value,
                "Invalid native ship price at #" + ship.Key);
        foreach (var house in houses)
            Assert(stock.IsHouseSceneIndex(house.Key) && stock.GetHouseGoldPrice(house.Key, int.MaxValue) == house.Value,
                "Invalid native house price at #" + house.Key);
        Assert(!stock.CanBuyShipSceneIndex(252) && stock.IsPurchasableShipSceneIndex(252) &&
               stock.DescribeHull(252) == "Cutter" && stock.GetSellRefundGold(252, 6000) == 3000,
            "#252 must retain legacy identity and recorded refunds but reject new stock purchases");
        Assert(stock.GetSellRefundGold(20, 16000) == 8000 && stock.GetSellRefundGold(20, 0) == 37,
            "Existing recorded costs must drive resale refunds; only unpriced records fall back to the current catalogue");
        Assert(stock.GetShipGoldPrice(65000, int.MaxValue) == 2500 &&
               stock.GetHouseGoldPrice(65000, int.MaxValue) == 5000, "A client quote became a fallback price");

        // Shattered Seas ships: the server knows their name and size, the seller sets the price.
        Assert(!stock.TryGetVessel(153, out _) && stock.CanBuyShipSceneIndex(153) && stock.CanBuyShipSceneIndex(160) &&
               stock.DescribeHull(153) == "Veil Piercer" && stock.DescribeHull(160) == "Sh'ba" && stock.DescribeHull(163) == "Boat #163" &&
               stock.GetHullAnchorageClearance(153) == 42f && stock.GetHullAnchorageClearance(160) == 22f &&
               stock.GetHullAnchorageClearance(163) == 18f, "Unexpected facts about a known mod ship");
        var fleet = new WorldDatabase();
        var clippers = new List<Vector3>();
        for (int i = 0; i < 3; i++)
        {
            VesselSpawnPlan plan = VesselSpawnService.PlanPurchaseSpawn(fleet, 153, 2, new Vector3(5534f, 1f, 38970f), Quaternion.identity);
            Assert(!plan.UsedPierBerth && clippers.TrueForAll(p => (p - plan.RealPos).magnitude >= 40f),
                "A 40 m clipper was put at a small pier or across another clipper");
            clippers.Add(plan.RealPos);
            var ship = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = (ushort)(10000 + 10 * i), PrefabIndex = 153, RealPos = plan.RealPos };
            fleet.Vessels[ship.VesselId] = ship;
        }

        string worldDir = Path.Combine(tempRoot, "native-prices-world-override");
        Directory.CreateDirectory(worldDir);
        File.WriteAllText(Path.Combine(worldDir, VesselCatalogService.OverrideFileName),
            "{\"defaults\":{\"defaultHouseMinPriceGold\":625,\"defaultShipPriceGold\":90},\"vessels\":[" +
            "{\"sceneIndex\":201,\"priceGold\":123},{\"sceneIndex\":202,\"minPriceGold\":900}," +
            "{\"sceneIndex\":310,\"isHouse\":true},{\"sceneIndex\":311,\"priceGold\":0}," +
            "{\"sceneIndex\":252,\"allowNewPurchases\":true,\"priceGold\":5050},{\"sceneIndex\":153,\"priceGold\":600}]}");
        var custom = new VesselCatalogService(worldDir);
        Assert(custom.GetShipGoldPrice(153) == 600 && custom.DescribeHull(153) == "Veil Piercer" &&
               custom.GetHullAnchorageClearance(153) == 42f, "A price override dropped the known ship facts");
        Assert(custom.GetHouseGoldPrice(201, int.MaxValue) == 123 && custom.GetHouseGoldPrice(202, int.MaxValue) == 900 &&
               custom.GetHouseGoldPrice(310, int.MaxValue) == 625 && custom.GetShipGoldPrice(311, int.MaxValue) == 90,
            "Explicit operator prices, legacy floor or trusted defaults did not retain precedence");
        Assert(custom.CanBuyShipSceneIndex(252) && custom.GetShipGoldPrice(252, 1) == 5050,
            "Explicitly configured custom hull cannot reactivate a reserved legacy purchase key");
    }

    private static void TestDedicatedShipsHousesStarterSetAndRefit(string tempRoot)
    {
        Assert(WorldPortCatalog.Ports.Length == 32, "Expected 32 ports in WorldPortCatalog");
        Assert(WorldPortCatalog.FindNearestPort(new Vector3(-43634.7f, 0f, -44085.9f), out PortCatalogEntry goldRock, out float grDist) &&
               goldRock.PortIndex == 0 && grDist < 1f, "FindNearestPort failed for Gold Rock City");
        Assert(WorldPortCatalog.FormatLocationHint(new Vector3(-43634.7f, 0f, -44085.9f)) == "at Gold Rock City", "Harbor LocationHint mismatch");
        Assert(WorldPortCatalog.GetSellRefundGold(20, 16000) == 8000, "50% sell refund mismatch");

        string worldDir = Path.Combine(tempRoot, "dedicated-ships-houses-refit");
        var cfg = new ServerConfig
        {
            WorldId = "ships-houses-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        Guid alicePid, aliceCrewId, persistentCloneVid;
        ushort aliceStarterBoatIdx, persistentCloneBoatIdx;

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "ships/houses bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient())
            using (var cB = new TestUdpClient())
            {
                // Join Alice first in Region 0 so she is guaranteed bubble leader for her starter harbor bubble.
                JoinInteractiveClient(host, port, cfg, cA, "Alice", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                });
                PumpUntilAll(() => host.PlayingCount == 1, 5000, host, cA);

                alicePid = cA.Identity.PlayerId;
                PlayerRecord prA = host.Database.Players[alicePid];
                aliceCrewId = prA.CrewId;
                aliceStarterBoatIdx = host.Database.Vessels[host.Database.Crews[aliceCrewId].OwnedVesselIds[0]].BoatIndex;
                Assert(host.Database.TryGetVesselByBoatIndex(aliceStarterBoatIdx, out VesselRecord aliceStarterVr) &&
                       aliceStarterVr.StarterSetPending, "Expected newly spawned starter vessel to have StarterSetPending == true");

                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterSet, TargetBoatIndex = aliceStarterBoatIdx });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindStarterSetGranted && m.Succeeded && m.BoatIndex == aliceStarterBoatIdx),
                    5000, host, cA);
                Assert(!aliceStarterVr.StarterSetPending, "Expected ClaimStarterSet to clear StarterSetPending");

                int grantedCountBeforeDup = cA.ReceivedLifecycles.Count(m => m.Kind == VesselLifecycleStateMsg.KindStarterSetGranted);
                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterSet, TargetBoatIndex = aliceStarterBoatIdx });
                PumpUntilAll(() => !aliceStarterVr.StarterSetPending, 500, host, cA);
                Assert(cA.ReceivedLifecycles.Count(m => m.Kind == VesselLifecycleStateMsg.KindStarterSetGranted) == grantedCountBeforeDup,
                    "Duplicate ClaimStarterSet must be ignored");

                // Join Bob in Region 1 (Emerald) so cross-region broadcasts are exercised too.
                JoinInteractiveClient(host, port, cfg, cB, "Bob", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 1);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 1, VesselId = o.VesselId };
                }, cA);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cA, cB);

                // Credit Gold Lions (currencyIndex = 3).
                long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                OperationReceiptMsg credA = host.Economy.ApplyWalletDeltaExplicit(alicePid, Guid.NewGuid(), 3, 50000, false, wallNow);
                OperationReceiptMsg credB = host.Economy.ApplyWalletDeltaExplicit(cB.Identity.PlayerId, Guid.NewGuid(), 3, 20000, false, wallNow);
                Assert(credA.Status == (byte)OperationReceiptStatus.Applied && credB.Status == (byte)OperationReceiptStatus.Applied, "Gold Lions credit failed");
                int aliceGoldBeforeBuy = prA.Currencies[3];
                string tradeHistory = HistoryFile(tempRoot, "history-trade");
                host.History = new WorldEventHistory(tradeHistory, null);
                host.History.ObserveOwnership(host.Database);

                // Legacy #252 still reserves its index but has no stock seller.
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 252,
                    ExpectedPrice = 5000,
                    SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 100u,
                });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 100u && !m.Succeeded),
                    5000, host, cA, cB);
                Assert(prA.Currencies[3] == aliceGoldBeforeBuy, "Disabled stock seller changed the buyer's balance");

                // Native Sanbuq is 75 Gold regardless of the advertised price sent by a client.
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 20,
                    Region = 0,
                    ExpectedPrice = 1,
                    SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 101u,
                });
                PumpUntilAll(() =>
                    cA.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 101u && m.Succeeded) &&
                    cB.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 0u && m.Succeeded),
                    5000, host, cA, cB);

                VesselLifecycleStateMsg cloneMsg = cA.ReceivedLifecycles.First(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 101u);
                ushort cloneBoatIdx = cloneMsg.BoatIndex;
                Assert(cloneBoatIdx >= WorldDatabase.FirstClonedBoatIndex, "Purchased ship must be allocated cloned boatIndex >= 10000");
                Assert(prA.Currencies[3] == aliceGoldBeforeBuy - 75, "PurchaseCloneVessel must deduct 75 Gold");
                Assert(host.Database.TryGetVesselByBoatIndex(cloneBoatIdx, out VesselRecord cloneVr) && cloneVr.PurchasePriceGold == 75,
                    "Purchased vessel record missing or PurchasePriceGold mismatch");

                // A mod's ship is in no catalogue: its seller names the price.
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 300,
                    ExpectedPrice = 340,
                    SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 110u,
                });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 110u), 5000, host, cA, cB);
                VesselLifecycleStateMsg moddedMsg = cA.ReceivedLifecycles.First(m => m.RequestId == 110u);
                Assert(moddedMsg.Succeeded && host.Database.TryGetVesselByBoatIndex(moddedMsg.BoatIndex, out VesselRecord moddedVr) &&
                    moddedVr.PrefabIndex == 300 && moddedVr.PurchasePriceGold == 340 && prA.Currencies[3] == aliceGoldBeforeBuy - 75 - 340,
                    "A modded ship was refused or sold at another price: " + moddedMsg.ErrorReason);
                // A mod may give a ship away.
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 1317,
                    SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 112u,
                });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m => m.RequestId == 112u), 5000, host, cA, cB);
                Assert(cA.ReceivedLifecycles.First(m => m.RequestId == 112u).Succeeded &&
                    prA.Currencies[3] == aliceGoldBeforeBuy - 75 - 340, "A free modded ship was refused or charged");
                // A mod's house must not become a ship, whatever it costs.
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 640,
                    Region = VesselPurchaseOrHouseRequestMsg.HouseRegion,
                    ExpectedPrice = 10,
                    SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 111u,
                });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m => m.RequestId == 111u), 5000, host, cA, cB);
                Assert(!cA.ReceivedLifecycles.First(m => m.RequestId == 111u).Succeeded, "An unlisted house was sold as a ship");

                // Apply shipyard refit on cloned vessel.
                var refit1 = new RefitStateMsg
                {
                    BoatIndex = cloneBoatIdx,
                    Outcome = RefitOutcome.Applied,
                    Parts = new[] { 1, 2 },
                    CustomColors = new[] { 1, 2, 3, 4, 5 },
                    Sails = new[] { new NetSailConfiguration { Prefab = 4, Mast = 0, Color = 1, Height = 0.25f, MinAngle = -35f, MaxAngle = 35f, Health = 0.9f, ScaleY = 1.1f, ScaleZ = 1.05f } },
                    ModRig = "smoke-rig-v1",
                };
                Assert(host.Economy.ApplyVesselRefit(alicePid, refit1, wallNow + 1), "ApplyVesselRefit failed");
                Assert(cloneVr.HasCustomRig && cloneVr.ModRig == "smoke-rig-v1" && cloneVr.Sails.Length == 1, "Refit fields not applied to VesselRecord");

                // Exclusive house 201 purchase by Alice succeeds; duplicate buy by Bob rejected.
                int goldBeforeHouse = prA.Currencies[3];
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 201,
                    Region = 0,
                    ExpectedPrice = 8000,
                    SpawnPos = Vector3.zero,
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 102u,
                });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync && m.RequestId == 102u && m.Succeeded),
                    5000, host, cA, cB);
                Assert(host.Database.OwnedHouses.TryGetValue(201, out Guid h201Owner) && h201Owner == aliceCrewId, "House 201 owner mismatch");
                Assert(prA.Currencies[3] == goldBeforeHouse - 300, "House 201 must deduct 300 Gold, not the client's quote");

                cB.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 201,
                    Region = 0,
                    ExpectedPrice = 8000,
                    SpawnPos = Vector3.zero,
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 103u,
                });
                PumpUntilAll(() => cB.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync && m.RequestId == 103u && !m.Succeeded),
                    5000, host, cA, cB);

                // SellVessel proximity guard (> 450m rejected) then 50% refund at Gold Rock.
                cloneVr.RealPos = new Vector3(-40000f, 0f, -40000f);
                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.SellVessel, TargetBoatIndex = cloneBoatIdx });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && !m.Succeeded && m.BoatIndex == cloneBoatIdx),
                    5000, host, cA, cB);

                cloneVr.RealPos = new Vector3(-43634.7f, 0f, -44085.9f);
                cloneVr.LinearVel = default(Vector3);
                int goldBeforeSell = prA.Currencies[3];
                cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.SellVessel, TargetBoatIndex = cloneBoatIdx });
                PumpUntilAll(() =>
                    cA.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.Succeeded && m.BoatIndex == cloneBoatIdx) &&
                    cB.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.Succeeded && m.BoatIndex == cloneBoatIdx),
                    5000, host, cA, cB);
                Assert(prA.Currencies[3] == goldBeforeSell + 37, "SellVessel must refund 50% of 75 Gold (37 Gold after truncation)");
                Assert(!host.Database.TryGetVesselByBoatIndex(cloneBoatIdx, out _), "Sold vessel must be removed from Database");
                host.History.ObserveOwnership(host.Database);
                host.History.Flush();
                var traded = HistoryRows(tradeHistory).Where(r => SimpleJson.GetInt(r, "boat", 0) == cloneBoatIdx).ToList();
                Assert(traded.Count(r => (string)r["kind"] == "spawned") == 1 && traded.Count(r => (string)r["kind"] == "removed") == 1, "history of a bought and sold ship: " + Kinds(traded));

                // Purchase second clone + refit + send PlayerCharacterStateMsg, then save checkpoint WST3/PRO3/world_houses and restart.
                cA.Send(new VesselPurchaseOrHouseRequestMsg
                {
                    SceneIndex = 20,
                    Region = 0,
                    ExpectedPrice = 16000,
                    SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                    SpawnRot = Quaternion.identity,
                    ClientRequestId = 104u,
                });
                PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                    m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 104u && m.Succeeded),
                    5000, host, cA, cB);

                VesselLifecycleStateMsg clone2Msg = cA.ReceivedLifecycles.First(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 104u);
                persistentCloneBoatIdx = clone2Msg.BoatIndex;
                persistentCloneVid = clone2Msg.VesselId;
                Assert(host.Economy.ApplyVesselRefit(alicePid, new RefitStateMsg
                {
                    BoatIndex = persistentCloneBoatIdx,
                    Outcome = RefitOutcome.Applied,
                    Parts = new[] { 3, 4 },
                    CustomColors = new[] { 5, 6, 7, 8, 9 },
                    Sails = new[] { new NetSailConfiguration { Prefab = 4, Mast = 0, Color = 2, Height = 0.3f, MinAngle = -30f, MaxAngle = 30f, Health = 0.85f, ScaleY = 1.0f, ScaleZ = 1.0f } },
                    ModRig = "persisted-rig",
                }, wallNow + 2), "Second clone ApplyVesselRefit failed");

                cA.Send(new PlayerCharacterStateMsg
                {
                    Food = 71.5f,
                    FoodDebt = 84f,
                    Water = 63.25f,
                    Sleep = 58f,
                    SleepDebt = 77f,
                    Vitamins = 42f,
                    Protein = 51f,
                    Alcohol = 2.5f,
                    TobaccoWhite = 1.25f,
                    TobaccoGreen = 0.5f,
                    TobaccoBlack = 0.75f,
                    TobaccoBrown = 0.25f,
                    LastVisitedPort = 4,
                    Reputation = new[] { 11, 22, 33, 44, 5, 6, 7, 8 },
                });
                PumpUntilAll(() => Math.Abs(prA.Food - 71.5f) < 0.01f && prA.Reputation != null && prA.Reputation[1] == 22, 5000, host, cA, cB);

                host.DrainAndSave();
            }
        }

        // Reload checkpoint into fresh WorldServerHost to verify WST3 + PRO3 + world_houses persistence.
        using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            Assert(hostReloaded.Database.OwnedHouses.TryGetValue(201, out Guid reloadedHouseOwner) && reloadedHouseOwner == aliceCrewId,
                "Expected house 201 ownership to survive checkpoint restart");
            Assert(hostReloaded.Database.TryGetVesselByBoatIndex(aliceStarterBoatIdx, out VesselRecord starterReloaded) && !starterReloaded.StarterSetPending,
                "Expected StarterSetPending=false to survive WST3 checkpoint restart");
            Assert(hostReloaded.Database.Vessels.TryGetValue(persistentCloneVid, out VesselRecord cloneReloaded) &&
                   cloneReloaded.HasCustomRig &&
                   cloneReloaded.Sails.Length == 1 &&
                   cloneReloaded.PartLayout.SequenceEqual(new[] { 3, 4 }) &&
                   cloneReloaded.ModRig == "persisted-rig",
                "Expected cloned vessel refit fields (HasCustomRig/PartLayout/Sails/ModRig) to survive WST3 restart");
            Assert(hostReloaded.Database.Players.TryGetValue(alicePid, out PlayerRecord aliceReloaded) &&
                   Math.Abs(aliceReloaded.Food - 71.5f) < 0.01f &&
                   Math.Abs(aliceReloaded.Water - 63.25f) < 0.01f &&
                   aliceReloaded.LastVisitedPort == 4 &&
                   aliceReloaded.Reputation != null && aliceReloaded.Reputation[1] == 22,
                "Expected PlayerCharacterState needs, LastVisitedPort, and Reputation to survive PRO3 restart");
        }
    }

    private static void TestThreeSleepersAtSea(string tempRoot)
    {
        var cfg = new ServerConfig
        {
            WorldId = "sleep-at-sea", Port = 0, UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using var transport = new LiteNetLibWorldTransport(10, 10000);
        Assert(transport.Start("127.0.0.1", 0, 16), "sleep-at-sea bind failed");
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        using var alice = new TestUdpClient();
        using var bob = new TestUdpClient();
        using var charlie = new TestUdpClient();
        var clients = new[] { alice, bob, charlie };
        SpawnSelectMsg PickPort(SpawnOptionsMsg _) => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 };
        JoinInteractiveClient(host, transport.BoundPort, cfg, alice, "Alice", PickPort);
        JoinInteractiveClient(host, transport.BoundPort, cfg, bob, "Bob", PickPort, alice);
        JoinInteractiveClient(host, transport.BoundPort, cfg, charlie, "Charlie", PickPort, alice, bob);
        alice.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed });
        bob.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed });
        charlie.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.Afk });
        PumpUntilAll(() => clients.All(c => c.ReceivedWorldClocks.Any(w => w.SleepingCount == 2 &&
            w.AfkCount == 1 && w.WarpActive && w.TimeScale == 4f)), 5000, host, clients);
        float warpStart = alice.ReceivedWorldClocks.First(w => w.WarpActive).GlobalTimeOfDay;
        charlie.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed });
        PumpUntilAll(() => clients.All(c => c.ReceivedWorldClocks.Any(w => w.SleepingCount == 3 &&
            w.EligibleCount == 3 && w.WarpActive && w.TimeScale == 4f)), 5000, host, clients);

        const byte sleeping = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants;
        const byte rested = sleeping | SleepPresenceMsg.Rested;
        alice.Send(new SleepPresenceMsg { Flags = rested });
        bob.Send(new SleepPresenceMsg { Flags = rested });
        charlie.Send(new SleepPresenceMsg { Flags = sleeping });
        float start = host.Database.TimeOfDay;
        PumpAllClients(host, clients, 4 * cfg.TicksPerSecond);
        float expectedHours = 4f * 4f / WorldClockStateMsg.SecondsPerGameHour;
        Assert(Math.Abs((host.Database.TimeOfDay - start + 24f) % 24f - expectedHours) < 0.001f,
            "An unfinished sleeper must keep the whole crew at 4x after four seconds of ticks");
        Assert(clients.All(c => c.ReceivedWorldClocks.Last().WarpActive), "An early sleeper stopped the warp");
        charlie.Send(new SleepPresenceMsg { Flags = rested });
        PumpUntilAll(() => clients.All(c => !c.ReceivedWorldClocks.Last().WarpActive &&
            c.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded &&
                n.Detail == "crew rested")), 5000, host, clients);
        float hours = (alice.ReceivedWorldClocks.Last().GlobalTimeOfDay - warpStart + 24f) % 24f;
        Assert(hours >= expectedHours && hours < 1f, "Unexpected rested crew sleep duration: " + hours);
    }

    private static void TestSleepAfkClockOnsenRecoveryAndFleetManagement(string tempRoot)
    {
        // Phase A: AdminIds / LocationHint privacy, AFK non-blocking sleep warp, world_onsen, and cross-bubble recovery.
        string phaseADir = Path.Combine(tempRoot, "sleep-onsen-recovery");
        using (var cA = new TestUdpClient())
        using (var cB = new TestUdpClient())
        {
            var cfg = new ServerConfig
            {
                WorldId = "sleep-recovery-id",
                Port = 0,
                UseRealStarterWorld = true,
                AllowAllOnlineSleepFastForward = true,
                CrewMode = ServerConfig.CrewModeSoloTeams,
                SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
                AdminIds = new List<string> { cA.Identity.PlayerId.ToString("N") },
            };

            using (var transport = new LiteNetLibWorldTransport(10, 10000))
            {
                Assert(transport.Start("127.0.0.1", 0, 16), "sleep/recovery bind failed");
                int port = transport.BoundPort;

                using (var host = new WorldServerHost(phaseADir, transport, cfg))
                {
                    JoinInteractiveClient(host, port, cfg, cA, "AdminSkipper", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    });
                    JoinInteractiveClient(host, port, cfg, cB, "MateBob", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 1);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 1, VesselId = o.VesselId };
                    }, cA);
                    PumpUntilAll(() =>
                        host.PlayingCount == 2 &&
                        cA.ReceivedCrewRosters.Count > 0 &&
                        cB.ReceivedCrewRosters.Count > 0 &&
                        cA.ReceivedCrewRosters.Last().Members.Length >= 1 &&
                        cA.ReceivedCrewRosters.Last().BoatOwners.Length >= 2,
                        5000, host, cA, cB);

                    ushort aliceBoat = host.Database.Vessels[host.Database.Crews[host.Database.Players[cA.Identity.PlayerId].CrewId].OwnedVesselIds[0]].BoatIndex;
                    ushort bobBoat = host.Database.Vessels[host.Database.Crews[host.Database.Players[cB.Identity.PlayerId].CrewId].OwnedVesselIds[0]].BoatIndex;
                    CrewRosterStateMsg aliceRoster = cA.ReceivedCrewRosters.Last();
                    CrewRosterStateMsg bobRoster = cB.ReceivedCrewRosters.Last();
                    Assert(aliceRoster.ViewerIsAdmin, "Expected Alice in AdminIds to receive ViewerIsAdmin == true");
                    Assert(!bobRoster.ViewerIsAdmin, "Expected Bob not in AdminIds to receive ViewerIsAdmin == false");

                    CrewMemberDto aliceMember = aliceRoster.Members.First(m => m.PlayerId == cA.Identity.PlayerId);
                    BoatCrewOwnerDto aliceBoatDto = aliceRoster.BoatOwners.First(b => b.BoatIndex == aliceBoat);
                    BoatCrewOwnerDto bobBoatDto = aliceRoster.BoatOwners.First(b => b.BoatIndex == bobBoat);
                    Assert(!string.IsNullOrEmpty(aliceMember.LocationHint), "Own crew member must receive LocationHint");
                    Assert(!string.IsNullOrEmpty(aliceBoatDto.LocationHint), "Own crew vessel must receive LocationHint");
                    Assert(string.IsNullOrEmpty(bobBoatDto.LocationHint), "Foreign crew vessel LocationHint must be redacted");

                    string bobId = cB.Identity.PlayerId.ToString("N");
                    Assert(host.ExecuteAdminCommand("op " + bobId).Contains("Granted admin"), "Expected Bob's promotion");
                    PumpUntilAll(() => cB.ReceivedCrewRosters.Last().ViewerIsAdmin, 5000, host, cA, cB);
                    Assert(host.ExecuteAdminCommand("deop " + bobId).Contains("Revoked admin"), "Expected Bob's demotion");
                    PumpUntilAll(() => !cB.ReceivedCrewRosters.Last().ViewerIsAdmin, 5000, host, cA, cB);
                    Assert(cA.ReceivedCrewRosters.Last().ViewerIsAdmin, "Bob's demotion must leave Alice an operator");

                    // Two occupied beds in separate regions. Check both clocks and actual world time.
                    const byte asleep = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants;
                    const byte moored = asleep | SleepPresenceMsg.Timeskip;
                    bool BothSeeClock(int count, float rate) =>
                        new[] { cA, cB }.All(client =>
                        {
                            var clock = client.ReceivedWorldClocks.LastOrDefault();
                            return clock != null && clock.SleepingCount == count && clock.EligibleCount == 2 &&
                                   clock.WarpActive == (rate > 1f) && clock.TimeScale == rate;
                        });

                    cA.Send(new SleepPresenceMsg { Flags = moored | SleepPresenceMsg.Rested });
                    PumpUntilAll(() => BothSeeClock(1, 1f), 5000, host, cA, cB);
                    cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Rested });
                    PumpUntilAll(() => BothSeeClock(2, 1f), 5000, host, cA, cB);
                    cB.Send(new SleepPresenceMsg { Flags = asleep });
                    PumpUntilAll(() => BothSeeClock(2, 4f), 5000, host, cA, cB);
                    cB.Send(new SleepPresenceMsg { Flags = moored });
                    PumpUntilAll(() => BothSeeClock(2, 144f), 5000, host, cA, cB);
                    float startHour = host.Database.TimeOfDay;
                    PumpAllClients(host, new[] { cA, cB }, cfg.TicksPerSecond);
                    float elapsedHours = (host.Database.TimeOfDay - startHour + 24f) % 24f;
                    Assert(Math.Abs(elapsedHours - 144f / WorldClockStateMsg.SecondsPerGameHour) < 0.001f,
                        "144x sleep must advance 144 times the vanilla rate per second of ticks");
                    cB.Send(new SleepPresenceMsg { Flags = 0 });
                    PumpUntilAll(() => BothSeeClock(1, 1f), 5000, host, cA, cB);

                    // Non-blocking AFK sleep warp & WorldClockStateMsg
                    cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants });
                    PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.SleepingCount == 1 && !w.WarpActive), 5000, host, cA, cB);

                    cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.Afk });
                    PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w =>
                        w.WarpActive && w.SleepingCount == 1 && w.EligibleCount == 1 && w.AfkCount == 1 && w.TimeScale == 4f),
                        5000, host, cA, cB);
                    Assert(host.PlayingCount == 2, "AFK player must remain connected during sleep warp");

                    cA.Send(new SleepPresenceMsg { Flags = 0 });
                    cB.Send(new SleepPresenceMsg { Flags = 0 });
                    PumpUntilAll(() => cA.ReceivedWorldClocks.Last().WarpActive == false, 5000, host, cA, cB);

                    // world_onsen unlock sync & sidecar persistence
                    cA.Send(new SleepRequestMsg
                    {
                        RequestId = 7u,
                        Phase = SleepPhase.Awake,
                        Address = new SleepAddress { Source = SleepSource.Onsen, Path = "Emerald/Onsen_1" },
                    });
                    PumpUntilAll(() =>
                        cB.ReceivedSleepStates.Any(s => s.EntranceCommitted && s.Entrance != null && s.Entrance.Path == "Emerald/Onsen_1") &&
                        host.Database.Sidecars.ContainsKey("world_onsen"),
                        5000, host, cA, cB);

                    // Cross-bubble RecoverVesselRequestMsg (foreign rejection + owner recovery to Dragon Cliffs)
                    Assert(host.Database.TryGetVesselByBoatIndex(aliceBoat, out VesselRecord aliceVr), "Alice vessel missing");
                    aliceVr.RealPos = new Vector3(0f, 0f, 0f);
                    aliceVr.WaterLevel = 0.6f;
                    aliceVr.AnchorSet = false;

                    cB.Send(new RecoverVesselRequestMsg
                    {
                        Mode = RecoverVesselRequestMsg.ModePlayerAndVessel,
                        BoatIndex = aliceBoat,
                        DestinationPortIndex = 9,
                        ClientRequestId = 76u,
                    });
                    PumpUntilAll(() => cB.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.RequestId == 76u && !m.Succeeded),
                        5000, host, cA, cB);

                    using (host.Events.Subscribe<SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent>(e =>
                        e.Verdict = SailwindCoop.Server.Contracts.PluginHookVerdict.Deny("no-recovery")))
                    {
                        var beforeGeneration = aliceVr.Generation;
                        var beforeSupport = host.Database.Players[cA.Identity.PlayerId].SupportPos;
                        cA.Send(new RecoverVesselRequestMsg
                        {
                            Mode = RecoverVesselRequestMsg.ModePlayerAndVessel, BoatIndex = aliceBoat,
                            DestinationPortIndex = 9, ClientRequestId = 177u,
                        });
                        PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                            m.RequestId == 177u && !m.Succeeded && m.ErrorReason == "no-recovery"), 5000, host, cA, cB);
                        Assert(aliceVr.Generation == beforeGeneration && aliceVr.WaterLevel == 0.6f &&
                               aliceVr.RealPos == Vector3.zero && host.Database.Players[cA.Identity.PlayerId].SupportPos == beforeSupport,
                            "Denied recovery must not change vessel or player");
                    }

                    cA.Send(new RecoverVesselRequestMsg
                    {
                        Mode = RecoverVesselRequestMsg.ModePlayerAndVessel,
                        BoatIndex = aliceBoat,
                        DestinationPortIndex = 9,
                        ClientRequestId = 77u,
                    });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.RequestId == 77u && m.Succeeded && m.BoatIndex == aliceBoat),
                        5000, host, cA, cB);

                    Assert(WorldPortCatalog.FindNearestPort(aliceVr.RealPos, out PortCatalogEntry recPort, out float recDist) &&
                           recPort.PortIndex == 9 && recDist < 500f,
                        "Expected recovered vessel placed near Dragon Cliffs (Port 9)");
                    Assert(aliceVr.NeedsInitialDockMooring && !aliceVr.AnchorSet && aliceVr.WaterLevel == 0f,
                        "Recovered vessel must moor at free pier berth and bail bilge water");

                    host.DrainAndSave();
                }
            }

            using (var hostOnsenReload = new WorldServerHost(phaseADir, new NullTransport(), cfg))
            {
                Assert(hostOnsenReload.Database.Sidecars.ContainsKey("world_onsen"),
                    "Expected world_onsen sidecar to persist across checkpoint restart");
            }
        }

        // Phase B: WithdrawFromTreasury, RenameVessel, TransferVesselToCrew, status/WorldView, CLI rename-boat, and crash WAL replay.
        string walDir = Path.Combine(tempRoot, "fleet-treasury-wal");
        var walCfg = new ServerConfig
        {
            WorldId = "fleet-wal-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        Guid wAlicePid, wBobPid, sunRunnersCrewId, bobCrewId;
        ushort secondBoatIdx;
        int expectedAliceReserve0;

        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "fleet wal bind failed");
            int port = t.BoundPort;
            var hostWal = new WorldServerHost(walDir, t, walCfg);
            try
            {
                var plugin = new SmokeV3CrewObserverPlugin();
                hostWal.RegisterServerPlugin(plugin);

                using (var wA = new TestUdpClient())
                using (var wB = new TestUdpClient())
                {
                    JoinInteractiveClient(hostWal, port, walCfg, wA, "FleetAlice", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    });
                    JoinInteractiveClient(hostWal, port, walCfg, wB, "FleetBob", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 1);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 1, VesselId = o.VesselId };
                    }, wA);
                    PumpUntilAll(() => hostWal.PlayingCount == 2, 5000, hostWal, wA, wB);

                    wAlicePid = wA.Identity.PlayerId;
                    wBobPid = wB.Identity.PlayerId;
                    bobCrewId = hostWal.Database.Players[wBobPid].CrewId;

                    // Credit Gold[3] and buy a 2nd Dhow clone so Alice's crew owns 2 vessels (TransferCrewVessel requires >= 2).
                    long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    Assert(hostWal.Economy.ApplyWalletDeltaExplicit(wAlicePid, Guid.NewGuid(), 3, 10000, false, wallNow).Status == (byte)OperationReceiptStatus.Applied,
                        "Gold credit failed");
                    wA.Send(new VesselPurchaseOrHouseRequestMsg
                    {
                        SceneIndex = 10,
                        Region = 0,
                        ExpectedPrice = 2500,
                        SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                        SpawnRot = Quaternion.identity,
                        ClientRequestId = 201u,
                    });
                    PumpUntilAll(() => wA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 201u && m.Succeeded),
                        5000, hostWal, wA, wB);
                    secondBoatIdx = wA.ReceivedLifecycles.First(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == 201u).BoatIndex;

                    // Form explicit team "SunRunners" (SharedTreasury), deposit 250 Al'Ankh currency, then withdraw 100 back to PersonalReserve.
                    wA.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "SunRunners", BoolArg = true });
                    PumpUntilAll(() =>
                    {
                        PlayerRecord ap = hostWal.Database.Players[wAlicePid];
                        return hostWal.Database.Crews.TryGetValue(ap.CrewId, out CrewRecord cr) && cr.Name == "SunRunners" && cr.UseSharedTreasury;
                    }, 5000, hostWal, wA, wB);

                    PlayerRecord alicePr = hostWal.Database.Players[wAlicePid];
                    sunRunnersCrewId = alicePr.CrewId;
                    CrewRecord sunCrew = hostWal.Database.Crews[sunRunnersCrewId];
                    if (alicePr.PersonalReserve[0] < 250)
                        hostWal.Economy.ApplyWalletDeltaExplicit(wAlicePid, Guid.NewGuid(), 0, 500, false, wallNow + 1);
                    PumpUntilAll(() => alicePr.PersonalReserve[0] >= 250, 5000, hostWal, wA, wB);

                    int preTreasury0 = sunCrew.Treasury[0];
                    wA.Send(new CrewActionRequestMsg { Action = CrewActionKind.DepositToTreasury, CurrencyRegion = 0, Amount = 250 });
                    PumpUntilAll(() => sunCrew.Treasury[0] == preTreasury0 + 250, 5000, hostWal, wA, wB);

                    int reserveBeforeWithdraw = alicePr.PersonalReserve[0];
                    wA.Send(new CrewActionRequestMsg { Action = CrewActionKind.WithdrawFromTreasury, CurrencyRegion = 0, Amount = 100 });
                    PumpUntilAll(() => sunCrew.Treasury[0] == preTreasury0 + 150 && alicePr.PersonalReserve[0] == reserveBeforeWithdraw + 100,
                        5000, hostWal, wA, wB);
                    expectedAliceReserve0 = alicePr.PersonalReserve[0];

                    // Rename 2nd vessel via network CrewActionKind.RenameVessel & inspect status + ServerPlugin WorldView.
                    wA.Send(new CrewActionRequestMsg { Action = CrewActionKind.RenameVessel, TargetBoatIndex = secondBoatIdx, TextArg = "Sun Chaser" });
                    PumpUntilAll(() =>
                        hostWal.Database.TryGetVesselByBoatIndex(secondBoatIdx, out VesselRecord vrCheck) &&
                        vrCheck.CustomName == "Sun Chaser" &&
                        wA.ReceivedCrewRosters.Last().BoatOwners.Any(b => b.BoatIndex == secondBoatIdx && b.VesselName == "Sun Chaser"),
                        5000, hostWal, wA, wB);

                    string statusJson = hostWal.ExecuteAdminCommand("status --json");
                    Assert(statusJson.Contains("Sun Chaser"), "status --json missing renamed boat CustomName");
                    VesselWorldSnapshot worldSnap = plugin.Context.World.GetVessels().First(v => v.BoatIndex == secondBoatIdx);
                    Assert(worldSnap.CustomName == "Sun Chaser" && worldSnap.OwnerCrewName == "SunRunners",
                        "ServerPlugin World.GetVessels() missing CustomName or OwnerCrewName");

                    // Transfer 2nd vessel to Bob's crew via network CrewActionKind.TransferVesselToCrew.
                    wA.Send(new CrewActionRequestMsg
                    {
                        Action = CrewActionKind.TransferVesselToCrew,
                        TargetBoatIndex = secondBoatIdx,
                        TargetPlayerId = wBobPid,
                    });
                    PumpUntilAll(() =>
                        hostWal.Database.TryGetVesselByBoatIndex(secondBoatIdx, out VesselRecord vrT) &&
                        vrT.OwnerCrewId == bobCrewId,
                        5000, hostWal, wA, wB);

                    // Admin console CLI rename-boat on solo_teams host.
                    string cliOut = hostWal.ExecuteAdminCommand("crew rename-boat " + secondBoatIdx + " \"Harbor Queen\"");
                    Assert(cliOut.Contains("Harbor Queen"), "CLI crew rename-boat failed: " + cliOut);
                    Assert(hostWal.Database.TryGetVesselByBoatIndex(secondBoatIdx, out VesselRecord renamedVr) && renamedVr.CustomName == "Harbor Queen",
                        "Database CustomName not updated after CLI crew rename-boat");
                }
            }
            finally
            {
                hostWal.SimulateCrashDispose();
            }
        }

        // Crash WAL replay verification (without DrainAndSave).
        using (var hostWalReplayed = new WorldServerHost(walDir, new NullTransport(), walCfg))
        {
            Assert(hostWalReplayed.Database.Crews.TryGetValue(sunRunnersCrewId, out CrewRecord replayedSunCrew) &&
                   replayedSunCrew.Treasury[0] == 150,
                "Expected Deposit/WithdrawFromTreasury WAL replay to leave Treasury[0] == 150");
            Assert(hostWalReplayed.Database.Players.TryGetValue(wAlicePid, out PlayerRecord replayedAlice) &&
                   replayedAlice.PersonalReserve[0] == expectedAliceReserve0,
                "Expected PersonalReserve after WithdrawFromTreasury to survive WAL replay");
            Assert(hostWalReplayed.Database.TryGetVesselByBoatIndex(secondBoatIdx, out VesselRecord replayedVr) &&
                   replayedVr.OwnerCrewId == bobCrewId &&
                   replayedVr.CustomName == "Harbor Queen",
                "Expected TransferCrewVessel and RenameCrewVessel to survive crash WAL replay");
        }

        // Phase C: crew rename-boat works in single_crew mode while team mutations stay disabled.
        string singleDir = Path.Combine(tempRoot, "single-crew-rename");
        var singleCfg = new ServerConfig
        {
            WorldId = "single-rename-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using (var tSc = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tSc.Start("127.0.0.1", 0, 16), "single_crew rename bind failed");
            using (var hostSc = new WorldServerHost(singleDir, tSc, singleCfg))
            using (var cSc = new TestUdpClient())
            {
                JoinInteractiveClient(hostSc, tSc.BoundPort, singleCfg, cSc, "SingleCaptain", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                });
                PumpUntilAll(() => hostSc.PlayingCount == 1, 5000, hostSc, cSc);
                ushort scBoat = hostSc.Database.Vessels.Values.First().BoatIndex;

                string scRenameOut = hostSc.ExecuteAdminCommand("crew rename-boat " + scBoat + " \"Lone Star\"");
                Assert(scRenameOut.Contains("Lone Star") &&
                       hostSc.Database.TryGetVesselByBoatIndex(scBoat, out VesselRecord scVr) &&
                       scVr.CustomName == "Lone Star",
                    "crew rename-boat failed in single_crew mode: " + scRenameOut);

                string scBlocked = hostSc.ExecuteAdminCommand("crew create SingleCaptain SomeTeam");
                Assert(scBlocked.Contains("single_crew"), "Expected crew create blocked in single_crew mode: " + scBlocked);
            }
        }
    }

    private static void TestCycle1DedicatedGameplayHardening(string tempRoot)
    {
        // Phase A: Refit lease/crew anti-spoof, NaN/bounds validation, shared-harbour StarterSet claim,
        // JoinBootstrapCodec v3 house crew IDs, house crew migration, cross-bubble recovery handover/mooring cleanup,
        // long player-name truncation, and live bubble-leader SpawnObject/ItemState/DespawnObject WAL persistence.
        string phaseADir = Path.Combine(tempRoot, "cycle1-dedicated-hardening-a");
        var cfgA = new ServerConfig
        {
            WorldId = "cycle1-hardening-world",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        Guid alicePid, bobPid;
        Guid bobCrewId = Guid.Empty;
        ClientIdentity idAlice;
        int expectedPhaseBGold3 = 0;
        ushort persistedAliceBoat = 0;
        Guid persistedAliceVesselId = Guid.Empty;
        uint persistedItemId = 980001u;
        uint despawnedItemId = 980002u;

        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "cycle1 bind failed");
            int port = t.BoundPort;
            var host = new WorldServerHost(phaseADir, t, cfgA);
            try
            {
                using (var cA = new TestUdpClient())
                using (var cB = new TestUdpClient())
                {
                    JoinInteractiveClient(host, port, cfgA, cA, "CaptainAliceWithAnExtraordinarilyLongNameExceedingFortyCharacters", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    });
                    // Bob also starts at Region 0 -> shares Al'Ankh bubble with Alice as leader.
                    JoinInteractiveClient(host, port, cfgA, cB, "MateBob", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    }, cA);
                    PumpUntilAll(() => host.PlayingCount == 2 && cA.AssignedNetId != 0u && cB.AssignedNetId != 0u, 5000, host, cA, cB);

                    alicePid = cA.Identity.PlayerId;
                    idAlice = cA.Identity;
                    bobPid = cB.Identity.PlayerId;
                    expectedPhaseBGold3 = host.Database.Players[alicePid].Currencies[3] +
                                          host.Database.Players[bobPid].Currencies[3] +
                                          25000 - 444 - 42 + 21; // house #202, Dhow, then its truncated half-refund
                    Guid aliceCrewId = host.Database.Players[alicePid].CrewId;
                    bobCrewId = host.Database.Players[bobPid].CrewId;
                    ushort aliceBoat = host.Database.Vessels[host.Database.Crews[aliceCrewId].OwnedVesselIds[0]].BoatIndex;
                    persistedAliceBoat = aliceBoat;
                    persistedAliceVesselId = host.Database.Crews[aliceCrewId].OwnedVesselIds[0];
                    ushort bobBoat = host.Database.Vessels[host.Database.Crews[bobCrewId].OwnedVesselIds[0]].BoatIndex;

                    // 1. Shared-harbour ClaimStarterSet by current bubble leader for the other player's starter boat succeeds.
                    TestUdpClient leaderClient = host.Database.Players.TryGetValue(bobPid, out _) && cB.LeaderNetId == cB.AssignedNetId ? cB : cA;
                    ushort otherStarterBoat = leaderClient == cA ? bobBoat : aliceBoat;
                    VesselRecord otherVr = host.Database.Vessels[host.Database.Vessels.Values.First(v => v.BoatIndex == otherStarterBoat).VesselId];
                    Assert(otherVr.StarterSetPending, "Expected other player's starter vessel to start with StarterSetPending=true");
                    leaderClient.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterSet, TargetBoatIndex = otherStarterBoat });
                    PumpUntilAll(() => !otherVr.StarterSetPending &&
                        leaderClient.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindStarterSetGranted && m.Succeeded && m.BoatIndex == otherStarterBoat),
                        5000, host, cA, cB);
                    Assert(host.Database.TryGetVesselByBoatIndex(bobBoat, out VesselRecord bobVr), "Expected Bob starter vessel");

                    // 2. Refit crew ownership, lease anti-spoof, NaN/bounds validation, and Generation bump.
                    TestUdpClient nonOwner = otherStarterBoat == bobBoat ? cA : cB;
                    TestUdpClient ownerClient = otherStarterBoat == bobBoat ? cB : cA;
                    Assert(!host.Economy.ApplyVesselRefit(alicePid, new RefitStateMsg
                    {
                        BoatIndex = aliceBoat,
                        Outcome = RefitOutcome.Applied,
                        HullDamage = float.NaN,
                    }, 1001L), "NaN HullDamage refit must be rejected");

                    uint ownerGenBeforeRefit = otherVr.Generation;
                    // Cross-crew RefitRequest from non-owner must be rejected and never lease refit on owner's boat.
                    nonOwner.Send(new RefitRequestMsg
                    {
                        BoatIndex = otherStarterBoat,
                        Requester = nonOwner.AssignedNetId,
                        RequestId = 500u,
                        Parts = new[] { 9, 8 },
                    });
                    PumpAllClients(host, new[] { cA, cB }, 10);
                    Assert(otherVr.Generation == ownerGenBeforeRefit,
                        "Cross-crew RefitRequest must not apply");

                    // Unleased RefitState from non-owner bubble leader without owner RefitRequest must be rejected.
                    if (leaderClient != ownerClient)
                    {
                        leaderClient.Send(new RefitStateMsg
                        {
                            BoatIndex = otherStarterBoat,
                            Outcome = RefitOutcome.Applied,
                            Parts = new[] { 9, 8 },
                        });
                        PumpAllClients(host, new[] { cA, cB }, 10);
                        Assert(otherVr.Generation == ownerGenBeforeRefit,
                            "Unleased non-owner RefitStateMsg must not apply");
                    }

                    // Authorized owner RefitRequest grants 15s refit lease -> leader RefitState applies and increments Generation.
                    ownerClient.Send(new RefitRequestMsg
                    {
                        BoatIndex = otherStarterBoat,
                        Requester = ownerClient.AssignedNetId,
                        RequestId = 501u,
                        Parts = new[] { 2, 1 },
                        CustomColors = new[] { 1, 2, 3, 4, 5 },
                    });
                    PumpAllClients(host, new[] { cA, cB }, 10);
                    leaderClient.Send(new RefitStateMsg
                    {
                        BoatIndex = otherStarterBoat,
                        Requester = ownerClient.AssignedNetId,
                        RequestId = 501u,
                        Generation = ownerGenBeforeRefit + 1u,
                        Outcome = RefitOutcome.Applied,
                        Parts = new[] { 2, 1 },
                        CustomColors = new[] { 1, 2, 3, 4, 5 },
                    });
                    PumpUntilAll(() => otherVr.Generation == ownerGenBeforeRefit + 1,
                        5000, host, cA, cB);

                    // 3. Exclusive house ownership AllPurchasedHouseCrewIds bootstrap + Join/Leave house migration.
                    long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    host.Economy.ApplyWalletDeltaExplicit(alicePid, Guid.NewGuid(), 3, 25000, false, nowMs);
                    cA.Send(new VesselPurchaseOrHouseRequestMsg
                    {
                        SceneIndex = 202,
                        Region = 0,
                        ExpectedPrice = 8000,
                        SpawnPos = Vector3.zero,
                        SpawnRot = Quaternion.identity,
                        ClientRequestId = 502u,
                    });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync && m.Succeeded && m.RequestId == 502u),
                        5000, host, cA, cB);

                    JoinBootstrapData bs = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(bobPid, host.Database.ServerTick, fullWorldExport: false));
                    int idx202 = Array.IndexOf(bs.AllPurchasedHouses, (ushort)202);
                    Assert(idx202 >= 0 && bs.AllPurchasedHouseCrewIds != null && bs.AllPurchasedHouseCrewIds[idx202] == aliceCrewId,
                        "JoinBootstrapData must encode AllPurchasedHouseCrewIds matching house owner crew");

                    // Bob creates team, Alice joins Bob's crew -> house 202 migrates to Bob's crew.
                    cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.CreateOrRename, TextArg = "HouseCrew", BoolArg = true });
                    PumpUntilAll(() => host.Database.Crews[bobCrewId].Name == "HouseCrew", 5000, host, cA, cB);
                    cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = alicePid });
                    PumpUntilAll(() => cA.ReceivedCrewRosters.Any(r => r.PendingInvites != null && r.PendingInvites.Any(i => i.CrewId == bobCrewId)), 5000, host, cA, cB);
                    uint inviteId = cA.ReceivedCrewRosters
                        .SelectMany(r => r.PendingInvites ?? Array.Empty<CrewInviteDto>())
                        .Last(i => i.CrewId == bobCrewId).InviteId;
                    cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = inviteId });
                    PumpUntilAll(() => host.Database.Players[alicePid].CrewId == bobCrewId, 5000, host, cA, cB);
                    Assert(host.Database.OwnedHouses.TryGetValue(202, out Guid h202CrewAfterJoin) && h202CrewAfterJoin == bobCrewId,
                        "Sole owner joining another crew must migrate exclusive house to destination crew");

                    // Bob leaves to solo while Alice remains -> house 202 remains with Alice's crew (original buyer stays).
                    cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.LeaveToSolo });
                    PumpUntilAll(() => host.Database.Players[bobPid].CrewId != bobCrewId, 5000, host, cA, cB);
                    Assert(host.Database.OwnedHouses.TryGetValue(202, out Guid h202AfterBobLeaves) && h202AfterBobLeaves == bobCrewId,
                        "Exclusive house must remain with Alice's crew when non-buyer leaves");

                    // 4. Handover cancellation, incoming IsVesselTarget mooring strip, Generation bump, and SuppressPoseUpdates on RecoverVesselRequest.
                    VesselRecord aliceVr = host.Database.Vessels[host.Database.Crews[host.Database.Players[alicePid].CrewId].OwnedVesselIds[0]];
                    bobVr.Moorings.Add(new MooringLinkDto
                    {
                        MooringIndex = 0,
                        IsActive = true,
                        IsVesselTarget = true,
                        TargetBoatIndex = aliceBoat,
                        SpringLength = 3f,
                    });
                    host.Handovers.BeginHandover(aliceBoat, aliceVr.VesselId, 1, 2, cA.AssignedNetId, cB.AssignedNetId, nowMs);
                    Assert(host.Handovers.ActiveCount == 1, "Expected handover seeded before recovery");

                    // Recover own boat -> verify handover cancelled, incoming IsVesselTarget moorings stripped, Generation bumped, SuppressPoseUpdates armed.
                    uint genBeforeRecovery = aliceVr.Generation;
                    cA.Send(new RecoverVesselRequestMsg
                    {
                        Mode = RecoverVesselRequestMsg.ModePlayerAndVessel,
                        BoatIndex = aliceBoat,
                        DestinationPortIndex = 0,
                        ClientRequestId = 503u,
                    });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.RequestId == 503u && m.Succeeded),
                        5000, host, cA, cB);
                    Assert(!host.Handovers.HasActiveHandover(aliceBoat), "Vessel recovery must cancel active handover");
                    Assert(!bobVr.Moorings.Any(m => m != null && m.IsVesselTarget && m.TargetBoatIndex == aliceBoat),
                        "Vessel recovery must strip incoming IsVesselTarget moorings on other boats");
                    Assert(aliceVr.Generation > genBeforeRecovery && aliceVr.SuppressPoseUpdatesUntilLogicMs > 0L,
                        "Vessel recovery must bump Generation and arm SuppressPoseUpdatesUntilLogicMs");

                    // Verify stale BoatState during SuppressPoseUpdatesUntilLogicMs window cannot overwrite recovered pose.
                    Vector3 recoveredPos = aliceVr.RealPos;
                    TestUdpClient aliceLeader = (cA.BubbleId == aliceVr.AssignedBubbleId && cA.LeaderNetId == cA.AssignedNetId)
                        ? cA
                        : ((cB.BubbleId == aliceVr.AssignedBubbleId && cB.LeaderNetId == cB.AssignedNetId) ? cB : cA);
                    aliceLeader.Send(new BoatStateMsg
                    {
                        NetId = aliceLeader.AssignedNetId,
                        BoatIndex = aliceBoat,
                        Tick = 999L,
                        RealPos = new Vector3(12345f, 0f, -12345f),
                        Rot = Quaternion.identity,
                    });
                    PumpAllClients(host, new[] { cA, cB }, 10);
                    Assert((aliceVr.RealPos - recoveredPos).sqrMagnitude < 1f,
                        "Stale pre-recovery BoatState must not overwrite recovered vessel pose");

                    // 5. Bubble-leader live item Spawn/ItemState/Despawn WAL persistence.
                    TestUdpClient itemLeader = (cA.BubbleId == aliceVr.AssignedBubbleId && cA.LeaderNetId == cA.AssignedNetId)
                        ? cA
                        : ((cB.BubbleId == aliceVr.AssignedBubbleId && cB.LeaderNetId == cB.AssignedNetId) ? cB : cA);
                    itemLeader.Send(new SpawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item,
                        InstanceId = (int)persistedItemId,
                        PrefabIndex = 55,
                        Frame = CoordFrame.World,
                        BoatIndex = 0,
                        Pos = new Vector3(-43630f, 1.5f, -44080f),
                        Rot = Quaternion.identity,
                        Vel = Vector3.zero,
                    });
                    itemLeader.Send(new SpawnObjectMsg
                    {
                        Kind = (byte)NetObjKind.Item,
                        InstanceId = (int)despawnedItemId,
                        PrefabIndex = 56,
                        Frame = CoordFrame.World,
                        BoatIndex = 0,
                        Pos = new Vector3(-43631f, 1.5f, -44081f),
                        Rot = Quaternion.identity,
                        Vel = Vector3.zero,
                    });
                    PumpUntilAll(() => host.Database.Items.ContainsKey(persistedItemId) && host.Database.Items.ContainsKey(despawnedItemId),
                        5000, host, cA, cB);

                    itemLeader.Send(new ItemStateMsg
                    {
                        InstanceId = (int)persistedItemId,
                        PrefabIndex = 55,
                        Frame = CoordFrame.Boat,
                        BoatIndex = aliceBoat,
                        Pos = new Vector3(0.4f, 0.9f, -1.2f),
                        Rot = Quaternion.identity,
                        Health = 64.5f,
                        Amount = 2f,
                        Sold = true,
                        Nailed = true,
                        Attached = true,
                    });
                    itemLeader.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)despawnedItemId });
                    PumpUntilAll(() =>
                        host.Database.Items.TryGetValue(persistedItemId, out ItemRecord ir) &&
                        ir.Placement == ItemPlacementKind.VesselDeck &&
                        ir.VesselId == aliceVr.VesselId &&
                        ir.Nailed &&
                        host.Database.Items.TryGetValue(despawnedItemId, out ItemRecord dir) &&
                        dir.Placement == ItemPlacementKind.Tombstone,
                        5000, host, cA, cB);
                    // 6. Deposit to shared HouseCrew treasury, purchase + sell cloned vessel, UnlockOnsen before crash WAL replay.
                    cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.DepositToTreasury, CurrencyRegion = 3, Amount = 5000 });
                    PumpUntilAll(() => host.Database.Crews[bobCrewId].Treasury[3] == 5000, 5000, host, cA, cB);

                    cA.Send(new VesselPurchaseOrHouseRequestMsg
                    {
                        SceneIndex = 10,
                        Region = 0,
                        ExpectedPrice = 2500,
                        SpawnPos = new Vector3(-43634.7f, 0f, -44085.9f),
                        SpawnRot = Quaternion.identity,
                        ClientRequestId = 504u,
                    });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.Succeeded && m.RequestId == 504u),
                        5000, host, cA, cB);
                    ushort walCloneBoat = cA.ReceivedLifecycles.First(m => m.RequestId == 504u).BoatIndex;

                    int treasuryBeforeSell = host.Database.Crews[bobCrewId].Treasury[3];
                    cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.SellVessel, TargetBoatIndex = walCloneBoat });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.Succeeded && m.BoatIndex == walCloneBoat),
                        5000, host, cA, cB);
                    Assert(host.Database.Crews[bobCrewId].Treasury[3] == treasuryBeforeSell + 21,
                        "Expected 50% refund on sold clone vessel into shared crew treasury");

                    cA.Send(new SleepRequestMsg
                    {
                        RequestId = 505u,
                        Phase = SleepPhase.Awake,
                        Address = new SleepAddress { Source = SleepSource.Onsen, Path = "AlAnkh/Onsen_WAL" },
                    });
                    PumpUntilAll(() => host.Database.Sidecars.ContainsKey("world_onsen"), 5000, host, cA, cB);
                }
            }
            finally
            {
                host.SimulateCrashDispose();
            }
        }

        // Phase B: Replay WAL under switched CrewMode, reconnect returning client, persist live bubble items via DrainAndSave().
        var cfgSwitched = new ServerConfig
        {
            WorldId = "cycle1-hardening-world",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSingleCrew,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };
        using (var tB = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(tB.Start("127.0.0.1", 0, 16), "cycle1 phaseB bind failed");
            int portB = tB.BoundPort;
            using (var replayedHost = new WorldServerHost(phaseADir, tB, cfgSwitched))
            using (var cA2 = new TestUdpClient())
            {
                Assert(replayedHost.Database.OwnedHouses.ContainsKey(202), "House 202 must survive crash WAL replay");
                Assert(replayedHost.Database.Sidecars.TryGetValue("world_onsen", out byte[] onsenSidecar) &&
                       Encoding.UTF8.GetString(onsenSidecar).Contains("AlAnkh/Onsen_WAL"),
                    "WAL UnlockOnsen must survive crash WAL replay");
                Assert(replayedHost.Database.Players.TryGetValue(alicePid, out PlayerRecord replayedAlice) &&
                       replayedAlice.PersonalReserve[3] == 0 &&
                       replayedHost.Database.Crews.TryGetValue(replayedAlice.CrewId, out CrewRecord replayedGlobalCrew) &&
                       replayedGlobalCrew.IsGlobalSingleCrew &&
                       replayedGlobalCrew.UseSharedTreasury &&
                       replayedGlobalCrew.Treasury[3] == expectedPhaseBGold3 &&
                       replayedHost.Database.OwnedHouses[202] == replayedGlobalCrew.CrewId,
                    "Expected deterministic WAL wallet/house replay after CrewMode switch to single_crew (treasury=" +
                    (replayedHost.Database.Players.TryGetValue(alicePid, out PlayerRecord dbgAlice) &&
                     replayedHost.Database.Crews.TryGetValue(dbgAlice.CrewId, out CrewRecord dbgCrew)
                        ? dbgCrew.Treasury[3].ToString() : "missing") +
                    ", expected=" + expectedPhaseBGold3 + ")");

                typeof(TestUdpClient).GetField("Identity").SetValue(cA2, idAlice);
                JoinReturningClient(replayedHost, portB, cfgSwitched, cA2, "Alice");
                PumpUntilAll(() => replayedHost.PlayingCount == 1 && cA2.AssignedNetId != 0u, 5000, replayedHost, cA2);

                uint cpItemId = 980011u;
                uint cpDespawnedId = 980012u;
                Vector3 phaseBShoreBase = replayedHost.Database.Vessels[persistedAliceVesselId].RealPos;
                cA2.Send(new SpawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item,
                    InstanceId = (int)cpItemId,
                    PrefabIndex = 57,
                    Frame = CoordFrame.World,
                    BoatIndex = 0,
                    Pos = phaseBShoreBase + new Vector3(4f, 1.5f, 4f),
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                });
                cA2.Send(new SpawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item,
                    InstanceId = (int)cpDespawnedId,
                    PrefabIndex = 58,
                    Frame = CoordFrame.World,
                    BoatIndex = 0,
                    Pos = phaseBShoreBase + new Vector3(5f, 1.5f, 5f),
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                });
                PumpUntilAll(() => replayedHost.Database.Items.ContainsKey(cpItemId) && replayedHost.Database.Items.ContainsKey(cpDespawnedId),
                    5000, replayedHost, cA2);

                cA2.Send(new ItemStateMsg
                {
                    InstanceId = (int)cpItemId,
                    PrefabIndex = 57,
                    Frame = CoordFrame.Boat,
                    BoatIndex = persistedAliceBoat,
                    Pos = new Vector3(0.5f, 1.0f, -1.1f),
                    Rot = Quaternion.identity,
                    Health = 72.5f,
                    Amount = 2f,
                    Sold = true,
                    Nailed = true,
                    Attached = true,
                });
                cA2.Send(new DespawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = (int)cpDespawnedId });
                PumpUntilAll(() =>
                    replayedHost.Database.Items.TryGetValue(cpItemId, out ItemRecord cIr) &&
                    cIr.Placement == ItemPlacementKind.VesselDeck &&
                    cIr.VesselId == persistedAliceVesselId &&
                    cIr.Nailed &&
                    replayedHost.Database.Items.TryGetValue(cpDespawnedId, out ItemRecord cDir) &&
                    cDir.Placement == ItemPlacementKind.Tombstone,
                    5000, replayedHost, cA2);

                replayedHost.DrainAndSave();
            }
        }

        // Phase C: Checkpoint reload verifies live SpawnObject/ItemState/DespawnObject items and houses/onsen survive DrainAndSave().
        using (var cpHost = new WorldServerHost(phaseADir, new NullTransport(), cfgSwitched))
        {
            Assert(cpHost.Database.OwnedHouses.ContainsKey(202), "House 202 must survive checkpoint reload");
            Assert(cpHost.Database.Items.TryGetValue(980011u, out ItemRecord cpItem) &&
                   cpItem.Placement == ItemPlacementKind.VesselDeck &&
                   cpItem.VesselId == persistedAliceVesselId &&
                   cpItem.Nailed &&
                   Math.Abs(cpItem.Health - 72.5f) < 0.01f,
                "Bubble-leader SpawnObject/ItemState must survive checkpoint DrainAndSave()");
            Assert(cpHost.Database.Items.TryGetValue(980012u, out ItemRecord cpTombstone) &&
                   cpTombstone.Placement == ItemPlacementKind.Tombstone,
                "Bubble-leader DespawnObject tombstone must survive checkpoint DrainAndSave()");
        }
    }

    private static void TestCycle2DedicatedGameplayHardening(string tempRoot)
    {
        // 1. Stranded imported vessel/house ownership reclamation under solo_teams, PeekNextBoatIndex scene skip,
        //    AddStarterVessel fallback, and SellCrewVessel ActiveYardVisitId guard.
        {
            WorldDatabase db = WorldDatabase.CreateDefault("c2-import-test");
            db.IsNewWorld = false;
            db.DefaultSpawnPos = new Vector3(-43634.7f, 1.5f, -44085.9f);
            db.NextBoatIndex = 201; // First house index вЂ” PeekNextBoatIndex/AllocateBoatIndex must skip 201..206 and ship indices.

            Guid aliceId = Guid.NewGuid();
            Guid bobId = Guid.NewGuid();
            Guid deadCrewId = Guid.NewGuid();
            Guid importedVesselId = Guid.NewGuid();
            db.Vessels[importedVesselId] = new VesselRecord
            {
                VesselId = importedVesselId,
                BoatIndex = 20,
                Generation = 1,
                PrefabIndex = 20,
                OwnerCrewId = Guid.Empty,
                RealPos = db.DefaultSpawnPos,
                Rot = Quaternion.identity,
            };
            db.VesselByBoatIndex[20] = importedVesselId;
            db.OwnedHouses[202] = deadCrewId; // Orphaned crew ID for import reclaim check.

            using (var importWal = new WalJournal(Path.Combine(tempRoot, "c2-import-wal"), 1024 * 1024))
            {
                var econ = new EconomyEngine(db, importWal, new ReceiptCache(128, 24), isSingleCrewMode: false);
                econ.EnsurePlayerCreated(aliceId, "Alice", "", 100L, false, deferStarterGrant: true);
                econ.EnsurePlayerCreated(bobId, "Bob", "", 101L, false, deferStarterGrant: true);

                // Simulate Alice already owning another boat without clearing orphaned house 202.
                db.Players[aliceId].HasCompletedInitialSpawn = true;
                Assert(econ.CompleteInitialPlayerSpawn(bobId, 0, 0, Guid.Empty, 102L, out _, out _, preserveExistingWorldSpawn: true),
                    "CompleteInitialPlayerSpawn failed for Bob");

                Guid bobCrewId = db.Players[bobId].CrewId;
                Assert(db.OwnedHouses[202] == bobCrewId, "Expected Bob to reclaim orphaned house 202 when anyOtherSpawned > 0 under solo_teams");
                Assert(db.Vessels[importedVesselId].OwnerCrewId == bobCrewId, "Expected Bob to reclaim unowned imported vessel");

                db.OwnedHouses[203] = deadCrewId; // Orphaned crew ID after crew deletion -> must remain purchasable.
                db.Players[aliceId].Currencies[0] = 50000;
                db.Players[aliceId].Currencies[3] = 50000;
                Assert(econ.PurchaseExclusiveHouse(aliceId, 203, 1000, 103L, out string houseErr) && db.OwnedHouses[203] == db.Players[aliceId].CrewId,
                    "Expected PurchaseExclusiveHouse to reclaim orphaned house 203: " + houseErr);

                OperationReceiptMsg buyRes = econ.PurchaseBoat(aliceId, Guid.NewGuid(), 1, 0, 104L, out ushort purchasedIdx, out _);
                Assert(buyRes.Status == (byte)OperationReceiptStatus.Applied, "PurchaseBoat failed: status=" + buyRes.Status);
                Assert(!WorldPortCatalog.IsHouseSceneIndex(purchasedIdx) && !WorldPortCatalog.IsPurchasableShipSceneIndex(purchasedIdx),
                    "PeekNextBoatIndex must skip house and purchasable ship scene indices, got " + purchasedIdx);

                // ActiveYardVisitId blocks SellCrewVessel.
                VesselRecord aliceExtraVr = db.AddStarterVessel(20, db.DefaultSpawnPos);
                VesselRecord aliceFirstVr = null;
                foreach (var v in db.Vessels.Values)
                {
                    if (v.VesselId != aliceExtraVr.VesselId && v.BoatIndex == purchasedIdx) { aliceFirstVr = v; break; }
                }
                Guid aliceCrewId = db.Players[aliceId].CrewId;
                aliceExtraVr.OwnerCrewId = aliceCrewId;
                db.Crews[aliceCrewId].OwnedVesselIds.Add(aliceExtraVr.VesselId);
                Assert(aliceFirstVr != null && db.Crews[aliceCrewId].OwnedVesselIds.Contains(aliceFirstVr.VesselId), "Expected purchased boat owned by Alice crew");
                aliceExtraVr.ActiveYardVisitId = Guid.NewGuid();
                Assert(!econ.SellCrewVessel(aliceId, aliceExtraVr.VesselId, aliceExtraVr.BoatIndex, null, null, 105L, out _, out _, out string yardErr) &&
                       yardErr.IndexOf("shipyard", StringComparison.OrdinalIgnoreCase) >= 0,
                    "Expected SellCrewVessel rejection during active shipyard visit, got: " + yardErr);
            }

            // AddStarterVessel falls back cleanly instead of assigning BoatIndex=0.
            var fullDb = new WorldDatabase();
            for (ushort bi = 1; bi < WorldDatabase.FirstClonedBoatIndex; bi++)
                fullDb.VesselByBoatIndex[bi] = Guid.NewGuid();
            VesselRecord fallbackStarter = fullDb.AddStarterVessel(10, Vector3.zero);
            Assert(fallbackStarter.BoatIndex >= WorldDatabase.FirstClonedBoatIndex,
                "AddStarterVessel must fall back to cloned BoatIndex instead of 0");
        }

        // 2. BubbleClusterer ResetVesselBubbleAffinity clears 10s split hold immediately.
        {
            var clusterer = new BubbleClusterer();
            var p = new[]
            {
                new ClusterPlayerInput { NetId = 2u, RealPos = new Vector3(0f, 0f, 0f), AboardBoatIndex = 10 },
            };
            var vMerged = new[]
            {
                new ClusterVesselInput { BoatIndex = 10, RealPos = new Vector3(0f, 0f, 0f) },
                new ClusterVesselInput { BoatIndex = 20, RealPos = new Vector3(500f, 0f, 0f) },
            };
            var s0 = clusterer.Step(1000L, p, vMerged);
            Assert(s0.BoatToBubbleId[10] == s0.BoatToBubbleId[20], "Expected vessels 10 and 20 merged");

            var vFar = new[]
            {
                new ClusterVesselInput { BoatIndex = 10, RealPos = new Vector3(0f, 0f, 0f) },
                new ClusterVesselInput { BoatIndex = 20, RealPos = new Vector3(1600f, 0f, 0f) },
            };
            var sHold = clusterer.Step(2000L, p, vFar);
            Assert(sHold.BoatToBubbleId[10] == sHold.BoatToBubbleId[20], "Expected 10s split hold before affinity reset");

            clusterer.ResetVesselBubbleAffinity(20);
            var sSplit = clusterer.Step(2100L, p, vFar);
            Assert(!sSplit.BoatToBubbleId.ContainsKey(20) || sSplit.BoatToBubbleId[10] != sSplit.BoatToBubbleId[20],
                "ResetVesselBubbleAffinity must split recovered vessel immediately");
        }

        // 3. Interactive WorldServerHost hardening checks.
        string dir = Path.Combine(tempRoot, "cycle2-host-hardening");
        var cfg = new ServerConfig
        {
            WorldId = "cycle2-host-world",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "cycle2 bind failed");
            int port = t.BoundPort;
            var host = new WorldServerHost(dir, t, cfg);
            try
            {
                using (var cA = new TestUdpClient())
                using (var cB = new TestUdpClient())
                using (var cFar = new TestUdpClient())
                {
                    JoinInteractiveClient(host, port, cfg, cA, "LeaderAlice", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    });
                    JoinInteractiveClient(host, port, cfg, cB, "CrewBob", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    }, cA);
                    JoinInteractiveClient(host, port, cfg, cFar, "FarCharlie", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 2);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 2, VesselId = o.VesselId };
                    }, cA, cB);
                    PumpUntilAll(() => host.PlayingCount == 3 && cA.AssignedNetId != 0u && cB.AssignedNetId != 0u && cFar.AssignedNetId != 0u,
                        5000, host, cA, cB, cFar);

                    Guid aPid = cA.Identity.PlayerId;
                    Guid bPid = cB.Identity.PlayerId;
                    VesselRecord aVr = host.Database.Vessels[host.Database.Crews[host.Database.Players[aPid].CrewId].OwnedVesselIds[0]];
                    VesselRecord bVr = host.Database.Vessels[host.Database.Crews[host.Database.Players[bPid].CrewId].OwnedVesselIds[0]];

                    // Ensure cA and cB are in the same bubble and know leader/member roles.
                    TestUdpClient bubble1Leader = cA.LeaderNetId == cA.AssignedNetId ? cA : cB;
                    TestUdpClient bubble1Member = bubble1Leader == cA ? cB : cA;
                    VesselRecord memberVr = bubble1Member == cB ? bVr : aVr;

                    // 3a. RefitRequest(Baseline=true) must NOT grant a refit lease; assign-boat must invalidate active lease.
                    uint memberGenBefore = memberVr.Generation;
                    bubble1Member.Send(new RefitRequestMsg
                    {
                        BoatIndex = memberVr.BoatIndex,
                        Requester = bubble1Member.AssignedNetId,
                        RequestId = 9001u,
                        Baseline = true,
                        Parts = new[] { 1, 2 },
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 8);

                    bubble1Leader.Send(new RefitStateMsg
                    {
                        BoatIndex = memberVr.BoatIndex,
                        Generation = memberGenBefore,
                        Requester = bubble1Member.AssignedNetId,
                        RequestId = 9001u,
                        Baseline = false,
                        Outcome = RefitOutcome.Applied,
                        Parts = new[] { 1, 2 },
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 8);
                    Assert(memberVr.Generation == memberGenBefore, "RefitRequest(Baseline=true) must not authorize RefitState");

                    // Now acquire a real non-baseline lease, then change boat crew via admin assign-boat before RefitState.
                    bubble1Member.Send(new RefitRequestMsg
                    {
                        BoatIndex = memberVr.BoatIndex,
                        Requester = bubble1Member.AssignedNetId,
                        RequestId = 9002u,
                        Baseline = false,
                        Parts = new[] { 3, 4 },
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 8);

                    Guid cPid = cFar.Identity.PlayerId;
                    Guid cCrewId = host.Database.Players[cPid].CrewId;
                    string assignOut = host.ExecuteAdminCommand("crew assign-boat " + memberVr.BoatIndex + " " + cCrewId.ToString("N"));
                    Assert(assignOut.IndexOf("Assigned vessel", StringComparison.OrdinalIgnoreCase) >= 0, "assign-boat failed: " + assignOut);

                    bubble1Leader.Send(new RefitStateMsg
                    {
                        BoatIndex = memberVr.BoatIndex,
                        Generation = memberGenBefore,
                        Requester = bubble1Member.AssignedNetId,
                        RequestId = 9002u,
                        Baseline = false,
                        Outcome = RefitOutcome.Applied,
                        Parts = new[] { 3, 4 },
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 8);
                    Assert(memberVr.Generation == memberGenBefore, "crew assign-boat must invalidate outstanding refit lease");

                    // Restore ownership for remaining checks.
                    Guid origMemberCrewId = host.Database.Players[bubble1Member.Identity.PlayerId].CrewId;
                    host.ExecuteAdminCommand("crew assign-boat " + memberVr.BoatIndex + " " + origMemberCrewId.ToString("N"));

                    // 3b. BubbleCheckpoint & FarBoatState hardening.
                    uint farLeaderBoat = cFar.LeaderNetId == cFar.AssignedNetId ? host.Database.Vessels[host.Database.Crews[cCrewId].OwnedVesselIds[0]].BoatIndex : (ushort)0;
                    VesselRecord farVr = host.Database.Vessels[host.Database.Crews[cCrewId].OwnedVesselIds[0]];
                    Assert(cFar.LeaderNetId == cFar.AssignedNetId && farLeaderBoat == farVr.BoatIndex, "Expected Charlie to lead Region 2 bubble");

                    uint aContainerId = host.Database.AllocateItemId();
                    host.Database.Items[aContainerId] = new ItemRecord
                    {
                        ItemId = aContainerId,
                        PrefabIndex = 57,
                        Placement = ItemPlacementKind.Container,
                        VesselId = aVr.VesselId,
                        LocalPos = new Vector3(1f, 1f, 1f),
                        ItemRevision = 1u,
                        Health = 100f,
                        Amount = 1f,
                    };
                    uint farShoreId = host.Database.AllocateItemId();
                    Vector3 farShoreOrig = new Vector3(-43634f, 1.5f, -44085f); // Near Al'Ankh (~50km from Aestrin bubble).
                    host.Database.Items[farShoreId] = new ItemRecord
                    {
                        ItemId = farShoreId,
                        PrefabIndex = 58,
                        Placement = ItemPlacementKind.WorldShore,
                        LocalPos = farShoreOrig,
                        ItemRevision = 1u,
                        Health = 100f,
                        Amount = 1f,
                    };

                    Vector3 oldFarPos = farVr.RealPos;
                    uint aGenBefore = aVr.Generation;
                    // Far Charlie sends BubbleCheckpoint targeting own vessel with WRONG generation + Container item in Alice's bubble + far Al'Ankh shore item.
                    cFar.Send(new BubbleCheckpointMsg
                    {
                        BubbleId = cFar.BubbleId,
                        BubbleEpoch = cFar.BubbleEpoch,
                        Tick = host.Database.ServerTick + 50,
                        Vessels = new[]
                        {
                            new VesselCheckpointDto
                            {
                                VesselId = farVr.VesselId,
                                BoatIndex = farVr.BoatIndex,
                                Generation = farVr.Generation + 77u,
                                RealPos = farVr.RealPos + new Vector3(250f, 0f, 0f),
                                Rot = Quaternion.identity,
                            },
                        },
                        SettledItems = new[]
                        {
                            new SettledItemPoseDto
                            {
                                ItemId = aContainerId,
                                VesselId = Guid.Empty,
                                LocalPos = new Vector3(99f, 99f, 99f),
                                LocalRot = Quaternion.identity,
                                ItemRevision = 10u,
                                Health = 1f,
                                Amount = 0f,
                            },
                            new SettledItemPoseDto
                            {
                                ItemId = farShoreId,
                                VesselId = Guid.Empty,
                                LocalPos = new Vector3(88f, 88f, 88f),
                                LocalRot = Quaternion.identity,
                                ItemRevision = 10u,
                                Health = 1f,
                                Amount = 0f,
                            },
                        },
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 8);

                    Assert((farVr.RealPos - oldFarPos).sqrMagnitude < 0.01f, "Mismatched Generation VesselCheckpointDto must be rejected");
                    Assert(Math.Abs(host.Database.Items[aContainerId].LocalPos.x - 1f) < 0.01f,
                        "Cross-bubble Container item in BubbleCheckpoint must be rejected");
                    Assert(Math.Abs(host.Database.Items[farShoreId].LocalPos.x - farShoreOrig.x) < 0.01f,
                        "Out-of-range WorldShore item in BubbleCheckpoint must be rejected");

                    // Same-bubble FarBoatState stale generation/tick guard.
                    cFar.Send(new FarBoatStateMsg
                    {
                        BoatIndex = farVr.BoatIndex,
                        Generation = farVr.Generation,
                        Tick = 200L,
                        RealPos = oldFarPos + new Vector3(5f, 0f, 0f),
                        Rot = Quaternion.identity,
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 5);
                    Vector3 afterValidFar = farVr.RealPos;
                    cFar.Send(new FarBoatStateMsg
                    {
                        BoatIndex = farVr.BoatIndex,
                        Generation = farVr.Generation + 5u,
                        Tick = 250L,
                        RealPos = oldFarPos + new Vector3(500f, 0f, 0f),
                        Rot = Quaternion.identity,
                    });
                    cFar.Send(new FarBoatStateMsg
                    {
                        BoatIndex = farVr.BoatIndex,
                        Generation = farVr.Generation,
                        Tick = 100L,
                        RealPos = oldFarPos + new Vector3(600f, 0f, 0f),
                        Rot = Quaternion.identity,
                    });
                    PumpAllClients(host, new[] { cA, cB, cFar }, 5);
                    Assert((farVr.RealPos - afterValidFar).sqrMagnitude < 0.01f,
                        "Stale Generation / backwards Tick FarBoatStateMsg must be ignored");

                    // 3c. PlayerRecord.IsSleeping projection & WaitingCatchUpAck aboard check.
                    cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed });
                    PumpUntilAll(() => host.Database.Players[aPid].IsSleeping, 5000, host, cA, cB, cFar);
                    cA.Send(new SleepPresenceMsg { Flags = 0 });
                    PumpUntilAll(() => !host.Database.Players[aPid].IsSleeping, 5000, host, cA, cB, cFar);

                    // Mark Charlie in WaitingCatchUpAck anchored to Alice's vessel, then have Alice request vessel recovery.
                    PlayerRecord charliePr = host.Database.Players[cPid];
                    charliePr.SupportKind = SupportAnchorKind.Vessel;
                    charliePr.SupportVesselId = aVr.VesselId;
                    charliePr.SupportBoatIndex = aVr.BoatIndex;
                    // Verify WaitingCatchUpAck blocks RecoverVesselRequest via _sessionsById session stage.
                    var sessionsField = typeof(WorldServerHost).GetField("_sessionsById", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                    var sessionsDict = (System.Collections.IDictionary)sessionsField.GetValue(host);
                    foreach (object sessObj in sessionsDict.Values)
                    {
                        var sess = (WorldClientSession)sessObj;
                        if (sess.PlayerId == cPid)
                        {
                            sess.Stage = PeerJoinStage.WaitingCatchUpAck;
                            sess.AboardBoatIndex = aVr.BoatIndex;
                            break;
                        }
                    }

                    Vector3 aVrPosBeforeBlockedRec = aVr.RealPos;
                    cA.Send(new RecoverVesselRequestMsg
                    {
                        Mode = RecoverVesselRequestMsg.ModePlayerAndVessel,
                        BoatIndex = aVr.BoatIndex,
                        DestinationPortIndex = 9,
                        ClientRequestId = 9010u,
                    });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindRecoveredVesselTeleport && m.RequestId == 9010u && !m.Succeeded),
                        5000, host, cA, cB);
                    Assert(aVr.Generation == aGenBefore && (aVr.RealPos - aVrPosBeforeBlockedRec).sqrMagnitude < 0.01f,
                        "RecoverVesselRequest must leave boat behind when another peer in WaitingCatchUpAck is aboard");
                    Assert(host.Database.Players[aPid].SupportKind == SupportAnchorKind.Shore,
                        "Requester must still be recovered to shore when WaitingCatchUpAck peer blocks vessel teleport");
                }
            }
            finally
            {
                host.Dispose();
            }
        }
    }

    private static void TestCycle3DedicatedGameplayHardening(string tempRoot)
    {
        // End-to-end WorldServerHost test for ShouldPreserveImportedSpawn when Player 1 joins != StartRegion
        // leaving imported house/vessel orphaned, Player 2 joins == StartRegion reclaiming them and marking
        // ImportedCurrencyClaimed=true, and Player 3 receiving a fresh personal starter boat, plus stale ItemRevision rejection.
        string dir = Path.Combine(tempRoot, "cycle3-host-hardening");
        var importDb = WorldDatabase.CreateStarterWorld("cycle3-imported-world", startRegion: 0);
        Guid oldGlobalCrewId = importDb.GetOrCreateGlobalSingleCrew().CrewId;
        importDb.IsNewWorld = false;
        importDb.ImportedCurrencyClaimed = false;
        importDb.DefaultSpawnPos = new Vector3(-48892.3f, 1.9f, -45941.2f);
        importDb.DefaultSpawnRot = Quaternion.identity;
        importDb.OwnedHouses[202] = oldGlobalCrewId; // Simulates imported house under global crew before solo_teams demotion.
        VesselRecord importedVessel = null;
        foreach (var v in importDb.Vessels.Values)
        {
            v.OwnerCrewId = oldGlobalCrewId;
            importedVessel = v;
            break;
        }
        Assert(importedVessel != null, "Starter imported world missing vessel");
        importDb.Crews[oldGlobalCrewId].OwnedVesselIds.Add(importedVessel.VesselId);
        importDb.PersistSpawnSidecar();
        importDb.PersistHousesSidecar();
        using (var initWriter = new CheckpointWriter(dir))
        {
            initWriter.EnsureTemplate(Encoding.UTF8.GetBytes("SW_NEUTRAL_TEMPLATE_V1\n"), overwrite: true);
            initWriter.WriteCheckpoint(importDb, Array.Empty<OperationReceiptRecord>());
        }

        var cfg = new ServerConfig
        {
            WorldId = "cycle3-imported-world",
            Port = 0,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var t = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(t.Start("127.0.0.1", 0, 16), "cycle3 bind failed");
            int port = t.BoundPort;
            var host = new WorldServerHost(dir, t, cfg);
            try
            {
                using (var cP1 = new TestUdpClient())
                using (var cP2 = new TestUdpClient())
                using (var cP3 = new TestUdpClient())
                {
                    // Player 1 spawns in Region 2 (!= StartRegion 0) -> leaves imported house 202 and starter vessel orphaned.
                    JoinInteractiveClient(host, port, cfg, cP1, "RegionTwoPioneer", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 2);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 2, VesselId = o.VesselId };
                    });
                    PumpUntilAll(() => host.PlayingCount == 1 && cP1.AssignedNetId != 0u, 5000, host, cP1);
                    Assert(host.Economy.HasOrphanedImportedAssets() && !host.Database.ImportedCurrencyClaimed,
                        "Imported house/vessel should remain unclaimed/orphaned when Player 1 spawns outside StartRegion");

                    // Review regression: a SoloTeams Kind=1 guest joining Player 1's boat in Region 2 must NOT steal ImportedCurrencyClaimed or orphaned assets.
                    using (var cGuestImp = new TestUdpClient())
                    {
                        VesselRecord p1Boat = host.Database.Vessels.Values.First(v => v.OwnerCrewId == host.Database.Players[cP1.Identity.PlayerId].CrewId);
                        JoinInteractiveClient(host, port, cfg, cGuestImp, "ImportedGuest", opts =>
                        {
                            SpawnOptionDto go = opts.Options.First(x => x.Kind == 1 && x.VesselId == p1Boat.VesselId);
                            return new SpawnSelectMsg { OptionId = go.OptionId, Kind = go.Kind, Region = go.Region, VesselId = go.VesselId };
                        }, cP1);
                        PumpUntilAll(() => host.PlayingCount == 2 && cGuestImp.AssignedNetId != 0u, 5000, host, cP1, cGuestImp);
                        Assert(!host.Database.ImportedCurrencyClaimed && host.Economy.HasOrphanedImportedAssets(),
                            "SoloTeams Kind=1 guest join must not claim ImportedCurrencyClaimed or strand orphaned imported houses/boats");
                        cGuestImp.Net.DisconnectPeer(cGuestImp.Peer);
                        PumpUntilAll(() => host.PlayingCount == 1, 5000, host, cP1);
                    }

                    // Player 2 spawns in StartRegion 0 -> ShouldPreserveImportedSpawn must recover orphaned house 202 and imported boat!
                    JoinInteractiveClient(host, port, cfg, cP2, "RegionZeroInheritor", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    }, cP1);
                    PumpUntilAll(() => host.PlayingCount == 2 && cP2.AssignedNetId != 0u, 5000, host, cP1, cP2);

                    Guid p2CrewId = host.Database.Players[cP2.Identity.PlayerId].CrewId;
                    Assert(host.Database.OwnedHouses[202] == p2CrewId,
                        "Expected Player 2 joining StartRegion to reclaim orphaned imported house 202");
                    Assert(importedVessel.VesselId == host.Database.Vessels[importedVessel.VesselId].VesselId &&
                           host.Database.Vessels[importedVessel.VesselId].OwnerCrewId == p2CrewId,
                        "Expected Player 2 to reclaim imported starter vessel");
                    Assert(host.Database.ImportedCurrencyClaimed && !host.Economy.HasOrphanedImportedAssets(),
                        "Expected ImportedCurrencyClaimed=true and no remaining orphaned imported assets after Player 2 claim");

                    // Player 3 joins StartRegion 0 -> gets own cloned starter vessel (must NOT steal Player 2's imported vessel).
                    JoinInteractiveClient(host, port, cfg, cP3, "RegionZeroNewcomer", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    }, cP1, cP2);
                    PumpUntilAll(() => host.PlayingCount == 3 && cP3.AssignedNetId != 0u, 5000, host, cP1, cP2, cP3);

                    Guid p3CrewId = host.Database.Players[cP3.Identity.PlayerId].CrewId;
                    Assert(host.Database.Vessels[importedVessel.VesselId].OwnerCrewId == p2CrewId &&
                           host.Database.Crews[p3CrewId].OwnedVesselIds.Count == 1 &&
                           host.Database.Crews[p3CrewId].OwnedVesselIds[0] != importedVessel.VesselId,
                        "Player 3 joining StartRegion after claim completion must get a distinct starter vessel");

                    // Verify BubbleCheckpoint rejects stale si.ItemRevision=1u when server ItemRevision=4u, and accepts si.ItemRevision=4u.
                    uint revItemId = host.Database.AllocateItemId();
                    VesselRecord p2Vr = host.Database.Vessels[importedVessel.VesselId];
                    host.Database.Items[revItemId] = new ItemRecord
                    {
                        ItemId = revItemId,
                        PrefabIndex = 57,
                        Placement = ItemPlacementKind.VesselDeck,
                        VesselId = p2Vr.VesselId,
                        LocalPos = new Vector3(1f, 0.5f, 1f),
                        ItemRevision = 4u,
                        Health = 88f,
                        Amount = 1f,
                    };
                    TestUdpClient p2Leader = cP2.LeaderNetId == cP2.AssignedNetId ? cP2 : cP3;
                    p2Leader.Send(new BubbleCheckpointMsg
                    {
                        BubbleId = p2Leader.BubbleId,
                        BubbleEpoch = p2Leader.BubbleEpoch,
                        Tick = host.Database.ServerTick + 20,
                        Vessels = new[]
                        {
                            new VesselCheckpointDto
                            {
                                VesselId = p2Vr.VesselId,
                                BoatIndex = p2Vr.BoatIndex,
                                Generation = p2Vr.Generation,
                                RealPos = p2Vr.RealPos,
                                Rot = Quaternion.identity,
                            },
                        },
                        SettledItems = new[]
                        {
                            new SettledItemPoseDto
                            {
                                ItemId = revItemId,
                                VesselId = p2Vr.VesselId,
                                LocalPos = new Vector3(7f, 7f, 7f),
                                LocalRot = Quaternion.identity,
                                ItemRevision = 1u,
                                Health = 10f,
                                Amount = 0f,
                            },
                        },
                    });
                    PumpAllClients(host, new[] { cP1, cP2, cP3 }, 8);
                    Assert(Math.Abs(host.Database.Items[revItemId].Health - 88f) < 0.01f,
                        "Stale BubbleCheckpoint SettledItem with ItemRevision=1 must not overwrite ItemRevision=4");
                }
            }
            finally
            {
                host.Dispose();
            }
        }
    }

    private static void TestPostMergeReviewHardening(string tempRoot)
        {
            string root = Path.Combine(tempRoot, "post-merge-review-hardening");
            string worldDir = Path.Combine(root, "world");
            string cfgPath = Path.Combine(root, "server.config.json");
            Directory.CreateDirectory(root);

            var cfg = new ServerConfig
            {
                WorldId = "post-merge-hardening",
                WorldName = "Post Merge Review Harbor",
                WorldDirectory = "world",
                Port = 0,
                UseRealStarterWorld = true,
                CrewMode = ServerConfig.CrewModeSoloTeams,
                SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
            };
            cfg.Save(cfgPath);

            Guid alicePid;
            Guid teamCrewId;
            uint contractCargo;
            Guid personalContractId;

            using (var transport = new LiteNetLibWorldTransport(10, 10000))
            {
                Assert(transport.Start("127.0.0.1", 0, 16), "post-merge review bind failed");
                int port = transport.BoundPort;

                using (var host = new WorldServerHost(worldDir, transport, cfg))
                using (var cA = new TestUdpClient())
                using (var cB = new TestUdpClient())
                {
                    JoinInteractiveClient(host, port, cfg, cA, "Alice", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    });
                    JoinInteractiveClient(host, port, cfg, cB, "Bob", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                    }, cA);
                    PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cA, cB);

                    alicePid = cA.Identity.PlayerId;
                    Guid bobPid = cB.Identity.PlayerId;

                    // 1. InvitePlayer + AcceptInvite merges Alice and Bob into a shared crew.
                    cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.InvitePlayer, TargetPlayerId = bobPid });
                    PumpUntilAll(() => cB.ReceivedCrewRosters.Any(r => r.PendingInvites.Length > 0), 5000, host, cA, cB);
                    uint inviteId = cB.ReceivedCrewRosters.Last(r => r.PendingInvites.Length > 0).PendingInvites.Last().InviteId;
                    cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.AcceptInvite, InviteId = inviteId });
                    PumpUntilAll(() => host.Database.Players[bobPid].CrewId == host.Database.Players[alicePid].CrewId,
                        5000, host, cA, cB);

                    teamCrewId = host.Database.Players[alicePid].CrewId;

                    // 2. Alice buys exclusive house 201 while in multi-member crew, and holds a personal contract cargo on Bob's boat.
                    long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                    OperationReceiptMsg credA = host.Economy.ApplyWalletDeltaExplicit(alicePid, Guid.NewGuid(), 3, 20000, false, wallNow);
                    Assert(credA.Status == (byte)OperationReceiptStatus.Applied, "Alice gold credit failed");

                    cA.Send(new VesselPurchaseOrHouseRequestMsg
                    {
                        SceneIndex = 201,
                        Region = 0,
                        ExpectedPrice = 8000,
                        SpawnPos = Vector3.zero,
                        SpawnRot = Quaternion.identity,
                        ClientRequestId = 301u,
                    });
                    PumpUntilAll(() => cA.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindHouseOwnershipSync && m.RequestId == 301u && m.Succeeded),
                        5000, host, cA, cB);
                    Assert(host.Database.OwnedHouses.TryGetValue(201, out Guid houseCrew) && houseCrew == teamCrewId,
                        "Expected house 201 to belong to teamCrewId");
                    Assert(host.Database.OwnedHouseOriginalBuyers.TryGetValue(201, out Guid origBuyer) && origBuyer == alicePid,
                        "Expected OwnedHouseOriginalBuyers[201] == alicePid before reset");

                    Guid bobVesselId = host.Database.Crews[teamCrewId].OwnedVesselIds
                        .First(vid => host.Database.Vessels[vid].OriginalOwnerPlayerId == bobPid);
                    contractCargo = host.Database.AllocateItemId();
                    host.Database.Items[contractCargo] = new ItemRecord
                    {
                        ItemId = contractCargo,
                        PrefabIndex = 53,
                        Placement = ItemPlacementKind.VesselDeck,
                        VesselId = bobVesselId,
                    };
                    personalContractId = Guid.NewGuid();
                    host.Database.Contracts[personalContractId] = new ContractRecord
                    {
                        ContractId = personalContractId,
                        OwnerPlayerId = alicePid,
                        CrewId = teamCrewId,
                        IsCrewContract = false,
                        CargoItemIds = new List<uint> { contractCargo },
                    };

                    // 4. Resetting Alice in a multi-member crew must scrub OwnedHouseOriginalBuyers[201] and broadcast DespawnObjectMsg to online Bob.
                    cB.ReceivedAll.Clear();
                    string resetReply = host.ExecuteAdminCommand("reset-player \"" + IdentityCrypto.ToHex(cA.Identity.PublicKey) + "\"");
                    Assert(resetReply.IndexOf("Reset", StringComparison.OrdinalIgnoreCase) >= 0 ||
                           !host.Database.Players.ContainsKey(alicePid),
                        "Expected reset-player to remove Alice: " + resetReply);
                    PumpUntilAll(() => cB.ReceivedAll.OfType<DespawnObjectMsg>().Any(m =>
                        m.Kind == (byte)NetObjKind.Item && m.InstanceId == unchecked((int)contractCargo)),
                        5000, host, cB);
                    Assert(!host.Database.Contracts.ContainsKey(personalContractId) && !host.Database.Items.ContainsKey(contractCargo),
                        "Reset player's personal ContractRecord and contractCargo must be deleted");
                    Assert(host.Database.OwnedHouses.TryGetValue(201, out Guid retainedOwner) && retainedOwner == teamCrewId,
                        "Multi-member crew must retain house 201 when original buyer resets");
                    Assert(!host.Database.OwnedHouseOriginalBuyers.ContainsKey(201),
                        "OwnedHouseOriginalBuyers[201] must be scrubbed when original buyer resets");

                    // 4b. Join Charlie as a solo non-global crew, give that crew a crew-contract shore item, and reset Charlie;
                    //     online observer Bob (and Charlie's teamCrewId retaining house 201) must receive DespawnObjectMsg.
                    using (var cC = new TestUdpClient())
                    {
                        JoinInteractiveClient(host, port, cfg, cC, "Charlie", opts =>
                        {
                            SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                            return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                        }, cB);
                        PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cB, cC);

                        Guid charliePid = cC.Identity.PlayerId;
                        Guid charlieCrewId = host.Database.Players[charliePid].CrewId;
                        uint shoreCrewCargo = host.Database.AllocateItemId();
                        host.Database.Items[shoreCrewCargo] = new ItemRecord
                        {
                            ItemId = shoreCrewCargo,
                            PrefabIndex = 53,
                            Placement = ItemPlacementKind.WorldShore,
                            VesselId = Guid.Empty,
                        };
                        Guid crewContractId = Guid.NewGuid();
                        host.Database.Contracts[crewContractId] = new ContractRecord
                        {
                            ContractId = crewContractId,
                            OwnerPlayerId = charliePid,
                            CrewId = charlieCrewId,
                            IsCrewContract = true,
                            CargoItemIds = new List<uint> { shoreCrewCargo },
                        };

                        cB.ReceivedAll.Clear();
                        host.ExecuteAdminCommand("reset-player \"" + IdentityCrypto.ToHex(cC.Identity.PublicKey) + "\"");
                        PumpUntilAll(() => cB.ReceivedAll.OfType<DespawnObjectMsg>().Any(m =>
                            m.Kind == (byte)NetObjKind.Item && m.InstanceId == unchecked((int)shoreCrewCargo)),
                            5000, host, cB);
                        Assert(!host.Database.Contracts.ContainsKey(crewContractId) && !host.Database.Items.ContainsKey(shoreCrewCargo),
                            "Sole-member crew contract and its cargo must be deleted when sole member resets");
                    }

                    host.DrainAndSave();
                }
            }

            // 5. Verify world_houses.json reload & read-only --inspect-world-json reporting non-zero chat metadata.
            string[] filesBefore = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            var mtimesBefore = new Dictionary<string, DateTime>(StringComparer.Ordinal);
            for (int i = 0; i < filesBefore.Length; i++)
                mtimesBefore[filesBefore[i]] = File.GetLastWriteTimeUtc(filesBefore[i]);

            var inspectRes = RunServerCliProcess(
                "--config \"" + cfgPath + "\" --inspect-world-json \"" + worldDir + "\" --no-pause");
            Assert(inspectRes.ExitCode == 0,
                "--inspect-world-json failed exit=" + inspectRes.ExitCode + " stderr=" + inspectRes.StdErr);
            using (JsonDocument doc = JsonDocument.Parse(inspectRes.StdOut))
            {
                Assert(doc.RootElement.GetProperty("valid").GetBoolean(),
                    "Offline inspect must return valid=true");
                Assert(!doc.RootElement.TryGetProperty("chat", out _),
                    "Offline inspect must not expose removed built-in chat block");
            }

            string[] filesAfter = Directory.GetFiles(root, "*", SearchOption.AllDirectories);
            Assert(filesAfter.Length == filesBefore.Length,
                "--inspect-world-json created/removed files on disk");
            for (int i = 0; i < filesAfter.Length; i++)
                Assert(mtimesBefore.TryGetValue(filesAfter[i], out DateTime prevUtc) &&
                       File.GetLastWriteTimeUtc(filesAfter[i]) == prevUtc,
                    "--inspect-world-json modified file timestamp: " + filesAfter[i]);

            using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), cfg))
            {
                Assert(hostReloaded.Database.OwnedHouses.TryGetValue(201, out Guid reloadedOwner) && reloadedOwner == teamCrewId,
                    "Reloaded world must preserve crew house 201");
                Assert(!hostReloaded.Database.OwnedHouseOriginalBuyers.ContainsKey(201),
                    "Reloaded world_houses sidecar must preserve scrubbed OwnedHouseOriginalBuyers[201]");
            }

            TestCrossBranchMergeHardening(tempRoot);
    }

    private sealed class SmokePostMergeInterceptorPlugin : ISailwindServerPlugin, ISailwindServerEconomyObserver
    {
        public ISailwindServerContext Context;
        public bool DenyNextBoatPurchase;
        public readonly List<EconomyOpHookContext> BeforeOps = new List<EconomyOpHookContext>();
        public readonly List<EconomyOpCommittedContext> AfterOps = new List<EconomyOpCommittedContext>();

        public int TargetServerPluginApiVersion => 3;
        public string PluginGuid => "com.smoke.postmerge.econ";
        public string DisplayName => "Smoke Post-Merge Economy Interceptor";
        public string Version => "1.0.0";

        public void Initialize(ISailwindServerContext context) { Context = context; }
        public void Shutdown() { }
        public void OnServerTick(long serverTick, double deltaSeconds) { }
        public ModHookVerdict OnPeerAuthenticating(PeerAuthContext auth) => ModHookVerdict.Allow();
        public void OnPeerJoined(PeerSessionSnapshot peer) { }
        public void OnPeerLeft(PeerSessionSnapshot peer, string reason) { }
        public bool OnConsoleOrAdminCommand(AdminCommandContext cmd) => false;

        public ModHookVerdict OnBeforeEconomyOp(EconomyOpHookContext op)
        {
            BeforeOps.Add(op);
            if (DenyNextBoatPurchase && op.OpKind == WalOpKind.BoatPurchase)
            {
                DenyNextBoatPurchase = false;
                return ModHookVerdict.Deny("Denied by smoke test");
            }
            return ModHookVerdict.Allow();
        }

        public void OnAfterEconomyOpCommitted(EconomyOpCommittedContext op)
        {
            AfterOps.Add(op);
        }

        public ModHookVerdict OnBeforeItemOp(ItemOpHookContext op) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModStateWrite(ModStateWriteHookContext write) => ModHookVerdict.Allow();
        public ModHookVerdict OnBeforeModPacketRelay(ModPacketRelayHookContext packet) => ModHookVerdict.Allow();
    }

    private static void TestCrossBranchMergeHardening(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "cross-branch-merge-hardening");
        string worldDir = Path.Combine(root, "world");
        Directory.CreateDirectory(root);

        var cfg = new ServerConfig
        {
            WorldId = "cross-branch-hardening",
            WorldName = "Cross Branch Harbor",
            WorldDirectory = "world",
            Port = 0,
            UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "cross-branch hardening bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cX = new TestUdpClient())
            using (var cY = new TestUdpClient())
            {
                var plugin = new SmokePostMergeInterceptorPlugin();
                host.RegisterServerPlugin(plugin);

                FieldInfo sessionsField = typeof(WorldServerHost).GetField("_sessionsById", BindingFlags.NonPublic | BindingFlags.Instance);
                Assert(sessionsField != null, "Missing _sessionsById field on WorldServerHost");

                Vector3 preSpawnRoutingPos = Vector3.zero;
                JoinInteractiveClient(host, port, cfg, cX, "Xavier", opts =>
                {
                    var sessDict = sessionsField.GetValue(host) as System.Collections.IDictionary;
                    foreach (System.Collections.DictionaryEntry entry in sessDict)
                    {
                        object sess = entry.Value;
                        var pidProp = sess.GetType().GetField("PlayerId") ?? (MemberInfo)sess.GetType().GetProperty("PlayerId");
                        Guid spid = pidProp is FieldInfo fi ? (Guid)fi.GetValue(sess) : (Guid)((PropertyInfo)pidProp).GetValue(sess);
                        if (spid == cX.Identity.PlayerId)
                        {
                            object routing = sess.GetType().GetField("Routing").GetValue(sess);
                            preSpawnRoutingPos = (Vector3)routing.GetType().GetField("RealPos").GetValue(routing);
                            break;
                        }
                    }
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                });

                Assert(preSpawnRoutingPos != Vector3.zero,
                    "Expected initial session Routing.RealPos on HelloExt for unspawned player to be non-zero, got " + preSpawnRoutingPos);

                JoinInteractiveClient(host, port, cfg, cY, "Yvonne", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                }, cX);
                PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cX, cY);

                // Ensure bubble leadership is established before sending live ItemStateMsg
                PumpUntilAll(() => host.Clusterer.CurrentBubbles.Count == 1 &&
                                   host.Clusterer.CurrentBubbles.Values.First().LeaderNetId != 0u,
                    5000, host, cX, cY);
                uint leaderNet = host.Clusterer.CurrentBubbles.Values.First().LeaderNetId;
                TestUdpClient leaderClient = cX.AssignedNetId == leaderNet ? cX : cY;

                Guid xPid = cX.Identity.PlayerId;
                PortCatalogEntry neverdin = WorldPortCatalog.Ports.First(p => p.PortIndex == 2);
                Vector3 portPos = new Vector3(neverdin.X, 2f, neverdin.Z);

                uint parentItemId = host.Database.AllocateItemId();
                host.Database.Items[parentItemId] = new ItemRecord
                {
                    ItemId = parentItemId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.Container,
                    ParentItemId = 0u,
                    VesselId = Guid.Empty,
                    SceneKey = "parent:201",
                    LocalPos = new Vector3(1f, 2f, 3f),
                };

                uint invItemId = host.Database.AllocateItemId();
                host.Database.Items[invItemId] = new ItemRecord
                {
                    ItemId = invItemId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.WorldShore,
                    ParentItemId = 0u,
                    VesselId = Guid.Empty,
                    SceneKey = "inv:102",
                    LocalPos = portPos + new Vector3(1.5f, 0.5f, -1.0f), // Native cart saves retain their actual shore anchor.
                };

                IReadOnlyList<ItemWorldSnapshot> beforeItems = plugin.Context.World.GetItems();
                ItemWorldSnapshot snapParent = beforeItems.Single(i => i.ItemId == parentItemId);
                ItemWorldSnapshot snapInv = beforeItems.Single(i => i.ItemId == invItemId);
                Assert(!snapParent.HasRealPos, "Container item with SceneKey='parent:201' and VesselId=Empty must report HasRealPos == false");
                Assert(!snapInv.HasRealPos, "Shore item with SceneKey='inv:102' must report HasRealPos == false");

                Vector3 dropPos = portPos + new Vector3(5f, 0f, 5f);
                Vector3 dropParentPos = portPos + new Vector3(7f, 0f, 5f);
                leaderClient.Send(new ItemStateMsg
                {
                    InstanceId = unchecked((int)parentItemId),
                    PrefabIndex = 53,
                    Frame = CoordFrame.World,
                    BoatIndex = 0,
                    Sold = true,
                    CargoPort = -1,
                    CrateId = 0,
                    HolderNetId = 0u,
                    InventorySlot = -1,
                    Pos = dropParentPos,
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                    Revision = 2u,
                    Amount = 1f,
                    Health = 100f,
                });
                leaderClient.Send(new ItemStateMsg
                {
                    InstanceId = unchecked((int)invItemId),
                    PrefabIndex = 53,
                    Frame = CoordFrame.World,
                    BoatIndex = 0,
                    Sold = true,
                    CargoPort = -1,
                    CrateId = 0,
                    HolderNetId = 0u,
                    InventorySlot = -1,
                    Pos = dropPos,
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                    Revision = 2u,
                    Amount = 1f,
                    Health = 100f,
                });

                // The reliable shore update is a barrier: the previous loose
                // parent-row update on this same connection was processed too.
                PumpUntilAll(() => host.Database.Items.TryGetValue(invItemId, out ItemRecord recInv) && recInv.SceneKey == "",
                    5000, host, cX, cY);
                Assert(host.Database.Items[parentItemId].SceneKey == "parent:201" &&
                    host.Database.Items[parentItemId].Placement == ItemPlacementKind.Container,
                    "An ordinary pose must not dequeue an item from native scene storage");

                ItemStateMsg ParentPose(uint holder, uint revision) => new ItemStateMsg
                {
                    InstanceId = unchecked((int)parentItemId), PrefabIndex = 53, Frame = CoordFrame.World,
                    Sold = true, CargoPort = -1, InventorySlot = -1, HolderNetId = holder,
                    Pos = dropParentPos, Rot = Quaternion.identity, Revision = revision, Amount = 1f, Health = 100f,
                };
                leaderClient.Send(ParentPose(leaderNet, 2u));
                PumpUntilAll(() => host.Database.Items[parentItemId].Placement == ItemPlacementKind.PlayerHand &&
                    host.Database.Items[parentItemId].HolderPlayerId == leaderClient.Identity.PlayerId,
                    5000, host, cX, cY);
                leaderClient.Send(ParentPose(0u, 3u));
                PumpUntilAll(() => host.Database.Items[parentItemId].Placement == ItemPlacementKind.WorldShore &&
                    host.Database.Items[parentItemId].SceneKey == "", 5000, host, cX, cY);

                IReadOnlyList<ItemWorldSnapshot> afterItems = plugin.Context.World.GetItems();
                ItemWorldSnapshot snapDroppedInv = afterItems.Single(i => i.ItemId == invItemId);
                ItemWorldSnapshot snapDroppedParent = afterItems.Single(i => i.ItemId == parentItemId);
                Assert(snapDroppedInv.HasRealPos && Math.Abs(snapDroppedInv.RealX - dropPos.x) < 0.05f,
                    "Live ItemStateMsg shore drop must clear inv SceneKey and restore HasRealPos=true");
                Assert(snapDroppedParent.HasRealPos && Math.Abs(snapDroppedParent.RealX - dropParentPos.x) < 0.05f,
                    "Live ItemStateMsg shore drop must clear parent SceneKey and restore HasRealPos=true");

                // Economy interceptor/observer across clone purchase/sell/house/refit + denial
                long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert(host.Economy.ApplyWalletDeltaExplicit(xPid, Guid.NewGuid(), 3, 50000, false, wallNow).Status == (byte)OperationReceiptStatus.Applied,
                    "Gold credit for Xavier failed");

                plugin.BeforeOps.Clear();
                plugin.AfterOps.Clear();
                plugin.DenyNextBoatPurchase = true;
                bool deniedOk = host.Economy.PurchaseCloneVessel(
                    xPid, 10, 10000, 2500, portPos, Quaternion.identity, wallNow, out VesselRecord deniedVr, out string denyErr);
                Assert(!deniedOk && deniedVr == null && denyErr.IndexOf("Denied", StringComparison.Ordinal) >= 0,
                    "Expected OnBeforeEconomyOp denial to block PurchaseCloneVessel");
                Assert(plugin.BeforeOps.Any(o => o.OpKind == WalOpKind.BoatPurchase && o.TargetBoatIndex == 10000) &&
                       plugin.AfterOps.Count == 0,
                    "Denied PurchaseCloneVessel must invoke OnBeforeEconomyOp without OnAfterEconomyOpCommitted");

                plugin.BeforeOps.Clear();
                plugin.AfterOps.Clear();
                Assert(host.Economy.PurchaseCloneVessel(
                    xPid, 10, 10000, 2500, portPos, Quaternion.identity, wallNow, out VesselRecord buyCloneVr, out string buyErr) && buyCloneVr != null,
                    "PurchaseCloneVessel(10000) failed: " + buyErr);
                Assert(host.Economy.ApplyVesselRefit(xPid, new RefitStateMsg
                {
                    BoatIndex = 10000,
                    Generation = 2,
                    Outcome = RefitOutcome.Applied,
                    Parts = new[] { 1, 0 },
                    // RefitBody's native hull palette has at least five slots; this direct
                    // call uses the same valid payload as the gameplay wire.
                    CustomColors = new[] { 1, 2, 3, 4, 5 },
                    Sails = Array.Empty<NetSailConfiguration>(),
                }, wallNow), "ApplyVesselRefit(10000) failed");
                Assert(host.Economy.PurchaseExclusiveHouse(xPid, 202, 5000, wallNow, out string houseErr),
                    "PurchaseExclusiveHouse(202) failed: " + houseErr);
                Assert(host.Economy.SellCrewVessel(xPid, buyCloneVr.VesselId, 10000, _ => false, _ => false, wallNow, out _, out _, out string sellErr),
                    "SellCrewVessel(10000) failed: " + sellErr);

                Assert(plugin.BeforeOps.Count(o => o.OpKind == WalOpKind.BoatPurchase) == 3 &&
                       plugin.BeforeOps.Count(o => o.OpKind == WalOpKind.ShipyardRefit) == 1,
                    "Expected BeforeOps for clone purchase, house purchase, sell, and refit");
                Assert(plugin.AfterOps.Count(o => o.OpKind == WalOpKind.BoatPurchase) == 3 &&
                       plugin.AfterOps.Count(o => o.OpKind == WalOpKind.ShipyardRefit) == 1,
                    "Expected AfterOps for clone purchase, house purchase, sell, and refit");

                // Online reset-player deleted parked clone (>= 10000) in distant port and non-contract deck item despawn
                PortCatalogEntry distantPort = WorldPortCatalog.Ports.First(p => p.PortIndex == 9);
                Vector3 farHarborPos = new Vector3(distantPort.X, 2f, distantPort.Z);
                Assert(host.Economy.PurchaseCloneVessel(
                    xPid, 10, 10020, 2500, farHarborPos, Quaternion.identity, wallNow, out VesselRecord resetCloneVr, out string rcErr) && resetCloneVr != null,
                    "PurchaseCloneVessel(10020) failed: " + rcErr);
                uint nonContractItemId = host.Database.AllocateItemId();
                host.Database.Items[nonContractItemId] = new ItemRecord
                {
                    ItemId = nonContractItemId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = resetCloneVr.VesselId,
                    LocalPos = new Vector3(0.5f, 1f, 0.5f),
                };

                cY.ReceivedAll.Clear();
                cY.ReceivedLifecycles.Clear();
                host.ExecuteAdminCommand("reset-player \"" + IdentityCrypto.ToHex(cX.Identity.PublicKey) + "\"");
                PumpUntilAll(() =>
                    cY.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel &&
                        m.BoatIndex == 10020 &&
                        string.Equals(m.ErrorReason, "reset", StringComparison.Ordinal)) &&
                    cY.ReceivedAll.OfType<DespawnObjectMsg>().Any(d =>
                        d.Kind == (byte)NetObjKind.Item && d.InstanceId == unchecked((int)nonContractItemId)),
                    5000, host, cY);
                Assert(!host.Database.Vessels.ContainsKey(resetCloneVr.VesselId) &&
                       !host.Database.Items.ContainsKey(nonContractItemId),
                    "Reset player deleted clone >= 10000 and its non-contract item must be removed from Database");
            }
        }
    }

    private static void TestReviewHardeningFixes(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "review-hardening-fixes");
        string worldDir = Path.Combine(root, "world");
        Directory.CreateDirectory(root);

        var cfg = new ServerConfig
        {
            WorldId = "review-hardening-fixes",
            WorldName = "Review Hardening Bay",
            WorldDirectory = "world",
            Port = 0,
            UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "review hardening bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient())
            using (var cB = new TestUdpClient())
            {
                var plugin = new SmokePostMergeInterceptorPlugin();
                host.RegisterServerPlugin(plugin);

                JoinInteractiveClient(host, port, cfg, cA, "Alice", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                });
                JoinInteractiveClient(host, port, cfg, cB, "Bob", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                }, cA);
                PumpUntilAll(() => host.PlayingCount == 2 &&
                                   host.Clusterer.CurrentBubbles.Count == 1 &&
                                   host.Clusterer.CurrentBubbles.Values.First().LeaderNetId != 0u,
                    5000, host, cA, cB);

                ActiveBubble bubble = host.Clusterer.CurrentBubbles.Values.First();
                TestUdpClient leader = cA.AssignedNetId == bubble.LeaderNetId ? cA : cB;
                TestUdpClient follower = leader == cA ? cB : cA;

                PortCatalogEntry neverdin = WorldPortCatalog.Ports.First(p => p.PortIndex == 2);
                Vector3 shorePos = new Vector3(neverdin.X + 4f, 2f, neverdin.Z - 3f);

                // 1. CoordFrame.World + BoatIndex = ushort.MaxValue (BoatLocator.NoBoat) must be accepted for both SpawnObjectMsg and ItemStateMsg
                int noBoatSpawnId = unchecked((int)host.Database.AllocateItemId());
                follower.ReceivedAll.Clear();
                leader.Send(new SpawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item,
                    InstanceId = noBoatSpawnId,
                    PrefabIndex = 53,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = shorePos,
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                    Amount = 1f,
                    Health = 100f,
                    Sold = true,
                    CargoPort = -1,
                    MissionIndex = -1,
                    InventorySlot = -1,
                });
                PumpUntilAll(() =>
                    host.Database.Items.ContainsKey((uint)noBoatSpawnId) &&
                    follower.ReceivedAll.OfType<SpawnObjectMsg>().Any(m => m.InstanceId == noBoatSpawnId),
                    5000, host, cA, cB);
                ItemRecord noBoatRec = host.Database.Items[(uint)noBoatSpawnId];
                Assert(noBoatRec.Placement == ItemPlacementKind.WorldShore && noBoatRec.VesselId == Guid.Empty,
                    "Expected CoordFrame.World + NoBoat SpawnObjectMsg to persist as WorldShore");

                Vector3 movedShorePos = shorePos + new Vector3(2f, 0f, 1f);
                follower.ReceivedAll.Clear();
                leader.Send(new ItemStateMsg
                {
                    InstanceId = noBoatSpawnId,
                    PrefabIndex = 53,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Sold = true,
                    CargoPort = -1,
                    CrateId = 0,
                    HolderNetId = 0u,
                    InventorySlot = -1,
                    Pos = movedShorePos,
                    Rot = Quaternion.identity,
                    Vel = Vector3.zero,
                    Revision = 5u,
                    Amount = 1f,
                    Health = 95f,
                });
                PumpUntilAll(() =>
                    follower.ReceivedAll.OfType<ItemStateMsg>().Any(m => m.InstanceId == noBoatSpawnId && Math.Abs(m.Pos.x - movedShorePos.x) < 0.05f),
                    5000, host, cA, cB);
                Assert(Math.Abs(host.Database.Items[(uint)noBoatSpawnId].LocalPos.x - movedShorePos.x) < 0.05f &&
                       host.Database.Items[(uint)noBoatSpawnId].Placement == ItemPlacementKind.WorldShore,
                    "Expected CoordFrame.World + NoBoat ItemStateMsg to update DB LocalPos as WorldShore");

                // 2. BubbleCheckpointMsg.SettledItems must ignore VesselId=Empty on WorldShore/unsimulated-vessel items and preserve inv:102 CargoCarrier + Container parented items
                Guid aPid = cA.Identity.PlayerId;
                Guid aCrewId = host.Database.Players[aPid].CrewId;
                VesselRecord aVessel = host.Database.Vessels[host.Database.Crews[aCrewId].OwnedVesselIds[0]];
                VesselRecord unsimVessel = host.Database.Vessels.Values.First(v =>
                    v.VesselId != aVessel.VesselId && !bubble.SimulatedBoatIndices.Contains(v.BoatIndex));

                uint unsimDeckTargetId = host.Database.AllocateItemId();
                host.Database.Items[unsimDeckTargetId] = new ItemRecord
                {
                    ItemId = unsimDeckTargetId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = unsimVessel.VesselId,
                    LocalPos = new Vector3(0.4f, 1.1f, -0.5f),
                    ItemRevision = 1u,
                };
                uint cargoItemId = host.Database.AllocateItemId();
                host.Database.Items[cargoItemId] = new ItemRecord
                {
                    ItemId = cargoItemId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = aVessel.VesselId,
                    SceneKey = "inv:102",
                    LastConfirmedSceneKey = "inv:102",
                    LocalPos = new Vector3(0.2f, 1.0f, 0.2f),
                    ItemRevision = 1u,
                };
                uint nestedCrateItemId = host.Database.AllocateItemId();
                host.Database.Items[nestedCrateItemId] = new ItemRecord
                {
                    ItemId = nestedCrateItemId,
                    PrefabIndex = 54,
                    Placement = ItemPlacementKind.Container,
                    VesselId = aVessel.VesselId,
                    ParentItemId = cargoItemId,
                    LocalPos = new Vector3(0.1f, 0.2f, 0.3f),
                    ItemRevision = 1u,
                };

                leader.Send(new BubbleCheckpointMsg
                {
                    BubbleId = bubble.BubbleId,
                    BubbleEpoch = bubble.BubbleEpoch,
                    Tick = host.Database.ServerTick,
                    Vessels = Array.Empty<VesselCheckpointDto>(),
                    SettledItems = new[]
                    {
                        new SettledItemPoseDto { ItemId = (uint)noBoatSpawnId, VesselId = Guid.Empty, LocalPos = new Vector3(9f, 9f, 9f), LocalRot = Quaternion.identity, ItemRevision = 10u, Health = 100f, Amount = 1f },
                        new SettledItemPoseDto { ItemId = unsimDeckTargetId, VesselId = Guid.Empty, LocalPos = new Vector3(9f, 9f, 9f), LocalRot = Quaternion.identity, ItemRevision = 10u, Health = 100f, Amount = 1f },
                        new SettledItemPoseDto { ItemId = cargoItemId, VesselId = aVessel.VesselId, LocalPos = new Vector3(9f, 9f, 9f), LocalRot = Quaternion.identity, ItemRevision = 10u, Health = 100f, Amount = 1f },
                        new SettledItemPoseDto { ItemId = nestedCrateItemId, VesselId = aVessel.VesselId, LocalPos = new Vector3(9f, 9f, 9f), LocalRot = Quaternion.identity, ItemRevision = 10u, Health = 100f, Amount = 1f },
                    },
                });
                PumpAllClients(host, new[] { cA, cB }, 6);

                Assert(host.Database.Items[(uint)noBoatSpawnId].Placement == ItemPlacementKind.WorldShore &&
                       host.Database.Items[(uint)noBoatSpawnId].VesselId == Guid.Empty &&
                       Math.Abs(host.Database.Items[(uint)noBoatSpawnId].LocalPos.x - movedShorePos.x) < 0.05f,
                    "SettledItems with VesselId=Guid.Empty must not overwrite or promote WorldShore item");
                Assert(host.Database.Items[unsimDeckTargetId].VesselId == unsimVessel.VesselId &&
                       host.Database.Items[unsimDeckTargetId].Placement == ItemPlacementKind.VesselDeck &&
                       Math.Abs(host.Database.Items[unsimDeckTargetId].LocalPos.x - 0.4f) < 0.05f,
                    "SettledItems with VesselId=Guid.Empty must not overwrite deck item on unsimulated vessel");
                Assert(host.Database.Items[cargoItemId].SceneKey == "inv:102" &&
                       Math.Abs(host.Database.Items[cargoItemId].LocalPos.x - 0.2f) < 0.05f,
                    "SettledItems must not wipe inv:102 CargoCarrier SceneKey");
                Assert(host.Database.Items[nestedCrateItemId].Placement == ItemPlacementKind.Container &&
                       host.Database.Items[nestedCrateItemId].ParentItemId == cargoItemId &&
                       Math.Abs(host.Database.Items[nestedCrateItemId].LocalPos.x - 0.1f) < 0.05f,
                    "SettledItems must not flatten Container item placement");

                // 3. SellVessel broadcasts DespawnObjectMsg for deck items on sold boat + PortId == -1 off-port vs actual PortId in-port
                long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert(host.Economy.ApplyWalletDeltaExplicit(aPid, Guid.NewGuid(), 3, 25000, false, wallNow).Status == (byte)OperationReceiptStatus.Applied,
                    "Gold credit failed");
                Vector3 farSeaPos = new Vector3(0f, 0f, 0f);
                Assert(host.Economy.PurchaseCloneVessel(aPid, 10, 10050, 2000, shorePos, Quaternion.identity, wallNow, out VesselRecord sellCloneVr, out string pcErr) && sellCloneVr != null,
                    "PurchaseCloneVessel(10050) failed: " + pcErr);
                sellCloneVr.RealPos = farSeaPos;
                plugin.BeforeOps.Clear();
                plugin.AfterOps.Clear();
                Assert(host.Economy.ApplyVesselRefit(aPid, new RefitStateMsg
                {
                    BoatIndex = 10050,
                    Generation = 2,
                    Outcome = RefitOutcome.Applied,
                    Parts = new[] { 1 },
                    CustomColors = new[] { -1, -1, -1, -1, -1 },
                    Sails = Array.Empty<NetSailConfiguration>(),
                }, wallNow), "ApplyVesselRefit at sea failed");
                Assert(plugin.BeforeOps.Last().PortId == -1 && plugin.AfterOps.Last().PortId == -1,
                    "Expected PortId == -1 when vessel refits far from any port, got Before=" + plugin.BeforeOps.Last().PortId + " After=" + plugin.AfterOps.Last().PortId);

                sellCloneVr.RealPos = shorePos;
                uint soldDeckItemId = host.Database.AllocateItemId();
                host.Database.Items[soldDeckItemId] = new ItemRecord
                {
                    ItemId = soldDeckItemId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = sellCloneVr.VesselId,
                    LocalPos = new Vector3(0.3f, 1.0f, 0.3f),
                };
                uint soldNestedItemId = host.Database.AllocateItemId();
                host.Database.Items[soldNestedItemId] = new ItemRecord
                {
                    ItemId = soldNestedItemId,
                    PrefabIndex = 54,
                    Placement = ItemPlacementKind.Container,
                    VesselId = sellCloneVr.VesselId,
                    ParentItemId = soldDeckItemId,
                    LocalPos = new Vector3(0.05f, 0.1f, 0.05f),
                };

                using (var cBoot = new TestUdpClient())
                {
                    cBoot.SupportsInteractiveSpawn = true;
                    cBoot.Connect(port, cfg.WorldId, "LoadingPeer");
                    PumpUntilAll(() => cBoot.Peer != null && cBoot.Peer.ConnectionState == ConnectionState.Connected, 5000, host, cA, cB, cBoot);
                    cBoot.SendHello(cfg.WorldId, "LoadingPeer", host.Checkpoints.TemplateSha256);
                    PumpUntilAll(() => cBoot.ReceivedSpawnOptions.Count > 0, 5000, host, cA, cB, cBoot);
                    SpawnOptionDto bootOpt = cBoot.ReceivedSpawnOptions[cBoot.ReceivedSpawnOptions.Count - 1].Options.First(o => o.Region == 1);
                    cBoot.Send(new SpawnSelectMsg { OptionId = bootOpt.OptionId, Kind = bootOpt.Kind, Region = 1, VesselId = bootOpt.VesselId });
                    PumpUntilAll(() => cBoot.BootstrapEnds > 0, 5000, host, cA, cB, cBoot);
                    // cBoot is now in PeerJoinStage.LoadingBootstrap when SellVessel executes.

                    plugin.BeforeOps.Clear();
                    plugin.AfterOps.Clear();
                    cB.ReceivedAll.Clear();
                    cB.ReceivedLifecycles.Clear();
                    cBoot.ReceivedAll.Clear();
                    cBoot.ReceivedLifecycles.Clear();

                    cA.Send(new CrewActionRequestMsg { Action = CrewActionKind.SellVessel, TargetVesselId = sellCloneVr.VesselId, TargetBoatIndex = 10050 });
                    PumpUntilAll(() =>
                        cB.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.BoatIndex == 10050 && m.Succeeded) &&
                        cB.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.Kind == (byte)NetObjKind.Item && d.InstanceId == unchecked((int)soldDeckItemId)) &&
                        cB.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.Kind == (byte)NetObjKind.Item && d.InstanceId == unchecked((int)soldNestedItemId)),
                        5000, host, cA, cB, cBoot);
                    Assert(plugin.BeforeOps.Last().PortId == neverdin.PortIndex && plugin.AfterOps.Last().PortId == neverdin.PortIndex,
                        "Expected SellVessel near Neverdin to report PortId=" + neverdin.PortIndex + ", got " + plugin.AfterOps.Last().PortId);
                    Assert(host.Database.Items[soldDeckItemId].Placement == ItemPlacementKind.Tombstone &&
                           host.Database.Items[soldNestedItemId].Placement == ItemPlacementKind.Tombstone,
                        "Expected deck crate AND nested Container item on sold vessel to be tombstoned together");

                    cBoot.Send(new ClientBootstrapReadyMsg
                    {
                        SessionId = cBoot.AssignedNetId,
                        AppliedBaselineTick = cBoot.BaselineTick,
                        SceneLoadOk = true,
                    });
                    PumpUntilAll(() => cBoot.SpawnGrants > 0 && cBoot.CatchUpBarriers >= 3, 5000, host, cA, cB, cBoot);
                    cBoot.Send(new CatchUpAckMsg { SubscriptionId = cBoot.SubscriptionId, LastSeq = cBoot.MaxBarrierSeq });
                    PumpUntilAll(() => host.PlayingCount == 3, 5000, host, cA, cB, cBoot);

                    Assert(cBoot.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.BoatIndex == 10050 && m.Succeeded) &&
                           cBoot.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.Kind == (byte)NetObjKind.Item && d.InstanceId == unchecked((int)soldDeckItemId)) &&
                           cBoot.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.Kind == (byte)NetObjKind.Item && d.InstanceId == unchecked((int)soldNestedItemId)),
                        "LoadingBootstrap peer must receive queued sold vessel removal and deck/nested item despawns on catch-up");
                }
            }
        }
    }

    private static void TestIteration2Regressions(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "iteration2-regressions");
        string worldDir = Path.Combine(root, "world");
        Directory.CreateDirectory(root);

        var cfg = new ServerConfig
        {
            WorldId = "iteration2-regressions",
            WorldName = "Iteration 2 Test Harbor",
            WorldDirectory = "world",
            Port = 0,
            UseRealStarterWorld = false,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
            AllowAllOnlineSleepFastForward = true,
        };

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "iteration2 bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient())
            using (var cB = new TestUdpClient())
            {
                var iter2Mod = MakeModRec("com.smoke.iter2", ModRequirementPolicy.SessionSymmetric, schema: 1);
                cA.PendingClientModApis = new[] { iter2Mod };
                cB.PendingClientModApis = new[] { iter2Mod };
                JoinInteractiveClient(host, port, cfg, cA, "Alice", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                });
                JoinInteractiveClient(host, port, cfg, cB, "Bob", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                }, cA);
                PumpUntilAll(() => host.PlayingCount == 2 && host.Clusterer.CurrentBubbles.Count == 1, 5000, host, cA, cB);

                Guid aPid = cA.Identity.PlayerId;
                Guid bPid = cB.Identity.PlayerId;
                VesselRecord aVessel = host.Database.Vessels.Values.First(v => v.OwnerCrewId == host.Database.Players[aPid].CrewId);
                VesselRecord bVessel = host.Database.Vessels.Values.First(v => v.OwnerCrewId == host.Database.Players[bPid].CrewId);

                // 1. Sleep tavern upgrade: boat sleeper starts warp (_warpTavern=false), 2nd peer enters tavern sleep without breaking warp -> waits past 4.5h until morning (reason="morning")
                PortCatalogEntry goldRock = WorldPortCatalog.Ports.First(p => p.PortIndex == 0);
                host.Database.TimeOfDay = 21.0f;
                cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip });
                cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.Afk | SleepPresenceMsg.Timeskip });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.WarpActive && w.SleepingCount == 1 && w.TimeScale == 144f),
                    5000, host, cA, cB);

                cA.ReceivedAll.Clear();
                cB.ReceivedAll.Clear();
                cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip | SleepPresenceMsg.Tavern });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.WarpActive && w.SleepingCount == 2), 5000, host, cA, cB);

                // Server ticks advance game time. Step the separate presence/timeout clock
                // only 2ms per simulated tick so even the long tavern case stays below its TTL.
                int WarpTicks(double hours) =>
                    (int)Math.Ceiling(hours * cfg.TicksPerSecond * WorldClockStateMsg.SecondsPerGameHour / 144d);
                long simMs = host.ClockMs + 100L;
                void TickWarpClock() => host.Tick(simMs += 2L);
                // Beyond the 4.5h boat cutoff, the upgraded tavern mode should still be active.
                for (int step = 0; step < WarpTicks(5.25); step++)
                    TickWarpClock();
                PumpAllClients(host, new[] { cA, cB }, 2);
                Assert(!cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded),
                    "Tavern-upgraded warp must not terminate early at 4.5 game hours");

                for (int step = 0; step < WarpTicks(9); step++)
                    TickWarpClock();
                PumpUntilAll(() => cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded),
                    5000, host, cA, cB);
                var notice = cA.ReceivedAll.OfType<GameplayNoticeMsg>().Last(n => n.Kind == GameplayNoticeKind.SleepEnded);
                Assert(string.Equals(notice.Detail ?? "", "morning", StringComparison.Ordinal),
                    "Expected active sleep warp to upgrade to tavern morning mode, got reason=" + (notice.Detail ?? ""));

                cA.Send(new SleepPresenceMsg { Flags = 0 });
                cB.Send(new SleepPresenceMsg { Flags = 0 });
                PumpUntilAll(() => !cA.ReceivedWorldClocks.Last().WarpActive, 5000, host, cA, cB);

                // 1b. Mid-warp morning-band tavern upgrade (_warpTavernStartGameHours):
                // If boat sleepers upgrade to tavern sleep when already past 3.3h and inside 06:50-07:48 solar morning,
                // tavern morning minimum (3.3h) must start from tavern transition instead of exiting immediately.
                simMs += 4000L;
                host.Tick(simMs);
                cA.ReceivedAll.Clear();
                cB.ReceivedAll.Clear();
                cA.ReceivedWorldClocks.Clear();
                cB.ReceivedWorldClocks.Clear();
                cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip });
                cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.Afk | SleepPresenceMsg.Timeskip });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.WarpActive && w.SleepingCount == 1 && w.TimeScale == 144f),
                    5000, host, cA, cB);
                host.Database.TimeOfDay = 3.75f;

                for (int step = 0; step < WarpTicks(3.6); step++)
                    TickWarpClock();

                cA.ReceivedAll.Clear();
                cB.ReceivedAll.Clear();
                cA.ReceivedWorldClocks.Clear();
                cB.ReceivedWorldClocks.Clear();
                cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip });
                cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip | SleepPresenceMsg.Tavern });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.WarpActive && w.SleepingCount == 2), 5000, host, cA, cB);

                for (int step = 0; step < WarpTicks(0.3); step++)
                    TickWarpClock();
                PumpAllClients(host, new[] { cA, cB }, 2);
                Assert(!cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded),
                    "Morning-band upgrade to tavern sleep must not exit before 3.3 tavern game hours");

                // If the current morning is too early, allow the full tavern ceiling.
                for (int step = 0; step < WarpTicks(23); step++)
                {
                    TickWarpClock();
                    if (step % 50 == 0)
                    {
                        cA.Net.PollEvents();
                        cB.Net.PollEvents();
                        if (cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded))
                            break;
                    }
                }
                PumpUntilAll(() => cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded),
                    5000, host, cA, cB);
                var tavernUpgradeNotice = cA.ReceivedAll.OfType<GameplayNoticeMsg>().Last(n => n.Kind == GameplayNoticeKind.SleepEnded);
                Assert(string.Equals(tavernUpgradeNotice.Detail ?? "", "morning", StringComparison.Ordinal),
                    "Upgraded morning-band tavern sleep must finish under the tavern rules, got reason=" + (tavernUpgradeNotice.Detail ?? ""));

                cA.ReceivedWorldClocks.Clear();
                cB.ReceivedWorldClocks.Clear();
                cA.Send(new SleepPresenceMsg { Flags = 0 });
                cB.Send(new SleepPresenceMsg { Flags = 0 });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Count > 0 && !cA.ReceivedWorldClocks.Last().WarpActive, 5000, host, cA, cB);

                // 1c. Night-to-tavern mid-warp upgrade exits on solar dawn (< 15h slept, well below 21.5h ceiling)
                simMs += 4000L;
                host.Tick(simMs);
                cA.ReceivedAll.Clear();
                cB.ReceivedAll.Clear();
                cA.ReceivedWorldClocks.Clear();
                cB.ReceivedWorldClocks.Clear();
                cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip });
                cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.Afk | SleepPresenceMsg.Timeskip });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.WarpActive && w.SleepingCount == 1 && w.TimeScale == 144f),
                    5000, host, cA, cB);
                host.Database.TimeOfDay = 21.0f;

                for (int step = 0; step < WarpTicks(3.6); step++)
                    TickWarpClock();

                cA.ReceivedAll.Clear();
                cB.ReceivedAll.Clear();
                cA.ReceivedWorldClocks.Clear();
                cB.ReceivedWorldClocks.Clear();
                cA.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip });
                cB.Send(new SleepPresenceMsg { Flags = SleepPresenceMsg.InBed | SleepPresenceMsg.Wants | SleepPresenceMsg.Timeskip | SleepPresenceMsg.Tavern });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Any(w => w.WarpActive && w.SleepingCount == 2), 5000, host, cA, cB);

                int nightSteps = 0;
                int dawnTickBudget = WarpTicks(11);
                for (; nightSteps < dawnTickBudget; nightSteps++)
                {
                    TickWarpClock();
                    if (nightSteps % 25 == 0)
                    {
                        Thread.Sleep(1);
                        cA.Net.PollEvents();
                        cB.Net.PollEvents();
                        if (cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded))
                            break;
                    }
                }
                PumpUntilAll(() => cA.ReceivedAll.OfType<GameplayNoticeMsg>().Any(n => n.Kind == GameplayNoticeKind.SleepEnded),
                    5000, host, cA, cB);
                var dawnNotice = cA.ReceivedAll.OfType<GameplayNoticeMsg>().Last(n => n.Kind == GameplayNoticeKind.SleepEnded);
                // Not the step count: the notice comes over UDP and may lag. Without a wake-up the clock would pass 10:00.
                Assert(host.Database.TimeOfDay >= 6.5f &&
                       host.Database.TimeOfDay <= 10.0f &&
                       string.Equals(dawnNotice.Detail ?? "", "morning", StringComparison.Ordinal),
                    "Night-to-tavern mid-warp upgrade must wake on actual solar morning, steps=" + nightSteps + ", timeOfDay=" + host.Database.TimeOfDay.ToString("F2") + ", reason=" + (dawnNotice.Detail ?? ""));

                cA.ReceivedWorldClocks.Clear();
                cB.ReceivedWorldClocks.Clear();
                cA.Send(new SleepPresenceMsg { Flags = 0 });
                cB.Send(new SleepPresenceMsg { Flags = 0 });
                PumpUntilAll(() => cA.ReceivedWorldClocks.Count > 0 && !cA.ReceivedWorldClocks.Last().WarpActive, 5000, host, cA, cB);

                // Purchase an explicit cloned boat (>= 10000) for Bob so reset-player deletes bCloneVr & removes it from Database.Vessels
                long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert(host.Economy.ApplyWalletDeltaExplicit(bPid, Guid.NewGuid(), 3, 25000, false, wallNow).Status == (byte)OperationReceiptStatus.Applied,
                    "Gold credit failed");
                Assert(host.Economy.PurchaseCloneVessel(bPid, 10, 10060, 2000, new Vector3(goldRock.X + 8f, 1f, goldRock.Z), Quaternion.identity, wallNow, out VesselRecord bCloneVr, out string pcErr) && bCloneVr != null,
                    "PurchaseCloneVessel(10060) failed: " + pcErr);

                // 2. Moved-crate child preservation during reset-player + StepClustering ModStateBaseline on InteractiveChannel
                uint movedCrateId = host.Database.AllocateItemId();
                host.Database.Items[movedCrateId] = new ItemRecord
                {
                    ItemId = movedCrateId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = aVessel.VesselId,
                    LocalPos = new Vector3(0.2f, 1.0f, 0.2f),
                };
                uint movedChildId = host.Database.AllocateItemId();
                host.Database.Items[movedChildId] = new ItemRecord
                {
                    ItemId = movedChildId,
                    PrefabIndex = 54,
                    Placement = ItemPlacementKind.Container,
                    VesselId = bCloneVr.VesselId, // Stale child VesselId from reset player's cloned boat!
                    ParentItemId = movedCrateId,
                    LocalPos = new Vector3(0.1f, 0.1f, 0.1f),
                };
                uint shoreCrateId = host.Database.AllocateItemId();
                host.Database.Items[shoreCrateId] = new ItemRecord
                {
                    ItemId = shoreCrateId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.WorldShore,
                    VesselId = Guid.Empty,
                    LocalPos = new Vector3(goldRock.X + 2f, 1.5f, goldRock.Z),
                };
                uint shoreChildId = host.Database.AllocateItemId();
                host.Database.Items[shoreChildId] = new ItemRecord
                {
                    ItemId = shoreChildId,
                    PrefabIndex = 54,
                    Placement = ItemPlacementKind.Container,
                    VesselId = bCloneVr.VesselId, // Stale child VesselId from reset player's cloned boat!
                    ParentItemId = shoreCrateId,
                    LocalPos = new Vector3(goldRock.X + 2f, 1.6f, goldRock.Z),
                };
                uint stayedCrateId = host.Database.AllocateItemId();
                host.Database.Items[stayedCrateId] = new ItemRecord
                {
                    ItemId = stayedCrateId,
                    PrefabIndex = 53,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = bCloneVr.VesselId,
                    LocalPos = new Vector3(0.4f, 1.0f, 0.4f),
                };
                uint stayedChildId = host.Database.AllocateItemId();
                host.Database.Items[stayedChildId] = new ItemRecord
                {
                    ItemId = stayedChildId,
                    PrefabIndex = 54,
                    Placement = ItemPlacementKind.Container,
                    VesselId = bCloneVr.VesselId,
                    ParentItemId = stayedCrateId,
                    LocalPos = new Vector3(0.4f, 1.1f, 0.4f),
                };

                cA.ReceivedAll.Clear();
                cA.ReceivedChannelMessages.Clear();
                cA.ReceivedLifecycles.Clear();
                host.ExecuteAdminCommand("reset-player \"" + IdentityCrypto.ToHex(cB.Identity.PublicKey) + "\"");
                PumpUntilAll(() =>
                    !host.Database.Vessels.ContainsKey(bCloneVr.VesselId) &&
                    cA.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.InstanceId == unchecked((int)stayedCrateId)),
                    5000, host, cA);

                Assert(host.Database.Items.ContainsKey(movedCrateId) &&
                       host.Database.Items.ContainsKey(movedChildId) &&
                       host.Database.Items.ContainsKey(shoreCrateId) &&
                       host.Database.Items.ContainsKey(shoreChildId),
                    "ApplyResetPlayer must preserve crate+child moved onto surviving vessel or shore despite stale child VesselId");
                Assert(!host.Database.Items.ContainsKey(stayedCrateId) &&
                       !host.Database.Items.ContainsKey(stayedChildId),
                    "ApplyResetPlayer must delete crate+child still attached to reset player's vessel");

                // 3. StepClustering sends Vessel ModStateBaselineMsg strictly on PeerExt.InteractiveChannel after bubble merge
                uint aliceBubbleEpoch = host.Clusterer.CurrentBubbles[cA.BubbleId].BubbleEpoch;
                cA.Send(new ModStateWriteMsg
                {
                    ClientRequestGuid = Guid.NewGuid(),
                    WriteMode = ModStateWriteMode.DurableWalTransaction,
                    ModId = iter2Mod.ModId,
                    BubbleEpoch = aliceBubbleEpoch,
                    Ops = new[]
                    {
                        new ModStateWriteOp
                        {
                            Scope = ModStateScope.Vessel,
                            KeyId = 1,
                            EntityGuid = aVessel.VesselId,
                            Visibility = ModVisibility.Public,
                            WritePolicy = ModWritePolicy.AnyAuthenticatedPeer,
                            Value = new byte[] { 1, 2, 3, 4 },
                        },
                    },
                });
                PumpUntilAll(() => host.ModApi.BuildVesselScopeBaselines(ModBaselineReason.VesselHandover, cA.PendingClientModApis, new[] { aVessel.BoatIndex }, 0.0, 0.0)
                    .Any(m => m.Entries != null && m.Entries.Length > 0), 5000, host, cA);

                using (var cC = new TestUdpClient())
                {
                    cC.PendingClientModApis = new[] { iter2Mod };
                    JoinInteractiveClient(host, port, cfg, cC, "Charlie", opts =>
                    {
                        SpawnOptionDto o = opts.Options.First(x => x.Region == 1);
                        return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 1, VesselId = o.VesselId };
                    }, cA);
                    PumpUntilAll(() => host.PlayingCount == 2 && host.Clusterer.CurrentBubbles.Count == 2, 5000, host, cA, cC);

                    // 3a. WorldJoin ModStateBaseline messages from HandleClientBootstrapReady arrive on PeerExt.InteractiveChannel
                    var joinBaselines = cC.ReceivedChannelMessages.Where(m => m.Type == MsgType.ModStateBaseline).ToList();
                    Assert(joinBaselines.Count > 0 && joinBaselines.All(m => m.Channel == PeerExt.InteractiveChannel),
                        "HandleClientBootstrapReady must send WorldJoin ModStateBaseline messages on PeerExt.InteractiveChannel");

                    // 3b. Per-session GetEmbeddedClientFlushCounters must isolate remote peer updates from Alice's counters
                    host.GetEmbeddedClientFlushCounters(aPid, out long aCpBefore, out long aCsBefore);
                    host.GetEmbeddedClientFlushCounters(cC.Identity.PlayerId, out long cCpBefore, out long cCsBefore);
                    uint cBubbleEpoch = host.Clusterer.CurrentBubbles[cC.BubbleId].BubbleEpoch;
                    cC.Send(new PlayerCharacterStateMsg { Food = 90f, Water = 90f, Sleep = 90f, Vitamins = 50f, Protein = 50f, LastVisitedPort = 0 });
                    cC.Send(new BubbleCheckpointMsg
                    {
                        BubbleId = cC.BubbleId,
                        BubbleEpoch = cBubbleEpoch,
                        Tick = host.ClockMs + 2000L,
                        Vessels = Array.Empty<VesselCheckpointDto>(),
                        SettledItems = Array.Empty<SettledItemPoseDto>(),
                    });
                    PumpUntilAll(() =>
                    {
                        host.GetEmbeddedClientFlushCounters(cC.Identity.PlayerId, out long cCpNow, out long cCsNow);
                        return cCpNow > cCpBefore && cCsNow > cCsBefore;
                    }, 5000, host, cA, cC);
                    host.GetEmbeddedClientFlushCounters(aPid, out long aCpAfter, out long aCsAfter);
                    Assert(aCpAfter == aCpBefore && aCsAfter == aCsBefore,
                        "Remote peer checkpoints and char-states must not increment Alice's per-session flush counters");

                    VesselRecord cVessel = host.Database.Vessels.Values.First(v => v.OwnerCrewId == host.Database.Players[cC.Identity.PlayerId].CrewId);
                    Vector3 mergePos = aVessel.RealPos + new Vector3(20f, 0f, 0f);
                    cVessel.RealPos = mergePos;
                    cA.ReceivedChannelMessages.Clear();
                    cC.ReceivedChannelMessages.Clear();
                    cC.Send(new PlayerStateMsg
                    {
                        NetId = cC.AssignedNetId,
                        Tick = host.ClockMs + 5000L,
                        Frame = CoordFrame.World,
                        BoatIndex = ushort.MaxValue,
                        Pos = mergePos,
                        Rot = Quaternion.identity,
                    });
                    PumpAllClients(host, new[] { cA, cC }, 3);
                    host.StepClustering(host.ClockMs + 60000L, forceRun: true);
                    PumpUntilAll(() =>
                        cA.ReceivedChannelMessages.Concat(cC.ReceivedChannelMessages).Any(m =>
                            m.Type == MsgType.ModStateBaseline &&
                            m.Channel == PeerExt.InteractiveChannel &&
                            m.Msg is ModStateBaselineMsg bm &&
                            bm.Entries != null &&
                            bm.Entries.Any(e => e.Scope == ModStateScope.Vessel && e.ModId == iter2Mod.ModId)),
                        5000, host, cA, cC);

                    // 3c. WaitingCatchUpAck ModStateDelta & PeerDirectoryDelta arrive on InteractiveChannel (no Ch 0 vs Ch 2 overtake)
                    using (var cD = new TestUdpClient())
                    {
                        cD.PendingClientModApis = new[] { iter2Mod };
                        cD.SupportsInteractiveSpawn = true;
                        cD.Connect(port, cfg.WorldId, "Diana");
                        PumpUntilAll(() => cD.Peer != null && cD.Peer.ConnectionState == ConnectionState.Connected, 5000, host, cA, cC, cD);
                        cD.SendHello(cfg.WorldId, "Diana", host.Checkpoints.TemplateSha256);
                        PumpUntilAll(() => cD.ReceivedSpawnOptions.Count > 0, 5000, host, cA, cC, cD);
                        SpawnOptionDto dOpt = cD.ReceivedSpawnOptions.Last().Options.First(x => x.Region == 2);
                        cD.Send(new SpawnSelectMsg { OptionId = dOpt.OptionId, Kind = dOpt.Kind, Region = 2, VesselId = dOpt.VesselId });
                        PumpUntilAll(() => cD.BootstrapEnds > 0, 5000, host, cA, cC, cD);
                        cD.Send(new ClientBootstrapReadyMsg { SessionId = cD.AssignedNetId, AppliedBaselineTick = cD.BaselineTick, SceneLoadOk = true });
                        PumpUntilAll(() => cD.SpawnGrants > 0 && cD.CatchUpBarriers >= 3, 5000, host, cA, cC, cD);

                        cD.ReceivedChannelMessages.Clear();
                        cA.Send(new ModStateWriteMsg
                        {
                            ClientRequestGuid = Guid.NewGuid(),
                            WriteMode = ModStateWriteMode.DurableWalTransaction,
                            ModId = iter2Mod.ModId,
                            BubbleEpoch = host.Clusterer.CurrentBubbles[cA.BubbleId].BubbleEpoch,
                            Ops = new[]
                            {
                                new ModStateWriteOp
                                {
                                    Scope = ModStateScope.Global,
                                    KeyId = 2,
                                    Visibility = ModVisibility.Public,
                                    WritePolicy = ModWritePolicy.AnyAuthenticatedPeer,
                                    Value = new byte[] { 9, 8, 7 },
                                },
                            },
                        });
                        cC.Net.DisconnectPeer(cC.Peer);
                        PumpUntilAll(() =>
                            cD.ReceivedChannelMessages.Any(m =>
                                m.Type == MsgType.ModStateDelta &&
                                m.Msg is ModStateDeltaMsg dm &&
                                dm.ModId == iter2Mod.ModId) &&
                            cD.ReceivedChannelMessages.Any(m =>
                                m.Type == MsgType.ModStateDelta &&
                                m.Msg is ModStateDeltaMsg pdm &&
                                pdm.ModId == ModStateStore.SystemPeerDirectoryModId &&
                                pdm.Entries != null &&
                                pdm.Entries.Any(e => (e.DeltaFlags & ModStateDeltaFlags.Deleted) != 0)),
                            5000, host, cA, cD);

                        var waitingDeltas = cD.ReceivedChannelMessages.Where(m => m.Type == MsgType.ModStateDelta).ToList();
                        Assert(waitingDeltas.Count >= 2 && waitingDeltas.All(m => m.Channel == PeerExt.InteractiveChannel),
                            "WaitingCatchUpAck ModStateDelta & PeerDirectoryDelta must arrive on PeerExt.InteractiveChannel");
                        cD.Send(new CatchUpAckMsg { SubscriptionId = cD.SubscriptionId, LastSeq = cD.MaxBarrierSeq });
                        PumpUntilAll(() => host.PlayingCount == 2, 5000, host, cA, cD);
                    }
                }
            }
        }
    }

    private static void CompleteFixtureStarterHandover(WorldServerHost host, ushort boat, params TestUdpClient[] clients)
    {
        // Test clients do not run the Unity takeover controller. Explicitly
        // acknowledge the offered lease from the receiver, not private DB state.
        var sent = new HashSet<uint>();
        PumpUntilAll(() =>
        {
            if (!host.Handovers.HasActiveHandover(boat)) return true;
            foreach (var client in clients)
            {
                var snapshot = client.ReceivedAll.OfType<VesselHandoverSnapshotMsg>().LastOrDefault(m => m.BoatIndex == boat);
                if (snapshot != null && sent.Add(snapshot.HandoverId))
                    client.Send(new VesselHandoverCommitMsg { BoatIndex = boat, NewEpoch = snapshot.NewEpoch,
                        HandoverId = snapshot.HandoverId, EngagedAtTick = host.Database.ServerTick });
            }
            return false;
        }, 8000, host, clients);
    }

    private static void TestStarterBoatGuestJoinClaimLimitAndIdleStorage(string tempRoot)
    {
        string root = Path.Combine(tempRoot, "starter-boat-plan-145");
        string worldDir = Path.Combine(root, "world");
        Directory.CreateDirectory(root);

        var cfg = new ServerConfig
        {
            WorldId = "starter-plan-145",
            WorldName = "Starter Plan Harbor",
            WorldDirectory = "world",
            Port = 0,
            UseRealStarterWorld = true,
            StartRegion = 0,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
            StoreIdleStarterBoatAfterDays = 7,
        };
        // Verify ServerConfig JSON round-trip for StoreIdleStarterBoatAfterDays
        ServerConfig roundTrippedCfg = ServerConfig.FromJson(cfg.ToJson());
        Assert(roundTrippedCfg.StoreIdleStarterBoatAfterDays == 7,
            "ServerConfig must round-trip StoreIdleStarterBoatAfterDays=7");

        ClientIdentity aliceId = IdentityCrypto.GenerateIdentity();
        ClientIdentity bobId = IdentityCrypto.GenerateIdentity();
        ClientIdentity carolId = IdentityCrypto.GenerateIdentity();
        ClientIdentity daveId = IdentityCrypto.GenerateIdentity();
        uint bobCrateId = 900101u;
        uint bobNestedId = 900102u;
        Guid bobVesselId;
        Guid carolVesselId;
        Guid daveVesselId;
        Vector3 bobInitialPos;

        WorldDatabase.GetRegionStarterSpec(0, out _, out _, out _, out Vector3 neverdinDock, out _, out _, out _, out _, out _, out _);
        WorldDatabase.GetRegionStarterSpec(2, out _, out _, out _, out Vector3 sirenDock, out _, out _, out _, out _, out _, out _);

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "starter-plan bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient(aliceId))
            using (var cB = new TestUdpClient(bobId))
            using (var cC = new TestUdpClient(carolId))
            using (var cD = new TestUdpClient(daveId))
            {
                // 1. Alice joins Neverdin and receives starter boat #10 on pier berth 0
                JoinInteractiveClient(host, port, cfg, cA, "Alice", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Kind == 0 && x.Region == 0);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 0, VesselId = o.VesselId };
                });
                PumpUntilAll(() => host.PlayingCount == 1 && cA.ReceivedCrewRosters.Count > 0, 5000, host, cA);
                VesselRecord aVessel = host.Database.Vessels.Values.Single();
                Assert(aVessel.BoatIndex == 10 && aVessel.IsStarterVessel && aVessel.StarterRegion == 0 && !aVessel.HasLeftStarterHarbour,
                    "Alice must receive starter boat #10 marked as untouched starter in region 0");
                Assert(host.Database.Players[aliceId.PlayerId].StarterBoatGranted &&
                       !cA.ReceivedCrewRosters.Last().CanClaimStarterBoat,
                    "Alice must have StarterBoatGranted=true and CanClaimStarterBoat=false");

                // 2. Bob, Carol, Dave join Alice's online boat (Kind = 1) as guests in solo_teams -> 0 new boats created
                foreach (var guest in new[] { (cB, "Bob"), (cC, "Carol"), (cD, "Dave") })
                {
                    TestUdpClient gc = guest.Item1;
                    string gName = guest.Item2;
                    JoinInteractiveClient(host, port, cfg, gc, gName, opts =>
                    {
                        SpawnOptionDto guestOpt = opts.Options.FirstOrDefault(x => x.Kind == 1 && x.VesselId == aVessel.VesselId);
                        Assert(guestOpt != null && guestOpt.Region == byte.MaxValue,
                            gName + " must see Alice's active boat as a Kind=1 (Region=255) guest join option in solo_teams");
                        return new SpawnSelectMsg { OptionId = guestOpt.OptionId, Kind = guestOpt.Kind, Region = guestOpt.Region, VesselId = guestOpt.VesselId };
                    }, cA, cB, cC, cD);
                }
                PumpUntilAll(() => host.PlayingCount == 4 &&
                                   cB.ReceivedCrewRosters.Count > 0 &&
                                   cC.ReceivedCrewRosters.Count > 0 &&
                                   cD.ReceivedCrewRosters.Count > 0, 5000, host, cA, cB, cC, cD);

                Assert(host.Database.Vessels.Count == 1,
                    "Guest joins in solo_teams must create 0 new boats; found " + host.Database.Vessels.Count);
                PlayerRecord bobPr = host.Database.Players[bobId.PlayerId];
                Assert(bobPr.CrewId != host.Database.Players[aliceId.PlayerId].CrewId &&
                       !bobPr.StarterBoatGranted &&
                       bobPr.Currencies[0] == 60 && bobPr.Currencies[2] == 0 && bobPr.CurrentCurrency == 0 &&
                       cB.ReceivedCrewRosters.Last().CanClaimStarterBoat,
                    "Bob must stay in his own solo crew with Al'Ankh currency (not clamped Region 2), StarterBoatGranted=false, and CanClaimStarterBoat=true");

                // 3. Bob tries ClaimStarterBoat far from starter ports -> rejected
                cB.ReceivedLifecycles.Clear();
                cB.Send(new PlayerStateMsg
                {
                    NetId = cB.AssignedNetId,
                    Tick = host.ClockMs + 100L,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = new Vector3(12000f, 3f, 12000f),
                    Rot = Quaternion.identity,
                });
                PumpAllClients(host, new[] { cA, cB, cC, cD }, 4);
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterBoat });
                PumpUntilAll(() => cB.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && !m.Succeeded),
                    5000, host, cA, cB, cC, cD);
                Assert(host.Database.Vessels.Count == 1 && !host.Database.Players[bobId.PlayerId].StarterBoatGranted,
                    "ClaimStarterBoat away from starter ports must be rejected without granting a boat");

                // 4. Bob moves to Neverdin dock and claims his free starter boat -> succeeds on pier berth 1
                cB.ReceivedLifecycles.Clear();
                cA.ReceivedLifecycles.Clear();
                cB.Send(new PlayerStateMsg
                {
                    NetId = cB.AssignedNetId,
                    Tick = host.ClockMs + 500L,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = neverdinDock,
                    Rot = Quaternion.identity,
                });
                PumpAllClients(host, new[] { cA, cB, cC, cD }, 4);
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterBoat });
                PumpUntilAll(() => cB.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.Succeeded && m.ErrorReason == "starter"),
                    5000, host, cA, cB, cC, cD);

                VesselRecord bobVessel = host.Database.Vessels.Values.Single(v => v.OwnerCrewId == host.Database.Players[bobId.PlayerId].CrewId);
                bobVesselId = bobVessel.VesselId;
                bobInitialPos = bobVessel.RealPos;
                Assert(bobVessel.BoatIndex >= WorldDatabase.FirstClonedBoatIndex &&
                       bobVessel.IsStarterVessel &&
                       bobVessel.StarterRegion == 0 &&
                       bobVessel.NeedsInitialDockMooring &&
                       bobVessel.StarterSetPending &&
                       host.Database.Players[bobId.PlayerId].StarterBoatGranted &&
                       !cB.ReceivedCrewRosters.Last().CanClaimStarterBoat,
                    "Bob's claimed starter boat must spawn at Neverdin pier berth 1 and flip StarterBoatGranted=true");

                // 5. Bob tries ClaimStarterBoat a second time -> strictly rejected (1 free starter boat per player lifetime)
                cB.ReceivedLifecycles.Clear();
                cB.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterBoat });
                PumpUntilAll(() => cB.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && !m.Succeeded),
                    5000, host, cA, cB, cC, cD);
                Assert(host.Database.Vessels.Count == 2,
                    "Second ClaimStarterBoat must be rejected; vessel count must remain 2");

                // Simulate starter set already claimed on Bob's boat so we also verify restore does not re-grant StarterSetPending
                bobVessel.StarterSetPending = false;
                // Place deck crate + nested item on Bob's boat
                host.Database.Items[bobCrateId] = new ItemRecord
                {
                    ItemId = bobCrateId,
                    PrefabIndex = 50,
                    Placement = ItemPlacementKind.VesselDeck,
                    VesselId = bobVesselId,
                    LocalPos = new Vector3(0.2f, 0.9f, 0.3f),
                    LocalRot = Quaternion.identity,
                    Health = 1f,
                    Amount = 1f,
                    ItemRevision = 1u,
                };
                host.Database.Items[bobNestedId] = new ItemRecord
                {
                    ItemId = bobNestedId,
                    PrefabIndex = 51,
                    Placement = ItemPlacementKind.Container,
                    VesselId = bobVesselId,
                    ParentItemId = bobCrateId,
                    LocalPos = Vector3.zero,
                    LocalRot = Quaternion.identity,
                    Health = 1f,
                    Amount = 1f,
                    ItemRevision = 1u,
                };

                // 6. Disconnect Bob and test idle starter boat storage threshold
                cB.Net.DisconnectPeer(cB.Peer);
                PumpUntilAll(() => host.PlayingCount == 3 && !host.Database.Players[bobId.PlayerId].IsOnline, 5000, host, cA, cC, cD);
                long bobLastSeen = host.Database.Players[bobId.PlayerId].LastSeenUtcMs;
                Assert(bobLastSeen > 0L, "Bob's LastSeenUtcMs must be recorded on disconnect");

                Assert(host.SweepIdleStarterBoats(bobLastSeen + 6L * 86400000L, host.ClockMs + 1000L) == 0,
                    "Idle starter boat must not be stored before StoreIdleStarterBoatAfterDays (6 < 7)");

                // Simulate an offline guest from another crew standing aboard Bob's starter boat before it enters storage
                PlayerRecord carolPrBeforeStore = host.Database.Players[carolId.PlayerId];
                SupportAnchorKind savedCarolKind = carolPrBeforeStore.SupportKind;
                Guid savedCarolVessel = carolPrBeforeStore.SupportVesselId;
                ushort savedCarolBoat = carolPrBeforeStore.SupportBoatIndex;
                Vector3 savedCarolPos = carolPrBeforeStore.SupportPos;
                carolPrBeforeStore.SupportKind = SupportAnchorKind.Vessel;
                carolPrBeforeStore.SupportVesselId = bobVesselId;
                carolPrBeforeStore.SupportBoatIndex = bobVessel.BoatIndex;
                carolPrBeforeStore.SupportPos = new Vector3(0f, 1.8f, 0f);
                // Temporarily mark Carol offline to verify storing Bob's boat disembarks non-crew passengers safely to dock shore
                cC.Net.DisconnectPeer(cC.Peer);
                PumpUntilAll(() => !host.Database.Players[carolId.PlayerId].IsOnline, 5000, host, cA, cD);

                CompleteFixtureStarterHandover(host, bobVessel.BoatIndex, cA, cD);
                cA.ReceivedLifecycles.Clear();
                cA.ReceivedAll.Clear();
                uint bobGenBeforeStore = bobVessel.Generation;
                int storedNow = host.SweepIdleStarterBoats(bobLastSeen + 8L * 86400000L, host.ClockMs + 2000L);
                Assert(storedNow == 1 && bobVessel.IsStored && bobVessel.StoredAtUtcMs > 0L,
                    "Bob's untouched starter boat must be stored after 8 days offline");
                Assert(carolPrBeforeStore.SupportKind == SupportAnchorKind.Shore &&
                       carolPrBeforeStore.SupportVesselId == Guid.Empty &&
                       carolPrBeforeStore.SupportBoatIndex == 0 &&
                       (carolPrBeforeStore.SupportPos - neverdinDock).sqrMagnitude < 1.0f,
                    "Storing Bob's starter boat must move offline non-crew guest Carol safely to Neverdin dock shore");

                // Reconnect Carol before Bob returns -> she must spawn cleanly on dock shore (never aboard stored boat)
                using (var cC2 = new TestUdpClient(carolId))
                {
                    cC2.SupportsInteractiveSpawn = true;
                    cC2.Connect(port, cfg.WorldId, "Carol");
                    PumpUntilAll(() => cC2.Peer != null && cC2.Peer.ConnectionState == ConnectionState.Connected, 5000, host, cA, cD, cC2);
                    cC2.SendHello(cfg.WorldId, "Carol", host.Checkpoints.TemplateSha256);
                    PumpUntilAll(() => cC2.BootstrapEnds > 0, 5000, host, cA, cD, cC2);
                    cC2.Send(new ClientBootstrapReadyMsg { SessionId = cC2.AssignedNetId, AppliedBaselineTick = cC2.BaselineTick, SceneLoadOk = true });
                    PumpUntilAll(() => cC2.SpawnGrants > 0 && cC2.CatchUpBarriers >= 3, 5000, host, cA, cD, cC2);
                    cC2.Send(new CatchUpAckMsg { SubscriptionId = cC2.SubscriptionId, LastSeq = cC2.MaxBarrierSeq });
                    PumpUntilAll(() => host.PlayingCount == 3 && host.Database.Players[carolId.PlayerId].IsOnline, 5000, host, cA, cD, cC2);
                    SpawnGrantMsg carolGrant = cC2.ReceivedAll.OfType<SpawnGrantMsg>().Last();
                    Assert(carolGrant.SupportKind == (byte)SupportAnchorKind.Shore && carolGrant.BoatIndex == 0,
                        "Offline guest reconnecting while host's boat is stored must receive a Shore SpawnGrant");
                    cC2.Net.DisconnectPeer(cC2.Peer);
                    PumpUntilAll(() => !host.Database.Players[carolId.PlayerId].IsOnline, 5000, host, cA, cD);
                }
                // Reconnect Carol on cC for the rest of the test
                cC.Net.Stop();
                cC.Connect(port, cfg.WorldId, "Carol");
                PumpUntilAll(() => cC.Peer != null && cC.Peer.ConnectionState == ConnectionState.Connected, 5000, host, cA, cD, cC);
                cC.BootstrapEnds = 0;
                cC.SpawnGrants = 0;
                cC.CatchUpBarriers = 0;
                cC.SendHello(cfg.WorldId, "Carol", host.Checkpoints.TemplateSha256);
                PumpUntilAll(() => cC.BootstrapEnds > 0, 5000, host, cA, cD, cC);
                cC.Send(new ClientBootstrapReadyMsg { SessionId = cC.AssignedNetId, AppliedBaselineTick = cC.BaselineTick, SceneLoadOk = true });
                PumpUntilAll(() => cC.SpawnGrants > 0 && cC.CatchUpBarriers >= 3, 5000, host, cA, cD, cC);
                cC.Send(new CatchUpAckMsg { SubscriptionId = cC.SubscriptionId, LastSeq = cC.MaxBarrierSeq });
                PumpUntilAll(() => host.PlayingCount == 3 && host.Database.Players[carolId.PlayerId].IsOnline, 5000, host, cA, cD, cC);
                PumpUntilAll(() =>
                    cA.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindRemovedSoldVessel && m.BoatIndex == bobVessel.BoatIndex && m.ErrorReason == "stored") &&
                    cA.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.InstanceId == unchecked((int)bobCrateId)) &&
                    cA.ReceivedAll.OfType<DespawnObjectMsg>().Any(d => d.InstanceId == unchecked((int)bobNestedId)),
                    5000, host, cA, cC, cD);

                // Review fixes (#4 & #5 & #1 stale target): stored vessels reject rename/transfer/sell/refit/recovery, purge handovers, and stale Kind=1 re-prompts SpawnOptions
                Assert(!host.Economy.RenameCrewVessel(bobId.PlayerId, bobVesselId, bobVessel.BoatIndex, "Ghost", bypassAuth: false, bobLastSeen + 8L * 86400000L, out _, out string renErr) &&
                       renErr != null && renErr.Contains("Stored"),
                    "Stored vessel must reject RenameCrewVessel");
                Assert(!host.Economy.SellCrewVessel(bobId.PlayerId, bobVesselId, bobVessel.BoatIndex, _ => false, _ => false, bobLastSeen + 8L * 86400000L, out _, out _, out string sellErr) &&
                       sellErr != null && sellErr.Contains("Stored"),
                    "Stored vessel must reject SellCrewVessel");
                Assert(!host.Economy.TransferCrewVessel(bobId.PlayerId, bobVesselId, bobVessel.BoatIndex, host.Database.Players[aliceId.PlayerId].CrewId, Guid.Empty, _ => false, bobLastSeen + 8L * 86400000L, out _, out string xferErr) &&
                       xferErr != null && xferErr.Contains("Stored"),
                    "Stored vessel must reject TransferCrewVessel");
                Assert(!host.Economy.ApplyVesselRefit(bobId.PlayerId, new RefitStateMsg { BoatIndex = bobVessel.BoatIndex, Outcome = RefitOutcome.Applied, HullDamage = 0f, WaterLevel = 0f }, bobLastSeen + 8L * 86400000L),
                    "Stored vessel must reject ApplyVesselRefit");
                Assert(host.Economy.RefitVessel(bobId.PlayerId, Guid.NewGuid(), bobVesselId, Guid.Empty, 0, 0, Array.Empty<int>(), Array.Empty<int>(), bobLastSeen + 8L * 86400000L, out _).Status == (byte)OperationReceiptStatus.Rejected,
                    "Stored vessel must reject RefitVessel");
                // Reassigning a stored vessel's OwnerCrewId must prevent former OriginalOwnerPlayerId from restoring it
                Guid prevBobCrewId = bobVessel.OwnerCrewId;
                bobVessel.OwnerCrewId = host.Database.Players[aliceId.PlayerId].CrewId;
                Assert(!host.Economy.RestoreStoredVesselsForPlayer(bobId.PlayerId, bobLastSeen + 8L * 86400000L, out _),
                    "Former OriginalOwnerPlayerId in a different crew must not restore a stored vessel now owned by another crew");
                bobVessel.OwnerCrewId = prevBobCrewId;
                host.Handovers.BeginHandover(bobVessel.BoatIndex, bobVesselId, 1u, 1u, cA.AssignedNetId, cC.AssignedNetId, host.ClockMs);
                Assert(host.Handovers.HasActiveHandover(bobVessel.BoatIndex) &&
                       host.Handovers.PurgeMissingVessels(host.Database) == 1 &&
                       !host.Handovers.HasActiveHandover(bobVessel.BoatIndex),
                    "HandoverCoordinator.PurgeMissingVessels must clear active handovers on IsStored vessels");

                // Newcomer selecting stale/stored Kind=1 vessel must stay on WaitingSpawnChoice and receive refreshed SpawnOptions (0 new boats)
                using (var cEve = new TestUdpClient())
                {
                    cEve.SupportsInteractiveSpawn = true;
                    cEve.Connect(port, cfg.WorldId, "Eve");
                    PumpUntilAll(() => cEve.Peer != null && cEve.Peer.ConnectionState == ConnectionState.Connected, 5000, host, cA, cC, cD, cEve);
                    cEve.SendHello(cfg.WorldId, "Eve", host.Checkpoints.TemplateSha256);
                    PumpUntilAll(() => cEve.ReceivedSpawnOptions.Count == 1, 5000, host, cA, cC, cD, cEve);
                    cEve.Send(new SpawnSelectMsg { OptionId = 99, Kind = 1, Region = byte.MaxValue, VesselId = bobVesselId });
                    PumpUntilAll(() => cEve.ReceivedSpawnOptions.Count >= 2, 5000, host, cA, cC, cD, cEve);
                    Assert(cEve.BootstrapEnds == 0 && host.Database.Vessels.Count == 2,
                        "Stale/stored Kind=1 SpawnSelect must re-send SpawnOptions instead of spawning a random boat");
                    using (host.Events.Subscribe<SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent>(e =>
                        e.Verdict = SailwindCoop.Server.Contracts.PluginHookVerdict.Deny("no-starter")))
                    {
                        Assert(!host.Economy.RestoreStoredVesselsForPlayer(bobId.PlayerId, bobLastSeen + 8L * 86400000L, out _) &&
                               bobVessel.IsStored, "Denied idle restore must leave the boat in storage");
                        cEve.Send(new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                        PumpUntilAll(() => cEve.ReceivedSpawnOptions.Count >= 3, 5000, host, cA, cC, cD, cEve);
                        Assert(cEve.BootstrapEnds == 0 && !host.Database.Players[cEve.Identity.PlayerId].HasCompletedInitialSpawn &&
                               host.Database.Vessels.Count == 2, "Denied starter must not enter bootstrap or consume the grant");
                    }
                }

                // Stored cargo remains preserved in Database.Items but excluded from JoinBootstrap
                Assert(host.Database.Items.ContainsKey(bobCrateId) && host.Database.Items.ContainsKey(bobNestedId),
                    "Stored starter boat cargo must remain preserved in Database.Items");
                byte[] aliceBootstrapRaw = host.Database.BuildJoinBootstrapRaw(aliceId.PlayerId, host.Database.ServerTick);
                JoinBootstrapData aliceDecoded = JoinBootstrapCodec.Decode(aliceBootstrapRaw);
                Assert(!aliceDecoded.Vessels.Any(v => v.VesselId == bobVesselId) &&
                       !aliceDecoded.Items.Any(it => it.ItemId == bobCrateId || it.ItemId == bobNestedId),
                    "Stored starter boat and its cargo must be excluded from live JoinBootstrap");

                // 7. Carol claims her starter boat at Neverdin -> reuses Bob's freed pier berth 1!
                cC.ReceivedLifecycles.Clear();
                cC.Send(new PlayerStateMsg
                {
                    NetId = cC.AssignedNetId,
                    Tick = host.ClockMs + 3000L,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = neverdinDock,
                    Rot = Quaternion.identity,
                });
                PumpAllClients(host, new[] { cA, cC, cD }, 4);
                cC.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterBoat });
                PumpUntilAll(() => cC.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.Succeeded && m.ErrorReason == "starter"),
                    5000, host, cA, cC, cD);
                VesselRecord carolVessel = host.Database.Vessels.Values.Single(v => v.OwnerCrewId == host.Database.Players[carolId.PlayerId].CrewId);
                carolVesselId = carolVessel.VesselId;
                Assert((carolVessel.RealPos - bobInitialPos).sqrMagnitude < 1.0f,
                    "Carol's new starter boat must reuse Bob's freed pier berth 1");

                // 8. Bob reconnects -> his stored starter boat restores automatically onto pier berth 2 with cargo intact!
                cA.ReceivedLifecycles.Clear();
                using (var cB2 = new TestUdpClient(bobId))
                {
                    cB2.SupportsInteractiveSpawn = true;
                    cB2.Connect(port, cfg.WorldId, "Bob");
                    PumpUntilAll(() => cB2.Peer != null && cB2.Peer.ConnectionState == ConnectionState.Connected, 5000, host, cA, cC, cD, cB2);
                    cB2.SendHello(cfg.WorldId, "Bob", host.Checkpoints.TemplateSha256);
                    PumpUntilAll(() => cB2.BootstrapEnds > 0, 5000, host, cA, cC, cD, cB2);
                    cB2.Send(new ClientBootstrapReadyMsg { SessionId = cB2.AssignedNetId, AppliedBaselineTick = cB2.BaselineTick, SceneLoadOk = true });
                    PumpUntilAll(() => cB2.SpawnGrants > 0 && cB2.CatchUpBarriers >= 3, 5000, host, cA, cC, cD, cB2);
                    cB2.Send(new CatchUpAckMsg { SubscriptionId = cB2.SubscriptionId, LastSeq = cB2.MaxBarrierSeq });
                    PumpUntilAll(() =>
                        host.PlayingCount == 4 &&
                        cA.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.VesselId == bobVesselId && m.ErrorReason == "restored"),
                        5000, host, cA, cC, cD, cB2);

                    Assert(!bobVessel.IsStored && bobVessel.StoredAtUtcMs == 0L && !bobVessel.StarterSetPending &&
                           bobVessel.Generation > bobGenBeforeStore,
                        "Bob's restored starter boat must be active, increment Generation for client reconciliation, and not re-grant StarterSetPending");
                    Assert((bobVessel.RealPos - carolVessel.RealPos).sqrMagnitude > 25f &&
                           (bobVessel.RealPos - aVessel.RealPos).sqrMagnitude > 25f,
                        "Bob's restored starter boat must take the next free pier berth without overlapping Alice or Carol");

                    byte[] bobRestoredRaw = host.Database.BuildJoinBootstrapRaw(bobId.PlayerId, host.Database.ServerTick);
                    JoinBootstrapData bobDecoded = JoinBootstrapCodec.Decode(bobRestoredRaw);
                    Assert(bobDecoded.Vessels.Any(v => v.VesselId == bobVesselId) &&
                           bobDecoded.Items.Any(it => it.ItemId == bobCrateId) &&
                           bobDecoded.Items.Any(it => it.ItemId == bobNestedId),
                        "Bob's restored JoinBootstrap must include his vessel and both preserved cargo items");

                    // 9. Send a sailed position through the current authoritative route.
                    var active = new[] { cA, cC, cD, cB2 };
                    PumpUntilAll(() => host.Clusterer.CurrentBubbles.Values.Any(b => b.SimulatedBoatIndices.Contains(carolVessel.BoatIndex)),
                        5000, host, active);
                    CompleteFixtureStarterHandover(host, carolVessel.BoatIndex, active);
                    var carolBubble = host.Clusterer.CurrentBubbles.Values.Single(b => b.SimulatedBoatIndices.Contains(carolVessel.BoatIndex));
                    var carolLeader = active.Single(p => p.AssignedNetId == carolBubble.LeaderNetId);
                    WorldDatabase.GetRegionStarterSpec(carolVessel.StarterRegion, out _, out Vector3 pier, out _, out _,
                        out _, out _, out _, out _, out _, out _);
                    Vector3 sailed = pier + new Vector3(400f, 0f, 0f);
                    carolLeader.Send(new FarBoatStateMsg { BoatIndex = carolVessel.BoatIndex,
                        Generation = carolVessel.Generation, RealPos = sailed, Rot = Quaternion.identity });
                    PumpUntilAll(() => carolVessel.HasLeftStarterHarbour && (carolVessel.RealPos - sailed).sqrMagnitude < 0.1f,
                        5000, host, active);
                    cC.Net.DisconnectPeer(cC.Peer);
                    PumpUntilAll(() => !host.Database.Players[carolId.PlayerId].IsOnline, 5000, host, cA, cD, cB2);
                    CompleteFixtureStarterHandover(host, carolVessel.BoatIndex, cA, cD, cB2);
                    long carolLastSeen = host.Database.Players[carolId.PlayerId].LastSeenUtcMs;
                    host.SweepIdleStarterBoats(carolLastSeen + 30L * 86400000L, host.ClockMs + 5000L);
                    Assert(carolVessel.HasLeftStarterHarbour && !carolVessel.IsStored,
                        "Starter boat that sailed > 250m from starter pier must never auto-store");
                }

                // 10. Dave claims starter boat at Siren Song (Region 2), disconnects, gets stored, and we verify WST4/PRO4 persistence across restart
                cD.ReceivedLifecycles.Clear();
                cD.Send(new PlayerStateMsg
                {
                    NetId = cD.AssignedNetId,
                    Tick = host.ClockMs + 6000L,
                    Frame = CoordFrame.World,
                    BoatIndex = ushort.MaxValue,
                    Pos = sirenDock,
                    Rot = Quaternion.identity,
                });
                PumpAllClients(host, new[] { cA, cD }, 4);
                cD.Send(new CrewActionRequestMsg { Action = CrewActionKind.ClaimStarterBoat });
                PumpUntilAll(() => cD.ReceivedLifecycles.Any(m => m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.Succeeded && m.ErrorReason == "starter"),
                    5000, host, cA, cD);
                VesselRecord daveVessel = host.Database.Vessels.Values.Single(v => v.OwnerCrewId == host.Database.Players[daveId.PlayerId].CrewId);
                daveVesselId = daveVessel.VesselId;
                Assert(daveVessel.PrefabIndex == 40 && daveVessel.StarterRegion == 2 && daveVessel.Generation >= 2u,
                    "Dave claiming starter boat at Siren Song must receive a Cog (#40) in region 2 with Generation >= 2");

                cD.Net.DisconnectPeer(cD.Peer);
                PumpUntilAll(() => !host.Database.Players[daveId.PlayerId].IsOnline, 5000, host, cA);
                CompleteFixtureStarterHandover(host, daveVessel.BoatIndex, cA);
                long daveLastSeen = host.Database.Players[daveId.PlayerId].LastSeenUtcMs;
                Assert(host.SweepIdleStarterBoats(daveLastSeen + 8L * 86400000L, host.ClockMs + 7000L) >= 1 && daveVessel.IsStored,
                    "Dave's untouched Siren Song starter boat must be stored after 8 days");
                Assert(host.Economy.ClaimOrRegisterPurchasedSceneVessel(daveVessel.BoatIndex, aliceId.PlayerId, sirenDock, daveLastSeen + 8L * 86400000L) == null,
                    "ClaimOrRegisterPurchasedSceneVessel must reject IsStored vanilla starter vessel #40");

                host.Database.Players[aliceId.PlayerId].LastSeenUtcMs = 1L;
                long beforeDrainUtc = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                host.DrainAndSave();
                Assert(host.Database.Players[aliceId.PlayerId].LastSeenUtcMs >= beforeDrainUtc,
                    "DrainAndSave must update LastSeenUtcMs for online players before writing final checkpoint");
            }
        }

        // Reload fresh WorldServerHost from WST4/PRO4 checkpoint + WAL and verify all v4 fields persisted
        using (var transport2 = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport2.Start("127.0.0.1", 0, 16), "starter-plan reload bind failed");
            using (var host2 = new WorldServerHost(worldDir, transport2, cfg))
            {
                Assert(host2.Database.Players[aliceId.PlayerId].StarterBoatGranted &&
                       host2.Database.Players[bobId.PlayerId].StarterBoatGranted &&
                       host2.Database.Players[carolId.PlayerId].StarterBoatGranted &&
                       host2.Database.Players[daveId.PlayerId].StarterBoatGranted &&
                       host2.Database.Players[daveId.PlayerId].LastSeenUtcMs > 0L,
                    "PRO4 checkpoint must persist StarterBoatGranted and LastSeenUtcMs");
                Assert(host2.Database.Vessels[carolVesselId].HasLeftStarterHarbour &&
                       !host2.Database.Vessels[carolVesselId].IsStored,
                    "WST4 checkpoint must persist HasLeftStarterHarbour=true on Carol's boat");
                Assert(host2.Database.Vessels[daveVesselId].IsStored &&
                       host2.Database.Vessels[daveVesselId].IsStarterVessel &&
                       host2.Database.Vessels[daveVesselId].StarterRegion == 2 &&
                       host2.Database.Vessels[daveVesselId].StoredAtUtcMs > 0L,
                    "WST4 checkpoint must persist IsStored, IsStarterVessel, StarterRegion, and StoredAtUtcMs on Dave's boat");
                Assert(host2.Database.Items.ContainsKey(bobCrateId) && host2.Database.Items.ContainsKey(bobNestedId),
                    "Preserved deck & container cargo must survive restart");
            }
        }
    }

    private static void TestVesselDeckItemCoordinateContract(string tempRoot)
    {
        // 1. Exact hull-local <-> body-local round-trip across all 8 playable vanilla boat prefabs
        int[] allPrefabs = { 10, 20, 30, 40, 50, 70, 80, 90 };
        Vector3 sampleHullPos = new Vector3(-3.6f, 0.15f, -0.8f);
        Quaternion sampleHullRot = WorldPortCatalog.NormalizeOrIdentity(new Quaternion(0.1f, 0.5f, -0.2f, 0.84f));
        foreach (int prefab in allPrefabs)
        {
            Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(prefab, sampleHullPos, sampleHullRot, out Vector3 bodyPos, out Quaternion bodyRot),
                "Expected known vanilla boat prefab #" + prefab);
            Assert(WorldPortCatalog.ConvertBodyLocalToHullLocal(prefab, bodyPos, bodyRot, out Vector3 roundPos, out Quaternion roundRot),
                "Expected reverse conversion for prefab #" + prefab);
            Assert((roundPos - sampleHullPos).sqrMagnitude < 1e-6f,
                "Hull->Body->Hull pos round-trip drift for prefab #" + prefab + ": " + roundPos + " vs " + sampleHullPos);
            Assert(Quaternion.Angle(roundRot, sampleHullRot) < 0.05f,
                "Hull->Body->Hull rot round-trip drift for prefab #" + prefab);
        }

        // Verify dhow (#10) and junk small (#90) exact Y=+1.55 / Z=-1.0 / 270-deg geometry
        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(10, new Vector3(-3.6f, 0.15f, -0.8f), Quaternion.identity, out Vector3 dhowBodyPos, out _),
            "Dhow conversion failed");
        // Y(270 deg) maps (x, y, z) -> (-z, y, x): (-3.6, 0.15, -0.8) -> (+0.8, 0.15, -3.6) + (0, 1.55, 0) = (0.8, 1.70, -3.6)
        Assert(Math.Abs(dhowBodyPos.x - 0.8f) < 0.001f &&
               Math.Abs(dhowBodyPos.y - 1.70f) < 0.001f &&
               Math.Abs(dhowBodyPos.z - (-3.6f)) < 0.001f,
            "Dhow hull->body mismatch: got " + dhowBodyPos + ", expected (0.80, 1.70, -3.60)");

        Assert(WorldPortCatalog.ConvertHullLocalToBodyLocal(90, new Vector3(1.8f, 0.10f, 0.7f), Quaternion.identity, out Vector3 junkBodyPos, out _),
            "Junk small conversion failed");
        // Y(270 deg) maps (1.8, 0.10, 0.7) -> (-0.7, 0.10, 1.8) + (0, 1.55, -1.0) = (-0.7, 1.65, 0.8)
        Assert(Math.Abs(junkBodyPos.x - (-0.7f)) < 0.001f &&
               Math.Abs(junkBodyPos.y - 1.65f) < 0.001f &&
               Math.Abs(junkBodyPos.z - 0.8f) < 0.001f,
            "Junk small hull->body mismatch: got " + junkBodyPos + ", expected (-0.70, 1.65, 0.80)");

        // 2. End-to-end WorldServer test: SpawnObjectMsg (hull-local) -> ItemStateMsg (hull-local) ->
        //    BubbleCheckpointMsg.SettledItems (body-local) -> JoinBootstrap + DeckItems manifest
        //    must all agree on the exact same body-local pose with zero +1.55m / 90-deg drift.
        string worldDir = Path.Combine(tempRoot, "vessel-item-coords-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(worldDir);
        var cfg = new ServerConfig
        {
            WorldId = "coord-contract-test",
            WorldName = "CoordContract",
            BindAddress = "127.0.0.1",
            Port = 0,
            StartRegion = 1,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        ClientIdentity aliceId = IdentityCrypto.GenerateIdentity();
        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "coord-contract bind failed");
            int port = transport.BoundPort;
            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var cA = new TestUdpClient(aliceId))
            {
                JoinInteractiveClient(host, port, cfg, cA, "Alice", opts =>
                {
                    SpawnOptionDto o = opts.Options.First(x => x.Kind == 0 && x.Region == 1);
                    return new SpawnSelectMsg { OptionId = o.OptionId, Kind = o.Kind, Region = 1, VesselId = o.VesselId };
                });
                PumpUntilAll(() => host.PlayingCount == 1 && cA.BubbleId != 0u && cA.LeaderNetId == cA.AssignedNetId, 5000, host, cA);

                VesselRecord junk = host.Database.Vessels.Values.Single(v => v.OwnerCrewId == host.Database.Players[aliceId.PlayerId].CrewId);
                Assert(junk.PrefabIndex == 90 && junk.BoatIndex == 90, "Expected junk small #90");
                Quaternion seaBodyRot = WorldPortCatalog.NormalizeOrIdentity(new Quaternion(-0.05f, 0.42f, -0.08f, 0.90f));
                junk.RealPos = new Vector3(44559.3f, -1.0f, -38288.9f);
                junk.Rot = seaBodyRot;

                int itemId = 790841019;
                Vector3 wireHullPos = new Vector3(1.8f, 0.10f, 0.7f);
                Quaternion wireHullRot = WorldPortCatalog.NormalizeOrIdentity(new Quaternion(0.15f, -0.35f, 0.25f, 0.89f));
                WorldPortCatalog.ConvertHullLocalToBodyLocal(90, wireHullPos, wireHullRot, out Vector3 expectedBodyPos, out Quaternion expectedBodyRot);

                // SpawnObjectMsg carries HULL-LOCAL coordinates from ItemSync
                cA.Send(new SpawnObjectMsg
                {
                    Kind = (byte)NetObjKind.Item,
                    InstanceId = itemId,
                    PrefabIndex = 117,
                    Revision = 1u,
                    Tick = host.ClockMs + 100L,
                    Frame = CoordFrame.Boat,
                    BoatIndex = junk.BoatIndex,
                    Pos = wireHullPos,
                    Rot = wireHullRot,
                    Vel = Vector3.zero,
                    Sold = true,
                    Health = 100f,
                    Amount = 1f,
                    CargoPort = -1,
                    MissionIndex = -1,
                    InventorySlot = -1,
                });
                PumpUntilAll(() => host.Database.Items.ContainsKey((uint)itemId), 5000, host, cA);

                ItemRecord recAfterSpawn = host.Database.Items[(uint)itemId];
                Assert(recAfterSpawn.Placement == ItemPlacementKind.VesselDeck && recAfterSpawn.VesselId == junk.VesselId,
                    "Expected spawned boat item on junk VesselDeck");
                Assert((recAfterSpawn.LocalPos - expectedBodyPos).sqrMagnitude < 1e-5f,
                    "SpawnObjectMsg must convert hull-local to body-local; got " + recAfterSpawn.LocalPos + ", expected " + expectedBodyPos);
                Assert(Quaternion.Angle(recAfterSpawn.LocalRot, expectedBodyRot) < 0.1f,
                    "SpawnObjectMsg must convert hull-local rot to body-local rot");

                // ItemStateMsg update (item shifted slightly in hull-local space)
                Vector3 movedHullPos = new Vector3(1.9f, 0.12f, 0.6f);
                Quaternion movedHullRot = WorldPortCatalog.NormalizeOrIdentity(new Quaternion(-0.1f, 0.6f, 0.2f, 0.77f));
                WorldPortCatalog.ConvertHullLocalToBodyLocal(90, movedHullPos, movedHullRot, out Vector3 movedBodyPos, out Quaternion movedBodyRot);
                cA.Send(new ItemStateMsg
                {
                    InstanceId = itemId,
                    PrefabIndex = 117,
                    Revision = 2u,
                    Tick = host.ClockMs + 200L,
                    Frame = CoordFrame.Boat,
                    BoatIndex = junk.BoatIndex,
                    Pos = movedHullPos,
                    Rot = movedHullRot,
                    Vel = Vector3.zero,
                    Sold = true,
                    Health = 100f,
                    Amount = 1f,
                    InventorySlot = -1,
                    CargoPort = -1,
                });
                PumpUntilAll(() => host.Database.Items[(uint)itemId].ItemRevision == 2u, 5000, host, cA);

                ItemRecord recAfterState = host.Database.Items[(uint)itemId];
                Assert((recAfterState.LocalPos - movedBodyPos).sqrMagnitude < 1e-5f,
                    "ItemStateMsg must convert hull-local to body-local; got " + recAfterState.LocalPos + ", expected " + movedBodyPos);
                Assert(Quaternion.Angle(recAfterState.LocalRot, movedBodyRot) < 0.1f,
                    "ItemStateMsg must convert hull-local rot to body-local rot");

                // SettledItems checkpoint (body-local) produces identical coordinates -> zero drift on cold wake-up!
                cA.Send(new BubbleCheckpointMsg
                {
                    BubbleId = cA.BubbleId,
                    BubbleEpoch = cA.BubbleEpoch,
                    Tick = host.ClockMs + 300L,
                    Vessels = new[]
                    {
                        new VesselCheckpointDto
                        {
                            VesselId = junk.VesselId,
                            BoatIndex = junk.BoatIndex,
                            Generation = junk.Generation,
                            RealPos = junk.RealPos,
                            Rot = seaBodyRot,
                            RopeLengths = Array.Empty<float>(),
                            Moorings = Array.Empty<MooringLinkDto>(),
                        }
                    },
                    SettledItems = new[]
                    {
                        new SettledItemPoseDto
                        {
                            ItemId = (uint)itemId,
                            VesselId = junk.VesselId,
                            LocalPos = movedBodyPos,
                            LocalRot = movedBodyRot,
                            ItemRevision = 3u,
                            Health = 100f,
                            Amount = 1f,
                        }
                    }
                });
                PumpUntilAll(() => host.Database.Items[(uint)itemId].ItemRevision == 3u, 5000, host, cA);

                ItemRecord recAfterCp = host.Database.Items[(uint)itemId];
                Assert((recAfterCp.LocalPos - movedBodyPos).sqrMagnitude < 1e-5f &&
                       Quaternion.Angle(recAfterCp.LocalRot, movedBodyRot) < 0.1f,
                    "SettledItems checkpoint must preserve canonical body-local pose without drift");

                // Reconcile round-trip: convert DB body-local back to hull-local for cold wake-up -> matches movedHullPos/Rot!
                Assert(WorldPortCatalog.ConvertBodyLocalToHullLocal(junk.PrefabIndex, recAfterCp.LocalPos, recAfterCp.LocalRot, out Vector3 wakeupHullPos, out Quaternion wakeupHullRot),
                    "Cold wake-up body->hull conversion failed");
                Assert((wakeupHullPos - movedHullPos).sqrMagnitude < 1e-5f &&
                       Quaternion.Angle(wakeupHullRot, movedHullRot) < 0.1f,
                    "Cold wake-up hull-local pose must match original item pose with zero drift");
            }
        }
    }

    private static void TestUnifiedVesselSpawnServiceForPurchasedAndStarterBoats(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "unified-vessel-spawn");
        var cfg = new ServerConfig
        {
            WorldId = "unified-vessel-spawn-id",
            Port = 0,
            UseRealStarterWorld = true,
            CrewMode = ServerConfig.CrewModeSoloTeams,
            SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice,
        };

        ushort buyPier1Idx, buyPier2Idx, buyAnchorIdx;
        ushort grPier0Idx, grPier1Idx, grPier2Idx, grAnchorIdx;
        Vector3 goldRockShowcase = new Vector3(-43702.22f, 0f, -44105.18f);

        using (var transport = new LiteNetLibWorldTransport(10, 10000))
        {
            Assert(transport.Start("127.0.0.1", 0, 16), "unified spawn bind failed");
            int port = transport.BoundPort;

            using (var host = new WorldServerHost(worldDir, transport, cfg))
            using (var c1 = new TestUdpClient())
            {
                JoinInteractiveClient(host, port, cfg, c1, "Buyer", _ => new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                PumpUntilAll(() => host.PlayingCount == 1, 5000, host, c1);

                Guid buyerPid = c1.Identity.PlayerId;
                long wallNow = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                Assert(host.Economy.ApplyWalletDeltaExplicit(buyerPid, Guid.NewGuid(), 3, 200000, false, wallNow).Status == (byte)OperationReceiptStatus.Applied,
                    "Credit gold failed");

                float QuatNorm(Quaternion q) => (float)Math.Sqrt(q.x * q.x + q.y * q.y + q.z * q.z + q.w * q.w);
                float DistXz(Vector3 a, Vector3 b) => (float)Math.Sqrt((a.x - b.x) * (a.x - b.x) + (a.z - b.z) * (a.z - b.z));

                // Embedded port-berths.json must load all 32 Sailwind ports and activate all 8 starter + shipyard ports.
                Assert(VesselSpawnService.TotalCatalogPorts == 32,
                    "Expected 32 ports in embedded port-berths.json, got " + VesselSpawnService.TotalCatalogPorts);
                int[] surveyedPorts = { 0, 2, 6, 9, 11, 15, 18, 22 };
                foreach (int pid in surveyedPorts)
                {
                    Assert(VesselSpawnService.HasSurveyedPort(pid) && VesselSpawnService.HasSurveyedAnchorage(pid),
                        "Port " + pid + " must have surveyed berths and anchorage");
                    WorldDatabase.StarterPierBerth[] berths = VesselSpawnService.GetPortPierBerths(pid);
                    Assert(berths.Length >= 1, "Port " + pid + " must have at least 1 pier berth");
                    var usedBollards = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var b in berths)
                    {
                        Assert(!string.IsNullOrEmpty(b.FirstBollard) && !string.IsNullOrEmpty(b.SecondBollard),
                            "Port " + pid + " berth has empty bollard name");
                        Assert(usedBollards.Add(b.FirstBollard) && usedBollards.Add(b.SecondBollard),
                            "Port " + pid + " has overlapping bollard assignment");
                        Assert(Math.Abs(QuatNorm(b.BoatRot) - 1f) < 0.02f && b.BoatPos.y < -0.1f,
                            "Port " + pid + " berth lost float precision from port-berths.json");
                        Assert(VesselSpawnService.TryIdentifyPierBerth(b.BoatPos, out var identified) &&
                               identified.FirstBollard == b.FirstBollard && identified.SecondBollard == b.SecondBollard,
                            "Port " + pid + " berth failed TryIdentifyPierBerth roundtrip");
                    }
                    Assert(VesselSpawnService.TryFindSurveyedAnchoragePose(host.Database, pid, VesselSpawnService.GetHullAnchorageClearance(10), out Vector3 anchPose, out Quaternion anchRot),
                        "Port " + pid + " must provide a surveyed anchorage pose");
                    Assert(Math.Abs(QuatNorm(anchRot) - 1f) < 0.02f && anchPose.y < -0.1f,
                        "Port " + pid + " anchorage lost float precision from port-berths.json");
                    foreach (var b in berths)
                    {
                        Assert(DistXz(anchPose, b.BoatPos) >= 18f,
                            "Port " + pid + " anchorage too close to pier berth (" + DistXz(anchPose, b.BoatPos).ToString("F2") + "m)");
                    }
                }

                // Starter Dhow #10 occupies Neverdin Berth 0.
                WorldDatabase.StarterPierBerth[] neverdinBerths = VesselSpawnService.GetPortPierBerths(2);
                Assert(neverdinBerths.Length == 3, "Expected 3 surveyed Neverdin berths");

                // Buy 3 Dhows (#10) at Neverdin: first two must get Pier Berths 1 & 2 (NeedsInitialDockMooring=true, AnchorSet=false),
                // third must overflow to Neverdin surveyed harbour anchorage (AnchorSet=true, AnchorLength=0.35, NeedsInitialDockMooring=false).
                VesselLifecycleStateMsg Buy(ushort sceneIdx, Vector3 pos, uint reqId)
                {
                    c1.Send(new VesselPurchaseOrHouseRequestMsg
                    {
                        SceneIndex = sceneIdx,
                        Region = 0,
                        ExpectedPrice = WorldPortCatalog.GetShipGoldPrice(sceneIdx),
                        SpawnPos = pos,
                        SpawnRot = Quaternion.identity,
                        ClientRequestId = reqId,
                    });
                    PumpUntilAll(() => c1.ReceivedLifecycles.Any(m =>
                        m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == reqId && m.Succeeded),
                        5000, host, c1);
                    return c1.ReceivedLifecycles.First(m =>
                        m.Kind == VesselLifecycleStateMsg.KindSpawnedPurchasedClone && m.RequestId == reqId);
                }

                VesselLifecycleStateMsg p1 = Buy(10, neverdinBerths[0].BoatPos, 701u);
                VesselLifecycleStateMsg p2 = Buy(10, neverdinBerths[0].BoatPos, 702u);
                VesselLifecycleStateMsg p3 = Buy(10, neverdinBerths[0].BoatPos, 703u);

                buyPier1Idx = p1.BoatIndex;
                buyPier2Idx = p2.BoatIndex;
                buyAnchorIdx = p3.BoatIndex;

                Assert(p1.Manifest.NeedsInitialDockMooring && !p1.Manifest.Anchor.Set && p1.Manifest.Anchor.CurrentLength == 0f,
                    "Purchased Dhow #1 at Neverdin must moor at pier berth 1 without anchor");
                Assert(Math.Abs(QuatNorm(p1.Manifest.Rot) - 1f) < 0.02f, "Purchased Dhow #1 has invalid rotation");
                Assert(VesselSpawnService.TryIdentifyPierBerth(p1.Manifest.RealPos, out var id1) &&
                       id1.FirstBollard == neverdinBerths[1].FirstBollard,
                    "Purchased Dhow #1 must resolve to Neverdin berth 1 bollards");

                Assert(p2.Manifest.NeedsInitialDockMooring && !p2.Manifest.Anchor.Set && p2.Manifest.Anchor.CurrentLength == 0f,
                    "Purchased Dhow #2 at Neverdin must moor at pier berth 2 without anchor");
                Assert(Math.Abs(QuatNorm(p2.Manifest.Rot) - 1f) < 0.02f, "Purchased Dhow #2 has invalid rotation");
                Assert(VesselSpawnService.TryIdentifyPierBerth(p2.Manifest.RealPos, out var id2) &&
                       id2.FirstBollard == neverdinBerths[2].FirstBollard,
                    "Purchased Dhow #2 must resolve to Neverdin berth 2 bollards");

                Assert(!p3.Manifest.NeedsInitialDockMooring && p3.Manifest.Anchor.Set &&
                       Math.Abs(p3.Manifest.Anchor.CurrentLength - VesselSpawnService.DefaultAnchorageAnchorLength) < 1e-4f,
                    "Purchased Dhow #3 at full Neverdin pier must overflow to anchored harbour berth");
                Assert(Math.Abs(QuatNorm(p3.Manifest.Rot) - 1f) < 0.02f && p3.Manifest.RealPos.y < -0.1f,
                    "Purchased Dhow #3 overflow lost float precision");
                Assert(!VesselSpawnService.TryIdentifyPierBerth(p3.Manifest.RealPos, out _),
                    "Overflow anchored purchase must not match any pier berth");
                Assert(DistXz(p3.Manifest.RealPos, neverdinBerths[0].BoatPos) >= 18f &&
                       DistXz(p3.Manifest.RealPos, p1.Manifest.RealPos) >= 18f &&
                       DistXz(p3.Manifest.RealPos, p2.Manifest.RealPos) >= 18f,
                    "Purchased Dhow #3 overflow must stay >= 18m clear of all Neverdin pier boats");

                // Buying a starter hull (#90 Kakham) at a non-start region (Crab Beach, where vanilla #90 is unowned FOR SALE at Berth 0)
                // must avoid Berth 0 showcase and take Berth 1 so the FOR SALE sign stays usable.
                WorldDatabase.StarterPierBerth[] crabBerths = VesselSpawnService.GetPortPierBerths(11);
                Assert(crabBerths.Length == 2, "Expected 2 surveyed Crab Beach berths");
                VesselLifecycleStateMsg k1 = Buy(90, crabBerths[0].BoatPos, 708u);
                Assert(k1.Manifest.NeedsInitialDockMooring && !k1.Manifest.Anchor.Set &&
                       VesselSpawnService.TryIdentifyPierBerth(k1.Manifest.RealPos, out var kId) &&
                       kId.FirstBollard == crabBerths[1].FirstBollard,
                    "Purchased Kakham #90 at unowned Crab Beach showcase must avoid Berth 0 and moor at Berth 1");

                // Buy 4 Sanbuqs (#20) at Gold Rock City (surveyed: 3 pier berths + SSE harbour anchorage):
                // first 3 must moor at Gold Rock pier berths 0..2 without anchor, 4th must overflow to anchored harbour berth.
                WorldDatabase.StarterPierBerth[] goldRockBerths = VesselSpawnService.GetPortPierBerths(0);
                Assert(goldRockBerths.Length == 3, "Expected 3 surveyed Gold Rock City berths");

                VesselLifecycleStateMsg s1 = Buy(20, goldRockShowcase, 704u);
                VesselLifecycleStateMsg s2 = Buy(20, goldRockShowcase, 705u);
                VesselLifecycleStateMsg s3 = Buy(20, goldRockShowcase, 706u);
                VesselLifecycleStateMsg s4 = Buy(20, goldRockShowcase, 707u);
                grPier0Idx = s1.BoatIndex;
                grPier1Idx = s2.BoatIndex;
                grPier2Idx = s3.BoatIndex;
                grAnchorIdx = s4.BoatIndex;

                VesselLifecycleStateMsg[] grPierMsgs = { s1, s2, s3 };
                for (int i = 0; i < grPierMsgs.Length; i++)
                {
                    var m = grPierMsgs[i];
                    Assert(m.Manifest.NeedsInitialDockMooring && !m.Manifest.Anchor.Set && m.Manifest.Anchor.CurrentLength == 0f,
                        "Gold Rock Sanbuq #" + (i + 1) + " must moor at pier berth " + i + " without anchor");
                    Assert(Math.Abs(QuatNorm(m.Manifest.Rot) - 1f) < 0.02f,
                        "Gold Rock Sanbuq #" + (i + 1) + " has invalid rotation");
                    Assert(VesselSpawnService.TryIdentifyPierBerth(m.Manifest.RealPos, out var grId) &&
                           grId.FirstBollard == goldRockBerths[i].FirstBollard &&
                           grId.SecondBollard == goldRockBerths[i].SecondBollard,
                        "Gold Rock Sanbuq #" + (i + 1) + " must resolve to Gold Rock berth " + i + " bollards");
                    Assert(DistXz(m.Manifest.RealPos, goldRockShowcase) >= 22f,
                        "Gold Rock Sanbuq #" + (i + 1) + " must stay >= 22m clear of showcase #20");
                }

                Assert(!s4.Manifest.NeedsInitialDockMooring && s4.Manifest.Anchor.Set &&
                       Math.Abs(s4.Manifest.Anchor.CurrentLength - VesselSpawnService.DefaultAnchorageAnchorLength) < 1e-4f,
                    "Gold Rock Sanbuq #4 at full pier must overflow to anchored harbour berth");
                Assert(Math.Abs(QuatNorm(s4.Manifest.Rot) - 1f) < 0.02f && s4.Manifest.RealPos.y < -0.1f,
                    "Gold Rock Sanbuq #4 overflow lost float precision");
                Assert(!VesselSpawnService.TryIdentifyPierBerth(s4.Manifest.RealPos, out _),
                    "Gold Rock Sanbuq #4 overflow must not match any pier berth");
                Assert(DistXz(s4.Manifest.RealPos, goldRockShowcase) >= 22f &&
                       DistXz(s4.Manifest.RealPos, s1.Manifest.RealPos) >= 22f &&
                       DistXz(s4.Manifest.RealPos, s2.Manifest.RealPos) >= 22f &&
                       DistXz(s4.Manifest.RealPos, s3.Manifest.RealPos) >= 22f,
                    "Gold Rock Sanbuq #4 must stay >= 22m clear of showcase #20 and all pier Sanbuqs");

                // Symmetric pairwise anchorage clearance: a small Dhow (18m) arriving after a large Jong (28m)
                // must still respect the Jong's 28m clearance, and recovering a vessel in place must ignore itself.
                var symDb = WorldDatabase.CreateStarterWorld("sym-clearance-db", 1); // Emerald starter (#90), Neverdin #10 is unowned FOR SALE
                WorldPortCatalog.TryGetPort(2, out PortCatalogEntry neverdinPort);
                var storedDb = WorldDatabase.CreateStarterWorld("stored-showcase", 0);
                var stock = storedDb.Vessels[storedDb.VesselByBoatIndex[10]];
                stock.IsStored = true;
                var whileStored = VesselSpawnService.PlanRecoveryAnchorage(storedDb, neverdinPort, 10, 0, Quaternion.identity);
                storedDb.Vessels.Remove(stock.VesselId);
                storedDb.VesselByBoatIndex.Remove(stock.BoatIndex);
                var afterSale = VesselSpawnService.PlanRecoveryAnchorage(storedDb, neverdinPort, 10, 0, Quaternion.identity);
                Assert(whileStored.RealPos == neverdinBerths[0].BoatPos && afterSale.RealPos == neverdinBerths[1].BoatPos,
                    "Stored vanilla hull stays hidden, sale restores the unowned showcase");
                VesselSpawnPlan unownedNeverdinBuy = VesselSpawnService.PlanPurchaseSpawn(symDb, 10, 0, neverdinBerths[0].BoatPos, Quaternion.identity);
                Assert(unownedNeverdinBuy.UsedPierBerth &&
                       unownedNeverdinBuy.PierBerth.FirstBollard == neverdinBerths[1].FirstBollard,
                    "Buying Dhow #10 in Neverdin when #10 is unowned FOR SALE must skip Berth 0 and use Berth 1 (8.1m across pier)");

                VesselSpawnPlan jongPlan = VesselSpawnService.PlanRecoveryAnchorage(symDb, neverdinPort, 70, -0.6f, Quaternion.identity);
                var jongBuy = VesselSpawnService.PlanPurchaseSpawn(symDb, 70, 0, neverdinBerths[0].BoatPos, Quaternion.identity);
                Assert(!jongBuy.UsedPierBerth && jongBuy.AnchorSet && !jongBuy.NeedsInitialDockMooring,
                    "Purchased Jong cannot use a pier too small for recovery");
                var brigBuy = VesselSpawnService.PlanPurchaseSpawn(symDb, 50, 0, neverdinBerths[0].BoatPos, Quaternion.identity);
                Assert(DistXz(brigBuy.RealPos, neverdinBerths[0].BoatPos) >= 14f,
                    "Purchase must respect the incoming Brig's 14m clearance");
                var portBuy = VesselSpawnService.PlanPurchaseSpawn(symDb, 10, 0,
                    new Vector3(neverdinPort.X, 0, neverdinPort.Z), Quaternion.identity);
                Assert(portBuy.RealPos != neverdinBerths[0].BoatPos,
                    "Purchase by port coordinates must avoid the unowned scene hull at the surveyed berth");
                var secondDisplay = neverdinBerths[1].BoatPos;
                var otherBuy = VesselSpawnService.PlanPurchaseSpawn(symDb, 20, 0, secondDisplay, Quaternion.identity);
                Assert(DistXz(otherBuy.RealPos, neverdinBerths[0].BoatPos) >= 14f &&
                       DistXz(otherBuy.RealPos, secondDisplay) >= 14f,
                    "A separate shipyard display and an unowned starter must both stay clear");
                Assert(!jongPlan.UsedPierBerth && jongPlan.AnchorSet && !jongPlan.NeedsInitialDockMooring,
                    "Large Jong (28m clearance > 23m) recovery must fall back to harbour anchorage");
                var jongVr = VesselSpawnService.CreateVesselRecord(Guid.NewGuid(), 1000, 1u, 70, Guid.Empty, Guid.Empty, 45000, jongPlan);
                symDb.Vessels[jongVr.VesselId] = jongVr;

                VesselSpawnPlan jongSelfRecover = VesselSpawnService.PlanRecoveryAnchorage(symDb, neverdinPort, 70, -0.6f, Quaternion.identity, excludeVesselId: jongVr.VesselId);
                Assert(DistXz(jongSelfRecover.RealPos, jongVr.RealPos) < 0.01f,
                    "Recovering a vessel already at slot 0 with excludeVesselId must not treat itself as an obstacle");

                VesselSpawnPlan dhowPierPlan = VesselSpawnService.PlanRecoveryAnchorage(symDb, neverdinPort, 10, -0.6f, Quaternion.identity);
                Assert(dhowPierPlan.UsedPierBerth && dhowPierPlan.NeedsInitialDockMooring && !dhowPierPlan.AnchorSet &&
                       dhowPierPlan.PierBerth.FirstBollard == neverdinBerths[1].FirstBollard,
                    "Recovering Dhow in Neverdin when #10 is unowned FOR SALE must pick free pier Berth 1 instead of anchorage");

                // Medium hull (Brig #50, 14m pier radius) must stay >= 14m clear of unowned FOR SALE Dhow #10 at Berth 0 (skipping Berth 1 at 8.1m).
                VesselSpawnPlan brigNeverdinPlan = VesselSpawnService.PlanRecoveryAnchorage(symDb, neverdinPort, 50, -0.6f, Quaternion.identity);
                Assert(DistXz(brigNeverdinPlan.RealPos, neverdinBerths[0].BoatPos) >= 14f,
                    "Brig recovering to Neverdin must stay >= 14m clear of unowned FOR SALE Dhow #10 at Berth 0 (got " +
                    DistXz(brigNeverdinPlan.RealPos, neverdinBerths[0].BoatPos).ToString("F2") + "m)");

                // Anchorage fallback must also stay clear of unowned FOR SALE starter showcase hulls (Siren Song Cog #40).
                WorldPortCatalog.TryGetPort(18, out PortCatalogEntry sirenSongPort);
                var sirenSongBerths = VesselSpawnService.GetRegionStarterBerths(2);
                VesselSpawnPlan jongSirenSong = VesselSpawnService.PlanRecoveryAnchorage(symDb, sirenSongPort, 70, -0.6f, Quaternion.identity);
                Assert(!jongSirenSong.UsedPierBerth && jongSirenSong.AnchorSet &&
                       DistXz(jongSirenSong.RealPos, sirenSongBerths[0].BoatPos) >= 28f,
                    "Jong anchorage at Siren Song must stay >= 28m clear of unowned FOR SALE Cog #40 (got " +
                    DistXz(jongSirenSong.RealPos, sirenSongBerths[0].BoatPos).ToString("F2") + "m)");

                // Symmetric pier clearance: a small Dhow (6.5m) must respect a parked medium Brig's 14m pier radius.
                var parkedBrig = VesselSpawnService.CreateVesselRecord(Guid.NewGuid(), 1005, 1u, 50, Guid.Empty, Guid.Empty, 0,
                    new VesselSpawnPlan(neverdinBerths[0].BoatPos, neverdinBerths[0].BoatRot, false, 0f, true, true, 2, neverdinBerths[0]));
                symDb.Vessels[parkedBrig.VesselId] = parkedBrig;
                symDb.VesselByBoatIndex[10] = parkedBrig.VesselId; // silence FOR SALE check to isolate parked Brig check
                VesselSpawnPlan dhowNextToBrig = VesselSpawnService.PlanRecoveryAnchorage(symDb, neverdinPort, 10, -0.6f, Quaternion.identity);
                Assert(DistXz(dhowNextToBrig.RealPos, parkedBrig.RealPos) >= 14f,
                    "Small Dhow recovery must respect parked Brig's 14m pier radius (got " +
                    DistXz(dhowNextToBrig.RealPos, parkedBrig.RealPos).ToString("F2") + "m)");
                symDb.VesselByBoatIndex.Remove(10);
                symDb.Vessels.Remove(parkedBrig.VesselId);

                for (int b = 0; b < neverdinBerths.Length; b++)
                {
                    var blocker = VesselSpawnService.CreateVesselRecord(Guid.NewGuid(), (ushort)(1010 + b), 1u, 10, Guid.Empty, Guid.Empty, 0,
                        new VesselSpawnPlan(neverdinBerths[b].BoatPos, neverdinBerths[b].BoatRot, false, 0f, true, true, 2, neverdinBerths[b]));
                    symDb.Vessels[blocker.VesselId] = blocker;
                }

                VesselSpawnPlan dhowAfterJong = VesselSpawnService.PlanRecoveryAnchorage(symDb, neverdinPort, 10, -0.6f, Quaternion.identity);
                Assert(!dhowAfterJong.UsedPierBerth && dhowAfterJong.AnchorSet && !dhowAfterJong.NeedsInitialDockMooring,
                    "Dhow recovery must fall back to anchorage once all pier berths are occupied");
                Assert(DistXz(dhowAfterJong.RealPos, jongVr.RealPos) >= 28f,
                    "Dhow anchorage after Jong must respect symmetric 28m clearance (got " + DistXz(dhowAfterJong.RealPos, jongVr.RealPos).ToString("F2") + "m)");

                var full = new WorldDatabase();
                Assert(VesselSpawnService.TryGetSurveyedAnchorage(2, out var spec), "Neverdin anchorage");
                var grid = VesselSpawnService.ResolveCustomAnchorageGrid(2, spec);
                for (int row = 0; row < VesselSpawnService.HarbourAnchorageSpec.RowCount; row++)
                    for (int col = 0; col < grid.ColOffsets.Length; col++)
                        full.AddStarterVessel(10, grid.CandidateAt(row, col));
                var overflow = VesselSpawnService.PlanRecoveryAnchorage(full, neverdinPort, 70, 0, Quaternion.identity);
                var overflowBuy = VesselSpawnService.PlanPurchaseSpawn(full, 70, 0, neverdinBerths[0].BoatPos, Quaternion.identity);
                Assert(overflow.AnchorSet && overflow.RealPos == overflowBuy.RealPos &&
                       overflow.RealPos.y == grid.WaterlineY &&
                       full.Vessels.Values.All(b => DistXz(b.RealPos, overflow.RealPos) >= 28f),
                    "Purchases and recoveries stay clear when the entire surveyed grid including its fallback is occupied");

                // At these coordinates the float step is 1/64 m. The second hull is just
                // outside the ideal tangent but overlaps the old rounded overflow point.
                var diagonal = new VesselSpawnService.AnchorageSpec(new Vector3(200000, 0, 200000),
                    new Vector3(.0337f, 4, 1), Vector3.right, -.6f, Quaternion.identity, 1, 28, 1.1f, 36);
                var custom = new PortCatalogService();
                custom.RegisterCustomAnchorage(2, diagonal);
                var tangent = new WorldDatabase();
                var fallback = VesselSpawnService.ResolveCustomAnchorageGrid(2, diagonal).FallbackPosition();
                tangent.AddStarterVessel(101, fallback);
                tangent.AddStarterVessel(102, fallback + new Vector3(28.921875f, 0, 26.84375f));
                var clear = VesselSpawnService.PlanRecoveryAnchorage(tangent, neverdinPort, 70, 0,
                    Quaternion.identity, portCatalog: custom);
                Assert(clear.RealPos.y == diagonal.WaterlineY && clear.RealPos.z > fallback.z &&
                       tangent.Vessels.Values.All(b => DistXz(b.RealPos, clear.RealPos) >= 28f),
                    "Overflow stays level and clears a tangent hull after world-coordinate rounding");
            }
        }

        // Verify WAL replay preserves unified purchase spawn flags across server restart.
        using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            Assert(hostReloaded.Database.TryGetVesselByBoatIndex(buyPier1Idx, out var r1) && r1.NeedsInitialDockMooring && !r1.AnchorSet,
                "WAL replay lost pier mooring state for purchased Dhow #1");
            Assert(hostReloaded.Database.TryGetVesselByBoatIndex(buyPier2Idx, out var r2) && r2.NeedsInitialDockMooring && !r2.AnchorSet,
                "WAL replay lost pier mooring state for purchased Dhow #2");
            Assert(hostReloaded.Database.TryGetVesselByBoatIndex(buyAnchorIdx, out var r3) && !r3.NeedsInitialDockMooring && r3.AnchorSet &&
                   Math.Abs(r3.AnchorLength - VesselSpawnService.DefaultAnchorageAnchorLength) < 1e-4f,
                "WAL replay lost anchorage state for purchased Dhow #3");
            Assert(hostReloaded.Database.TryGetVesselByBoatIndex(grPier0Idx, out var g0) && g0.NeedsInitialDockMooring && !g0.AnchorSet &&
                   hostReloaded.Database.TryGetVesselByBoatIndex(grPier1Idx, out var g1) && g1.NeedsInitialDockMooring && !g1.AnchorSet &&
                   hostReloaded.Database.TryGetVesselByBoatIndex(grPier2Idx, out var g2) && g2.NeedsInitialDockMooring && !g2.AnchorSet &&
                   hostReloaded.Database.TryGetVesselByBoatIndex(grAnchorIdx, out var g3) && !g3.NeedsInitialDockMooring && g3.AnchorSet &&
                   Math.Abs(g3.AnchorLength - VesselSpawnService.DefaultAnchorageAnchorLength) < 1e-4f,
                "WAL replay lost Gold Rock Sanbuq pier/anchorage states");
        }
    }

    private interface ITestSharedBannerService
    {
        string GetBanner();
    }

    private sealed class TestSharedBannerServiceImpl : ITestSharedBannerService
    {
        public string GetBanner() => "v4-di-ok";
    }

    private sealed class SmokeV4ProviderPlugin : SailwindCoop.Server.Contracts.ServerPluginBase, SailwindCoop.Server.Contracts.IServerModEndpointV4
    {
        public int DayEvents;
        public int CheckpointEvents;
        public int PauseEvents;
        public int TimerTicks;
        public bool MainThreadRan;
        public readonly List<string> LifecycleKinds = new List<string>();
        public string LastEconomySourcePluginGuid = "";
        public bool DenyNextSpawn;
        public bool OverrideNextSpawnPosition;
        public SailwindCoop.Server.Contracts.IPluginContext Ctx;

        public override SailwindCoop.Server.Contracts.PluginMetadata Metadata { get; } = new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.smoke.v4provider",
            DisplayName = "Smoke V4 Provider",
            Version = "1.0.0",
            ApiVersion = 1,
            RequestedPermissions = SailwindCoop.Server.Contracts.PluginPermission.All,
        };

        public override void OnLoad(SailwindCoop.Server.Contracts.IPluginContext ctx)
        {
            Ctx = ctx;
            ctx.Services.Register<ITestSharedBannerService>(new TestSharedBannerServiceImpl());
            ctx.ModNet.RegisterEndpoint("com.smoke.v4mod", 2, this);
            ctx.ModNet.RegisterRpcHandler("com.smoke.v4rpc", 3, 7, (sender, req) =>
            {
                var resp = new byte[(req?.Length ?? 0) + 1];
                resp[0] = 0x7F;
                if (req != null && req.Length > 0) Buffer.BlockCopy(req, 0, resp, 1, req.Length);
                return resp;
            });
            ctx.Commands.RegisterCommand("v4ping", (cmd, args) => "pong:" + (args ?? "").Trim(), "v4ping <msg>", "Smoke test v4 command", "vp");
            ctx.Panel.RegisterStatusContributor("health", () => new Dictionary<string, object>(StringComparer.Ordinal) { ["status"] = "green" });
            ctx.Panel.RegisterRpcAction("v4_echo", req => new Dictionary<string, object>(StringComparer.Ordinal) { ["ok"] = true, ["echo"] = SimpleJson.GetString(req, "msg", "") });
            ctx.Ports.RegisterCustomPort(
                new SailwindCoop.Server.Contracts.PortInfoSnapshot { PortIndex = 999, Name = "Mod Isle", Region = 0, IsShipyardHub = true, X = 12345f, Z = -6789f },
                new[] { new SailwindCoop.Server.Contracts.PierBerthInfo { Position = new SailwindCoop.Server.Contracts.WorldVec3(12365f, -0.5f, -6790f), FirstBollard = "mod_b1", SecondBollard = "mod_b2" } },
                new SailwindCoop.Server.Contracts.AnchorageInfo { Origin = new SailwindCoop.Server.Contracts.WorldVec3(12360f, 0f, -6840f), Waterward = new SailwindCoop.Server.Contracts.WorldVec3(0f, 0f, -1f), Lateral = new SailwindCoop.Server.Contracts.WorldVec3(1f, 0f, 0f) });
            ctx.Storage.WriteSidecar("cfg", new byte[] { 1, 2, 3, 4 });
            ctx.Storage.SaveJsonConfig("settings.json", new Dictionary<string, object> { ["rate"] = 42, ["label"] = "alpha" });
        }

        public override void OnStart(SailwindCoop.Server.Contracts.IPluginContext ctx)
        {
            ctx.Events.Subscribe<SailwindCoop.Server.Contracts.WorldDayChangedEvent>(_ => DayEvents++);
            ctx.Events.Subscribe<SailwindCoop.Server.Contracts.CheckpointWrittenEvent>(_ => CheckpointEvents++);
            ctx.Events.Subscribe<SailwindCoop.Server.Contracts.WorldPausedChangedEvent>(_ => PauseEvents++);
            ctx.Events.Subscribe<SailwindCoop.Server.Contracts.VesselLifecycleEvent>(e => LifecycleKinds.Add(e.Kind));
            ctx.Events.Subscribe<SailwindCoop.Server.Contracts.EconomyOpCommittedEvent>(e => LastEconomySourcePluginGuid = e.SourcePluginGuid ?? "");
            ctx.Events.Subscribe<SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent>(e =>
            {
                if (DenyNextSpawn)
                {
                    e.Verdict = SailwindCoop.Server.Contracts.PluginHookVerdict.Deny("blocked-by-v4-test");
                    return;
                }
                if (OverrideNextSpawnPosition)
                {
                    e.Position = new SailwindCoop.Server.Contracts.WorldVec3(12355f, 0f, -6795f);
                    e.Modified = true;
                }
            });
            ctx.Scheduler.RunEvery(50, () => TimerTicks++);
            System.Threading.Tasks.Task.Run(() => ctx.Scheduler.EnqueueMainThread(() => MainThreadRan = true)).GetAwaiter().GetResult();
        }

        public void OnModPacket(SailwindCoop.Server.Contracts.PeerSnapshot sender, ushort messageId, byte[] payload, bool reliable) { }
    }

    private sealed class SmokeV4ConsumerPlugin : SailwindCoop.Server.Contracts.ServerPluginBase
    {
        public string ResolvedBanner = "";
        public bool DeniedEconomyMutation;
        public bool DeniedSpawnMutation;
        public bool IsolatedFromHostInternals;

        public override SailwindCoop.Server.Contracts.PluginMetadata Metadata { get; } = new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.smoke.v4consumer",
            DisplayName = "Smoke V4 Consumer",
            Version = "1.0.0",
            ApiVersion = 1,
            RequestedPermissions = SailwindCoop.Server.Contracts.PluginPermission.All,
        };

        public override void OnStart(SailwindCoop.Server.Contracts.IPluginContext ctx)
        {
            try { ctx.Events.Subscribe<SailwindCoop.Server.Contracts.VesselSpawnPlanningEvent>(e => e.Modified = true); }
            catch (UnauthorizedAccessException) { DeniedSpawnMutation = true; }
            if (ctx.Services.TryGet<ITestSharedBannerService>(out var svc))
                ResolvedBanner = svc.GetBanner();
            IsolatedFromHostInternals =
                !ctx.Services.TryGet<WorldServerHost>(out _) &&
                !ctx.Services.TryGet<EconomyEngine>(out _) &&
                !ctx.Services.TryGet<WorldDatabase>(out _);
            try
            {
                ctx.Economy.AdjustWallet(Guid.NewGuid(), 0, 100);
            }
            catch (UnauthorizedAccessException)
            {
                DeniedEconomyMutation = true;
            }
        }
    }

    private sealed class SmokeV4FaultingPlugin : SailwindCoop.Server.Contracts.ServerPluginBase, SailwindCoop.Server.Contracts.IServerModEndpointV4
    {
        public override SailwindCoop.Server.Contracts.PluginMetadata Metadata { get; } = new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.smoke.v4fault",
            DisplayName = "Smoke V4 Faulting",
            Version = "1.0.0",
            ApiVersion = 1,
            RequestedPermissions = SailwindCoop.Server.Contracts.PluginPermission.All,
        };

        public override void OnLoad(SailwindCoop.Server.Contracts.IPluginContext ctx)
        {
            ctx.ModNet.RegisterEndpoint("com.smoke.v4fault.ep", 1, this);
            ctx.Commands.RegisterCommand("v4boom", (c, a) => throw new InvalidOperationException("intentional fault"));
        }

        public void OnModPacket(SailwindCoop.Server.Contracts.PeerSnapshot sender, ushort messageId, byte[] payload, bool reliable)
        {
            throw new InvalidOperationException("intentional endpoint fault");
        }
    }

    private sealed class SmokeV4StartFailPlugin : SailwindCoop.Server.Contracts.ServerPluginBase
    {
        public override SailwindCoop.Server.Contracts.PluginMetadata Metadata { get; } = new SailwindCoop.Server.Contracts.PluginMetadata
        {
            Guid = "com.smoke.v4startfail",
            DisplayName = "Smoke V4 StartFail",
            Version = "1.0.0",
            ApiVersion = 1,
            RequestedPermissions = SailwindCoop.Server.Contracts.PluginPermission.CustomCommands | SailwindCoop.Server.Contracts.PluginPermission.CustomPorts,
        };

        public override void OnLoad(SailwindCoop.Server.Contracts.IPluginContext ctx)
        {
            ctx.Ports.RegisterCustomPort(new SailwindCoop.Server.Contracts.PortInfoSnapshot { PortIndex = 899, Name = "Half-started" });
            ctx.Ports.RegisterCustomPort(new SailwindCoop.Server.Contracts.PortInfoSnapshot { PortIndex = 999, Name = "Temporary override" });
            ctx.Commands.RegisterCommand("v4halfstart", (c, a) => "should-be-torn-down");
        }

        public override void OnStart(SailwindCoop.Server.Contracts.IPluginContext ctx)
        {
            throw new InvalidOperationException("intentional OnStart failure");
        }
    }

    private sealed class SmokeCustomWalHandler : IWalRecordHandler
    {
        public WalOpKind OpKind => (WalOpKind)5001;
        public int ReplayedCount;
        public string LastNote = "";

        public void ApplyReplay(WalRecord record)
        {
            ReplayedCount++;
            LastNote = record.Facts != null ? Encoding.UTF8.GetString(record.Facts) : "";
        }
    }

    private sealed class SmokeCustomCompatModule : IServerCompatModule
    {
        public string ModuleId => "smoke.custom.compat";
        public string SidecarKey => null;
        public int HandledCount;
        public int LastNote;

        public bool HandlesMsgType(MsgType type) => type == MsgType.CrewNote;
        public void Load(WorldDatabase database) { }
        public void Save(WorldDatabase database) { }
        public void Clear() { }
        public void AppendGlobalBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures) { }
        public void AppendBubbleBaseline(List<ModCompatBaselineItem> list, ModFeatures peerFeatures, uint bubbleId) { }

        public bool HandleMessage(
            INetMessage message,
            ModCompatSenderContext sender,
            IWorldServerTransport transport,
            IReadOnlyList<ModCompatSenderContext> activePeers)
        {
            if (message is CrewNoteMsg note)
            {
                HandledCount++;
                LastNote = note.Note;
                return true;
            }
            return false;
        }

        public void OnPeerDisconnected(uint netId, IWorldServerTransport transport, IReadOnlyList<ModCompatSenderContext> activePeers) { }
    }

    private sealed class SmokeDisposableService : IDisposable
    {
        public bool Disposed;
        public void Dispose() => Disposed = true;
    }

    private static void TestServiceArchitectureAndPluginApiV4(string tempRoot)
    {
        string worldDir = Path.Combine(tempRoot, "service-arch-v4");
        string serverRoot = Path.Combine(tempRoot, "service-arch-v4-root");
        string pluginsDir = Path.Combine(serverRoot, "server_plugins");
        Directory.CreateDirectory(pluginsDir);

        var cfg = new ServerConfig
        {
            WorldId = "service-arch-v4-world",
            UseRealStarterWorld = true,
            StartRegion = 0,
            PauseWhenEmpty = false,
            EnableServerPlugins = true,
            ServerPluginsDirectory = "server_plugins",
            ServerPluginPermissions = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase)
            {
                ["com.smoke.v4consumer"] = new List<string> { "WorldRead" },
            },
        };
        // Verify ServerPluginPermissions JSON round-trip
        ServerConfig roundTrippedCfg = ServerConfig.FromJson(cfg.ToJson());
        Assert(roundTrippedCfg.TryGetPluginPermissionCap("com.smoke.v4consumer", out var cap) &&
               cap == SailwindCoop.Server.Contracts.PluginPermission.WorldRead,
            "ServerConfig.ServerPluginPermissions JSON round-trip failed");

        uint spawnedItemId = 0u;
        Guid spawnedVesselId = Guid.Empty;
        Guid createdContractId = Guid.Empty;
        var customWalHandler = new SmokeCustomWalHandler();

        using (var host = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            // Verify ServiceContainer wiring across all core and domain services
            Assert(host.Services.Get<SessionRegistry>() == host.Sessions, "SessionRegistry missing from ServiceContainer");
            Assert(host.Services.Get<WorldStorageService>() == host.Storage, "WorldStorageService missing from ServiceContainer");
            Assert(host.Services.Get<AdminCommandService>() == host.AdminCommands, "AdminCommandService missing from ServiceContainer");
            Assert(host.Services.Get<PanelExtensionService>() == host.PanelExtensions, "PanelExtensionService missing from ServiceContainer");
            Assert(host.Services.Get<AuthAndJoinService>() == host.AuthService, "AuthAndJoinService missing from ServiceContainer");
            Assert(host.Services.Get<VesselDomainService>() == host.VesselService, "VesselDomainService missing from ServiceContainer");
            Assert(host.Services.Get<ItemDomainService>() == host.ItemService, "ItemDomainService missing from ServiceContainer");
            Assert(host.Services.Get<HouseDomainService>() == host.HouseService, "HouseDomainService missing from ServiceContainer");
            Assert(host.Services.Get<PortCatalogService>() == host.Ports, "PortCatalogService missing from ServiceContainer");
            Assert(host.Services.Get<VesselCatalogService>() == host.VesselCatalog, "VesselCatalogService missing from ServiceContainer");
            Assert(host.Services.Get<WalTransactionService>() == host.WalTx, "WalTransactionService missing from ServiceContainer");
            Assert(host.Services.Get<ScopedReplicationService>() == host.Replication, "ScopedReplicationService missing from ServiceContainer");

            // VesselCatalogService embedded defaults + vessels-catalog.override.json unified schema
            Assert(host.VesselCatalog.GetShipGoldPrice(20) == 75 && host.VesselCatalog.GetHullAnchorageClearance(70) == 28f &&
                   host.VesselCatalog.IsHouseSceneIndex(201) && host.VesselCatalog.IsStarterHullPrefab(10),
                "VesselCatalogService embedded defaults mismatch");
            string vesselOverrideDir = Path.Combine(tempRoot, "vessel-override-unified");
            Directory.CreateDirectory(vesselOverrideDir);
            File.WriteAllText(Path.Combine(vesselOverrideDir, VesselCatalogService.OverrideFileName),
                "{\n" +
                "  \"vessels\": [\n" +
                "    { \"sceneIndex\": 20, \"priceGold\": 12500, \"sellRefundRatio\": 0.6, \"anchorageClearanceMeters\": 24.0 },\n" +
                "    { \"sceneIndex\": 310, \"name\": \"Mod Sloop\", \"region\": 2, \"isPurchasable\": true, \"priceGold\": 9000, \"anchorageClearanceMeters\": 20.0 }\n" +
                "  ]\n" +
                "}\n");
            var customVessels = new VesselCatalogService(vesselOverrideDir);
            Assert(customVessels.GetShipGoldPrice(20) == 12500 && customVessels.GetSellRefundGold(20, 0) == 7500 &&
                   Math.Abs(customVessels.GetHullAnchorageClearance(20) - 24f) < 0.01f,
                "VesselCatalogService override for existing hull failed");
            Assert(customVessels.IsPurchasableShipSceneIndex(310) && customVessels.DescribeHull(310) == "Mod Sloop" &&
                   customVessels.GetShipGoldPrice(310) == 9000,
                "VesselCatalogService custom modded hull override failed");
            bool invalidHullRejected = false;
            try { customVessels.RegisterOrOverride(new VesselCatalogEntry(70000, "Bad", 0, false, true, false, 100, 0, 0.5f, 18f)); }
            catch (ArgumentOutOfRangeException) { invalidHullRejected = true; }
            Assert(invalidHullRejected, "VesselCatalogService must reject sceneIndex > ushort.MaxValue");

            // Post-gate PacketDispatcher coverage + security gate enforcement (pre-handshake packet must NOT reach post-gate handler)
            foreach (MsgType coreType in new[]
            {
                MsgType.HelloExt, MsgType.SpawnSelect, MsgType.ClientBootstrapReady,
                MsgType.CrewActionRequest, MsgType.CrewMissionRequest, MsgType.MissionReward,
                MsgType.VesselPurchaseOrHouseRequest, MsgType.PlayerCharacterState,
                MsgType.BubbleCheckpoint, MsgType.ShopRequest, MsgType.MarketQuery
            })
            {
                Assert(host.Dispatcher.IsDecodedRegistered(coreType), "Core PacketDispatcher handler missing for " + coreType);
            }
            int postGateHits = 0;
            host.Dispatcher.RegisterPostGateRaw(MsgType.ForageTaken, (in PacketDispatchContext _) => postGateHits++);
            long rejectedBefore = host.RejectedByDirectionGateCount;
            host.OnPeerConnected(901u, "127.0.0.1:901");
            host.OnPacketReceived(901u, PeerExt.InteractiveChannel, DeliveryMethod.ReliableOrdered, MsgType.ForageTaken, new ArraySegment<byte>(new byte[] { 1, 2, 3, 4 }));
            Assert(postGateHits == 0 && host.RejectedByDirectionGateCount > rejectedBefore,
                "Post-gate PacketDispatcher handler must not bypass MessageDirection/handshake security gates");
            host.OnPeerDisconnected(901u, "gate-test");

            // ScopedReplicationService parked-vessel queueing
            Guid queuedParkedId = Guid.Empty;
            var parkedProbe = new VesselRecord { VesselId = Guid.NewGuid(), BoatIndex = 1090, AssignedBubbleId = 0u, SimState = VesselSimState.Parked };
            int sentParked = host.Replication.SendToVesselBubbleOrQueue(parkedProbe, _ => { }, id => queuedParkedId = id);
            Assert(sentParked == 0 && queuedParkedId == parkedProbe.VesselId,
                "ScopedReplicationService must queue parked vessels instead of broadcasting");

            // Two-phase Load -> Start for inter-plugin DI + server.config.json permission cap enforcement
            var provider = new SmokeV4ProviderPlugin();
            var consumer = new SmokeV4ConsumerPlugin();
            var faulting = new SmokeV4FaultingPlugin();
            var startFail = new SmokeV4StartFailPlugin();
            host.RegisterServerPluginV4(provider, startImmediately: false);
            host.RegisterServerPluginV4(consumer, startImmediately: false); // capped by ServerPluginPermissions in cfg!
            host.RegisterServerPluginV4(faulting, startImmediately: false);
            host.RegisterServerPluginV4(startFail, startImmediately: false);
            var dependent = new SmokeV4ConsumerPlugin();
            dependent.Metadata.Guid = "com.smoke.v4dependent";
            dependent.Metadata.Dependencies = new[] {
                new SailwindCoop.Server.Contracts.PluginDependencySpec { Guid = startFail.Metadata.Guid, MinVersion = "1.0" }
            };
            host.RegisterServerPluginV4(dependent, startImmediately: false);
            var future = new SmokeV4ConsumerPlugin();
            future.Metadata.Guid = "com.smoke.v4future";
            future.Metadata.Dependencies = new[] {
                new SailwindCoop.Server.Contracts.PluginDependencySpec { Guid = provider.Metadata.Guid, MinVersion = "1.0.1" }
            };
            bool versionDenied = false;
            try { host.RegisterServerPluginV4(future, startImmediately: false); }
            catch (InvalidOperationException) { versionDenied = true; }
            Assert(versionDenied, "Too-old dependency must block registration");
            host.StartPendingV4Plugins();

            Assert(host.ExecuteAdminCommand("v4halfstart").StartsWith("Unknown command:", StringComparison.Ordinal),
                "Plugin that threw in OnStart must be torn down immediately (command stayed active)");
            Assert(host.ExecuteAdminCommand("plugins").Contains("com.smoke.v4startfail") &&
                   host.ExecuteAdminCommand("plugins").Contains("[SUSPENDED]"),
                "Plugin that threw in OnStart must be marked [SUSPENDED]");

            Assert(consumer.DeniedSpawnMutation, "WorldRead must not grant mutable planning events");
            Assert(!host.IsV4Started(dependent) && dependent.ResolvedBanner == "", "Dependent started after provider failure");
            Assert(!host.Ports.TryGetPort(899, out _), "OnStart failure leaked custom port");
            Assert(consumer.ResolvedBanner == "v4-di-ok", "Inter-plugin DI failed in OnStart");
            Assert(consumer.IsolatedFromHostInternals, "Plugin DI container must NOT expose internal host services");
            Assert(consumer.DeniedEconomyMutation, "ServerPluginPermissions config cap did not block EconomyMutate call");

            // Custom commands, alias & help listing
            Assert(host.ExecuteAdminCommand("v4ping hello") == "pong:hello", "v4 registered command failed");
            Assert(host.ExecuteAdminCommand("vp hi") == "pong:hi", "v4 command alias failed");
            Assert(host.ExecuteAdminCommand("help").Contains("v4ping"), "help command must list registered plugin commands");

            // Reserved built-in panel RPC shadowing blocked
            bool reservedRpcBlocked = false;
            try { provider.Ctx.Panel.RegisterRpcAction("trash", _ => new Dictionary<string, object>()); }
            catch (InvalidOperationException) { reservedRpcBlocked = true; }
            Assert(reservedRpcBlocked, "PanelExtensionService must block overriding reserved built-in RPC actions");

            // Panel status contributor + custom Panel RPC
            Dictionary<string, object> status = host.BuildPanelStatusObject("running", 7777, 10L, "0.13.0");
            Assert(status.ContainsKey("pluginStatus"), "Panel status missing pluginStatus section");
            Dictionary<string, object> rpcRes = host.RunPanelRpc(new Dictionary<string, object>(StringComparer.Ordinal) { ["action"] = "v4_echo", ["msg"] = "ahoy" });
            Assert(SimpleJson.GetString(rpcRes, "echo", "") == "ahoy", "Custom Panel RPC handler failed");

            // Custom port catalog + VesselSpawnService integration
            Assert(host.Ports.TryGetPort(999, out PortCatalogEntry modPort) && modPort.Name == "Mod Isle", "Custom port registration failed");
            Assert(host.Ports.HasSurveyedAnchorage(999) && host.Ports.GetBerthsForPort(999).Count == 1, "Custom port berth/anchorage registration failed");
            VesselSpawnPlan customPortPlan = VesselSpawnService.PlanPurchaseSpawn(host.Database, 20, 0, new Vector3(12345f, 0f, -6789f), Quaternion.identity, host.Ports);
            var listed = provider.Ctx.Vessels.RunVesselAdminAction(new Dictionary<string, object> { ["mode"] = "list" });
            Assert(((List<Dictionary<string, object>>)listed["ports"]).Any(p => (int)p["id"] == 999 && (string)p["name"] == "Mod Isle"),
                "Vessel inspector must offer the same registered ports as restore");
            Assert(customPortPlan.UsedPierBerth && customPortPlan.PierBerth.FirstBollard == "mod_b1",
                "VesselSpawnService.PlanPurchaseSpawn did not use PortCatalogService custom berth");

            // Confined JSON config + traversal protection
            Dictionary<string, object> loadedCfg = provider.Ctx.Storage.LoadJsonConfig("settings.json");
            Assert(SimpleJson.GetInt(loadedCfg, "rate", 0) == 42 && SimpleJson.GetString(loadedCfg, "label", "") == "alpha",
                "IPluginStorageService JSON config round-trip failed");
            bool traversalBlocked = false;
            try { provider.Ctx.Storage.LoadJsonConfig("../escape.json"); }
            catch (UnauthorizedAccessException) { traversalBlocked = true; }
            Assert(traversalBlocked, "IPluginStorageService must block path traversal");
            bool adsBlocked = false;
            try { provider.Ctx.Storage.SaveJsonConfig("cfg.json:stream", new Dictionary<string, object>()); }
            catch (UnauthorizedAccessException) { adsBlocked = true; }
            Assert(adsBlocked, "IPluginStorageService must block colon/ADS file names");

            // PacketDispatcher completeness guard: every MsgType accepted by MessageDirection.AcceptOnWorldServer
            // must be covered by fast-path, dual-role/bubble relay, ServerModCompatCoordinator, or a registered PacketDispatcher handler.
            var unhandledAccepted = new List<MsgType>();
            foreach (MsgType mt in Enum.GetValues(typeof(MsgType)))
            {
                bool accepted = MessageDirection.AcceptOnWorldServer(mt, false, false) ||
                                MessageDirection.AcceptOnWorldServer(mt, true, false) ||
                                MessageDirection.AcceptOnWorldServer(mt, true, true);
                if (!accepted) continue;
                bool isPersonalBroadcast =
                    mt == MsgType.PlayerState ||
                    mt == MsgType.BeltState ||
                    mt == MsgType.PlayerSound ||
                    mt == MsgType.ChartCursor ||
                    mt == MsgType.CrewNote;
                bool handled =
                    mt == MsgType.Hello || // Explicitly rejected at pre-gate with ProtocolMismatch
                    mt == MsgType.VoiceData ||
                    mt == MsgType.RadioAudio ||
                    mt == MsgType.FarBoatState ||
                    mt == MsgType.CrestPrewarmVisual || // Validated by the dedicated fast-path visual router.
                    mt == MsgType.ControlEvent ||
                    mt == MsgType.PumpStroke ||
                    mt == MsgType.ItemRequest ||
                    mt == MsgType.BubbleControlEnvelope ||
                    MessageDirection.IsBubbleLeaderRequest(mt) ||
                    (MessageDirection.IsBubbleBroadcastState(mt) && !isPersonalBroadcast && mt != MsgType.MissionReward) ||
                    ServerModCompatCoordinator.IsHandledMsgType(mt) ||
                    host.Dispatcher.IsDecodedRegistered(mt) ||
                    host.Dispatcher.IsRawRegistered(mt);
                if (!handled)
                    unhandledAccepted.Add(mt);
            }
            Assert(unhandledAccepted.Count == 0,
                "MessageDirection.AcceptOnWorldServer accepts unhandled MsgType(s): " + string.Join(", ", unhandledAccepted));
            Assert(host.Dispatcher.DecodedHandlerCount >= 40,
                "Expected >= 40 decoded PacketDispatcher handlers from IServerPacketRegistrar domain services (got " + host.Dispatcher.DecodedHandlerCount + ")");

            // Server endpoints advertisement in ModStateStore (zero protocol change)
            Assert(host.ModApi.TryGetGlobal(WorldServerHost.SystemServerEndpointsModId, WorldServerHost.SystemServerEndpointsKeyId, out byte[] epBytes, out _),
                "Active server endpoints advertisement missing from ModStateStore");
            Assert(epBytes != null && epBytes.Length >= 9, "Active server endpoints advertisement payload malformed");

            // Typed RPC handler dispatch + response sender anti-spoof + schema mismatch guard
            uint rpcModId = ModIdHasher.ComputeModId("com.smoke.v4rpc");
            Assert(host.PluginHost.HasEndpoint(rpcModId, out ushort rpcSchema) && rpcSchema == 3, "RPC handler did not register endpoint");
            byte[] reqEnvelope = new byte[] { 0x01, 0x05, 0x00, 0x00, 0x00, 0xAA, 0xBB };
            Assert(host.PluginHost.DispatchModPacket(rpcModId, new PeerSessionSnapshot { NetId = 2u, PlayerName = "RpcTester" }, 7, reqEnvelope, true),
                "RPC handler dispatch returned false");
            bool schemaConflictRejected = false;
            try { provider.Ctx.ModNet.RegisterRpcHandler("com.smoke.v4rpc", 99, 8, (s, p) => p); }
            catch (InvalidOperationException) { schemaConflictRejected = true; }
            Assert(schemaConflictRejected, "RegisterRpcHandler with conflicting schemaVersion must throw InvalidOperationException");

            byte[] capturedRpcResp = null;
            provider.Ctx.ModNet.SendRpcRequest(2u, rpcModId, 7, new byte[] { 0x01 }, resp => capturedRpcResp = resp, timeoutMs: 5000L);
            byte[] spoofedResp = new byte[] { 0x02, 0x01, 0x00, 0x00, 0x00, 0xDE, 0xAD };
            host.PluginHost.DispatchModPacket(rpcModId, new PeerSessionSnapshot { NetId = 99u, PlayerName = "Spoofer" }, 7, spoofedResp, true);
            Assert(capturedRpcResp == null, "Spoofed RPC response from wrong NetId must be rejected");
            byte[] validResp = new byte[] { 0x02, 0x01, 0x00, 0x00, 0x00, 0x42 };
            host.PluginHost.DispatchModPacket(rpcModId, new PeerSessionSnapshot { NetId = 2u, PlayerName = "RpcTester" }, 7, validResp, true);
            Assert(capturedRpcResp != null && capturedRpcResp.Length == 1 && capturedRpcResp[0] == 0x42,
                "Valid RPC response from target NetId did not complete callback");

            // Economy mutations: crew treasury + SourcePluginGuid attribution + market price modifier + contracts
            Guid testPid = Guid.NewGuid();
            PlayerRecord testPlayer = host.Economy.EnsurePlayerCreated(testPid, "V4Captain", "", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            Assert(provider.Ctx.Economy.AdjustCrewTreasury(testPlayer.CrewId, 0, 777), "AdjustCrewTreasury failed");
            Assert(provider.LastEconomySourcePluginGuid == "com.smoke.v4provider",
                "EconomyOpCommittedEvent.SourcePluginGuid was not attributed (got '" + provider.LastEconomySourcePluginGuid + "')");
            host.Database.Markets[0] = new PortMarketRecord
            {
                PortId = 0,
                Goods = new List<MarketGoodsDto> { new MarketGoodsDto { GoodId = 1, BasePrice = 100f, CurrentPrice = 100f, Supply = 10f } },
            };
            using (provider.Ctx.Economy.RegisterMarketPriceModifier("double_gold", (p, g, price) => p == 0 && g == 1 ? price * 2f : price))
            {
                MarketSnapshotMsg mSnap = host.Economy.QueryMarket(new MarketQueryMsg { PortId = 0, RequestId = 1u });
                Assert(mSnap.Goods.Length == 1 && Math.Abs(mSnap.Goods[0].CurrentPrice - 200f) < 0.01f,
                    "Market price modifier did not adjust QueryMarket price");
            }
            Assert(provider.Ctx.Economy.CreateContract(0, 2, 10, 2, 500, 0, 10, testPlayer.CrewId, out createdContractId, out string cErr),
                "CreateContract failed: " + cErr);
            Assert(provider.Ctx.Economy.CompleteContract(createdContractId, out string ccErr), "CompleteContract failed: " + ccErr);

            // Vessel mutations: deny/override via VesselSpawnPlanningEvent + SpawnVessel + Store/Restore/Recover
            provider.DenyNextSpawn = true;
            Assert(!provider.Ctx.Vessels.SpawnVessel(20, 999, testPlayer.CrewId, testPid, default, SailwindCoop.Server.Contracts.WorldQuat.Identity, out _, out _, out string denyErr) &&
                   denyErr.Contains("blocked-by-v4-test"), "VesselSpawnPlanningEvent deny failed");
            provider.DenyNextSpawn = false;
            provider.OverrideNextSpawnPosition = true;
            Assert(provider.Ctx.Vessels.SpawnVessel(20, 999, testPlayer.CrewId, testPid, default, SailwindCoop.Server.Contracts.WorldQuat.Identity, out ushort v4Boat, out spawnedVesselId, out string spErr),
                "SpawnVessel failed: " + spErr);
            provider.OverrideNextSpawnPosition = false;
            Assert(host.Database.Vessels.TryGetValue(spawnedVesselId, out VesselRecord spawnedVr) && Math.Abs(spawnedVr.RealPos.x - 12355f) < 0.1f,
                "VesselSpawnPlanningEvent position override was not applied");
            Assert(spawnedVr.AnchorSet && !spawnedVr.NeedsInitialDockMooring, "Moving off the pier must discard stale bollards");
            Assert(provider.LifecycleKinds.Contains("spawned"), "VesselLifecycleEvent('spawned') did not fire");
            Assert(provider.Ctx.Vessels.StoreVessel(spawnedVesselId, "v4-store", out string stErr), "StoreVessel failed: " + stErr);
            Assert(provider.Ctx.Vessels.RestoreVessel(spawnedVesselId, 999, out string rsErr), "RestoreVessel at custom port 999 failed: " + rsErr);
            Assert(provider.Ctx.Vessels.RecoverVessel(spawnedVesselId, 999, out string rvErr), "RecoverVessel at custom port 999 failed: " + rvErr);
            Assert(provider.Ctx.Vessels.RenameVessel(testPid, testPlayer.CrewId, v4Boat, "V4 Renamed", bypassLeaderCheck: true, out string rnErr),
                "RenameVessel failed: " + rnErr);
            Assert(provider.LifecycleKinds.Contains("renamed"), "RenameVessel must publish VesselLifecycleEvent('renamed')");
            Assert(provider.Ctx.Vessels.AssignVesselToCrew(v4Boat, testPlayer.CrewId, out string asErr),
                "AssignVesselToCrew failed: " + asErr);
            Assert(provider.LifecycleKinds.Contains("reassigned"), "AssignVesselToCrew must publish VesselLifecycleEvent('reassigned')");

            // Item mutations: NaN rejection + SpawnItem, SetItemOwner, DespawnItem
            Assert(!provider.Ctx.Items.SpawnItem(12, SailwindCoop.Server.Contracts.ContractItemPlacementKind.WorldShore, Guid.Empty, new SailwindCoop.Server.Contracts.WorldVec3(float.NaN, 0f, 0f), SailwindCoop.Server.Contracts.WorldQuat.Identity, testPid, testPlayer.CrewId, out _, out _),
                "SpawnItem must reject NaN positions");
            Assert(provider.Ctx.Items.SpawnItem(12, SailwindCoop.Server.Contracts.ContractItemPlacementKind.VesselDeck, spawnedVesselId, new SailwindCoop.Server.Contracts.WorldVec3(0f, 1f, 0f), SailwindCoop.Server.Contracts.WorldQuat.Identity, testPid, testPlayer.CrewId, out spawnedItemId, out string itErr),
                "SpawnItem failed: " + itErr);
            Assert(provider.Ctx.Items.SetItemOwner(spawnedItemId, testPid, testPlayer.CrewId, (byte)ItemAccessMode.Crew, out string owErr),
                "SetItemOwner failed: " + owErr);
            Assert(provider.Ctx.Items.DespawnItem(spawnedItemId, out string dsErr), "DespawnItem failed: " + dsErr);

            // Moderation helpers + strict moderation command whitelist (prevent privilege escalation to stop/pause/plugin commands)
            Assert(provider.Ctx.Moderation.SetWhitelisted(testPid.ToString("N"), true, out _), "SetWhitelisted failed");
            Assert(provider.Ctx.Moderation.SetAdmin(testPid.ToString("N"), true, out _), "SetAdmin failed");
            provider.Ctx.Moderation.BanPlayer(testPid, "test-ban");
            Assert(provider.Ctx.Moderation.UnbanPlayer(testPid.ToString("N"), out _), "UnbanPlayer failed");
            Assert(!string.IsNullOrEmpty(provider.Ctx.Moderation.ExecuteAdminCommand("status")), "Moderation ExecuteAdminCommand('status') failed");
            Assert(!string.IsNullOrEmpty(provider.Ctx.Moderation.ExecuteAdminCommand("players")), "Moderation ExecuteAdminCommand('players') failed");
            foreach (string forbiddenCmd in new[] { "stop", "pause on", "save", "v4ping escalate" })
            {
                bool blocked = false;
                try { provider.Ctx.Moderation.ExecuteAdminCommand(forbiddenCmd); }
                catch (UnauthorizedAccessException) { blocked = true; }
                Assert(blocked, "Moderation ExecuteAdminCommand must reject non-moderation command '" + forbiddenCmd + "'");
            }

            // Custom IServerCompatModule dispatch for MsgType outside static IsHandledMsgType
            var customCompat = new SmokeCustomCompatModule();
            host.ModCompat.RegisterModule(customCompat);
            var noteWriter = new NetDataWriter();
            new CrewNoteMsg { Note = 77 }.Serialize(noteWriter);
            var senderCtx = new ModCompatSenderContext { SessionId = 1u, NetId = 2u, PlayerId = testPid, IsPlaying = true, IsBubbleLeader = true };
            bool compatHandled = host.ModCompat.HandleModMessage(MsgType.CrewNote, noteWriter.CopyData(), senderCtx, new NullTransport(), new[] { senderCtx });
            Assert(compatHandled && customCompat.HandledCount == 1 && customCompat.LastNote == 77,
                "Custom IServerCompatModule was not dispatched by ServerModCompatCoordinator.HandleModMessage");

            // ServiceContainer.UnregisterOwner must dispose and evict owned IDisposable singletons (prevent ALC retention)
            var localContainer = new ServiceContainer();
            var ownedDisposable = new SmokeDisposableService();
            localContainer.Register<SmokeDisposableService>(ownedDisposable, "smoke-alc-owner");
            Assert(localContainer.TryGet<SmokeDisposableService>(out _), "Owned disposable service missing before UnregisterOwner");
            localContainer.UnregisterOwner("smoke-alc-owner");
            Assert(ownedDisposable.Disposed && !localContainer.TryGet<SmokeDisposableService>(out _),
                "ServiceContainer.UnregisterOwner did not dispose/evict owned IDisposable singleton");

            // Unified port-berths.override.json schema (canonical port-berths.json keys: portPos, boatPos/boatRot, playerPos/playerRot, firstBollard/secondBollard, anchorage colOffsets/baseDist/rowStep/defaultRot)
            string overrideDir = Path.Combine(tempRoot, "port-override-unified");
            Directory.CreateDirectory(overrideDir);
            File.WriteAllText(Path.Combine(overrideDir, "port-berths.override.json"),
                "{\n" +
                "  \"ports\": [\n" +
                "    {\n" +
                "      \"portIndex\": 950,\n" +
                "      \"name\": \"Unified Harbor\",\n" +
                "      \"region\": 0,\n" +
                "      \"isShipyardHub\": true,\n" +
                "      \"portPos\": [21000, -4500],\n" +
                "      \"berths\": [\n" +
                "        {\n" +
                "          \"boatPos\": [21020, -0.5, -4510],\n" +
                "          \"boatRot\": [0, 0.7071, 0, 0.7071],\n" +
                "          \"playerPos\": [21015, 1.5, -4505],\n" +
                "          \"playerRot\": [0, 0, 0, 1],\n" +
                "          \"firstBollard\": \"u_b1\",\n" +
                "          \"secondBollard\": \"u_b2\"\n" +
                "        }\n" +
                "      ],\n" +
                "      \"anchorage\": {\n" +
                "        \"origin\": [21050, 0, -4550],\n" +
                "        \"waterward\": [0, 0, -1],\n" +
                "        \"lateral\": [1, 0, 0],\n" +
                "        \"waterlineY\": -0.5,\n" +
                "        \"defaultRot\": [0, 0, 0, 1],\n" +
                "        \"baseDist\": 25,\n" +
                "        \"colOffsets\": [0, -35, 35],\n" +
                "        \"rowStep\": 40\n" +
                "      }\n" +
                "    }\n" +
                "  ]\n" +
                "}\n");
            var unifiedCatalog = new PortCatalogService(overrideDir);
            Assert(unifiedCatalog.TryGetPort(950, out PortCatalogEntry uPort) && uPort.Name == "Unified Harbor" && uPort.IsShipyardHub &&
                   Math.Abs(uPort.X - 21000f) < 0.01f && Math.Abs(uPort.Z - (-4500f)) < 0.01f,
                "Unified port-berths.override.json did not load portPos/isShipyardHub");
            IReadOnlyList<VesselSpawnService.PierBerthSpec> uBerths = unifiedCatalog.GetBerthsForPort(950);
            Assert(uBerths.Count == 1 && uBerths[0].BollardA == "u_b1" && uBerths[0].BollardB == "u_b2" &&
                   Math.Abs(uBerths[0].ToBerth().PlayerDockPos.x - 21015f) < 0.01f &&
                   Math.Abs(uBerths[0].ToBerth().PlayerDockPos.z - (-4505f)) < 0.01f,
                "Unified port-berths.override.json did not preserve boatPos/playerPos/firstBollard/secondBollard");
            var uDb = WorldDatabase.CreateDefault("unified-override-db");
            Assert(VesselSpawnService.TryFindSurveyedAnchoragePose(uDb, 950, 18f, out Vector3 uAnchorPos, out _, avoidPos: null, excludeVesselId: Guid.Empty, portCatalog: unifiedCatalog) &&
                   Math.Abs(uAnchorPos.x - 21050f) < 0.01f && Math.Abs(uAnchorPos.z - (-4575f)) < 0.01f,
                "Unified port-berths.override.json anchorage baseDist/colOffsets were not respected");

            // Private sidecar persistence
            Assert(host.Database.Sidecars.ContainsKey("plugin:com.smoke.v4provider:cfg"), "Plugin sidecar missing from WorldDatabase.Sidecars");

            // WorldPausedChangedEvent + Session lock toggle (Stage 5 EmbeddedHost admission control)
            provider.Ctx.Control.SetPaused(true);
            provider.Ctx.Control.SetPaused(false);
            Assert(provider.PauseEvents >= 2, "WorldPausedChangedEvent did not fire on pause toggles");
            host.SetSessionLocked(true);
            Assert(host.IsSessionLocked, "SetSessionLocked(true) did not set IsSessionLocked");
            int countBeforeLockedPeer = host.ConnectedPeerCount;
            host.OnPeerConnected(9991u, "203.0.113.10:55555");
            host.OnPeerConnected(9992u, "127.0.0.1.evil.com:55555");
            host.OnPeerConnected(9993u, "localhost.evil.com:55555");
            Assert(host.ConnectedPeerCount == countBeforeLockedPeer,
                "Locked WorldServerHost must reject remote and prefix-spoofed peers on OnPeerConnected");
            Assert(WorldServerHost.IsLoopbackEndpoint("127.0.0.1:7777") &&
                   WorldServerHost.IsLoopbackEndpoint("[::1]:7777") &&
                   WorldServerHost.IsLoopbackEndpoint("[::ffff:127.0.0.1]:7777") &&
                   WorldServerHost.IsLoopbackEndpoint("inproc:local") &&
                   !WorldServerHost.IsLoopbackEndpoint("127.0.0.1.evil.com:7777") &&
                   !WorldServerHost.IsLoopbackEndpoint("localhost.evil.com:7777"),
                "IsLoopbackEndpoint classification failed");
            VesselSpawnPlan portPlan = host.VesselService.PlanPurchaseSpawn(999, 20, Vector3.zero, Quaternion.identity);
            Assert(portPlan.RealPos != Vector3.zero, "VesselService.PlanPurchaseSpawn did not resolve portIndex when requestedPos is zero");
            host.SetSessionLocked(false);
            Assert(!host.IsSessionLocked, "SetSessionLocked(false) did not clear IsSessionLocked");

            // Scheduler timer + EnqueueMainThread + WorldDayChanged + CheckpointWritten events
            host.Database.TimeOfDay = 23.999f;
            long baseMs = host.ClockMs;
            for (int t = 1; t <= 4; t++)
                host.Tick(baseMs + t * 60L);
            Assert(provider.MainThreadRan, "Scheduler.EnqueueMainThread did not execute on server tick");
            Assert(provider.TimerTicks >= 2, "Scheduler.RunEvery did not fire expected ticks");
            Assert(provider.DayEvents >= 1, "WorldDayChangedEvent did not fire on day rollover");
            host.ExecuteAdminCommand("save");
            Assert(provider.CheckpointEvents >= 1, "CheckpointWrittenEvent did not fire on save");

            // Custom WAL handler commit (tested across crash-reload below)
            host.WalTx.RegisterReplayHandler(customWalHandler);
            host.WalTx.CommitExternalTransaction((WalOpKind)5001, testPid, Guid.NewGuid(), DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Encoding.UTF8.GetBytes("wal-v4-ok"), Array.Empty<byte>(), _ => { });

            // Server thread affinity guard
            bool offThreadRejected = false;
            System.Threading.Tasks.Task.Run(() =>
            {
                try { host.EnvironmentService.SetPaused(true); }
                catch (InvalidOperationException) { offThreadRejected = true; }
            }).GetAwaiter().GetResult();
            Assert(offThreadRejected, "Off-thread mutation must throw InvalidOperationException");

            // Fault circuit breaker via OnModPacket suspends faulting v4 plugin, tears down its command & endpoint, and reports [SUSPENDED] in plugins command
            uint faultEpModId = ModIdHasher.ComputeModId("com.smoke.v4fault.ep");
            Assert(host.PluginHost.HasEndpoint(faultEpModId, out _), "Faulting plugin endpoint was not registered before trip");
            for (int i = 0; i < 52; i++)
                host.PluginHost.DispatchModPacket(faultEpModId, new PeerSessionSnapshot { NetId = 2u, PlayerName = "FaultTester" }, 1, Array.Empty<byte>(), true);
            string afterSuspend = host.ExecuteAdminCommand("v4boom");
            Assert(afterSuspend.StartsWith("Unknown command:", StringComparison.Ordinal),
                "Faulting v4 plugin command was not unregistered after OnModPacket circuit-breaker trip (got: " + afterSuspend + ")");
            Assert(!host.PluginHost.HasEndpoint(faultEpModId, out _),
                "Faulting v4 plugin mod endpoint was not unregistered on TeardownV4Plugin");
            string pluginsReply = host.ExecuteAdminCommand("plugins");
            Assert(pluginsReply.Contains("com.smoke.v4fault") && pluginsReply.Contains("api=v1") && pluginsReply.Contains("[SUSPENDED]"),
                "plugins command must report suspended plugin with api=v1 (got: " + pluginsReply + ")");

            // Verify real migrated SailwindWorldMap.ServerPlugin.dll AND starter template MySailwindPlugin.dll load cleanly in collectible ALCs
            string worldMapDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "ServerPlugins", "WorldMap", "bin", "Release", "net10.0", "SailwindWorldMap.ServerPlugin.dll"));
            string templateDll = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..", "Tools", "ServerPluginTemplate", "bin", "Release", "MySailwindPlugin.dll"));
            int expectedExternal = 0;
            if (File.Exists(worldMapDll))
            {
                File.Copy(worldMapDll, Path.Combine(pluginsDir, "SailwindWorldMap.ServerPlugin.dll"), overwrite: true);
                expectedExternal++;
            }
            if (File.Exists(templateDll))
            {
                File.Copy(templateDll, Path.Combine(pluginsDir, "MySailwindPlugin.dll"), overwrite: true);
                expectedExternal++;
            }
            if (expectedExternal > 0)
            {
                using (var loader = new SailwindCoop.Server.ServerPluginLoader())
                {
                    int loaded = loader.LoadFromConfig(host, serverRoot);
                    Assert(loaded == expectedExternal, "ServerPluginLoader loaded " + loaded + " external v4 plugins, expected " + expectedExternal);
                    if (File.Exists(worldMapDll))
                    {
                        string wmReply = host.ExecuteAdminCommand("worldmap");
                        Assert(wmReply.StartsWith("worldmap:", StringComparison.Ordinal), "Migrated v4 WorldMap command failed: " + wmReply);
                    }
                    if (File.Exists(templateDll))
                    {
                        string tplReply = host.ExecuteAdminCommand("myplugin");
                        Assert(tplReply.StartsWith("Joins since plugin load:", StringComparison.Ordinal), "Starter template command failed: " + tplReply);
                    }
                }
            }

            host.SimulateCrashDispose();
        }

        // Verify custom WAL replay + plugin vessel/item/contract WAL persistence across crash reload
        using (var hostReloaded = new WorldServerHost(worldDir, new NullTransport(), cfg))
        {
            Assert(hostReloaded.Database.Vessels.ContainsKey(spawnedVesselId), "Plugin-spawned vessel lost across WAL replay");
            Assert(hostReloaded.Database.Items.TryGetValue(spawnedItemId, out ItemRecord reloadedItem) &&
                   reloadedItem.Placement == ItemPlacementKind.Tombstone, "Plugin-despawned item state lost across WAL replay");
            Assert(hostReloaded.Database.Contracts.TryGetValue(createdContractId, out ContractRecord reloadedContract) &&
                   reloadedContract.Completed, "Plugin contract completion lost across WAL replay");
        }
        // Verify read-only WalTransactionService blocks commits and replays both Economy & custom WAL handlers cleanly
        using (var scanWal = new WalJournal(worldDir, cfg.WalSegmentRotateBytes))
        {
            var replayDb = WorldDatabase.CreateDefault(cfg.WorldId);
            var replayReceipts = new ReceiptCache(64, 1);
            var replayEcon = new EconomyEngine(replayDb, replayReceipts, false, readOnlyMode: true);
            var replayWalTx = WalTransactionService.CreateStandardReplayRouter(replayDb, null, replayReceipts, replayEcon, modApi: null, readOnlyMode: true);
            var replayHandler = new SmokeCustomWalHandler();
            replayWalTx.RegisterReplayHandler(replayHandler);
            bool readOnlyBlocked = false;
            try
            {
                replayWalTx.CommitExternalTransaction((WalOpKind)5001, Guid.Empty, Guid.NewGuid(), 1L, Array.Empty<byte>(), Array.Empty<byte>(), _ => { });
            }
            catch (InvalidOperationException) { readOnlyBlocked = true; }
            Assert(readOnlyBlocked, "Read-only WalTransactionService must reject CommitExternalTransaction");
            List<WalRecord> allWal = scanWal.OpenAndScan(0UL, out _);
            int firstReplayed = replayWalTx.ReplayAll(allWal);
            int secondReplayed = replayWalTx.ReplayAll(allWal);
            Assert(firstReplayed > 0 && secondReplayed == 0,
                "WalTransactionService.ReplayAll must be idempotent on already-applied OperationIds");
            Assert(replayHandler.ReplayedCount == 1 && replayHandler.LastNote == "wal-v4-ok",
                "Custom IWalRecordHandler replay failed or duplicated (count=" + replayHandler.ReplayedCount + ", note=" + replayHandler.LastNote + ")");
        }
    }

    private static void TestExtractedDomainEngines()
    {
        // 1. MarketPriceModifierRegistry: stacking, fault isolation, owner cleanup, IDisposable
        var mods = new MarketPriceModifierRegistry();
        int faults = 0;
        IDisposable m1 = mods.Register("m1", (p, g, price) => price * 1.5f, ownerKey: "plugin-a");
        mods.Register("m2", (p, g, price) => throw new InvalidOperationException("boom"), ownerKey: "plugin-a", faultHandler: _ => faults++);
        mods.Register("m3", (p, g, price) => price + 10f, ownerKey: "plugin-b");
        float applied = mods.Apply(1, 2, 100f);
        Assert(Math.Abs(applied - 160f) < 0.01f && faults == 1 && mods.Count == 3,
            "MarketPriceModifierRegistry failed stacking/fault isolation: applied=" + applied + ", faults=" + faults);
        m1.Dispose();
        Assert(mods.Count == 2 && Math.Abs(mods.Apply(1, 2, 100f) - 110f) < 0.01f,
            "MarketPriceModifierRegistry Dispose did not unregister m1");
        mods.UnregisterByOwner("plugin-a");
        Assert(mods.Count == 1 && faults == 2,
            "MarketPriceModifierRegistry UnregisterByOwner failed");
        mods.UnregisterByOwner("plugin-b");
        Assert(mods.Count == 0 && Math.Abs(mods.Apply(1, 2, 100f) - 100f) < 0.01f,
            "MarketPriceModifierRegistry should be empty after unregistering all owners");

        // 2. ItemAccessPolicyEngine: Public/Personal/Crew policies, CanUse/CanDeliverCargo/CanSellCargo
        var db = WorldDatabase.CreateDefault("access-test");
        Guid captain = Guid.NewGuid();
        Guid mate = Guid.NewGuid();
        Guid outsider = Guid.NewGuid();
        PlayerRecord pCap = db.GetOrCreatePlayer(captain, "Captain", "");
        PlayerRecord pMate = db.GetOrCreatePlayer(mate, "Mate", "");
        PlayerRecord pOut = db.GetOrCreatePlayer(outsider, "Outsider", "");
        pMate.CrewId = pCap.CrewId;
        db.Crews[pCap.CrewId].MemberPlayerIds.Add(mate);
        db.Crews[pCap.CrewId].SavedMissions.Add(new MissionEntry
        {
            MissionIndex = 3,
            GoodPrefabIndex = 5,
            DestinationPort = 2,
            GoodCount = 4,
            DeliveredGoods = 1,
        });
        var item = new ItemRecord
        {
            ItemId = 42u,
            PrefabIndex = 5,
            Placement = ItemPlacementKind.WorldShore,
            MissionIndex = -1,
        };
        ItemAccessPolicyEngine.SetAccess(item, ItemAccessMode.Personal, captain);
        db.Items[42u] = item;

        Assert(ItemAccessPolicyEngine.CanUse(pCap, item) && !ItemAccessPolicyEngine.CanUse(pMate, item),
            "Personal item must only be usable by owner");
        ItemAccessPolicyEngine.SetAccess(item, ItemAccessMode.Crew, pCap.CrewId);
        Assert(item.OwnerCrewId == pCap.CrewId &&
               item.OwnerPlayerId == Guid.Empty &&
               ItemAccessPolicyEngine.CanUse(pMate, item) &&
               !ItemAccessPolicyEngine.CanUse(pOut, item),
            "Crew item must allow crewmate and deny outsider");

        // Nested personal child inside a Crew crate blocks mate from selling under CrewOwned policy
        var nestedChild = new ItemRecord
        {
            ItemId = 43u,
            PrefabIndex = 9,
            Placement = ItemPlacementKind.Container,
            ParentItemId = 42u,
            MissionIndex = -1,
        };
        ItemAccessPolicyEngine.SetAccess(nestedChild, ItemAccessMode.Personal, captain);
        db.Items[43u] = nestedChild;
        Assert(ItemAccessPolicyEngine.CanSellCargo(db, ItemOwnershipPolicy.CoopProtected, pCap, item) &&
               !ItemAccessPolicyEngine.CanSellCargo(db, ItemOwnershipPolicy.CoopProtected, pMate, item) &&
               ItemAccessPolicyEngine.CanSellCargo(db, ItemOwnershipPolicy.Open, pMate, item),
            "CanSellCargo must recursively check nested container item access");

        item.MissionIndex = 3;
        Assert(ItemAccessPolicyEngine.CanDeliverCargo(db, pMate, item, prefab: 5, port: 2) &&
               !ItemAccessPolicyEngine.CanDeliverCargo(db, pOut, item, prefab: 5, port: 2) &&
               !ItemAccessPolicyEngine.CanDeliverCargo(db, pMate, item, prefab: 5, port: 9) &&
               !ItemAccessPolicyEngine.CanSellCargo(db, ItemOwnershipPolicy.Open, pCap, item),
            "Mission cargo must validate crew access, prefab/port match, and never be sellable");

        // 3. WalFactsCodec: EncodeFacts, ReadCheckedCount, SaturatingAdd, SanitizePlayerName/VesselName
        byte[] encoded = WalFactsCodec.EncodeFacts(bw => { bw.Write((byte)7); bw.Write(12345); });
        Assert(encoded.Length == 5 && encoded[0] == 7, "WalFactsCodec.EncodeFacts mismatch");
        Assert(WalFactsCodec.SaturatingAdd(int.MaxValue - 10, 50) == int.MaxValue &&
               WalFactsCodec.SaturatingAdd(int.MinValue + 10, -50) == int.MinValue,
            "WalFactsCodec.SaturatingAdd saturation failed");
        Assert(WalFactsCodec.SanitizePlayerName("  Cap\tA  ") == "CapA" &&
               WalFactsCodec.SanitizePlayerName("   ") == "",
            "WalFactsCodec.SanitizePlayerName failed");
        Assert(WalFactsCodec.SanitizeVesselName("  Sea\r\nWolf  ") == "SeaWolf",
            "WalFactsCodec.SanitizeVesselName failed");

        // 4. EconomyEngine.ApplyWalletDeltaExplicit allowDebt + WAL replay round-trip
        var debtDb = WorldDatabase.CreateDefault("debt-test");
        Guid debtPlayer = Guid.NewGuid();
        PlayerRecord dp = debtDb.GetOrCreatePlayer(debtPlayer, "DebtTester", "");
        dp.Currencies[0] = 100;
        var debtReceipts = new ReceiptCache(32, 1);
        var debtWalDir = Path.Combine(Path.GetTempPath(), "sailwind-debt-wal-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(debtWalDir);
        try
        {
            using (var debtWal = new WalJournal(debtWalDir, 1024 * 1024))
            {
                debtWal.OpenAndScan(0UL, out _);
                var debtEcon = new EconomyEngine(debtDb, debtWal, debtReceipts);
                OperationReceiptMsg noDebt = debtEcon.ApplyWalletDeltaExplicit(debtPlayer, Guid.NewGuid(), 0, -250, deltaWasShared: false, nowUtcMs: 1000L, allowDebt: false);
                Assert(noDebt.Status == (byte)OperationReceiptStatus.Rejected && dp.Currencies[0] == 100,
                    "allowDebt=false must reject negative balance");
                OperationReceiptMsg withDebt = debtEcon.ApplyWalletDeltaExplicit(debtPlayer, Guid.NewGuid(), 0, -250, deltaWasShared: false, nowUtcMs: 1001L, allowDebt: true);
                Assert(withDebt.Status == (byte)OperationReceiptStatus.Applied && dp.Currencies[0] == -150,
                    "allowDebt=true must permit negative balance, got " + dp.Currencies[0]);
            }
            using (var replayWal = new WalJournal(debtWalDir, 1024 * 1024))
            {
                List<WalRecord> recs = replayWal.OpenAndScan(0UL, out _);
                var replayDb = WorldDatabase.CreateDefault("debt-test");
                PlayerRecord rp = replayDb.GetOrCreatePlayer(debtPlayer, "DebtTester", "");
                rp.Currencies[0] = 100;
                var replayEcon = new EconomyEngine(replayDb, new ReceiptCache(32, 1), false, readOnlyMode: true);
                for (int i = 0; i < recs.Count; i++) replayEcon.ApplyWalReplay(recs[i]);
                Assert(rp.Currencies[0] == -150,
                    "WAL replay of allowDebt=true WalletDelta must preserve negative balance, got " + rp.Currencies[0]);
            }
        }
        finally
        {
            try { Directory.Delete(debtWalDir, true); } catch { }
        }
    }
}
