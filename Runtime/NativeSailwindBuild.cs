using System;
using System.IO;
using System.Security.Cryptography;
using SailwindCoop.Net;
using SailwindCoop.WorldServer;
using UnityEngine;

namespace SailwindCoop.Runtime
{
    internal static class NativeSailwindBuild
    {
        private static SailwindBuildProfile _profile;
        private static bool _attempted;
        private static bool _missionSceneVerified, _recoverySceneVerified, _onsenSceneVerified, _caulkVerified;

        // Called once from the plugin startup, before Harmony. Feature checks
        // never read the native DLL, even when a patch is rebuilt or a peer joins.
        internal static void Initialize()
        {
            if (_attempted) return;
            _attempted = true;
            try
            {
                var assembly = typeof(EconomyUI).Assembly;
                using (var input = File.OpenRead(assembly.Location))
                using (var sha256 = SHA256.Create())
                {
                    var found = SailwindBuildProfile.FindClient(Application.version, IdentityCrypto.ToHex(sha256.ComputeHash(input)));
                    // Do not mistake a new DLL on disk for an already loaded module.
                    if (found != null && assembly.ManifestModule.ModuleVersionId == found.ModuleId)
                    {
                        _profile = found;
                        VerifyMissionScene(found);
                        VerifyRecoveryScene(found);
                        VerifyOnsenScene(found);
                        VerifyCaulkCatalog(found);
                        return;
                    }
                }
                Plugin.Logger?.LogWarning("[GameBuild] Native binary does not match the running game. Build-dependent features are disabled.");
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify the native binary (" + error.GetType().Name +
                    "). Build-dependent features are disabled.");
            }
        }

        private static void VerifyMissionScene(SailwindBuildProfile profile)
        {
            if (!profile.Supports(SailwindBuildCapability.VanillaMissionScene)) return;
            try
            {
                // File identity is a separate proof from managed patch ABI.
                // Keep this one read at initialization, never in gameplay.
                _missionSceneVerified = !string.IsNullOrEmpty(profile.MissionSceneDigest) &&
                    !string.IsNullOrEmpty(profile.MissionMetadataDigest) &&
                    MatchFile("level24", profile.MissionSceneDigest) &&
                    MatchFile("globalgamemanagers.assets", profile.MissionMetadataDigest);
                if (!_missionSceneVerified)
                    Plugin.Logger?.LogWarning("[GameBuild] Native freight scene does not match; prepared freight is unavailable.");
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify the native freight scene (" +
                    error.GetType().Name + "). Other native capabilities are unchanged.");
            }
        }

        private static void VerifyRecoveryScene(SailwindBuildProfile profile)
        {
            // Reuse the exact level24 + globalgamemanagers.assets checks, but never
            // promote a freight grant alone into a recovery capability.
            if (!_missionSceneVerified || !NativeRecoveryCatalog.MatchesGame(profile.GameVersion,
                profile.AssemblySha256, NativeRecoveryCatalog.GameSceneDigest)) return;
            try { _recoverySceneVerified = MatchFile("globalgamemanagers", NativeRecoveryCatalog.ManagersDigest); }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify recovery settings (" + error.GetType().Name + ").");
            }
        }

        internal static bool TryRecoveryIdentity(out string assembly, out string scene)
        {
            assembly = scene = "";
            if (!_recoverySceneVerified || _profile == null) return false;
            assembly = _profile.AssemblySha256;
            scene = NativeRecoveryCatalog.GameSceneDigest;
            return true;
        }

        private static void VerifyOnsenScene(SailwindBuildProfile profile)
        {
            // An exact binary profile is necessary, but it does not grant hot springs by itself.
            // Verify the exact scene independently of the general mission build grant.
            if (!NativeOnsen104.Matches(profile.GameVersion, profile.AssemblySha256, NativeOnsen104.SceneDigest)) return;
            try
            {
                _onsenSceneVerified = MatchFile("level39", NativeOnsen104.SceneDigest) &&
                    MatchFile("globalgamemanagers", NativeOnsen104.SceneNamesDigest) &&
                    MatchFile("globalgamemanagers.assets", profile.MissionMetadataDigest);
                if (!_onsenSceneVerified)
                    Plugin.Logger?.LogWarning("[GameBuild] Native hot springs scene does not match.");
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify the hot springs scene (" +
                    error.GetType().Name + ").");
            }
        }

        internal static bool TryOnsenIdentity(out string assembly, out string scene)
        {
            assembly = scene = "";
            if (!_onsenSceneVerified || _profile == null) return false;
            assembly = _profile.AssemblySha256;
            scene = NativeOnsen104.SceneDigest;
            return true;
        }

        private static void VerifyCaulkCatalog(SailwindBuildProfile profile)
        {
            // The profile and mission scene verify the native assembly, prefab directory
            // and MonoScript metadata. Qualify oakum separately from other native features.
            if (!_missionSceneVerified || profile.GameVersion != NativeCaulkCatalog.GameVersion ||
                profile.AssemblySha256 != SailwindBuildProfile.Assembly104) return;
            try { _caulkVerified = MatchFile("sharedassets1.assets", NativeCaulkCatalog.PrefabAssetDigest); }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify oakum assets (" + error.GetType().Name + ").");
            }
        }

        internal static string CaulkCatalogIdentity => _caulkVerified ? NativeCaulkCatalog.CatalogDigest : "";

        private static bool MatchFile(string name, string expected)
        {
            using (var input = File.OpenRead(Path.Combine(Application.dataPath, name)))
            using (var sha256 = SHA256.Create())
                return string.Equals(IdentityCrypto.ToHex(sha256.ComputeHash(input)), expected, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Supports(SailwindBuildCapability capability) => _profile?.Supports(capability) == true &&
            ((capability & SailwindBuildCapability.VanillaMissionScene) == 0 || _missionSceneVerified);
    }
}
