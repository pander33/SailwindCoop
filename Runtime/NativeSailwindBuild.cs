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
        private static bool _missionSceneVerified;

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
                string scene = profile.GameVersion == "1.0.3"
                    ? "14b86e89a53e431dba255e63be6a9650f9f32f70e788678fd9f74cbfee39d0ad"
                    : "d99ee3a127a404d7e455806a1ebdbac9806ea47af3f497fff3e8c30185094508";
                string metadata = profile.GameVersion == "1.0.3"
                    ? "6e3db89d5266eee7ee6808ad2a9995df5706abfd762cb1294cfdabff85e4e6df"
                    : "b47b489be66e056e1e9ac2f53cebd46cf5f6bc247b8119c83c89c80266652bb4";
                _missionSceneVerified = (profile.GameVersion == "1.0.3" || profile.GameVersion == "1.0.2") &&
                    MatchFile("level24", scene) && MatchFile("globalgamemanagers.assets", metadata);
                if (!_missionSceneVerified)
                    Plugin.Logger?.LogWarning("[GameBuild] Native freight scene does not match; prepared freight is unavailable.");
            }
            catch (Exception error)
            {
                Plugin.Logger?.LogWarning("[GameBuild] Could not verify the native freight scene (" +
                    error.GetType().Name + "). Other native capabilities are unchanged.");
            }
        }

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
