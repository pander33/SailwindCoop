using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization.Formatters.Binary;
using UnityEngine;

namespace SailwindCoop.Sync
{
    /// <summary>
    /// The guest's persistent CHARACTER profile, independent of any world save.
    ///
    /// <para>Co-op plays in the host's world (host's <see cref="SaveContainer"/>), but the guest must
    /// keep its own progress: money, reputation, needs, known prices, missions/quests, trade receipts.
    /// Those live in cleanly separated fields of <see cref="SaveContainer"/>; everything else
    /// (world objects, items, economy, NPCs, time/weather) belongs to the host.</para>
    ///
    /// <para>On disconnect the guest writes these fields (read from the live game) to
    /// <c>coop_profile.dat</c>. On join the host's streamed save is merged with this profile via
    /// <see cref="MergeInto"/> before it is loaded, so the guest enters the host's world with its
    /// own wallet/reputation.</para>
    ///
    /// <para>The profile also stores the guest’s belt inventory (the 5 <c>GPButtonInventorySlot</c> slots).
    /// Belt items are captured into the profile's <c>savedPrefabs</c> (each carries <c>inventorySlot</c>
    /// 0..4, <c>itemParentObject==0</c>). The merge <see cref="StripPersonalBelt"/> removes the HOST's
    /// belt items from the streamed world (so they don't load into the guest's belt) and injects the
    /// guest's own belt items with fresh instance ids. Belt items are player-local at runtime — see the
    /// <c>HasStableIdentity</c> exclusion + transition handling in <see cref="ItemSync"/>.</para>
    /// </summary>
    public static class CoopProfile
    {
        private static readonly object SaveGate = new object();
        private static bool _saving;
        private static bool _preserveBackup;
        internal static readonly ClassicCarrierEscrow CarrierPayments = new ClassicCarrierEscrow();
        internal static readonly ConsumableEscrow ConsumablePayments = new ConsumableEscrow();
        internal static readonly DogPurchaseJournal DogPurchases = new DogPurchaseJournal();
        internal static readonly TradeSaleJournal TradeSales = new TradeSaleJournal();
        internal static readonly CargoTradeJournal CargoTrades = new CargoTradeJournal();
        public static string ProfilePath => ProfilePathForSlot(SailwindCoop.Runtime.LocalInstanceSlot.CurrentSlot);

        private static string ProfilePathForSlot(int slot) => Path.Combine(
            Application.persistentDataPath,
            SailwindCoop.Runtime.LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", slot));

        internal static string LanCartKeyPath => ProfilePath + ".lan-cart.key";

        public static bool Exists()
        {
            try { return File.Exists(ProfilePath) || File.Exists(ProfilePath + ".bak"); }
            catch { return false; }
        }

        public static void ResetInMemoryState()
        {
            lock (SaveGate)
            {
                _preserveBackup = false;
                ConsumablePayments.LoadProfile(null);
                CarrierPayments.LoadProfile(null);
                DogPurchases.LoadProfile(null);
                TradeSales.LoadProfile(null);
                CargoTrades.LoadProfile(null);
                VirtualCrewCompat.LoadProfile(null);
            }
        }

        // Save (guest -> disk): gather character fields from the live game.

        /// <summary>Reads the local player's character state into a profile <see cref="SaveContainer"/>
        /// and writes it to disk. Each field is guarded so a single missing engine member degrades
        /// gracefully instead of losing the whole profile.</summary>
        public static bool SaveFromGame() => SaveFromGameCore(requireComplete: false);

        // A successful explicit transition promises to preserve the owning character, not just
        // to write a file. Keep the existing best-effort API for ordinary saves and mod callbacks.
        internal static bool SaveCompleteFromGame() => SaveFromGameCore(requireComplete: true);

        private static bool SaveFromGameCore(bool requireComplete)
        {
            // Legacy mod callbacks may also request saves while a Dedicated world is active.
            // That character belongs to WorldServer, not to the Classic guest profile.
            if (SailwindCoop.Runtime.CoopBehaviour.Instance?.IsDedicatedWorldContext == true ||
                SailwindCoop.Runtime.LocalInstanceSlot.ActiveResetRequiresRecovery) return false;
            lock (SaveGate)
            {
                if (_saving) return false;
                _saving = true;
                try
                {
                    bool Persist(int slot)
                    {
                        if (requireComplete && SailwindCoop.Runtime.CoopBehaviour.Instance?.CanSaveActiveClientProfile != true)
                            return false;
                        string path = ProfilePathForSlot(slot);
                        WriteCapturedProfile(path, _preserveBackup, () =>
                        {
                            var c = new SaveContainer();
                            FillCharacterFromGame(c, requireComplete);
                            DogPurchases.SaveProfile(c.modData);
                            ConsumablePayments.SaveProfile(c.modData);
                            CarrierPayments.SaveProfile(c.modData);
                            TradeSales.SaveProfile(c.modData);
                            CargoTrades.SaveProfile(c.modData);
                            VirtualCrewCompat.SaveProfile(c.modData);
                            return c;
                        });
                        _preserveBackup = false;
                        Plugin.Logger.LogInfo("[CoopProfile] Character profile saved: " + path);
                        return true;
                    }

                    // Hold our actual OS-backed lease through the confirmed transition write.
                    // An unlocked fallback to numeric slot 0 is not ownership.
                    return requireComplete
                        ? SailwindCoop.Runtime.LocalInstanceSlot.WithActiveLease(Persist)
                        : Persist(SailwindCoop.Runtime.LocalInstanceSlot.CurrentSlot);
                }
                catch (Exception e)
                {
                    Plugin.Logger.LogError("[CoopProfile] Failed to save profile: " + e);
                    return false;
                }
                finally { _saving = false; }
            }
        }

        private static void WriteCapturedProfile(string path, bool preserveBackup, Func<SaveContainer> capture)
        {
            // Capture first: an incomplete snapshot must not rotate either of the existing files.
            SaveContainer captured = capture();
            SaveContainer previous = null;
            bool hadPrimary = File.Exists(path);
            if (hadPrimary)
            {
                try { using (var fs = File.OpenRead(path)) previous = ReadProfile(fs); }
                catch { preserveBackup = true; }
            }

            // The best-effort API still saves other available fields. An unavailable belt is not
            // an empty one: keep the previous belt when this path doesn't require a complete capture.
            if (captured.savedPrefabs == null)
            {
                if (previous == null && File.Exists(path + ".bak"))
                {
                    using (var fs = File.OpenRead(path + ".bak")) previous = ReadProfile(fs);
                    preserveBackup = true;
                }
                if (previous == null && hadPrimary)
                    throw new InvalidDataException("Previous belt cannot be recovered while the live belt is unavailable.");
                captured.savedPrefabs = previous?.savedPrefabs ?? new List<SavePrefabData>();
            }
            AtomicSaveFile.Write(path, fs => new BinaryFormatter().Serialize(fs, captured), preserveBackup);
        }

        internal static Dictionary<string, string> ReadLegacyTradeProfile(string directory, int slot)
        {
            string legacy = Path.Combine(directory, SailwindCoop.Runtime.LocalInstanceSlot.FormatSlotFileName("coop_profile.dat", slot));
            if (!File.Exists(legacy) && !File.Exists(legacy + ".bak")) return null;
            return AtomicSaveFile.Read(legacy, stream =>
            {
                if (stream.Length > DedicatedTradeProfile.MaxFileBytes)
                    throw new InvalidDataException("Legacy trade profile exceeds its migration size limit.");
                return ReadProfile(stream).modData;
            }, out _);
        }

        private static SaveContainer ReadProfile(Stream stream)
        {
            var profile = new BinaryFormatter().Deserialize(stream) as SaveContainer;
            if (profile == null) throw new InvalidDataException("Profile is not a SaveContainer");
            return profile;
        }

        private static void FillCharacterFromGame(SaveContainer c, bool requireComplete)
        {
            void Require(bool usable, string reason) { if (requireComplete) RequireCapture(usable, reason); }

            void Capture(string field, Action read)
            {
                try { read(); }
                catch (Exception e)
                {
                    if (requireComplete) throw new InvalidDataException("Character field '" + field + "' could not be captured.", e);
                    Plugin.Logger.LogWarning("[CoopProfile] field '" + field + "' skipped: " + e.Message);
                }
            }

            // Use the currency-array path (playerGold==0 makes LoadGame read playerCurrency).
            c.playerGold = 0;
            Capture("currency", () =>
            {
                c.playerCurrency = WalletSync.WalletForProfile;
                c.currentCurrency = GameState.currentCurrency;
                Require(c.playerCurrency != null &&
                    c.playerCurrency.Length == PlayerGold.currency?.Length &&
                    (uint)c.currentCurrency < (uint)c.playerCurrency.Length, "Wallet not loaded.");
            });
            Capture("reputation", () =>
            {
                c.playerReputation = PlayerReputation.GetSaveData();
                Require(c.playerReputation?.Length > 0, "Reputation not loaded.");
            });
            // Vanilla LoadGame explicitly permits null known prices and quest data.
            Capture("knownPrices", () => c.playerKnownPrices = GameState.playerKnownPrices);
            Capture("tradeReceipts", () =>
            {
                var receipts = TradeReceiptsUI.instance;
                if (requireComplete) RequireCapture(receipts != null, "Receipt journal not loaded.");
                c.tradeReceipts = receipts.GetData();
                Require(c.tradeReceipts != null, "Receipt journal unavailable.");
            });
            Capture("quests", () =>
            {
                var quests = Quests.instance;
                if (requireComplete) RequireCapture(quests != null, "Quest registry not loaded.");
                c.quests = quests.currentQuests;
            });

            Capture("needs", () =>
            {
                c.food = PlayerNeeds.food; c.foodDebt = PlayerNeeds.foodDebt;
                c.water = PlayerNeeds.water;
                c.sleep = PlayerNeeds.sleep; c.sleepDebt = PlayerNeeds.sleepDebt;
                c.vitamins = PlayerNeeds.vitamins; c.protein = PlayerNeeds.protein;
                c.alcohol = PlayerNeeds.alcohol;
                if (requireComplete)
                    RequireCapture(AllFinite(c.food, c.foodDebt, c.water, c.sleep, c.sleepDebt, c.vitamins, c.protein, c.alcohol),
                        "Character needs are unreadable.");
            });

            Capture("tobacco", () =>
            {
                var t = PlayerTobacco.instance;
                if (requireComplete) RequireCapture(t != null, "Tobacco state not loaded.");
                c.tobaccoWhite = t.white; c.tobaccoGreen = t.green;
                c.tobaccoBlack = t.black; c.tobaccoBrown = t.brown;
                if (requireComplete)
                    RequireCapture(AllFinite(c.tobaccoWhite, c.tobaccoGreen, c.tobaccoBlack, c.tobaccoBrown),
                        "Tobacco state is unreadable.");
            });

            Capture("missions", () =>
            {
                var src = PlayerMissions.missions;
                c.savedMissions = new SaveMissionData[src.Length];
                for (int i = 0; i < src.Length; i++)
                {
                    if (src[i] == null) continue;
                    c.savedMissions[i] = src[i].PrepareSaveData();
                    if (requireComplete) RequireCapture(c.savedMissions[i] != null, "Mission " + i + " unavailable.");
                }
            });
            Capture("loggedMissions", () =>
            {
                var log = MissionLog.instance;
                if (requireComplete) RequireCapture(log != null, "Mission journal not loaded.");
                c.loggedMissions = log.GetLogSaveData();
                Require(c.loggedMissions != null, "Mission journal unavailable.");
            });

            Capture("dayLogs", () =>
            {
                int n = PlayerGold.currency != null ? PlayerGold.currency.Length : 0;
                var days = DayLogs.instance;
                if (requireComplete) RequireCapture(days != null && days.dayLogs?.Length >= n, "Daily journal not loaded.");
                c.currencyDayLogs = new DaySheet[n][];
                for (int i = 0; i < n; i++)
                {
                    c.currencyDayLogs[i] = days.dayLogs[i].GetSaveData();
                    Require(c.currencyDayLogs[i] != null, "Day journal unavailable.");
                }
            });

            c.savedPrefabs = null;
            Capture("belt", () => c.savedPrefabs = CapturePersonalBelt(GPButtonInventorySlot.inventorySlots));
        }

        private static List<SavePrefabData> CapturePersonalBelt(GPButtonInventorySlot[] slots)
        {
            RequireCapture(slots != null &&
                slots.Length >= SailwindCoop.Net.BeltStateMsg.Slots && slots.Length <= 100, "Belt not loaded.");
            return CaptureLoadedBelt(slots);
        }

        // Separate native access from the managed readiness check. The latter is also tested
        // without Unity to ensure unavailable slots fail before a profile can be staged.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private static List<SavePrefabData> CaptureLoadedBelt(GPButtonInventorySlot[] slots)
        {
            var list = new List<SavePrefabData>();
            var seen = new HashSet<int>();

            for (int i = 0; i < slots.Length; i++)
            {
                var slot = slots[i];
                RequireCapture(slot != null && slot.slotIndex == i, "Belt slot " + i + " not loaded.");
                var item = slot.currentItem;
                if (item == null)
                {
                    RequireCapture(ReferenceEquals(item, null), "Belt slot " + i + " points to a destroyed item.");
                    continue;
                }
                var saveable = item.GetComponent<SaveablePrefab>();
                RequireCapture(saveable != null, "Equipped item in slot " + i + " is not saveable.");
                // Trust the actual native belt attachment, not the held item, buy/sale owner or
                // a stale UI pointer. This never relocates or claims any object in the world.
                var body = item.GetItemRigidbody();
                RequireCapture(body != null && body.GetCurrentInventorySlot() == slot.transform,
                    "Belt slot " + i + " attachment is not settled.");

                var data = saveable.PrepareSaveData();
                ValidateBeltRecord(data, i, saveable.prefabIndex, seen);
                if (data.itemParentObject > 0)
                {
                    // An item equipped inside a house can keep a native save parent for that house.
                    // It really is on the belt: detach only the snapshot, in stable world space.
                    var origin = FloatingOriginManager.instance;
                    RequireCapture(origin != null, "Floating origin not ready for belt capture.");
                    Vector3 real = origin.ShiftingPosToRealPos(saveable.transform.position);
                    RequireCapture(AllFinite(real.x, real.y, real.z), "Belt position is unreadable.");
                    data.position = new SerializableVector3(real.x, real.y, real.z);
                    data.itemParentObject = 0;
                }
                list.Add(data);
            }
            return list;
        }

        private static void ValidateBeltRecord(SavePrefabData data, int slot, int prefab, HashSet<int> seen)
        {
            RequireCapture(data != null && data.inventorySlot == slot && data.crateId == 0 &&
                data.prefabIndex == prefab && prefab > 0 && data.instanceId != 0 &&
                AllFinite(data.itemHealth, data.itemAmount, data.extraValue0, data.extraValue1, data.extraValue2, data.extraValue3, data.extraValue4) &&
                seen.Add(data.instanceId), "Equipped item in slot " + slot + " has incomplete or conflicting save data.");
        }

        private static bool AllFinite(params float[] values)
        {
            foreach (float value in values)
                if (float.IsNaN(value) || float.IsInfinity(value)) return false;
            return true;
        }

        private static void RequireCapture(bool usable, string reason)
        {
            if (!usable) throw new InvalidDataException(reason);
        }

        /// <summary>True for a SavePrefabData that represents a personal belt item (slot 0..4, not contained
        /// in a boat/crate). An item that was ever carried off a boat has itemParentObject == -1 (ExitBoat);
        /// an item never on a boat has 0. Both load as free items (LoadGame caches only itemParentObject > 0),
        /// so a belt item is anything with itemParentObject &lt;= 0 in a personal slot 0..4.</summary>
        internal static bool IsPersonalBelt(SavePrefabData p)
        {
            return p != null && p.itemParentObject <= 0 && p.inventorySlot >= 0 && p.inventorySlot < 100;
        }

        // Merge (disk -> host's streamed save): overlay character fields.

        /// <summary>If a profile exists, copies its character fields onto <paramref name="host"/>
        /// (the host's streamed world save) so the merged save loads the host's world with the
        /// guest's own progress. No-op (host's values kept) on the very first join with no profile.</summary>
        public static void MergeInto(SaveContainer host)
        {
            if (host == null) return;

            // Always remove the HOST's personal belt items from the streamed world, even on the first session
            // with no profile — otherwise they'd load into the guest's own belt slots.
            int stripped = StripPersonalBelt(host);

            ConsumablePayments.LoadProfile(null);
            CarrierPayments.LoadProfile(null);
            DogPurchases.LoadProfile(null);
            TradeSales.LoadProfile(null);
            CargoTrades.LoadProfile(null);
            VirtualCrewCompat.LoadProfile(null);
            if (!Exists())
            {
                Plugin.Logger.LogInfo("[CoopProfile] Profile missing - first session (host belt stripped: " +
                                      stripped + ", own belt empty)");
                return;
            }

            try
            {
                bool recovered;
                SaveContainer profile = AtomicSaveFile.Read(ProfilePath, ReadProfile, out recovered);
                _preserveBackup = recovered;
                if (recovered)
                {
                    Plugin.Logger.LogWarning("[CoopProfile] Primary unreadable; recovered character from .bak");
                    SailwindCoop.Runtime.CoopBehaviour.Notice("Your character profile was recovered from its backup.");
                }
                DogPurchases.LoadProfile(profile.modData);
                ConsumablePayments.LoadProfile(profile.modData);
                CarrierPayments.LoadProfile(profile.modData);
                TradeSales.LoadProfile(profile.modData);
                CargoTrades.LoadProfile(profile.modData);
                VirtualCrewCompat.LoadProfile(profile.modData);
                CopyCharacterFields(profile, host);
                int injected = InjectPersonalBelt(profile, host);
                Plugin.Logger.LogInfo("[CoopProfile] Profile applied (host belt stripped: " + stripped +
                                      ", own belt injected: " + injected + ")");
            }
            catch (Exception e)
            {
                Plugin.Logger.LogError("[CoopProfile] Profile and backup unreadable; join aborted: " + e);
                throw; // Never silently replace the guest's progress with the host's character.
            }
        }

        /// <summary>Removes the host's personal belt items (slots 0..4) from a world container. Returns count.</summary>
        private static int StripPersonalBelt(SaveContainer host)
        {
            if (host == null || host.savedPrefabs == null) return 0;
            return host.savedPrefabs.RemoveAll(IsPersonalBelt);
        }

        /// <summary>Appends the profile's personal belt items to the host world with fresh, collision-free
        /// instance ids. Returns the number injected.</summary>
        private static int InjectPersonalBelt(SaveContainer profile, SaveContainer host)
        {
            if (profile == null || profile.savedPrefabs == null || host == null) return 0;
            if (host.savedPrefabs == null) host.savedPrefabs = new List<SavePrefabData>();

            var reserved = new HashSet<int>();
            int max = 0;
            foreach (var item in host.savedPrefabs)
            {
                if (item == null || item.instanceId <= 0) continue;
                reserved.Add(item.instanceId);
                if (item.instanceId > max) max = item.instanceId;
            }
            int nextId = max <= int.MaxValue - 1000 ? max + 1000 : 1;
            int n = 0;
            foreach (var p in profile.savedPrefabs)
            {
                if (!IsPersonalBelt(p)) continue;
                while (!reserved.Add(nextId)) nextId = nextId == int.MaxValue ? 1 : nextId + 1;
                p.instanceId = nextId;  // belt items have no internal references (crateId/parent == 0)
                host.savedPrefabs.Add(p);
                n++;
            }
            return n;
        }

        /// <summary>Copies the CHARACTER subset of a <see cref="SaveContainer"/> from src to dst,
        /// leaving all WORLD fields of dst untouched. Null source fields are skipped so we never
        /// clobber the host's world data with a partially-populated profile.</summary>
        private static void CopyCharacterFields(SaveContainer src, SaveContainer dst)
        {
            dst.playerGold = src.playerGold;          // 0 -> use the currency array on load
            if (src.playerCurrency != null) dst.playerCurrency = src.playerCurrency;
            dst.currentCurrency = src.currentCurrency;
            if (src.playerReputation != null) dst.playerReputation = src.playerReputation;
            if (src.playerKnownPrices != null) dst.playerKnownPrices = src.playerKnownPrices;
            if (src.tradeReceipts != null) dst.tradeReceipts = src.tradeReceipts;
            if (src.quests != null) dst.quests = src.quests;

            dst.food = src.food; dst.foodDebt = src.foodDebt;
            dst.water = src.water;
            dst.sleep = src.sleep; dst.sleepDebt = src.sleepDebt;
            dst.vitamins = src.vitamins; dst.protein = src.protein;
            dst.alcohol = src.alcohol;

            dst.tobaccoWhite = src.tobaccoWhite; dst.tobaccoGreen = src.tobaccoGreen;
            dst.tobaccoBlack = src.tobaccoBlack; dst.tobaccoBrown = src.tobaccoBrown;

            // savedMissions stay the host's: the guest journal is only a mirror of the host journal.
            if (src.loggedMissions != null) dst.loggedMissions = src.loggedMissions;
            if (src.currencyDayLogs != null) dst.currencyDayLogs = src.currencyDayLogs;
        }

    }
}
