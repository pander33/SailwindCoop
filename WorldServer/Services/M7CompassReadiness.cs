using System;
using System.IO;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Server.Contracts.Atomics;

namespace SailwindCoop.WorldServer
{
    internal enum M7CompassFence
    {
        Unavailable, NoSavedAtomicCatalogProfile, UnverifiableCurrentCheckpoint, NoObservedLiteralPrimary, StaleSelectedWorld,
        UnsupportedNativeCatalog, ConflictingOperatorContent, SelectedSiteVerified, NoCurrentBuyer, ServerMerchantUnavailable,
        StaleMerchantRegistry, NativeBodyEvidenceMissing,
    }

    // Only a diagnostic for this read. It deliberately contains neither an
    // installed planner, offer amount, executable ticket nor a purchase handle.
    internal readonly struct M7CompassReadiness
    {
        internal readonly M7CompassFence Fence;
        internal readonly long Generation;
        internal readonly ulong SavedOperation;
        internal readonly string ProfilePin, CatalogPin;
        internal readonly int CatalogRevision;
        internal readonly ushort Site;
        internal readonly int Prefab;

        private M7CompassReadiness(M7CompassFence why, long generation, ulong operation, string profile,
            int revision, string catalog, ushort site, int prefab)
        {
            Fence = why; Generation = generation; SavedOperation = operation; ProfilePin = profile;
            CatalogPin = catalog; CatalogRevision = revision; Site = site; Prefab = prefab;
        }

        internal static M7CompassReadiness Blocked(M7CompassFence why) =>
            new M7CompassReadiness(why, 0, 0, "", 0, "", 0, 0);

        internal static M7CompassReadiness Selected(GenerationManifest current, AtomicCatalogManifestV1 installed,
            NativeCompassShelfBindings104.Binding binding) =>
            new M7CompassReadiness(M7CompassFence.SelectedSiteVerified, current.Generation, current.LastOperationId,
                current.DurableFingerprint(), installed.Revision, installed.Pin, binding.Site, binding.Prefab);

        internal M7CompassReadiness Block(M7CompassFence why) =>
            new M7CompassReadiness(why, Generation, SavedOperation, ProfilePin, CatalogRevision, CatalogPin, Site, Prefab);
    }

    public sealed partial class CheckpointWriter
    {
        private const DurableWorldFeatures M7ContentFeatures = DurableWorldFeatures.ScopedAuthorityV1 |
            DurableWorldFeatures.AtomicIntentV1 | DurableWorldFeatures.AtomicCatalogClosureV1;

        private string _observedAtomicContentCheckpointPin;

        // Only a verified literal-primary load or durable publication uses
        // this stamp. Reading/restoring a backup is not that observation.
        private static string FingerprintAtomicContentCheckpoint(GenerationManifest verified) =>
            verified != null && AtomicCatalogCheckpoint.IsRequired(verified.RequiredDurableFeatures)
                ? verified.DurableFingerprint() : null;

        // Private readiness inspection against the same current checkpoint loader
        // used by world preflight. It is not a hot-path per-click reader, and
        // cannot open, publish or migrate a world. No backup pointer is evidence
        // of the current selection even if ordinary startup could recover it.
        internal M7CompassReadiness InspectM7CompassContent(WorldDatabase live)
        {
            lock (_filesGate) return InspectM7CompassContentLocked(live);
        }

        private M7CompassReadiness InspectM7CompassContentLocked(WorldDatabase live)
        {
            if (_disposed || _lockStream?.CanWrite != true || _catalogPublicationFailure != null || CurrentGeneration <= 0 ||
                LoadedFromPreviousFallback || live == null)
                return M7CompassReadiness.Blocked(M7CompassFence.Unavailable);
            if (!live.IsDurableCommandWorld || (live.RequiredDurableFeatures & M7ContentFeatures) != M7ContentFeatures ||
                NativeShelfCheckoutWal.IsEnabled(live))
                return M7CompassReadiness.Blocked(M7CompassFence.NoSavedAtomicCatalogProfile);

            try
            {
                if (!TryLoadCurrentValidReadOnly(_worldDir, out var saved, out _, out var current))
                    return M7CompassReadiness.Blocked(M7CompassFence.UnverifiableCurrentCheckpoint);
                if (_observedAtomicContentCheckpointPin == null)
                    return M7CompassReadiness.Blocked(M7CompassFence.NoObservedLiteralPrimary);
                string observedProfile = current.DurableFingerprint();
                if (current.Generation != CurrentGeneration || observedProfile != _observedAtomicContentCheckpointPin ||
                    current.VerifiedWorldStateVersion != WorldDatabase.DurableCommandSchemaVersion ||
                    current.RequiredDurableFeatures != live.RequiredDurableFeatures || saved.LastOperationId > live.LastOperationId ||
                    current.LastOperationId != saved.LastOperationId || current.ServerTick != saved.ServerTick ||
                    current.WorldId != saved.WorldId || saved.WorldId != live.WorldId ||
                    saved.WorldEpoch != live.WorldEpoch || saved.WorldEpoch == 0 ||
                    AtomicIntentWal.ReadLineage(saved) != AtomicIntentWal.ReadLineage(live) ||
                    !live.Sidecars.TryGetValue(AtomicCatalogCheckpoint.SidecarKey, out var liveClosure) ||
                    !saved.Sidecars.TryGetValue(AtomicCatalogCheckpoint.SidecarKey, out var savedClosure) ||
                    !AtomicIntentCodec.Same(liveClosure, savedClosure))
                    return M7CompassReadiness.Blocked(M7CompassFence.StaleSelectedWorld);

                if (saved.Sidecars.ContainsKey(CatalogOverrideGuard.SidecarCatalogOverridesPin) ||
                    live.Sidecars.ContainsKey(CatalogOverrideGuard.SidecarCatalogOverridesPin) ||
                    !MatchesM7OptionalWorldContentPin(saved, live))
                    return M7CompassReadiness.Blocked(M7CompassFence.ConflictingOperatorContent);

                try
                {
                    ReadCheckpointTemplate(_worldDir, current, out string actualTemplate);
                    if (!string.Equals(actualTemplate, TemplateSha256, StringComparison.OrdinalIgnoreCase))
                        return M7CompassReadiness.Blocked(M7CompassFence.StaleSelectedWorld);
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
                {
                    return M7CompassReadiness.Blocked(M7CompassFence.UnverifiableCurrentCheckpoint);
                }

                var selection = AtomicCatalogCheckpoint.Read(saved.RequiredDurableFeatures, saved.Sidecars);
                var installedRegistry = new AtomicCatalogRegistryV1("1.0.5", selection.SelectedRevision,
                    new AtomicProviderDependency("vanilla", 1));
                // No resolver or provider pin is supplied by the caller. Rebuild only
                // the one audited, packaged vanilla source, at the save's revision.
                AtomicCompassShelf104.RegisterVerified(installedRegistry, "1.0.5", NativeCompassShelfBindings104.ContractPin);
                string selectedPin = null;
                foreach (var row in selection.References)
                    if (row.Revision == selection.SelectedRevision) selectedPin = row.Pin;
                var installed = AtomicInstalledCatalogV1.Bind(installedRegistry, selection.SelectedRevision, selectedPin);
                if (!NativeCompassShelfBindings104.TryGet(ModStateStore.AtomicModCompassPurchase.Site, out var binding) ||
                    !AtomicCompassShelf104.Accepts(installed.Manifest, binding) ||
                    !VanillaShelfSites.TryGet(binding.Site, out int prefab, out _) ||
                    binding.Prefab != prefab || prefab != ModStateStore.AtomicModCompassPurchase.Prefab)
                    return M7CompassReadiness.Blocked(M7CompassFence.UnsupportedNativeCatalog);

                // A diagnostic read must not accidentally compare a now-overtaken
                // witness after a pointer replacement by a different producer.
                var visible = GenerationManifest.FromJson(Encoding.UTF8.GetString(
                    ReadAllBytesShared(_currentManifestPath, maximumBytes: 64 * 1024)));
                if (visible.DurableFingerprint() != observedProfile)
                    return M7CompassReadiness.Blocked(M7CompassFence.StaleSelectedWorld);
                return M7CompassReadiness.Selected(current, installed.Manifest, binding);
            }
            catch (InvalidDataException)
            {
                // A sealed and persisted catalog still needs an exact installed
                // built-in provider. Legacy or different source pins stay closed.
                return M7CompassReadiness.Blocked(M7CompassFence.UnsupportedNativeCatalog);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is FormatException)
            {
                return M7CompassReadiness.Blocked(M7CompassFence.UnverifiableCurrentCheckpoint);
            }
        }

        private static bool MatchesM7OptionalWorldContentPin(WorldDatabase saved, WorldDatabase live)
        {
            bool hasSaved = saved.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out var savedPin);
            bool hasLive = live.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out var livePin);
            return hasSaved == hasLive && (!hasSaved || savedPin?.Length == 32 && AtomicIntentCodec.Same(savedPin, livePin));
        }
    }

    public sealed partial class WorldServerHost
    {
        // Closed only: assess the real saved merchant and real Playing buyer.
        // Call only from the host event loop during readiness inspection (not
        // per-click). No protocol/SDK registration or AtomicIntent writer call.
        internal M7CompassReadiness InspectM7CompassReadiness(WorldClientSession buyer, AtomicIntentKey key)
        {
            if (WalTx == null || WalTx.IsReadOnly || Storage?.Database == null || Checkpoints == null ||
                Sessions == null || PluginHost == null || Clusterer == null)
                return M7CompassReadiness.Blocked(M7CompassFence.Unavailable);
            try
            {
                return WalTx.CaptureCommitted(db =>
                {
                    if (!ReferenceEquals(db, Storage.Database) || !ReferenceEquals(db, Database))
                        return M7CompassReadiness.Blocked(M7CompassFence.StaleSelectedWorld);
                    var content = Checkpoints.InspectM7CompassContent(db);
                    if (content.Fence != M7CompassFence.SelectedSiteVerified) return content;
                    if (!HasExclusiveM7VanillaMerchantSource(db, content, out var pluginRegistry))
                        return content.Block(M7CompassFence.ConflictingOperatorContent);

                    if (!key.Valid || !Guid.TryParse(db.WorldId, out var world) || key.WorldId != world ||
                        key.WorldEpoch != db.WorldEpoch || key.Lineage != AtomicIntentWal.ReadLineage(db) ||
                        !TryGetAtomicShelfRoute(buyer, key, out _) || !_sessionsByNetId.TryGetValue(buyer.NetId, out var current) ||
                        !ReferenceEquals(current, buyer) || !Sessions.TryGetByPlayerId(buyer.PlayerId, out current) ||
                        !ReferenceEquals(current, buyer))
                        return content.Block(M7CompassFence.NoCurrentBuyer);

                    // Use the startup's compiled T5 producer, not an injected
                    // ResolveQualifiedNativeShelfOffer or a mod's quoted price.
                    if (pluginRegistry.HasUnqualifiedTradeValidator ||
                        !TryQualifiedNativeShelf(buyer, content.Site, ResolveShelfPilotOffer, out var offer) ||
                        !CanActAtNativeShelf(buyer, new NativeShelfCheckoutWire.Intent(key.IntentId, content.Site,
                            buyer.Routing.BubbleId, buyer.Routing.BubbleEpoch, 0), offer, ResolveShelfPilotOffer))
                        return content.Block(M7CompassFence.ServerMerchantUnavailable);

                    // A late submission/compile or validator subscription
                    // cannot reuse the previous read as a current merchant result.
                    var registryState = RecheckPluginAtomicRegistry(pluginRegistry);
                    if (registryState == PluginAtomicRegistryReadState.Changed)
                        return content.Block(M7CompassFence.StaleMerchantRegistry);
                    if (registryState == PluginAtomicRegistryReadState.UnqualifiedTradeValidator)
                        return content.Block(M7CompassFence.ServerMerchantUnavailable);

                    // The save proves the site and server market, not the buyer's
                    // current native shop body. The existing shelf grant is only
                    // for the legacy 1.0.4 pilot and cannot qualify this 1.0.5 lane.
                    // Neither generic scoped/join readiness nor an immutable pin
                    // supplies that missing producer. Do not construct a witness.
                    return content.Block(M7CompassFence.NativeBodyEvidenceMissing);
                });
            }
            catch (InvalidOperationException) { return M7CompassReadiness.Blocked(M7CompassFence.Unavailable); }
            catch (IOException) { return M7CompassReadiness.Blocked(M7CompassFence.Unavailable); }
        }
    }
}
