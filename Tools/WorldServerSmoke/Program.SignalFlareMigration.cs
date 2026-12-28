using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void TestSignalFlaresReleasePins()
    {
        const string guid = ModConsumable.ModGuid, key = ServerModCompatCoordinator.SidecarPinnedCaps;
        var cfg = new ServerConfig { PinFirstClientMods = true };
        var db = new WorldDatabase();
        HelloExtMsg Peer(string version)
        {
            var row = MakeModRec(guid, ModRequirementPolicy.WorldCritical, 2, 0x5FF05FF7u, version);
            row.ConfigFingerprint = 0x53460208u;
            row.Flags |= NativeContentAdmission.LiveFlareStock;
            return new HelloExtMsg { ClientModApis = new[] { row }, Capabilities = new[] { V5Cap(guid, version) } };
        }
        bool Admit(ServerModCompatCoordinator c, HelloExtMsg h, bool commit = false) =>
            c.EvaluateClientModApis(Guid.Empty, h.ClientModApis, cfg, null, false, out _, out _, out _, h.Capabilities) &&
            c.EvaluateCapabilities(h, cfg, out _, out _, out _, commit) &&
            c.EvaluateClientModApis(Guid.Empty, h.ClientModApis, cfg, null, commit, out _, out _, out _, h.Capabilities);
        var old = Peer("1.1.0"); var updated = Peer("1.1.1");
        Assert(Admit(new ServerModCompatCoordinator(new WorldDatabase(), cfg), updated), "new world admits live 1.1.1 stock");
        var mismatchedCap = Peer("1.1.1");
        mismatchedCap.Capabilities[0].Version = "1.1.0";
        Assert(Admit(new ServerModCompatCoordinator(new WorldDatabase(), cfg), mismatchedCap), "other installed versions are admitted when live stock is ready");
        foreach (var alt in new[] { "1.1.2", "1.1.1.0", "1.0.0" })
            Assert(Admit(new ServerModCompatCoordinator(new WorldDatabase(), cfg), Peer(alt)), "alternate boxed release " + alt);
        var missingStock = Peer("1.1.1"); missingStock.ClientModApis[0].Flags &= ~NativeContentAdmission.LiveFlareStock;
        Assert(!Admit(new ServerModCompatCoordinator(new WorldDatabase(), cfg), missingStock), "schema alone cannot substitute for stock");
        var wrongStock = Peer("1.1.1"); wrongStock.ClientModApis[0].ConfigFingerprint++;
        Assert(Admit(new ServerModCompatCoordinator(new WorldDatabase(), cfg), wrongStock), "alternate config fingerprint");

        Assert(Admit(new ServerModCompatCoordinator(db, cfg), old, true), "seed an existing 1.1.0 world");
        byte[] before = (byte[])db.Sidecars[key].Clone();
        var reopened = new ServerModCompatCoordinator(db, cfg);
        Assert(Admit(reopened, updated) && Admit(reopened, old) && db.Sidecars[key].SequenceEqual(before),
            "compatible boxed patch release 1.1.1 is admitted on a 1.1.0 world without bespoke flags");
        cfg.RequiredModGuids.Add(guid + "@1.1.1");
        Assert(reopened.SyncRequiredSignalFlaresPin() && !reopened.SyncRequiredSignalFlaresPin(),
            "RequiredModGuids exact version synchronizes SMC3 pin automatically without extra flags");
        var migrated = new ServerModCompatCoordinator(db, cfg);
        Assert(migrated.GetPinnedCapabilitiesSnapshot().Single().Version == "1.1.1" &&
            migrated.GetPinnedModApisSnapshot().Single().ModVersion == "1.1.1" &&
            Admit(migrated, updated) && !Admit(migrated, old), "RequiredModGuids exact version enforces 1.1.1");
        cfg.RequiredModGuids.Clear();
        Assert(Admit(migrated, updated) && Admit(migrated, old), "without an explicit @version requirement, compatible boxed releases interoperate");
        cfg.RequiredModGuids.Add(guid + "@1.1.2");
        Assert(migrated.SyncRequiredSignalFlaresPin() &&
            migrated.GetPinnedCapabilitiesSnapshot().Single().Version == "1.1.2" &&
            migrated.GetPinnedModApisSnapshot().Single().ModVersion == "1.1.2",
            "explicit RequiredModGuids version updates boxed pin to any requested release");
        var persisted = (byte[])db.Sidecars[key].Clone();
        cfg.RequiredModGuids.Add(guid + "@1.1.3");
        bool refused = false;
        try { migrated.SyncRequiredSignalFlaresPin(); } catch (InvalidDataException) { refused = true; }
        Assert(refused && persisted.SequenceEqual(db.Sidecars[key]), "conflicting RequiredModGuids versions cannot corrupt pins");
        cfg.RequiredModGuids.Clear();
        cfg.PinFirstClientMods = false;
        var apiOnlyDb = new WorldDatabase();
        Assert(Admit(new ServerModCompatCoordinator(apiOnlyDb, cfg), old, true), "seed boxed catalog without a strict inventory");
        var apiOnly = new ServerModCompatCoordinator(apiOnlyDb, cfg);
        Assert(!apiOnly.SyncRequiredSignalFlaresPin() && Admit(apiOnly, old) && Admit(apiOnly, updated),
            "compatible boxed patch release works on API-pinned worlds too");
        cfg.RequiredModGuids.Add(guid + "@1.1.1");
        Assert(apiOnly.SyncRequiredSignalFlaresPin() && Admit(apiOnly, updated) && !Admit(apiOnly, old),
            "exact RequiredModGuids version updates and enforces API-only pin");
    }

    private static void TestSignalFlaresStickyCatalog()
    {
        const string guid = ModConsumable.ModGuid, key = ServerModCompatCoordinator.SidecarPinnedCaps;
        var cfg = new ServerConfig();
        cfg.RequiredModGuids.Add(guid + "@1.1.0");
        var db = new WorldDatabase();
        var c = new ServerModCompatCoordinator(db, cfg);
        c.IsWorldHost = _ => true;
        var old = MakeModRec(guid, ModRequirementPolicy.WorldCritical, 2, ModConsumable.PrefabFingerprint, "1.1.0");
        old.ConfigFingerprint = ModConsumable.ConfigFingerprint;
        old.Flags |= NativeContentAdmission.CatalogAware | NativeContentAdmission.LiveFlareStock;
        var current = old.Clone(); current.ModVersion = "1.1.1";
        bool Check(params ModRegistrationRecord[] mods) => c.EvaluateClientModApis(Guid.Empty, mods, cfg, null, true, out _, out _, out _);
        Assert(Check(old), "seed a config-following boxed API pin without a strict inventory");
        var oldBytes = (byte[])db.Sidecars[key].Clone();
        cfg.RequiredModGuids.Clear();
        Assert(!Check() && Check(old) && Check(current) && oldBytes.SequenceEqual(db.Sidecars[key]),
            "config removal keeps boxed catalog sticky while accepting compatible schema-2 patch releases");
        cfg.RequiredModGuids.Add(guid);
        var otherOwner = current.Clone(); otherOwner.Flags |= ModScopeWire.SelfSyncedRegistration;
        Assert(!Check(otherOwner) && oldBytes.SequenceEqual(db.Sidecars[key]), "a different sync owner cannot displace the boxed pin");
        cfg.RequiredModGuids.Clear();
        cfg.RequiredModGuids.Add(guid + "@1.1.1");
        Assert(c.SyncRequiredSignalFlaresPin(), "RequiredModGuids updates pinned version automatically");
        cfg.RequiredModGuids.Clear();
        db.Items.Add(700, new ItemRecord { ItemId = 700, PrefabIndex = ModConsumable.FirstBox });
        c = new ServerModCompatCoordinator(db, cfg);
        var newBytes = (byte[])db.Sidecars[key].Clone();
        Assert(!Check() && Check(current) && Check(old) && newBytes.SequenceEqual(db.Sidecars[key]),
            "saved supplies keep boxed catalog mandatory without requiring config flags");
    }

    private static void TestSignalFlaresMixedBaseline()
    {
        const string guid = ModConsumable.ModGuid, key = ServerModCompatCoordinator.SidecarPinnedCaps;
        var cfg = new ServerConfig { PinFirstClientMods = true };
        var db = new WorldDatabase(); var seed = new ServerModCompatCoordinator(db, cfg);
        var boxed = MakeModRec(guid, ModRequirementPolicy.WorldCritical, 2, ModConsumable.PrefabFingerprint, "1.1.0");
        boxed.ConfigFingerprint = ModConsumable.ConfigFingerprint; boxed.Flags |= NativeContentAdmission.LiveFlareStock;
        // A well-formed SMC3 with a conflicting schema/policy pin must not be silently rewritten.
        var incompatible = MakeModRec(guid, ModRequirementPolicy.WorldCritical, 1, ModConsumable.PrefabFingerprint, "1.0.0");
        db.Sidecars[key] = V5LegacyPins(incompatible);
        byte[] before = (byte[])db.Sidecars[key].Clone();
        foreach (string spec in new[] { guid, guid + "@1.1.1" })
        {
            cfg.RequiredModGuids.Clear();
            cfg.RequiredModGuids.Add(spec);
            bool failed = false;
            try { new ServerModCompatCoordinator(db, cfg).SyncRequiredSignalFlaresPin(); }
            catch (InvalidDataException) { failed = true; }
            Assert(failed && before.SequenceEqual(db.Sidecars[key]), "never rewrite contradictory evidence");
        }
    }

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
                NativeContentAdmission.OfferCatalog(null, mods, NativeContentAdmission.SdkOffer));
        Assert(!cfg.ToJson().Contains("AddSignalFlaresConsumablesToWorld") && !cfg.ToJson().Contains("SignalFlaresConsumablesTargetVersion"),
            "No bespoke Signal Flares migration flags exist in ServerConfig");
        Assert(Check(bare, true, legacy), "Legacy optional mod on a vanilla baseline");
        bare.OnSessionPeerDisconnected(newcomer.PlayerId);
        byte[] before = db.Sidecars[key].ToArray();
        Assert(!bare.SyncRequiredSignalFlaresPin() && Check(bare, true, flare) &&
            db.Sidecars[key].SequenceEqual(before), "Ordinary client joins vanilla world without changing empty SMC3 baseline");

        cfg.RequiredModGuids.Add(ModConsumable.ModGuid);
        cfg.RequiredModGuids.Add(other.ModGuid);
        var restricted = new ServerModCompatCoordinator(new WorldDatabase(), cfg);
        Assert(!restricted.SyncRequiredSignalFlaresPin() && !Check(restricted, false) && !Check(restricted, false, legacy) &&
            Check(restricted, true, other, flare) && restricted.GetPinnedModApisSnapshot().Length == 2,
            "On an uninitialized world requiring Signal Flares demands v2 and preserves the first complete mod set");
        cfg.RequiredModGuids.Clear();
        cfg.RequiredModGuids.Add(ModConsumable.ModGuid);
        var fresh = new ServerModCompatCoordinator(db, cfg);
        Assert(fresh.SyncRequiredSignalFlaresPin() && Check(fresh, false, flare) &&
            Check(fresh, false, other, flare) && !Check(fresh, false, legacy) &&
            fresh.GetPinnedModApisSnapshot().Single().ModGuid == flare.ModGuid, "Adding Signal Flares to RequiredModGuids pins it automatically");
        var wrong = flare.Clone();
        wrong.PrefabFingerprint++;
        Assert(Check(fresh, false, wrong), "alternate prefab fingerprint");
        wrong = flare.Clone();
        wrong.ConfigFingerprint++;
        Assert(Check(fresh, false, wrong), "alternate config fingerprint");
        wrong = flare.Clone();
        wrong.ModVersion = "2.0.0";
        Assert(Check(fresh, false, wrong), "alternate package version with live stock negotiates consumables");
        wrong = flare.Clone();
        wrong.SchemaVersion = 1;
        Assert(!Check(fresh, false, wrong), "incompatible schema version must not negotiate consumables");
        var malformed = new WorldDatabase();
        malformed.Sidecars[key] = before.Take(before.Length - 1).ToArray();
        var damaged = new ServerModCompatCoordinator(malformed, cfg);
        bool refused = false;
        try { damaged.SyncRequiredSignalFlaresPin(); } catch (InvalidDataException) { refused = true; }
        Assert(refused && malformed.Sidecars[key].Length == before.Length - 1, "Do not replace an incomplete baseline");

        var keep = new ModCapabilityEntry { Guid = other.ModGuid, Version = "1.0.0" };
        cfg.RequiredModGuids.Add(other.ModGuid);
        string newWorld = Path.Combine(tempRoot, "signal-flares-fresh");
        var firstTransport = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(newWorld, firstTransport, cfg))
        {
            host.Database.GetOrCreatePlayer(newcomer.PlayerId, "Sailor", "");
            AuthenticateModClient(host, firstTransport, 78, newcomer, "NoMod", new[] { other }, out bool missing, new[] { keep });
            Assert(missing, "Required Signal Flares demands catalog before first login");
            AuthenticateModClient(host, firstTransport, 79, newcomer, "FirstFlare", new[] { other, flare }, out bool rejected, new[] { keep, newCap });
            Assert(!rejected, "First compatible login");
            host.SimulateCrashDispose();
        }
        cfg.RequiredModGuids.Remove(ModConsumable.ModGuid);
        using (var host = new WorldServerHost(newWorld, new ModApiSmokeTransport(), cfg))
        {
            Assert(host.ModCompat.GetPinnedModApisSnapshot().Length == 2 && !Check(host.ModCompat, false, other),
                "First required catalog stays durable before any consumable operation can enter WAL");
        }
        cfg.RequiredModGuids.Clear();
        string world = Path.Combine(tempRoot, "signal-flares-existing");
        cfg.PinFirstClientMods = true;
        var t = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, t, cfg))
        {
            host.Database.GetOrCreatePlayer(newcomer.PlayerId, "Sailor", "");
            AuthenticateModClient(host, t, 80, newcomer, "Legacy", new[] { other, legacy }, out bool rejected, new[] { keep, oldCap });
            Assert(!rejected, "Existing world with legacy capability");
            host.DrainAndSave();
        }

        // Adding Signal Flares to RequiredModGuids automatically synchronizes the existing world baseline.
        cfg.RequiredModGuids.Add(ModConsumable.ModGuid + "@1.1.0");
        var originalBoxed = flare.Clone(); originalBoxed.ModVersion = "1.1.0";
        byte[] migrated;
        using (var host = new WorldServerHost(world, new ModApiSmokeTransport(), cfg))
        {
            var pins = host.ModCompat.GetPinnedModApisSnapshot();
            Assert(pins.Length == 2 && pins[0].ModGuid == other.ModGuid && pins[0].PrefabFingerprint == 101u &&
                ModConsumable.IsCompatible(pins[1]), "Only append the new required entry");
            Assert(!host.ModCompat.SyncRequiredSignalFlaresPin(), "Second sync must not change the pins");
            migrated = host.Database.Sidecars[key].ToArray();
            host.SimulateCrashDispose();
        }
        var after = new ModApiSmokeTransport();
        using (var host = new WorldServerHost(world, after, cfg))
        {
            Assert(host.Database.Sidecars[key].SequenceEqual(migrated), "Synced pin persists across restart");
            Assert(!Check(host.ModCompat, false, other, legacy), "Original world mod and boxed merchandise remain mandatory");
            AuthenticateModClient(host, after, 81, newcomer, "OriginalBoxed", new[] { other, originalBoxed }, out bool rejected,
                new[] { keep, V5Cap(ModConsumable.ModGuid, "1.1.0") });
            Assert(!rejected, "Matching capability and API authenticate");
            var ack = after.Sent.Where(s => s.SessionId == 81).Select(s => s.Msg)
                .OfType<HelloExtAckMsg>().Last(a => a.Mode != 0);
            var physical = ack.EffectiveModApis.Single(m => m.ModId == ModConsumable.ModId);
            Assert((physical.NegotiatedFlags & ModConsumable.NegotiatedFlag) != 0 && ack.EffectiveModApis
                .Where(m => m.ModId != ModConsumable.ModId).All(m => (m.NegotiatedFlags & ModConsumable.NegotiatedFlag) == 0),
                "Only the built-in physical product reports the purchase/consume capability");
        }
        cfg.RequiredModGuids.Clear();
        cfg.RequiredModGuids.Add(ModConsumable.ModGuid + "@1.1.1");
        using (var upgrade = new WorldServerHost(world, new ModApiSmokeTransport(), cfg))
        {
            Assert(upgrade.ModCompat.GetPinnedModApisSnapshot().Single(p => p.ModId == ModConsumable.ModId).ModVersion == "1.1.1",
                "startup updates pin directly from RequiredModGuids without bespoke flags");
            upgrade.SimulateCrashDispose();
        }
        var tx = new ModApiSmokeTransport();
        using (var reloaded = new WorldServerHost(world, tx, cfg))
        {
            Assert(reloaded.ModCompat.GetPinnedCapabilitiesSnapshot().Single(c => c.Guid == ModConsumable.ModGuid).Version == "1.1.1" &&
                reloaded.ModCompat.GetPinnedModApisSnapshot().Single(p => p.ModGuid == other.ModGuid).PrefabFingerprint == 101u,
                "updated inventory and unchanged unrelated pins survive crash/restart");
            AuthenticateModClient(reloaded, tx, 82, newcomer, "UpdatedBoxed", new[] { other, flare }, out bool rejected, new[] { keep, newCap });
            Assert(!rejected, "real handshake on the synced checkpoint");
        }
    }
}
