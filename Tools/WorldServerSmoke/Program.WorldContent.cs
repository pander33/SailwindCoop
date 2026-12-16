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
