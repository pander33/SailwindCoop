using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void RunLegacyCharacterImportTests(string root)
    {
        RunLegacyCompatibilityMigration(root);
        Test("HostThisGame T21: exact character, belt items, debt, empty belt and unknown prefab", () => TestLegacyImportExactFieldsAndBelt(root));
        Test("HostThisGame T21: personal and shared host money modes", () => TestLegacyImportPersonalAndSharedMoney(root));
        Test("HostThisGame T21: duplicate request, Start new then another world, and two worlds isolation", () => TestLegacyImportDuplicateStartNewAndTwoWorlds(root));
        Test("HostThisGame T21: crash before and after WAL record and WAL replay equality", () => TestLegacyImportCrashBeforeAndAfterWal(root));
        Test("HostThisGame T21: Dedicated config defaults, AllowOldCharacters=false, and owner of own save gets no offer", () => TestLegacyImportEligibilityAndConfig(root));
        Test("HostThisGame T21: five belt items leave no room for Co-op Guide, four do", () => TestLegacyImportBeltOrderWithCoopGuide(root));
        Test("HostThisGame T21: items-catalog.override.json prefabs appear in SpawnOptionsMsg.ExtraKnownPrefabs and import cleanly", () => TestLegacyImportItemCatalogOverrideSync(root));
        Test("HostThisGame T21: large verified catalog restores vanilla and high-ID old belts", () => TestLargeVerifiedOldBelt(root));
        Test("HostThisGame T21: sidecar limit, embedded origin match, subop 59 WAL item checks, and SingleCrew treasury/currency", () => TestLegacyImportEdgeCasesAndSingleCrew(root));
    }

    private static LegacyCharacterImportDto SampleLegacyPayload(byte seed = 1, bool withDebt = false, bool emptyBelt = false, bool withUnknownPrefab = false)
    {
        var digest = new byte[32];
        for (int i = 0; i < 32; i++) digest[i] = (byte)(seed + i);
        var items = new List<LegacyBeltItemDto>();
        if (!emptyBelt)
        {
            items.Add(new LegacyBeltItemDto
            {
                Slot = 0, PrefabIndex = 80, Health = 0.85f, Amount = 1f, IsSold = true, IsNailed = false, DaysInStorage = 2,
                ExtraValues = new[] { 1.5f, 0f, 3.25f, 0f, 9f },
            });
            items.Add(new LegacyBeltItemDto
            {
                Slot = 3, PrefabIndex = 160, Health = 1f, Amount = 4f, IsSold = true, IsNailed = true, DaysInStorage = 5,
                ExtraValues = new[] { 0f, -2f, 0f, 7f, 0.5f },
            });
            if (withUnknownPrefab)
            {
                items.Add(new LegacyBeltItemDto
                {
                    Slot = 2, PrefabIndex = 98765, Health = 1f, Amount = 1f, IsSold = true, IsNailed = false, DaysInStorage = 0,
                    ExtraValues = new float[5],
                });
            }
        }
        return new LegacyCharacterImportDto
        {
            ProfileDigest = digest,
            Currencies = withDebt ? new[] { -450, 1200, -75, 42 } : new[] { 1500, 320, 880, 15 },
            CurrentCurrency = 2,
            Reputation = new[] { 1200, -50, 450, 90 },
            Food = 73.5f,
            FoodDebt = 91.25f,
            Water = 68.75f,
            Sleep = 55.5f,
            SleepDebt = 84.0f,
            Vitamins = 62.0f,
            Protein = 79.5f,
            Alcohol = 14.25f,
            TobaccoWhite = 0.45f,
            TobaccoGreen = 0.35f,
            TobaccoBlack = 0.25f,
            TobaccoBrown = 0.15f,
            BeltItems = items.ToArray(),
        };
    }

    private static void TestLegacyImportExactFieldsAndBelt(string root)
    {
        string dir = Path.Combine(root, "t21-exact");
        Directory.CreateDirectory(dir);
        var guest1 = IdentityCrypto.GenerateIdentity();
        var guest2 = IdentityCrypto.GenerateIdentity();
        var cfg = new ServerConfig { WorldId = "t21-exact", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, transport, cfg);

        var payload1 = SampleLegacyPayload(seed: 10, withDebt: true, emptyBelt: false, withUnknownPrefab: true);
        AuthenticateModClient(host, transport, 201, guest1, "GuestDebt", Array.Empty<ModRegistrationRecord>(), out bool rejected,
            configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
            finishScopedBootstrap: () =>
            {
                var offer = transport.Sent.Where(x => x.SessionId == 201).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                Assert(offer != null && offer.AllowOldCharacters, "Dedicated server offers old character import by default");
                SendModWireMsg(host, 201, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload1 });
                Assert(!host.Database.Players[guest1.PlayerId].HasCompletedInitialSpawn, "unknown prefab refuses the entire belt import");
                payload1.BeltItems = payload1.BeltItems.Where(i => i.PrefabIndex != 98765).ToArray();
                SendModWireMsg(host, 201, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload1 });
                SendModWireMsg(host, 201, new ClientBootstrapReadyMsg { SessionId = 201, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = transport.Sent.Where(x => x.SessionId == 201).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                SendModWireMsg(host, 201, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            });
        Assert(!rejected, "guest1 joined with legacy debt + unknown prefab");

        var p1 = host.Database.Players[guest1.PlayerId];
        // Region starting money (Al'Ankh 500) must NOT be added on top; debt stays a debt.
        Assert(p1.Currencies.SequenceEqual(new[] { -450, 1200, -75, 42 }), "exact currencies including debt without region starter bonus");
        Assert(p1.CurrentCurrency == 2, "current currency carried");
        Assert(p1.Reputation[0] == 1200 && p1.Reputation[1] == -50 && p1.Reputation[2] == 450 && p1.Reputation[3] == 90, "reputation carried");
        Assert(p1.Food == 73.5f && p1.FoodDebt == 91.25f && p1.Water == 68.75f && p1.Sleep == 55.5f && p1.SleepDebt == 84.0f &&
            p1.Vitamins == 62.0f && p1.Protein == 79.5f && p1.Alcohol == 14.25f, "all needs carried");
        Assert(p1.Tobacco == 0.45f && p1.TobaccoGreen == 0.35f && p1.TobaccoBlack == 0.25f && p1.TobaccoBrown == 0.15f, "all tobacco carried");
        // Slot 0 (prefab 80) and slot 3 (prefab 160) created with fresh ids; unknown prefab 98765 in slot 2 NOT created!
        Assert(p1.BeltItemIds[0] != 0 && p1.BeltItemIds[3] != 0, "known belt items created in original slots");
        Assert(p1.BeltItemIds[2] == 0, "unknown prefab 98765 not created in slot 2");
        Assert(!host.Database.Items.Values.Any(i => i.PrefabIndex == 98765), "unknown prefab never created in DB");
        var b0 = host.Database.Items[p1.BeltItemIds[0]];
        var b3 = host.Database.Items[p1.BeltItemIds[3]];
        Assert(b0.PrefabIndex == 80 && b0.SlotKey == 0 && b0.Health == 0.85f && b0.Amount == 1f && b0.IsSold && !b0.Nailed &&
            b0.DaysInStorage == 2 && b0.ExtraValues.SequenceEqual(new[] { 1.5f, 0f, 3.25f, 0f, 9f }) &&
            b0.Placement == ItemPlacementKind.PlayerBelt && b0.HolderPlayerId == guest1.PlayerId &&
            b0.OwnerPlayerId == guest1.PlayerId && b0.AccessMode == ItemAccessMode.Personal, "slot 0 item exact values");
        Assert(b3.PrefabIndex == 160 && b3.SlotKey == 3 && b3.Health == 1f && b3.Amount == 4f && b3.IsSold && b3.Nailed &&
            b3.DaysInStorage == 5 && b3.ExtraValues.SequenceEqual(new[] { 0f, -2f, 0f, 7f, 0.5f }), "slot 3 item exact values");
        // Marker sidecar records profile digest and world id, and plugins cannot read or tamper with it.
        string markerKey = LegacyCharacterImport.SidecarKey(guest1.PlayerId);
        Assert(host.Database.Sidecars.TryGetValue(markerKey, out byte[] markerBytes) &&
            LegacyCharacterImport.TryDecodeMarker(markerBytes, out byte[] storedDigest, out string storedWorld) &&
            storedDigest.SequenceEqual(payload1.ProfileDigest) && storedWorld == host.Database.WorldId,
            "import marker records profile digest and world id");
        Assert(!host.ModCompat.SetCustomSidecar(markerKey, new byte[4]) &&
            !host.ModCompat.TryGetSidecarBlob(markerKey, out _), "legacy import sidecar is reserved from plugins");

        // Guest 2 with empty belt: Co-op Guide lands in slot 0, currencies/needs/tobacco carried.
        var payload2 = SampleLegacyPayload(seed: 20, withDebt: false, emptyBelt: true);
        AuthenticateModClient(host, transport, 202, guest2, "GuestEmpty", Array.Empty<ModRegistrationRecord>(), out rejected,
            configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
            finishScopedBootstrap: () =>
            {
                SendModWireMsg(host, 202, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 1, LegacyCharacter = payload2 });
                SendModWireMsg(host, 202, new ClientBootstrapReadyMsg { SessionId = 202, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = transport.Sent.Where(x => x.SessionId == 202).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                SendModWireMsg(host, 202, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            });
        Assert(!rejected, "guest2 joined with empty belt");
        var p2 = host.Database.Players[guest2.PlayerId];
        Assert(p2.Currencies.SequenceEqual(new[] { 1500, 320, 880, 15 }), "guest2 exact currencies");
        Assert(p2.BeltItemIds[0] != 0 && CoopGuideScrollPolicy.IsGuide(host.Database.Items[p2.BeltItemIds[0]].PrefabIndex, host.Database.Items[p2.BeltItemIds[0]].Amount) &&
            p2.BeltItemIds.Skip(1).All(id => id == 0), "empty old belt leaves slot 0 for Co-op Guide and rest empty");
    }

    private static void TestLegacyImportPersonalAndSharedMoney(string root)
    {
        var owner = IdentityCrypto.GenerateIdentity();
        var guestPersonal = IdentityCrypto.GenerateIdentity();
        var guestShared = IdentityCrypto.GenerateIdentity();

        var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        EmbeddedWorldOrigin.RecordNew(db, owner.PlayerId, IdentityCrypto.ToHex(owner.PublicKey));
        var ownerRec = db.GetOrCreatePlayerWithOptions(owner.PlayerId, "Owner", "", false, true);
        var gpRec = db.GetOrCreatePlayerWithOptions(guestPersonal.PlayerId, "GuestPersonal", "", false, true);
        var gsRec = db.GetOrCreatePlayerWithOptions(guestShared.PlayerId, "GuestShared", "", false, true);

        using var wal = new WalJournal(Path.Combine(root, "t21-money-modes"));
        wal.OpenAndScan(0, out _);
        var e = new EconomyEngine(db, wal, new ReceiptCache());

        Assert(e.CompleteInitialPlayerSpawn(owner.PlayerId, 0, 0, Guid.Empty, 10, out _, out _), "owner spawn");
        Assert(e.EnsureHostCrew(owner.PlayerId, 11), "ensure host crew");
        var hostCrew = db.Crews[ownerRec.CrewId];
        for (int i = 0; i < 4; i++)
            e.ApplyWalletDeltaExplicit(owner.PlayerId, Guid.NewGuid(), i, 1000 - ownerRec.Currencies[i], false, 12 + i, allowDebt: true);

        // 1) Personal money mode (UseSharedTreasury == false): legacy money goes straight to guest's personal wallet.
        var payPersonal = SampleLegacyPayload(seed: 31, withDebt: true, emptyBelt: true);
        Assert(e.CompleteInitialPlayerSpawn(guestPersonal.PlayerId, 0, 1, Guid.Empty, 20, out var createdBoat, out _,
            legacyCharacter: payPersonal), "guest personal spawn");
        Assert(!createdBoat && gpRec.CrewId == hostCrew.CrewId, "joined host crew with no free boat");
        Assert(gpRec.Currencies.SequenceEqual(new[] { -450, 1200, -75, 42 }) &&
            gpRec.PersonalReserve.SequenceEqual(new[] { 0, 0, 0, 0 }),
            "personal money mode puts legacy wallet (including debt) into Currencies");

        // 2) Turn shared money ON (T02 rule 5): owner's 1000 becomes treasury, existing guest moves to PersonalReserve.
        Assert(e.SetCrewSharedTreasury(owner.PlayerId, hostCrew.CrewId, true, false, 25, out _), "shared money on");
        Assert(hostCrew.Treasury.SequenceEqual(new[] { 1000, 1000, 1000, 1000 }), "treasury holds owner wallet");

        // Guest joining while host shares money: legacy money goes to PersonalReserve (not treasury, not zeroed, debt stays debt).
        var payShared = SampleLegacyPayload(seed: 32, withDebt: true, emptyBelt: false);
        Assert(e.CompleteInitialPlayerSpawn(guestShared.PlayerId, 0, 2, Guid.Empty, 30, out createdBoat, out _,
            legacyCharacter: payShared), "guest shared spawn");
        Assert(!createdBoat && gsRec.CrewId == hostCrew.CrewId, "late guest joined shared host crew");
        Assert(gsRec.Currencies.SequenceEqual(new[] { 0, 0, 0, 0 }) &&
            gsRec.PersonalReserve.SequenceEqual(new[] { -450, 1200, -75, 42 }),
            "shared money mode puts legacy wallet (including debt) into PersonalReserve");
        Assert(hostCrew.Treasury.SequenceEqual(new[] { 1000, 1000, 1000, 1000 }), "shared treasury untouched by guest import");

        // Turn shared money OFF: guest gets exact imported balance (including debt) back from reserve.
        Assert(e.SetCrewSharedTreasury(owner.PlayerId, hostCrew.CrewId, false, false, 35, out _), "shared money off");
        Assert(gsRec.Currencies.SequenceEqual(new[] { -450, 1200, -75, 42 }) &&
            gsRec.PersonalReserve.SequenceEqual(new[] { 0, 0, 0, 0 }),
            "guest reserve returns intact when shared money turns off");
    }

    private static void TestLegacyImportDuplicateStartNewAndTwoWorlds(string root)
    {
        var guest = IdentityCrypto.GenerateIdentity();
        var payload = SampleLegacyPayload(seed: 41, withDebt: false, emptyBelt: false);

        // World A: Start new (no legacy character) -> final for World A, cannot import later.
        string dirA = Path.Combine(root, "t21-world-a");
        Directory.CreateDirectory(dirA);
        var transportA = new ModApiSmokeTransport();
        using (var hostA = new WorldServerHost(dirA, transportA, new ServerConfig { WorldId = "t21-world-a", Port = 0, UseRealStarterWorld = false, ShareMods = false }))
        {
            AuthenticateModClient(hostA, transportA, 301, guest, "Sailor", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportA.Sent.Where(x => x.SessionId == 301).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && offer.AllowOldCharacters, "world A offers import");
                    // Choose Start new (LegacyCharacter = null).
                    SendModWireMsg(hostA, 301, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = null });
                    // Duplicate SpawnSelect trying to attach legacy character must do nothing.
                    SendModWireMsg(hostA, 301, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload });
                    SendModWireMsg(hostA, 301, new ClientBootstrapReadyMsg { SessionId = 301, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportA.Sent.Where(x => x.SessionId == 301).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostA, 301, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "world A start new succeeded");
            var pA = hostA.Database.Players[guest.PlayerId];
            Assert(!LegacyCharacterImport.HasImported(hostA.Database, guest.PlayerId) &&
                !pA.Currencies.SequenceEqual(payload.Currencies), "Start new did not import and duplicate request did not grant");
        }

        // World B and World C in a row: both offer and receive equal independent copies; spending in B leaves C unchanged.
        string dirB = Path.Combine(root, "t21-world-b");
        string dirC = Path.Combine(root, "t21-world-c");
        Directory.CreateDirectory(dirB);
        Directory.CreateDirectory(dirC);
        var transportB = new ModApiSmokeTransport();
        var transportC = new ModApiSmokeTransport();
        using var hostB = new WorldServerHost(dirB, transportB, new ServerConfig { WorldId = "t21-world-b", Port = 0, UseRealStarterWorld = false, ShareMods = false });
        using var hostC = new WorldServerHost(dirC, transportC, new ServerConfig { WorldId = "t21-world-c", Port = 0, UseRealStarterWorld = false, ShareMods = false });

        foreach (var pair in new[] { Tuple.Create(hostB, transportB, 302u), Tuple.Create(hostC, transportC, 303u) })
        {
            var h = pair.Item1; var t = pair.Item2; uint sid = pair.Item3;
            AuthenticateModClient(h, t, sid, guest, "Sailor", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = t.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && offer.AllowOldCharacters, "each new world offers import");
                    SendModWireMsg(h, sid, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload.Clone() });
                    // Duplicate request on wire + direct duplicate call on EconomyEngine must never grant twice.
                    SendModWireMsg(h, sid, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload.Clone() });
                    int itemCountBefore = h.Database.Items.Count;
                    ulong opBefore = h.Database.LastOperationId;
                    Assert(h.Economy.CompleteInitialPlayerSpawn(guest.PlayerId, 0, 0, Guid.Empty, 999, out _, out _, legacyCharacter: payload.Clone()),
                        "duplicate Economy call returns idempotently");
                    Assert(h.Database.Items.Count == itemCountBefore && h.Database.LastOperationId == opBefore,
                        "duplicate Economy call creates no extra items or WAL entries");
                    SendModWireMsg(h, sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = t.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(h, sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "guest joined world " + h.Database.WorldId);
        }

        var pB = hostB.Database.Players[guest.PlayerId];
        var pC = hostC.Database.Players[guest.PlayerId];
        Assert(pB.Currencies.SequenceEqual(pC.Currencies) && pB.Currencies.SequenceEqual(payload.Currencies) &&
            pB.Reputation.SequenceEqual(pC.Reputation) && pB.Food == pC.Food && pB.Tobacco == pC.Tobacco,
            "two worlds receive equal copies");

        // Spend in World B; World C remains completely unchanged.
        Assert(hostB.Economy.ApplyWalletDeltaExplicit(guest.PlayerId, Guid.NewGuid(), 0, -500, false, 5000).Status == (byte)OperationReceiptStatus.Applied, "spend in B");
        Assert(pB.Currencies[0] == 1000 && pC.Currencies[0] == 1500, "spending in World B leaves World C unchanged");
    }

    private static void TestLegacyImportCrashBeforeAndAfterWal(string root)
    {
        var guest = IdentityCrypto.GenerateIdentity();
        var payload = SampleLegacyPayload(seed: 51, withDebt: false, emptyBelt: false);
        string walDir = Path.Combine(root, "t21-crash-wal");
        Directory.CreateDirectory(walDir);

        string Snapshot(WorldDatabase d) => Convert.ToBase64String(d.SerializeWorldState()) + ":" +
            Convert.ToBase64String(d.SerializeProfiles(Array.Empty<OperationReceiptRecord>())) + ":" +
            string.Join(";", d.Sidecars.OrderBy(k => k.Key).Select(k => k.Key + "=" + Convert.ToBase64String(k.Value)));

        // 1) Crash BEFORE WAL record: dispose WAL before commit so Append throws; DB must stay untouched.
        var dbBefore = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        dbBefore.GetOrCreatePlayer(guest.PlayerId, "CrashGuest", "");
        string beforeState = Snapshot(dbBefore);
        using (var brokenWal = new WalJournal(Path.Combine(walDir, "pre")))
        {
            brokenWal.OpenAndScan(0, out _);
            brokenWal.Dispose(); // simulate crash/IO failure before WAL record can be persisted
            var engine = new EconomyEngine(dbBefore, brokenWal, new ReceiptCache());
            bool threw = false;
            try { engine.CompleteInitialPlayerSpawn(guest.PlayerId, 0, 0, Guid.Empty, 100, out _, out _, legacyCharacter: payload); }
            catch (Exception) { threw = true; }
            Assert(threw, "WAL write failure aborts commit");
        }
        Assert(Snapshot(dbBefore) == beforeState && !dbBefore.Players[guest.PlayerId].HasCompletedInitialSpawn &&
            !LegacyCharacterImport.HasImported(dbBefore, guest.PlayerId) && dbBefore.Items.Count == 0,
            "crash before WAL leaves player, items and import mark completely untouched");

        // 2) Crash AFTER WAL record: one WAL op writes character + belt items + import mark; replay reproduces exact state and grants nothing twice.
        string postDir = Path.Combine(walDir, "post");
        var dbLive = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        dbLive.GetOrCreatePlayer(guest.PlayerId, "CrashGuest", "");
        var initialClone = dbLive.CloneSnapshot();
        string liveAfter;
        ulong opAfter;
        using (var wal = new WalJournal(postDir))
        {
            wal.OpenAndScan(0, out _);
            var engine = new EconomyEngine(dbLive, wal, new ReceiptCache());
            ulong opBefore = dbLive.LastOperationId;
            Assert(engine.CompleteInitialPlayerSpawn(guest.PlayerId, 0, 0, Guid.Empty, 200, out _, out _, legacyCharacter: payload), "live import commit");
            opAfter = dbLive.LastOperationId;
            Assert(opAfter == opBefore + 1, "character, items and import mark are ONE WAL operation");
            liveAfter = Snapshot(dbLive);
        }

        // Replay from initial snapshot + WAL after simulated crash.
        using (var replayWal = new WalJournal(postDir))
        {
            replayWal.OpenAndScan(0, out var records);
            Assert(records.Count == 1, "exactly one WAL record exists on disk");
            var replayEngine = new EconomyEngine(initialClone, replayWal, new ReceiptCache());
            replayEngine.ApplyWalReplay(records[0]);
            Assert(Snapshot(initialClone) == liveAfter, "WAL replay matches live state byte-for-byte");
            // Repeating spawn after replay grants nothing twice.
            Assert(replayEngine.CompleteInitialPlayerSpawn(guest.PlayerId, 0, 0, Guid.Empty, 300, out _, out _, legacyCharacter: payload) &&
                initialClone.LastOperationId == opAfter && Snapshot(initialClone) == liveAfter,
                "post-replay repeat never grants twice");
        }
    }

    private static void TestLegacyImportEligibilityAndConfig(string root)
    {
        // Config without key -> AllowOldCharacters defaults to true.
        var withoutKey = ServerConfig.FromJson("{\"WorldName\":\"NoKey\"}");
        Assert(withoutKey.AllowOldCharacters, "config without AllowOldCharacters defaults to on");
        // Config with AllowOldCharacters = false -> off and round-trips.
        var offCfg = ServerConfig.FromJson("{\"WorldName\":\"Off\",\"AllowOldCharacters\":false}");
        Assert(!offCfg.AllowOldCharacters && !ServerConfig.FromJson(offCfg.ToJson()).AllowOldCharacters,
            "AllowOldCharacters=false parses and round-trips");

        var guest = IdentityCrypto.GenerateIdentity();
        var owner = IdentityCrypto.GenerateIdentity();

        // Dedicated with AllowOldCharacters = false: not offered and server refuses unsolicited legacy payload.
        string dirOff = Path.Combine(root, "t21-ded-off");
        Directory.CreateDirectory(dirOff);
        var transportOff = new ModApiSmokeTransport();
        using (var hostOff = new WorldServerHost(dirOff, transportOff, new ServerConfig
        {
            WorldId = "t21-ded-off", Port = 0, UseRealStarterWorld = false, ShareMods = false, AllowOldCharacters = false,
        }))
        {
            AuthenticateModClient(hostOff, transportOff, 401, guest, "GuestOff", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportOff.Sent.Where(x => x.SessionId == 401).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && !offer.AllowOldCharacters, "Dedicated with AllowOldCharacters=false does not offer import");
                    // Even if a rogue client sends LegacyCharacter anyway, server refuses and does not import.
                    SendModWireMsg(hostOff, 401, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = SampleLegacyPayload(seed: 61) });
                    Assert(!hostOff.Database.Players[guest.PlayerId].HasCompletedInitialSpawn &&
                        !LegacyCharacterImport.HasImported(hostOff.Database, guest.PlayerId),
                        "server refuses unauthorized legacy import payload");
                    // Clean SpawnSelect succeeds without legacy payload.
                    SendModWireMsg(hostOff, 401, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(hostOff, 401, new ClientBootstrapReadyMsg { SessionId = 401, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportOff.Sent.Where(x => x.SessionId == 401).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostOff, 401, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected && !LegacyCharacterImport.HasImported(hostOff.Database, guest.PlayerId), "guest joined normally after refusal");
        }

        // Owner of a world made from their own save gets NO offer (Dedicated --import-save / ImportOwnerPlayerId AND Embedded).
        string dirOwner = Path.Combine(root, "t21-owner-imported");
        Directory.CreateDirectory(dirOwner);
        var ownerCfg = new ServerConfig
        {
            WorldId = "t21-owner-imported", Port = 0, UseRealStarterWorld = false, ShareMods = false,
            ImportOwnerPlayerId = owner.PlayerId, AllowOldCharacters = true,
        };
        using (var setup = new WorldServerHost(dirOwner, new ModApiSmokeTransport(), ownerCfg))
        {
            setup.Database.IsNewWorld = false;
            setup.Database.PersistSpawnSidecar();
            VanillaOwnerImport.Capture(setup.Database, new PlayerRecord { PlayerId = owner.PlayerId, Currencies = new[] { 900, 0, 0, 0 } }, Array.Empty<MissionEntry>());
            Assert(setup.WriteEmbeddedCheckpoint() != null, "imported owner world checkpoint");
        }
        var transportOwner = new ModApiSmokeTransport();
        using (var hostOwner = new WorldServerHost(dirOwner, transportOwner, ownerCfg))
        {
            AuthenticateModClient(hostOwner, transportOwner, 402, owner, "Owner", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportOwner.Sent.Where(x => x.SessionId == 402).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && !offer.AllowOldCharacters, "owner of imported save gets NO old character offer");
                    SendModWireMsg(hostOwner, 402, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(hostOwner, 402, new ClientBootstrapReadyMsg { SessionId = 402, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportOwner.Sent.Where(x => x.SessionId == 402).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostOwner, 402, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "owner spawned cleanly");

            // A guest joining that same imported world DOES get the offer!
            AuthenticateModClient(hostOwner, transportOwner, 403, guest, "GuestOnImported", Array.Empty<ModRegistrationRecord>(), out rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportOwner.Sent.Where(x => x.SessionId == 403).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && offer.AllowOldCharacters, "guest on imported world IS offered old character import");
                    SendModWireMsg(hostOwner, 403, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(hostOwner, 403, new ClientBootstrapReadyMsg { SessionId = 403, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportOwner.Sent.Where(x => x.SessionId == 403).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostOwner, 403, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "guest joined imported world");
        }

        // Embedded world made from owner's save: owner gets NO offer; guest IS offered even when AllowOldCharacters=false.
        string dirEmb = Path.Combine(root, "t21-embedded-eligibility");
        Directory.CreateDirectory(dirEmb);
        string embWorldId = Guid.NewGuid().ToString("N");
        var embCfg = new ServerConfig
        {
            WorldId = embWorldId, Port = 0, UseRealStarterWorld = false, ShareMods = false,
            AllowOldCharacters = false,
        };
        using (var setupEmb = new WorldServerHost(dirEmb, new ModApiSmokeTransport(), embCfg))
        {
            setupEmb.Database.IsNewWorld = false;
            setupEmb.Database.PersistSpawnSidecar();
            EmbeddedWorldOrigin.RecordNew(setupEmb.Database, owner.PlayerId, IdentityCrypto.ToHex(owner.PublicKey));
            Assert(setupEmb.WriteEmbeddedCheckpoint() != null, "embedded eligibility checkpoint");
        }
        var transportEmb = new ModApiSmokeTransport();
        using (var hostEmb = new WorldServerHost(dirEmb, transportEmb, embCfg))
        {
            AuthenticateModClient(hostEmb, transportEmb, 404, owner, "EmbOwner", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportEmb.Sent.Where(x => x.SessionId == 404).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && !offer.AllowOldCharacters, "Embedded owner with own save gets NO old character offer");
                    SendModWireMsg(hostEmb, 404, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(hostEmb, 404, new ClientBootstrapReadyMsg { SessionId = 404, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportEmb.Sent.Where(x => x.SessionId == 404).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostEmb, 404, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "embedded owner joined");

            AuthenticateModClient(hostEmb, transportEmb, 405, guest, "EmbGuest", Array.Empty<ModRegistrationRecord>(), out rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportEmb.Sent.Where(x => x.SessionId == 405).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && offer.AllowOldCharacters, "Embedded guest IS offered old character import");
                    SendModWireMsg(hostEmb, 405, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(hostEmb, 405, new ClientBootstrapReadyMsg { SessionId = 405, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportEmb.Sent.Where(x => x.SessionId == 405).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostEmb, 405, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "embedded guest joined");
        }
    }

    private static void TestLegacyImportBeltOrderWithCoopGuide(string root)
    {
        string dir = Path.Combine(root, "t21-guide-order");
        Directory.CreateDirectory(dir);
        var fiveGuest = IdentityCrypto.GenerateIdentity();
        var fourGuest = IdentityCrypto.GenerateIdentity();
        var cfg = new ServerConfig { WorldId = "t21-guide-order", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, transport, cfg);

        LegacyCharacterImportDto MakeBeltPayload(byte seed, params byte[] slots)
        {
            var p = SampleLegacyPayload(seed, emptyBelt: true);
            p.BeltItems = slots.Select(s => new LegacyBeltItemDto
            {
                Slot = s, PrefabIndex = 80 + s, Health = 1f, Amount = 1f, IsSold = true, ExtraValues = new float[5],
            }).ToArray();
            return p;
        }

        // Five belt items (slots 0..4): all five keep their slots, Co-op Guide is NOT granted and waits.
        var fivePayload = MakeBeltPayload(71, 0, 1, 2, 3, 4);
        AuthenticateModClient(host, transport, 501, fiveGuest, "FiveBelt", Array.Empty<ModRegistrationRecord>(), out bool rejected,
            configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
            finishScopedBootstrap: () =>
            {
                SendModWireMsg(host, 501, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = fivePayload });
                SendModWireMsg(host, 501, new ClientBootstrapReadyMsg { SessionId = 501, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = transport.Sent.Where(x => x.SessionId == 501).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                SendModWireMsg(host, 501, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            });
        Assert(!rejected, "five-belt guest joined");
        var p5 = host.Database.Players[fiveGuest.PlayerId];
        for (int s = 0; s < 5; s++)
            Assert(p5.BeltItemIds[s] != 0 && host.Database.Items[p5.BeltItemIds[s]].PrefabIndex == 80 + s,
                "five-belt guest keeps old item in slot " + s);
        Assert(!host.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(fiveGuest.PlayerId)),
            "Co-op Guide waits when all 5 slots are taken by old belt items");

        // Four belt items (slots 0, 1, 3, 4; slot 2 free): old items keep slots 0,1,3,4 and Co-op Guide lands in slot 2!
        var fourPayload = MakeBeltPayload(72, 0, 1, 3, 4);
        AuthenticateModClient(host, transport, 502, fourGuest, "FourBelt", Array.Empty<ModRegistrationRecord>(), out rejected,
            configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
            finishScopedBootstrap: () =>
            {
                SendModWireMsg(host, 502, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = fourPayload });
                SendModWireMsg(host, 502, new ClientBootstrapReadyMsg { SessionId = 502, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = transport.Sent.Where(x => x.SessionId == 502).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                SendModWireMsg(host, 502, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            });
        Assert(!rejected, "four-belt guest joined");
        var p4 = host.Database.Players[fourGuest.PlayerId];
        foreach (int s in new[] { 0, 1, 3, 4 })
            Assert(p4.BeltItemIds[s] != 0 && host.Database.Items[p4.BeltItemIds[s]].PrefabIndex == 80 + s,
                "four-belt guest keeps old item in slot " + s);
        Assert(p4.BeltItemIds[2] != 0 &&
            CoopGuideScrollPolicy.IsGuide(host.Database.Items[p4.BeltItemIds[2]].PrefabIndex, host.Database.Items[p4.BeltItemIds[2]].Amount) &&
            host.Database.Sidecars.ContainsKey(CoopGuideScrollPolicy.SidecarKey(fourGuest.PlayerId)),
            "four-belt guest receives Co-op Guide in free slot 2 after old items");
    }

    private static void TestLargeVerifiedOldBelt(string root)
    {
        var cfg = new ServerConfig { WorldId = "large-old-belt", ShareMods = false, Port = 0, UseRealStarterWorld = false,
            RequiredModGuids = new List<string> { RadioGuid } };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), transport, cfg);
        ushort last = 45256;
        var group = new ClientPrefabGroup { OwnerGuid = RadioGuid, OwnerName = "Radio", CatalogDigest = 1234,
            SampleItemName = "Radio", PrefabIndices = Enumerable.Range(45000, 257).Select(i => (ushort)i).ToArray() };
        foreach (var pair in new[] { (Session: 701u, Prefab: 53), (Session: 702u, Prefab: (int)last) })
        {
            var guest = IdentityCrypto.GenerateIdentity();
            var payload = SampleLegacyPayload(seed: (byte)pair.Session, emptyBelt: true);
            payload.BeltItems = new[] { new LegacyBeltItemDto { Slot = 1, PrefabIndex = pair.Prefab,
                Health = 0.9f, Amount = 1f, IsSold = true, ExtraValues = new float[5] } };
            AuthenticateModClient(host, transport, pair.Session, guest, "Large Catalog", null, out bool rejected, RadioCaps(),
                configureSignedHello: (h,a) => { h.SupportsInteractiveSpawn = true; h.ClientPrefabGroups = new[] { group }; },
                finishScopedBootstrap: () =>
                {
                    var offer = transport.Sent.Where(x => x.SessionId == pair.Session).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && offer.AllowOldCharacters && offer.ExtraKnownPrefabs.Length == 256 &&
                        !offer.ExtraKnownPrefabs.Contains(last), "bounded hint omits one already verified ID");
                    SendModWireMsg(host, pair.Session, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload });
                    SendModWireMsg(host, pair.Session, new ClientBootstrapReadyMsg { SessionId = pair.Session });
                });
            Assert(!rejected && host.Database.Players[guest.PlayerId].HasCompletedInitialSpawn,
                "large catalog must not reject an ordinary character import");
            uint beltId = host.Database.Players[guest.PlayerId].BeltItemIds[1];
            Assert(beltId != 0 && host.Database.Items[beltId].PrefabIndex == pair.Prefab, "the admitted belt item is restored");
        }
    }

    private static void TestLegacyImportItemCatalogOverrideSync(string root)
    {
        string dir = Path.Combine(root, "t21-catalog-override");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ItemCatalogService.OverrideFileName), @"{
  ""items"": [
    { ""prefabIndex"": 51234, ""name"": ""Custom Brass Astrolabe"", ""category"": ""navigation"", ""isContainer"": false },
    { ""prefabIndex"": 80, ""name"": ""Override Spyglass"", ""category"": ""navigation"", ""isContainer"": false }
  ]
}");
        var guest = IdentityCrypto.GenerateIdentity();
        var cfg = new ServerConfig { WorldId = "t21-catalog-override", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(dir, transport, cfg);

        var payload = SampleLegacyPayload(seed: 81, emptyBelt: true);
        payload.BeltItems = new[]
        {
            new LegacyBeltItemDto { Slot = 1, PrefabIndex = 51234, Health = 0.9f, Amount = 1f, IsSold = true, ExtraValues = new float[5] },
        };

        AuthenticateModClient(host, transport, 601, guest, "OverrideGuest", Array.Empty<ModRegistrationRecord>(), out bool rejected,
            configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
            finishScopedBootstrap: () =>
            {
                var offer = transport.Sent.Where(x => x.SessionId == 601).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                Assert(offer != null && offer.AllowOldCharacters, "server offers old character import");
                Assert(offer.ExtraKnownPrefabs != null && offer.ExtraKnownPrefabs.Contains(51234),
                    "custom prefab 51234 from items-catalog.override.json is sent in SpawnOptionsMsg.ExtraKnownPrefabs");
                Assert(!offer.ExtraKnownPrefabs.Contains(80),
                    "default/vanilla prefab 80 is not duplicated in ExtraKnownPrefabs");
                Assert(offer.ExtraKnownPrefabs.Distinct().Count() == offer.ExtraKnownPrefabs.Length,
                    "ExtraKnownPrefabs has no duplicates");
                SendModWireMsg(host, 601, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0, LegacyCharacter = payload });
                SendModWireMsg(host, 601, new ClientBootstrapReadyMsg { SessionId = 601, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = transport.Sent.Where(x => x.SessionId == 601).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                SendModWireMsg(host, 601, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            });
        Assert(!rejected, "guest joined with custom catalog override item");
        var pr = host.Database.Players[guest.PlayerId];
        Assert(pr.BeltItemIds[1] != 0 && host.Database.Items[pr.BeltItemIds[1]].PrefabIndex == 51234,
            "custom prefab 51234 from items-catalog.override.json is preserved on belt");
        Assert(pr.BeltItemIds[2] == 0 && !host.Database.Items.Values.Any(i => i.PrefabIndex == 99991),
            "only the operator-defined prefab is imported");
    }

    private static void TestLegacyImportEdgeCasesAndSingleCrew(string root)
    {
        // Minor 1 & 2: sidecar limit exhausted and invalid/mismatched embedded origin sidecar do not offer import.
        string dirSidecar = Path.Combine(root, "t21-sidecar-and-origin");
        Directory.CreateDirectory(dirSidecar);
        var guest = IdentityCrypto.GenerateIdentity();
        var owner = IdentityCrypto.GenerateIdentity();
        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(dirSidecar, transport, new ServerConfig
        {
            WorldId = Guid.NewGuid().ToString("N"), Port = 0, UseRealStarterWorld = false, ShareMods = false, AllowOldCharacters = false,
        }))
        {
            // Forge a corrupt EmbeddedWorldOrigin sidecar key while AllowOldCharacters=false -> must NOT be treated as Embedded.
            host.Database.Sidecars[EmbeddedWorldOrigin.SidecarKey] = new byte[] { 1, 2, 3 };
            AuthenticateModClient(host, transport, 701, guest, "BadOriginGuest", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transport.Sent.Where(x => x.SessionId == 701).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && !offer.AllowOldCharacters, "corrupt EmbeddedWorldOrigin bytes must not bypass AllowOldCharacters=false");
                    SendModWireMsg(host, 701, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(host, 701, new ClientBootstrapReadyMsg { SessionId = 701, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transport.Sent.Where(x => x.SessionId == 701).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(host, 701, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "bad-origin guest spawned normally");

            // Valid EmbeddedWorldOrigin bytes for a DIFFERENT WorldId -> must NOT bypass AllowOldCharacters=false.
            var otherGuest = IdentityCrypto.GenerateIdentity();
            Assert(EmbeddedWorldOrigin.TryCreate(Guid.NewGuid().ToString("N"), host.Database.WorldEpoch, owner.PlayerId,
                IdentityCrypto.ToHex(owner.PublicKey), out var wrongOrigin), "create mismatched origin");
            host.Database.Sidecars[EmbeddedWorldOrigin.SidecarKey] = wrongOrigin.Encode();
            AuthenticateModClient(host, transport, 702, otherGuest, "WrongOriginGuest", Array.Empty<ModRegistrationRecord>(), out rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transport.Sent.Where(x => x.SessionId == 702).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && !offer.AllowOldCharacters, "mismatched WorldId EmbeddedWorldOrigin must not bypass AllowOldCharacters=false");
                    SendModWireMsg(host, 702, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(host, 702, new ClientBootstrapReadyMsg { SessionId = 702, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transport.Sent.Where(x => x.SessionId == 702).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(host, 702, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected, "wrong-origin guest spawned normally");
        }

        // At the real checkpoint limit a new required inventory cannot be pinned.
        // Once it exists a vanilla guest needs no new mod pins, but cannot import a legacy character.
        string dirFull = Path.Combine(root, "t21-sidecar-full");
        Directory.CreateDirectory(dirFull);
        var transportFull = new ModApiSmokeTransport();
        using (var hostFull = new WorldServerHost(dirFull, transportFull, new ServerConfig
        {
            WorldId = "t21-sidecar-full", Port = 0, UseRealStarterWorld = false, ShareMods = false, AllowOldCharacters = true, PinFirstClientMods = true,
        }))
        {
            var db = hostFull.Database;
            int pad = 0;
            while (CheckpointWriter.HasSidecarRoom(db, 1))
                db.Sidecars.Add("pad:" + pad++, new byte[] { 1 });
            Assert(CheckpointWriter.HasSidecarRoom(db, 0) && !WorldContentStarterBeltLedger.HasRoom(db),
                "full fixture is exactly checkpointable including serialization-only keys");
            var firstGuest = IdentityCrypto.GenerateIdentity();
            AuthenticateModClient(hostFull, transportFull, 704, firstGuest, "UnpinnedGuest", Array.Empty<ModRegistrationRecord>(), out bool firstRejected);
            Assert(firstRejected && transportFull.Disconnects.Any(d => d.SessionId == 704 && d.Reason == RejectReason.SessionLocked) &&
                !db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarPinnedCaps) &&
                !LegacyCharacterImport.HasImported(db, firstGuest.PlayerId) && CheckpointWriter.HasSidecarRoom(db, 0),
                "refuse first strict inventory before changing a full world");
            Assert(db.Sidecars.Remove("pad:" + --pad), "free one slot for the first inventory");
            AuthenticateModClient(hostFull, transportFull, 705, firstGuest, "PinnedGuest", Array.Empty<ModRegistrationRecord>(), out bool seedRejected);
            Assert(!seedRejected && db.Sidecars.ContainsKey(ServerModCompatCoordinator.SidecarPinnedCaps) &&
                CheckpointWriter.HasSidecarRoom(db, 0) && !WorldContentStarterBeltLedger.HasRoom(db),
                "exact-fit first join establishes the inventory but leaves no import slot");
            var fullGuest = IdentityCrypto.GenerateIdentity();
            AuthenticateModClient(hostFull, transportFull, 703, fullGuest, "FullSidecarGuest", Array.Empty<ModRegistrationRecord>(), out bool rejected,
                configureSignedHello: (h, _) => h.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () =>
                {
                    var offer = transportFull.Sent.Where(x => x.SessionId == 703).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                    Assert(offer != null && !offer.AllowOldCharacters, "exhausted sidecar capacity suppresses old character offer");
                    SendModWireMsg(hostFull, 703, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0,
                        LegacyCharacter = SampleLegacyPayload(seed: 91) });
                    Assert(!db.Players[fullGuest.PlayerId].HasCompletedInitialSpawn && !LegacyCharacterImport.HasImported(db, fullGuest.PlayerId),
                        "sending an unoffered legacy character never stamps or starts the guest");
                    SendModWireMsg(hostFull, 703, new SpawnSelectMsg { OptionId = 1, Kind = 0, Region = 0 });
                    SendModWireMsg(hostFull, 703, new ClientBootstrapReadyMsg { SessionId = 703, AppliedBaselineTick = 0, SceneLoadOk = true });
                    var barrier = transportFull.Sent.Where(x => x.SessionId == 703).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                    SendModWireMsg(hostFull, 703, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
                });
            Assert(!rejected && db.Players[fullGuest.PlayerId].HasCompletedInitialSpawn &&
                !LegacyCharacterImport.HasImported(db, fullGuest.PlayerId) && CheckpointWriter.HasSidecarRoom(db, 0),
                "guest joined normally when sidecars full, without importing a character");
        }

        // Minor 3: WAL replay of subop 59 rejects invalid belt item fields (PrefabIndex <= 0, DaysInStorage < 0, non-finite Health/Amount/ExtraValues).
        void AssertCorruptSubop59Rejected(string tag, Action<ItemRecord> corrupt)
        {
            var pId = IdentityCrypto.GenerateIdentity().PlayerId;
            var db = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
            db.GetOrCreatePlayer(pId, "CorruptWal", "");
            var dto = SampleLegacyPayload(seed: 91, emptyBelt: true);
            var badItem = new ItemRecord
            {
                ItemId = 77u, PrefabIndex = 80, OwnerPlayerId = pId, HolderPlayerId = pId,
                AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.PlayerBelt,
                SlotKey = 0, Health = 1f, Amount = 1f, DaysInStorage = 0, ExtraValues = new float[5],
            };
            corrupt(badItem);
            byte[] payloadBytes;
            using (var ms = new MemoryStream())
            using (var bw = new BinaryWriter(ms))
            {
                bw.Write((byte)59);
                bw.Write(pId.ToByteArray());
                bw.Write(false);
                bw.Write(0);
                bw.Write("AlAnkh");
                for (int i = 0; i < 4; i++) bw.Write(dto.Currencies[i]);
                bw.Write(Guid.Empty.ToByteArray());
                bw.Write(false);
                bw.Write(false);
                bw.Write(Guid.Empty.ToByteArray());
                bw.Write(false);
                bw.Write(Guid.Empty.ToByteArray());
                bw.Write((ushort)0);
                bw.Write(0);
                for (int i = 0; i < 7; i++) bw.Write(0f);
                bw.Write(false); bw.Write(0f); bw.Write(false); bw.Write(false);
                bw.Write(Guid.Empty.ToByteArray()); bw.Write((ushort)0);
                for (int i = 0; i < 7; i++) bw.Write(0f);
                bw.Write(false); bw.Write(false);
                for (int i = 0; i < 4; i++) bw.Write(0);
                bw.Write(false); bw.Write(false);
                LegacyCharacterImport.WriteWalPayload(bw, dto, db.WorldId, new[] { badItem });
                payloadBytes = ms.ToArray();
            }
            var rec = new WalRecord { OperationId = 1, OpKind = (ushort)WalOpKind.CrewMutation, PlayerId = pId, Facts = payloadBytes };
            var engine = new EconomyEngine(db, new ReceiptCache(), isSingleCrewMode: false, readOnlyMode: true);
            bool threw = false;
            try { engine.ApplyWalReplay(rec); }
            catch (InvalidDataException) { threw = true; }
            Assert(threw, "subop 59 WAL replay rejects corrupt belt item: " + tag);
        }
        AssertCorruptSubop59Rejected("PrefabIndex<=0", it => it.PrefabIndex = 0);
        AssertCorruptSubop59Rejected("DaysInStorage<0", it => it.DaysInStorage = -1);
        AssertCorruptSubop59Rejected("NaN Health", it => it.Health = float.NaN);
        AssertCorruptSubop59Rejected("Inf Amount", it => it.Amount = float.PositiveInfinity);
        AssertCorruptSubop59Rejected("NaN ExtraValues", it => it.ExtraValues[2] = float.NaN);

        // Minor 4: SingleCrew mode with legacyCharacter does not add region starter money to crew.Treasury and keeps legacy CurrentCurrency.
        string singleWalDir = Path.Combine(root, "t21-single-crew");
        var scGuest = IdentityCrypto.GenerateIdentity();
        var dbSingle = WorldDatabase.CreateStarterWorld(Guid.NewGuid().ToString("N"));
        dbSingle.GetOrCreatePlayerWithOptions(scGuest.PlayerId, "SingleLegacy", "", sharedTreasuryDefault: true, deferStarterGrant: true);
        var dbSingleInitial = dbSingle.CloneSnapshot();
        var scPayload = SampleLegacyPayload(seed: 95, withDebt: true, emptyBelt: false);
        scPayload.CurrentCurrency = 3;
        using (var wal = new WalJournal(singleWalDir))
        {
            wal.OpenAndScan(0, out _);
            var engine = new EconomyEngine(dbSingle, wal, new ReceiptCache(), isSingleCrewMode: true);
            Assert(engine.CompleteInitialPlayerSpawn(scGuest.PlayerId, 0, 0, Guid.Empty, 400, out _, out _, legacyCharacter: scPayload),
                "SingleCrew legacy spawn");
        }
        var scPr = dbSingle.Players[scGuest.PlayerId];
        var scCrew = dbSingle.Crews[scPr.CrewId];
        Assert(scCrew.Treasury.SequenceEqual(new[] { 0, 0, 0, 0 }),
            "SingleCrew legacy spawn does NOT add region starter money into crew.Treasury");
        Assert(scPr.Currencies.SequenceEqual(new[] { 0, 0, 0, 0 }) &&
            scPr.PersonalReserve.SequenceEqual(scPayload.Currencies),
            "SingleCrew legacy spawn stores legacy money in PersonalReserve");
        Assert(scPr.CurrentCurrency == 3, "SingleCrew legacy spawn preserves legacyCharacter.CurrentCurrency");

        using (var replayWal = new WalJournal(singleWalDir))
        {
            replayWal.OpenAndScan(0, out var records);
            Assert(records.Count == 1, "SingleCrew legacy spawn writes one WAL record");
            var replayEngine = new EconomyEngine(dbSingleInitial, replayWal, new ReceiptCache(), isSingleCrewMode: true);
            replayEngine.ApplyWalReplay(records[0]);
            var rPr = dbSingleInitial.Players[scGuest.PlayerId];
            var rCrew = dbSingleInitial.Crews[rPr.CrewId];
            Assert(rCrew.Treasury.SequenceEqual(new[] { 0, 0, 0, 0 }) &&
                rPr.PersonalReserve.SequenceEqual(scPayload.Currencies) &&
                rPr.CurrentCurrency == 3,
                "SingleCrew WAL replay reproduces exact treasury, PersonalReserve and CurrentCurrency");
        }
    }
}
