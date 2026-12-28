using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    // Match the catalog-only starter fixture in Program.WorldContent.cs.
    private const string HeraldStarterCatalog = @"{""schema"":3,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
        ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""418e40f0"",""prefabFingerprint"":""418c2b69"",
        ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,
        ""category"":""tools"",""starterBelt"":true}],""offers"":[]}]}";
    private static void TestResetPlayerReissuesStarterScrolls(string tempRoot)
    {
        const string guid = "com.pander33.sailwind.heraldchat.content", key = "herald-scroll";
        const int prefab = 24640;
        string folder = Path.Combine(tempRoot, "reset-player-scrolls");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, WorldContentCatalog.FileName);
        File.WriteAllText(file, HeraldStarterCatalog);
        var catalog = WorldContentCatalog.Read(file, ItemCatalogService.Default);
        var registrations = catalog.Mods.Values.Select(mod => mod.Registration).ToArray();
        var target = IdentityCrypto.GenerateIdentity();
        var other = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig { WorldId = "reset-player-scrolls", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        string retiredTargetKey = WorldContentStarterBeltLedger.Key(0x12345678u, "retired-scroll", target.PlayerId);
        string retiredOtherKey = WorldContentStarterBeltLedger.Key(0x12345678u, "retired-scroll", other.PlayerId);
        string[] Markers(Guid player) => new[]
        {
            CoopGuideScrollPolicy.SidecarKey(player),
            WorldContentStarterBeltLedger.Key(ModIdHasher.ComputeModId(guid), key, player)
        };
        uint[] Scrolls(WorldServerHost host, Guid player)
        {
            var belt = host.Database.Players[player].BeltItemIds.Where(id => id != 0).Select(id => host.Database.Items[id]).ToArray();
            uint guide = belt.Single(it => CoopGuideScrollPolicy.IsGuide(it.PrefabIndex, it.Amount)).ItemId;
            uint herald = belt.Single(it => it.PrefabIndex == prefab).ItemId;
            string[] markers = Markers(player);
            Assert(BitConverter.ToUInt32(host.Database.Sidecars[markers[0]], 0) == guide &&
                BitConverter.ToUInt32(host.Database.Sidecars[markers[1]], 0) == herald, "scroll receipts name the issued items");
            return new[] { guide, herald };
        }
        void Join(WorldServerHost host, ModApiSmokeTransport transport, uint session, ClientIdentity who, string name)
        {
            AuthenticateModClient(host, transport, session, who, name, registrations, out bool rejected,
                extraMode: HelloExtMsg.ModeFlagWorldContent);
            Assert(!rejected, name + " joins");
        }

        uint[] reissued, kept;
        var link = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, link, config))
        {
            host.Database.IsNewWorld = false;
            Assert(host.WriteEmbeddedCheckpoint() != null, "scroll reset baseline");
            Join(host, link, 91, target, "Target");
            Join(host, link, 92, other, "Other");
            uint[] first = Scrolls(host, target.PlayerId);
            kept = Scrolls(host, other.PlayerId);
            host.Database.Sidecars[retiredTargetKey] = BitConverter.GetBytes(0u);
            host.Database.Sidecars[retiredOtherKey] = BitConverter.GetBytes(0u);

            string reply = host.ExecuteAdminCommand("reset-player " + target.PlayerId.ToString("N"));
            Assert(!host.Database.Players.ContainsKey(target.PlayerId) && first.All(id => !host.Database.Items.ContainsKey(id)),
                "reset removes the character and its scrolls: " + reply);
            Assert(Markers(target.PlayerId).All(m => !host.Database.Sidecars.ContainsKey(m)) &&
                !host.Database.Sidecars.ContainsKey(retiredTargetKey),
                "reset clears current and retired one-time scroll receipts");
            Assert(Scrolls(host, other.PlayerId).SequenceEqual(kept) &&
                host.Database.Sidecars.ContainsKey(retiredOtherKey),
                "reset leaves another player's scrolls and receipts alone");

            Join(host, link, 93, target, "Target");
            reissued = Scrolls(host, target.PlayerId);
            Assert(!reissued.Intersect(first).Any(), "the new character gets new scrolls");
            host.SimulateCrashDispose();
        }
        for (int pass = 0; pass < 2; pass++) // WAL replay, then the checkpoint written from it.
            using (var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
            {
                Assert(Scrolls(host, target.PlayerId).SequenceEqual(reissued) && Scrolls(host, other.PlayerId).SequenceEqual(kept),
                    "restart restores the reissued scrolls, pass " + pass);
                Assert(host.Economy.GrantCoopGuideBelt(target.PlayerId, 100) == null, "the new character's Guide is still one-time");
                Assert(!host.Economy.CanGrantWorldContentStarterBelt(target.PlayerId, catalog, _ => true),
                    "the new character's Herald scroll is still one-time");
                Assert(host.WriteEmbeddedCheckpoint() != null, "scroll reset checkpoint");
            }
    }

    private static void TestPlayerResetAndPurgeCleanupParity(string tempRoot)
    {
        const string guid = "com.pander33.sailwind.heraldchat.content", key = "herald-scroll";
        const int prefab = 24640;
        string folder = Path.Combine(tempRoot, "reset-purge-parity");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, WorldContentCatalog.FileName);
        File.WriteAllText(file, HeraldStarterCatalog);
        var catalog = WorldContentCatalog.Read(file, ItemCatalogService.Default);
        var registrations = catalog.Mods.Values.Select(mod => mod.Registration).ToArray();
        var target = IdentityCrypto.GenerateIdentity();
        var other = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig
        {
            WorldId = "reset-purge-parity",
            Port = 0,
            UseRealStarterWorld = false,
            ShareMods = false,
        };

        RentalLease BuildLease(Guid payer, Guid crew, Guid vessel, ushort boat, RentalChange change) => new RentalLease
        {
            Payer = payer,
            Crew = crew,
            Vessel = vessel,
            Boat = boat,
            Revision = change == RentalChange.Return ? 2u : 1u,
            Day = 1,
            Charges = 0,
            Change = change,
            Terms = new RentalTariff124
            {
                Scene = 20, Port = 0, Berth = 0, Currency = 0, Price = 16000,
                Deposit = 3200, Daily = 800, FxDay = 1, GoldRate = 1, HomeRate = 1,
                EconomyDigest = CargoPriceGridProvider.ReleasedEoDigest,
                GameDigest = CargoPriceGridProvider.GameAssemblyDigest,
                SettingsDigest = new string('c', 64),
            },
        };

        byte[] EncodeCreditRows(params (uint ItemId, Guid Owner)[] rows)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            foreach (var r in rows)
            {
                bw.Write(r.ItemId);
                bw.Write(r.Owner.ToByteArray());
                bw.Write(0);
                bw.Write(500);
                bw.Write(50);
                bw.Write((byte)0);
            }
            return ms.ToArray();
        }

        // 1. AdminPlayerPurge clears scroll receipts, freight:v1, cargo.v1.credit, and blocks active RentalLease.
        Guid purgeCloneId = Guid.NewGuid();
        Guid purgeCrewId = Guid.Empty;
        uint purgeCreditCrate = 0u, otherCreditCrate = 0u;
        uint[] beforePurgeScrolls;
        var link1 = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, link1, config))
        {
            host.Database.IsNewWorld = false;
            Assert(host.WriteEmbeddedCheckpoint() != null, "parity baseline");
            AuthenticateModClient(host, link1, 101, target, "Target", registrations, out bool r1, extraMode: HelloExtMsg.ModeFlagWorldContent);
            AuthenticateModClient(host, link1, 102, other, "Other", registrations, out bool r2, extraMode: HelloExtMsg.ModeFlagWorldContent);
            Assert(!r1 && !r2, "both join");

            var belt = host.Database.Players[target.PlayerId].BeltItemIds.Where(id => id != 0).Select(id => host.Database.Items[id]).ToArray();
            beforePurgeScrolls = new[]
            {
                belt.Single(it => CoopGuideScrollPolicy.IsGuide(it.PrefabIndex, it.Amount)).ItemId,
                belt.Single(it => it.PrefabIndex == prefab).ItemId,
            };

            purgeCrewId = host.Database.Players[target.PlayerId].CrewId;
            ushort cloneBoat = host.Database.AllocateClonedBoatIndex();
            var cloneVr = new VesselRecord
            {
                VesselId = purgeCloneId,
                BoatIndex = cloneBoat,
                PrefabIndex = 20,
                OwnerCrewId = purgeCrewId,
                OriginalOwnerPlayerId = target.PlayerId,
                SimState = VesselSimState.Parked,
            };
            host.Database.Vessels[purgeCloneId] = cloneVr;
            host.Database.VesselByBoatIndex[cloneBoat] = purgeCloneId;
            host.Database.Crews[purgeCrewId].OwnedVesselIds.Add(purgeCloneId);

            // Seed freight:v1 sidecar for disbanded crew and cargo.v1.credit rows for target & other.
            host.Database.Sidecars["freight:v1:" + purgeCrewId.ToString("N") + ":0"] = new byte[] { 1, 2, 3 };
            purgeCreditCrate = host.Database.AllocateItemId();
            otherCreditCrate = host.Database.AllocateItemId();
            host.Database.Items[purgeCreditCrate] = new ItemRecord
            {
                ItemId = purgeCreditCrate, PrefabIndex = 200, OwnerPlayerId = target.PlayerId,
                AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.VesselDeck, VesselId = purgeCloneId,
            };
            host.Database.Items[otherCreditCrate] = new ItemRecord
            {
                ItemId = otherCreditCrate, PrefabIndex = 200, OwnerPlayerId = other.PlayerId,
                AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.WorldShore,
            };
            host.Database.Sidecars["cargo.v1.credit"] = EncodeCreditRows((purgeCreditCrate, target.PlayerId), (otherCreditCrate, other.PlayerId));

            // Seed an active RentalLease -> must block both live reset-player AND offline AdminPlayerPurge!
            var activeLease = BuildLease(target.PlayerId, purgeCrewId, purgeCloneId, cloneBoat, RentalChange.Rent);
            host.Database.Sidecars[activeLease.Key] = activeLease.Encode();

            Assert(!host.Economy.ResetPlayer(target.PlayerId, 1000, out _, out string rentalErr) &&
                rentalErr.IndexOf("rented vessel", StringComparison.OrdinalIgnoreCase) >= 0,
                "Economy.ResetPlayer must refuse active RentalLease: " + rentalErr);
            string liveBlocked = host.ExecuteAdminCommand("reset-player " + target.PlayerId.ToString("N"));
            Assert(liveBlocked.IndexOf("rented vessel", StringComparison.OrdinalIgnoreCase) >= 0 &&
                host.Database.Players.ContainsKey(target.PlayerId),
                "reset-player must refuse active RentalLease before disconnecting/deleting: " + liveBlocked);

            // VesselAdmin must also block trashing/transferring an active leased vessel.
            var vesselTrashBlocked = host.RunPanelRpc(new Dictionary<string, object>
            {
                ["entity"] = "vessel", ["mode"] = "preview", ["action"] = "trash", ["id"] = purgeCloneId.ToString("N"),
            });
            Assert(((string[])vesselTrashBlocked["blocked"]).Contains("activeRental"),
                "VesselAdmin trash preview must block on activeRental");

            // Disconnect both so offline purge preview can inspect cleanly.
            host.OnPeerDisconnected(101, "test");
            host.OnPeerDisconnected(102, "test");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint with active lease");
        }

        // Offline AdminPlayerPurge preview must report activeRental while lease is active.
        var blockedPreview = WorldServerHost.OfflineVesselAdmin(folder, config, new Dictionary<string, object>
        {
            ["entity"] = "player", ["mode"] = "preview", ["action"] = "purge", ["id"] = target.PlayerId.ToString("N"),
        });
        Assert(((string[])blockedPreview["blocked"]).Contains("activeRental"),
            "AdminPlayerPurge preview must block on activeRental");

        // Mark lease returned, checkpoint, then apply AdminPlayerPurge.
        using (var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            var vr = host.Database.Vessels[purgeCloneId];
            var returnedLease = BuildLease(target.PlayerId, purgeCrewId, purgeCloneId, vr.BoatIndex, RentalChange.Return);
            host.Database.Sidecars[returnedLease.Key] = returnedLease.Encode();
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint with returned lease");
        }

        var purgePreview = WorldServerHost.OfflineVesselAdmin(folder, config, new Dictionary<string, object>
        {
            ["entity"] = "player", ["mode"] = "preview", ["action"] = "purge", ["id"] = target.PlayerId.ToString("N"),
        });
        Assert(((string[])purgePreview["blocked"]).Length == 0, "AdminPlayerPurge unblocked after rental return");
        var purgeApply = WorldServerHost.OfflineVesselAdmin(folder, config, new Dictionary<string, object>
        {
            ["entity"] = "player", ["mode"] = "apply", ["action"] = "purge", ["id"] = target.PlayerId.ToString("N"),
            ["operationId"] = Guid.NewGuid().ToString("N"),
            ["fingerprint"] = (string)purgePreview["fingerprint"],
            ["confirm"] = "PURGE",
            ["backupId"] = "pre-purge-parity.zip",
        });
        Assert(SimpleJson.GetBool(purgeApply, "applied", false), "AdminPlayerPurge applied");

        // Verify purge cleaned scroll receipts, freight:v1, cargo.v1.credit (leaving other's row), and reissues scrolls on rejoin!
        uint cloneItem = 0u;
        var link2 = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, link2, config))
        {
            string guideKey = CoopGuideScrollPolicy.SidecarKey(target.PlayerId);
            string heraldKey = WorldContentStarterBeltLedger.Key(ModIdHasher.ComputeModId(guid), key, target.PlayerId);
            Assert(!host.Database.Sidecars.ContainsKey(guideKey) && !host.Database.Sidecars.ContainsKey(heraldKey),
                "AdminPlayerPurge must clear starter scroll receipts");
            Assert(host.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(other.PlayerId)),
                "AdminPlayerPurge must keep other player's scroll receipts");
            Assert(!host.Database.Sidecars.ContainsKey("freight:v1:" + purgeCrewId.ToString("N") + ":0"),
                "AdminPlayerPurge must clear disbanded crew freight:v1 sidecars");
            Assert(!host.Economy.IsCargoCreditCollateral(purgeCreditCrate) &&
                host.Economy.IsCargoCreditCollateral(otherCreditCrate),
                "AdminPlayerPurge must clear target's cargo credit rows while keeping other player's");

            AuthenticateModClient(host, link2, 103, target, "TargetReborn", registrations, out bool r3, extraMode: HelloExtMsg.ModeFlagWorldContent);
            AuthenticateModClient(host, link2, 104, other, "OtherOnline", registrations, out bool r4, extraMode: HelloExtMsg.ModeFlagWorldContent);
            Assert(!r3 && !r4, "purged player and online observer join");
            var newBelt = host.Database.Players[target.PlayerId].BeltItemIds.Where(id => id != 0).Select(id => host.Database.Items[id]).ToArray();
            uint newGuide = newBelt.Single(it => CoopGuideScrollPolicy.IsGuide(it.PrefabIndex, it.Amount)).ItemId;
            uint newHerald = newBelt.Single(it => it.PrefabIndex == prefab).ItemId;
            Assert(!beforePurgeScrolls.Contains(newGuide) && !beforePurgeScrolls.Contains(newHerald),
                "rejoined player after AdminPlayerPurge gets fresh Co-op Guide and Herald scroll");

            // 2. Now test live reset-player parity: PendingJoinRequests, PrivateControls, surviving Personal items,
            //    freight:v1, cargo.v1.credit, ModCompat pruning + crash durability, live broadcasts, and non-kick refusal.
            Guid targetCrew2 = host.Database.Players[target.PlayerId].CrewId;
            Guid otherCrew = host.Database.Players[other.PlayerId].CrewId;
            host.Database.Crews[otherCrew].PendingJoinRequests.Add(target.PlayerId);

            ushort cloneBoat2 = host.Database.AllocateClonedBoatIndex();
            Guid cloneId2 = Guid.NewGuid();
            var cloneVr2 = new VesselRecord
            {
                VesselId = cloneId2, BoatIndex = cloneBoat2, PrefabIndex = 20,
                OwnerCrewId = targetCrew2, OriginalOwnerPlayerId = target.PlayerId,
                PrivateControls = true, SimState = VesselSimState.Parked,
                RealPos = new UnityEngine.Vector3(50000f, 0f, 50000f),
            };
            host.Database.Vessels[cloneId2] = cloneVr2;
            host.Database.VesselByBoatIndex[cloneBoat2] = cloneId2;
            host.Database.Crews[targetCrew2].OwnedVesselIds.Add(cloneId2);

            // A transferred boat belongs to the new crew even if the historical buyer is reset.
            var sceneBoat = host.Database.Vessels.Values.First(v => v.OwnerCrewId == Guid.Empty && !v.IsDynamicClone);
            sceneBoat.OwnerCrewId = otherCrew;
            host.Database.Crews[otherCrew].OwnedVesselIds.Add(sceneBoat.VesselId);
            sceneBoat.OriginalOwnerPlayerId = target.PlayerId;
            sceneBoat.PrivateControls = true;

            // Surviving Personal item on shore -> must become Public / OwnerPlayerId=Empty and broadcast PublishOwnership!
            uint shorePersonal = host.Database.AllocateItemId();
            host.Database.Items[shorePersonal] = new ItemRecord
            {
                ItemId = shorePersonal, PrefabIndex = 55, OwnerPlayerId = target.PlayerId,
                AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.WorldShore,
            };

            // Item on cloneBoat2 with cargo credit + ModCompat alarm clock!
            cloneItem = host.Database.AllocateItemId();
            host.Database.Items[cloneItem] = new ItemRecord
            {
                ItemId = cloneItem, PrefabIndex = 56, OwnerPlayerId = target.PlayerId,
                AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.VesselDeck, VesselId = cloneId2,
            };
            host.Database.Sidecars["freight:v1:" + targetCrew2.ToString("N") + ":1"] = new byte[] { 9, 8 };
            host.Database.Sidecars["cargo.v1.credit"] = EncodeCreditRows((cloneItem, target.PlayerId), (otherCreditCrate, other.PlayerId));

            // 2a. Attach a native lamp fixture on cloneId2 -> live ExecuteAdminCommand("reset-player ...") MUST refuse
            //     WITHOUT disconnecting online target!
            host.Database.Items[cloneItem].ParentItemId = shorePersonal;
            host.Database.Items[cloneItem].NativeSocket = NativeSocketKind.VanillaLamp;
            host.Database.NativeLampSocketOwnership.Restore(host.Database.Items.Values);
            int playingBeforeRefusal = host.PlayingCount;
            string fixtureBlocked = host.ExecuteAdminCommand("reset-player " + target.PlayerId.ToString("N"));
            Assert(fixtureBlocked.IndexOf("fixture", StringComparison.OrdinalIgnoreCase) >= 0 &&
                host.Database.Players.ContainsKey(target.PlayerId) &&
                host.PlayingCount == playingBeforeRefusal,
                "live reset-player must refuse native fixture BEFORE kicking online target: " + fixtureBlocked);

            // Clear fixture so reset-player can proceed.
            host.Database.Items[cloneItem].ParentItemId = 0u;
            host.Database.Items[cloneItem].NativeSocket = NativeSocketKind.None;
            host.Database.NativeLampSocketOwnership.Restore(host.Database.Items.Values);

            // Seed ModCompat alarm clock on cloneItem AND write checkpoint BEFORE reset so crash+WAL replay tests ModCompat durability!
            var senderCtx = new ModCompatSenderContext
            {
                NetId = 2, SessionId = 103, PlayerId = target.PlayerId, IsPlaying = true,
                IsBubbleLeader = true,
                ModFeatures = ModFeatures.AlarmClock,
            };
            var clockMsg = new AlarmClockStateMsg
            {
                Action = AlarmClockAction.Setting, InstanceId = (int)cloneItem, PrefabIndex = 56,
                Minute = 15, Enabled = true, NextDue = 10.0, Cycle = 1u,
            };
            var clockWriter = new NetDataWriter();
            clockMsg.Serialize(clockWriter);
            host.ModCompat.HandleModMessage(clockMsg.Type, clockWriter.CopyData(), senderCtx, link2, Array.Empty<ModCompatSenderContext>());
            Assert(host.Database.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarAlarmClock), "alarm clock seeded");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint with alarm clock before live reset");

            link2.Sent.Clear();
            string resetReply = host.ExecuteAdminCommand("reset-player " + target.PlayerId.ToString("N"));
            Assert(!host.Database.Players.ContainsKey(target.PlayerId), "live reset-player succeeded: " + resetReply);
            Assert(!host.Database.Crews[otherCrew].PendingJoinRequests.Contains(target.PlayerId),
                "reset-player must clear PendingJoinRequests");
            Assert(host.Database.Vessels.ContainsKey(sceneBoat.VesselId) && !sceneBoat.PrivateControls && sceneBoat.OriginalOwnerPlayerId == Guid.Empty,
                "reset-player must clear PrivateControls on surviving vessel");
            Assert(host.Database.Items[shorePersonal].OwnerPlayerId == Guid.Empty &&
                host.Database.Items[shorePersonal].AccessMode == ItemAccessMode.Public,
                "reset-player must clear dangling Personal owner on surviving items");
            Assert(!host.Database.Sidecars.ContainsKey("freight:v1:" + targetCrew2.ToString("N") + ":1"),
                "reset-player must remove disbanded crew freight:v1 sidecars");
            Assert(!host.Economy.IsCargoCreditCollateral(cloneItem) &&
                host.Economy.IsCargoCreditCollateral(otherCreditCrate),
                "reset-player must purge target cargo credit while keeping other player's");

            // Online observer (session 104) must receive PublishOwnership for shorePersonal AND updated CargoCreditView!
            Assert(link2.Sent.Any(p => p.SessionId == 104u && p.Msg is ItemOwnershipMsg own &&
                own.ItemId == shorePersonal && own.Owner == Guid.Empty && own.Mode == (byte)ItemAccessMode.Public),
                "live reset-player must broadcast PublishOwnership for surviving items cleared to Public");
            Assert(link2.Sent.Any(p => p.SessionId == 104u && p.Msg is FinancedCargoMsg fc &&
                fc.Enabled && fc.InstanceIds != null && !fc.InstanceIds.Contains((int)cloneItem) &&
                fc.InstanceIds.Contains((int)otherCreditCrate)),
                "live reset-player must broadcast updated CargoCreditView when cargo.v1.credit changes");

            // Check that alarm clock sidecar was pruned live.
            var prunedBaseline = host.ModCompat.BuildBaselineMessages(ModFeatures.AlarmClock);
            Assert(!prunedBaseline.Select(item => item.Message).OfType<AlarmClockStateMsg>().Any(m => m.InstanceId == (int)cloneItem),
                "reset-player must prune ModCompat entity state for deleted items");

            // Simulate crash WITHOUT checkpoint after live reset-player!
            host.SimulateCrashDispose();
        }

        // Verify WAL replay preserves ResetPlayer sidecar cleanups (freight, credit for cloneItem, PendingJoinRequests, ModCompat alarm clock)!
        using (var replayed = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            Assert(!replayed.Database.Players.ContainsKey(target.PlayerId), "WAL replay keeps player reset");
            Assert(!replayed.Economy.IsCargoCreditCollateral(cloneItem) &&
                replayed.Economy.IsCargoCreditCollateral(otherCreditCrate),
                "WAL replay preserves live reset-player cargo credit cleanup for cloneItem");
            Assert(!replayed.Database.Sidecars.Keys.Any(k => k.StartsWith("freight:v1:", StringComparison.Ordinal)),
                "WAL replay preserves freight:v1 cleanup");
            Assert(replayed.Database.Crews.Values.All(c => !c.PendingJoinRequests.Contains(target.PlayerId)),
                "WAL replay preserves PendingJoinRequests cleanup");
            var replayedClockBaseline = replayed.ModCompat.BuildBaselineMessages(ModFeatures.AlarmClock);
            Assert(!replayedClockBaseline.Select(item => item.Message).OfType<AlarmClockStateMsg>().Any(m => m.InstanceId == (int)cloneItem),
                "WAL replay must preserve ModCompat pruned state after crash without checkpoint");

            // 2b. Verify AdminItemDelete also purges cargo.v1.credit (for otherCreditCrate)!
            replayed.Economy.CommitAdminItemDelete(Guid.NewGuid().ToString("N"), "credit-del", 3000, "AdminDeleted", new[] { otherCreditCrate });
            Assert(!replayed.Economy.IsCargoCreditCollateral(otherCreditCrate),
                "AdminItemDelete must purge cargo.v1.credit row for tombstoned collateral crate");
            replayed.SimulateCrashDispose();
        }

        // 3. Verify ModCompat.PruneDeletedEntities cleans owner-bound loans (with live LoanView broadcast),
        //    clothesline (with live broadcast), item details, and _hammockSave (HammockSaveLedger).
        var loanDb = new WorldDatabase { WorldId = "loan-prune", IsNewWorld = true };
        var loanCfg = new ServerConfig { WorldId = "loan-prune", OwnerBoundFinancedCargo = true };
        var loanCompat = new ServerModCompatCoordinator(loanDb, loanCfg);
        loanCompat.SetPrimaryEconomyLeader(2u);
        var loanOwner = Guid.NewGuid();
        var otherLoanOwner = Guid.NewGuid();
        var loanPeer1 = new ModCompatSenderContext
        {
            NetId = 2u, SessionId = 1u, PlayerId = loanOwner, IsPlaying = true, IsBubbleLeader = true,
            BubbleId = 7u,
            ModFeatures = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.DedicatedFinancedCargo124 | ModFeatures.Clothesline,
        };
        var loanPeer2 = new ModCompatSenderContext
        {
            NetId = 3u, SessionId = 2u, PlayerId = otherLoanOwner, IsPlaying = true, IsBubbleLeader = true,
            BubbleId = 7u,
            ModFeatures = ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.DedicatedFinancedCargo124 | ModFeatures.Clothesline,
        };
        void SendLoan(ModCompatSenderContext peer, ulong rev, int itemId)
        {
            var m = new FinancedCargoMsg
            {
                Enabled = true, WorldEpoch = loanDb.WorldEpoch, Revision = rev,
                InstanceIds = Array.Empty<int>(),
                Owned = new[] { new CargoLoanTerms { Id = itemId, Principal = 48, Interest = 12, Region = 1, Port = 3, Reservation = 9.5, Gold = true } },
                Closed = Array.Empty<CargoLoanTerms>(),
            };
            var w = new NetDataWriter();
            m.Serialize(w);
            Assert(loanCompat.HandleModMessage(m.Type, w.CopyData(), peer, null, Array.Empty<ModCompatSenderContext>()), "loan open");
        }
        SendLoan(loanPeer1, 1ul, 501);
        loanCompat.SetPrimaryEconomyLeader(loanPeer2.NetId);
        SendLoan(loanPeer2, 2ul, 502);
        Assert(loanCompat.IsLoanLocked(501u) && loanCompat.IsLoanLocked(502u), "both loans locked");

        // Seed clothesline, item details (oven door), and modern hammock save (_hammockSave).
        loanDb.Items[601u] = new ItemRecord { ItemId = 601u, PrefabIndex = 70, Placement = ItemPlacementKind.VesselDeck };
        loanDb.Items[602u] = new ItemRecord { ItemId = 602u, PrefabIndex = 71, Placement = ItemPlacementKind.VesselDeck };
        Assert(HammockSaveLedger.TryReserve(loanDb), "reserve hammock ledger");
        loanCompat.RecordCompatItemDetails(601u, new ItemDetails { Hammock = "hang-data", OvenDoor = 1 });
        loanCompat.RecordCompatItemDetails(602u, new ItemDetails { Hammock = "keep-data", OvenDoor = 2 });
        var clMsg = new ClotheslineStateMsg
        {
            Lines = new[]
            {
                new ClotheslineStateMsg.Line
                {
                    HookA = 601, HookB = 610,
                    Items = new[] { new ClotheslineStateMsg.Hung { Item = 611, Along = 0.5f } },
                },
                new ClotheslineStateMsg.Line
                {
                    HookA = 620, HookB = 621,
                    Items = new[] { new ClotheslineStateMsg.Hung { Item = 601, Along = 0.25f }, new ClotheslineStateMsg.Hung { Item = 602, Along = 0.75f } },
                },
            },
        };
        var clW = new NetDataWriter();
        clMsg.Serialize(clW);
        Assert(loanCompat.HandleModMessage(clMsg.Type, clW.CopyData(), loanPeer2, null, new[] { loanPeer2 }), "clothesline seeded");

        // Prune item 601 + loanOwner -> verify live LoanView & ClotheslineStateMsg broadcasts, and item details + hammock ledger cleanup!
        var pruneTx = new CapturingTransport();
        int prunedCount = loanCompat.PruneDeletedEntities(0, new[] { 601u }, Guid.Empty, loanOwner, pruneTx, new[] { loanPeer2 });
        Assert(prunedCount >= 5, "expected loan + 2 clothesline edits + item details + hammock pruned, got " + prunedCount);
        Assert(!loanCompat.IsLoanLocked(501u) && loanCompat.IsLoanLocked(502u), "other player's loan untouched");
        Assert(pruneTx.Sent.Any(p => p.SessionId == loanPeer2.SessionId && p.Msg is FinancedCargoMsg lm &&
            lm.InstanceIds.SequenceEqual(new[] { 502 })), "live LoanView broadcast after loan prune");
        Assert(pruneTx.Sent.Any(p => p.SessionId == loanPeer2.SessionId && p.Msg is ClotheslineStateMsg cm &&
            cm.Lines.Length == 1 && cm.Lines[0].HookA == 620 && cm.Lines[0].Items.Length == 1 && cm.Lines[0].Items[0].Item == 602),
            "live ClotheslineStateMsg broadcast after clothesline prune");
        Assert(!loanCompat.TryGetCompatItemDetails(601u, out _, out _) &&
            loanCompat.TryGetCompatItemDetails(602u, out string keptHammock, out byte keptOven) &&
            keptHammock == "keep-data" && keptOven == 2,
            "item details and _hammockSave pruned for deleted item 601 while preserving 602");
        Assert(!HammockSaveLedger.Read(loanDb).ContainsKey(601u) && HammockSaveLedger.Read(loanDb).ContainsKey(602u),
            "persisted HammockSaveLedger sidecar updated");
    }
}
