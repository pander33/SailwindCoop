using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;
using System.Security.Cryptography;
using System.Text;
using SailwindCoop.Net;
using SailwindCoop.Runtime;
using SailwindCoop.WorldServer;

namespace SailwindCoop.Sync
{
    public enum LegacyGuestProfileStatus : byte
    {
        Missing = 0,
        Readable = 1,
        Unreadable = 2,
    }

    public enum LegacyProfileDecision : byte
    {
        NotApplicable = 0,
        Undecided = 1,
        BringIt = 2,
        StartNew = 3,
    }

    public sealed class LegacyBeltPreviewItem
    {
        public byte Slot;
        public int PrefabIndex;
        public string DisplayName = "";
        public bool KnownInWorld;
    }

    public sealed class LegacyGuestReadResult
    {
        public LegacyGuestProfileStatus Status;
        public bool UsedBackup;
        public string Error = "";
        public LegacyCharacterImportDto Payload;
        public SaveContainer PersonalSource;
        public LegacyBeltPreviewItem[] BeltItems = Array.Empty<LegacyBeltPreviewItem>();
        public LegacyBeltPreviewItem[] UnknownBeltItems = Array.Empty<LegacyBeltPreviewItem>();
        public int KnownBeltItemCount;
        public int TotalBeltItemCount;
    }

    /// <summary>
    /// Detached in-memory snapshot containing only the six allowed Rule 4 local journal fields
    /// (never wallet, needs, belt items, active missions or modData).
    /// </summary>
    internal sealed class LegacyGuestPersonalSnapshot
    {
        internal readonly LoggedMission[] LoggedMissions;
        internal readonly TradeReceipt[] TradeReceipts;
        internal readonly int[] Quests;
        internal readonly PriceReport[] PlayerKnownPrices;
        internal readonly DaySheet[][] CurrencyDayLogs;
        internal readonly DaySheet[] DayLogs;
        internal readonly int NativeQuestLength;

        internal LegacyGuestPersonalSnapshot(SaveContainer source, int nativeQuestLength)
        {
            NativeQuestLength = nativeQuestLength;
            if (source == null) return;
            if (source.loggedMissions != null) LoggedMissions = OwnerPersonalOverlay.Copy(source.loggedMissions);
            if (source.tradeReceipts != null) TradeReceipts = OwnerPersonalOverlay.Copy(source.tradeReceipts);
            if (source.quests != null) Quests = OwnerPersonalOverlay.CopyQuests(source.quests, null, nativeQuestLength);
            if (source.playerKnownPrices != null) PlayerKnownPrices = OwnerPersonalOverlay.Copy(source.playerKnownPrices);
            if (source.currencyDayLogs != null) CurrencyDayLogs = OwnerPersonalOverlay.Copy(source.currencyDayLogs);
            if (source.dayLogs != null) DayLogs = OwnerPersonalOverlay.CopyLegacy(source.dayLogs);
        }

        internal void ApplyTo(SaveContainer hosted)
        {
            LegacyGuestCharacter.ApplyFieldValues(
                hosted,
                LoggedMissions,
                TradeReceipts,
                Quests,
                PlayerKnownPrices,
                CurrencyDayLogs,
                DayLogs,
                NativeQuestLength);
        }
    }

    /// <summary>
    /// Read-only reader for the 0.14.x local guest profile (<c>coop_profile.dat</c> and <c>.bak</c>).
    /// Never modifies or deletes either file. Produces a bounded <see cref="LegacyCharacterImportDto"/>
    /// for the server and applies local-only personal journals/receipts/prices/quests on the guest PC
    /// using the T06 field rules.
    /// </summary>
    public static class LegacyGuestCharacter
    {
        public const string PromptQuestion = "Bring your character from the earlier co-op version?";
        public const string AnswerBringIt = "Bring it";
        public const string AnswerStartNew = "Start new";
        public const string AnswerCancel = "Cancel";

        private static readonly string[] FallbackCurrencyNames =
            { "Al'Ankh Lions", "Emerald Dragons", "Aestrin Crowns", "Gold Lions" };

        public static string FormatUnreadableMessage(string reason)
        {
            string clean = string.IsNullOrWhiteSpace(reason) ? "file is damaged" : reason.Trim();
            while (clean.EndsWith(".", StringComparison.Ordinal))
                clean = clean.Substring(0, clean.Length - 1).TrimEnd();
            if (clean.Length == 0) clean = "file is damaged";
            return "Your earlier co-op character could not be read: " + clean + ".";
        }

        public static string FormatMoneySummary(int[] currencies)
        {
            if (currencies == null || currencies.Length == 0) return "0";
            var parts = new List<string>(4);
            int count = Math.Min(4, currencies.Length);
            for (int i = 0; i < count; i++)
            {
                if (currencies[i] == 0) continue;
                parts.Add(currencies[i].ToString(CultureInfo.InvariantCulture) + " " + SafeCurrencyLabel(i));
            }
            if (parts.Count == 0) return "0";
            return string.Join(", ", parts);
        }

        public static string FormatBeltSummary(LegacyGuestReadResult result)
        {
            if (result == null) return "0";
            if (result.UnknownBeltItems != null && result.UnknownBeltItems.Length > 0)
            {
                return result.KnownBeltItemCount.ToString(CultureInfo.InvariantCulture) + " of " +
                       result.TotalBeltItemCount.ToString(CultureInfo.InvariantCulture);
            }
            return result.KnownBeltItemCount.ToString(CultureInfo.InvariantCulture);
        }

        public static string FormatUnknownItemsWarning(LegacyGuestReadResult result)
        {
            string names = FormatUnknownItems(result);
            return names.Length == 0 ? "" : "Skipped (unknown in this world, kept in file): " + names;
        }

        internal static string FormatUnknownItems(LegacyGuestReadResult result)
        {
            if (result == null || result.UnknownBeltItems == null || result.UnknownBeltItems.Length == 0)
                return "";
            var names = new List<string>(result.UnknownBeltItems.Length);
            for (int i = 0; i < result.UnknownBeltItems.Length; i++)
            {
                LegacyBeltPreviewItem u = result.UnknownBeltItems[i];
                if (u == null) continue;
                names.Add(!string.IsNullOrWhiteSpace(u.DisplayName) ? u.DisplayName : ("Prefab #" + u.PrefabIndex));
            }
            if (names.Count == 0) return "";
            return string.Join(", ", names);
        }

        public static bool IsKnownWorldPrefab(SpawnOptionsMsg options, int prefabIndex)
        {
            // An old server's numeric override alone must not migrate a Kemy slot.
            bool kemy = KemyNavigationWire.IsPrefab(prefabIndex);
            if (kemy && !ModApi.ModApiRuntime.HasNegotiatedKemyBelt()) return false;
            if (!kemy && (LegacyCharacterImport.IsKnownVanillaPrefab(prefabIndex) ||
                ItemCatalogService.Default.TryGetItem(prefabIndex, out _))) return true;
            int[] extra = options?.ExtraKnownPrefabs;
            if (extra != null)
            {
                for (int i = 0; i < extra.Length; i++)
                    if (extra[i] == prefabIndex) return true;
            }
            return false;
        }

        // Protocol 163 has already checked the complete live prefab inventory at
        // admission. The bounded spawn hint is not the complete mod catalog.
        internal static bool IsKnownAdmittedWorldPrefab(SpawnOptionsMsg options, int prefabIndex, bool inAdmittedDirectory) =>
            IsKnownWorldPrefab(options, prefabIndex) ||
            (inAdmittedDirectory && (!KemyNavigationWire.IsPrefab(prefabIndex) || ModApi.ModApiRuntime.HasNegotiatedKemyBelt()));

        public static LegacyGuestReadResult ReadDefault(
            Func<int, bool> isKnownWorldPrefab = null,
            Func<int, string> resolveItemName = null)
        {
            string path;
            try { path = CoopProfile.ProfilePath; }
            catch (Exception ex)
            {
                return new LegacyGuestReadResult
                {
                    Status = LegacyGuestProfileStatus.Unreadable,
                    Error = SanitizeReason(ex.Message),
                };
            }
            return ReadFromPath(path, isKnownWorldPrefab, resolveItemName ?? ResolveUnityItemName);
        }

        public static LegacyGuestReadResult ReadFromDirectory(
            string directory,
            int instanceSlot = 0,
            Func<int, bool> isKnownWorldPrefab = null,
            Func<int, string> resolveItemName = null)
        {
            if (string.IsNullOrWhiteSpace(directory))
                return new LegacyGuestReadResult { Status = LegacyGuestProfileStatus.Missing };
            string fileName = LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", instanceSlot);
            return ReadFromPath(Path.Combine(directory, fileName), isKnownWorldPrefab, resolveItemName);
        }

        public static LegacyGuestReadResult ReadFromPath(
            string primaryPath,
            Func<int, bool> isKnownWorldPrefab = null,
            Func<int, string> resolveItemName = null)
        {
            if (string.IsNullOrWhiteSpace(primaryPath))
                return new LegacyGuestReadResult { Status = LegacyGuestProfileStatus.Missing };

            string bakPath = primaryPath + ".bak";
            bool hasPrimary = SafeFileExists(primaryPath);
            bool hasBak = SafeFileExists(bakPath);
            if (!hasPrimary && !hasBak)
                return new LegacyGuestReadResult { Status = LegacyGuestProfileStatus.Missing };

            Func<int, bool> knownCheck = isKnownWorldPrefab ?? LegacyCharacterImport.IsKnownVanillaPrefab;
            string primaryError = "";
            if (hasPrimary)
            {
                if (TryReadFile(primaryPath, knownCheck, resolveItemName, usedBackup: false, out LegacyGuestReadResult ok, out primaryError))
                    return ok;
            }

            string bakError = "";
            if (hasBak)
            {
                if (TryReadFile(bakPath, knownCheck, resolveItemName, usedBackup: true, out LegacyGuestReadResult ok, out bakError))
                    return ok;
            }

            string reason = !string.IsNullOrEmpty(primaryError) ? primaryError
                : (!string.IsNullOrEmpty(bakError) ? bakError : "profile file is damaged");
            return new LegacyGuestReadResult
            {
                Status = LegacyGuestProfileStatus.Unreadable,
                Error = SanitizeReason(reason),
            };
        }

        /// <summary>
        /// Applies the guest's local-only 0.14.x journals, trade receipts, day logs, known prices and quests
        /// onto the synthesized join <see cref="SaveContainer"/> using T06's field rules.
        /// Journals already saved on this PC for this world win over the old profile.
        /// Active missions (<c>savedMissions</c>), wallet, needs, tobacco, modData and prefabs are never copied.
        /// </summary>
        public static void ApplyPersonalFields(SaveContainer hosted, SaveContainer legacyProfile, int nativeQuestLength = 0)
        {
            if (hosted == null || legacyProfile == null) return;
            ApplyFieldValues(
                hosted,
                legacyProfile.loggedMissions,
                legacyProfile.tradeReceipts,
                legacyProfile.quests,
                legacyProfile.playerKnownPrices,
                legacyProfile.currencyDayLogs,
                legacyProfile.dayLogs,
                nativeQuestLength);
        }

        internal static void ApplyFieldValues(
            SaveContainer hosted,
            LoggedMission[] loggedMissions,
            TradeReceipt[] tradeReceipts,
            int[] quests,
            PriceReport[] playerKnownPrices,
            DaySheet[][] currencyDayLogs,
            DaySheet[] dayLogs,
            int nativeQuestLength)
        {
            if (hosted == null) return;
            if (loggedMissions != null && !OwnerPersonalOverlay.HasContent(hosted.loggedMissions))
                hosted.loggedMissions = OwnerPersonalOverlay.Copy(loggedMissions);
            if (tradeReceipts != null && !OwnerPersonalOverlay.HasContent(hosted.tradeReceipts))
                hosted.tradeReceipts = OwnerPersonalOverlay.Copy(tradeReceipts);
            if (quests != null && !OwnerPersonalOverlay.HasContent(hosted.quests))
                hosted.quests = OwnerPersonalOverlay.CopyQuests(quests, hosted.quests, nativeQuestLength);
            if (playerKnownPrices != null && !OwnerPersonalOverlay.HasContent(hosted.playerKnownPrices))
                hosted.playerKnownPrices = OwnerPersonalOverlay.Copy(playerKnownPrices);
            if (currencyDayLogs != null && !OwnerPersonalOverlay.HasContent(hosted.currencyDayLogs))
                hosted.currencyDayLogs = OwnerPersonalOverlay.Copy(currencyDayLogs);
            if (dayLogs != null && !OwnerPersonalOverlay.HasContent(hosted.dayLogs))
                hosted.dayLogs = OwnerPersonalOverlay.CopyLegacy(dayLogs);
        }

        public static string ResolveUnityItemName(int prefabIndex)
        {
            try
            {
                var dir = PrefabsDirectory.instance?.directory;
                if (dir != null && prefabIndex >= 0 && prefabIndex < dir.Length && dir[prefabIndex] != null)
                {
                    var shipItem = dir[prefabIndex].GetComponent<ShipItem>();
                    if (shipItem != null && !string.IsNullOrWhiteSpace(shipItem.name))
                        return shipItem.name.Trim();
                    if (!string.IsNullOrWhiteSpace(dir[prefabIndex].name))
                        return dir[prefabIndex].name.Trim();
                }
            }
            catch { }
            return null;
        }

        private static bool TryReadFile(
            string path,
            Func<int, bool> isKnownWorldPrefab,
            Func<int, string> resolveItemName,
            bool usedBackup,
            out LegacyGuestReadResult result,
            out string error)
        {
            result = null;
            error = "";
            try
            {
                FileAttributes attrs = File.GetAttributes(path);
                if ((attrs & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                {
                    error = "profile path is not a regular file";
                    return false;
                }

                byte[] rawBytes;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = fs.Length;
                    if (length <= 0)
                    {
                        error = "profile file is empty";
                        return false;
                    }
                    if (length > DedicatedTradeProfile.MaxFileBytes)
                    {
                        error = "profile file exceeds size limit";
                        return false;
                    }
                    rawBytes = new byte[(int)length];
                    int offset = 0;
                    while (offset < rawBytes.Length)
                    {
                        int n = fs.Read(rawBytes, offset, rawBytes.Length - offset);
                        if (n == 0)
                        {
                            error = "profile file was truncated during read";
                            return false;
                        }
                        offset += n;
                    }
                }

                SaveContainer container;
                using (var ms = new MemoryStream(rawBytes, writable: false))
                {
                    container = new BinaryFormatter().Deserialize(ms) as SaveContainer;
                }
                if (container == null)
                {
                    error = "file is not a valid Sailwind character profile";
                    return false;
                }

                byte[] digest;
                using (var sha = SHA256.Create())
                    digest = sha.ComputeHash(rawBytes);

                if (!TryExtractResult(container, digest, isKnownWorldPrefab, resolveItemName, usedBackup, out result, out error))
                    return false;
                return true;
            }
            catch (Exception ex)
            {
                error = string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message;
                return false;
            }
        }

        private static bool TryExtractResult(
            SaveContainer src,
            byte[] digest,
            Func<int, bool> isKnownWorldPrefab,
            Func<int, string> resolveItemName,
            bool usedBackup,
            out LegacyGuestReadResult result,
            out string error)
        {
            result = null;
            error = "";

            if (!AllFinite(src.food, src.foodDebt, src.water, src.sleep, src.sleepDebt,
                src.vitamins, src.protein, src.alcohol,
                src.tobaccoWhite, src.tobaccoGreen, src.tobaccoBlack, src.tobaccoBrown))
            {
                error = "character needs or tobacco values are invalid";
                return false;
            }

            var currencies = new int[LegacyCharacterImportDto.CurrencyCount];
            if (src.playerCurrency != null && src.playerCurrency.Length > 0)
            {
                int len = Math.Min(currencies.Length, src.playerCurrency.Length);
                Array.Copy(src.playerCurrency, currencies, len);
            }
            else if (src.playerGold != 0)
            {
                currencies[0] = src.playerGold;
            }
            byte currentCurrency = (byte)Math.Max(0, Math.Min(3, src.currentCurrency));

            int[] reputation = Array.Empty<int>();
            if (src.playerReputation != null && src.playerReputation.Length > 0)
            {
                int repLen = Math.Min(LegacyCharacterImportDto.MaxReputationCount, src.playerReputation.Length);
                reputation = new int[repLen];
                Array.Copy(src.playerReputation, reputation, repLen);
            }

            var previewItems = new List<LegacyBeltPreviewItem>(LegacyCharacterImportDto.MaxBeltItems);
            var unknownItems = new List<LegacyBeltPreviewItem>(LegacyCharacterImportDto.MaxBeltItems);
            var knownPayloadItems = new List<LegacyBeltItemDto>(LegacyCharacterImportDto.MaxBeltItems);

            if (src.savedPrefabs != null)
            {
                var bySlot = new SavePrefabData[LegacyCharacterImportDto.MaxBeltItems];
                for (int i = 0; i < src.savedPrefabs.Count; i++)
                {
                    SavePrefabData p = src.savedPrefabs[i];
                    if (p == null || !CoopProfile.IsPersonalBelt(p)) continue;
                    if (p.inventorySlot < 0 || p.inventorySlot >= LegacyCharacterImportDto.MaxBeltItems) continue;
                    if (bySlot[p.inventorySlot] != null) continue;
                    bySlot[p.inventorySlot] = p;
                }

                for (int slot = 0; slot < LegacyCharacterImportDto.MaxBeltItems; slot++)
                {
                    SavePrefabData p = bySlot[slot];
                    if (p == null) continue;
                    if (p.prefabIndex <= 0 ||
                        !AllFinite(p.itemHealth, p.itemAmount, p.extraValue0, p.extraValue1, p.extraValue2, p.extraValue3, p.extraValue4))
                    {
                        error = "belt item in slot " + slot + " has invalid data";
                        return false;
                    }
                    if (CoopGuideScrollPolicy.IsGuide(p.prefabIndex, p.itemAmount))
                        continue;

                    bool known = isKnownWorldPrefab(p.prefabIndex);
                    string displayName = ResolveItemDisplayName(p.prefabIndex, resolveItemName);
                    var preview = new LegacyBeltPreviewItem
                    {
                        Slot = (byte)slot,
                        PrefabIndex = p.prefabIndex,
                        DisplayName = displayName,
                        KnownInWorld = known,
                    };
                    previewItems.Add(preview);
                    if (known)
                    {
                        knownPayloadItems.Add(new LegacyBeltItemDto
                        {
                            Slot = (byte)slot,
                            PrefabIndex = p.prefabIndex,
                            Health = p.itemHealth,
                            Amount = p.itemAmount,
                            IsSold = p.isSold,
                            IsNailed = p.isNailed,
                            DaysInStorage = Math.Max(0, p.daysInStorage),
                            ExtraValues = new[] { p.extraValue0, p.extraValue1, p.extraValue2, p.extraValue3, p.extraValue4 },
                        });
                    }
                    else
                    {
                        unknownItems.Add(preview);
                    }
                }
            }

            var payload = new LegacyCharacterImportDto
            {
                ProfileDigest = digest,
                Currencies = currencies,
                CurrentCurrency = currentCurrency,
                Reputation = reputation,
                Food = src.food,
                FoodDebt = src.foodDebt,
                Water = src.water,
                Sleep = src.sleep,
                SleepDebt = src.sleepDebt,
                Vitamins = src.vitamins,
                Protein = src.protein,
                Alcohol = src.alcohol,
                TobaccoWhite = src.tobaccoWhite,
                TobaccoGreen = src.tobaccoGreen,
                TobaccoBlack = src.tobaccoBlack,
                TobaccoBrown = src.tobaccoBrown,
                BeltItems = knownPayloadItems.ToArray(),
            };
            if (!LegacyCharacterImport.Validate(payload, out string validationError))
            {
                error = validationError;
                return false;
            }

            result = new LegacyGuestReadResult
            {
                Status = LegacyGuestProfileStatus.Readable,
                UsedBackup = usedBackup,
                Payload = payload,
                PersonalSource = src,
                BeltItems = previewItems.ToArray(),
                UnknownBeltItems = unknownItems.ToArray(),
                KnownBeltItemCount = knownPayloadItems.Count,
                TotalBeltItemCount = previewItems.Count,
            };
            return true;
        }

        private static string ResolveItemDisplayName(int prefabIndex, Func<int, string> resolveItemName)
        {
            if (resolveItemName != null)
            {
                try
                {
                    string custom = resolveItemName(prefabIndex);
                    if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim();
                }
                catch { }
            }
            if (ItemCatalogService.Default.TryGetItem(prefabIndex, out ItemCatalogEntry entry) &&
                !string.IsNullOrWhiteSpace(entry.Name))
                return entry.Name;
            return "Prefab #" + prefabIndex.ToString(CultureInfo.InvariantCulture);
        }

        private static string SafeCurrencyLabel(int index)
        {
            if (index < 0 || index >= FallbackCurrencyNames.Length) return "";
            try
            {
                string name = PlayerGold.GetCurrencyName(index);
                if (!string.IsNullOrWhiteSpace(name)) return name;
            }
            catch { }
            return FallbackCurrencyNames[index];
        }

        private static bool SafeFileExists(string path)
        {
            try { return !string.IsNullOrWhiteSpace(path) && File.Exists(path); }
            catch { return false; }
        }

        private static bool AllFinite(params float[] values)
        {
            for (int i = 0; i < values.Length; i++)
                if (float.IsNaN(values[i]) || float.IsInfinity(values[i])) return false;
            return true;
        }

        private static string SanitizeReason(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "file is damaged";
            var sb = new StringBuilder(Math.Min(160, raw.Length));
            for (int i = 0; i < raw.Length && sb.Length < 160; i++)
            {
                char c = raw[i];
                if (c == '\r' || c == '\n' || c == '\t') sb.Append(' ');
                else if (!char.IsControl(c)) sb.Append(c);
            }
            string s = sb.ToString().Trim();
            return s.Length == 0 ? "file is damaged" : s;
        }
    }
}
