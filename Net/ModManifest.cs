using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;

namespace SailwindCoop.Net
{
    /// <summary>Ceilings on everything a mod manifest or a mod file transfer may carry. Every number
    /// here sizes an array or a file on the receiving machine, so each is checked before use.</summary>
    public static class ModLimits
    {
        // The last file-request index is reserved for cancellation. 64 is a page, not a catalog.
        public const int MaxMods = ushort.MaxValue;
        public const int ModsPerPage = 64;
        internal const int MaxManifestBytes = 128 * 1024 * 1024;
        public const int MaxPluginsPerMod = 16;
        public const int MaxFilesPerMod = 512;
        public const int MaxFileBytes = 256 * 1024 * 1024;
        public const long MaxModBytes = 512L * 1024 * 1024;
        public const int MaxPathChars = 200;
        public const int MaxTextChars = 128;
        public const int ChunkSize = 16 * 1024;
        public const int HashBytes = 32;
        public const int MaxSettings = 192;
#if !THUNDERSTORE
        public const int MaxChunksPerFile = 20000;
        public const int MaxPipelineFiles = 8;
        public const int MaxReorderChunks = 512;
        public const int FrameBlockBytes = 256 * 1024;
#endif
    }

#if !THUNDERSTORE
    public enum ModFileEncoding : byte
    {
        Raw = 0,
        FramedDeflate = 1,
    }
#endif

    // These are playable assets loaded relative to the owning DLL, not packaging decorations.
    internal static class ModPlayableAssets
    {
        internal const string OwnerSection = "PlayableOwnerV1";
        internal const string UnreadableOwner = "unreadable";

        // Kept in ordinary 107 settings so older peers continue to read the same packet.
        // An unknown row never changes their ModApi registration or required-mod inventory.
        internal static void ApplyOwnerWitnesses(ModEntry[] entries, ModSetting[] settings)
        {
            foreach (var entry in entries)
            foreach (var plugin in entry.Plugins)
            {
                if (PathFor(plugin.Guid) == null) continue;
                int count = 0;
                string proof = null;
                foreach (var row in settings)
                {
                    if (row.Guid != DedicatedManifestMeta.MetaGuid || row.Section != OwnerSection ||
                        !string.Equals(row.Key, plugin.Guid, StringComparison.OrdinalIgnoreCase)) continue;
                    count++;
                    proof = row.Value;
                }
                plugin.PlayableOwnerWitness = count == 0 ? null :
                    count == 1 && DedicatedManifestMeta.IsRuleDigest(proof) ? proof : UnreadableOwner;
            }
        }

        internal static string PathFor(string guid)
        {
            if (string.Equals(guid, "com.larsonlogistics.sailwind.navsuite", StringComparison.OrdinalIgnoreCase)) return "navigation_suite_assets";
            if (string.Equals(guid, "com.raddude.climate", StringComparison.OrdinalIgnoreCase)) return "Assets/meteorology_tools";
            if (string.Equals(guid, DedicatedManifestMeta.EncounterGuid, StringComparison.OrdinalIgnoreCase)) return "Assets/wreckage_bundle";
            if (string.Equals(guid, "com.raddude.betterfishing", StringComparison.OrdinalIgnoreCase)) return "Assets/tools_bundle";
            if (string.Equals(guid, "com.winter.leopard", StringComparison.OrdinalIgnoreCase)) return "leopard";
            return null;
        }
    }

    public static class DedicatedManifestMeta
    {
        public const string MetaGuid = "com.sailwind.coop";
        public const string Section = "DedicatedServer";
        public const string ServerNameKey = "ServerName";
        public const string CoopVersionKey = "SailwindCoopVersion";
        public const string BlockingProblemKeyPrefix = "RequiredProblem";
        public const string EnforceSettingsKey = "EnforceSimulationConfigs";
        public const string CatalogOverridesPinKey = "CatalogOverridesPin";
        public const int MaxProblemParts = 8;
        internal const string UnknownModsKeyPrefix = "UnknownMods", AskUnknownModsKey = "AskUnknownMods";
        internal const string ProhibitedModsKeyPrefix = "ProhibitedMods";
        internal const string ProtectedModsKeyPrefix = "ProtectedMods";
        internal const string ProhibitedModsTotalKey = "ProhibitedModsTotal";
        internal const string ProhibitedModsCompleteKey = "ProhibitedModsComplete";
        internal const string ProhibitedModsPolicyKey = "ProhibitedModsPolicy";
        internal const string ProhibitedPolicyRefuse = "refuse";
        internal const string ProhibitedPolicyAsk = "ask";
        internal const string UnknownModRefusal = "This server does not allow mods it does not know. Remove them or ask the server operator to approve them: ";
        internal const string RuleProfileKey = "RuleProfileV1:";
        internal const string FirstRuleProfile = "first";
        internal const string InvalidRuleProfile = "unreadable";
        internal const string EncounterGuid = "com.raddude.randomencounters", HooksGuid = "com.raddude.hookshangmore";
        internal static readonly string[] RuleProfileGuids = { EncounterGuid, HooksGuid };

        internal sealed class ProhibitedModsManifest
        {
            internal readonly List<string> Guids = new List<string>();
            internal readonly List<string> KeepGuids = new List<string>();
            internal int Total;
            internal bool HasMetadata;
            internal bool Complete;
            internal string Policy = "";
            internal bool IsAuthoritativeComplete => HasMetadata && Complete && Total == Guids.Count && Guids.Count > 0;
        }

        private static readonly char[] ProhibitedGuidSeparators = { '\n', '\r', '\t' };

        // A clipped identity could name a different plugin. Count every distinct identity even
        // after running out of rows, but never send a partial GUID.
        internal static List<ModSetting> PackProhibitedMods(IEnumerable<string> guids, int maxRows,
            out int totalDistinct, out bool complete, string prefix = ProhibitedModsKeyPrefix)
        {
            var rows = new List<ModSetting>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            complete = true;
            foreach (string raw in guids ?? Array.Empty<string>())
            {
                string guid = raw?.Trim();
                if (string.IsNullOrEmpty(guid) || !seen.Add(guid)) continue;
                if (guid.Length > ModLimits.MaxTextChars || raw.IndexOfAny(ProhibitedGuidSeparators) >= 0)
                {
                    complete = false;
                    continue;
                }
                if (rows.Count > 0 && rows[rows.Count - 1].Value.Length + 1 + guid.Length <= ModLimits.MaxTextChars)
                    rows[rows.Count - 1].Value += "\n" + guid;
                else if (rows.Count < maxRows)
                    rows.Add(new ModSetting { Guid = MetaGuid, Section = Section,
                        Key = prefix + rows.Count.ToString(CultureInfo.InvariantCulture), Value = guid });
                else complete = false;
            }
            totalDistinct = seen.Count;
            return rows;
        }

        internal static ProhibitedModsManifest ReadProhibitedMods(ModSetting[] settings)
        {
            var result = new ProhibitedModsManifest();
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            bool valid = true;
            foreach (var row in settings ?? Array.Empty<ModSetting>())
            {
                if (!IsOwnRow(row)) continue;
                if (row.Key.StartsWith(ProtectedModsKeyPrefix, StringComparison.Ordinal))
                {
                    if (string.IsNullOrEmpty(row.Value) || row.Value.Length > ModLimits.MaxTextChars) valid = false;
                    else result.KeepGuids.AddRange(row.Value.Split('\n'));
                    continue;
                }
                if (!row.Key.StartsWith(ProhibitedModsKeyPrefix, StringComparison.Ordinal)) continue;
                result.HasMetadata = true;
                if (fields.TryGetValue(row.Key, out string previous) && previous != row.Value) valid = false;
                fields[row.Key] = row.Value;
            }
            if (!result.HasMetadata) return result;
            fields.TryGetValue(ProhibitedModsTotalKey, out string total);
            fields.TryGetValue(ProhibitedModsCompleteKey, out string complete);
            fields.TryGetValue(ProhibitedModsPolicyKey, out string policy);
            result.Policy = policy ?? "";
            if (!int.TryParse(total, NumberStyles.None, CultureInfo.InvariantCulture, out result.Total) ||
                (policy != ProhibitedPolicyRefuse && policy != ProhibitedPolicyAsk) || complete != "true")
                valid = false;

            // Require exactly the three headers and contiguous numbered rows. Never allocate
            // or iterate based on the peer's declared total or a supplied row index.
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < fields.Count - 3; i++)
            {
                if (!fields.TryGetValue(ProhibitedModsKeyPrefix + i.ToString(CultureInfo.InvariantCulture), out string value) ||
                    string.IsNullOrEmpty(value) || value.Length > ModLimits.MaxTextChars)
                {
                    valid = false;
                    continue;
                }
                foreach (string guid in value.Split('\n'))
                {
                    if (guid.Length == 0 || guid != guid.Trim() || guid.IndexOfAny(ProhibitedGuidSeparators) >= 0 || !seen.Add(guid))
                        valid = false;
                    else result.Guids.Add(guid);
                }
            }
            result.Complete = valid && result.Total == result.Guids.Count && !seen.Overlaps(result.KeepGuids);
            return result;
        }

        /// <summary>The GUIDs of the player's mods that the server does not know, several to a row.</summary>
        internal static List<ModSetting> PackUnknownMods(IEnumerable<string> guids)
        {
            var rows = new List<ModSetting>();
            foreach (string guid in guids)
            {
                if (rows.Count > 0 && rows[rows.Count - 1].Value.Length + 1 + guid.Length <= ModLimits.MaxTextChars)
                    rows[rows.Count - 1].Value += "\n" + guid;
                else
                    rows.Add(new ModSetting { Guid = MetaGuid, Section = Section, Key = UnknownModsKeyPrefix + rows.Count, Value = guid });
            }
            return rows;
        }

        internal static List<string> ReadUnknownMods(ModSetting[] settings)
        {
            var guids = new List<string>();
            foreach (ModSetting row in settings ?? Array.Empty<ModSetting>())
                if (IsOwnRow(row) && row.Key.StartsWith(UnknownModsKeyPrefix, StringComparison.Ordinal))
                    guids.AddRange((row.Value ?? "").Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries));
            return guids;
        }

        internal static bool AsksAboutUnknownMods(ModSetting[] settings) =>
            Array.Exists(settings ?? Array.Empty<ModSetting>(), row => IsOwnRow(row) && row.Key == AskUnknownModsKey && row.Value == "true");

        private static bool IsOwnRow(ModSetting row) =>
            row?.Key != null && row.Guid == MetaGuid && row.Section == Section;

        internal static bool IsRuleDigest(string value)
        {
            if (value == null || value.Length != 64) return false;
            foreach (char c in value) if (!(c >= '0' && c <= '9') && !(c >= 'A' && c <= 'F')) return false;
            return true;
        }
    }

    /// <summary>The value of one config entry of another mod, as the host's config file holds it.
    /// Only entries of <c>ModCatalog.SimulationSettings</c> travel, and only when their plugin is
    /// loaded and the entry could be read.</summary>
    public sealed class ModSetting
    {
        public string Guid = "";
        public string Section = "";
        public string Key = "";
        public string Value = "";
    }

    /// <summary>One BepInEx plugin inside a shared mod.</summary>
    public sealed class ModPlugin
    {
        public string Guid = "";
        public string Name = "";
        public string Version = "";
        // Derived locally by Build or from optional manifest metadata, not a new wire field.
        internal string PlayableOwnerWitness;
    }

    /// <summary>One file of a shared mod. <see cref="Path"/> is relative to the mod's folder and
    /// uses '/' on the wire.</summary>
    public sealed class ModListFile
    {
        public string Path = "";
        public int Size;
        public byte[] Hash = Array.Empty<byte>();
    }

    /// <summary>
    /// One shared mod: a top-level folder of <c>BepInEx/plugins</c>, or a single DLL that sits
    /// directly in it (<see cref="Folder"/> empty, exactly one file).
    /// </summary>
    public sealed class ModEntry
    {
        public string Folder = "";
        /// <summary>False when the host listed the mod for comparison only (too large, too many
        /// files, an unsafe file name): <see cref="Files"/> then holds its DLLs and required playable assets.</summary>
        public bool Complete;
        public ModPlugin[] Plugins = new ModPlugin[0];
        public ModListFile[] Files = new ModListFile[0];

        public string DisplayName
        {
            get
            {
                if (!string.IsNullOrEmpty(Folder)) return Folder;
                if (Files.Length > 0) return Files[0].Path;
                return Plugins.Length > 0 ? Plugins[0].Name : "?";
            }
        }

        public long TotalBytes
        {
            get
            {
                long total = 0;
                for (int i = 0; i < Files.Length; i++) total += Files[i].Size;
                return total;
            }
        }
    }

    /// <summary>
    /// File-name rules for anything a host names in a manifest. The receiver writes these paths to
    /// its own disk, so a name is accepted only when it cannot leave the folder it is written into.
    /// </summary>
    public static class ModPathRules
    {
        private static readonly char[] InvalidNameChars = Path.GetInvalidFileNameChars();

        /// <summary>One path segment: a plain file or folder name.</summary>
        public static bool IsSafeName(string name)
        {
            if (string.IsNullOrEmpty(name) || name.Length > ModLimits.MaxPathChars) return false;
            if (name == "." || name == "..") return false;
            // Windows silently drops a trailing dot or space, so "x.dll." and "x.dll" are one file.
            char last = name[name.Length - 1];
            if (last == '.' || last == ' ' || name[0] == ' ') return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (c < 32 || c == '/' || c == '\\' || c == ':') return false;
                if (Array.IndexOf(InvalidNameChars, c) >= 0) return false;
            }
            return !IsDeviceName(name);
        }

        /// <summary>A relative path with '/' separators, every segment a safe name.</summary>
        public static bool IsSafeRelativePath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > ModLimits.MaxPathChars) return false;
            string[] parts = path.Split('/');
            for (int i = 0; i < parts.Length; i++)
                if (!IsSafeName(parts[i])) return false;
            return true;
        }

        /// <summary>Joins a checked relative path onto <paramref name="root"/> and verifies the
        /// result still lies inside it. Throws when it does not.</summary>
        public static string Resolve(string root, string relativePath)
        {
            if (!IsSafeRelativePath(relativePath))
                throw new InvalidDataException("unsafe path in the mod list: " + relativePath);
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string full = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(fullRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("mod list path leaves its folder: " + relativePath);
            return full;
        }

        /// <summary>Checks a whole entry as received from a host. Returns null when it is acceptable,
        /// otherwise the reason it is not.</summary>
        public static string Validate(ModEntry entry)
        {
            if (entry == null) return "empty entry";
            if (entry.Plugins == null || entry.Plugins.Length == 0 || entry.Plugins.Length > ModLimits.MaxPluginsPerMod)
                return "plugin count";
            if (entry.Files == null || entry.Files.Length > ModLimits.MaxFilesPerMod) return "file count";
            bool single = string.IsNullOrEmpty(entry.Folder);
            if (!single && !IsSafeName(entry.Folder)) return "folder name";
            if (single && entry.Complete && entry.Files.Length != 1) return "single-file mod with several files";
            long total = 0;
            for (int i = 0; i < entry.Files.Length; i++)
            {
                ModListFile file = entry.Files[i];
                if (file == null) return "empty file";
                if (!IsSafeRelativePath(file.Path)) return "file path";
                if (single && file.Path.IndexOf('/') >= 0 && (entry.Complete || !Array.Exists(entry.Plugins, p =>
                    string.Equals(ModPlayableAssets.PathFor(p?.Guid), file.Path, StringComparison.OrdinalIgnoreCase))))
                    return "single-file mod in a subfolder";
                if (file.Size < 0 || file.Size > ModLimits.MaxFileBytes) return "file size";
                if (file.Hash == null || file.Hash.Length != ModLimits.HashBytes) return "file hash";
                for (int j = 0; j < i; j++)
                    if (string.Equals(entry.Files[j].Path, file.Path, StringComparison.OrdinalIgnoreCase))
                        return "duplicate file path";
                total += file.Size;
            }
            if (total > ModLimits.MaxModBytes) return "mod size";
            return null;
        }

        private static bool IsDeviceName(string name)
        {
            int dot = name.IndexOf('.');
            string stem = (dot >= 0 ? name.Substring(0, dot) : name).TrimEnd(' ').ToUpperInvariant();
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL") return true;
            if (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] >= '0' && stem[3] <= '9')
                return true;
            return false;
        }
    }

    [Flags]
    public enum ModFeatures : ulong
    {
        None = 0,
        EconomyOverhaul = 1UL << 0,
        SharedMarkets = 1UL << 1,
        ShipyardExpansion = 1UL << 2,
        HooksHangMore = 1UL << 3,
        SailDamage = 1UL << 4,
        FurstMate = 1UL << 5,
        PostalExpansion = 1UL << 6,
        EconomyTradeSales = 1UL << 7,
        BetterStoves = 1UL << 8,
        BoatColors = 1UL << 9,
        TentandPlank = 1UL << 10,
        SailorsKeepsakes = 1UL << 11,
        PlayerHome = 1UL << 12,
        BetterNpcBoats = 1UL << 13,
        RandomEncounters = 1UL << 14,
        Leopard = 1UL << 15,
        BetterFishing = 1UL << 16,
        BetterStorm = 1UL << 17,
        AlarmClock = 1UL << 18,
        Climate = 1UL << 19,
        ThrowingHooks = 1UL << 20,
        SailCustomization = 1UL << 21,
        SailwindRadio = 1UL << 22,
        Clothesline = 1UL << 23,
        SeaLife = 1UL << 24,
        MissionRework = 1UL << 25,
        BetterTradeBook = 1UL << 26,
        EconomicEvents = 1UL << 27,
        VirtualCrewTrade = 1UL << 28,
        CrystalIslesGaff = 1UL << 29,
        BetterPorts = 1UL << 30,
        VittlesSoup = 1UL << 31,
        CustomPaintings = 1UL << 32,
        KeepsakesFireflyVisual = 1UL << 35, // optional per-peer transient release visual; no world requirement
        ClassicEconomyBatch = 1UL << 36, // retired, do not reuse
        EoTraderVisual124 = 1UL << 41,
        EoTraderFleet124 = 1UL << 47,
        EconomyCargoCondition124 = 1UL << 37,
        ClassicEconomyPersonalFees = 1UL << 38, // retired, do not reuse
        EconomyOfficeActions124 = 1UL << 39,
        EconomyOfficeReceipts124 = 1UL << 44,
        AtomicCargoCredit124 = 1UL << 42,
        ClassicCarrierTransactions = 1UL << 43, // retired, do not reuse
        ClassicCarrierPersonalRecovery = 1UL << 49, // retired, do not reuse
        ClassicCarrierPersonalCheckout = 1UL << 50, // retired, do not reuse
        ClassicLanCarrierRecovery = 1UL << 52, // retired, do not reuse
        ClassicLanCarrierCheckout = 1UL << 53, // retired, do not reuse
        ClassicExactMoneyOffers = 1UL << 54, // retired, do not reuse
        ClassicNativeRental124 = 1UL << 48, // retired, do not reuse
        ClassicEconomyOverhaul124 = 1UL << 33, // retired; preserve the wire bit, never negotiate or reuse
        DedicatedFinancedCargo124 = 1UL << 34,
        EconomyNativeQuotes124 = 1UL << 40,
        EoMarketContinuation124 = 1UL << 45,
        EconomyCreditPayoff124 = 1UL << 51, // per-peer, standalone repayment at the original lender
        EconomyNativeCredit124 = 1UL << 46, // opt-in pinned native market and canonical regional credit
        ClimateWriterLease = 1UL << 56, // optional per-connection Climate writer/calendar fence, never a world requirement
        CargoUnitReceiptV1 = 1UL << 60, // per connection; optional quote details, never a world requirement
        GalleyPotV1 = 1UL << 59, // per connection; not a world/inventory requirement
        KemyFurnitureInteractions = 1UL << 55, // optional Kemy 1.8.0/1.8.1 sink + portable bilge pump
    }

    /// <summary>
    /// Canonical mapping from BepInEx plugin GUID to protocol <see cref="ModFeatures"/> bits,
    /// shared between client capability advertising and server-side authority clamping.
    /// </summary>
    public static class ModCapabilityMap
    {
        internal const string ShipyardExpansionGuid = "com.nandbrew.shipyardexpansion";
        internal const string HelmVrGuid = "com.skeptic043.sailwind.helmvr";
        internal const string LegacyHelmVrGuid = "com.sailwind.helmvr";

        private static readonly Dictionary<string, ModFeatures> KnownFeatureMap =
            new Dictionary<string, ModFeatures>(StringComparer.OrdinalIgnoreCase)
            {
                { "DogEggz.EconomyOverhaul", ModFeatures.EconomyOverhaul },
                { ShipyardExpansionGuid, ModFeatures.ShipyardExpansion },
                { "com.raddude.hookshangmore", ModFeatures.HooksHangMore },
                { "kap.saildamage", ModFeatures.SailDamage },
                { "com.roy.furstmate", ModFeatures.FurstMate },
                { "com.DogEggz.postalexpansion", ModFeatures.PostalExpansion },
                { "com.dixiecapt.sailwind.betterstoves", ModFeatures.BetterStoves },
                { "com.nandbrew.boatcolors", ModFeatures.BoatColors },
                { "DogEggz.TentandPlank", ModFeatures.TentandPlank },
                { "com.vikingdmike.adornosmod", ModFeatures.SailorsKeepsakes },
                { "com.yourname.playerhome", ModFeatures.PlayerHome },
                { "com.raddude.betternpcboats", ModFeatures.BetterNpcBoats },
                { "com.raddude.randomencounters", ModFeatures.RandomEncounters },
                { "com.winter.leopard", ModFeatures.Leopard },
                { "com.raddude.betterfishing", ModFeatures.BetterFishing },
                { "DogEggz.BetterStorm", ModFeatures.BetterStorm },
                { "com.skeptic043.sailwind.alarmclock", ModFeatures.AlarmClock },
                { "com.raddude.climate", ModFeatures.Climate },
                { "vikingdmike.grapplinghook", ModFeatures.ThrowingHooks },
                { "fluffyjesus.sailwind.sailemblems", ModFeatures.SailCustomization },
                { "local.sailwind.radio", ModFeatures.SailwindRadio },
                { "com.dizzy.sailwind.clothesline", ModFeatures.Clothesline },
                { "com.yourname.sailwind.sealifeplugin", ModFeatures.SeaLife },
                { "com.nandbrew.missionrework", ModFeatures.MissionRework },
                { "DogEggz.BetterTradeBook", ModFeatures.BetterTradeBook },
                { "com.raddude.economicevents", ModFeatures.EconomicEvents },
                { "com.zorkinian.virtualcrew", ModFeatures.VirtualCrewTrade },
                { "com.TheOriginOfAllEvil.S_Topsail1", ModFeatures.CrystalIslesGaff },
                { "com.winter.betterports", ModFeatures.BetterPorts },
                { "com.dixiecapt.sailwind.vittles", ModFeatures.VittlesSoup },
                { "com.skeptic043.sailwind.custompaintings", ModFeatures.CustomPaintings },
                { "com.kemy.kemyfurniture", ModFeatures.KemyFurnitureInteractions },
            };

        public static ModFeatures FeatureFlagsForGuid(string guid)
        {
            if (string.IsNullOrWhiteSpace(guid))
                return ModFeatures.None;
            return KnownFeatureMap.TryGetValue(guid.Trim(), out ModFeatures flags)
                ? flags
                : ModFeatures.None;
        }

        public static ModFeatures AllowedMaskForGuid(string guid)
        {
            ModFeatures baseFlags = FeatureFlagsForGuid(guid);
            if (baseFlags == ModFeatures.None)
                return ModFeatures.None;
            if (baseFlags == ModFeatures.EconomyOverhaul)
                return ModFeatures.EconomyOverhaul | ModFeatures.SharedMarkets | ModFeatures.EconomyTradeSales |
                    ModFeatures.DedicatedFinancedCargo124 | ModFeatures.EconomyCargoCondition124 |
                    ModFeatures.EconomyOfficeActions124 | ModFeatures.EconomyOfficeReceipts124 | ModFeatures.EconomyNativeQuotes124 | ModFeatures.AtomicCargoCredit124 | ModFeatures.EoTraderVisual124 | ModFeatures.EoTraderFleet124 | ModFeatures.EoMarketContinuation124 | ModFeatures.EconomyNativeCredit124 | ModFeatures.EconomyCreditPayoff124 | ModFeatures.CargoUnitReceiptV1;
            if (baseFlags == ModFeatures.Climate) return baseFlags | ModFeatures.ClimateWriterLease;
            if (baseFlags == ModFeatures.SailorsKeepsakes) return baseFlags | ModFeatures.KeepsakesFireflyVisual;
            if (baseFlags == ModFeatures.BetterStoves)
                return ModFeatures.BetterStoves | ModFeatures.VittlesSoup | ModFeatures.GalleyPotV1;
            return baseFlags;
        }

        public static ModFeatures ClampClientFlags(string guid, ulong claimedFlags)
        {
            ModFeatures allowed = AllowedMaskForGuid(guid);
            if (allowed == ModFeatures.None)
                return ModFeatures.None;
            return ((ModFeatures)claimedFlags) & allowed;
        }
    }
}
