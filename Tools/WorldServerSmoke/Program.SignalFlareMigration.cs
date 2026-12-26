using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestSignalFlareWorldMigration(string tempRoot)
    {
        const string key = ServerModCompatCoordinator.SidecarPinnedCaps;
        var cfg = new ServerConfig { Port = 0, WorldId = "flare-migration-smoke", UseRealStarterWorld = false, ShareMods = false };
        var other = MakeModRec("com.smoke.keep-this-pin", ModRequirementPolicy.WorldCritical, schema: 3, prefabFp: 101u);
        var flare = MakeModRec(ModConsumable.ModGuid, ModRequirementPolicy.WorldCritical, ModConsumable.Schema,
            ModConsumable.PrefabFingerprint, ModConsumable.ModVersion);
        flare.ConfigFingerprint = ModConsumable.ConfigFingerprint;
        flare.Flags |= NativeContentAdmission.LiveFlareStock;
        var legacy = MakeModRec(ModConsumable.ModGuid, ModRequirementPolicy.ClientOptional);
        var oldCap = new ModCapabilityEntry { Guid = ModConsumable.ModGuid, Version = "1.0.0" };
        var newCap = new ModCapabilityEntry { Guid = ModConsumable.ModGuid, Version = ModConsumable.ModVersion };
        var newcomer = IdentityCrypto.GenerateIdentity();
        var db = new WorldDatabase();
        var bare = new ServerModCompatCoordinator(db, cfg);
        bool Check(ServerModCompatCoordinator compat, bool commit, params ModRegistrationRecord[] mods)
            => compat.EvaluateClientModApis(newcomer.PlayerId, mods, cfg, null, commit, out _, out _, out _,
                NativeContentAdmission.OfferCatalog(null,mods,NativeContentAdmission.SdkOffer));
        Assert(!ServerConfig.FromJson("{}").AddSignalFlaresConsumablesToWorld && !cfg.ToJson().Contains("AddSignalFlaresConsumablesToWorld"),
            "Migration must default off and be omitted from default config");
        Assert(Check(bare, true, legacy), "Legacy optional mod on a vanilla baseline");
        bare.OnSessionPeerDisconnected(newcomer.PlayerId);
        byte[] before = db.Sidecars[key].ToArray();
        Assert(!bare.ApplySignalFlaresConsumablesMigration() && Check(bare, true, flare) &&
            db.Sidecars[key].SequenceEqual(before), "Ordinary client joins but cannot migrate the empty SMC3 baseline");
        cfg.AddSignalFlaresConsumablesToWorld = true;
        Assert(ServerConfig.FromJson(cfg.ToJson()).AddSignalFlaresConsumablesToWorld, "Operator opt-in must round-trip");
        cfg.RequiredModGuids.Add(other.ModGuid); // Only assigned mods are pinned beside the flares.
        var restricted = new ServerModCompatCoordinator(new WorldDatabase(), cfg);
        Assert(!restricted.ApplySignalFlaresConsumablesMigration() && !Check(restricted, false) && !Check(restricted, false, legacy) &&
            Check(restricted, true, other, flare) && restricted.GetPinnedModApisSnapshot().Length == 2,
            "On an uninitialized world require v2 and preserve the first complete mod set");
        cfg.RequiredModGuids.Clear();
        var fresh = new ServerModCompatCoordinator(db, cfg);
        Assert(fresh.ApplySignalFlaresConsumablesMigration() && Check(fresh, false, flare) &&
            Check(fresh, false, other, flare) && !Check(fresh, false, legacy) &&
            fresh.GetPinnedModApisSnapshot().Single().ModGuid == flare.ModGuid, "Migration pins the specified entry only");
        var wrong = flare.Clone();
        wrong.PrefabFingerprint++;
        Assert(!Check(fresh, false, wrong), "Prefab mismatch must still reject");
        wrong = flare.Clone();
        wrong.ConfigFingerprint++;
        Assert(!Check(fresh, false, wrong), "Config mismatch must still reject");
        wrong = flare.Clone();
        wrong.ModVersion = "2.0.0"; // Unpublished draft. Wire fingerprints alone are insufficient.
        Assert(!Check(fresh, false, wrong), "A different package version must not negotiate consumables");
        Assert(!ServerConfig.FromJson("{\"AddSignalFlaresV2ToWorld\":true}").AddSignalFlaresConsumablesToWorld,
            "The unpublished config spelling must not authorize migration");
        var malformed = new WorldDatabase();
        malformed.Sidecars[key] = before.Take(before.Length - 1).ToArray();
        var damaged = new ServerModCompatCoordinator(malformed, cfg);
        bool refused = false;
        try { damaged.ApplySignalFlaresConsumablesMigration(); } catch (InvalidDataException) { refused = true; }
        Assert(refused && malformed.Sidecars[key].Length == before.Length - 1, "Do not replace an incomplete baseline");

        var keep = new ModCapabilityEntry { Guid = other.ModGuid, Version = "1.0.0" };
        cfg.RequiredModGuids.Add(other.ModGuid);
        string newWorld = Path.Combine(tempRoot, "signal-flares-fresh");
        var firstTransport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(newWorld, firstTransport, cfg))
        {
            host.Database.GetOrCreatePlayer(newcomer.PlayerId, "Sailor", "");
            AuthenticateModClient(host, firstTransport, 78, newcomer, "NoMod", new[] { other }, out bool missing, new[] { keep });
            Assert(missing, "Explicit opt-in must require catalog before first login");
            AuthenticateModClient(host, firstTransport, 79, newcomer, "FirstFlare", new[] { other, flare }, out bool rejected, new[] { keep });
            Assert(!rejected, "First compatible login");
            host.SimulateCrashDispose();
        }
        cfg.AddSignalFlaresConsumablesToWorld = false;
        using (var host = new WorldServerHost(newWorld, new ModApiSmokeTransport(), cfg))
        {
            Assert(host.ModCompat.GetPinnedModApisSnapshot().Length == 2 && !Check(host.ModCompat, false, other),
                "First required catalog must be durable before any consumable operation can enter WAL");
        }
        cfg.RequiredModGuids.Clear();
        string world = Path.Combine(tempRoot, "signal-flares-existing");
        cfg.PinFirstClientMods = true;
        cfg.AddSignalFlaresConsumablesToWorld = false;
        var t = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, t, cfg))
        {
            host.Database.GetOrCreatePlayer(newcomer.PlayerId, "Sailor", "");
            AuthenticateModClient(host, t, 80, newcomer, "Legacy", new[] { other, legacy }, out bool rejected, new[] { keep, oldCap });
            Assert(!rejected, "Existing world with legacy capability");
            host.DrainAndSave();
        }

        cfg.AddSignalFlaresConsumablesToWorld = true;
        byte[] migrated;
        using (var host = new WorldServerHost(world, new ModApiSmokeTransport(), cfg))
        {
            var pins = host.ModCompat.GetPinnedModApisSnapshot();
            Assert(pins.Length == 2 && pins[0].ModGuid == other.ModGuid && pins[0].PrefabFingerprint == 101u &&
                ModConsumable.IsCompatible(pins[1]), "Only append the new required entry");
            Assert(!host.ModCompat.ApplySignalFlaresConsumablesMigration(), "Second migration must not change the pins");
            migrated = host.Database.Sidecars[key].ToArray();
            host.SimulateCrashDispose(); // prove the startup checkpoint preceded admission
        }
        cfg.AddSignalFlaresConsumablesToWorld = false;
        var after = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, after, cfg))
        {
            Assert(host.Database.Sidecars[key].SequenceEqual(migrated), "Migration persists without keeping opt-in set");
            Assert(!Check(host.ModCompat, false, flare) && !Check(host.ModCompat, false, other, legacy),
                "Original world mod and boxed merchandise both remain mandatory");
            AuthenticateModClient(host, after, 81, newcomer, "Current", new[] { other, flare }, out bool rejected, new[] { keep, newCap });
            Assert(!rejected, "Matching migrated capability and API should authenticate");
            var ack = after.Sent.Where(s => s.SessionId == 81).Select(s => s.Msg)
                .OfType<HelloExtAckMsg>().Last(a => a.Mode != 0);
            var physical = ack.EffectiveModApis.Single(m => m.ModId == ModConsumable.ModId);
            Assert((physical.NegotiatedFlags & ModConsumable.NegotiatedFlag) != 0 && ack.EffectiveModApis
                .Where(m => m.ModId != ModConsumable.ModId).All(m => (m.NegotiatedFlags & ModConsumable.NegotiatedFlag) == 0),
                "Only the built-in physical product reports the purchase/consume capability");
        }
    }
}
