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

        internal static bool Supports(SailwindBuildCapability capability) => _profile?.Supports(capability) == true;
    }
}
