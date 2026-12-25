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
        private static bool _missionSceneVerified, _exactMissionSceneVerified, _recoverySceneVerified, _onsenSceneVerified;
        internal static string CaulkCatalogIdentity { get; private set; } = "";
        // Only Initialize publishes an exact live-module identity. Structural
        // contracts do not impersonate a previously surveyed build profile.
        internal static SailwindBuildProfile ObservedExactProfile => _profile;
        internal static Guid VerifiedModuleId { get; private set; }
        internal static bool SoloCopyVerified { get; private set; }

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
                        _profile = found;

                    if (SailwindBuildProfile.IsNativePatchFamily(label) && loaded != Guid.Empty)
                    {
                        input.Position = 0;
                        var code = NativeGameplayShape.Verify(input, loaded, out var layout, out bool soloCopyCode);
                        if (code != SailwindBuildCapability.None || layout != NativeMooringLayout.Unsupported)
                            VerifiedModuleId = loaded;
                        MooringLayout = layout;

                        MonoScriptTable scripts = null;
                        try { scripts = MonoScriptTable.Load(Application.dataPath); }
                        catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                            e is InvalidDataException || e is ArgumentException || e is OverflowException)
                        {
                            Plugin.Logger?.LogWarning("[GameBuild] Could not index native MonoScripts (" + e.GetType().Name + ").");
                        }

                        var prefabs = scripts != null
                            ? NativeGameplayAssets.Verify(Application.dataPath, scripts)
                            : SailwindBuildCapability.None;
                        _nativeCapabilities = code & prefabs;

                        var scene = scripts != null
                            ? NativeFreightScene.Analyze(Application.dataPath, scripts)
                            : default;
                        if (_profile != null)
                            VerifyMissionScene(_profile);
                        if ((code & SailwindBuildCapability.VanillaMissionScene) != 0 && scene.FreightVerified)
                            _missionSceneVerified = true;
                        else if (_exactMissionSceneVerified)
                            _missionSceneVerified = true;

                        SoloCopyVerified = VerifiedModuleId == loaded && soloCopyCode &&
                            layout == NativeMooringLayout.SavedLength && scene.SoloCopyVerified;

                        Plugin.Logger?.LogInfo("[GameBuild] Native contract probe (" + label + "): " + _nativeCapabilities +
                            "; mooring=" + MooringLayout +
                            "; freight=" + (_missionSceneVerified ? "verified" : "unavailable") +
                            "; soloCopy=" + (SoloCopyVerified ? "verified" : "unavailable") + ".");
                    }
                    else if (_profile != null)
                    {
                        VerifyMissionScene(_profile);
                        _missionSceneVerified = _exactMissionSceneVerified;
                    }

                    if (_profile != null)
                    {
                        VerifyRecoveryScene(_profile);
                        VerifyOnsenScene(_profile);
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

        // Exact file-level scene pin used for legacy 1.0.2/1.0.3 freight fallback and
        // exact-pin optional capabilities (1.0.3 recovery, 1.0.4 legacy CAP11 interop).
        private static void VerifyMissionScene(SailwindBuildProfile profile)
        {
            if (!profile.Supports(SailwindBuildCapability.VanillaMissionScene)) return;
            try
            {
                _exactMissionSceneVerified = !string.IsNullOrEmpty(profile.MissionSceneDigest) &&
                    !string.IsNullOrEmpty(profile.MissionMetadataDigest) &&
                    MatchFile("level24", profile.MissionSceneDigest) &&
                    MatchFile("globalgamemanagers.assets", profile.MissionMetadataDigest);
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify the exact native scene pin (" +
                    error.GetType().Name + "). Other native capabilities are unchanged.");
            }
        }

        private static void VerifyRecoveryScene(SailwindBuildProfile profile)
        {
            // Recovery requires the exact level24 + globalgamemanagers.assets pin, never
            // semantic freight verification alone.
            if (!_exactMissionSceneVerified || !NativeRecoveryCatalog.MatchesGame(profile.GameVersion,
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
            // Keep interoperability with older CAP11 servers for the actually pinned 1.0.4
            // (requires the exact 1.0.4 level24 + globalgamemanagers.assets + sharedassets1.assets pins).
            if (profile?.AssemblySha256 != SailwindBuildProfile.Assembly104 || !_exactMissionSceneVerified) return;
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
