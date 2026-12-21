using System;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        // The sealed 1.0.5 T8 pack remains the only qualified source for this
        // narrow diagnostic. Other catalogs never complete or modify that pack,
        // even when registrations or compiled facts name the same native site.
        private bool HasExclusiveM7VanillaMerchantSource(WorldDatabase db, M7CompassReadiness content,
            out PluginAtomicRegistrySnapshot pluginRegistry)
        {
            pluginRegistry = null;
            try
            {
                if (CatalogOverrides == null || CatalogOverrides.HasAnyOverride ||
                    !string.IsNullOrEmpty(CatalogOverrides.CombinedPinHex) ||
                    !string.IsNullOrEmpty(ItemCatalog?.OverrideDigestHex) ||
                    !string.IsNullOrEmpty(VesselCatalog?.OverrideDigestHex) ||
                    !string.IsNullOrEmpty(Ports?.OverrideDigestHex) ||
                    !string.IsNullOrEmpty(SailCatalog?.OverrideDigestHex) ||
                    M7PathPresent(Path.Combine(_worldDir, ItemCatalogService.OverrideFileName)) ||
                    M7PathPresent(Path.Combine(_worldDir, VesselCatalogService.OverrideFileName)) ||
                    M7PathPresent(Path.Combine(_worldDir, PortCatalogService.OverrideFileName)) ||
                    M7PathPresent(Path.Combine(_worldDir, SailCatalogService.OverrideFileName)) ||
                    !NativeCompassShelfBindings104.TryGet(content.Site, out var vanilla) ||
                    !VanillaShelfSites.TryGet(content.Site, out var prefab, out var anchor) || prefab != content.Prefab)
                    return false;

                // The live coordinator and the selected source must still
                // agree. An unselected source, removed file, or changed pin
                // is not evidence that the formerly selected contents remain.
                if (ModCompat == null || !ReferenceEquals(_worldContent, ModCompat.WorldContent))
                    return false;
                string path = Path.Combine(_worldDir, WorldContentCatalog.FileName);
                bool hasPin = db.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out var pin);
                if (_worldContent == null)
                {
                    if (hasPin || M7PathPresent(path)) return false;
                }
                else
                {
                    if (!hasPin || pin?.Length != 32 || !AtomicIntentCodec.Same(pin, _worldContent.Digest) ||
                        !MatchesM7WorldContentSource(path, pin) || _worldContent.Prefabs.ContainsKey(prefab))
                        return false;
                    foreach (var offer in _worldContent.Offers)
                        if (offer == null || offer.Product == null || offer.NativeSite == content.Site ||
                            offer.Product.Box == prefab || offer.Product.Unit == prefab ||
                            NativeShelfGeometry.Same(offer.Position, anchor))
                            return false;
                }

                // One observation of the raw and published registries. A
                // lagging but unrelated compilation is not itself a conflict.
                var registry = CapturePluginAtomicRegistry();
                var compiled = registry.Compiled;
                if (compiled != null && (compiled.TryGetShelfSite(content.Site, out _) ||
                    compiled.TryGetOffer(vanilla.OfferKey, out _) || compiled.DeclaresNativePrefab(prefab)))
                    return false;
                foreach (var pack in registry.Submitted)
                {
                    if (pack == null) return false;
                    foreach (var item in pack.Items)
                        if (item == null || item.NativePrefab == prefab || item.Key == vanilla.ItemKey) return false;
                    foreach (var offer in pack.Offers)
                        if (offer == null || offer.NativeSite == content.Site || offer.Key == vanilla.OfferKey) return false;
                    foreach (var decorator in pack.Decorators)
                        if (decorator == null || decorator.OfferKey == vanilla.OfferKey) return false;
                }
                pluginRegistry = registry;
                return true;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is InvalidDataException)
            {
                return false;
            }
        }

        private static bool M7PathPresent(string path)
        {
            // File.Exists also returns false for denied access and directories.
            // Only confirmed absence permits this diagnostic to continue.
            try { File.GetAttributes(path); return true; }
            catch (FileNotFoundException) { return false; }
            catch (DirectoryNotFoundException) { return false; }
        }

        private static bool MatchesM7WorldContentSource(string path, byte[] pinned)
        {
            if ((File.GetAttributes(path) & (FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0)
                return false;
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            long length = stream.Length;
            if (length < 2 || length > WorldContentCatalog.MaxDocumentBytes) return false;
            using var reader = new BinaryReader(stream);
            byte[] exact = reader.ReadBytes((int)length);
            if (exact.Length != length || stream.ReadByte() != -1) return false;
            using var hash = SHA256.Create();
            return AtomicIntentCodec.Same(pinned, hash.ComputeHash(exact));
        }
    }
}
