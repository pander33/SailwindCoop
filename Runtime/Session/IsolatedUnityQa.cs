using System;
using System.IO;

namespace SailwindCoop.Runtime
{
    // Private QA binaries must not behave like an installable client, even
    // when accidentally copied to the real game directory.
    internal static class IsolatedUnityQa
    {
        internal const string RunEnvironment = "SAILWIND_COOP_UNITY_QA_RUN";
        internal const string NativeCompany = "Raw Lion Workshop";
#if ISOLATED_UNITY_QA
        internal static bool FixtureBuild => true;
#else
        internal static bool FixtureBuild => false;
#endif

#if EMBEDDED_OWNER_UNITY_QA
        private static string _verifiedOwnerConfig;
        private static string _verifiedOwnerRunRoot;
        internal static bool HasVerifiedOwnerRun => _verifiedOwnerConfig != null && _verifiedOwnerRunRoot != null;
#endif
        private static string _lockRoot;
        internal static string VerifiedRunId { get; private set; }
        internal static bool AllowsEndpoint(string host) => !FixtureBuild ||
            _lockRoot != null && IsNumericFixtureEndpoint(host);
        internal static bool IsNumericFixtureEndpoint(string host) =>
            string.Equals(host, "127.0.0.1", StringComparison.Ordinal);

        internal static string RequireLockRoot() => _lockRoot ??
            throw new InvalidOperationException("The private Unity QA process has no verified slot directory.");

        internal static bool TryConfigure(string game, string gameData, string configDirectory, string saves,
            string company, string product)
        {
            if (!FixtureBuild) return false;
#if EMBEDDED_OWNER_UNITY_QA
            _verifiedOwnerConfig = _verifiedOwnerRunRoot = null;
#endif
            string run = Environment.GetEnvironmentVariable(RunEnvironment);
            if (!TryResolveLayout(Path.GetTempPath(), Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                run, game, gameData, configDirectory, saves, company, product, out var validated)) return false;
            _lockRoot = validated;
            VerifiedRunId = run;
#if EMBEDDED_OWNER_UNITY_QA
            if (string.Equals(product, "SailwindCoopUnityQA_" + run + "_A", StringComparison.Ordinal))
            {
                _verifiedOwnerConfig = Path.GetFullPath(configDirectory);
                _verifiedOwnerRunRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "SailwindCoop.UnityQA", run));
            }
#endif
            return true;
        }

        // Paths are derived from a canonical unique run id, never supplied by
        // arbitrary flags. No writes or fallbacks during validation.
        internal static bool TryResolveLayout(string temp, string profile, string run, string game, string gameData,
            string configDirectory, string saves, string company, string product, out string lockRoot)
        {
            lockRoot = null;
            if (!Guid.TryParseExact(run, "N", out var id) || id == Guid.Empty || !string.Equals(run, id.ToString("N"), StringComparison.Ordinal)
                || !string.Equals(company, NativeCompany, StringComparison.Ordinal)) return false;
            string prefix = "SailwindCoopUnityQA_" + run;
            string copy = string.Equals(product, prefix + "_A", StringComparison.Ordinal) ? "clientA" :
                string.Equals(product, prefix + "_B", StringComparison.Ordinal) ? "clientB" : null;
            if (copy == null) return false;
            try
            {
                if (string.IsNullOrWhiteSpace(temp) || string.IsNullOrWhiteSpace(profile)) return false;
                string home = Path.Combine(temp, "SailwindCoop.UnityQA", run, copy);
                string expectedSaves = Path.Combine(profile, "AppData", "LocalLow", NativeCompany, product);
                string gameConfig = Path.Combine(home, "BepInEx", "config");
                string instanceLocks = Path.Combine(home, "qa-instances");
                if (!SamePath(game, home) || !SamePath(gameData, Path.Combine(home, "Sailwind_Data")) ||
                    !SamePath(configDirectory, gameConfig) || !SamePath(saves, expectedSaves) ||
                    !Directory.Exists(home) || !HasNoPathAliases(gameData) || !HasNoPathAliases(gameConfig) ||
                    !HasNoPathAliases(expectedSaves) || !HasNoPathAliases(instanceLocks)) return false;
                lockRoot = Path.GetFullPath(instanceLocks);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException || e is System.Security.SecurityException)
            { return false; }
        }

#if EMBEDDED_OWNER_UNITY_QA
        internal static bool IsVerifiedOwnerConfig(string configDirectory) =>
            _verifiedOwnerConfig != null && SamePath(configDirectory, _verifiedOwnerConfig) &&
            HasNoPathAliases(_verifiedOwnerConfig);

        internal static bool TryGetOwnerWorldRoot(out string root)
        {
            root = null;
            if (_verifiedOwnerRunRoot == null ||
                !IsVerifiedOwnerConfig(Path.Combine(_verifiedOwnerRunRoot, "clientA", "BepInEx", "config"))) return false;
            string candidate = Path.Combine(_verifiedOwnerRunRoot, "worlds");
            if (!HasNoPathAliases(candidate)) return false;
            root = candidate;
            return true;
        }

        internal static bool TryGetOwnerCandidateWorld(out string world)
        {
            world = null;
            if (_verifiedOwnerRunRoot == null || !HasNoPathAliases(_verifiedOwnerRunRoot)) return false;
            string candidate = Path.Combine(_verifiedOwnerRunRoot, "worlds", "embedded-owner");
            if (!HasNoPathAliases(candidate)) return false;
            world = candidate;
            return true;
        }

        internal static bool TryGetVerifiedOwnerWitness(string configDirectory, string plugins, out string witness)
        {
            witness = null;
            if (!IsVerifiedOwnerConfig(configDirectory) || string.IsNullOrWhiteSpace(plugins)) return false;
            string expected = Path.Combine(_verifiedOwnerRunRoot, "clientA", "BepInEx", "plugins");
            if (!SamePath(plugins, expected)) return false;
            string file = Path.Combine(expected, EmbeddedUnityManifestQa.WitnessFolder, EmbeddedUnityManifestQa.WitnessDll);
            if (!HasNoPathAliases(Path.GetDirectoryName(file)) || !TryVerifyExistingKeyFile(file, out bool present) || !present)
                return false;
            witness = file;
            return true;
        }

        internal static bool IsVerifiedOwnerKeyPath(string configDirectory, string file)
        {
            if (!IsVerifiedOwnerConfig(configDirectory) || string.IsNullOrWhiteSpace(file)) return false;
            string directory = Path.Combine(_verifiedOwnerConfig, "SailwindCoop");
            if (!SamePath(Path.GetDirectoryName(file), directory) || !HasNoPathAliases(directory)) return false;
            return TryVerifyExistingKeyFile(file, out bool primary) &&
                TryVerifyExistingKeyFile(file + ".bak", out bool backup) && (primary || backup);
        }

        private static bool TryVerifyExistingKeyFile(string path, out bool present)
        {
            present = false;
            try
            {
                var attrs = File.GetAttributes(path);
                present = (attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0;
                return present;
            }
            catch (FileNotFoundException) { return true; }
            catch (DirectoryNotFoundException) { return true; }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException || e is System.Security.SecurityException)
            { return false; }
        }
#endif

        private static bool SamePath(string actual, string expected) => !string.IsNullOrWhiteSpace(actual) &&
            string.Equals(Path.GetFullPath(actual).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                Path.GetFullPath(expected), StringComparison.OrdinalIgnoreCase);

        private static bool HasNoPathAliases(string path)
        {
            for (var dir = new DirectoryInfo(Path.GetFullPath(path)); dir != null; dir = dir.Parent)
            {
                FileAttributes attributes;
                try { attributes = File.GetAttributes(dir.FullName); }
                catch (FileNotFoundException) { continue; }
                catch (DirectoryNotFoundException) { continue; }
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                    return false;
            }
            return true;
        }
    }
}
