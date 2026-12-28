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
            Assert(!host.Economy.RecoverHeraldScroll(player.PlayerId, catalog, modId,
                new ModConsumable.Request { Id = Guid.NewGuid(), Op = ModConsumable.RecoverHeraldScroll,
                    PrefabIndex = 24640, ExpectedAmount = 1 }, now).Success,
                "recovery cannot bypass a paid-only Herald catalog");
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
        uint aGrant, fullItem, replacement;
        ModConsumable.Reply Recover(WorldServerHost server, ModApiSmokeTransport tx, uint session)
        {
            var request = new ModConsumable.Request { Id = Guid.NewGuid(), Op = ModConsumable.RecoverHeraldScroll,
                PrefabIndex = prefab, ExpectedAmount = 1 };
            tx.Sent.Clear();
            SendModWireMsg(server, session, new ModPacketReliableMsg
            {
                RoutingTarget = ModRoutingTarget.ToWorldServer, ModId = modId,
                MessageId = ModConsumable.RequestId, Payload = ModConsumable.Encode(request)
            });
            var packet = tx.Sent.Single(s => s.Msg is ModPacketReliableMsg m && m.MessageId == ModConsumable.ResponseId);
            var response = (ModPacketReliableMsg)packet.Msg;
            Assert(ModConsumable.TryReadWorldContent(response.Payload, out ModConsumable.Reply reply) &&
                packet.SessionId == session && response.ModId == modId && response.PeerNetId == 1 && reply.Id == request.Id,
                "private Herald recovery receipt belongs to the requesting session");
            return reply;
        }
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
                Assert(p.HasCompletedInitialSpawn && p.BeltItemIds[0] != 0 && p.BeltItemIds[1] != 0 &&
                    CoopGuideScrollPolicy.IsGuide(host.Database.Items[p.BeltItemIds[0]].PrefabIndex, host.Database.Items[p.BeltItemIds[0]].Amount) &&
                    host.Database.Items[p.BeltItemIds[1]].PrefabIndex == prefab &&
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
                    Assert(!p.HasCompletedInitialSpawn && p.BeltItemIds[0] != 0 && p.BeltItemIds[1] != 0 &&
                        CoopGuideScrollPolicy.IsGuide(host.Database.Items[p.BeltItemIds[0]].PrefabIndex, host.Database.Items[p.BeltItemIds[0]].Amount) &&
                        host.Database.Items[p.BeltItemIds[1]].PrefabIndex == prefab,
                        "actual noninteractive first baseline gets starter even while legacy initial-spawn flag is false");
                });
            uint legacyGrant = host.Database.Players[legacyFresh.PlayerId].BeltItemIds[1];
            Assert(!rejected && host.Database.Sidecars.ContainsKey(WorldContentStarterBeltLedger.Key(modId, key, legacyFresh.PlayerId)),
                "legacy authenticated first baseline receives grant");
            host.OnPeerDisconnected(86, "continue with interactive spawn");
            AuthenticateModClient(host, transport, 87, legacyFresh, "LegacyFresh", new[] { registration }, out rejected, extraMode: feature,
                configureSignedHello: (hello, _) => hello.SupportsInteractiveSpawn = true,
                finishScopedBootstrap: () => SelectAndFinish(87, legacyFresh.PlayerId, false));
            Assert(!rejected && host.Database.Players[legacyFresh.PlayerId].BeltItemIds[1] == legacyGrant &&
                host.Database.Items.Values.Count(it => it.PrefabIndex == prefab && it.HolderPlayerId == legacyFresh.PlayerId) == 1,
                "subsequent initial spawn preserves already issued item and never duplicates");
            AuthenticateModClient(host, transport, 81, a, "A", new[] { registration }, out rejected, extraMode: feature,
                beforeCatchUpAck: () =>
                {
                    Assert(host.Database.Players[a.PlayerId].BeltItemIds[1] != 0 && host.Database.Sidecars.ContainsKey(markerA),
                        "grant and entitlement committed before baseline/catchup completes");
                });
            Assert(!rejected, "first authenticated player enters content world");
            Assert(transport.Sent.Any(s => s.SessionId == 81 && s.Msg is HelloExtAckMsg ack && ack.Mode == 1 &&
                ack.EffectiveModApis.Any(e => e.ModId == modId && (e.NegotiatedFlags & ModConsumable.HeraldRecoveryFlag) != 0)),
                "server advertises recovery for the negotiated Herald starter only");
            aGrant = host.Database.Players[a.PlayerId].BeltItemIds[1];
            Assert(host.Database.Items[aGrant].PrefabIndex == prefab && host.Database.Items[aGrant].HolderPlayerId == a.PlayerId &&
                host.Database.Items[aGrant].Placement == ItemPlacementKind.PlayerBelt && host.Database.Items[aGrant].Amount == 1,
                "one item in exact player's first free belt slot");
            AuthenticateModClient(host, transport, 82, b, "B", new[] { registration }, out rejected, extraMode: feature);
            Assert(!rejected && host.Database.Players[b.PlayerId].BeltItemIds[2] == fullItem && !host.Database.Sidecars.ContainsKey(markerB),
                "full belt is not displaced or falsely marked delivered");
            host.Tick(host.ClockMs + 500);
            var full = Recover(host, transport, 82);
            Assert(!full.Success && full.Reason.Contains("slot") && !host.Database.Sidecars.ContainsKey(markerB),
                "manual recovery cannot displace an occupied belt or consume a deferred grant");
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(folder, transport, config))
        {
            Assert(host.Database.Items[aGrant].PrefabIndex == prefab &&
                host.Database.Players[a.PlayerId].BeltItemIds[1] == aGrant &&
                host.Database.Sidecars.ContainsKey(markerA), "WAL replay restores item + belt + marker together");
            // Model a subsequent legitimate drop and free-slot custody change before next admission.
            var transferred = host.Database.Items[aGrant];
            transferred.Placement = ItemPlacementKind.WorldShore;
            transferred.HolderPlayerId = Guid.Empty;
            transferred.OwnerPlayerId = b.PlayerId;
            host.Database.Players[a.PlayerId].BeltItemIds[1] = 0;
            var dropped = host.Database.Items[fullItem];
            dropped.Placement = ItemPlacementKind.WorldShore;
            dropped.HolderPlayerId = Guid.Empty;
            host.Database.Players[b.PlayerId].BeltItemIds[2] = 0;
            Assert(host.WriteEmbeddedCheckpoint() != null, "only the Guide slot was free at the checkpoint");
            uint another = host.Database.Players[b.PlayerId].BeltItemIds[4];
            var otherDropped = host.Database.Items[another];
            otherDropped.Placement = ItemPlacementKind.WorldShore;
            otherDropped.HolderPlayerId = Guid.Empty;
            host.Database.Players[b.PlayerId].BeltItemIds[4] = 0;
            AuthenticateModClient(host, transport, 83, a, "A", new[] { registration }, out bool rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
            Assert(!rejected && host.Database.Players[a.PlayerId].BeltItemIds[1] == 0 &&
                host.Database.Items.Values.Count(it => it.PrefabIndex == prefab) == 3,
                "reconnect after trade/loss cannot issue a second entitlement");
            AuthenticateModClient(host, transport, 84, b, "B", new[] { registration }, out rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
            uint bGrant = host.Database.Players[b.PlayerId].BeltItemIds[4];
            Assert(!rejected && bGrant != 0 && bGrant != aGrant && host.Database.Items[bGrant].HolderPlayerId == b.PlayerId &&
                CoopGuideScrollPolicy.IsGuide(host.Database.Items[host.Database.Players[b.PlayerId].BeltItemIds[2]].PrefabIndex,
                    host.Database.Items[host.Database.Players[b.PlayerId].BeltItemIds[2]].Amount) &&
                host.Database.Sidecars.ContainsKey(markerB), "full belt retry grants Guide in first free slot and its own content in next");
            host.Tick(host.ClockMs + 500);
            var recovered = Recover(host, transport, 83);
            replacement = recovered.GrantedId;
            Assert(recovered.Success && replacement != aGrant && recovered.Remaining == 1 &&
                host.Database.Players[a.PlayerId].BeltItemIds[1] == replacement &&
                host.Database.Items[replacement].HolderPlayerId == a.PlayerId &&
                host.Database.Items[replacement].PrefabIndex == prefab && transferred.OwnerPlayerId == b.PlayerId &&
                transferred.Placement == ItemPlacementKind.WorldShore && host.Database.Players[b.PlayerId].BeltItemIds[4] == bGrant,
                "explicit replacement goes to the requesting player and leaves the traded original alone");
            ulong beforeRetry = host.Database.LastOperationId;
            Assert(!Recover(host, transport, 83).Success && host.Database.LastOperationId == beforeRetry,
                "repeated clicks cannot add more copies while carrying the scroll");
            host.Database.Players[a.PlayerId].BeltItemIds[1] = 0;
            host.Database.Items[replacement].Placement = ItemPlacementKind.PlayerHand;
            Assert(!Recover(host, transport, 83).Success && host.Database.LastOperationId == beforeRetry,
                "holding a scroll in hand also blocks a duplicate");
            host.SimulateCrashDispose();
        }
        using (var host = new WorldServerHost(folder, new ModApiSmokeTransport(), config))
        {
            uint id = host.Database.Players[b.PlayerId].BeltItemIds[4];
            Assert(host.Database.Players[a.PlayerId].BeltItemIds[1] == replacement &&
                BitConverter.ToUInt32(host.Database.Sidecars[markerA], 0) == replacement &&
                host.Database.Items[replacement].PrefabIndex == prefab && host.Database.Items[aGrant].OwnerPlayerId == b.PlayerId,
                "replay preserves the replacement, updated receipt and old scroll together");
            Assert(host.Database.Items[id].PrefabIndex == prefab &&
                BitConverter.ToUInt32(host.Database.Sidecars[markerB], 0) == id &&
                host.Database.Items.Values.Count(it => it.OwnerPlayerId == b.PlayerId && it.PrefabIndex == 80 &&
                    it.Placement == ItemPlacementKind.WorldShore && it.HolderPlayerId == Guid.Empty) == 2,
                "replay restores starter entitlement and both displaced items");
        }
        var marker = new System.Collections.Generic.Dictionary<string, string>
        { { WorldContentStarterBeltLedger.SoloMarkerPrefix + guid + "." + key, "24640" } };
        Assert(WorldContentStarterBeltLedger.SoloImportError(marker, new[] { 80, prefab }) != null &&
            WorldContentStarterBeltLedger.SoloImportError(marker, new[] { 80 }) == null &&
            WorldContentStarterBeltLedger.SoloImportError(new System.Collections.Generic.Dictionary<string,string>(), new[] { prefab }) == null,
            "only explicitly marked existing starter content is refused on Solo import");

        VerifyMigratedStarterEntitlements(catalog, guid, key, prefab);
        VerifyStarterPlacementPreference(tempRoot, json, catalog, prefab);
        VerifyHeraldStarterPriority(tempRoot, guid, key, prefab);
    }

    private static void VerifyHeraldStarterPriority(string tempRoot, string heraldGuid, string heraldKey, int heraldPrefab)
    {
        const string otherGuid = "examples.sailwind.secondary-starter";
        // An identical product key from another mod must not acquire Herald's preference.
        const string otherKey = "herald-scroll";
        int otherPrefab = heraldPrefab - 1;
        string folder = Path.Combine(tempRoot, "starter-belt-herald-priority");
        Directory.CreateDirectory(folder);
        string Package(string guid, string key, int prefab)
        {
            string number = prefab.ToString(System.Globalization.CultureInfo.InvariantCulture);
            uint config = ModConsumable.WorldContentFingerprint(new[] { "starter-belt:" + key });
            uint prefabs = ModConsumable.WorldContentPrefabFingerprint(new[] { key + ":" + number + ":" + number + ":1" });
            return @"{""guid"":""" + guid + @""",""version"":""1.0.0"",""schema"":1,""configFingerprint"":""" +
                config.ToString("x8") + @""",""prefabFingerprint"":""" + prefabs.ToString("x8") +
                @""",""products"":[{""kind"":""item"",""key"":""" + key + @""",""boxPrefab"":" + number +
                @",""capacity"":1,""category"":""tools"",""starterBelt"":true}],""offers"":[]}";
        }
        // Write the lower prefab first too: ordering must not come from file insertion.
        string file = Path.Combine(folder, WorldContentCatalog.FileName);
        File.WriteAllText(file, @"{""schema"":3,""mods"":[" + Package(otherGuid, otherKey, otherPrefab) + "," +
            Package(heraldGuid, heraldKey, heraldPrefab) + "]}");
        var catalog = WorldContentCatalog.Read(file, ItemCatalogService.Default);
        var registrations = catalog.Mods.Values.Select(mod => mod.Registration).ToArray();
        var fresh = IdentityCrypto.GenerateIdentity();
        var limited = IdentityCrypto.GenerateIdentity();
        var issued = IdentityCrypto.GenerateIdentity();
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(folder, transport, new ServerConfig { WorldId = "starter-belt-herald-priority",
            Port = 0, UseRealStarterWorld = false, ShareMods = false, SpawnPolicy = ServerConfig.SpawnPolicyPlayerChoice });
        host.Database.IsNewWorld = false;
        PlayerRecord Player(Guid id, string name)
        {
            var player = host.Database.GetOrCreatePlayer(id, name, "");
            player.HasCompletedInitialSpawn = true;
            return player;
        }
        int PrefabAt(PlayerRecord player, int slot) => host.Database.Items[player.BeltItemIds[slot]].PrefabIndex;
        string Receipt(Guid player, string guid, string key) => WorldContentStarterBeltLedger.Key(
            ModIdHasher.ComputeModId(guid), key, player);
        void GuideAt(PlayerRecord player, int slot) => Assert(player.BeltItemIds[slot] != 0 &&
            CoopGuideScrollPolicy.IsGuide(PrefabAt(player, slot), host.Database.Items[player.BeltItemIds[slot]].Amount),
            "Guide did not receive its first free slot");
        var a = Player(fresh.PlayerId, "Fresh");
        Assert(!host.Economy.RecoverHeraldScroll(a.PlayerId, catalog, ModIdHasher.ComputeModId(otherGuid),
            new ModConsumable.Request { Id = Guid.NewGuid(), Op = ModConsumable.RecoverHeraldScroll,
                PrefabIndex = otherPrefab, ExpectedAmount = 1 }, 1).Success,
            "a different mod with the same product key cannot use Herald recovery");
        var b = Player(limited.PlayerId, "Limited");
        var c = Player(issued.PlayerId, "Issued");
        for (byte slot = 0; slot < 3; slot++)
        {
            uint id = host.Database.AllocateItemId();
            host.Database.Items.Add(id, new ItemRecord { ItemId = id, PrefabIndex = 80, HolderPlayerId = b.PlayerId,
                OwnerPlayerId = b.PlayerId, AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.PlayerBelt,
                SlotKey = slot, Health = 1, Amount = 1 });
            b.BeltItemIds[slot] = id;
        }
        // A prior release can have granted the other mod earlier. Admission must
        // never reorder or replace its issued items to make the new preference true.
        Assert(host.Economy.GrantCoopGuideBelt(c.PlayerId, 10) != null &&
            host.Economy.GrantWorldContentStarterBelt(c.PlayerId, catalog, catalog.Prefabs[otherPrefab], 11) != null &&
            host.Economy.GrantWorldContentStarterBelt(c.PlayerId, catalog, catalog.Prefabs[heraldPrefab], 12) != null,
            "existing grant fixture");
        uint[] existing = (uint[])c.BeltItemIds.Clone(), occupied = b.BeltItemIds.Take(3).ToArray();
        Assert(host.WriteEmbeddedCheckpoint() != null, "starter priority fixture");
        AuthenticateModClient(host, transport, 91, fresh, "Fresh", registrations, out bool rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
        Assert(!rejected, "fresh priority admission");
        GuideAt(a, 0);
        Assert(PrefabAt(a, 1) == heraldPrefab && PrefabAt(a, 2) == otherPrefab,
            "Herald must receive the first free slot after Guide, before the lower-ID starter");
        AuthenticateModClient(host, transport, 92, limited, "Limited", registrations, out rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
        Assert(!rejected && b.BeltItemIds.Take(3).SequenceEqual(occupied), "limited admission moved occupied belt items");
        GuideAt(b, 3);
        Assert(PrefabAt(b, 4) == heraldPrefab && host.Database.Sidecars.ContainsKey(Receipt(b.PlayerId, heraldGuid, heraldKey)) &&
            !host.Database.Sidecars.ContainsKey(Receipt(b.PlayerId, otherGuid, otherKey)),
            "last free slot after Guide belongs to Herald only; the other mod remains deferred");
        AuthenticateModClient(host, transport, 93, issued, "Issued", registrations, out rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
        Assert(!rejected && c.BeltItemIds.SequenceEqual(existing) && PrefabAt(c, 1) == otherPrefab &&
            PrefabAt(c, 2) == heraldPrefab && host.Database.Items.Values.Count(it =>
                it.HolderPlayerId == c.PlayerId && (it.PrefabIndex == heraldPrefab || it.PrefabIndex == otherPrefab)) == 2,
            "already issued starter items moved or duplicated under the new preference");
        // When an earlier space is later freed, the deferred entitlement may
        // use it without displacing Herald at the occupied tail.
        uint herald = b.BeltItemIds[4], dropped = b.BeltItemIds[1];
        host.OnPeerDisconnected(92, "free a belt slot for deferred starter fixture");
        b.BeltItemIds[1] = 0;
        host.Database.Items[dropped].Placement = ItemPlacementKind.WorldShore;
        host.Database.Items[dropped].HolderPlayerId = Guid.Empty;
        Assert(host.WriteEmbeddedCheckpoint() != null, "deferred belt fixture");
        AuthenticateModClient(host, transport, 94, limited, "Limited", registrations, out rejected, extraMode: HelloExtMsg.ModeFlagWorldContent);
        Assert(!rejected && b.BeltItemIds[4] == herald && PrefabAt(b, 1) == otherPrefab &&
            host.Database.Sidecars.ContainsKey(Receipt(b.PlayerId, otherGuid, otherKey)),
            "deferred lower-ID starter did not resume without disturbing Herald");
    }

    private static void VerifyMigratedStarterEntitlements(WorldContentCatalog catalog, string guid, string key, int prefab)
    {
        Guid owner = Guid.NewGuid(), wrongOwner = Guid.NewGuid();
        string mark = WorldContentStarterBeltLedger.SoloMarkerPrefix + guid + "." + key;
        string receipt = WorldContentStarterBeltLedger.Key(ModIdHasher.ComputeModId(guid), key, owner);
        WorldDatabase Genesis(int count)
        {
            var db = WorldDatabase.CreateDefault("starter-entitlement-import");
            VanillaOwnerImport.Capture(db, new PlayerRecord { PlayerId = owner }, Array.Empty<MissionEntry>(), privateWallet: true);
            for (int i = 0; i < count; i++)
            {
                uint id = db.AllocateItemId();
                // More than one matching record is deliberately ambiguous. A migration must
                // preserve every object's independent custody, not select or mint a new one.
                db.Items.Add(id, new ItemRecord { ItemId = id, PrefabIndex = prefab, Placement = ItemPlacementKind.WorldShore,
                    Health = .75f, Amount = 1, SceneKey = "shore:" + i, AccessMode = ItemAccessMode.Public });
            }
            return db;
        }
        foreach (bool marked in new[] { false, true })
        foreach (int count in new[] { 0, 1, 2 })
        {
            var db = Genesis(count);
            var markers = new System.Collections.Generic.Dictionary<string, string>(StringComparer.Ordinal)
                { { "other-mod-key", "unchanged" } };
            if (marked) markers.Add(mark, prefab.ToString(System.Globalization.CultureInfo.InvariantCulture));
            var itemIds = db.Items.Keys.ToArray();
            WorldContentStarterBeltLedger.CaptureSoloEntitlements(db, owner, catalog, markers);
            bool alreadyIssued = marked || count != 0;
            Assert(WorldContentStarterBeltLedger.MatchesPin(db, catalog) && db.Sidecars.ContainsKey(receipt) == alreadyIssued &&
                !db.Sidecars.ContainsKey(WorldContentStarterBeltLedger.Key(ModIdHasher.ComputeModId(guid), key, wrongOwner)),
                "entitlement is bound to the exact selected owner, even if the original instance is unknown");
            if (alreadyIssued)
                Assert(db.Sidecars[receipt].SequenceEqual(new byte[4]), "native receipt does not guess the issued instance ID");
            Assert(itemIds.SequenceEqual(db.Items.Keys) && db.Items.Values.All(item => item.Health == .75f &&
                item.Placement == ItemPlacementKind.WorldShore && item.OwnerPlayerId == Guid.Empty),
                "migration changed existing item records");
            var exported = new System.Collections.Generic.Dictionary<string, string> { { "other-mod-key", "unchanged" } };
            // Even when every matching item stays in the hosted world, the native entitlement remains.
            WorldContentStarterBeltLedger.StampSoloExport(db, owner, catalog, exported, Array.Empty<int>());
            Assert(exported.ContainsKey(mark) == alreadyIssued && exported["other-mod-key"] == "unchanged",
                "write-back dropped marker or modified other mod data");
            var next = Genesis(0);
            WorldContentStarterBeltLedger.CaptureSoloEntitlements(next, owner, catalog, exported);
            Assert(next.Sidecars.ContainsKey(receipt) == alreadyIssued, "rehosting lost the entitlement");
        }
        foreach (var invalid in new[]
        {
            new System.Collections.Generic.Dictionary<string, string> { { mark, (prefab + 1).ToString() } },
            new System.Collections.Generic.Dictionary<string, string> { { mark.ToUpperInvariant(), prefab.ToString() } },
            new System.Collections.Generic.Dictionary<string, string> { { mark + "-unknown", prefab.ToString() } },
        })
        {
            var db = Genesis(1);
            bool rejected = false;
            try { WorldContentStarterBeltLedger.CaptureSoloEntitlements(db, owner, catalog, invalid); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected && !db.Sidecars.ContainsKey(receipt) && !db.Sidecars.ContainsKey(WorldContentCatalog.PinKey),
                "conflicting or noncanonical marker accepted");
        }
        foreach (bool wrongProfile in new[] { false, true })
        {
            var db = Genesis(1);
            bool rejected = false;
            try { WorldContentStarterBeltLedger.CaptureSoloEntitlements(db, wrongProfile ? wrongOwner : owner,
                wrongProfile ? catalog : null, null); }
            catch (InvalidDataException) { rejected = true; }
            Assert(rejected && !db.Sidecars.ContainsKey(receipt), "missing catalog or wrong owner admitted");
        }
    }

    private static void VerifyStarterPlacementPreference(string tempRoot, string json, WorldContentCatalog catalog, int prefab)
    {
        string folder = Path.Combine(tempRoot, "starter-belt-placement-preference");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, WorldContentCatalog.FileName), json);
        using var host = new WorldServerHost(folder, new ModApiSmokeTransport(),
            new ServerConfig { WorldId = "starter-belt-placement-preference", Port = 0, UseRealStarterWorld = false, ShareMods = false });
        var product = catalog.Prefabs[prefab];
        foreach (string scenario in new[] { "moved guide", "occupied tail", "guide absent", "guide dropped" })
        {
            var player = host.Database.GetOrCreatePlayer(Guid.NewGuid(), scenario, "");
            if (scenario != "guide absent")
            {
                var guide = host.Economy.GrantCoopGuideBelt(player.PlayerId, 10);
                Assert(guide != null && guide.SlotKey == 0, "guide setup");
                player.BeltItemIds[0] = 0;
                if (scenario == "guide dropped")
                {
                    guide.Placement = ItemPlacementKind.WorldShore;
                    guide.HolderPlayerId = Guid.Empty;
                }
                else
                {
                    guide.SlotKey = 2;
                    player.BeltItemIds[2] = guide.ItemId;
                    uint id = host.Database.AllocateItemId();
                    host.Database.Items.Add(id, new ItemRecord { ItemId = id, PrefabIndex = 80, HolderPlayerId = player.PlayerId,
                        OwnerPlayerId = player.PlayerId, AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.PlayerBelt,
                        SlotKey = 3, Health = 1, Amount = 1 });
                    player.BeltItemIds[3] = id;
                    if (scenario == "occupied tail")
                    {
                        uint last = host.Database.AllocateItemId();
                        host.Database.Items.Add(last, new ItemRecord { ItemId = last, PrefabIndex = 80, HolderPlayerId = player.PlayerId,
                            OwnerPlayerId = player.PlayerId, AccessMode = ItemAccessMode.Personal, Placement = ItemPlacementKind.PlayerBelt,
                            SlotKey = 4, Health = 1, Amount = 1 });
                        player.BeltItemIds[4] = last;
                    }
                }
            }
            // Persist each fixture's legitimate rearrangement before issuing the next grant.
            Assert(host.WriteEmbeddedCheckpoint() != null, "placement fixture");
            uint[] before = (uint[])player.BeltItemIds.Clone();
            int expect = scenario == "moved guide" ? 4 : 0;
            var grant = host.Economy.GrantWorldContentStarterBelt(player.PlayerId, catalog, product, 11);
            Assert(grant != null && grant.SlotKey == expect &&
                before.Where((id, i) => i != expect).SequenceEqual(player.BeltItemIds.Where((id, i) => i != expect)),
                "starter placement overwrote, moved, or skipped the preferred free belt slot: " + scenario);
            Assert(host.Economy.GrantWorldContentStarterBelt(player.PlayerId, catalog, product, 12) == null,
                "the same entitlement minted twice");
        }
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
                playing.EffectiveModApis.All(a => (a.NegotiatedFlags & ModConsumable.HeraldRecoveryFlag) == 0) &&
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
