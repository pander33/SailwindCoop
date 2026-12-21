using System;
using System.IO;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;

internal static partial class Program
{
    private static void RunM7CompassReadiness(string root)
    {
        Test("M7 readiness: initialized 1.0.5 shelf and real signed buyer still cannot quote without native body evidence",
            () => M7CompassReadinessFence(root));
        Test("M7 readiness: stale or missing current content pin never qualifies; real older catalog is distinct",
            () => M7CompassReadinessContent(root));
        RunM7CompassSourceTests(root);
    }

    private static WorldServerHost OpenM7SavedCompass(string root, CapturingTransport wire, ClientIdentity identity,
        int catalogBuild, out ServerConfig cfg, out string dir, out string expectedPin)
    {
        cfg = SeedM7SavedCompass(root, identity, catalogBuild, out dir, out expectedPin);
        return new WorldServerHost(dir, wire, cfg);
    }

    private static ServerConfig SeedM7SavedCompass(string root, ClientIdentity identity, int catalogBuild,
        out string dir, out string expectedPin, string worldId = null)
    {
        var world = WorldDatabase.CreateDefault(worldId ?? Guid.NewGuid().ToString("N"));
        world.InitializeDurableCommandWorld(catalogBuild == 0 ? IntentFixture.Features : CatalogClosureFeatures);
        Assert(VanillaShelfSites.TryGet(Ex.Site, out int prefab, out var pos) && prefab == Ex.Prefab, "real Neverdin native anchor");
        var buyer = world.GetOrCreatePlayer(identity.PlayerId, "Observed buyer", "npc:auto|scoped");
        buyer.SupportKind = SupportAnchorKind.Shore; buyer.SupportPos = pos;
        buyer.HasCompletedInitialSpawn = true; buyer.Currencies[0] = 100;
        world.TimeOfDay = 12f;
        dir = Path.Combine(root, "merchant-readiness-" + world.WorldId);
        using (var cp = new CheckpointWriter(dir))
        {
            cp.AcquireWorldLock(); cp.CreateFreshDurableCommandLayout(world.RequiredDurableFeatures); cp.EnsureTemplate();
            expectedPin = "";
            if (catalogBuild == 105)
                expectedPin = M7CompassFixture.StageFixtureCatalog(dir, world);
            if (catalogBuild == 104)
            {
                var old = new AtomicCatalogRegistryV1("1.0.4", 1, new AtomicProviderDependency("vanilla", 1));
                AtomicCompassShelf104.RegisterVanilla(old);
                var older = old.Freeze();
                AtomicCatalogPackStore.Stage(dir, older);
                world.Sidecars.Add(AtomicCatalogCheckpoint.SidecarKey, AtomicCatalogCheckpoint.Encode(1, Ref(older)));
                expectedPin = older.Pin;
            }
            cp.WriteAdminBaseline(world.CloneSnapshot(), Array.Empty<OperationReceiptRecord>());
        }
        return new ServerConfig { WorldId = world.WorldId, RequireScopedAuthorityV1 = true, ShareMods = false, Port = 0 };
    }

    private static WorldClientSession M7JoinSavedCompass(WorldServerHost host, ServerConfig cfg, CapturingTransport wire, ClientIdentity identity)
    {
        const uint sid = 61;
        ScopedHello(host, cfg, wire, sid, identity, ScopedTestFeatures, requiresScope: true, gameVersion: "1.0.5");
        ScopedSend(host, sid, new TemplateRequestMsg { TemplateSha256 = host.Checkpoints.TemplateSha256, ResumeChunkIndex = -1 });
        Assert(ScopedAuthorityWire.TryKey(ScopedSent(wire, sid, ScopedAuthorityOp.JoinBegin).Single(), out var join),
            "normal signed scoped admission with current scene and baseline");
        ScopedSceneReady(host, join);
        ScopedSend(host, sid, ScopedAuthorityWire.Fence(ScopedAuthorityOp.JoinApplied, ScopedFence(wire, join)));
        var peer = host.Sessions.ById[sid];
        Assert(peer.PlayerId == identity.PlayerId && peer.ScopedGrantSent && peer.Stage == PeerJoinStage.Playing &&
            peer.CurrentAtomicIntentRoute() != Guid.Empty && !peer.SupportsNativeShelfCheckout,
            "1.0.5 reaches Playing normally; that does not grant the legacy shelf profile");
        return peer;
    }

    private static AtomicIntentKey M7ReadinessKey(WorldServerHost host, WorldClientSession buyer, Guid? actor = null) =>
        new AtomicIntentKey(Guid.Parse(host.Database.WorldId), host.Database.WorldEpoch, AtomicIntentWal.ReadLineage(host.Database),
            actor ?? buyer.PlayerId, 1, Guid.NewGuid());

    private static void M7CompassReadinessFence(string root)
    {
        var wire = new CapturingTransport();
        var identity = IdentityCrypto.GenerateIdentity();
        using var host = OpenM7SavedCompass(root, wire, identity, 105, out var cfg, out var dir, out var pin);
        var buyer = M7JoinSavedCompass(host, cfg, wire, identity);
        var key = M7ReadinessKey(host, buyer);

        Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out _, out _, out var current), "verified persisted world");
        var content = host.Checkpoints.InspectM7CompassContent(host.Database);
        Assert(content.Fence == M7CompassFence.SelectedSiteVerified && content.CatalogPin == pin && content.CatalogRevision == 1 &&
            content.ProfilePin == current.DurableFingerprint() && content.Generation == current.Generation &&
            content.SavedOperation == current.LastOperationId && content.Site == Ex.Site && content.Prefab == Ex.Prefab,
            "verified current save binds the exact asset, full profile and selected installed catalog");

        int replaceableResolverCalls = 0;
        host.ResolveQualifiedNativeShelfOffer = (_, _) =>
        {
            replaceableResolverCalls++;
            throw new InvalidOperationException("The legacy replacement resolver cannot act as authoritative evidence.");
        };
        Assert(host.InspectM7CompassReadiness(buyer, key).Fence == M7CompassFence.ServerMerchantUnavailable,
            "even the current saved catalog cannot substitute for unavailable runtime merchant rates");
        Assert(host.InspectM7CompassReadiness(buyer, M7ReadinessKey(host, buyer, Guid.NewGuid())).Fence == M7CompassFence.NoCurrentBuyer,
            "playing buyer cannot inspect another authenticated actor's merchant lane");
        host.Tick(host.ClockMs + 500);
        Assert(host.ModCompat.PrimaryEconomyNetId == buyer.NetId, "actual scoped bubble elects its economy authority");
        ScopedSend(host, buyer.SessionId, new EconomyStateMsg { VanillaStock = true, HasFx = true, Rates = new[] { .22d, 2d, 3d, 4d } });
        Assert(host.ModCompat.TryGetNativeShelfRate(0, out var fx) && Math.Abs(fx - .22f) < .001f,
            "actual selected vanilla economy rate is available through the normal packet handler");

        ulong cut = host.Database.LastOperationId;
        int items = host.Database.Items.Count, packets = wire.Sent.Count;
        var block = host.InspectM7CompassReadiness(buyer, key);
        Assert(block.Fence == M7CompassFence.NativeBodyEvidenceMissing && block.ProfilePin == content.ProfilePin &&
            block.CatalogPin == pin && block.Site == Ex.Site && block.Prefab == Ex.Prefab && replaceableResolverCalls == 0,
            "valid server merchant cannot certify the buyer's missing native projection and cannot call a replacement resolver: " + block.Fence);
        var verdict = host.WalTx.AtomicIntents.GetStatus(buyer.PlayerId, key, buyer.CurrentAtomicIntentRoute(), 1000);
        Assert(host.Database.LastOperationId == cut && host.Checkpoints.CurrentGeneration == current.Generation &&
            host.Database.Items.Count == items && host.Database.Players[buyer.PlayerId].Currencies[0] == 100 &&
            verdict.Status == AtomicIntentStatus.NotOpenAtCut && verdict.Ticket == Guid.Empty && verdict.LastClosed == 0 &&
            wire.Sent.Count == packets && buyer.PreparedNativeShelfQuote == null,
            "readiness produced no wallet change, item, intent, quote, checkpoint advance, or packet");
    }

    private static void M7CompassReadinessContent(string root)
    {
        var identity = IdentityCrypto.GenerateIdentity();
        var wire = new CapturingTransport();
        using (var host = OpenM7SavedCompass(root, wire, identity, 105, out var config, out var dir, out var exactPin))
        {
            var sidecars = host.Database.Sidecars;
            string closureKey = AtomicCatalogCheckpoint.SidecarKey;
            byte[] original = sidecars[closureKey];
            var next = new AtomicCatalogRegistryV1("1.0.5", 2, new AtomicProviderDependency("vanilla", 1));
            AtomicCompassShelf104.RegisterVerified(next, "1.0.5", NativeCompassShelfBindings104.ContractPin);
            var unselected = next.Freeze();
            AtomicCatalogPackStore.Stage(dir, unselected);
            sidecars[closureKey] = AtomicCatalogCheckpoint.Encode(2, Ref(unselected), new AtomicCatalogCheckpoint.PackRef(1, exactPin));
            try
            {
                Assert(host.Checkpoints.InspectM7CompassContent(host.Database).Fence == M7CompassFence.StaleSelectedWorld,
                    "even another fully authored pack is not current merely because an in-memory selection names it");
            }
            finally { sidecars[closureKey] = original; }

            string path = Path.Combine(dir, AtomicCatalogPackStore.RelativePackPath(1));
            string held = path + ".temporarily-held-in-fixture";
            File.Move(path, held);
            try
            {
                Assert(host.Checkpoints.InspectM7CompassContent(host.Database).Fence == M7CompassFence.UnverifiableCurrentCheckpoint,
                    "newer staged pack and saved selection cannot fill a missing exact installed dependency");
            }
            finally { File.Move(held, path); }

            string template = CheckpointWriter.TemplatePath(dir);
            File.Move(template, held);
            try
            {
                Assert(host.Checkpoints.InspectM7CompassContent(host.Database).Fence == M7CompassFence.UnverifiableCurrentCheckpoint,
                    "an otherwise valid current point cannot substitute for missing native scene template bytes");
            }
            finally { File.Move(held, template); }

            string pointer = Path.Combine(dir, "current.manifest");
            Assert(File.Exists(pointer + ".bak"), "real older current pointer from baseline publication");
            File.Move(pointer, held);
            try
            {
                Assert(CheckpointWriter.TryLoadLatestValidReadOnly(dir, out _, out _, out _) &&
                    host.Checkpoints.InspectM7CompassContent(host.Database).Fence == M7CompassFence.UnverifiableCurrentCheckpoint,
                    "normal recovery can still use the backup, but it does not prove the live current cut");
            }
            finally { File.Move(held, pointer); }

            byte[] pointerBytes = File.ReadAllBytes(pointer);
            var forgedCut = GenerationManifest.FromJson(System.Text.Encoding.UTF8.GetString(pointerBytes));
            forgedCut.ServerTick++;
            File.WriteAllText(pointer, forgedCut.ToJson());
            try
            {
                Assert(CheckpointWriter.TryLoadCurrentValidReadOnly(dir, out _, out _, out _) &&
                    host.Checkpoints.InspectM7CompassContent(host.Database).Fence == M7CompassFence.StaleSelectedWorld,
                    "an intact catalog and same generation number cannot substitute a different observed profile pointer");
            }
            finally { File.WriteAllBytes(pointer, pointerBytes); }

            var verified = host.Checkpoints.InspectM7CompassContent(host.Database);
            Assert(verified.Fence == M7CompassFence.SelectedSiteVerified,
                "same exact immutable pack restores the proof and no witness is cached across a loss");
            var published = host.Storage.WriteAndPruneCheckpoint(config, null);
            var updated = host.Checkpoints.InspectM7CompassContent(host.Database);
            Assert(updated.Fence == M7CompassFence.SelectedSiteVerified && updated.Generation > verified.Generation &&
                updated.ProfilePin == published.DurableFingerprint() && updated.CatalogPin == exactPin,
                "only a normally verified checkpoint publication advances the pinned profile");
        }
        using (var older = OpenM7SavedCompass(root, new CapturingTransport(), identity, 104, out _, out _, out _))
            Assert(older.Checkpoints.InspectM7CompassContent(older.Database).Fence == M7CompassFence.UnsupportedNativeCatalog,
                "a verified legacy 1.0.4 registry is not interchangeable with the selected 1.0.5 witness");
        using (var unmarked = OpenM7SavedCompass(root, new CapturingTransport(), identity, 0, out _, out _, out _))
            Assert(unmarked.Checkpoints.InspectM7CompassContent(unmarked.Database).Fence == M7CompassFence.NoSavedAtomicCatalogProfile,
                "no content readiness is implied by an ordinary checkpoint without a catalog profile");
    }
}
