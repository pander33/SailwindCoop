using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;
using Row = System.Collections.Generic.Dictionary<string, object>;

internal static partial class Program
{
    // One player request of the web panel, through the same JSON text as the real file exchange.
    private static Row PanelCall(WorldServerHost host, string mode, string action, Guid player, Row target,
        string op = null, string fingerprint = null, params (string Key, object Value)[] extra)
        => host.RunPanelRpc(PanelRequest(mode, action, player, target, op, fingerprint, extra));

    private static Row PanelRequest(string mode, string action, Guid player, Row target,
        string op = null, string fingerprint = null, params (string Key, object Value)[] extra)
    {
        var req = new Row
        {
            ["version"] = 1, ["entity"] = "player", ["mode"] = mode, ["action"] = action,
            ["id"] = player.ToString("N"), ["port"] = -1,
        };
        if (target != null) req["target"] = target;
        if (op != null) req["operationId"] = op;
        if (fingerprint != null) req["fingerprint"] = fingerprint;
        foreach (var pair in extra) req[pair.Key] = pair.Value;
        return SimpleJson.ParseObject(SimpleJson.SerializeObject(req));
    }

    private static bool Blocked(Row reply, string code)
        => reply.TryGetValue("blocked", out object raw) && raw is System.Collections.IEnumerable codes &&
           codes.Cast<object>().Any(c => (string)c == code);

    private static bool IsClear(Row reply)
        => reply.TryGetValue("blocked", out object raw) && !((System.Collections.IEnumerable)raw).Cast<object>().Any();

    private static string ErrorOf(Row reply) => SimpleJson.GetString(reply, "error", "");
    private static bool Applied(Row reply) => SimpleJson.GetBool(reply, "applied", false);
    private static string NewOp() => Guid.NewGuid().ToString("N");

    private static PlayerRecord AddShorePlayer(WorldServerHost host, string name, Vector3 pos)
    {
        var player = host.Database.GetOrCreatePlayer(Guid.NewGuid(), name, "");
        player.HasCompletedInitialSpawn = true;
        Array.Clear(player.Currencies, 0, player.Currencies.Length); // no starting money
        player.SupportKind = SupportAnchorKind.Shore;
        player.SupportPos = pos;
        return player;
    }

    private static void TestPlayerMoveNearPlayer(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-move", Port = 0, DurableCommandWorld = true };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), new NullTransport(), cfg);
        var a = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        var b = AddShorePlayer(host, "Maria", EconomyEngine.MerchantAnchor(0) + new Vector3(5000, 0, 0));
        var near = new Row { ["nearPlayerId"] = b.PlayerId.ToString("N") };

        void NearestTo(Vector3 where, string what)
        {
            var reply = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
            Assert(WorldPortCatalog.FindNearestPort(where, out var port, out float distance), "fixture port");
            Assert(Convert.ToInt32(reply["portId"]) == port.PortIndex, what + ": nearest port of the target");
            Assert(Math.Abs(Convert.ToDouble(reply["distanceMeters"]) - distance) < 1000 &&
                (string)reply["distanceFrom"] == "target" && (string)reply["nearPlayer"] == b.Name, what + ": distance is shown");
            Assert(IsClear(reply), what + ": not blocked");
        }

        NearestTo(b.SupportPos, "shore");
        var preview = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        Assert((string)((Row)preview["player"])["id"] == a.PlayerId.ToString("N") && (string)preview["world"] == host.Database.WorldId,
            "preview names the moved player and the world");
        Assert(Blocked(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = a.PlayerId.ToString("N") }), "self"),
            "a player cannot be moved to themselves");
        Assert(ErrorOf(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = NewOp() })) == "invalid" &&
            ErrorOf(PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["nearPlayerId"] = "Maria" })) == "invalid",
            "unknown target player");

        // On a boat SupportPos is a point inside the hull, never a place in the world.
        var boat = host.Database.Vessels.Values.First(v => !v.IsStored);
        boat.RealPos = EconomyEngine.MerchantAnchor(1) + new Vector3(3000, 0, 0);
        b.SupportKind = SupportAnchorKind.Vessel; b.SupportVesselId = boat.VesselId;
        b.SupportBoatIndex = boat.BoatIndex; b.SupportPos = new Vector3(1, 2, 3);
        NearestTo(boat.RealPos, "boat");
        boat.IsStored = true;
        Assert(Blocked(PanelCall(host, "preview", "evacuate", a.PlayerId, near), "targetPosition"), "a stored boat gives no position");
        boat.IsStored = false;

        var plain = PanelCall(host, "preview", "evacuate", a.PlayerId, new Row { ["portId"] = 0 });
        Assert(Convert.ToInt32(plain["portId"]) == 0 && (string)plain["distanceFrom"] == "player" &&
            Convert.ToDouble(plain["distanceMeters"]) >= 0 && (string)plain["nearPlayer"] == "", "a named port shows the player's own distance");

        preview = PanelCall(host, "preview", "evacuate", a.PlayerId, near);
        string op = NewOp();
        Assert(ErrorOf(PanelCall(host, "apply", "evacuate", a.PlayerId, new Row { ["portId"] = Convert.ToInt32(preview["portId"]) },
            op, (string)preview["fingerprint"])) == "conflict", "the confirmed target is part of the fingerprint");
        Assert(Applied(PanelCall(host, "apply", "evacuate", a.PlayerId, near, op, (string)preview["fingerprint"])) &&
            a.SupportKind == SupportAnchorKind.Shore && a.LastVisitedPort == Convert.ToInt32(preview["portId"]), "moved");
    }

    private static Row Money(int currency, int delta) => new Row { ["currency"] = currency, ["delta"] = delta };

    private static void TestPlayerWallet(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet", Port = 0, DurableCommandWorld = true };
        string world = Path.Combine(tempRoot, cfg.WorldId);
        Guid id;
        using (var host = new WorldServerHost(world, new NullTransport(), cfg))
        {
            var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
            id = p.PlayerId;
            p.Currencies[1] = 100;
            Row Preview(Row target) => PanelCall(host, "preview", "wallet", id, target);

            var preview = Preview(Money(1, 50));
            Assert(Convert.ToInt32(preview["before"]) == 100 && Convert.ToInt32(preview["after"]) == 150 && IsClear(preview) &&
                !SimpleJson.GetBool(preview, "shared", true) && (string)((Row)preview["player"])["id"] == id.ToString("N") &&
                (string)preview["world"] == cfg.WorldId, "preview shows the balance before and after");
            Assert(p.Currencies[1] == 100, "a preview changes nothing");

            string op = NewOp(), print = (string)preview["fingerprint"];
            Assert(ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, 500), op, print)) == "conflict" && p.Currencies[1] == 100,
                "another amount than the confirmed one is refused");
            var applied = PanelCall(host, "apply", "wallet", id, Money(1, 50), op, print);
            Assert(Applied(applied) && Convert.ToInt32(applied["after"]) == 150 && p.Currencies[1] == 150, "money given");
            var again = PanelCall(host, "apply", "wallet", id, Money(1, 50), op, print);
            Assert(Applied(again) && (string)again["world"] == cfg.WorldId && p.Currencies[1] == 150, "a repeated request does not pay twice");
            Assert(ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, 50), op, new string('a', 64))) == "conflict", "a used operation id cannot carry another change");
            Assert(Applied(PanelCall(host, "operation", "wallet", id, null, op)), "receipt is found");

            preview = Preview(Money(1, -30));
            Assert(Applied(PanelCall(host, "apply", "wallet", id, Money(1, -30), NewOp(), (string)preview["fingerprint"])) && p.Currencies[1] == 120, "money taken");
            Assert(p.Currencies[0] == 0 && p.Currencies[2] == 0 && p.Currencies[3] == 0, "other currencies are untouched");

            var poor = Preview(Money(1, -500));
            Assert(Blocked(poor, "insufficient") &&
                ErrorOf(PanelCall(host, "apply", "wallet", id, Money(1, -500), NewOp(), (string)poor["fingerprint"])) == "conflict" && p.Currencies[1] == 120,
                "a balance never goes below zero");
            Assert(Blocked(Preview(Money(1, int.MaxValue)), "overflow"), "a balance never overflows");
            foreach (var bad in new[] { Money(1, 0), Money(4, 5), Money(-1, 5), new Row { ["delta"] = 5 }, new Row { ["currency"] = 1 }, null })
                Assert(ErrorOf(Preview(bad)) == "invalid", "incomplete or impossible request");
            Assert(ErrorOf(PanelCall(host, "preview", "wallet", Guid.NewGuid(), Money(1, 5))) == "invalid", "unknown player");
            Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint");
        }
        Assert(ErrorOf(WorldServerHost.OfflineVesselAdmin(world, cfg, PanelRequest("preview", "wallet", id, Money(1, 5)))) == "onlineOnly" &&
            ErrorOf(WorldServerHost.OfflineVesselAdmin(world, cfg, PanelRequest("apply", "wallet", id, Money(1, 5), NewOp(), "x"))) == "onlineOnly",
            "a stopped server changes no money");
    }

    private static void TestPlayerWalletStale(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet-stale", Port = 0, DurableCommandWorld = true };
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), new NullTransport(), cfg);
        var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        p.Currencies[0] = 100;
        var preview = PanelCall(host, "preview", "wallet", p.PlayerId, Money(0, 50));
        p.Currencies[0]++;
        string op = NewOp();
        Assert(ErrorOf(PanelCall(host, "apply", "wallet", p.PlayerId, Money(0, 50), op, (string)preview["fingerprint"])) == "conflict" && p.Currencies[0] == 101,
            "a balance changed after the preview is not overwritten");
        Assert(ErrorOf(PanelCall(host, "operation", "wallet", p.PlayerId, null, op)) == "unknown", "a refused change leaves no receipt");
    }

    private static void TestPlayerWalletShared(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-wallet-shared", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var mate = IdentityCrypto.GenerateIdentity();
        uint net = AuthenticateModClient(host, transport, 92, mate, "Maria", Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected && net != 0, "fixture joins");
        var online = host.Database.Players[mate.PlayerId];
        var offline = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
        var crew = host.Database.Crews[online.CrewId];
        crew.Name = "Seagull"; crew.IsExplicitTeam = true; crew.UseSharedTreasury = true; crew.Treasury[2] = 10;
        crew.MemberPlayerIds.Add(offline.PlayerId); offline.CrewId = crew.CrewId;
        offline.Currencies[2] = 7;

        var preview = PanelCall(host, "preview", "wallet", offline.PlayerId, Money(2, 40));
        Assert(SimpleJson.GetBool(preview, "shared", false) && (string)preview["crew"] == "Seagull" &&
            Convert.ToInt32(preview["before"]) == 10 && Convert.ToInt32(preview["after"]) == 50, "the shared treasury is named");
        transport.Sent.Clear();
        Assert(Applied(PanelCall(host, "apply", "wallet", offline.PlayerId, Money(2, 40), NewOp(), (string)preview["fingerprint"])), "applied");
        Assert(crew.Treasury[2] == 50 && offline.Currencies[2] == 7, "only the treasury changes");
        Assert(transport.Sent.Any(s => s.SessionId == 92 && s.Msg is WalletStateMsg w && w.Shared && w.Currency[2] == 50), "the online crewmate sees the new balance");

        // Leaving the shared treasury between preview and confirmation is another wallet.
        preview = PanelCall(host, "preview", "wallet", offline.PlayerId, Money(2, 1));
        crew.UseSharedTreasury = false; offline.Currencies[2] = 50;
        Assert(ErrorOf(PanelCall(host, "apply", "wallet", offline.PlayerId, Money(2, 1), NewOp(), (string)preview["fingerprint"])) == "conflict" &&
            offline.Currencies[2] == 50, "the wallet kind is part of the confirmation");
    }

    private static void TestPlayerWalletRestart(string tempRoot)
    {
        foreach (string mode in new[] { ServerConfig.CrewModeSoloTeams, ServerConfig.CrewModeSingleCrew })
        {
            var cfg = new ServerConfig { WorldId = "player-card-wallet-" + mode, Port = 0, DurableCommandWorld = true, CrewMode = mode };
            string world = Path.Combine(tempRoot, cfg.WorldId), op = NewOp();
            bool single = mode == ServerConfig.CrewModeSingleCrew;
            Guid id;
            int Balance(WorldServerHost host)
            {
                var player = host.Database.Players[id];
                return (single ? host.Database.Crews[player.CrewId].Treasury : player.Currencies)[0];
            }
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                var p = AddShorePlayer(host, "Ivan", EconomyEngine.MerchantAnchor(0));
                id = p.PlayerId;
                if (single)
                {
                    var crew = new CrewRecord { CrewId = Guid.NewGuid(), Name = "All", IsGlobalSingleCrew = true, LeaderPlayerId = id };
                    crew.MemberPlayerIds.Add(id); host.Database.Crews[crew.CrewId] = crew; p.CrewId = crew.CrewId;
                }
                Assert(host.WriteEmbeddedCheckpoint() != null, "checkpoint before the change");
                var preview = PanelCall(host, "preview", "wallet", id, Money(0, 150));
                Assert(SimpleJson.GetBool(preview, "shared", !single) == single, mode + ": wallet kind");
                Assert(Applied(PanelCall(host, "apply", "wallet", id, Money(0, 150), op, (string)preview["fingerprint"])) && Balance(host) == 150, mode + ": applied");
                host.SimulateCrashDispose();
            }
            using (var host = new WorldServerHost(world, new NullTransport(), cfg))
            {
                Assert(Balance(host) == 150, mode + ": the journal restores the balance once, got " + Balance(host));
                Assert(Applied(PanelCall(host, "operation", "wallet", id, null, op)), mode + ": the receipt survives");
            }
        }
    }

    private static void TestVanillaItemCatalog()
    {
        var items = VanillaItemCatalog.Items;
        Assert(VanillaItemCatalog.AssemblyHash == SailwindBuildProfile.Assembly107, "exported from the supported game build");
        Assert(items.Count > 300, "several hundred items, got " + items.Count);
        foreach (var item in items.Values)
            Assert(item.Health >= 0 && item.Amount >= 0 && item.Footprint > 0 && !float.IsInfinity(item.Health) &&
                !float.IsInfinity(item.Amount) && !float.IsInfinity(item.Footprint) && item.Name.Length > 0 && item.Category.Length > 0,
                "start values of prefab " + item.Prefab);
        using (var reader = new StreamReader(typeof(Program).Assembly.GetManifestResourceStream("SailwindCoop.Smoke.AdminNativeSpawnDefaults107")))
            foreach (string line in reader.ReadToEnd().Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string[] c = line.Split('|');
                var number = System.Globalization.CultureInfo.InvariantCulture;
                Assert(items.TryGetValue(int.Parse(c[0], number), out var item) && item.SavedId == int.Parse(c[1], number) &&
                    item.Component == c[2] && item.Health == float.Parse(c[3], number) && item.Amount == float.Parse(c[4], number),
                    "independent measurement of slot " + c[0]);
            }
        foreach (string component in new[] { "ShipItemCompass", "ShipItemLight", "ShipItemHammer", "ShipItemCrate", "ShipItemFishingRod", "ShipItemStove" })
            Assert(items.Values.Any(i => i.Component == component), component + " is in the catalog");

        var db = WorldDatabase.CreateDefault("vanilla-item-catalog");
        AdminSpawnCatalogEntry[] Build(System.Collections.Generic.IReadOnlyDictionary<int, ItemTemplate> vanilla, WorldContentCatalog content = null)
            => AdminSpawnCatalog.Build(new ItemCatalogService(), db, content, true, true, nativeMeals: true, vanilla: vanilla);
        var rows = Build(items);
        Assert(rows.Select(r => r.Key).Distinct().Count() == rows.Length, "keys are unique");
        Assert(!rows.Any(r => r.Key.StartsWith("inspect:") && items.ContainsKey(r.NativeId)), "no second, blocked row for an exported item");
        foreach (var item in items.Values)
        {
            var own = rows.Where(r => r.NativeId == item.Prefab).ToArray();
            Assert(own.Length > 0 && own.Any(r => r.CanSpawn) == (item.SavedId == item.Prefab), "prefab " + item.Prefab + " can be given");
            Assert(own.All(r => r.Footprint == item.Footprint && r.Category == item.Category && r.Label.Contains(item.Name)), "row facts of prefab " + item.Prefab);
        }
        AdminSpawnCatalogEntry Row(string key) => rows.Single(r => r.Key == key);
        Assert(Row("vanilla:oakum").CanSpawn && Row("vanilla:oakum").Amount == 200f, "a named row stays");
        Assert(Row("vanilla:empty-bottle-10").Health == 0f && Row("vanilla:empty-bottle-10").Label.StartsWith("Empty native bottle") &&
            Row("vanilla:full-bottle-10").Health == 60f && Row("vanilla:full-bottle-10").Amount == 1f && Row("vanilla:full-bottle-10").CanSpawn,
            "a bottle can be given empty or full");
        Assert(!rows.Single(r => r.Key == "vanilla:full-bottle-59").CanSpawn, "slot 59 saves as another prefab");
        Assert(rows.Where(r => r.Key.StartsWith("vanilla:item-") || r.Key.StartsWith("vanilla:full-")).All(r => r.Provider == "game"),
            "the object editor still finds exactly one 'vanilla' row for a prefab");
        AdminSpawnWire.EncodeListReply(rows.Length, rows.Where(r => r.Provider == "game").Take(AdminSpawnWire.PageSize).ToArray());

        var extras = new ItemTemplate { Prefab = 300, SavedId = 300, Component = "ShipItemSoup", Name = "pot", Category = "furniture", Footprint = 3f, HasExtras = true };
        var medium = new ItemTemplate { Prefab = 301, SavedId = 301, Component = "ShipItem", Name = "table", Category = "furniture", Footprint = 2f };
        var made = Build(new System.Collections.Generic.Dictionary<int, ItemTemplate> { [300] = extras, [301] = medium });
        Assert(made.Single(r => r.NativeId == 300).BlockedReason == "Start state is not known.", "unknown extra state is blocked");
        Assert(made.Single(r => r.NativeId == 300).MaxCount == 1 && made.Single(r => r.NativeId == 301).MaxCount == 4 && Row("vanilla:oakum").MaxCount == 10,
            "large items are given in smaller numbers");

        var content = new WorldContentCatalog { Digest = new byte[32] };
        content.Prefabs.Add(301, new WorldContentCatalog.Product { Key = "x", Box = 301, Unit = 301, Mod = new WorldContentCatalog.ModPackage {
            Registration = new ModRegistrationRecord { ModId = 5, ModGuid = "org.test", ModVersion = "1" } } });
        Assert(!Build(new System.Collections.Generic.Dictionary<int, ItemTemplate> { [301] = medium }, content).Single(r => r.Key == "vanilla:item-301").CanSpawn,
            "a slot of a content pack is not given as the vanilla item");
    }

    private static ItemTemplate ModItem(int prefab, float health = 1f, float amount = 2f, string name = "Mod lamp")
        => new ItemTemplate { Prefab = prefab, SavedId = prefab, Component = "ShipItemMod", Name = name, Health = health, Amount = amount, Footprint = 0.4f };

    private static WorldClientSession JoinPlaying(WorldServerHost host, ModApiSmokeTransport transport, uint sid, string name, out PlayerRecord player)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        uint net = AuthenticateModClient(host, transport, sid, identity, name, Array.Empty<ModRegistrationRecord>(), out bool rejected);
        Assert(!rejected, name + " joined");
        player = host.Database.Players[identity.PlayerId];
        player.HasCompletedInitialSpawn = true;
        return host.Sessions.ByNetId[net];
    }

    private static void SendItemPart(WorldServerHost host, uint sid, byte[] part,
        byte channel = PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod method = LiteNetLib.DeliveryMethod.ReliableOrdered)
    {
        var writer = new LiteNetLib.Utils.NetDataWriter();
        new WorldAdminEnvelopeMsg { SubType = ItemTemplateWire.Subtype, Payload = part }.Serialize(writer);
        byte[] bytes = writer.CopyData();
        host.OnPacketReceived(sid, channel, method, MsgType.WorldAdminEnvelope, new ArraySegment<byte>(bytes));
    }

    private static void TestItemTemplateReport(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-report", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var session = JoinPlaying(host, transport, 71, "Ivan", out _);
        var parts = ItemTemplateWire.Encode(Enumerable.Range(20000, 130).Select(i => ModItem(i)).ToList());
        Assert(parts.Count == 3 && session.ItemTemplates == null, "nothing is known before the report");

        SendItemPart(host, 71, parts[0]); SendItemPart(host, 71, parts[1]);
        Assert(session.ItemTemplates == null, "an incomplete report is not used");
        SendItemPart(host, 71, parts[2]);
        Assert(session.ItemTemplates.Count == 130 && session.ItemTemplates[20129].Name == "Mod lamp", "the complete report is used");

        SendItemPart(host, 71, parts[0]);
        Assert(session.ItemTemplates == null, "a new report starts over");
        SendItemPart(host, 71, parts[2]); SendItemPart(host, 71, parts[1]); SendItemPart(host, 71, parts[2]);
        Assert(session.ItemTemplates == null, "a skipped part drops the report");
        SendItemPart(host, 71, parts[0]); SendItemPart(host, 71, parts[1]); SendItemPart(host, 71, (byte[])parts[1].Clone());
        SendItemPart(host, 71, parts[2]);
        Assert(session.ItemTemplates == null, "a repeated part drops the report");
        var repeated = ItemTemplateWire.Encode(Enumerable.Range(20000, 64).Concat(new[] { 20000 }).Select(i => ModItem(i)).ToList());
        SendItemPart(host, 71, repeated[0]); SendItemPart(host, 71, repeated[1]);
        Assert(session.ItemTemplates == null, "a prefab repeated in another part drops the report");

        byte[] one = ItemTemplateWire.Encode(new[] { ModItem(20000) })[0];
        SendItemPart(host, 71, one, PeerExt.MarketChannel);
        SendItemPart(host, 71, one, PeerExt.InteractiveChannel, LiteNetLib.DeliveryMethod.ReliableUnordered);
        Assert(session.ItemTemplates == null, "another channel or delivery is ignored");
        session.Stage = PeerJoinStage.WaitingCatchUpAck;
        SendItemPart(host, 71, one);
        Assert(session.ItemTemplates == null, "a report before play is ignored");
        session.Stage = PeerJoinStage.Playing;
        SendItemPart(host, 71, one);
        Assert(session.ItemTemplates.Count == 1, "the next report is accepted");
        SendItemPart(host, 71, ItemTemplateWire.Encode(Array.Empty<ItemTemplate>())[0]);
        Assert(session.ItemTemplates.Count == 0, "a player without mod items reports an empty list");
    }

    private static void TestSharedModItems(string tempRoot)
    {
        var cfg = new ServerConfig { WorldId = "player-card-mods", Port = 0, DurableCommandWorld = true, UseRealStarterWorld = false };
        var transport = new ModApiSmokeTransport();
        using var host = new WorldServerHost(Path.Combine(tempRoot, cfg.WorldId), transport, cfg);
        var ivan = JoinPlaying(host, transport, 81, "Ivan", out _);
        var maria = JoinPlaying(host, transport, 82, "Maria", out _);
        void Report(uint sid, params ItemTemplate[] items) { foreach (byte[] part in ItemTemplateWire.Encode(items)) SendItemPart(host, sid, part); }
        AdminSpawnCatalogEntry[] Rows() => host.CurrentAdminSpawnCatalog(ivan);
        AdminSpawnCatalogEntry Find(string key) => Rows().SingleOrDefault(r => r.Key == key);
        string Reason(int prefab) => Find("mod:item-" + prefab).BlockedReason;

        Report(81, ModItem(25000)); Report(82, ModItem(25000));
        var row = Find("mod:item-25000");
        Assert(row.CanSpawn && row.Health == 1f && row.Amount == 2f && row.Category == "mod" && row.Label == "Mod lamp" &&
            row.Provider == "reported" && row.Proof.StartsWith("reported:") && row.Proof.Length == 41 && row.MaxCount == 10, "an item both players have can be given");
        string proof = row.Proof;
        Report(81, ModItem(25000, amount: 5f)); Report(82, ModItem(25000, amount: 5f));
        Assert(Find("mod:item-25000").Amount == 5f && Find("mod:item-25000").Proof != proof, "new values change the proof");

        Report(82, ModItem(25000, amount: 3f));
        Assert(Reason(25000) == "Players have different versions of this item.", "different values are blocked");
        Report(82);
        Assert(Reason(25000) == "Maria does not have this item.", "a missing item names the player");
        Report(81, ModItem(25000), ModItem(25001));
        SendItemPart(host, 82, ItemTemplateWire.Encode(Enumerable.Range(25000, 70).Select(i => ModItem(i)).ToList())[0]);
        Assert(Reason(25000) == "Waiting for Maria's item list." && Reason(25001) == "Waiting for Maria's item list.", "an incomplete report blocks every reported item");

        var alias = ModItem(25002); alias.SavedId = 7;
        var extras = ModItem(25003); extras.HasExtras = true;
        // One item of every kind the server already knows.
        var hammer = VanillaItemCatalog.Items.Values.First(i => i.Component == "ShipItemHammer");
        var pipe = VanillaItemCatalog.Items.Values.First(i => i.Component == "ShipItemPipe");
        var changed = new[]
        {
            alias, extras, ModItem(hammer.Prefab, 9f, 8f, "Better hammer"), ModItem(NativeCaulkCatalog.OakumPrefab, 9f, 8f), ModItem(10, 9f, 8f), ModItem(31, 9f, 8f),
            ModItem(ModConsumable.FirstBox), ModItem(KemyNavigationWire.FirstPrefab, 1f, 0f, "Sextant"),
        };
        var before = Rows();
        Report(81, changed); Report(82, changed);
        Assert(Reason(25002) == "Saved identity differs from the directory slot." && Reason(25003) == "Start state is not known.", "items that would not be saved the same are blocked");
        var better = Find("vanilla:item-" + hammer.Prefab);
        Assert(better.CanSpawn && better.Health == 9f && better.Amount == 8f && better.Label == "Better hammer" && better.Proof.StartsWith("reported:"), "a mod changed a game item for everybody");
        foreach (int id in new[] { NativeCaulkCatalog.OakumPrefab, 10, 31, ModConsumable.FirstBox })
            Assert(Rows().Where(r => r.NativeId == id).Select(r => r.Key + r.Health + r.Amount + r.BlockedReason)
                .SequenceEqual(before.Where(r => r.NativeId == id).Select(r => r.Key + r.Health + r.Amount + r.BlockedReason)), "the server's own rules decide for prefab " + id);
        Assert(Find("mod:item-" + KemyNavigationWire.FirstPrefab).CanSpawn, "a tool without its adapter is an ordinary mod item");
        ivan.ModApis = new[] { KemyNavigationWire.ProvenRegistration() };
        var tool = Find(KemyNavigationWire.Guid + ":native-" + KemyNavigationWire.FirstPrefab);
        Assert(tool.CanSpawn && tool.Kind == AdminSpawnKind.Item && tool.Label == "Sextant" && Rows().Count(r => r.NativeId == KemyNavigationWire.FirstPrefab) == 1,
            "the Kemy row takes the reported values");
        Report(82, changed.Where(i => i.Prefab != KemyNavigationWire.FirstPrefab).ToArray());
        Assert(!Find(KemyNavigationWire.Guid + ":native-" + KemyNavigationWire.FirstPrefab).CanSpawn, "the Kemy row is blocked when a player lacks it");
        Report(82);
        Assert(Find("vanilla:item-" + hammer.Prefab).BlockedReason == "Players have different versions of this item." &&
            Find("vanilla:item-" + pipe.Prefab).CanSpawn, "a game item only one player has changed is blocked, others are not");

        var content = new WorldContentCatalog { Digest = new byte[32] };
        content.Prefabs.Add(25000, new WorldContentCatalog.Product { Key = "x", Box = 25000, Unit = 25000, Mod = new WorldContentCatalog.ModPackage {
            Registration = new ModRegistrationRecord { ModId = 5, ModGuid = "org.test", ModVersion = "1" } } });
        Report(81, ModItem(25000)); Report(82, ModItem(25000));
        Assert(!AdminSpawnCatalog.Build(new ItemCatalogService(), host.Database, content, false, false, reported: host.SharedModItems()).Any(r => r.Key == "mod:item-25000"),
            "a product of a content pack keeps its own row");

        Report(82);
        host.OnPeerDisconnected(82, "test");
        Assert(Find("mod:item-25000").CanSpawn, "a player who left no longer counts");
        Assert(Rows().Select(r => r.Key).Distinct().Count() == Rows().Length, "keys stay unique");
    }
}
