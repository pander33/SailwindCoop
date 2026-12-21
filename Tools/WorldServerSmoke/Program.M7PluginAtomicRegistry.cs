using System;
using System.Linq;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts;
using SailwindCoop.Server.Contracts.Atomics;
using SailwindCoop.WorldServer;
using RegistryRead = SailwindCoop.WorldServer.WorldServerHost.PluginAtomicRegistryReadState;
using Ex = SailwindCoop.WorldServer.ModStateStore.AtomicModCompassPurchase;

internal static partial class Program
{
    private static void RunM7PluginAtomicRegistryTests(string root)
    {
        Test("M7 v4 registry: immutable staged input rejects late submission and older compiled pin publication",
            () => M7PluginRegistryInterleave(root));
        Test("M7 v4 registry: late economic validators invalidate the observation, passive subscribers do not",
            () => M7PluginRegistryLateValidator(root));
        Test("Legacy v4 CatalogAuthoring permissions, owner binding and compiled pin remain compatible",
            () => TestSprint4CatalogOverridesAndAtomicRegistrar(root));
    }

    private static AtomicProviderPack M7PluginRegistryPack(int prefab, int site, int providerRevision = 1)
    {
        const string owner = "com.smoke.sprint4.atomic";
        const string item = owner + ":registry-item", offer = owner + ":registry-offer", rule = owner + ":registry-rule";
        return new AtomicProviderPack(owner, providerRevision, "1.0.5",
            items: new[] { new AtomicItemDefinition(item, 1, 1, prefab, owner + ":read-only-projection") },
            offers: new[] { new AtomicShelfOfferDefinition(offer, 1, item, site, rule, AtomicPriceInputs.BaseValue) },
            rules: new[] { new AtomicPriceRuleDefinition(rule, 1, AtomicPriceInputs.BaseValue) });
    }

    private static Sprint4AtomicPlugin RegisterM7RegistryPlugin(WorldServerHost host)
    {
        var plugin = new Sprint4AtomicPlugin(PluginPermission.WorldRead | PluginPermission.CatalogAuthoring |
            PluginPermission.EconomyMutate | PluginPermission.ItemMutate);
        host.RegisterServerPluginV4(plugin);
        return plugin;
    }

    private static void M7PluginRegistryInterleave(string root)
    {
        using var host = OpenM7SavedCompass(root, new CapturingTransport(), IdentityCrypto.GenerateIdentity(), 105, out _, out _, out _);
        var plugin = RegisterM7RegistryPlugin(host);
        var oldEmpty = host.CompilePluginAtomicCatalogCandidate("1.0.5", 1);

        plugin.Ctx.AtomicCatalog.Submit(M7PluginRegistryPack(25177, 50077));
        var oldRaw = host.CapturePluginAtomicRegistry();
        var delayed = host.CompilePluginAtomicCatalogCandidate("1.0.5", 1);
        Assert(oldRaw.Submitted.Single().Offers.Single().NativeSite == 50077 && oldRaw.Compiled == null &&
            !oldRaw.CompilationMatchesSubmissions && host.RecheckPluginAtomicRegistry(oldRaw) == RegistryRead.Current &&
            delayed.Manifest.TryGetShelfSite(50077, out _) &&
            !host.TryPublishPluginAtomicCatalogCandidate(oldEmpty) && host.PluginAtomicCatalogPin == "",
            "an uncompiled optional mod is not a compatibility veto; a raced empty compilation cannot clear it");

        // Same provider and same displayed revision, but different content.
        // Deterministic phase ordering rehearses a late Submit without sleeps.
        plugin.Ctx.AtomicCatalog.Submit(M7PluginRegistryPack(25177, Ex.Site));
        var competingRaw = host.CapturePluginAtomicRegistry();
        Assert(competingRaw.Submitted.Single().Offers.Single().NativeSite == Ex.Site &&
            oldRaw.Submitted.Single().Offers.Single().NativeSite == 50077 &&
            delayed.Manifest.TryGetShelfSite(50077, out _) &&
            host.RecheckPluginAtomicRegistry(oldRaw) == RegistryRead.Changed &&
            !host.TryPublishPluginAtomicCatalogCandidate(delayed) && host.PluginAtomicCatalogPin == "" &&
            host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
            "a late submitted owner cannot be hidden behind a detached stale compilation");

        var compiledOverlap = host.CompileSubmittedPluginAtomicCatalog();
        var compiledObservation = host.CapturePluginAtomicRegistry();
        Assert(compiledOverlap != null && compiledOverlap.TryGetShelfSite(Ex.Site, out _) &&
            compiledObservation.CompilationMatchesSubmissions && ReferenceEquals(compiledObservation.Compiled, compiledOverlap) &&
            host.PluginAtomicCatalogPin == compiledOverlap.Pin && host.RecheckPluginAtomicRegistry(competingRaw) == RegistryRead.Changed,
            "compiled pin and its source publication are read in one generation");

        plugin.Ctx.AtomicCatalog.Submit(M7PluginRegistryPack(25177, 50077, providerRevision: 2));
        var mismatched = host.CapturePluginAtomicRegistry();
        Assert(!mismatched.CompilationMatchesSubmissions && ReferenceEquals(mismatched.Compiled, compiledOverlap) &&
            host.PluginAtomicCatalogPin == compiledOverlap.Pin &&
            mismatched.Submitted.Single().Offers.Single().NativeSite == 50077 &&
            host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.ConflictingOperatorContent,
            "the last published pin remains visible to v4; its overlapping old site still fences M7");

        var firstCandidate = host.CompilePluginAtomicCatalogCandidate("1.0.5", 2);
        var secondCandidate = host.CompilePluginAtomicCatalogCandidate("1.0.5", 3);
        Assert(firstCandidate.Manifest.Pin != secondCandidate.Manifest.Pin &&
            host.TryPublishPluginAtomicCatalogCandidate(secondCandidate) &&
            !host.TryPublishPluginAtomicCatalogCandidate(firstCandidate) &&
            host.PluginAtomicCatalogPin == secondCandidate.Manifest.Pin &&
            host.RecheckPluginAtomicRegistry(mismatched) == RegistryRead.Changed,
            "same raw generation cannot mask a later publication or regress the visible pin");
        var refreshed = host.CapturePluginAtomicRegistry();
        Assert(refreshed.CompilationMatchesSubmissions && refreshed.Compiled.TryGetShelfSite(50077, out _) &&
            host.RecheckPluginAtomicRegistry(refreshed) == RegistryRead.Current &&
            host.InspectM7CompassReadiness(null, default).Fence == M7CompassFence.NoCurrentBuyer,
            "unrelated declarations no longer touch the sealed vanilla candidate after their matching publish");

        var preparedBeforeRemoval = host.CompilePluginAtomicCatalogCandidate("1.0.5", 4);
        host.ShutdownAllV4Plugins();
        var afterRemoval = host.CapturePluginAtomicRegistry();
        bool stoppedCannotSubmit = false;
        try { plugin.Ctx.AtomicCatalog.Submit(M7PluginRegistryPack(25177, Ex.Site)); }
        catch (ObjectDisposedException) { stoppedCannotSubmit = true; }
        Assert(stoppedCannotSubmit && !host.TryPublishPluginAtomicCatalogCandidate(preparedBeforeRemoval) &&
            afterRemoval.Compiled == null && afterRemoval.Submitted.Count == 0 && host.PluginAtomicCatalogPin == "",
            "no delayed candidate or stopped registrar can republish a removed owner");
    }

    private static void M7PluginRegistryLateValidator(string root)
    {
        var wire = new CapturingTransport();
        var id = IdentityCrypto.GenerateIdentity();
        using var host = OpenM7SavedCompass(root, wire, id, 105, out var cfg, out _, out _);
        var plugin = RegisterM7RegistryPlugin(host);
        var buyer = M7JoinSavedCompass(host, cfg, wire, id);
        var key = M7ReadinessKey(host, buyer);
        host.Tick(host.ClockMs + 500);
        ScopedSend(host, buyer.SessionId, new EconomyStateMsg { VanillaStock = true, HasFx = true, Rates = new[] { .22d, 2d, 3d, 4d } });
        Assert(host.InspectM7CompassReadiness(buyer, key).Fence == M7CompassFence.NativeBodyEvidenceMissing,
            "signed scope and native server price, but no positive body proof");

        ulong cut = host.Database.LastOperationId;
        int items = host.Database.Items.Count, packets = wire.Sent.Count, callbacks = 0;
        var before = host.CapturePluginAtomicRegistry();
        using var optional = plugin.Ctx.Events.Subscribe<WorldDayChangedEvent>(_ => callbacks++);
        Assert(host.RecheckPluginAtomicRegistry(before) == RegistryRead.Current &&
            host.InspectM7CompassReadiness(buyer, key).Fence == M7CompassFence.NativeBodyEvidenceMissing,
            "late read-only telemetry is not a purchase validator");
        using (plugin.Ctx.Events.Subscribe<EconomyOpValidatingEvent>(_ => callbacks++))
        {
            Assert(host.RecheckPluginAtomicRegistry(before) == RegistryRead.UnqualifiedTradeValidator &&
                host.InspectM7CompassReadiness(buyer, key).Fence == M7CompassFence.ServerMerchantUnavailable,
                "a v4 wallet validator added after capture is not invisible to the final read point");
        }

        WorldServerHost.PluginAtomicRegistrySnapshot blocked;
        using (plugin.Ctx.Events.Subscribe<ItemOpValidatingEvent>(_ => callbacks++))
        {
            blocked = host.CapturePluginAtomicRegistry();
            Assert(blocked.HasUnqualifiedTradeValidator &&
                host.RecheckPluginAtomicRegistry(before) == RegistryRead.UnqualifiedTradeValidator,
                "a late v4 item validator is also relevant to the composite purchase");
        }

        Assert(host.RecheckPluginAtomicRegistry(blocked) == RegistryRead.UnqualifiedTradeValidator &&
            host.RecheckPluginAtomicRegistry(host.CapturePluginAtomicRegistry()) == RegistryRead.Current &&
            host.InspectM7CompassReadiness(buyer, key).Fence == M7CompassFence.NativeBodyEvidenceMissing,
            "do not reuse a blocked observation after removal; a fresh snapshot behaves as before");
        Assert(callbacks == 0 && host.Database.LastOperationId == cut && host.Database.Items.Count == items &&
            buyer.PreparedNativeShelfQuote == null && wire.Sent.Count == packets &&
            host.WalTx.AtomicIntents.GetStatus(buyer.PlayerId, key, buyer.CurrentAtomicIntentRoute(), 1000).Status ==
                AtomicIntentStatus.NotOpenAtCut,
            "interleaved read-only checks invoke no plugin callbacks, produce no packet, quote, item or journal operation");
    }
}
