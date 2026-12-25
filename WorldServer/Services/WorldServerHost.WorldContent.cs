using System;
using System.IO;
using SailwindCoop.Net;

namespace SailwindCoop.WorldServer
{
    public sealed partial class WorldServerHost
    {
        private WorldContentCatalog _worldContent;

        private void PrepareWorldContentCatalog()
        {
            string path = Path.Combine(_worldDir, WorldContentCatalog.FileName);
            Database.Sidecars.TryGetValue(WorldContentCatalog.PinKey, out byte[] pin);
            if (!File.Exists(path))
            {
                if (pin != null)
                    throw new InvalidDataException("This world requires its pinned world content catalog.");
                return;
            }

            var catalog = WorldContentCatalog.Read(path, ItemCatalog);
            if (pin == null)
            {
                foreach (var item in Database.Items.Values)
                    if (catalog.Prefabs.ContainsKey(item.PrefabIndex))
                        throw new InvalidDataException("The world content catalog conflicts with an existing item prefab.");
            }
            else
            {
                if (pin.Length != catalog.Digest.Length)
                    throw new InvalidDataException("Invalid world content pin.");
                for (int i = 0; i < pin.Length; ++i)
                    if (pin[i] != catalog.Digest[i])
                        throw new InvalidDataException("World content catalog differs from the pinned file. Restore the original catalog.");
            }

            // The operator's file, not any joining client, selects and pins the policy.
            ModCompat.ConfigureWorldContent(catalog);
            if (pin == null)
            {
                Database.Sidecars.Add(WorldContentCatalog.PinKey, catalog.Digest);
                if (WriteAndPruneCheckpoint(adminBaseline: true) == null)
                    throw new IOException("Unable to checkpoint the world content catalog.");
            }
            // Only a parsed, exact pinned catalog reaches this point. Both launch shells use this
            // composition; nothing is loaded from a guest or from a managed plugin assembly.
            foreach (var package in catalog.Mods.Values)
                if (package.Repair != null)
                    Economy.RegisterModWorldRecipe(package.Registration.ModId, package.Registration.SchemaVersion, package.Repair.Build);
            _worldContent = catalog;
            EmitLog("[Mods] Pinned World Content v" + catalog.SchemaVersion + " catalog loaded.");
        }

        private void GrantWorldContentStarterBeltBeforeBootstrap(WorldClientSession session)
        {
            if (_worldContent == null || session == null || session.PlayerId == Guid.Empty ||
                !Database.Players.TryGetValue(session.PlayerId, out var player)) return;
            // Normal initial-spawn-capable clients have already completed their
            // spawn here. Legacy admitted clients can keep that flag false, but
            // a confirmed baseline still owns its canonical belt. Do not occupy
            // a pending private imported owner's slot before its restore can run.
            if (!player.HasCompletedInitialSpawn && VanillaOwnerImport.HasPending(Database) &&
                MayClaimPrivateImport(session.PlayerId, session.IdentityPubKeyHex)) return;
            // Herald's scroll is preferred immediately after the built-in Guide, even when
            // another installed starter uses a smaller prefab number. Keep deterministic
            // numeric order for the other approved products; existing grants are never moved.
            var starter = new System.Collections.Generic.List<WorldContentCatalog.Product>();
            foreach (var product in _worldContent.Prefabs.Values)
                if (product.StarterBelt && UsesWorldContentCatalog(session, product.Mod.Registration.ModId))
                    starter.Add(product);
            starter.Sort((a, b) =>
            {
                int preferred = IsPreferredHeraldStarter(b).CompareTo(IsPreferredHeraldStarter(a));
                return preferred != 0 ? preferred : a.Box.CompareTo(b.Box);
            });
            foreach (var product in starter)
            {
                string key = WorldContentStarterBeltLedger.Key(product.Mod.Registration.ModId, product.Key, session.PlayerId);
                if (Database.Sidecars.ContainsKey(key)) continue;
                if (!WorldContentStarterBeltLedger.HasRoom(Database))
                {
                    EmitLog("[Mods] Starter belt grant deferred: world checkpoint sidecar capacity is exhausted.");
                    break;
                }
                Economy.GrantWorldContentStarterBelt(session.PlayerId, _worldContent, product, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            }
            // A full belt is intentionally unchanged. The next authenticated
            // bootstrap retries before its closed snapshot, never by client mint.
        }

        private static bool IsPreferredHeraldStarter(WorldContentCatalog.Product product) =>
            string.Equals(product.Mod.Registration.ModGuid, "com.pander33.sailwind.heraldchat.content", StringComparison.Ordinal) &&
            string.Equals(product.Key, "herald-scroll", StringComparison.Ordinal);

        private bool NeedsWorldContentStarterBeltGrant(WorldClientSession session)
        {
            if (_worldContent == null || session == null || session.PlayerId == Guid.Empty ||
                !Database.Players.TryGetValue(session.PlayerId, out var player)) return false;
            if (!player.HasCompletedInitialSpawn && VanillaOwnerImport.HasPending(Database) &&
                MayClaimPrivateImport(session.PlayerId, session.IdentityPubKeyHex)) return false;
            return Economy.CanGrantWorldContentStarterBelt(session.PlayerId, _worldContent,
                modId => UsesWorldContentCatalog(session, modId));
        }

        private bool NeedsCoopGuideBeltGrant(WorldClientSession session)
        {
            if (session == null || session.PlayerId == Guid.Empty ||
                !Database.Players.TryGetValue(session.PlayerId, out var player)) return false;
            if (!player.HasCompletedInitialSpawn && VanillaOwnerImport.HasPending(Database) &&
                MayClaimPrivateImport(session.PlayerId, session.IdentityPubKeyHex)) return false;
            return Economy.CanGrantCoopGuideBelt(session.PlayerId);
        }

        private void GrantCoopGuideBeltBeforeBootstrap(WorldClientSession session)
        {
            if (session == null || session.PlayerId == Guid.Empty ||
                !Database.Players.TryGetValue(session.PlayerId, out var player)) return;
            if (!player.HasCompletedInitialSpawn && VanillaOwnerImport.HasPending(Database) &&
                MayClaimPrivateImport(session.PlayerId, session.IdentityPubKeyHex)) return;
            string key = CoopGuideScrollPolicy.SidecarKey(session.PlayerId);
            if (Database.Sidecars.ContainsKey(key)) return;
            if (!WorldContentStarterBeltLedger.HasRoom(Database))
            {
                EmitLog("[CoopGuide] Belt grant deferred: world checkpoint sidecar capacity is exhausted.");
                return;
            }
            Economy.GrantCoopGuideBelt(session.PlayerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        }
        internal bool IsWorldContentPrefab(int prefab) =>
            _worldContent != null && _worldContent.Prefabs.ContainsKey(prefab);

        private bool UsesWorldContentCatalog(WorldClientSession session, uint modId)
        {
            return session?.ModApis != null && _worldContent != null &&
                _worldContent.Mods.TryGetValue(modId, out var mod) && Array.Exists(session.ModApis, mod.Matches);
        }

        internal bool IsManagedConsumablePrefab(WorldClientSession session, int prefab) =>
            IsWorldContentPrefab(prefab) || (ModConsumable.IsPrefab(prefab) && UsesConsumableCatalog(session));
    }
}
