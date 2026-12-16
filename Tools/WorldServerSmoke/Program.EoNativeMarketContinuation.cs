using System;
using System.IO;
using System.Linq;
using LiteNetLib.Utils;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestEoNativeMarketContinuation(string root)
    {
        const ModFeatures shared = ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul;
        const ModFeatures native = shared | ModFeatures.EoMarketContinuation124;
        var cfg = new ServerConfig { WorldId = "eo-native-continuity", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        cfg.RequiredModGuids.Add("DogEggz.EconomyOverhaul@1.2.4");
        string world = Path.Combine(root, "eo-native-continuity");
        var transport = new ModApiSmokeTransport();
        string digest = new string('a',64);
        var hello = new HelloExtMsg { ProtocolVersion = Protocol.Version, RequestedMode = 1,
            CoreFeatures = HelloExtClientFeatures.EoMarketSettings, EoMarketSettings = digest };
        var helloBytes = new NetDataWriter();
        hello.Serialize(helloBytes);
        var received = new HelloExtMsg();
        received.Deserialize(new NetDataReader(helloBytes.CopyData()));
        Assert(received.EoMarketSettings == digest, "EO settings survive authenticated hello");
        var old = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 51, NetId = 2,
            BubbleId = 1, BubbleEpoch = 5, EoMarketSettings = digest, ModFeatures = native };
        var next = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 52, NetId = 3,
            BubbleId = 2, BubbleEpoch = 2, EoMarketSettings = digest, ModFeatures = native };
        var legacy = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 53, NetId = 4,
            BubbleId = 3, BubbleEpoch = 4, ModFeatures = shared };
        var peers = new[] { old, next, legacy };
        // Observations are synthetic fixtures; the real producer is the elected
        // installed EO assembly. The server must never recalculate these values.
        EconomyStateMsg Make(ulong rev, int day, int id, float stock) => new EconomyStateMsg
        {
            MarketRevision = rev,
            FxDay = day, HasFx = true, HasDemand = true,
            Rates = new[] { 1d, 2d, 3d, day + .5d }, Basis = new[] { 1d, 2d, 3d, day + .25d },
            Smooth = new[] { 1d, 2d, 3d, day + .375d }, Closes = new[] { 1d, 2d, 3d, 4d },
            Ports = new[] { new MarketPort { Port = 0, Supply = new[] { 0f, stock }, Bonus = 10f } },
            Events = new[] { new MarketEvent { Id = id, Demand = 0, Producer = 1, Good = 1, StartDay = day, Amount = 2f, Added = 1f } },
            NativeContinuation = new EoMarketContinuation
            {
                SettingsSha256 = digest, NextEventId = id + 2, PickedGoods = new[] { 1, 4 }, PickedPorts = new[] { 0, 1 },
                Heard = new[] { id - 1, id }, NpcPressure = new[] { 0d, day + .125d, -6d, 0d },
                Clocks = new[] { new EoMarketContinuation.Clock { Port = 0, Production = day + .25d,
                    Warehouse = day + .5d, Pending = 2, Slot = 1, Blocked = true } },
            },
        };
        EconomyStateMsg Read(WorldServerHost host, ModFeatures features) => host.ModCompat.BuildBaselineMessages(features)
            .Select(x => x.Message).OfType<EconomyStateMsg>().Single();
        EconomyStateMsg Roundtrip(EconomyStateMsg msg)
        {
            var writer = new NetDataWriter();
            msg.Serialize(writer);
            var wire = writer.CopyData();
            var malformed = new EconomyStateMsg();
            bool failed = false;
            try { malformed.Deserialize(new NetDataReader(wire[..^1])); }
            catch (Exception ex) when (ex is InvalidDataException || ex is IndexOutOfRangeException || ex is ArgumentOutOfRangeException) { failed = true; }
            Assert(failed, "truncated negotiated native continuation is rejected");
            var decoded = new EconomyStateMsg();
            decoded.Deserialize(new NetDataReader(wire));
            return decoded;
        }

        using (var host = new WorldServerHost(world, transport, cfg))
        {
            host.Database.GameDay = 20;
            var noStock = Make(0,20,101,12f);
            noStock.Ports = Array.Empty<MarketPort>();
            host.ModCompat.SetPrimaryEconomyLeader(old.NetId);
            Assert(!host.ModCompat.HandleModMessage(noStock, old, transport, peers), "native market clock needs matching stock");
            var duplicateStock = Make(0,20,101,12f);
            duplicateStock.Ports = new[] { duplicateStock.Ports[0], duplicateStock.Ports[0] };
            Assert(!host.ModCompat.HandleModMessage(duplicateStock, old, transport, peers), "a port may only be quoted once per snapshot");
            var emptyStock = Make(0,20,101,12f);
            emptyStock.Ports[0].Supply = Array.Empty<float>();
            Assert(!host.ModCompat.HandleModMessage(emptyStock, old, transport, peers), "a production clock cannot reference empty stock");
            host.ModCompat.SetPrimaryEconomyLeader(old.NetId);
            Assert(!host.ModCompat.HandleModMessage(Make(0, 21, 101, 12f), old, transport, peers),
                "authority cannot publish FX from a future dedicated world day");
            Assert(!host.ModCompat.HandleModMessage(Make(0, 20, 101, 12f), next, transport, peers),
                "unenrolled sender cannot publish native state");
            Assert(host.ModCompat.HandleModMessage(Roundtrip(Make(0, 20, 101, 12f)), old, transport, peers),
                "elected native ending balances and continuation enter together at the expected revision");
            var observer = transport.Sent.Where(x => x.SessionId == legacy.SessionId).Select(x => x.Msg).OfType<EconomyStateMsg>().Single();
            Assert(observer.NativeContinuation == null && observer.Ports[0].Supply[1] == 12f,
                "old observers receive the same public stock, not an unrecognized extension");
            var shapeChanged = Make(1,20,101,12f);
            shapeChanged.Ports[0].Supply = new[] { 1f };
            Assert(!host.ModCompat.HandleModMessage(shapeChanged, old, transport, peers), "a running native stock layout is immutable");
            var advanced = Roundtrip(Make(1, 21, 105, 19.5f));
            host.Database.GameDay = 21;
            Assert(host.ModCompat.HandleModMessage(advanced, old, transport, peers), "native FX, production and demand move together at midnight");
            host.WriteEmbeddedCheckpoint();
            host.SimulateCrashDispose();
        }
        transport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            var restored = Read(host, native);
            Assert(restored.NativeContinuation.SettingsSha256 == digest &&
                host.ModCompat.CanLeadNativeMarkets(new WorldClientSession { ModFeatures = native, EoMarketSettings = digest }) &&
                !host.ModCompat.CanLeadNativeMarkets(new WorldClientSession { ModFeatures = native, EoMarketSettings = new string('b',64) }),
                "leadership depends on the checkpointed settings, not just the EO binary");
            Assert(restored.MarketRevision == 2 && restored.FxDay == 21 && restored.Ports.Single().Supply[1] == 19.5f &&
                restored.Smooth[3] == 21.375d && restored.Events.Single().Id == 105 &&
                restored.NativeContinuation.NextEventId == 107 && restored.NativeContinuation.Heard.Last() == 105 &&
                restored.NativeContinuation.NpcPressure[1] == 21.125d && restored.NativeContinuation.Clocks.Single().Production == 21.25d &&
                restored.NativeContinuation.Clocks.Single().Warehouse == 21.5d && restored.NativeContinuation.Clocks.Single().Blocked,
                "accepted native observation restores exact production, demand history, and pending NPC FX after checkpoint restart");
            Assert(Read(host, shared).NativeContinuation == null && host.ModCompat.HasNativeMarketContinuation,
                "checkpoint keeps advanced baseline optional for negotiated observers");
            host.ModCompat.SetPrimaryEconomyLeader(legacy.NetId);
            var withoutContinuation = Make(2, 21, 107, 18f);
            withoutContinuation.NativeContinuation = null;
            Assert(!host.ModCompat.HandleModMessage(withoutContinuation, legacy, transport, peers) &&
                !host.ModCompat.HandleModMessage(Make(2, 21, 107, 18f), legacy, transport, peers),
                "legacy baseline cannot overwrite verified native state, even if selected");
            host.ModCompat.SetPrimaryEconomyLeader(next.NetId);
            Assert(!host.ModCompat.HandleModMessage(Make(1, 21, 107, 19f), next, transport, peers) &&
                !host.ModCompat.HandleModMessage(Make(2, 21, 107, 19f), old, transport, peers),
                "new authority cannot use stale revision and old authority cannot publish");
            host.Database.GameDay = 22;
            var mismatch = Make(2,22,107,18.5f);
            mismatch.NativeContinuation.SettingsSha256 = new string('b',64);
            Assert(!host.ModCompat.HandleModMessage(mismatch, next, transport, peers), "settings cannot change after hello");
            next.EoMarketSettings = mismatch.NativeContinuation.SettingsSha256;
            Assert(!host.ModCompat.HandleModMessage(mismatch, next, transport, peers), "other settings cannot replace checkpoint even after election");
            next.EoMarketSettings = digest;
            Assert(host.ModCompat.HandleModMessage(Make(2, 22, 107, 18.5f), next, transport, peers) &&
                Read(host, native).NativeContinuation.NextEventId == 109, "next authority continues at current revision and advanced native day");
            var telemetry = new MarketQuotesMsg { MarketRevision = 3, Port = 0, CurrencyIndex = 0,
                Buy = new[] { 0, 100 }, Sell = new[] { 0, 90 } };
            Assert(host.ModCompat.HandleModMessage(telemetry, next, transport, peers), "fresh native quote accepted");
            var smoothOnly = Make(3,22,107,18.5f);
            smoothOnly.Ports = Array.Empty<MarketPort>();
            smoothOnly.Smooth[1] += 0.125d;
            Assert(host.ModCompat.HandleModMessage(smoothOnly, next, transport, peers) &&
                !host.ModCompat.HandleModMessage(telemetry, next, transport, peers),
                "smoothed FX alone invalidates outstanding pre-conversion quotes");
            host.ModCompat.PopulateEconomySnapshot(out _, out _, out _, out _, out var prices, out _, out _);
            Assert(prices.Single().BuyPrices.Length == 0, "expired native price no longer appears on the public market");
        }
    }
}
