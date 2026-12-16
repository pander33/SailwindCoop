using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedEconomyOverhaulContinuity(string tempRoot)
    {
        const ModFeatures readyFlags = ModFeatures.SharedMarkets | ModFeatures.EconomyOverhaul;
        var cfg = new ServerConfig { WorldId = "eo-continuity", Port = 0, ShareMods = false, UseRealStarterWorld = false };
        cfg.RequiredModGuids.Add("DogEggz.EconomyOverhaul@1.2.4");
        string world = Path.Combine(tempRoot, "eo-continuity");
        var transport = new ModApiSmokeTransport();
        var old = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 51, NetId = 2,
            BubbleId = 1, BubbleEpoch = 5, ModFeatures = readyFlags };
        var next = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 52, NetId = 3,
            BubbleId = 2, BubbleEpoch = 2, ModFeatures = readyFlags };
        var vanilla = new ModCompatSenderContext { IsPlaying = true, IsBubbleLeader = true, SessionId = 53, NetId = 4,
            BubbleId = 3, BubbleEpoch = 4, ModFeatures = ModFeatures.None };
        var peers = new[] { old, next };
        EconomyStateMsg MakeState(ulong revision, int day, float stock) => new EconomyStateMsg
        {
            MarketRevision = revision,
            HasFx = true,
            FxDay = day,
            Rates = new[] {1d, 2d, 3d, 4d},
            Basis = new[] {1d, 2d, 3d, 4d},
            Smooth = new[] {1d, 2d, 3d, 4d},
            Ports = new[] { new MarketPort { Port = 0, Supply = new[] { stock }, Bonus = 10f } },
            HasDemand = true,
            Events = new[] { new MarketEvent { Id = 1, Demand = 0, Producer = 1, Good = 0, StartDay = 15, Amount = 2f, Added = 1f } },
        };
        EconomyStateMsg Read(WorldServerHost host) => host.ModCompat.BuildBaselineMessages(readyFlags)
            .Select(x => x.Message).OfType<EconomyStateMsg>().Single();
        ulong savedRevision;
        using (var host = new WorldServerHost(world, transport, cfg))
        {
            var declared = new ModCapabilityEntry { Guid = "DogEggz.EconomyOverhaul", Version = "1.2.4",
                FeatureFlags = (ulong)ModFeatures.EconomyOverhaul };
            var hello = new HelloExtMsg { Capabilities = new[] { declared } };
            Assert(!host.ModCompat.EvaluateCapabilities(hello, cfg, out _, out string detail, out _) &&
                detail.Contains("shared-market adapter"), "EO package metadata alone is not a ready economy adapter");
            declared.FeatureFlags = (ulong)readyFlags;
            Assert(host.ModCompat.EvaluateCapabilities(hello, cfg, out _, out _, out _),
                "matching required EO package with working readiness flags is admitted");
            Assert(!host.ModCompat.HandleModMessage(MakeState(0, 20, 12f), old, transport, peers),
                "required EO worlds do not accept a market baseline before an elected writer");
            host.ModCompat.SetPrimaryEconomyLeader(old.NetId);
            Assert(host.ModCompat.HandleModMessage(MakeState(0, 20, 12f), old, transport, peers),
                "elected EO publishes canonical stock, FX and demand");
            var delta = new EconomyDeltaMsg
            {
                Seq = 7,
                Changes = new[] { new MarketChange { Port = 0, Good = 0, Delta = -2f } },
                Rates = new[] { 0d, 0.25d, 0d, 0d },
            };
            Assert(host.ModCompat.HandleModMessage(delta, next, transport, peers), "another ready client updates the shared stock and FX");
            var current = Read(host);
            savedRevision = current.MarketRevision;
            Assert(savedRevision == 2 && current.FxDay == 20 && current.Rates[1] == 2.25 &&
                current.Ports.Single().Supply[0] == 10f && current.Events.Length == 1, "canonical state after trade");
            host.WriteEmbeddedCheckpoint();
        }
        using (var restored = new WorldServerHost(world, new ModApiSmokeTransport(), cfg))
        {
            var record = Read(restored);
            Assert(record.MarketRevision == savedRevision && record.FxDay == 20 && record.Ports.Single().Supply[0] == 10f &&
                record.Rates[1] == 2.25 && record.Events.Length == 1, "restart returns same revision, stock, FX and demand");
            restored.ModCompat.SetPrimaryEconomyLeader(next.NetId);
            Assert(!restored.ModCompat.HandleModMessage(MakeState(savedRevision, 20, 98f), old, transport, peers),
                "old leader cannot replace the restored ledger");
            Assert(!restored.ModCompat.HandleModMessage(MakeState(savedRevision, 19, 99f), next, transport, peers),
                "the new leader cannot replace stock while sending older settled FX");
            Assert(restored.ModCompat.HandleModMessage(MakeState(savedRevision, 21, 11f), next, transport, peers),
                "the new leader uses the restart baseline's revision and advances from it");
            var advanced = Read(restored);
            restored.ModCompat.SetPrimaryEconomyLeader(vanilla.NetId);
            Assert(!restored.ModCompat.HandleModMessage(new EconomyStateMsg { VanillaStock = true,
                MarketRevision = advanced.MarketRevision, Ports = new[] { new MarketPort { Port = 1, Supply = new[] { 100f } } } },
                vanilla, transport, new[] { vanilla }), "required EO never falls back to vanilla stock");
            Assert(!Read(restored).VanillaStock && advanced.MarketRevision == savedRevision + 1,
                "after failover authoritative revisions remain monotonic");

            // Simulate the previous sidecar layout, whose header and pressure
            // tail are unchanged but which has no persisted market revision.
            var oldFormat = restored.Database.CloneSnapshot();
            const string compatMarket = "compat:market";
            var blob = oldFormat.Sidecars[compatMarket];
            oldFormat.Sidecars[compatMarket] = blob.Take(blob.Length - 12).ToArray();
            var unpinned = new ServerModCompatCoordinator(oldFormat, new ServerConfig());
            var legacy = unpinned.BuildBaselineMessages(readyFlags).Select(x => x.Message).OfType<EconomyStateMsg>().Single();
            Assert(legacy.MarketRevision == 0 && legacy.FxDay == 21 && legacy.Ports.Single().Supply[0] == 11f,
                "older market sidecars still load");
            unpinned.SetPrimaryEconomyLeader(vanilla.NetId);
            Assert(unpinned.HandleModMessage(new EconomyStateMsg { VanillaStock = true,
                MarketRevision = legacy.MarketRevision, Ports = new[] { new MarketPort { Port = 1, Supply = new[] { 100f } } } },
                vanilla, transport, new[] { vanilla }), "unpinned worlds still support an explicit provider transition");
            var fallback = unpinned.BuildBaselineMessages(ModFeatures.None).Select(x => x.Message).OfType<EconomyStateMsg>().Single();
            Assert(fallback.VanillaStock && !fallback.HasFx && !fallback.HasDemand && fallback.Ports.Single().Port == 1,
                "provider transition does not leak old EO FX, demand, or stock");
        }
    }
}
