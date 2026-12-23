using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestDedicatedEconomyOverhaulContinuity(string tempRoot)
    {
        TestEconomyCatalogAdmission(tempRoot);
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
            var classicOnly = MakeState(0, 20, 12f);
            classicOnly.ClassicFeeLevels = new byte[] { 1, 2, 3, 4 };
            Assert(!host.ModCompat.HandleModMessage(classicOnly, old, transport, peers),
                "Classic-only fee metadata is not accepted on the Dedicated economy channel");
            Assert(host.ModCompat.HandleModMessage(MakeState(0, 20, 12f), old, transport, peers),
                "elected EO publishes canonical stock, FX and demand");
            var delta = new EconomyDeltaMsg
            {
                Seq = 7,
                Changes = new[] { new MarketChange { Port = 0, Good = 0, Delta = -2f } },
                Rates = new[] { 0d, 0.25d, 0d, 0d },
                Cargo = new[] { -5d, 0d, 3d, 0d },
                Shops = new[] { 12d, 0d, 0d, 4d },
            };
            Assert(host.ModCompat.HandleModMessage(delta, next, transport, peers), "another ready client updates the shared stock and FX");
            Assert(host.ModCompat.HandleModMessage(new EconomyDeltaMsg
                { Seq = 8, Cargo = new[] { 2d, 0d, 0d, 1d } }, old, transport, peers),
                "authority trades contribute pressure without self-forwarding");
            var current = Read(host);
            var demand = current.Events.Single();
            var settledPort = current.Ports.Single();
            Assert(DedicatedDemand.Matches(demand, settledPort, new[] { 10f }, 10f) &&
                !DedicatedDemand.Matches(demand, settledPort, new[] { 12f }, 10f) &&
                !DedicatedDemand.Matches(demand, settledPort, new[] { 10f }, 13f) &&
                !DedicatedDemand.Matches(demand, settledPort, Array.Empty<float>(), 10f),
                "check native demand only on matching canonical stock, capacity and initialized slot");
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
            var grantBytes = restored.ModCompat.EconomyAuthorityPayload(true, readyFlags);
            var grant = DedicatedFxGrant.Read(grantBytes);
            var cargo = new[] { 99d, 0d, 0d, 0d };
            var shops = new double[4];
            Assert(grantBytes[0] == 1 && grant != null && grant.Day == record.FxDay && grant.Revision == record.MarketRevision,
                "same-channel promotion comes with the saved EO day and exact market revision");
            Assert(!grant.Replace(21, cargo, shops) && !grant.Replace(19, cargo, shops) && cargo[0] == 99 &&
                grant.Replace(20, cargo, shops) && grant.Replace(20, cargo, shops) &&
                cargo.SequenceEqual(new[] { -3d, 0d, 3d, 1d }) && shops.SequenceEqual(new[] { 12d, 0d, 0d, 4d }),
                "promotion replaces, never adds, the guest and former leader queues on exactly the matching day");
            Assert(!grant.Overlay(new[] { 10d }, new[] { double.NaN }) &&
                grant.Overlay(new[] { 2d }, new[] { -1d }) && grant.Replace(20, cargo, shops) &&
                cargo[0] == -1d && shops[0] == 11d, "post-grant overlay is atomic and counted once");
            Assert(DedicatedFxGrant.Read(grantBytes.Take(grantBytes.Length - 1).ToArray()) == null &&
                DedicatedFxGrant.Read(new byte[] { 1 }) == null &&
                restored.ModCompat.EconomyAuthorityPayload(false, readyFlags).SequenceEqual(new byte[] { 0 }) &&
                restored.ModCompat.EconomyAuthorityPayload(true, ModFeatures.None).SequenceEqual(new byte[] { 1 }),
                "malformed and legacy grants, demotions and vanilla peers do not restore queues");
            Array.Copy(BitConverter.GetBytes(double.PositiveInfinity), 0, grantBytes, grantBytes.Length - 8, 8);
            Assert(DedicatedFxGrant.Read(grantBytes) == null, "infinite pressure rejected before native write");
            Assert(!restored.ModCompat.HandleModMessage(MakeState(savedRevision, 20, 98f), old, transport, peers),
                "old leader cannot replace the restored ledger");
            Assert(!restored.ModCompat.HandleModMessage(MakeState(savedRevision, 19, 99f), next, transport, peers),
                "the new leader cannot replace stock while sending older settled FX");
            Assert(restored.ModCompat.HandleModMessage(MakeState(savedRevision, 21, 11f), next, transport, peers),
                "the new leader uses the restart baseline's revision and advances from it");
            var advanced = Read(restored);
            var cleared = DedicatedFxGrant.Read(restored.ModCompat.EconomyAuthorityPayload(true, readyFlags));
            Assert(cleared != null && cleared.Replace(21, cargo, shops) &&
                cargo.All(x => x == 0d) && shops.All(x => x == 0d), "a new day does not inherit settled queues");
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
