using System;
using System.IO;
using System.Linq;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestOptionalCapabilityInventoryPins()
    {
        const string herald = "com.pander33.sailwind.heraldchat";
        const string fireworks = "com.pander33.sailwind.newyearfireworks";
        const string marker = "com.smoke.shipparts";
        var config = new ServerConfig { PinFirstClientMods = true };

        ModCapabilityEntry Entry(string guid, string version) =>
            new ModCapabilityEntry { Guid = guid, Version = version };

        HelloExtMsg Hello(bool includeOptional, bool includeRegistrations = true)
        {
            var baseInventory = Entry(marker, "2.0.0");
            return new HelloExtMsg
            {
                Capabilities = includeOptional
                    ? new[] { baseInventory, Entry(herald, "0.1.0"), Entry(fireworks, "1.0.0"), Entry(ModCapabilityMap.HelmVrGuid, "0.11.0") }
                    : new[] { baseInventory },
                ClientModApis = includeOptional && includeRegistrations
                    ? new[] { MakeModRec(herald, ModRequirementPolicy.ClientOptional, schema: 1, version: "0.1.0"), MakeModRec(fireworks, ModRequirementPolicy.ClientOptional, schema: 1) }
                    : Array.Empty<ModRegistrationRecord>(),
            };
        }

        bool Accept(ServerModCompatCoordinator coordinator, HelloExtMsg hello, bool commit = true) =>
            coordinator.EvaluateCapabilities(hello, config, out _, out _, out _, commit);

        bool Join(ServerModCompatCoordinator coordinator, Guid playerId, HelloExtMsg hello)
        {
            if (!coordinator.EvaluateClientModApis(playerId, hello.ClientModApis, config, null, false,
                    out _, out _, out _) || !Accept(coordinator, hello))
                return false;
            return coordinator.EvaluateClientModApis(playerId, hello.ClientModApis, config, null, true,
                out _, out _, out _);
        }

        foreach (bool firstHasOptional in new[] { true, false })
        {
            var db = WorldDatabase.CreateStarterWorld("inventory-pin-order", 0);
            var coordinator = new ServerModCompatCoordinator(db, config);
            var first = Hello(firstHasOptional);
            Assert(Accept(coordinator, first, commit: false) && !coordinator.HasPinnedCapabilities,
                "Preflight must not pin the inventory");
            Assert(Join(coordinator, Guid.NewGuid(), first), "First cohort should join");
            var pinned = coordinator.GetPinnedCapabilitiesSnapshot();
            Assert(pinned.Length == 1 && pinned[0].Guid == marker,
                "Only the ordinary inventory entry should pin; known optional mods and canonical HelmVR must not");
            Assert(Join(coordinator, Guid.NewGuid(), Hello(!firstHasOptional)),
                "Both optional-mod join orders must work while the first player is active");
            Assert(Join(new ServerModCompatCoordinator(db, config), Guid.NewGuid(), Hello(!firstHasOptional)),
                "The filtered SMC3 inventory must survive reload");
        }

        var emptyDb = WorldDatabase.CreateStarterWorld("inventory-pin-empty", 0);
        var onlyOptional = Hello(true);
        onlyOptional.Capabilities = onlyOptional.Capabilities.Where(m => m.Guid != marker).ToArray();
        Assert(Join(new ServerModCompatCoordinator(emptyDb, config), Guid.NewGuid(), onlyOptional),
            "An optional-only cohort may pin an intentionally empty inventory");
        var reloadedEmpty = new ServerModCompatCoordinator(emptyDb, config);
        Assert(reloadedEmpty.HasPinnedCapabilities && reloadedEmpty.GetPinnedCapabilitiesSnapshot().Length == 0 &&
               Join(reloadedEmpty, Guid.NewGuid(), new HelloExtMsg()),
            "An empty inventory remains intentionally pinned and a vanilla client may join");

        // Older clients may omit the ModApi rows. Only the server-known releases
        // are optional in that case, not an arbitrary DLL with the same GUID.
        var oldClient = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("inventory-old-client", 0), config);
        Assert(Accept(oldClient, Hello(true, includeRegistrations: false)) && Accept(oldClient, Hello(false)),
            "A known optional release without a registration must still be optional");
        var unknownRelease = Hello(true);
        unknownRelease.Capabilities.Single(m => m.Guid == herald).Version = "1.0.0";
        var unknown = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("inventory-unknown-release", 0), config);
        Assert(Accept(unknown, unknownRelease) && !Accept(unknown, Hello(false)),
            "The same GUID with an unreviewed release is not exempted by its ClientOptional declaration");

        var shared = Hello(true);
        shared.ClientModApis = new[] { MakeModRec(herald, ModRequirementPolicy.WorldCritical, schema: 1) };
        var sharedCoord = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("inventory-shared", 0), config);
        Assert(Accept(sharedCoord, shared) && !Accept(sharedCoord, Hello(false)),
            "A known release with a shared registration must remain pinned");

        var explicitCfg = new ServerConfig { PinFirstClientMods = true };
        explicitCfg.RequiredModGuids.Add(herald + "@0.1.0");
        explicitCfg.RequiredModGuids.Add(ModCapabilityMap.HelmVrGuid + "@0.11.0");
        var explicitCoord = new ServerModCompatCoordinator(WorldDatabase.CreateStarterWorld("inventory-explicit", 0), explicitCfg);
        Assert(!explicitCoord.EvaluateCapabilities(Hello(false), explicitCfg, out _, out _, out _) &&
               !explicitCoord.HasPinnedCapabilities, "Missing operator requirements must reject before any pin");
        Assert(explicitCoord.EvaluateCapabilities(Hello(true), explicitCfg, out _, out _, out var explicitPins) &&
               explicitPins.Any(m => m.Guid == herald) && explicitPins.Any(m => m.Guid == ModCapabilityMap.HelmVrGuid),
            "Operator requirements override optional inventory policy");

        // A pre-existing SMC3 may include an optional release: preserve it until
        // a separately authorized migration, including when a new client joins.
        var legacyDb = WorldDatabase.CreateStarterWorld("inventory-legacy-smc3", 0);
        byte[] legacy;
        using (var stream = new MemoryStream())
        using (var writer = new BinaryWriter(stream, Encoding.UTF8))
        {
            writer.Write(0x534D4333u); // SMC3
            writer.Write(true);
            writer.Write(1);
            writer.Write(herald);
            writer.Write("0.1.0");
            writer.Write(0UL);
            writer.Write(true); // fixed ModApi cohort
            writer.Write(0);
            writer.Flush();
            legacy = stream.ToArray();
        }
        legacyDb.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps] = (byte[])legacy.Clone();
        var legacyCoord = new ServerModCompatCoordinator(legacyDb, config);
        Assert(!Join(legacyCoord, Guid.NewGuid(), Hello(false)) && Join(legacyCoord, Guid.NewGuid(), Hello(true)),
            "Legacy SMC3 known optional pins must remain enforced, with or without new registrations");
        Assert(legacyDb.Sidecars[ServerModCompatCoordinator.SidecarPinnedCaps].SequenceEqual(legacy),
            "Loading and evaluating old SMC3 must not migrate or rewrite it");
    }
}
