using System;
using System.IO;
using System.Linq;
using System.Collections.Generic;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Wire = SailwindCoop.Net.ModWorldOperationWire;

internal static partial class Program
{
    private const string RadioGuid = "example.sailwind.radio";
    private static ClientPrefabGroup RadioGroup(string guid = RadioGuid, ulong digest = 123) => new ClientPrefabGroup
    {
        OwnerGuid = guid, OwnerName = "Sailwind Radio", CatalogDigest = digest,
        SampleItemName = "Emerald Radio", PrefabIndices = new ushort[] { 43052, 43054 }
    };
    private static ModCapabilityEntry[] RadioCaps(string guid = RadioGuid) =>
        new[] { new ModCapabilityEntry { Guid = guid, Version = "1.0" } };

    private static void TestPrefabAdmission(string root)
    {
        var cfg = new ServerConfig { WorldId = "prefab-admission", Port = 0, ShareMods = false, ApprovedModGuids = new List<string> { RadioGuid } };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        Assert(host.PrefabAuthority.IsCatalogComplete && !host.Database.AllowsPrefab(43052), "vanilla authority");
        uint sid = 10;
        foreach (string guid in new[] { RadioGuid, "fluffyjesus.sailwind.hanginghammock", "" })
        {
            uint session = sid++;
            AuthenticateModClient(host, wire, session, IdentityCrypto.GenerateIdentity(), "Extra", null, out bool rejected,
                guid.Length == 0 ? null : RadioCaps(guid), configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup(guid) });
            Assert(rejected && wire.Disconnects.Any(d => d.SessionId == session && d.Detail.Contains("43052") &&
                d.Detail.Contains(guid)), "authenticated reject without mod check " + guid);
        }
        var identity = IdentityCrypto.GenerateIdentity();
        host.OnPeerConnected(30, "203.0.113.30:5000");
        SendModWireMsg(host, 30, new HelloExtMsg { ProtocolVersion = Protocol.Version, IdentityPubKey = identity.PublicKey, WorldId = cfg.WorldId });
        var ack = wire.Sent.Where(p => p.SessionId == 30).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single();
        SendModWireMsg(host, 30, new HelloExtMsg
        {
            ProtocolVersion = Protocol.Version, RequestedMode = 1 | HelloExtMsg.ModeFlagModCheck, PlayerName = "Extra",
            WorldId = cfg.WorldId, IdentityPubKey = identity.PublicKey, Capabilities = RadioCaps(),
            AuthSignature = IdentityCrypto.Sign(identity.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version,
                cfg.WorldId, identity.PublicKey, ack.ChallengeOrAck)), ClientPrefabGroups = new[] { RadioGroup() }
        });
        var manifest = wire.Sent.Where(p => p.SessionId == 30).Select(p => p.Msg).OfType<ModManifestMsg>().First();
        var blocked = DedicatedManifestMeta.ReadProhibitedMods(manifest.Settings);
        Assert(blocked.IsAuthoritativeComplete && blocked.Guids.Contains(RadioGuid) &&
            manifest.Settings.Any(s => s.Value.Contains("Sailwind Radio")), "actionable manifest");
        host.OnPeerDisconnected(30, "done");
        var sailor = IdentityCrypto.GenerateIdentity();
        uint net = AuthenticateModClient(host, wire, 40, sailor, "QoL", null, out bool refused, RadioCaps("example.hud"));
        Assert(!refused && net != 0, "harmless HUD");
        AuthenticateModClient(host, wire, 41, IdentityCrypto.GenerateIdentity(), "Peer", null, out refused);
        host.Tick(host.ClockMs + 500);
        var bubble = host.Clusterer.CurrentBubbles.Values.First(b => b.MemberNetIds.Contains(net));
        uint leader = net == bubble.LeaderNetId ? 40u : 41u;
        wire.Sent.Clear();
        var db = host.Database;
        var before = host.Wal.LastOperationId;
        var spawn = new SpawnObjectMsg { Kind = (byte)NetObjKind.Item, InstanceId = 777777, PrefabIndex = 43052, Revision = 1, Rot = Quaternion.identity };
        SendModWireMsg(host, leader, spawn);
        SendModWireMsg(host, leader, spawn);
        spawn.InstanceId = 0;
        SendModWireMsg(host, leader, spawn);
        spawn.InstanceId = 777777;
        Assert(!db.Items.ContainsKey(777777) && !wire.Sent.Any(p => p.Msg is SpawnObjectMsg) &&
            wire.Sent.Count(p => p.Msg is GameplayNoticeMsg) == 1, "spawn blocked before relay, notice rate limited");
        var original = TrashCrate(db, 777777, Vector3.zero);
        SendModWireMsg(host, leader, spawn);
        Assert(original.PrefabIndex == 53, "existing prefab cannot change");
        try
        {
            host.Economy.CommitItem(new ItemRecord { ItemId = 777778, PrefabIndex = 43054 }, 1);
            throw new Exception("unrecognized journal item accepted");
        }
        catch (InvalidDataException) { }
        Assert(!db.Items.ContainsKey(777778), "journal refused the unrecognized item");
        var vessel = db.Vessels.Values.First();
        vessel.StarterSetPending = true;
        Assert(host.Economy.GrantStarterItems(sailor.PlayerId, vessel.VesselId, new[] {
            new StarterItemTemplate { PrefabIndex = 53 }, new StarterItemTemplate { PrefabIndex = 43052 } }, 1) == null &&
            vessel.StarterSetPending, "starter batch rejected");
        var request = new Wire.Request { Id = Guid.NewGuid(), Created = new[] {
            new Wire.Spawn { PrefabIndex = 43052, Rot = Quaternion.identity, Amount = 1 } } };
        var reply = host.Economy.TransactModWorldOperation(host.ModApi, sailor.PlayerId, net, bubble, 99, 1, request, 1,
            () => true, _ => false, out var change);
        Assert(change == null && reply.Error.Contains("43052"), "mod operation rejection precedes recording");
        var entry = new AdminSpawnCatalogEntry { Key = "radio", Proof = "test", Kind = AdminSpawnKind.Item, NativeId = 43052 };
        var plan = new AdminSpawnPlan(entry, ItemPlacementKind.WorldShore, Guid.Empty, 0, sailor.PlayerId,
            Guid.Empty, ItemAccessMode.Personal, new[] { Vector3.zero });
        Assert(!host.Economy.CommitAdminSpawnBatch(sailor.PlayerId, Guid.NewGuid(), Guid.NewGuid(), plan, 1, out _, out _, out var error)
            && error.Contains("prefab"), "admin plan rejected");
        Assert(before == host.Wal.LastOperationId && !db.Items.Values.Any(i => i.PrefabIndex == 43052), "no unauthorized WAL or live item");

        var catalog = new ServerModCatalogSnapshot { Entries = new[] { new ModEntry { Plugins = new[] {
            new ModPlugin { Guid = RadioGuid, Version = "1.0" } } } } };
        var shared = new ServerConfig { AutoRequireSharedClientMods = true };
        var offered = new HelloExtMsg { Capabilities = RadioCaps(), ClientPrefabGroups = new[] { RadioGroup() } };
        var authority = new WorldPrefabAuthority(db, shared, host.ItemCatalog, null, host.ModCompat, catalog);
        var hudCatalog = new ServerModCatalogSnapshot { Entries = new[] { new ModEntry { Plugins = new[] {
            new ModPlugin { Guid = "example.hud", Version = "1" } } } } };
        var hud = new WorldPrefabAuthority(db, shared, host.ItemCatalog, null, host.ModCompat, hudCatalog);
        Assert(hud.Evaluate(new HelloExtMsg(), null, true) == null && hud.IsCatalogComplete, "sharing a HUD does not require installation");
        Assert(!authority.IsCatalogComplete && authority.Evaluate(offered, null) == null && !authority.IsAllowed(43052),
            "offered catalog preflight has no side effects");
        offered.Capabilities[0].Version = "1.1";
        Assert(authority.Evaluate(offered, null, true)?.Contains("mismatch") == true && !authority.IsAllowed(43052),
            "wrong first version cannot poison the auto-required catalog");
        offered.Capabilities[0].Version = "1.0";
        Assert(authority.Evaluate(offered, null, true) == null && authority.IsAllowed(43052) && authority.IsCatalogComplete,
            "auto-required owner can establish its slots");
        Assert(authority.Evaluate(new HelloExtMsg(), null) != null, "shared item mod remains required after its slots are known");
        var overrides = new ItemCatalogService();
        overrides.ExplicitPrefabs.Add(43052);
        var overrideDb = db.CloneSnapshot();
        var overrideAuthority = new WorldPrefabAuthority(overrideDb, new ServerConfig(), overrides, null, null, null);
        Assert(overrideAuthority.Evaluate(new HelloExtMsg(), null) == null, "unused override doesn't require an item");
        TrashCrate(overrideDb, 71001, Vector3.zero, prefab: 43052);
        Assert(overrideAuthority.Evaluate(new HelloExtMsg(), null)?.Contains("#43052") == true &&
            overrideAuthority.Evaluate(new HelloExtMsg { ClientPrefabGroups = new[] {
                new ClientPrefabGroup { PrefabIndices = new ushort[] { 43052 } } } }, null) == null,
            "saved override requires a live slot even if the owner cannot be identified");
        shared.AutoRequireSharedClientMods = false;
        Assert(new WorldPrefabAuthority(db, shared, host.ItemCatalog, null, host.ModCompat, catalog).Evaluate(offered, null) != null,
            "sharing a file alone does not grant world item authority");

        var strict = new ServerConfig { WorldId = "prefab-pin-first", ShareMods = false, PinFirstClientMods = true };
        var strictWire = new ModApiSmokeTransport();
        using var pinned = new WorldServerHost(Path.Combine(root, strict.WorldId), strictWire, strict);
        Assert(!pinned.PrefabAuthority.IsCatalogComplete &&
            !pinned.PrefabAuthority.NeedsSidecar(RadioCaps("com.DogEggz.sailwind.freecameraandcollision"), null),
            "no auto-trash before first pin and no slot reserved for optional-only inventory");
        AuthenticateModClient(pinned, strictWire, 50, IdentityCrypto.GenerateIdentity(), "FirstPin", null, out refused, RadioCaps(),
            configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup() });
        Assert(!refused && pinned.PrefabAuthority.IsCatalogComplete && pinned.Database.AllowsPrefab(43054) &&
            pinned.Database.Sidecars.ContainsKey(WorldPrefabAuthority.Key), "first pin establishes a durable item catalog");
        AuthenticateModClient(pinned, strictWire, 51, IdentityCrypto.GenerateIdentity(), "NextPin", null, out refused, RadioCaps(),
            configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup(digest: 55) });
        Assert(refused, "the next player cannot change the pins");

        var embedded = new ServerConfig { WorldId = "prefab-embedded", ShareMods = false,
            EmbeddedPrefabs = new[] { RadioGroup() }, EmbeddedPlugins = RadioCaps() };
        var t = new ModApiSmokeTransport();
        using var eh = new WorldServerHost(Path.Combine(root, embedded.WorldId), t, embedded) { EmbeddedOwnerPlayerId = identity.PlayerId };
        Assert(eh.PrefabAuthority.IsCatalogComplete && eh.Database.AllowsPrefab(43052) &&
            eh.Config.RequiredModGuids.Contains(RadioGuid + "@1.0") && eh.Database.Sidecars.ContainsKey(WorldPrefabAuthority.Key),
            "live embedded authority");
        AuthenticateModClient(eh, t, 51, identity, "Host", null, out refused, RadioCaps(),
            configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup(digest: 55) });
        Assert(!refused, "host not locked out");
        AuthenticateModClient(eh, t, 52, IdentityCrypto.GenerateIdentity(), "Guest", null, out refused, RadioCaps(),
            configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup(digest: 55) });
        Assert(refused, "guest catalog mismatch");
    }

    private static void TestMixedPrefabManifest(string root)
    {
        const string required = "example.missing.required";
        var cfg = new ServerConfig { WorldId = "prefab-combo", ShareMods = false, UnknownModPolicy = ServerConfig.UnknownModsRefuse,
            RequiredModGuids = new List<string> { required } };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var player = IdentityCrypto.GenerateIdentity();
        host.OnPeerConnected(60, "localhost");
        var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, IdentityPubKey = player.PublicKey, WorldId = cfg.WorldId };
        SendModWireMsg(host, 60, hello);
        var ack = wire.Sent.Select(s => s.Msg).OfType<HelloExtAckMsg>().Single();
        hello.RequestedMode = 1 | HelloExtMsg.ModeFlagModCheck;
        hello.PlayerName = "Mixed";
        hello.Capabilities = RadioCaps(RadioGuid.ToUpperInvariant());
        hello.ClientPrefabGroups = new[] { RadioGroup() };
        hello.AuthSignature = IdentityCrypto.Sign(player.PrivateKey, IdentityCrypto.BuildHelloSignaturePayload(Protocol.Version,
            cfg.WorldId, player.PublicKey, ack.ChallengeOrAck));
        SendModWireMsg(host, 60, hello);
        var manifest = wire.Sent.Select(s => s.Msg).OfType<ModManifestMsg>().First();
        var prohibited = DedicatedManifestMeta.ReadProhibitedMods(manifest.Settings);
        string problem = string.Join(" ", manifest.Settings.Select(s => s.Value));
        Assert(prohibited.IsAuthoritativeComplete && prohibited.Guids.Count == 1 &&
            string.Equals(prohibited.Guids.Single(), RadioGuid, StringComparison.OrdinalIgnoreCase) &&
            problem.Contains(required) && problem.Contains("Sailwind Radio"), "both remedies and one prohibited GUID: " + problem);
        SendModWireMsg(host, 60, new ModSyncResultMsg { Decision = ModSyncDecision.Proceed });
        Assert(wire.Disconnects.Any(d => d.SessionId == 60 && d.Detail.Contains(RadioGuid)) &&
            !host.Database.Sidecars.ContainsKey(WorldPrefabAuthority.Key), "Proceed cannot bypass refusal or seed a pin");

        ModEntry Entry(string guid) => new ModEntry { Plugins = new[] { new ModPlugin { Guid = guid } } };
        var entries = new[] { Entry(RadioGuid), Entry(required) };
        var original = new ServerModCatalogSnapshot { Entries = entries, Items = entries.Select(e => new OfferedModItem { Entry = e }).ToArray() };
        var offer = WorldServerHost.PrefabOffer(original, new HashSet<string>(StringComparer.OrdinalIgnoreCase) { RadioGuid.ToUpperInvariant() });
        Assert(offer.Entries.Single() == entries[1] && offer.Items.Single().Entry == entries[1] && original.Entries.Length == 2,
            "filtered manifest and file indices stay aligned without changing the shared snapshot");
    }

    private static void TestLatePrefabRegistration(string root)
    {
        var cfg = new ServerConfig { WorldId = "prefab-late", ShareMods = false, AccessChangesSessionOnly = true,
            RequiredModGuids = new List<string> { RadioGuid } };
        var wire = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(root, cfg.WorldId), wire, cfg);
        var db = host.Database;
        var saved = TrashCrate(db, 63003, Vector3.zero, prefab: 43052);
        var savedChild = TrashCrate(db, 63004, Vector3.zero, saved.ItemId);
        var id = IdentityCrypto.GenerateIdentity();
        AuthenticateModClient(host, wire, 61, id, "Empty", null, out bool rejected, RadioCaps());
        Assert(!rejected && !db.AllowsPrefab(43052), "empty offer does not authorize late spawns");
        Assert(db.Items[63003].Placement != ItemPlacementKind.Tombstone &&
            db.Items[63004].Placement != ItemPlacementKind.Tombstone &&
            host.PrefabAuthority.Hidden.Contains(63003) && host.PrefabAuthority.Hidden.Contains(63004),
            "an empty first inventory cannot quarantine potentially late saved items");
        void Offer(HelloExtMsg h, HelloExtAckMsg _) => h.ClientPrefabGroups = new[] { RadioGroup() };
        AuthenticateModClient(host, wire, 62, IdentityCrypto.GenerateIdentity(), "Other", null, out rejected, RadioCaps(),
            configureSignedHello: Offer);
        Assert(rejected && !db.AllowsPrefab(43052), "no expansion underneath a peer without the items");
        host.OnPeerDisconnected(61, "recheck");
        AuthenticateModClient(host, wire, 63, id, "Ready", null, out rejected, RadioCaps(), configureSignedHello: Offer);
        Assert(!rejected && db.AllowsPrefab(43052), "fresh verified login fills a formerly empty group");
        Assert(db.Items[63003].Placement != ItemPlacementKind.Tombstone &&
            db.Items[63004].ParentItemId == 63003 && !host.PrefabAuthority.Hidden.Contains(63003),
            "learned directory restores the original durable item tree");
        host.OnPeerDisconnected(63, "compatible patch");
        AuthenticateModClient(host, wire, 64, id, "Ready", null, out rejected,
            new[] { new ModCapabilityEntry { Guid = RadioGuid, Version = "1.1" } }, configureSignedHello: Offer);
        Assert(!rejected && db.AllowsPrefab(43052), "GUID-only compatible patch admission keeps the item mapping");
        var belt = TrashCrate(db, 63001, Vector3.zero, prefab: 43052);
        belt.Placement = ItemPlacementKind.PlayerBelt;
        belt.HolderPlayerId = id.PlayerId;
        db.Players[id.PlayerId].BeltItemIds[1] = belt.ItemId;
        var child = TrashCrate(db, 63002, Vector3.zero, belt.ItemId);
        cfg.RequiredModGuids.Clear();
        cfg.OrphanedPrefabPolicy = "Warn";
        wire.Sent.Clear();
        host.ExecuteAdminCommand("reload-config");
        var removed = wire.Sent.Where(s => s.SessionId == 64).Select(s => s.Msg).OfType<DespawnObjectMsg>().Select(s => s.InstanceId);
        Assert(removed.Contains(63001) && removed.Contains(63002) && !db.AllowsPrefab(43052), "Warn retires live replicas");
        var view = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(id.PlayerId, 0));
        Assert(view.Player.BeltItemIds[1] == 0 && db.Players[id.PlayerId].BeltItemIds[1] == belt.ItemId &&
            !view.Items.Any(i => i.ItemId == child.ItemId), "Warn protects the joiner's belt without destroying the stored one");
        host.OnPeerDisconnected(64, "done");
        AuthenticateModClient(host, wire, 65, IdentityCrypto.GenerateIdentity(), "Clean", null, out rejected);
        Assert(!rejected, "clean peer joins after live removal");
    }

    private static void TestPrefabLateRecovery(string root)
    {
        var cfg = new ServerConfig { WorldId = "prefab-late-recovery", ShareMods = false,
            RequiredModGuids = new List<string> { RadioGuid } };
        string dir = Path.Combine(root, cfg.WorldId);
        using (var seed = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
        {
            TrashCrate(seed.Database, 64001, Vector3.zero, prefab: 43052);
            TrashCrate(seed.Database, 64002, Vector3.zero, 64001);
        }
        var id = IdentityCrypto.GenerateIdentity();
        var wire = new ModApiSmokeTransport();
        using (var early = new WorldServerHost(dir, wire, cfg))
        {
            AuthenticateModClient(early, wire, 71, id, "Empty", null, out bool rejected, RadioCaps());
            Assert(!rejected && early.PrefabAuthority.Hidden.Contains(64001) &&
                early.Database.Items[64002].ParentItemId == 64001 && TrashEntries(early).Count == 0,
                "empty registration hides the saved tree without quarantining it");
        }
        wire = new ModApiSmokeTransport();
        using (var reopened = new WorldServerHost(dir, wire, cfg))
        {
            Assert(reopened.PrefabAuthority.Hidden.Contains(64001) && TrashEntries(reopened).Count == 0,
                "cold reopen preserves unresolved empty catalog and durable tree");
            AuthenticateModClient(reopened, wire, 72, id, "Ready", null, out bool rejected,
                new[] { new ModCapabilityEntry { Guid = RadioGuid, Version = "1.1" } },
                configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup() });
            Assert(!rejected && reopened.Database.AllowsPrefab(43052) && !reopened.PrefabAuthority.Hidden.Contains(64001) &&
                reopened.Database.Items[64002].ParentItemId == 64001, "catalog recovers original IDs after reconnect");
        }
        using (var reopened = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
        {
            var next = new HelloExtMsg { Capabilities = RadioCaps(), ClientPrefabGroups = new[] { RadioGroup() } };
            Assert(reopened.PrefabAuthority.Evaluate(next, null) == null && reopened.Database.AllowsPrefab(43052),
                "GUID-only compatible prior patch is admitted after cold reopen");
            next.ClientPrefabGroups = new[] { RadioGroup(digest: 794) };
            Assert(reopened.PrefabAuthority.Evaluate(next, null)?.Contains("mismatch") == true,
                "changed catalog still refuses");
        }
    }

    private static void TestIncompleteCatalogHiddenClosure(string root)
    {
        var cfg = new ServerConfig { WorldId = "prefab-incomplete", ShareMods = false, AccessChangesSessionOnly = true,
            OrphanedPrefabPolicy = "Warn", RequiredModGuids = new List<string> { RadioGuid + "@1.0" } };
        string dir = Path.Combine(root, cfg.WorldId);
        var wire = new ModApiSmokeTransport();
        var player = IdentityCrypto.GenerateIdentity();
        using (var host = new WorldServerHost(dir, wire, cfg))
        {
            AuthenticateModClient(host, wire, 90, player, "Leader", null, out bool rejected, RadioCaps(),
                configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup() });
            Assert(!rejected, "initial radio catalog");
            host.Tick(host.ClockMs + 500);
            var db = host.Database;
            var pos = db.Players[player.PlayerId].SupportPos;
            var box = TrashCrate(db, 65003, pos, prefab: 43052);
            var child = TrashCrate(db, 65002, pos, box.ItemId);
            var nested = TrashCrate(db, 65001, pos, child.ItemId, prefab: 43054);
            TrashCrate(db, 65000, pos, nested.ItemId);
            db.Players[player.PlayerId].BeltItemIds[1] = child.ItemId;
            var loading = host.SessionsByIdInternal[91] = new WorldClientSession { SessionId = 91, Stage = PeerJoinStage.LoadingBootstrap };
            host.SessionsByIdInternal[92] = new WorldClientSession { SessionId = 92, Stage = PeerJoinStage.WaitingCatchUpAck };
            wire.Sent.Clear();
            var before = host.Wal.LastOperationId;
            cfg.RequiredModGuids[0] = RadioGuid + "@2.0";
            host.ExecuteAdminCommand("reload-config");
            var order = new[] { 65000, 65001, 65002, 65003 };
            Assert(!host.PrefabAuthority.IsCatalogComplete && host.PrefabAuthority.Hidden.SetEquals(order.Select(i => (uint)i)),
                "version change hides even vanilla descendants before learning a new catalog");
            cfg.RequiredModGuids.Add("example.missing");
            host.ExecuteAdminCommand("reload-config");
            foreach (var peer in host.SessionsByIdInternal.Values)
            {
                var messages = peer == loading ? loading.CatchUpQueue.Select(p => p.Value) :
                    wire.Sent.Where(p => p.SessionId == peer.SessionId).Select(p => p.Msg);
                Assert(messages.OfType<DespawnObjectMsg>().Select(m => m.InstanceId).SequenceEqual(order) &&
                    peer.EvictedLiveItems?.Overlaps(host.PrefabAuthority.Hidden) != true, "one child-first removal without revival " + peer.Stage);
            }
            var view = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(player.PlayerId, 0));
            var export = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(player.PlayerId, 0, true));
            Assert(view.Player.BeltItemIds[1] == 0 && !view.Items.Any(i => host.PrefabAuthority.Hidden.Contains(i.ItemId)) &&
                export.Player.BeltItemIds[1] == child.ItemId && db.Players[player.PlayerId].BeltItemIds[1] == child.ItemId, "projection only");
            SendModWireMsg(host, 90, new ItemStateMsg { InstanceId = 65002, PrefabIndex = 53, Revision = 42, Sold = true,
                Pos = pos, Rot = Quaternion.identity, Frame = CoordFrame.World });
            SendModWireMsg(host, 90, new DespawnObjectMsg { InstanceId = 65002, Kind = (byte)NetObjKind.Item });
            Assert(child.ParentItemId == box.ItemId && child.ItemRevision == 5 && child.Placement == ItemPlacementKind.Container,
                "hidden descendants reject state and despawn");
            // Exercise the row and ancestor guards independently of the precomputed closure.
            var later = TrashCrate(db, 65008, pos, prefab: 43054);
            var laterChild = TrashCrate(db, 65009, pos, later.ItemId);
            db.Players[player.PlayerId].BeltItemIds[2] = later.ItemId;
            var updated = JoinBootstrapCodec.Decode(db.BuildJoinBootstrapRaw(player.PlayerId, 0));
            Assert(updated.Player.BeltItemIds[2] == 0 && db.Players[player.PlayerId].BeltItemIds[2] == later.ItemId,
                "existing disallowed belt row is filtered before closure refresh");
            foreach (var row in new[] { laterChild, later })
                SendModWireMsg(host, 90, new DespawnObjectMsg { InstanceId = (int)row.ItemId, Kind = (byte)NetObjKind.Item });
            Assert(later.Placement == ItemPlacementKind.WorldShore && laterChild.ParentItemId == later.ItemId &&
                laterChild.Placement == ItemPlacementKind.Container, "existing disallowed row and ancestor refuse removal");
            host.SessionsByIdInternal.Remove(91);
            host.SessionsByIdInternal.Remove(92);
            var sale = TrashCrate(db, 65004, pos, 65005, prefab: 43052);
            sale.BeforeSale = sale.Clone();
            sale.Placement = ItemPlacementKind.Tombstone;
            TrashCrate(db, 65005, pos, sale.ItemId);
            var buy = TrashCrate(db, 65006, pos, prefab: 43052);
            buy.UnpaidPurchase = true;
            var contents = TrashCrate(db, 65007, pos, buy.ItemId);
            cfg.OrphanedPrefabPolicy = "Trash";
            host.ExecuteAdminCommand("reload-config");
            Assert(host.PrefabAuthority.Hidden.IsSupersetOf(new uint[] { 65004, 65005, 65006, 65007 }) &&
                sale.BeforeSale != null && buy.UnpaidPurchase && contents.ParentItemId == buy.ItemId &&
                before == host.Wal.LastOperationId && AdminItemTrash.Read(db).Count == 0, "no mutation for cycles, sales or provisional buys");
        }
        using var cold = new WorldServerHost(dir, new NullTransport(), cfg);
        Assert(cold.PrefabAuthority.Hidden.IsSupersetOf(new uint[] { 65000, 65001, 65002, 65003, 65004, 65005 }) &&
            AdminItemTrash.Read(cold.Database).Count == 0, "incomplete cold open rebuilds closure from committed rows");
    }

    private const string HudGuid = "example.sailwind.hud";

    private static void TestConfirmedNonItemAndRemovedCatalog(string root)
    {
        VerifyBuiltInNonItemCatalog();
        var parsed = ServerConfig.FromJson("{\"ConfirmedNonItemMods\":[false,\"bad\",\"broken@\",\"bad@1@2\",\"example.sailwind.hud@1.0\"]}");
        Assert(parsed.ConfirmedNonItemModsProblem.Length != 0 && parsed.ConfirmedNonItemMods.Single() == HudGuid + "@1.0" &&
            ServerConfig.FromJson(parsed.ToJson()).ConfirmedNonItemMods.SequenceEqual(parsed.ConfirmedNonItemMods),
            "ignore malformed declarations with a warning and round-trip exact builds");
        foreach (bool cold in new[] { false, true })
        {
            var cfg = ServerConfig.FromJson(parsed.ToJson());
            cfg.WorldId = "prefab-confirmed-" + cold;
            cfg.ShareMods = false;
            cfg.RequiredModGuids = new List<string> { HudGuid + "@1.0", RadioGuid + "@1.0" };
            var wire = new ModApiSmokeTransport();
            string dir = Path.Combine(root, cfg.WorldId);
            using (var host = new WorldServerHost(dir, wire, cfg))
            {
                AuthenticateModClient(host, wire, 93, IdentityCrypto.GenerateIdentity(), "Radio", null, out bool rejected,
                    RadioCaps().Concat(RadioCaps(HudGuid)).ToArray(), configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup() });
                Assert(!rejected && host.Database.AllowsPrefab(43052), "learn radio and empty HUD");
                TrashCrate(host.Database, 65100, Vector3.zero, prefab: 43052);
                var child = TrashCrate(host.Database, 65101, Vector3.zero, 65100);
                cfg.RequiredModGuids.RemoveAt(1);
                if (!cold)
                {
                    var disk = ServerConfig.FromJson(cfg.ToJson());
                    var log = new List<string>();
                    host.LogSink = log.Add;
                    void Reload()
                    {
                        disk.Save(cfg.ResolveSavePath(dir));
                        host.ExecuteAdminCommand("reload-config");
                    }
                    void Held(string reason)
                    {
                        Reload();
                        Assert(host.PrefabAuthority.Hidden.SetEquals(new uint[] { 65100, 65101 }) &&
                            child.ParentItemId == 65100 && AdminItemTrash.Read(host.Database).Count == 0, reason);
                    }
                    disk.ConfirmedNonItemMods.Clear();
                    Held("unproven empty group");
                    Assert(log.Any(s => s.Contains(HudGuid) && s.Contains("empty catalog")), "diagnose blocking owner");
                    disk.ConfirmedNonItemMods.Add(HudGuid + "@1.1");
                    Held("other build is not confirmed");
                    disk.ConfirmedNonItemMods[0] = HudGuid + "@1.0";
                    disk.RequiredModGuids.Add(NativeContentAdmission.ImportedMapSpec(HudGuid, 123, "1.0"));
                    Held("native map contradicts a declaration");
                    disk.RequiredModGuids.RemoveAt(1);
                    disk.RequiredModGuids.Insert(0, HudGuid + "@2.0");
                    Held("conflicting DLL requirements");
                    disk.RequiredModGuids.RemoveAt(0);
                    disk.OrphanedPrefabPolicy = "Warn";
                    Held("Warn retains confirmed orphans");
                    disk.OrphanedPrefabPolicy = "Trash";
                    child.NativeSocket = NativeSocketKind.VanillaLamp;
                    Held("protected child retains the whole tree");
                    child.NativeSocket = NativeSocketKind.None;
                    var full = new AdminItemTrash.Entry { Id = Guid.NewGuid(), Rows = Enumerable.Range(1, AdminItemTrash.MaxRows - 1)
                        .Select(i => new ItemRecord { ItemId = (uint)(70000 + i), PrefabIndex = 53 }).ToArray() };
                    AdminItemTrash.Write(host.Database, new[] { full });
                    Reload();
                    Assert(AdminItemTrash.Read(host.Database).Single().Id == full.Id && host.PrefabAuthority.Hidden.Count == 2,
                        "one free slot cannot split the tree");
                    AdminItemTrash.Write(host.Database, Array.Empty<AdminItemTrash.Entry>());
                    wire.Sent.Clear();
                    Reload();
                    Reload();
                    Assert(AdminItemTrash.Read(host.Database).Single().Rows.Length == 2 &&
                        wire.Sent.Select(p => p.Msg).OfType<DespawnObjectMsg>().Select(m => m.InstanceId).SequenceEqual(new[] { 65101, 65100 }),
                        "one quarantine and one despawn per row");
                }
            }
            using var reopened = new WorldServerHost(dir, new NullTransport(), cfg);
            Assert(AdminItemTrash.Read(reopened.Database).Single().Rows.Length == 2 && reopened.PrefabAuthority.Hidden.Count == 0,
                "confirmed HUD permits one whole-tree quarantine across restart");
        }

        var embedded = new ServerConfig { WorldId = "prefab-embedded-empty", ShareMods = false, AccessChangesSessionOnly = true,
            EmbeddedPrefabs = new[] { RadioGroup() }, EmbeddedPlugins = RadioCaps() };
        using var owner = new WorldServerHost(Path.Combine(root, embedded.WorldId), new NullTransport(), embedded);
        TrashCrate(owner.Database, 65102, Vector3.zero, prefab: 43052);
        embedded.EmbeddedPrefabs = Array.Empty<ClientPrefabGroup>();
        embedded.ConfirmedNonItemMods.Add(RadioGuid + "@1.0");
        owner.ExecuteAdminCommand("reload-config");
        owner.ExecuteAdminCommand("reload-config");
        Assert(owner.PrefabAuthority.Hidden.Contains(65102) && !owner.Database.AllowsPrefab(43052) &&
            AdminItemTrash.Read(owner.Database).Count == 0, "embedded empty catalog cannot erase contrary slot evidence or grant slots");

        var unpinned = new ServerConfig { RequiredModGuids = new List<string> { HudGuid },
            ConfirmedNonItemMods = new List<string> { HudGuid + "@1.0" } };
        var apiOnly = new WorldPrefabAuthority(owner.Database, unpinned, null, null, null, null);
        var hello = new HelloExtMsg { ClientModApis = new[] { MakeModRec(HudGuid, ModRequirementPolicy.ClientOptional, version: "1.0") } };
        Assert(apiOnly.Evaluate(hello, null, commit: true) == null && apiOnly.IsCatalogComplete &&
            !apiOnly.CanQuarantine(_ => { }, Array.Empty<ModCapabilityEntry>()), "registered API version alone cannot confirm a plugin DLL");
        var withPlugin = new WorldPrefabAuthority(owner.Database, unpinned, null, null, null, null);
        hello.Capabilities = RadioCaps(HudGuid);
        Assert(withPlugin.Evaluate(hello, null, commit: true) == null && withPlugin.CanQuarantine(_ => { }, hello.Capabilities),
            "GUID-only plugin matches the operator's exact version");
        hello.Capabilities[0].Version = "1.1";
        Assert(!withPlugin.CanQuarantine(_ => { }, hello.Capabilities), "changed live DLL version invalidates the empty confirmation");
    }

    private static void VerifyBuiltInNonItemCatalog()
    {
        const string guid = "com.nandbrew.sailcollisionfix";
        const string version = "1.1.3";
        var cfg = new ServerConfig { RequiredModGuids = new List<string> { guid + "@" + version } };
        var db = new WorldDatabase();
        var authority = new WorldPrefabAuthority(db, cfg, null, null, null, null);
        var log = new List<string>();
        var hello = new HelloExtMsg { Capabilities = new[] { new ModCapabilityEntry { Guid = guid, Version = version } } };
        Assert(!authority.CanQuarantine(log.Add, hello.Capabilities), "audited build still needs a learned catalog");
        Assert(authority.Evaluate(hello, null, commit: true) == null && authority.IsCatalogComplete &&
            authority.CanQuarantine(log.Add, hello.Capabilities), "audited Sail Collision Fix 1.1.3 empty catalog does not block quarantine");
        Assert(!authority.IsAllowed(43052), "non-item proof grants no item slots");
        authority.Save();
        var reopened = new WorldPrefabAuthority(db, cfg, null, null, null, null);
        Assert(reopened.CanQuarantine(log.Add, Array.Empty<ModCapabilityEntry>()), "audited proof survives exact cached catalog reopen");
        hello.Capabilities[0].Version = "1.1.4";
        Assert(!reopened.CanQuarantine(log.Add, hello.Capabilities), "another live build contradicts the audited proof");
        var other = new WorldPrefabAuthority(new WorldDatabase(), new ServerConfig { RequiredModGuids = new List<string> { guid } }, null, null, null, null);
        Assert(other.Evaluate(hello, null, commit: true) == null && !other.CanQuarantine(log.Add, hello.Capabilities),
            "unknown version stays conservative even with same GUID");
        hello.Capabilities[0].Version = version;
        hello.ClientPrefabGroups = new[] { RadioGroup(guid) };
        Assert(reopened.CanLearnLateGroup(hello) && reopened.Evaluate(hello, null, commit: true, learnLate: true) == null &&
            reopened.IsAllowed(43052), "actual late registration supersedes audited empty proof");
        reopened.CanQuarantine(log.Add, hello.Capabilities);
        Assert(log.Any(s => s.Contains(guid) && s.Contains("reports item slots")), "contradictory actual group diagnosed");
    }

    private static void TestLateCatalogAcrossReload(string root)
    {
        var cfg = new ServerConfig { WorldId = "prefab-late-reload", ShareMods = false,
            RequiredModGuids = new List<string> { RadioGuid + "@1.0" } };
        string dir = Path.Combine(root, cfg.WorldId);
        var wire = new ModApiSmokeTransport();
        var player = IdentityCrypto.GenerateIdentity();
        using (var seed = new WorldServerHost(dir, wire, cfg))
        {
            TrashCrate(seed.Database, 65200, Vector3.zero, prefab: 43052);
            TrashCrate(seed.Database, 65201, Vector3.zero, 65200);
            AuthenticateModClient(seed, wire, 94, player, "Early", null, out bool refused, RadioCaps());
            Assert(!refused && seed.PrefabAuthority.Hidden.Contains(65201), "empty registration hides tree");
        }
        using (var first = new WorldServerHost(dir, new NullTransport(), cfg))
            Assert(first.PrefabAuthority.Hidden.Contains(65201), "first restart retains hidden tree");
        using var host = new WorldServerHost(dir, wire, cfg);
        var db = host.Database;
        var cache = db.Sidecars[WorldPrefabAuthority.Key];
        var offer = new HelloExtMsg { Capabilities = RadioCaps(), ClientPrefabGroups = new[] { RadioGroup() } };
        Assert(host.PrefabAuthority.Evaluate(offer, null, learnLate: true) == null && !db.AllowsPrefab(43052) &&
            db.Sidecars[WorldPrefabAuthority.Key] == cache && host.PrefabAuthority.Hidden.Contains(65201), "probe is read-only");
        AuthenticateModClient(host, wire, 95, player, "Empty", null, out bool rejected, RadioCaps());
        Assert(!rejected, "empty join after two restarts");
        void Offer(HelloExtMsg h, HelloExtAckMsg a) => h.ClientPrefabGroups = offer.ClientPrefabGroups;
        AuthenticateModClient(host, wire, 96, IdentityCrypto.GenerateIdentity(), "Other", null, out rejected, RadioCaps(), configureSignedHello: Offer);
        Assert(rejected && !db.AllowsPrefab(43052), "other player blocks late learning");
        host.OnPeerDisconnected(95, "ready");
        host.Checkpoints.BeforeCurrentManifestPublishForTest = () => throw new IOException("injected prefab checkpoint failure");
        AuthenticateModClient(host, wire, 97, player, "Ready", null, out rejected, RadioCaps(), configureSignedHello: Offer);
        Assert(rejected && db.AllowsPrefab(43052), "failed checkpoint rejects admission after learning");
        host.Checkpoints.BeforeCurrentManifestPublishForTest = null;
        long generation = host.Checkpoints.CurrentGeneration;
        AuthenticateModClient(host, wire, 98, player, "Retry", null, out rejected, RadioCaps(), configureSignedHello: Offer);
        Assert(!rejected && host.Checkpoints.CurrentGeneration > generation && host.PrefabAuthority.Hidden.Count == 0 &&
            db.Items[65201].ParentItemId == 65200 && AdminItemTrash.Read(db).Count == 0, "checkpoint retry restores original IDs");
        host.OnPeerDisconnected(98, "next catalog");
        cfg.RequiredModGuids.Add(HudGuid + "@1.0");
        cfg.ConfirmedNonItemMods.Add(HudGuid + "@1.0");
        cfg.AccessChangesSessionOnly = true;
        host.ExecuteAdminCommand("reload-config");
        var caps = RadioCaps().Concat(RadioCaps(HudGuid)).ToArray();
        TrashCrate(db, 65202, Vector3.zero, prefab: 43056);
        AuthenticateModClient(host, wire, 99, player, "Declared", null, out rejected, caps, configureSignedHello: Offer);
        Assert(!rejected && AdminItemTrash.Read(db).Single().Rows.Single().ItemId == 65202, "declared empty permits quarantine");
        host.OnPeerDisconnected(99, "release");
        var late = RadioGroup(HudGuid);
        late.PrefabIndices = new ushort[] { 43052 };
        offer.ClientPrefabGroups = new[] { RadioGroup(), late };
        offer.Capabilities = caps;
        var previous = host.PrefabAuthority;
        // The wire codec itself refuses duplicates across groups. Exercise the
        // authority's independent check directly, then send a vanilla claim on wire.
        Assert(previous.Evaluate(offer, null, learnLate: true)?.Contains("slot conflict") == true, "late owner cannot reuse a claimed slot");
        late.PrefabIndices = new ushort[] { 53 };
        AuthenticateModClient(host, wire, 100, player, "Conflict", null, out rejected, caps, configureSignedHello: Offer);
        Assert(rejected && host.PrefabAuthority == previous && !db.AllowsPrefab(43056), "late slot conflict leaves old authority intact");
        var log = new List<string>();
        host.LogSink = log.Add;
        late.PrefabIndices = new ushort[] { 43056 };
        AuthenticateModClient(host, wire, 101, player, "Late", null, out rejected, caps, configureSignedHello: Offer);
        Assert(!rejected && db.AllowsPrefab(43056) && log.Any(s => s.Contains(HudGuid) && s.Contains("ConfirmedNonItemMods")) &&
            db.Items[65202].Placement == ItemPlacementKind.Tombstone && AdminItemTrash.Read(db).Count == 1,
            "verified late slots override the declaration without automatic recovery or duplicate trash");
    }

    private static void TestQualifiedApiPrefabVersion(string root)
    {
        const string apiVersion = "2.1", pluginVersion = "2.1.0";
        const uint fingerprint = 0x9a8b7c6du;
        string map = NativeContentAdmission.ImportedMapSpec(RadioGuid, fingerprint, apiVersion);
        string plugin = RadioGuid + "@" + pluginVersion;
        var registration = MakeModRec(RadioGuid, ModRequirementPolicy.ClientOptional, prefabFp: fingerprint, version: apiVersion);
        registration.Flags |= NativeContentAdmission.ExactLegacyMap;
        var caps = new[] { new ModCapabilityEntry { Guid = RadioGuid, Version = pluginVersion } };
        int n = 0;
        // The native API mapping and the ordinary plugin requirement may
        // coexist, independently of config ordering.
        foreach (var requirements in new[] { new[] { map }, new[] { map, plugin }, new[] { plugin, map } })
        {
            var cfg = new ServerConfig { WorldId = "prefab-qualified-version-" + n++, ShareMods = false,
                RequiredModGuids = new List<string>(requirements) };
            string dir = Path.Combine(root, cfg.WorldId);
            var wire = new ModApiSmokeTransport();
            var identity = IdentityCrypto.GenerateIdentity();
            void Offer(HelloExtMsg h, HelloExtAckMsg a) => h.ClientPrefabGroups = new[] { RadioGroup() };
            using (var host = new WorldServerHost(dir, wire, cfg))
            {
                AuthenticateModClient(host, wire, 81, identity, "Registered Radio", new[] { registration }, out bool rejected, caps,
                    configureSignedHello: Offer);
                Assert(!rejected && host.Database.AllowsPrefab(43052) && host.PrefabAuthority.IsCatalogComplete,
                    "same validated native API map and installed DLL must admit despite distinct version strings");
            }
            wire = new ModApiSmokeTransport();
            using (var reopened = new WorldServerHost(dir, wire, cfg))
            {
                Assert(reopened.PrefabAuthority.IsCatalogComplete && reopened.Database.AllowsPrefab(43052),
                    "cold reopen preserves the API-qualified catalog version");
                var olderApi = registration.Clone(); olderApi.ModVersion = "2.0";
                AuthenticateModClient(reopened, wire, 82, identity, "Older Radio", new[] { olderApi }, out bool rejected, caps,
                    configureSignedHello: Offer);
                Assert(rejected, "different registered API version must remain incompatible");
                if (requirements.Length > 1)
                {
                    AuthenticateModClient(reopened, wire, 83, identity, "Different Plugin", new[] { registration }, out rejected,
                        new[] { new ModCapabilityEntry { Guid = RadioGuid, Version = "2.0.0" } }, configureSignedHello: Offer);
                    Assert(rejected, "explicit ordinary plugin version must remain enforced alongside the API map");
                }
                AuthenticateModClient(reopened, wire, 84, identity, "Registered Radio", new[] { registration }, out rejected, caps,
                    configureSignedHello: Offer);
                Assert(!rejected && reopened.Database.AllowsPrefab(43052), "same map and DLL rejoin after restart");
            }
        }
    }

    private static void TestPrefabReload(string root)
    {
        var invalid = ServerConfig.FromJson("{\"WorldName\":\"Keep\",\"OrphanedPrefabPolicy\":123}");
        Assert(invalid.WorldName == "Keep" && invalid.OrphanedPrefabPolicy == "Trash" &&
            invalid.OrphanedPrefabPolicyProblem.Length > 0, "invalid orphan policy keeps the rest of the configuration");
        var cfg = new ServerConfig { WorldId = "prefab-reload", ShareMods = false, AccessChangesSessionOnly = true };
        string directory = Path.Combine(root, cfg.WorldId);
        using var host = new WorldServerHost(directory, new NullTransport(), cfg);
        var db = host.Database;
        var vessel = db.Vessels.Values.First();
        var user = Guid.NewGuid();
        db.GetOrCreatePlayer(user, "Sailor", "");
        var owner = db.Players[user];
        var crate = TrashCrate(db, 61000, Vector3.zero, vessel: vessel.VesselId, prefab: 43052);
        crate.OwnerPlayerId = user;
        var child = TrashCrate(db, 61001, Vector3.zero, crate.ItemId);
        var full = new AdminItemTrash.Entry { Id = Guid.NewGuid(), Rows = Enumerable.Range(1, AdminItemTrash.MaxRows - 1)
            .Select(i => new ItemRecord { ItemId = (uint)(70000 + i), PrefabIndex = 53 }).ToArray() };
        AdminItemTrash.Write(db, new[] { full });
        host.ExecuteAdminCommand("reload-config");
        Assert(AdminItemTrash.Read(db).Single().Id == full.Id && crate.Placement == ItemPlacementKind.VesselDeck &&
            child.Placement == ItemPlacementKind.Container && host.PrefabAuthority.Hidden.SetEquals(new[] { crate.ItemId, child.ItemId }),
            "one free row cannot split a tree or evict earlier trash");
        var warning = Problem(Attention(host), crate.ItemId);
        Assert((string)warning["code"] == "item_unknown_prefab" && (string)warning["owner"] == "Sailor" &&
            Convert.ToInt32(warning["boat"]) == vessel.BoatIndex && warning["x"] != null, "unknown item has actionable context");
        AdminItemTrash.Write(db, Array.Empty<AdminItemTrash.Entry>());
        var belt = TrashCrate(db, 61002, Vector3.zero, prefab: 43054);
        belt.Placement = ItemPlacementKind.PlayerBelt;
        belt.HolderPlayerId = user;
        owner.BeltItemIds[0] = belt.ItemId;
        var hand = TrashCrate(db, 61003, Vector3.zero, prefab: 43052);
        hand.Placement = ItemPlacementKind.PlayerHand;
        hand.HolderPlayerId = user;
        var contract = new ContractRecord { ContractId = Guid.NewGuid(), CargoItemIds = new List<uint> { child.ItemId } };
        db.Contracts.Add(contract.ContractId, contract);
        child.MissionIndex = 3;
        host.ExecuteAdminCommand("reload-config");
        var entries = AdminItemTrash.Read(db);
        Assert(entries.Count == 3 && AdminItemTrash.CountRows(entries) == 4 && owner.BeltItemIds[0] == 0 &&
            contract.CargoItemIds.Count == 0 && entries.SelectMany(e => e.Rows).Any(r => r.MissionIndex == 3) &&
            new[] { crate, child, hand, belt }.All(i => i.Placement == ItemPlacementKind.Tombstone),
            "cargo references, belt and hand released without losing the saved rows");
        host.ExecuteAdminCommand("reload-config");
        Assert(AdminItemTrash.Read(db).Count == 3 && host.PrefabAuthority.Hidden.Count == 0, "idempotent cleanup");
        var sale = TrashCrate(db, 61004, Vector3.zero, prefab: 43052);
        sale.BeforeSale = sale.Clone();
        sale.Placement = ItemPlacementKind.Tombstone;
        var unpaid = TrashCrate(db, 61005, Vector3.zero, prefab: 43054);
        unpaid.UnpaidPurchase = true;
        host.ExecuteAdminCommand("reload-config");
        var saved = db.CloneCommittedSnapshot();
        Assert(host.PrefabAuthority.Hidden.Count == 0 && saved.Items[61004].Placement == ItemPlacementKind.Tombstone &&
            AdminItemTrash.Read(saved).SelectMany(e => e.Rows).Count(i => i.ItemId == 61004 && i.Placement != ItemPlacementKind.Tombstone) == 1 &&
            !AdminItemTrash.Read(saved).SelectMany(e => e.Rows).Any(i => i.ItemId == 61005),
            "unsettled sales are recoverable once and provisional purchases cannot be restored");
        var fixture = TrashCrate(db, 61006, Vector3.zero, vessel: vessel.VesselId, prefab: 43054);
        var socket = TrashCrate(db, 61007, Vector3.zero, fixture.ItemId);
        socket.NativeSocket = NativeSocketKind.VanillaLamp;
        socket.VesselId = vessel.VesselId;
        host.ExecuteAdminCommand("reload-config");
        Assert(host.PrefabAuthority.Hidden.SetEquals(new[] { fixture.ItemId, socket.ItemId }) &&
            socket.ParentItemId == fixture.ItemId && socket.NativeSocket == NativeSocketKind.VanillaLamp, "bonded tree stays intact");
        socket.NativeSocket = NativeSocketKind.None;
        for (int i = 0; i <= AdminItemTrash.MaxBatch; i++)
            TrashCrate(db, (uint)(62000 + i), Vector3.zero, prefab: 43052);
        host.ExecuteAdminCommand("reload-config");
        Assert(AdminItemTrash.Read(db).Count == 6 + AdminItemTrash.MaxBatch && host.PrefabAuthority.Hidden.Count == 0,
            "WAL batches respect the entry limit and pick up the released tree");
    }

    private static void TestPrefabRecovery(string root)
    {
        var cfg = new ServerConfig { WorldId = "prefab-recovery", ShareMods = false, RequiredModGuids = new List<string> { RadioGuid + "@1.0" } };
        string dir = Path.Combine(root, cfg.WorldId);
        using (var seed = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
        {
            TrashCrate(seed.Database, 60001, Vector3.zero, prefab: 43052);
            TrashCrate(seed.Database, 60002, Vector3.zero, 60001);
        }
        void Learn(WorldServerHost host, ModApiSmokeTransport transport)
        {
            AuthenticateModClient(host, transport, 70, IdentityCrypto.GenerateIdentity(), "First", null, out bool rejected, RadioCaps(),
                configureSignedHello: (h,a) => h.ClientPrefabGroups = new[] { RadioGroup() });
            Assert(!rejected && host.PrefabAuthority.IsCatalogComplete && host.Database.AllowsPrefab(43052) &&
                host.Database.Sidecars.ContainsKey(WorldPrefabAuthority.Key), "first valid client completes catalog");
        }
        var wire = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(dir, wire, cfg))
        {
            Assert(!host.PrefabAuthority.IsCatalogComplete && TrashEntries(host).Count == 0 &&
                host.Database.Items[60001].Placement != ItemPlacementKind.Tombstone, "no cleanup while learning");
            Learn(host, wire);
        }
        using (var host = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
        {
            Assert(host.Database.AllowsPrefab(43052) && host.PrefabAuthority.IsCatalogComplete, "reopened cached snapshot");
            Assert(host.PrefabAuthority.Evaluate(new HelloExtMsg { Capabilities = RadioCaps(), ClientPrefabGroups =
                new[] { RadioGroup(digest: 124) } }, null)?.Contains("mismatch") == true, "required digest mismatch");
            var changed = new ServerConfig { RequiredModGuids = new List<string> { RadioGuid + "@2.0" } };
            var updated = new WorldPrefabAuthority(host.Database, changed, host.ItemCatalog, null, host.ModCompat, null);
            Assert(!updated.IsCatalogComplete && !updated.IsAllowed(43052), "changed version invalidates snapshot");
            var corrupt = host.Database.CloneSnapshot();
            corrupt.Sidecars[WorldPrefabAuthority.Key] = corrupt.Sidecars[WorldPrefabAuthority.Key].Concat(new byte[] { 0 }).ToArray();
            var safe = new WorldPrefabAuthority(corrupt, cfg, host.ItemCatalog, null, host.ModCompat, null);
            Assert(safe.CacheProblem != null && !safe.IsCatalogComplete && !safe.IsAllowed(43052),
                "damaged cache grants no partial slots and defers cleanup until a verified join");
        }
        cfg.RequiredModGuids.Clear();
        cfg.OrphanedPrefabPolicy = "Warn";
        using (var host = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
        {
            var graph = ItemGraphAnalyzer.Build(host.Database, host.Ports, host.VesselCatalog, null, null);
            Assert(graph.Nodes[60001].Anomalies.Contains("item_unknown_prefab") && TrashEntries(host).Count == 0, "Warn preserves unknown");
            var data = JoinBootstrapCodec.Decode(host.Database.BuildJoinBootstrapRaw(Guid.Empty, 0));
            Assert(!data.Items.Any(i => i.ItemId == 60001 || i.ItemId == 60002), "Warn protects native bootstrap");
        }
        cfg.OrphanedPrefabPolicy = "Trash";
        using (var host = new WorldServerHost(dir, new ModApiSmokeTransport(), cfg))
        {
            var entry = AdminItemTrash.Read(host.Database).Single();
            Assert(entry.Rows.Length == 2 && entry.Rows[0].PrefabIndex == 43052 &&
                host.Database.Items[60002].Placement == ItemPlacementKind.Tombstone && !host.Database.Sidecars.ContainsKey(WorldPrefabAuthority.Key),
                "orphan subtree recovered");
            Assert(RpcError(host.RunPanelRpc(TrashRestore(entry.Id.ToString("N"), ToSunspire))).Contains("43052"), "restore blocked");
        }
        cfg.RequiredModGuids.Add(RadioGuid + "@1.0");
        wire = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(dir, wire, cfg))
        {
            Learn(host, wire);
            var entry = AdminItemTrash.Read(host.Database).Single();
            var ids = host.Economy.CommitAdminItemRestore(Guid.NewGuid().ToString("N"), "restore", 100, entry.Id,
                ItemPlacementKind.WorldShore, Guid.Empty, Vector3.zero);
            Assert(host.Database.Items[ids[0]].PrefabIndex == 43052 && host.Database.Items[ids[1]].ParentItemId == ids[0],
                "reinstalled mod restores complete tree");
        }
    }

    private static void TestHostedCatalogDedicatedReopen(string root)
    {
        const string ordinaryGuid = "example.hosted.ordinary";
        const string ordinaryVersion = "1.2.3";
        const string apiGuid = "example.hosted.nativeapi";
        const string apiRegisteredVersion = "2.1";
        const string apiPluginVersion = "2.1.0";
        const uint apiMapFingerprint = 0x0000cafeu;
        const string unusedGuid = "example.hosted.unused";
        const string contentGuid = "com.pander33.sailwind.heraldchat.content";
        const int ordinarySavedSlot = 43060, ordinarySiblingSlot = 43061;
        const int apiSavedSlot = 43070, apiSiblingSlot = 43071;
        const int contentSlot = 24640, unusedSlot = 43090;

        byte[] catalogBytes = System.Text.Encoding.UTF8.GetBytes(HeraldStarterCatalog);
        var catalog = WorldContentCatalog.Parse(catalogBytes, ItemCatalogService.Default);
        string apiMapSpec = NativeContentAdmission.ImportedMapSpec(apiGuid, apiMapFingerprint, apiRegisteredVersion);

        var ordinaryGroup = new ClientPrefabGroup
        {
            OwnerGuid = ordinaryGuid, OwnerName = "Ordinary Mod", SampleItemName = "Ordinary Box",
            CatalogDigest = 0x1122334455667788UL,
            PrefabIndices = new ushort[] { ordinarySavedSlot, ordinarySiblingSlot }
        };
        var apiGroup = new ClientPrefabGroup
        {
            OwnerGuid = apiGuid, OwnerName = "Native API Mod", SampleItemName = "API Compass",
            CatalogDigest = 0x8877665544332211UL,
            PrefabIndices = new ushort[] { apiSavedSlot, apiSiblingSlot }
        };
        var contentGroup = new ClientPrefabGroup
        {
            OwnerGuid = contentGuid, OwnerName = "Herald Content", SampleItemName = "Herald Scroll",
            CatalogDigest = 0x5555555555555555UL,
            PrefabIndices = new ushort[] { contentSlot }
        };
        var unusedGroup = new ClientPrefabGroup
        {
            OwnerGuid = unusedGuid, OwnerName = "Unused Mod", SampleItemName = "Unused Lamp",
            CatalogDigest = 0x9999999999999999UL,
            PrefabIndices = new ushort[] { unusedSlot }
        };
        var allGroups = new[] { ordinaryGroup, apiGroup, contentGroup, unusedGroup };
        var allCaps = new[]
        {
            new ModCapabilityEntry { Guid = ordinaryGuid, Version = ordinaryVersion },
            new ModCapabilityEntry { Guid = apiGuid, Version = apiPluginVersion },
            new ModCapabilityEntry { Guid = contentGuid, Version = "1.0.0" },
            new ModCapabilityEntry { Guid = unusedGuid, Version = "9.9.9" },
        };
        var savedIds = new[] { 53, ordinarySavedSlot, apiSavedSlot, contentSlot };

        // Reject malformed, mismatched, and dual-ownership maps before writing anything.
        bool rejected = false;
        try
        {
            HostedPrefabRequirementPlan.Plan(savedIds, allGroups, allCaps,
                new[] { NativeContentAdmission.ImportedMapSpec(apiGuid, 0u, apiRegisteredVersion) }, catalog, allowAnonymousLocal: true);
        }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected, "zero map fingerprint must be rejected");

        rejected = false;
        try
        {
            HostedPrefabRequirementPlan.Plan(savedIds, allGroups, allCaps,
                new[] { apiMapSpec, NativeContentAdmission.ImportedMapSpec("example.ghost.api", 0x1234u, "1.0") },
                catalog, allowAnonymousLocal: true);
        }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected, "unmatched legacy native map must be rejected");

        rejected = false;
        try
        {
            var dualGroup = new ClientPrefabGroup
            {
                OwnerGuid = "example.dual.owner", OwnerName = "Dual", SampleItemName = "Stolen Scroll",
                CatalogDigest = 77UL, PrefabIndices = new ushort[] { contentSlot }
            };
            HostedPrefabRequirementPlan.Plan(savedIds, new[] { ordinaryGroup, apiGroup, dualGroup }, allCaps,
                new[] { apiMapSpec }, catalog, allowAnonymousLocal: true);
        }
        catch (InvalidDataException) { rejected = true; }
        Assert(rejected, "World Content slot claimed by another group must be rejected");

        var plan = HostedPrefabRequirementPlan.Plan(savedIds, allGroups, allCaps, new[] { apiMapSpec }, catalog, allowAnonymousLocal: true);
        Assert(plan.IsPortable && !plan.HasAnonymousLocalSlots &&
            plan.Requirements.Length == 2 &&
            plan.Requirements.Contains(ordinaryGuid + "@" + ordinaryVersion, StringComparer.OrdinalIgnoreCase) &&
            plan.Requirements.Contains(apiMapSpec, StringComparer.OrdinalIgnoreCase) &&
            !plan.Requirements.Any(r => r.StartsWith(unusedGuid, StringComparison.OrdinalIgnoreCase)) &&
            !plan.Requirements.Any(r => r.StartsWith(contentGuid, StringComparison.OrdinalIgnoreCase)) &&
            !plan.Requirements.Contains(apiGuid + "@" + apiPluginVersion, StringComparer.OrdinalIgnoreCase) &&
            plan.SeedGroups.Length == 2 &&
            plan.SeedGroups.Single(g => g.OwnerGuid == ordinaryGuid).PrefabIndices.SequenceEqual(new ushort[] { ordinarySavedSlot, ordinarySiblingSlot }) &&
            plan.SeedGroups.Single(g => g.OwnerGuid == apiGuid).PrefabIndices.SequenceEqual(new ushort[] { apiSavedSlot, apiSiblingSlot }),
            "plan must emit full verified groups and unique requirements without duplicating API under DLL version or requiring unused/content mods");

        // Build a real Host This Game genesis with cfg + v1 sidecar + catalog + first generation.
        var ownerIdentity = IdentityCrypto.GenerateIdentity();
        Guid worldGuid = Guid.NewGuid();
        string worldId = worldGuid.ToString("N");
        var cfg = new ServerConfig
        {
            WorldId = worldId,
            WorldDirectory = ".",
            WorldName = "Hosted Catalog Reopen",
            ImportOwnerPlayerId = ownerIdentity.PlayerId,
            PauseWhenEmpty = true,
            BackupIntervalMinutes = 60,
            OrphanedPrefabPolicy = "Trash",
        };
        DedicatedGameplayPolicy.Apply(cfg);

        var db = WorldDatabase.CreateDefault(worldId);
        db.InitializeDurableCommandWorld(DedicatedWorldProfile.RequiredFeatures);
        db.WorldEpoch = 1UL;
        db.IsNewWorld = false;
        db.PersistSpawnSidecar();
        var crate = TrashCrate(db, 70100, Vector3.zero, prefab: 53);
        var ordinaryItem = TrashCrate(db, 70101, Vector3.zero, crate.ItemId, prefab: ordinarySavedSlot);
        var apiItem = TrashCrate(db, 70102, Vector3.zero, crate.ItemId, prefab: apiSavedSlot);
        var contentItem = TrashCrate(db, 70103, Vector3.zero, prefab: contentSlot);
        var pendingCrew = new CrewRecord
        {
            CrewId = Guid.NewGuid(),
            Name = "Pending import",
            JoinPolicy = CrewJoinPolicy.InviteOnly,
            IsExplicitTeam = true,
        };
        db.Crews.Add(pendingCrew.CrewId, pendingCrew);
        var ownerState = new PlayerRecord
        {
            PlayerId = ownerIdentity.PlayerId,
            SupportKind = SupportAnchorKind.Shore,
            SupportPos = new Vector3(-43645f, 3f, -44054f),
            SupportRot = Quaternion.identity,
            SupportSceneKey = "AlAnkh",
        };
        VanillaOwnerImport.Capture(db, ownerState, new List<MissionEntry>(), privateWallet: true,
            pendingAssetCrewId: pendingCrew.CrewId, openOwner: false, hostResume: true);
        EmbeddedWorldOrigin.RecordNew(db, ownerIdentity.PlayerId, IdentityCrypto.ToHex(ownerIdentity.PublicKey));
        WorldContentStarterBeltLedger.CaptureSoloEntitlements(db, ownerIdentity.PlayerId, catalog,
            new Dictionary<string, string> { ["sailwind.world-content.starter-belt." + contentGuid + ".herald-scroll"] = contentSlot.ToString() });
        HostedPrefabRequirementPlan.ApplyToGenesis(db, cfg, catalog, plan);

        Assert(db.Sidecars.ContainsKey(WorldPrefabAuthority.Key), "genesis must persist world:allowed_prefabs:v1 sidecar");
        var snapshot = db.CloneSnapshot();
        string genesisParent = Path.Combine(root, "hosted-genesis-reopen");
        Directory.CreateDirectory(genesisParent);
        string stageDir = Path.Combine(genesisParent, CheckpointWriter.WorldPackStagePrefix + worldId);
        CheckpointWriter.RequireSoloImportPathBudget(stageDir, snapshot);
        StoppedWorldPackProof.CreateReservedSoloStageDirectory(stageDir);
        File.WriteAllBytes(Path.Combine(stageDir, CheckpointWriter.WorldPackStageMarker), StoppedWorldPackCopy.NewStageFenceBytes());
        byte[] templateBytes = System.Text.Encoding.ASCII.GetBytes("hosted-template-fixture");
        var manifest = CheckpointWriter.WriteFreshSoloImportGenesisWithCatalog(stageDir, snapshot, cfg, templateBytes, catalogBytes, out string configDigest);
        Assert(manifest.Generation == 1, "expected generation 1 genesis");

        string stageConfigPath = Path.Combine(stageDir, "server.config.json");
        Assert(string.Equals(CheckpointWriter.ComputeSha256Hex(File.ReadAllBytes(stageConfigPath)), configDigest, StringComparison.OrdinalIgnoreCase),
            "written server.config.json digest must match genesis configDigest");
        Assert(File.Exists(Path.Combine(stageDir, "generations", "000001", "sidecars", "world.allowed-prefabs-v1.bin")),
            "generation 1 must materialize world.allowed-prefabs-v1.bin");

        // Copy the genesis artifacts (without offline Solo staging fence) to a standalone Dedicated directory.
        string dedicatedDir = Path.Combine(root, "dedicated-reopen-" + worldId.Substring(0, 8));
        void CopyTree(string src, string dst)
        {
            Directory.CreateDirectory(dst);
            foreach (string file in Directory.GetFiles(src))
            {
                string name = Path.GetFileName(file);
                if (name == CheckpointWriter.WorldPackStageMarker || name == "world.lock") continue;
                File.Copy(file, Path.Combine(dst, name), overwrite: true);
            }
            foreach (string sub in Directory.GetDirectories(src))
                CopyTree(sub, Path.Combine(dst, Path.GetFileName(sub)));
        }
        CopyTree(stageDir, dedicatedDir);

        var startup = PlayableWorldStartup.PrepareDedicated(Path.Combine(dedicatedDir, "server.config.json"),
            dedicatedDir, dedicatedDir, worldOnly: true);
        var wire = new ModApiSmokeTransport();
        using var dedicated = startup.Open(wire);
        // Before ANY client connects, Dedicated startup must trust the seeded v1 catalog and trash nothing.
        Assert(dedicated.Config.OrphanedPrefabPolicy == "Trash" &&
            dedicated.PrefabAuthority.IsCatalogComplete &&
            dedicated.PrefabAuthority.Hidden.Count == 0 &&
            AdminItemTrash.Read(dedicated.Database).Count == 0 &&
            dedicated.Database.AllowsPrefab(ordinarySavedSlot) &&
            dedicated.Database.AllowsPrefab(ordinarySiblingSlot) &&
            dedicated.Database.AllowsPrefab(apiSavedSlot) &&
            dedicated.Database.AllowsPrefab(apiSiblingSlot) &&
            dedicated.Database.AllowsPrefab(contentSlot) &&
            !dedicated.Database.AllowsPrefab(unusedSlot) &&
            dedicated.Database.Items[ordinaryItem.ItemId].Placement != ItemPlacementKind.Tombstone &&
            dedicated.Database.Items[apiItem.ItemId].Placement != ItemPlacementKind.Tombstone &&
            dedicated.Database.Items[contentItem.ItemId].Placement != ItemPlacementKind.Tombstone,
            "Dedicated reopen before first client must admit full ordinary, qualified API, and World Content catalogs with zero Trash");

        // Verify client admission on Dedicated: valid set passes; wrong map, wrong API version, or wrong digest fails.
        var validApiReg = MakeModRec(apiGuid, ModRequirementPolicy.ClientOptional, prefabFp: apiMapFingerprint, version: apiRegisteredVersion);
        validApiReg.Flags |= NativeContentAdmission.ExactLegacyMap | NativeContentAdmission.CatalogAware;
        var contentPkg = catalog.Mods.Values.Single().Registration;
        var validContentReg = new ModRegistrationRecord
        {
            ModGuid = contentPkg.ModGuid, DisplayName = "Herald Content", ModVersion = contentPkg.ModVersion,
            ModId = contentPkg.ModId, SchemaVersion = contentPkg.SchemaVersion, Requirement = ModRequirementPolicy.WorldCritical,
            ConfigFingerprint = contentPkg.ConfigFingerprint, PrefabFingerprint = contentPkg.PrefabFingerprint,
            Flags = ModConsumable.WorldContentRegistrationFlag | NativeContentAdmission.CatalogAware
        };
        var clientCaps = new[]
        {
            new ModCapabilityEntry { Guid = ordinaryGuid, Version = ordinaryVersion },
            new ModCapabilityEntry { Guid = apiGuid, Version = apiPluginVersion },
            new ModCapabilityEntry { Guid = contentGuid, Version = "1.0.0" },
        };
        var clientGroups = new[] { ordinaryGroup, apiGroup, contentGroup };

        void ConfigurePeer(HelloExtMsg h, ClientPrefabGroup[] groups)
        {
            h.GameBuild = "1.0.5";
            h.NativeDomains = NativeDomainContract.All;
            h.DeckCharts = true;
            h.CompleteNativeConsumption = true;
            h.SupportsInteractiveSpawn = true;
            h.NativeWaterReceiptV3 = true;
            h.CoreFeatures |= ScopedTestFeatures | HelloExtClientFeatures.NativeConsumptionV1 |
                HelloExtClientFeatures.AtomicNativeWaterV1 | HelloExtClientFeatures.ExactMoneyOffers |
                HelloExtClientFeatures.HandTransfersV1 | HelloExtClientFeatures.ScopedItemStreamsV1;
            h.ClientPrefabGroups = groups;
        }

        AuthenticateModClient(dedicated, wire, 201, ownerIdentity, "ValidDedicatedPeer",
            new[] { validApiReg, validContentReg }, out bool peerRejected, clientCaps,
            extraMode: HelloExtMsg.ModeFlagWorldContent,
            configureSignedHello: (h, _) => ConfigurePeer(h, clientGroups));
        Assert(!peerRejected, "Dedicated reopen must admit client with matching ordinary, qualified API (distinct DLL version), and World Content: " +
            string.Join(" | ", wire.Disconnects.Select(d => d.SessionId + ":" + d.Reason + ":" + d.Detail)));

        var wrongMapReg = validApiReg.Clone();
        wrongMapReg.PrefabFingerprint = 0x0000bad0u;
        AuthenticateModClient(dedicated, wire, 202, IdentityCrypto.GenerateIdentity(), "WrongMapPeer",
            new[] { wrongMapReg, validContentReg }, out peerRejected, clientCaps,
            extraMode: HelloExtMsg.ModeFlagWorldContent,
            configureSignedHello: (h, _) => ConfigurePeer(h, clientGroups));
        Assert(peerRejected, "Dedicated reopen must reject wrong native map fingerprint");

        var wrongApiVersionReg = validApiReg.Clone();
        wrongApiVersionReg.ModVersion = "2.0";
        AuthenticateModClient(dedicated, wire, 203, IdentityCrypto.GenerateIdentity(), "WrongApiVersionPeer",
            new[] { wrongApiVersionReg, validContentReg }, out peerRejected, clientCaps,
            extraMode: HelloExtMsg.ModeFlagWorldContent,
            configureSignedHello: (h, _) => ConfigurePeer(h, clientGroups));
        Assert(peerRejected, "Dedicated reopen must reject wrong registered API version");

        var wrongDigestGroup = HostedPrefabRequirementPlan.CloneGroup(ordinaryGroup);
        wrongDigestGroup.CatalogDigest ^= 1UL;
        AuthenticateModClient(dedicated, wire, 204, IdentityCrypto.GenerateIdentity(), "WrongDigestPeer",
            new[] { validApiReg, validContentReg }, out peerRejected, clientCaps,
            extraMode: HelloExtMsg.ModeFlagWorldContent,
            configureSignedHello: (h, _) => ConfigurePeer(h, new[] { wrongDigestGroup, apiGroup, contentGroup }));
        Assert(peerRejected, "Dedicated reopen must reject changed ordinary prefab catalog digest");
    }
}
