#if EMBEDDED_OWNER_UNITY_QA
using System;
using System.Collections;
using System.IO;
using BepInEx;
using SailwindCoop.Net;
using SailwindCoop.Sync;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Runtime
{
    internal static class EmbeddedUnityManifestQa
    {
        internal const string WitnessGuid = "com.sailwind.coop.qa.embedded-manifest-witness";
        internal const string WitnessVersion = "1.0.0";
        internal const string WitnessFolder = "EmbeddedOwnerManifestQa";
        internal const string WitnessDll = "SailwindCoop.EmbeddedOwnerManifestQa.dll";

        internal const string ObservationEnvironment = "SAILWIND_COOP_UNITY_QA_OBSERVE_WITNESS_SHA";

        internal const string ObservationNonceEnvironment = "SAILWIND_COOP_UNITY_QA_OBSERVE_NONCE";

        internal static bool TryRequestObserver(out string pin)
        {
            pin = Environment.GetEnvironmentVariable(ObservationEnvironment);
            return pin != null;
        }

        internal static IEnumerator ObserveLoadedCatalog(string pin)
        {
            // Awake is called by BepInEx while it is still constructing the
            // plugin list. One Unity frame defers evidence until that returns.
            yield return null;
            bool matched = false;
            string nonce = Environment.GetEnvironmentVariable(ObservationNonceEnvironment);
            try
            {
                if (Guid.TryParseExact(nonce, "N", out var nonceId) && nonceId != Guid.Empty &&
                    string.Equals(nonce, nonceId.ToString("N"), StringComparison.Ordinal) &&
                    pin != null && pin.Length == 64 &&
                    IsolatedUnityQa.IsVerifiedOwnerConfig(Paths.ConfigPath))
                {
                    var sharing = new ServerModSharing(new ServerConfig(), "", null);
                    matched = TryConfigure(sharing, pin);
                }
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException || e is System.Security.SecurityException)
            { }
            string run = IsolatedUnityQa.VerifiedRunId;
            UnityEngine.Debug.Log(matched
                ? "[EmbeddedOwnerManifestQa] PASS loaded+catalog run=" + run + " nonce=" + nonce + " sha256=" + pin.ToUpperInvariant()
                : "[EmbeddedOwnerManifestQa] FAIL loaded+catalog run=" + run);
        }

        internal static bool MatchesApprovedWitness(ServerModCatalogSnapshot snapshot, string pinnedSha256) =>
            MatchesApprovedWitnessEntries(snapshot?.Entries, pinnedSha256);

        internal static bool MatchesApprovedWitnessEntries(ModEntry[] entries, string pinnedSha256)
        {
            if (string.IsNullOrEmpty(pinnedSha256) || pinnedSha256.Length != 64) return false;
            if (entries == null || entries.Length != 1) return false;
            var entry = entries[0];
            if (entry == null || !entry.Complete ||
                !string.Equals(entry.Folder, WitnessFolder, StringComparison.Ordinal) ||
                entry.Plugins == null || entry.Plugins.Length != 1 ||
                entry.Files == null || entry.Files.Length != 1) return false;
            ModPlugin plugin = entry.Plugins[0];
            ModListFile file = entry.Files[0];
            return plugin != null && plugin.Guid == WitnessGuid && plugin.Version == WitnessVersion &&
                file != null && file.Path == WitnessDll && file.Size > 0 && file.Size <= 1024 * 1024 &&
                file.Hash != null && file.Hash.Length == ModLimits.HashBytes &&
                string.Equals(BitConverter.ToString(file.Hash).Replace("-", ""), pinnedSha256,
                    StringComparison.OrdinalIgnoreCase);
        }

        internal static bool TryConfigure(ServerModSharing sharing, string pinnedSha256)
        {
            if (sharing == null ||
                !IsolatedUnityQa.TryGetVerifiedOwnerWitness(Paths.ConfigPath, Paths.PluginPath, out var witnessPath))
                return false;

            if (!BepInEx.Bootstrap.Chainloader.PluginInfos.TryGetValue(WitnessGuid, out var witness) ||
                witness == null || witness.Instance == null || witness.Metadata == null ||
                witness.Metadata.GUID != WitnessGuid || witness.Metadata.Version?.ToString() != WitnessVersion ||
                !string.Equals(witness.Instance.GetType().Assembly.Location, witnessPath, StringComparison.OrdinalIgnoreCase))
                return false;

            var loaded = ModSync.LoadedPlugins();
            var package = new FileInfo(witnessPath);
            int witnesses = 0;
            foreach (var plugin in loaded)
            {
                if (string.Equals(plugin.Guid, WitnessGuid, StringComparison.OrdinalIgnoreCase))
                {
                    if (plugin.Guid != WitnessGuid || plugin.Version != WitnessVersion ||
                        !string.Equals(Path.GetFullPath(plugin.Location), witnessPath, StringComparison.OrdinalIgnoreCase))
                        return false;
                    witnesses++;
                }
                else if (plugin.Guid != "com.sailwind.coop" && plugin.Guid != "com.sailwind.coop.devconsole")
                {
                    return false;
                }
            }
            if (witnesses != 1 || !package.Exists || package.Length <= 0 || package.Length > 1024 * 1024)
                return false;
            using (var files = Directory.EnumerateFileSystemEntries(package.DirectoryName).GetEnumerator())
                if (!files.MoveNext() || !string.Equals(files.Current, witnessPath, StringComparison.OrdinalIgnoreCase) ||
                    files.MoveNext()) return false;
            sharing.ConfigureExplicitHostPlugins(Paths.PluginPath, ModSync.LoadedPlugins, ModSync.Excluded,
                () => false, () => ModSync.ReadSettings("Host"));
            return MatchesApprovedWitness(sharing.GetSnapshot(0), pinnedSha256);
        }
    }

    public sealed partial class EmbeddedHostController
    {
        // No callers in a game or server entry point. Returns an in-process
        // handoff for a quarantined correlation attempt, never a join route.
        internal bool TryBindPrivateUnityQaQuarantine(UnityOwnerPreparation preparation, string pinnedSha256,
            out string token, out int port)
        {
            token = null;
            port = 0;
            if (_unityQaWholeAttempt != null || !IsCurrentUnityQaOwner(preparation) ||
                !_startCandidates.CanVerifyUnityQaManifest(preparation.Candidate)) return false;
            bool retained = false;
            try
            {
                if (!TryPreflightPrivateUnityQaManifest(preparation, pinnedSha256) ||
                    !preparation.Client.TryPinPrivateUnityOwner(out var current) || !preparation.Pin.Matches(current))
                    return false;
                return retained = _startCandidates.TryBindUnityQaQuarantine(preparation.Candidate, current,
                    pinnedSha256, out token, out port);
            }
            finally
            {
                if (!retained) TryCancelPrivateUnityQaOwner(preparation);
            }
        }

        // Preflight only. No private connection is created and there is no
        // claim of remote comparison, Proceed, readiness, or Playing.
        internal bool TryPreflightPrivateUnityQaManifest(UnityOwnerPreparation preparation, string pinnedSha256) =>
            _unityQaWholeAttempt == null && TryPreflightPrivateUnityQaManifestCore(preparation, pinnedSha256);

        private bool TryPreflightPrivateUnityQaManifestCore(UnityOwnerPreparation preparation, string pinnedSha256,
            Func<bool> ownsLiveLease = null)
        {
            if (!IsCurrentUnityQaOwner(preparation) ||
                !_startCandidates.CanVerifyUnityQaManifest(preparation.Candidate)) return false;
            bool verified = false;
            try
            {
                verified = preparation.Client.TryPinPrivateUnityOwner(out var current) &&
                    preparation.Pin.Matches(current) && (ownsLiveLease == null || ownsLiveLease()) &&
                    _startCandidates.TryPreflightUnityQaManifest(preparation.Candidate, pinnedSha256);
                return verified;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException ||
                e is ArgumentException || e is NotSupportedException || e is System.Security.SecurityException)
            {
                return false;
            }
            finally
            {
                if (!verified) TryCancelPrivateUnityQaOwner(preparation);
            }
        }
    }
}
#endif
