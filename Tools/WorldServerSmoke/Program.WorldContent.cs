using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

internal static partial class Program
{
    private const string WorldContentTestGuid = "examples.sailwind.lanterncrate";
    private const int WorldContentTestBox = 24570, WorldContentTestUnit = 24571, WorldContentTestCapacity = 12;
    private const string WorldContentTestOffer = "lantern-gold-rock";

    private static string WorldContentFixture(int restockMs = 120000)
    {
        uint prefab = ModConsumable.WorldContentPrefabFingerprint(new[] { "lantern-crate:24570:24571:12" });
        uint offers = ModConsumable.WorldContentFingerprint(new[] { "lantern-gold-rock:lantern-crate:0:0:80:" + restockMs });
        return @"{""schema"":1,""mods"":[{""guid"":""examples.sailwind.lanterncrate"",""version"":""1.0.0"",""schema"":1,
            ""configFingerprint"":""" + offers.ToString("x8") + @""",""prefabFingerprint"":""" + prefab.ToString("x8") + @""",
            ""products"":[{""key"":""lantern-crate"",""boxPrefab"":24570,""unitPrefab"":24571,""capacity"":12}],
            ""offers"":[{""key"":""lantern-gold-rock"",""product"":""lantern-crate"",""port"":0,""currency"":0,
            ""price"":80,""restockMs"":" + restockMs + @",""x"":-43645.439,""y"":2.797,""z"":-44054.786}]}]}";
    }

    private static void TestWorldContentSingleItem(string tempRoot)
    {
        const string guid = "com.pander33.sailwind.heraldchat.content";
        string directory = Path.Combine(tempRoot, "world-content-single-item");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, WorldContentCatalog.FileName);
        File.WriteAllText(file, @"{""schema"":2,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
            ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""f6e4c3b9"",""prefabFingerprint"":""418c2b69"",
            ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,""category"":""tools""}],
            ""offers"":[{""key"":""herald-scroll-gold-rock"",""product"":""herald-scroll"",""port"":0,""currency"":0,
            ""price"":30,""restockMs"":120000,""x"":-43645.439,""y"":2.797,""z"":-44054.786}]}]}");
        var catalog = WorldContentCatalog.Read(file, ItemCatalogService.Default);
        Assert(catalog.Offers.Count == 1 && catalog.Prefabs[24640].Kind == WorldContentCatalog.ProductKind.SingleItem,
            "shipped schema and fingerprints parse as one physical item");
        uint modId = ModIdHasher.ComputeModId(guid);
        Vector3 position = catalog.Offers[0].Position;
        var buyer = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig { WorldId = "world-content-single-item", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var request = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, PrefabIndex = 24640, ExpectedAmount = 1, OfferKey = "herald-scroll-gold-rock" };
        uint grant;
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        using (var host = new WorldServerHost(directory, new ModApiSmokeTransport(), config))
        {
            var player = host.Database.GetOrCreatePlayer(buyer.PlayerId, "Buyer", "");
            host.Economy.ResolveActiveWallet(player, out _)[0] = 100;
            Assert(host.WriteEmbeddedCheckpoint() != null, "wallet baseline");
            var result = host.Economy.TransactWorldContent(buyer.PlayerId, position, catalog, modId, request, now, out bool applied);
            grant = result.GrantedId;
            Assert(result.Success && applied && grant != 0 && result.Remaining == 1 &&
                host.Database.Items[grant].PrefabIndex == 24640 && host.Database.Items[grant].Amount == 1 &&
                host.Economy.ResolveActiveWallet(player, out _)[0] == 70,
                "same-slot item grant and single debit");
            Assert(host.Economy.TransactWorldContent(buyer.PlayerId, position, catalog, modId, request, now, out applied).GrantedId == grant && !applied,
                "receipt retry has no duplicate");
            foreach (byte op in new byte[] { 2, 3 })
                Assert(!host.Economy.TransactWorldContent(buyer.PlayerId, position, catalog, modId,
                    new ModConsumable.Request { Id = Guid.NewGuid(), Op = op, SourceId = grant, PrefabIndex = 24640, ExpectedAmount = 1 },
                    now, out applied).Success && !applied, "durable single-item cannot be consumed or split");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(directory, new ModApiSmokeTransport(), config))
        {
            Assert(host.Database.Items[grant].PrefabIndex == 24640 && host.Database.Items[grant].Amount == 1 &&
                host.Economy.ResolveActiveWallet(host.Database.Players[buyer.PlayerId], out _)[0] == 70,
                "restart restores same item and wallet");
            Assert(host.Economy.TransactWorldContent(buyer.PlayerId, position, catalog, modId, request, now, out bool applied).GrantedId == grant && !applied,
                "durable receipt prevents duplicate purchase after restart");
        }
    }
    private static void TestWorldContentStarterBelt(string tempRoot)
    {
        const string guid = "com.pander33.sailwind.heraldchat.content", key = "herald-scroll";
        const int prefab = 24640;
        string folder = Path.Combine(tempRoot, "world-content-starter-belt");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, WorldContentCatalog.FileName);
        string json = @"{""schema"":3,""mods"":[{""guid"":""com.pander33.sailwind.heraldchat.content"",
            ""version"":""1.0.0"",""schema"":1,""configFingerprint"":""418e40f0"",""prefabFingerprint"":""418c2b69"",
            ""products"":[{""kind"":""item"",""key"":""herald-scroll"",""boxPrefab"":24640,""capacity"":1,
            ""category"":""tools"",""starterBelt"":true}],""offers"":[]}]}";
        File.WriteAllText(file, json);
        var catalog = WorldContentCatalog.Read(file, ItemCatalogService.Default);
        Assert(catalog.Offers.Count == 0 && catalog.Prefabs[prefab].StarterBelt, "catalog-only starter has no buy or client claim offer");
        string invalid = Path.Combine(folder, "invalid-catalog.json");
        File.WriteAllText(invalid, json.Replace(@"""starterBelt"":true", @"""starterBelt"":""true"""));
        bool reject = false;
        try { WorldContentCatalog.Read(invalid, ItemCatalogService.Default); } catch (InvalidDataException) { reject = true; }
        Assert(reject, "catalog rejects a non-boolean starter declaration");
        File.WriteAllText(invalid, json.Replace(@"""capacity"":1", @"""capacity"":2"));
        reject = false;
        try { WorldContentCatalog.Read(invalid, ItemCatalogService.Default); } catch (InvalidDataException) { reject = true; }
        Assert(reject, "starter cannot mint multiple units");
        uint modId = ModIdHasher.ComputeModId(guid);
        var registration = catalog.Mods[modId].Registration;
        var a = IdentityCrypto.GenerateIdentity();
        var b = IdentityCrypto.GenerateIdentity();
        var denied = IdentityCrypto.GenerateIdentity();
        var fresh = IdentityCrypto.GenerateIdentity();
        var legacyFresh = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig { WorldId = "world-content-starter-belt", Port = 0, UseRealStarterWorld = false, ShareMods = false, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice };
        uint aGrant, fullItem;
        string markerA = WorldContentStarterBeltLedger.Key(modId, key, a.PlayerId);
        string markerB = WorldContentStarterBeltLedger.Key(modId, key, b.PlayerId);
        using (var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            var aState = host.Database.GetOrCreatePlayer(a.PlayerId, "A", "");
            var bState = host.Database.GetOrCreatePlayer(b.PlayerId, "B", "");
            aState.HasCompletedInitialSpawn = bState.HasCompletedInitialSpawn = true;
            host.Database.IsNewWorld = false; // actual existing-world legacy non-interactive first admission
            for (byte i = 0; i < 5; i++)
            {
                uint id = host.Database.AllocateItemId();
                host.Database.Items.Add(id, new ItemRecord { ItemId = id, PrefabIndex = 80, HolderPlayerId = b.PlayerId,
                    OwnerPlayerId = b.PlayerId, AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.PlayerBelt,
                    SlotKey = i, Health = 1, Amount = 1 });
                bState.BeltItemIds[i] = id;
            }
            fullItem = bState.BeltItemIds[2];
            Assert(host.WriteEmbeddedCheckpoint() != null, "full belt and two authenticated identities checkpoint");
            // Direct reducer must reject a product from a different/unpinned catalog.
            Assert(host.Economy.GrantWorldContentStarterBelt(a.PlayerId, null, catalog.Prefabs[prefab], 1) == null, "no unpinned grant");
            ulong beforeCapacity = host.Database.LastOperationId;
            var filled = new System.Collections.Generic.List<string>();
            while (host.Database.Sidecars.Count < CheckpointWriter.MaxSidecarEntries)
            {
                string filler = "test-starter-cap." + filled.Count;
                host.Database.Sidecars.Add(filler, new byte[1]);
                filled.Add(filler);
            }
            Assert(!WorldContentStarterBeltLedger.HasRoom(host.Database) &&
                host.Economy.GrantWorldContentStarterBelt(a.PlayerId, catalog, catalog.Prefabs[prefab], 1) == null &&
                host.Database.LastOperationId == beforeCapacity && aState.BeltItemIds[0] == 0 &&
                !host.Database.Sidecars.ContainsKey(markerA), "generation sidecar capacity defers before WAL/item mutation");
            while (host.Database.Sidecars.Count < WorldDatabase.MaxInlineSidecarEntries)
            {
                string filler = "test-starter-cap." + filled.Count;
                host.Database.Sidecars.Add(filler, new byte[1]);
                filled.Add(filler);
            }
            Assert(!WorldContentStarterBeltLedger.HasRoom(host.Database) &&
                host.Economy.GrantWorldContentStarterBelt(a.PlayerId, catalog, catalog.Prefabs[prefab], 1) == null &&
                host.Database.LastOperationId == beforeCapacity, "inline sidecar reader capacity also fails closed");
            foreach (string filler in filled) host.Database.Sidecars.Remove(filler);
            Assert(!host.ModCompat.SetCustomSidecar(markerA, new byte[4]), "plugin cannot counterfeit starter marker");
        }
        var transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, transport, config))
        {
            const byte feature = HelloExtMsg.ModeFlagWorldContent;
            AuthenticateModClient(host, transport, 80, denied, "NoContent", Array.Empty<ModRegistrationRecord>(), out bool rejected, extraMode: feature);
            Assert(rejected && !host.Database.Sidecars.ContainsKey(WorldContentStarterBeltLedger.Key(modId, key, denied.PlayerId)),
                "unnegotiated session cannot issue a grant");
            void SelectAndFinish(uint sid, Guid playerId, bool first)
            {
                var options = transport.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<SpawnOptionsMsg>().LastOrDefault();
                Assert(options != null && !host.Database.Players[playerId].HasCompletedInitialSpawn,
                    "actual fresh interactive client awaits SpawnSelect");
                if (first) Assert(!host.Database.Sidecars.ContainsKey(WorldContentStarterBeltLedger.Key(modId, key, playerId)),
                    "no item is minted before initial spawn selection");
                SendModWireMsg(host, sid, new SpawnSelectMsg { OptionId = 0, Kind = 0, Region = 0 });
                var p = host.Database.Players[playerId];
                Assert(p.HasCompletedInitialSpawn && p.BeltItemIds[0] != 0 &&
                    host.Database.Items[p.BeltItemIds[0]].PrefabIndex == prefab &&
                    transport.Sent.Any(x => x.SessionId == sid && x.Msg is JoinBootstrapBeginMsg),
                    "SpawnSelect completes then baseline starts with authoritative belt");
                SendModWireMsg(host, sid, new ClientBootstrapReadyMsg { SessionId = sid, AppliedBaselineTick = 0, SceneLoadOk = true });
                var barrier = transport.Sent.Where(x => x.SessionId == sid).Select(x => x.Msg).OfType<CatchUpBarrierMsg>().Last();
                SendModWireMsg(host, sid, new CatchUpAckMsg { SubscriptionId = barrier.SubscriptionId, LastSeq = barrier.Seq });
            }
            AuthenticateModClient(host, transport, 85, fresh, "Fresh", new[] { registration }, out rejected, extraMode: feature,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () => SelectAndFinish(85, fresh.PlayerId, true));
            Assert(!rejected && host.Database.Sidecars.ContainsKey(WorldContentStarterBeltLedger.Key(modId, key, fresh.PlayerId)),
                "brand-new authenticated modern client receives grant");
            AuthenticateModClient(host, transport, 86, legacyFresh, "LegacyFresh", new[] { registration }, out rejected, extraMode: feature,
                beforeCatchUpAck: () =>
                {
                    var p = host.Database.Players[legacyFresh.PlayerId];
                    Assert(!p.HasCompletedInitialSpawn && p.BeltItemIds[0] != 0 &&
                        host.Database.Items[p.BeltItemIds[0]].PrefabIndex == prefab,
                        "actual noninteractive first baseline gets starter even while legacy initial-spawn flag is false");
                });
            uint legacyGrant = host.Database.Players[legacyFresh.PlayerId].BeltItemIds[0];
            Assert(!rejected && host.Database.Sidecars.ContainsKey(WorldContentStarterBeltLedger.Key(modId, key, legacyFresh.PlayerId)),
                "legacy authenticated first baseline receives grant");
            host.OnPeerDisconnected(86, "continue with interactive spawn");
            AuthenticateModClient(host, transport, 87, legacyFresh, "LegacyFresh", new[] { registration }, out rejected, extraMode: feature,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () => SelectAndFinish(87, legacyFresh.PlayerId, false));
            Assert(!rejected && host.Database.Players[legacyFresh.PlayerId].BeltItemIds[0] == legacyGrant &&
                host.Database.Items.Values.Count(it => it.PrefabIndex == prefab && it.HolderPlayerId == legacyFresh.PlayerId) == 1,
                "subsequent initial spawn preserves already issued item and never duplicates");
            AuthenticateModClient(host, transport, 81, a, "A", new[] { registration }, out rejected, extraMode: feature,
                beforeCatchUpAck: () =>
                {
                    Assert(host.Database.Players[a.PlayerId].BeltItemIds[0] != 0 && host.Database.Sidecars.ContainsKey(markerA),
                        "grant and entitlement committed before baseline/catchup completes");
                });
            Assert(!rejected, "first authenticated player enters content world");
            aGrant = host.Database.Players[a.PlayerId].BeltItemIds[0];
            Assert(host.Database.Items[aGrant].PrefabIndex == prefab && host.Database.Items[aGrant].HolderPlayerId == a.PlayerId &&
                host.Database.Items[aGrant].Placement == ItemPlacementKind.PlayerBelt && host.Database.Items[aGrant].Amount == 1,
                "one item in exact player's first free belt slot");
            AuthenticateModClient(host, transport, 82, b, "B", new[] { registration }, out rejected, extraMode: feature);
            Assert(!rejected && host.Database.Players[b.PlayerId].BeltItemIds[2] == fullItem && !host.Database.Sidecars.ContainsKey(markerB),
                "full belt is not displaced or falsely marked delivered");
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, transport, config))
        {
            Assert(host.Database.Items[aGrant].PrefabIndex == prefab &&
                host.Database.Players[a.PlayerId].BeltItemIds[0] == aGrant &&
                host.Database.Sidecars.ContainsKey(markerA), "WAL replay restores item + belt + marker together");
            // Model a subsequent legitimate drop and free-slot custody change before next admission.
            var transferred = host.Database.Items[aGrant];
            transferred.Placement = ItemPlacementKind.WorldShore;
            transferred.HolderPlayerId = Guid.Empty;
            transferred.OwnerPlayerId = b.PlayerId;
            host.Database.Players[a.PlayerId].BeltItemIds[0] = 0;
            var dropped = host.Database.Items[fullItem];
            dropped.Placement = ItemPlacementKind.WorldShore;
            dropped.HolderPlayerId = Guid.Empty;
            host.Database.Players[b.PlayerId].BeltItemIds[2] = 0;
            Assert(host.WriteEmbeddedCheckpoint() != null, "drop custody saved");
            AuthenticateModClient(host, transport, 83, a, "A", new[] { registration }, out bool rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
            Assert(!rejected && host.Database.Players[a.PlayerId].BeltItemIds[0] == 0 &&
                host.Database.Items.Values.Count(it => it.PrefabIndex == prefab) == 3,
                "reconnect after trade/loss cannot issue a second entitlement");
            AuthenticateModClient(host, transport, 84, b, "B", new[] { registration }, out rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
            uint bGrant = host.Database.Players[b.PlayerId].BeltItemIds[2];
            Assert(!rejected && bGrant != 0 && bGrant != aGrant && host.Database.Items[bGrant].HolderPlayerId == b.PlayerId &&
                host.Database.Sidecars.ContainsKey(markerB), "full belt retry grants only after its own slot becomes free");
        }
        var marker = new System.Collections.Generic.Dictionary<string, string>
        { { WorldContentStarterBeltLedger.SoloMarkerPrefix + guid + "." + key, "24640" } };
        Assert(WorldContentStarterBeltLedger.SoloImportError(marker, new[] { 80, prefab }) != null &&
            WorldContentStarterBeltLedger.SoloImportError(marker, new[] { 80 }) == null &&
            WorldContentStarterBeltLedger.SoloImportError(new System.Collections.Generic.Dictionary<string,string>(), new[] { prefab }) == null,
            "only explicitly marked existing starter content is refused on Solo import");
    }
    private static void TestWorldContentCatalog(string tempRoot)
    {
        string directory = Path.Combine(tempRoot, "world-content-v1");
        Directory.CreateDirectory(directory);
        string file = Path.Combine(directory, WorldContentCatalog.FileName);
        File.WriteAllText(file, WorldContentFixture());
        var catalog = WorldContentCatalog.Read(file, ItemCatalogService.Default);
        Assert(catalog.Mods.Count == 1 && catalog.Prefabs.Count == 2 && catalog.Offers.Count == 1,
            "operator file loaded products by key");
        string invalid = Path.Combine(directory, "invalid.json");
        File.WriteAllText(invalid, WorldContentFixture(120001));
        bool rejectedCatalog = false;
        try { WorldContentCatalog.Read(invalid, ItemCatalogService.Default); }
        catch (InvalidDataException) { rejectedCatalog = true; }
        Assert(rejectedCatalog, "catalog cannot declare a restock that the shelf protocol truncates");
        File.WriteAllText(invalid, WorldContentFixture().Replace(@"""price"":80", @"""price"":90"));
        rejectedCatalog = false;
        try { WorldContentCatalog.Read(invalid, ItemCatalogService.Default); }
        catch (InvalidDataException) { rejectedCatalog = true; }
        Assert(rejectedCatalog, "actual catalog offer price must match its declared config fingerprint");

        uint modId = ModIdHasher.ComputeModId(WorldContentTestGuid);
        var registration = catalog.Mods[modId].Registration;
        var buyer = IdentityCrypto.GenerateIdentity();
        var observer = IdentityCrypto.GenerateIdentity();
        var config = new ServerConfig { WorldId = "world-content-v1", Port = 0, UseRealStarterWorld = false, ShareMods = false };
        var transport = new ModApiSmokeTransport();
        uint boxId;
        var buy = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, PrefabIndex = WorldContentTestBox,
            ExpectedAmount = WorldContentTestCapacity, OfferKey = WorldContentTestOffer };

        using (var host = new WorldServerHost(directory, transport, config))
        {
            var position = catalog.Offers[0].Position;
            const byte feature = HelloExtMsg.ModeFlagWorldContent;
            AuthenticateModClient(host, transport, 70, buyer, "OldClient", new[] { registration }, out bool rejected);
            Assert(rejected, "catalog worlds require the client feature");
            AuthenticateModClient(host, transport, 71, buyer, "MissingPackage", Array.Empty<ModRegistrationRecord>(), out rejected, extraMode: feature);
            Assert(rejected, "catalog package is required before admission");
            var unmarked = registration.Clone();
            unmarked.Flags = 0;
            AuthenticateModClient(host, transport, 75, buyer, "MissingCapability", new[] { unmarked }, out rejected, extraMode: feature);
            Assert(rejected, "approved package requires World Content declaration marker");
            var optional = MakeModRec("examples.sailwind.optional", ModRequirementPolicy.ClientOptional);
            var unapproved = MakeModRec("examples.sailwind.unapprovedcrate", ModRequirementPolicy.WorldCritical);
            unapproved.Flags = ModConsumable.WorldContentRegistrationFlag;
            AuthenticateModClient(host, transport, 76, buyer, "ExtraPackage", new[] { registration, unapproved }, out rejected, extraMode: feature);
            Assert(rejected, "additional world content package needs explicit operator approval before pins");
            Assert(!host.ModCompat.GetPinnedModApisSnapshot().Any(row => row.ModId == unapproved.ModId),
                "unapproved package never changes world pins");
            var bad = registration.Clone();
            bad.ModVersion = "1.0.1";
            AuthenticateModClient(host, transport, 72, buyer, "WrongVersion", new[] { bad }, out rejected, extraMode: feature);
            Assert(rejected, "exact operator-approved version is required");

            var buyerState = host.Database.GetOrCreatePlayer(buyer.PlayerId, "A", "");
            var observerState = host.Database.GetOrCreatePlayer(observer.PlayerId, "B", "");
            buyerState.SupportKind = observerState.SupportKind = SupportAnchorKind.Shore;
            buyerState.SupportPos = observerState.SupportPos = position;
            var first = AuthenticateModClient(host, transport, 73, buyer, "A", new[] { registration, optional }, out rejected, extraMode: feature);
            Assert(!rejected, "buyer admitted with operator catalog");
            var second = AuthenticateModClient(host, transport, 74, observer, "B", new[] { registration }, out rejected, extraMode: feature);
            Assert(!rejected, "observer admitted with operator catalog");
            var playing = transport.Sent.Where(p => p.SessionId == 73).Select(p => p.Msg).OfType<HelloExtAckMsg>().Single(a => a.Mode == 1);
            Assert((playing.ServerFlags & (uint)HelloExtServerFlags.WorldContent) != 0 &&
                playing.EffectiveModApis.Any(a => a.ModId == modId && (a.NegotiatedFlags & ModConsumable.WorldContentNegotiatedFlag) != 0),
                "client sees both feature and per-mod capability");
            SendModWireMsg(host, 73, new PlayerStateMsg { NetId = first, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            SendModWireMsg(host, 74, new PlayerStateMsg { NetId = second, Frame = CoordFrame.World, Pos = position, Rot = Quaternion.identity });
            host.Tick(host.ClockMs + 500L);
            host.Economy.ResolveActiveWallet(buyerState, out _)[0] = 250;
            host.Economy.ResolveActiveWallet(observerState, out _)[0] = 250;
            Assert(host.WriteEmbeddedCheckpoint() != null, "wallet baseline before journaled commerce");

            ModConsumable.Reply Submit(uint session, ModConsumable.Request request)
            {
                transport.Sent.Clear();
                SendModWireMsg(host, session, new ModPacketReliableMsg
                {
                    RoutingTarget = ModRoutingTarget.ToWorldServer,
                    ModId = modId, MessageId = ModConsumable.RequestId,
                    Payload = ModConsumable.Encode(request)
                });
                var packet = transport.Sent.Where(s => s.SessionId == session).Select(s => s.Msg)
                    .OfType<ModPacketReliableMsg>().Single(m => m.MessageId == ModConsumable.ResponseId);
                Assert(ModConsumable.TryReadWorldContent(packet.Payload, out ModConsumable.Reply reply) && packet.PeerNetId == 1 &&
                    reply.Id == request.Id && packet.ModId == modId, "world content receipt is scoped to the requester");
                return reply;
            }

            var bought = Submit(73, buy);
            boxId = bought.GrantedId;
            Assert(bought.Success && bought.Remaining == 12 && boxId > 0 &&
                host.Economy.ResolveActiveWallet(buyerState, out _)[0] == 170 &&
                transport.Sent.Any(s => s.SessionId == 73 && s.Msg is ShopTakenMsg) &&
                transport.Sent.Any(s => s.SessionId == 74 && s.Msg is SpawnObjectMsg obj && obj.InstanceId == boxId && obj.Amount == 12),
                "paid grant and same shelf state for two players");
            Assert(Submit(73, buy).GrantedId == boxId && !transport.Sent.Any(s => s.SessionId == 74),
                "retry has no additional grant or side effect");
            var secondBuy = new ModConsumable.Request { Id = Guid.NewGuid(), Op = 1, PrefabIndex = WorldContentTestBox,
                ExpectedAmount = WorldContentTestCapacity, OfferKey = WorldContentTestOffer };
            Assert(!Submit(74, secondBuy).Success && host.Economy.ResolveActiveWallet(observerState, out _)[0] == 250,
                "same shelf is unavailable to the next buyer without a debit");
            var bubble = host.Clusterer.CurrentBubbles.Values.Single(x => x.MemberNetIds.Contains(first));
            uint leader = bubble.LeaderNetId == first ? 73u : 74u;
            SendModWireMsg(host, leader, new ItemStateMsg { InstanceId = (int)boxId, Revision = 2,
                PrefabIndex = WorldContentTestBox, Amount = 12, Sold = true, Health = 1, Frame = CoordFrame.World,
                Pos = position, Rot = Quaternion.identity });
            var unit = Submit(74, new ModConsumable.Request { Id = Guid.NewGuid(), Op = 2, SourceId = boxId,
                PrefabIndex = WorldContentTestBox, ExpectedAmount = 12 });
            Assert(unit.Success && unit.Remaining == 11 && host.Database.Items[unit.GrantedId].PrefabIndex == WorldContentTestUnit,
                "non-owner can take one correct unit");
            Assert(Submit(74, new ModConsumable.Request { Id = Guid.NewGuid(), Op = 3, SourceId = unit.GrantedId,
                PrefabIndex = WorldContentTestUnit, ExpectedAmount = 1 }).Success &&
                host.Database.Items[unit.GrantedId].Placement == ItemPlacementKind.Tombstone, "consumption is authoritative");
            host.SimulateCrashDispose();
        }
        using (var reopened = new WorldServerHost(directory, new ModApiSmokeTransport(), config))
        {
            Assert(reopened.Database.Items[boxId].Amount == 11 &&
                reopened.Economy.ResolveActiveWallet(reopened.Database.Players[buyer.PlayerId], out _)[0] == 170 &&
                reopened.Economy.PendingWorldContentShelves(catalog, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()).Length == 1,
                "journal replay restores item amount, one debit and remaining shelf cooldown");
            Assert(reopened.Economy.TransactWorldContent(buyer.PlayerId, catalog.Offers[0].Position, catalog, modId, buy,
                DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), out bool applied).GrantedId == boxId && !applied, "receipt survives restart");
        }

        using (var vanilla = new WorldServerHost(Path.Combine(tempRoot, "world-content-unconfigured"), new ModApiSmokeTransport(),
            new ServerConfig { WorldId = "world-content-unconfigured", Port = 0, UseRealStarterWorld = false, ShareMods = false }))
        {
            Assert(!vanilla.ModCompat.EvaluateClientModApis(buyer.PlayerId, new[] { registration }, vanilla.Config,
                vanilla.PluginHost, true, out _, out _, out _), "cannot first-pin marked content on a server with no approved catalog");
            var legacy = MakeModRec("examples.sailwind.legacypersistent", ModRequirementPolicy.WorldCritical);
            Assert(vanilla.ModCompat.EvaluateClientModApis(buyer.PlayerId, new[] { legacy }, vanilla.Config,
                vanilla.PluginHost, true, out _, out _, out _), "unmarked legacy WorldCritical behavior is unchanged");
        }

        File.WriteAllText(file, WorldContentFixture() + "\n");
        bool changedCatalogRejected = false;
        try { using var other = new WorldServerHost(directory, new ModApiSmokeTransport(), config); }
        catch (InvalidDataException) { changedCatalogRejected = true; }
        Assert(changedCatalogRejected, "activation pins exact operator catalog bytes");
    }
}
