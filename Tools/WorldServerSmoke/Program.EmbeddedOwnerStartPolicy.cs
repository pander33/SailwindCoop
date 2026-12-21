using System;
using System.Collections.Generic;
using System.IO;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

internal static partial class Program
{
    private static void SetupM3InertOwnerCatalog(ServerModSharing catalog, string root) =>
        catalog.ConfigureExplicitHostPlugins(root, () => new List<LoadedPlugin>(), () => Array.Empty<string>(), () => false);

    private static void M3PreparedOwnerAccessRules(string root)
    {
        string worlds = Path.Combine(root, "m3-owner-access");
        string key = M4LocalOwner(root, out Guid player);
        var local = IdentityCrypto.ReadExistingKeyFile(key);
        string publicKey = IdentityCrypto.ToHex(local.PublicKey);
        Array.Clear(local.PrivateKey, 0, local.PrivateKey.Length);
        Guid id;
        using (var seed = M4SeedOwnedWorld(worlds, key, out id))
            Assert(seed.TryFinalizeShutdown(out _), "close the disposable seed");
        var selected = EmbeddedOwnedWorld.SelectCurrent(worlds, id, key);
        string cfgPath = Path.Combine(selected.WorldDirectory, "server.config.json");
        var cfg = ServerConfig.FromJson(File.ReadAllText(cfgPath));
        using var candidate = new EmbeddedStartCandidates();

        void Denied(string label)
        {
            File.WriteAllText(cfgPath, cfg.ToJson());
            var before = M4FileSnapshot(selected.WorldDirectory);
            Assert(candidate.TryPrepare(selected.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(selected), out var ticket) &&
                !candidate.CanUseSelectedOwnerAccess(ticket, key, player, publicKey) &&
                candidate.TryCancel(ticket) && M4SameFiles(selected.WorldDirectory, before), label);
        }

        cfg.WhitelistIds.Add(Guid.NewGuid().ToString("N"));
        Denied("ordinary allowlist miss is refused before opening without inserting the owner");
        cfg.WhitelistIds.Clear();
        cfg.WhitelistIds.Add(publicKey);
        cfg.AdminIds.Add(player.ToString("N"));
        cfg.BlacklistIds.Add(publicKey);
        Denied("a real ban wins even if the owner is explicitly allowed and is an existing operator");
        cfg.BlacklistIds.Clear();
        cfg.AdminIds.Clear();
        cfg.RequireVerifiedSteamIdentity = true;
        Denied("owner-only loopback cannot weaken a required Steam verification policy");
        cfg.RequireVerifiedSteamIdentity = false;
        cfg.EnableServerPlugins = true;
        File.WriteAllText(cfgPath, cfg.ToJson());
        var beforePlugin = M4FileSnapshot(selected.WorldDirectory);
        M4OwnedRefuses(() => candidate.TryPrepare(selected.WorldDirectory,
            PlayableWorldSelection.ForOwnedWorld(selected), out _), "standalone Dedicated");
        Assert(!candidate.HasCandidate && M4SameFiles(selected.WorldDirectory, beforePlugin),
            "mandatory Dedicated plugins are refused in the common factory before acquiring or changing a writer");

        cfg.EnableServerPlugins = false;
        File.WriteAllText(cfgPath, cfg.ToJson());
        Assert(candidate.TryPrepare(selected.WorldDirectory, PlayableWorldSelection.ForOwnedWorld(selected), out var stale) &&
            candidate.CanUseSelectedOwnerAccess(stale, key, player, publicKey), "prepare the exact originally allowed generation");
        using (var writer = M4PrepareOwned(selected).Open(new NullTransport()))
            Assert(writer.TryFinalizeShutdown(out _), "a separate valid writer publishes the replacement generation");
        var replacement = M4FileSnapshot(selected.WorldDirectory);
        M4OwnedRefuses(() => candidate.TryOpen(stale), "Embedded world changed");
        Assert(!candidate.HasCandidate && M4SameFiles(selected.WorldDirectory, replacement),
            "the stale approved descriptor cannot open or rewrite the successor under the writer lock");
    }
}
