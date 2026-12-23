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
        private static SailwindBuildCapability _nativeCapabilities;
        private static bool _missionSceneVerified, _recoverySceneVerified, _onsenSceneVerified;
        internal static string CaulkCatalogIdentity { get; private set; } = "";
        // Only Initialize publishes an exact live-module identity. Structural
        // fallback contracts do not impersonate a previously surveyed build.
        internal static SailwindBuildProfile ObservedExactProfile => _profile;

        internal static NativeMooringLayout MooringLayout { get; private set; }
        internal static bool SavesMooringLength => MooringLayout == NativeMooringLayout.SavedLength;

        // Called once from the plugin startup, before Harmony. Feature checks
        // never read the native DLL, even when a patch is rebuilt or a peer joins.
        internal static void Initialize()
        {
            if (_attempted) return;
            _attempted = true;
            try
            {
                var assembly = typeof(EconomyUI).Assembly;
                string label = Application.version;
                var loaded = assembly.ManifestModule.ModuleVersionId;
                using (var input = File.OpenRead(assembly.Location))
                using (var sha256 = SHA256.Create())
                {
                    var found = SailwindBuildProfile.FindClient(label, IdentityCrypto.ToHex(sha256.ComputeHash(input)));
                    // Never qualify a module installed on disk after process startup.
                    if (found != null && loaded == found.ModuleId)
                    {
                        _profile = found;
                        MooringLayout = found.AssemblySha256 == SailwindBuildProfile.Assembly106
                            ? NativeMooringLayout.SavedLength : NativeMooringLayout.Legacy;
                        if (found.Supports(SailwindBuildCapability.NativeConsumptionV1))
                            _nativeCapabilities = NativeGameplayAssets.Verify(Application.dataPath);
                        VerifyMissionScene(found);
                        VerifyRecoveryScene(found);
                        VerifyOnsenScene(found);
                    }
                    else if (SailwindBuildProfile.IsNativePatchFamily(label))
                    {
                        input.Position = 0;
                        var code = NativeGameplayShape.Verify(input, loaded, label, out var layout);
                        MooringLayout = layout;
                        var prefabs = NativeGameplayAssets.Verify(Application.dataPath);
                        _nativeCapabilities = code & prefabs;
                        if ((code & SailwindBuildCapability.VanillaMissionScene) != 0)
                            _missionSceneVerified = VerifyKnownFreightData();
                        Plugin.Logger?.LogInfo("[GameBuild] Native contract probe: " + _nativeCapabilities +
                            "; freight scene " + (_missionSceneVerified ? "verified." : "not qualified."));
                    }
                    VerifyCaulkCatalog(_profile);
                }
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify the native binary (" + error.GetType().Name +
                    "). Build-dependent features are disabled.");
            }
        }

        // A DLL-only hotfix may use a surveyed freight scene. A changed scene cannot
        // change server hand-in positions, port regions or grants solely via its version label.
        private static bool VerifyKnownFreightData()
        {
            try
            {
                foreach (var known in new[] { SailwindBuildProfile.FindClient("1.0.6", SailwindBuildProfile.Assembly106),
                    SailwindBuildProfile.FindClient("1.0.5", SailwindBuildProfile.Assembly105),
                    SailwindBuildProfile.FindClient("1.0.4", SailwindBuildProfile.Assembly104) })
                    if (MatchFile("level24", known.MissionSceneDigest) && MatchFile("globalgamemanagers.assets", known.MissionMetadataDigest))
                        return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
            { Plugin.Logger?.LogWarning("[GameBuild] Native freight evidence is unavailable; other verified adapters are unchanged."); }
            return false;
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
            // All peers need both the loaded code shape (or exact known module) and the sampled
            // directory, oakum root/components and MonoScripts. Freight is not a dependency.
            if ((_nativeCapabilities & SailwindBuildCapability.NativeCaulk) == 0) return;
            CaulkCatalogIdentity = NativeCaulkCatalog.ContractDigest;
            // Keep interoperability with older CAP11 servers for the actually pinned 1.0.4.
            // A new/structurally matched binary never claims the old assembly or scene digest.
            if (profile?.AssemblySha256 != SailwindBuildProfile.Assembly104 || !_missionSceneVerified) return;
            try
            {
                if (MatchFile("sharedassets1.assets", NativeCaulkCatalog.Legacy104PrefabDigest))
                    CaulkCatalogIdentity = NativeCaulkCatalog.Legacy104Digest;
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Plugin.Logger?.LogInfo("[GameBuild] Legacy 1.0.4 caulking identity unavailable; using the verified native contract.");
            }
        }

        private static bool MatchFile(string name, string expected)
        {
            using (var input = File.OpenRead(Path.Combine(Application.dataPath, name)))
            using (var sha256 = SHA256.Create())
                return string.Equals(IdentityCrypto.ToHex(sha256.ComputeHash(input)), expected, StringComparison.OrdinalIgnoreCase);
        }

        internal static bool Supports(SailwindBuildCapability capability)
        {
            if (capability == SailwindBuildCapability.None) return false;
            var requiredAssets = capability & NativeGameplayAssets.Domains;
            if ((_nativeCapabilities & requiredAssets) != requiredAssets ||
                ((capability & SailwindBuildCapability.VanillaMissionScene) != 0 && !_missionSceneVerified)) return false;
            var optional = capability & ~SailwindBuildProfile.SharedNative;
            return optional == SailwindBuildCapability.None || _profile?.Supports(optional) == true;
        }
    }
}
